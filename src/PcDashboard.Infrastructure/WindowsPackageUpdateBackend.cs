using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using PcDashboard.Core;

namespace PcDashboard.Infrastructure;

/// <summary>WinGet supplies metadata only. Installation uses the exact hashed and locked supported payload, never a refetched WinGet manifest.</summary>
public sealed class WindowsPackageUpdateBackend(string dataDirectory) : IWindowsPackageUpdateBackend
{
    private readonly string stagingDirectory = Path.Combine(Path.GetFullPath(dataDirectory), "UpdateStaging");
    private readonly WindowsMsiUninstallBackend native = new();
    private readonly WinGetInstallerManifestProvider manifests = new();
    private readonly Dictionary<string, (string ProductCode, string Version, string Name, string Publisher)> verifiedTargets = new(StringComparer.OrdinalIgnoreCase);
    private string Winget => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "winget.exe");
    private const long MaximumBytes = 1024L * 1024 * 1024;

    public async Task<bool> IsOfficialSourceAsync(CancellationToken cancellationToken)
    {
        var version = await WindowsUpdateProvider.RunReadOnly(Winget, ["--version"], TimeSpan.FromSeconds(8), cancellationToken).ConfigureAwait(false);
        if (version.ExitCode != 0) return false;
        WindowsUpdateProvider.ValidateVersion(WindowsUpdateProvider.Clean(version.Stdout).Trim());
        var source = await WindowsUpdateProvider.RunReadOnly(Winget, ["source", "export", "winget"], TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
        return source.ExitCode == 0 && ParseOfficialSource(WindowsUpdateProvider.Clean(source.Stdout));
    }

    public static bool ParseOfficialSource(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var value = doc.RootElement;
            // Duplicate security fields and unknown formats cannot silently choose one source definition.
            if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().GroupBy(x => x.Name).Any(x => x.Count() != 1)) return false;
            string? Get(string key) => value.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;
            return Get("Name") == "winget" && Get("Arg") == "https://cdn.winget.microsoft.com/cache"
                && Get("Type") == "Microsoft.PreIndexed.Package" && Get("Identifier") == "Microsoft.Winget.Source_8wekyb3d8bbwe"
                && Get("Data") == "Microsoft.Winget.Source_8wekyb3d8bbwe";
        }
        catch (JsonException) { return false; }
    }

    public async Task<PackageInstallerMetadata> ReadMetadataAsync(UpdateCandidate candidate, string? architecture, string? scope, CancellationToken cancellationToken)
    {
        WindowsPackageUpdateManager.ValidateCandidate(candidate);
        var args = new List<string> { "show", "--id", candidate.Id, "--exact", "--version", candidate.AvailableVersion, "--source", "winget", "--disable-interactivity" };
        // WinGet may otherwise prefer Notepad++'s WiX variant. Keep a proven NSIS installation on its existing framework.
        if (candidate.Id == NotepadPlusPlusUpdateEvidence.PackageId)
        {
            var identities = WindowsInventoryProvider.ReadApps([]).Where(app => NotepadPlusPlusUpdateEvidence.IsRegistration(app.Id))
                .Select(ReadInstalledIdentity).OfType<InstalledMsiIdentity>().ToArray();
            if (NotepadPlusPlusUpdateEvidence.PreferredInstallerType(candidate, identities) is { } installerType)
            { args.Add("--installer-type"); args.Add(installerType); }
        }
        if (architecture != null)
        {
            if (architecture is not ("x86" or "x64" or "arm64")) throw new InvalidOperationException("Unknown installed architecture.");
            args.Add("--architecture"); args.Add(architecture);
        }
        if (scope != null)
        {
            if (scope is not ("user" or "machine")) throw new InvalidOperationException("Unknown installed scope.");
            args.Add("--scope"); args.Add(scope);
        }
        var result = await WindowsUpdateProvider.RunReadOnly(Winget, args.ToArray(), TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0) throw new InvalidOperationException($"Exact installer metadata unavailable (WinGet 0x{unchecked((uint)result.ExitCode):X8}). No agreement was accepted.");
        var metadata = ParseShow(result.Stdout, candidate, false);
        if (metadata.InstallerType is "msi" or "wix" or "inno" || metadata.InstallerType == "nullsoft" && metadata.Id == NotepadPlusPlusUpdateEvidence.PackageId)
        {
            var available = await manifests.ReadAsync(candidate.Id, candidate.AvailableVersion, cancellationToken).ConfigureAwait(false);
            if (available != null)
            {
                var installed = await manifests.ReadAsync(candidate.Id, candidate.InstalledVersion, cancellationToken).ConfigureAwait(false);
                var evidence = WinGetInstallerManifestProvider.Bind(metadata, candidate, available, installed, WindowsInventoryProvider.ReadApps([]), architecture, scope, ReadInstalledIdentity);
                if (metadata.HasDependencies || evidence.DependencyProof == "Unverified dependencies")
                {
                    var target = WinGetInstallerManifestProvider.Expand(available.Document).Single(x => x.InstallerUrl == metadata.InstallerUrl
                        && string.Equals(x.InstallerSha256, metadata.InstallerSha256, StringComparison.OrdinalIgnoreCase) && x.Architecture == evidence.Architecture
                        && (x.Scope == null || x.Scope == evidence.Scope));
                    var dependencyProof = await VerifyDependenciesAsync(target.Dependencies, cancellationToken).ConfigureAwait(false);
                    evidence = evidence with { DependencyProof = dependencyProof };
                    metadata = metadata with { HasDependencies = false };
                }
                metadata = metadata with { Manifest = evidence };
            }
        }
        return metadata;
    }

    private async Task<string> VerifyDependenciesAsync(WinGetInstallerManifestProvider.Dependencies? dependencies, CancellationToken cancellationToken)
    {
        if (dependencies == null || (dependencies.WindowsFeatures?.Count ?? 0) + (dependencies.WindowsLibraries?.Count ?? 0) + (dependencies.ExternalDependencies?.Count ?? 0) != 0
            || dependencies.PackageDependencies is not { Count: > 0 and <= 4 } packages)
            throw new InvalidOperationException("Declared dependencies cannot be verified as already installed; no dependency installer is allowed.");
        var proof = new List<string>();
        foreach (var dependency in packages)
        {
            if (!Regex.IsMatch(dependency.PackageIdentifier, @"^[A-Za-z0-9][A-Za-z0-9._+\-]{1,199}$")) throw new InvalidOperationException("Dependency identity is unsupported.");
            var output = await WindowsUpdateProvider.RunReadOnly(Winget, ["list", "--id", dependency.PackageIdentifier, "--exact", "--source", "winget", "--disable-interactivity"], TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
            var version = output.ExitCode == 0 ? ParseInstalledDependency(output.Stdout, dependency.PackageIdentifier) : null;
            if (version == null || dependency.MinimumVersion != null && (!Version.TryParse(dependency.MinimumVersion, out var minimum)
                || !Version.TryParse(version, out var actual) || actual < minimum))
                throw new InvalidOperationException("A declared dependency is absent, ambiguous or below its minimum version; no dependency installer is allowed.");
            proof.Add(dependency.PackageIdentifier + "=" + version);
        }
        return "Already installed: " + string.Join(";", proof.Order(StringComparer.Ordinal));
    }
    public static string? ParseInstalledDependency(string output, string packageId)
    {
        var lines = WindowsUpdateProvider.Clean(output).Split('\n').Select(x => x.TrimEnd()).Where(x => x.Length > 0).ToArray();
        int header = Array.FindIndex(lines, x => Regex.IsMatch(x, @"^Name\s+Id\s+Version(?:\s+Available)?(?:\s+Source)?$"));
        if (header < 0 || lines.Length != header + 3 || !Regex.IsMatch(lines[header + 1], "^-{10,}$")) return null;
        var match = Regex.Match(lines[header + 2], @"^.+?\s+" + Regex.Escape(packageId) + @"\s+(?<version>[0-9]+(?:\.[0-9]+){1,3})(?:\s+[0-9]+(?:\.[0-9]+){1,3})?(?:\s+winget)?$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        return match.Success ? match.Groups["version"].Value : null;
    }

    public static PackageInstallerMetadata ParseShow(string output, UpdateCandidate candidate, bool enforcePolicy = true)
    {
        var lines = WindowsUpdateProvider.Clean(output).Split('\n');
        string? name = null, version = null, publisher = null, type = null, url = null, hash = null;
        int headers = 0, installerSections = 0; bool installer = false, dependencies = false, noApplicableInstaller = false;
        static void Assign(ref string? target, string value)
        {
            if (target != null || string.IsNullOrWhiteSpace(value) || value.Contains('…')) throw new InvalidOperationException("Ambiguous or truncated WinGet installer metadata.");
            target = value.Trim();
        }
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            if (line.StartsWith("Found ", StringComparison.Ordinal))
            {
                string ending = " [" + candidate.Id + "]";
                if (!line.EndsWith(ending, StringComparison.Ordinal) || ++headers != 1) throw new InvalidOperationException("WinGet returned another or multiple package identities.");
                Assign(ref name, line[6..^ending.Length]);
            }
            else if (line.StartsWith("Version: ", StringComparison.Ordinal)) Assign(ref version, line[9..]);
            else if (line.StartsWith("Publisher: ", StringComparison.Ordinal)) Assign(ref publisher, line[11..]);
            else if (line == "Installer:") { installer = true; installerSections++; }
            else if (installer && line == "  No applicable installer found; see logs for more details.") noApplicableInstaller = true;
            else if (installer && line.StartsWith("  Installer Type: ", StringComparison.Ordinal)) Assign(ref type, line[18..]);
            else if (installer && line.StartsWith("  Installer Url: ", StringComparison.Ordinal)) Assign(ref url, line[17..]);
            else if (installer && line.StartsWith("  Installer SHA256: ", StringComparison.Ordinal)) Assign(ref hash, line[20..]);
            else if (installer && line.TrimStart().StartsWith("Dependencies:", StringComparison.Ordinal)) dependencies = true;
            else if (installer && line.Length > 0 && !char.IsWhiteSpace(line[0])) installer = false;
        }
        if (headers == 1 && installerSections == 1 && name != null && version == candidate.AvailableVersion && publisher != null
            && noApplicableInstaller && type == null && url == null && hash == null)
            throw new InvalidOperationException("WinGet has no applicable installer for the requested architecture and scope. Architecture migration or reinstall requires the vendor workflow.");
        if (headers != 1 || installerSections != 1 || name == null || version == null || publisher == null || type == null || url == null || hash == null || noApplicableInstaller)
            throw new InvalidOperationException("This WinGet show language or schema is unsupported; required exact installer evidence is missing.");
        var metadata = new PackageInstallerMetadata(candidate.Id, name, version, publisher, type, url, hash.ToUpperInvariant(), dependencies);
        if (enforcePolicy) WindowsPackageUpdateManager.ValidateMetadata(candidate, metadata);
        return metadata;
    }

    public InstalledMsiIdentity? ReadInstalledIdentity(InstalledApp app)
    {
        try
        {
            if (NotepadPlusPlusUpdateEvidence.IsRegistration(app.Id)) return NotepadPlusPlusUpdateEvidence.ReadInstalled(app);
            if (app.Id.EndsWith("_is1", StringComparison.OrdinalIgnoreCase)) return InnoUpdateEvidence.ReadInstalled(app);
            if (!new MsiUninstallManager(native).CanPrepare(app, out _) || !MsiUninstallManager.TryProduct(app, out var product)
                || native.ReadInstalledEntry(app.Id) != app || native.QueryProductState(product) != 5 || !native.MatchesProductIdentity(app, product)) return null;
            var cached = MsiEvidence.ProductProperty(product, "LocalPackage");
            if (string.IsNullOrEmpty(cached) || !Path.IsPathFullyQualified(cached) || !File.Exists(cached)
                || !string.IsNullOrEmpty(MsiEvidence.ProductProperty(product, "Transforms"))) return null;
            var evidence = MsiEvidence.Read(cached, inspectPayload: false);
            if (!Same(evidence.ProductCode, product) || !Same(evidence.Name, app.Name) || !Same(evidence.Version, app.Version) || !Same(evidence.Publisher, app.Publisher)) return null;
            var assignment = MsiEvidence.ProductProperty(product, "AssignmentType");
            var scope = assignment == "0" ? "user" : assignment == "1" ? "machine" : null;
            return scope == null ? null : new(app, product, evidence.UpgradeCode, evidence.Architecture, scope, cached, MsiEvidence.ProductProperty(product, "Language") ?? "");
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException or Win32Exception) { return null; }
    }

    public async Task<IPinnedMsiPayload> StageAsync(PackageInstallerMetadata metadata, InstalledMsiIdentity installed, CancellationToken cancellationToken)
    {
        var candidate = new UpdateCandidate(metadata.Id, metadata.Name, installed.App.Version, metadata.Version, "WinGet / winget", installed.Architecture, DateTimeOffset.UtcNow, false);
        WindowsPackageUpdateManager.ValidateMetadata(candidate, metadata);
        var handles = LockStagingDirectories(stagingDirectory);
        var path = Path.Combine(stagingDirectory, Guid.NewGuid().ToString("N") + (metadata.InstallerType is "inno" or "nullsoft" ? ".exe" : ".msi"));
        FileStream? pinned = null;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); deadline.CancelAfter(TimeSpan.FromMinutes(5));
            using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
            using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            var uri = new Uri(metadata.InstallerUrl);
            HttpResponseMessage? response = null;
            for (int redirects = 0; redirects <= 5; redirects++)
            {
                if (uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0) throw new InvalidOperationException("The installer redirected to a non-HTTPS or credential-bearing URL.");
                response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                if ((int)response.StatusCode is >= 300 and < 400)
                {
                    var location = response.Headers.Location; response.Dispose(); response = null;
                    if (location == null || redirects == 5) throw new InvalidOperationException("Installer redirect could not be verified.");
                    uri = location.IsAbsoluteUri ? location : new Uri(uri, location); continue;
                }
                break;
            }
            using (response)
            {
                if (response == null) throw new InvalidOperationException("No installer response.");
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is > MaximumBytes) throw new IOException("Installer exceeds the 1 GiB download limit.");
                await using var input = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    byte[] buffer = new byte[81920]; long count = 0; int read;
                    while ((read = await input.ReadAsync(buffer, deadline.Token).ConfigureAwait(false)) != 0)
                    {
                        count += read;
                        if (count > MaximumBytes) throw new IOException("Installer exceeds the 1 GiB download limit.");
                        await output.WriteAsync(buffer.AsMemory(0, read), deadline.Token).ConfigureAwait(false);
                    }
                    await output.FlushAsync(deadline.Token).ConfigureAwait(false);
                }
                // Deny write/delete sharing from verification until Windows Installer has completed.
                pinned = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
                string hash = Convert.ToHexString(await SHA256.HashDataAsync(pinned, deadline.Token).ConfigureAwait(false));
                if (!hash.Equals(metadata.InstallerSha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Installer SHA-256 differs from the reviewed manifest; nothing was launched.");
                if (metadata.InstallerType is "inno" or "nullsoft")
                {
                    if (metadata.InstallerType == "inno") InnoUpdateEvidence.ValidatePayload(path, metadata, installed);
                    else NotepadPlusPlusUpdateEvidence.ValidateSignedPayload(WindowsExecutableTrust.Read(path), metadata, installed);
                    cancellationToken.ThrowIfCancellationRequested();
                    var inno = new PinnedPayload(path, installed.ProductCode, pinned, handles, metadata, installed); pinned = null; return inno;
                }
                var actual = MsiEvidence.Read(path);
                ValidatePayload(actual, metadata, installed);
                if (native.QueryProductState(actual.ProductCode) != -1) throw new InvalidOperationException("The target MSI product is already registered; an unreviewed repair or context change is deferred.");
                cancellationToken.ThrowIfCancellationRequested();
                verifiedTargets[installed.ProductCode] = (actual.ProductCode, actual.Version, actual.Name, actual.Publisher);
                var result = new PinnedPayload(path, actual.ProductCode, pinned, handles); pinned = null; return result;
            }
        }
        catch
        {
            pinned?.Dispose();
            try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            foreach (var handle in handles) handle.Dispose();
            throw;
        }
    }

    public static void ValidatePayload(MsiPackageEvidence actual, PackageInstallerMetadata metadata, InstalledMsiIdentity installed)
    {
        var manifest = metadata.Manifest;
        if (!(manifest != null && manifest.TargetProductCode.Length > 0 ? Same(actual.ProductCode, manifest.TargetProductCode) : Same(actual.Name, metadata.Name))
            || !Same(actual.Version, manifest?.TargetVersion ?? metadata.Version)
            || !Same(actual.Publisher, manifest?.TargetPublisher is { Length: > 0 } publisher ? publisher : installed.App.Publisher)
            || actual.Architecture != installed.Architecture || actual.Scope != installed.Scope)
            throw new InvalidOperationException("Downloaded MSI name, version, publisher, architecture or default install scope differs from the reviewed installed app.");
        if (!Guid.TryParse(actual.ProductCode, out _) || !Guid.TryParse(actual.UpgradeCode, out _)
            || !Same(actual.UpgradeCode, installed.UpgradeCode)) throw new InvalidOperationException("MSI product family could not be matched to the installed app.");
        if (!actual.EmbeddedPayloadOnly) throw new InvalidOperationException("The MSI requires external or uncompressed payloads; only a single hash-pinned embedded MSI is supported.");
        if (!TryMsiVersion(actual.Version, out var targetVersion) || !TryMsiVersion(installed.App.Version, out var currentVersion) || targetVersion <= currentVersion)
            throw new InvalidOperationException("The MSI's three-field version is not a verified increase over the installed version.");
        if (Same(actual.ProductCode, installed.ProductCode))
            throw new InvalidOperationException("Same-product-code MSI maintenance updates require a vendor-specific reinstall plan and are deferred.");
        if (!actual.HasUpgradeActions || !actual.UpgradeRules.Any(rule => UpgradeRuleMatches(rule, installed)))
            throw new InvalidOperationException("The MSI does not declare removal of the exact installed product family's version and language; side-by-side installation is deferred.");
    }

    public static bool UpgradeRuleMatches(MsiUpgradeRule rule, InstalledMsiIdentity installed)
    {
        if (!Same(rule.UpgradeCode, installed.UpgradeCode) || (rule.Attributes & 6) != 0 || (rule.Attributes & ~1799) != 0
            || (rule.Remove != null && rule.Remove != "ALL") || !rule.SecureActionProperty || !TryMsiVersion(installed.App.Version, out var current)) return false;
        if (rule.MinimumVersion != null)
        {
            if (!TryMsiVersion(rule.MinimumVersion, out var minimum) || current < minimum || (current == minimum && (rule.Attributes & 256) == 0)) return false;
        }
        if (rule.MaximumVersion != null)
        {
            if (!TryMsiVersion(rule.MaximumVersion, out var maximum) || current > maximum || (current == maximum && (rule.Attributes & 512) == 0)) return false;
        }
        if (rule.MinimumVersion == null && rule.MaximumVersion == null) return false;
        if (!string.IsNullOrWhiteSpace(rule.Language))
        {
            if (!ushort.TryParse(installed.Language, out var language)) return false;
            var values = rule.Language.Split(',');
            if (values.Any(x => !ushort.TryParse(x.Trim(), out _))) return false;
            bool included = values.Any(x => ushort.Parse(x.Trim(), System.Globalization.CultureInfo.InvariantCulture) == language);
            if ((rule.Attributes & 1024) != 0 ? included : !included) return false;
        }
        return true;
    }
    internal static bool IsMsiVersionIncrease(string before, string after) => TryMsiVersion(before, out var current) && TryMsiVersion(after, out var target) && target > current;
    private static bool TryMsiVersion(string value, out Version version)
    {
        version = new(0, 0, 0);
        if (!Regex.IsMatch(value, @"^\d{1,3}\.\d{1,3}\.\d{1,5}(?:\.\d{1,9})?$") || !Version.TryParse(value, out var parsed)
            || parsed.Major > 255 || parsed.Minor > 255 || parsed.Build > 65535) return false;
        // MSI's documented comparison ignores a fourth field; exact full strings are still matched separately.
        version = new(parsed.Major, parsed.Minor, parsed.Build); return true;
    }

    public async Task<int> InstallAsync(IPinnedMsiPayload payload)
    {
        if (payload is not PinnedPayload pinned || pinned.Consumed) throw new InvalidOperationException("An owned, verified and unused payload is required.");
        pinned.Consumed = true;
        if (pinned.Metadata?.InstallerType is "inno" or "nullsoft")
        {
            if (pinned.Installed == null || ReadInstalledIdentity(pinned.Installed.App) != pinned.Installed)
                throw new InvalidOperationException("The exact signed installed app changed before launch.");
            if (DashboardPackageProcessProbe.CheckResources(pinned.Installed.InstallDirectory) != 0)
                throw new InvalidOperationException("App files are in use or their usage is unresolved; close the app before reviewing again.");
            var start = pinned.Metadata.InstallerType == "inno"
                ? InnoUpdateEvidence.CreateStartInfo(pinned.Path, pinned.Metadata, pinned.Installed.InstallDirectory)
                : NotepadPlusPlusUpdateEvidence.CreateStartInfo(pinned.Path, pinned.Metadata, pinned.Installed);
            using var innoProcess = Process.Start(start) ?? throw new InvalidOperationException("The verified installer could not start.");
            await innoProcess.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            return innoProcess.ExitCode;
        }
        if (native.QueryProductState(pinned.ProductCode) != -1) throw new InvalidOperationException("The target MSI product became registered after review; nothing was launched.");
        using var process = new Process { StartInfo = CreateStartInfo(pinned.Path) };
        if (!process.Start()) throw new InvalidOperationException("Windows Installer could not start.");
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        return process.ExitCode;
    }
    public static ProcessStartInfo CreateStartInfo(string stagedPath)
    {
        if (!Path.IsPathFullyQualified(stagedPath) || Path.GetExtension(stagedPath) != ".msi") throw new InvalidOperationException("A full staged MSI path is required.");
        var info = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "msiexec.exe")) { UseShellExecute = false, CreateNoWindow = true };
        // Basic progress keeps Windows Installer's own UAC consent available; /quiet suppresses required elevation UI.
        foreach (var value in new[] { "/i", stagedPath, "/passive", "/norestart", "REBOOT=ReallySuppress", "MSIRESTARTMANAGERCONTROL=Disable" }) info.ArgumentList.Add(value);
        return info;
    }
    public Task<string?> ReadInstalledVersionAsync(InstalledMsiIdentity before, string expectedVersion, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (before.InstallerKind == "inno") return Task.FromResult(InnoUpdateEvidence.ReadUpdatedVersion(before, expectedVersion));
        if (before.InstallerKind == "nullsoft") return Task.FromResult(NotepadPlusPlusUpdateEvidence.ReadUpdatedVersion(before, expectedVersion));
        verifiedTargets.TryGetValue(before.ProductCode, out var target);
        var matches = WindowsInventoryProvider.ReadApps([]).Where(x => target.ProductCode != null
                ? Same(x.Id.Split('/').Last(), target.ProductCode) && Same(x.Name, target.Name) && Same(x.Publisher, target.Publisher) && Same(x.Version, target.Version)
                : Same(x.Name, before.App.Name) && Same(x.Publisher, before.App.Publisher) && Same(x.Version, expectedVersion))
            .Select(ReadInstalledIdentity).Where(x => x != null && x.Architecture == before.Architecture && x.Scope == before.Scope && Same(x.UpgradeCode, before.UpgradeCode)).ToArray();
        bool oldGone = matches.Length == 1 && (Same(matches[0]!.ProductCode, before.ProductCode)
            || native.QueryProductState(before.ProductCode) == -1 && native.ReadInstalledEntry(before.App.Id) == null);
        return Task.FromResult(oldGone ? expectedVersion : null);
    }
    private static bool Same(string? left, string? right) => !string.IsNullOrWhiteSpace(left) && string.Equals(left.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static List<SafeFileHandle> LockStagingDirectories(string directory)
    {
        var handles = new List<SafeFileHandle>();
        try
        {
            var ancestors = new Stack<string>();
            for (var cursor = new DirectoryInfo(directory); cursor != null; cursor = cursor.Parent) ancestors.Push(cursor.FullName);
            while (ancestors.TryPop(out var path))
            {
                if (!Directory.Exists(path)) Directory.CreateDirectory(path);
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Update staging cannot use reparse-point directories.");
                var handle = CreateFileW(path, 0, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero); // BACKUP_SEMANTICS | OPEN_REPARSE_POINT, no delete sharing.
                if (handle.IsInvalid) { handle.Dispose(); throw new Win32Exception(Marshal.GetLastWin32Error()); }
                handles.Add(handle);
                if (!GetFileInformationByHandle(handle, out var info) || (info.Attributes & (uint)FileAttributes.ReparsePoint) != 0) throw new IOException("Update staging identity could not be verified.");
            }
            return handles;
        }
        catch { foreach (var handle in handles) handle.Dispose(); throw; }
    }
    private sealed class PinnedPayload(string path, string productCode, FileStream pinned, List<SafeFileHandle> directories,
        PackageInstallerMetadata? metadata = null, InstalledMsiIdentity? installed = null) : IPinnedMsiPayload
    {
        public string Path { get; } = path;
        public string ProductCode { get; } = productCode;
        public PackageInstallerMetadata? Metadata { get; } = metadata;
        public InstalledMsiIdentity? Installed { get; } = installed;
        public bool Consumed { get; set; }
        public void Dispose()
        {
            pinned.Dispose();
            try { File.Delete(Path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            foreach (var directory in directories) directory.Dispose();
        }
    }
    [StructLayout(LayoutKind.Sequential)] private struct FileInformation
    { public uint Attributes; public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written; public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);
}

public sealed record MsiUpgradeRule(string UpgradeCode, string? MinimumVersion, string? MaximumVersion, string? Language,
    int Attributes, string? Remove, bool SecureActionProperty);
public sealed record MsiPackageEvidence(string Name, string Version, string Publisher, string ProductCode, string UpgradeCode,
    string Architecture, string Scope, bool EmbeddedPayloadOnly, IReadOnlyList<MsiUpgradeRule> UpgradeRules, bool HasUpgradeActions = false);

internal static class MsiEvidence
{
    public static MsiPackageEvidence Read(string path, bool inspectPayload = true)
    {
        Check(MsiOpenDatabaseW(path, IntPtr.Zero, out uint database));
        try
        {
            string Property(string name) => Rows(database, $"SELECT `Value` FROM `Property` WHERE `Property` = '{name}'").SingleOrDefault() ?? "";
            Check(MsiGetSummaryInformationW(database, null, 0, out uint summary));
            string template; int wordCount;
            try { template = Summary(summary, 7).Text; wordCount = Summary(summary, 15).Number; }
            finally { MsiCloseHandle(summary); }
            string architecture = template.Split(';')[0] switch { "Intel" => "x86", "x64" => "x64", "Arm64" => "arm64", _ => throw new InvalidOperationException("MSI platform is unknown or unsupported.") };
            // Dual-purpose packages can select a different context at runtime; defer rather than force properties.
            string scope = Property("ALLUSERS") switch { "1" => "machine", "" => "user", _ => "unknown" };
            bool embedded = false, actions = false;
            var rules = new List<MsiUpgradeRule>();
            if (inspectPayload)
            {
                var cabinets = Rows(database, "SELECT `Cabinet` FROM `Media`");
                bool filesCompressed = QueryRows(database, "SELECT `Attributes` FROM `File`", 1).All(x => x[0] == null || int.TryParse(x[0], out var flags) && (flags & 8192) == 0);
                embedded = (wordCount & 2) != 0 && cabinets.Count > 0 && cabinets.All(x => x.StartsWith('#')) && filesCompressed;
                try
                {
                    var remove = QueryRows(database, "SELECT `Sequence`, `Condition` FROM `InstallExecuteSequence` WHERE `Action` = 'RemoveExistingProducts'", 2);
                    var find = QueryRows(database, "SELECT `Sequence`, `Condition` FROM `InstallExecuteSequence` WHERE `Action` = 'FindRelatedProducts'", 2);
                    actions = remove.Count == 1 && find.Count == 1 && string.IsNullOrWhiteSpace(remove[0][1]) && string.IsNullOrWhiteSpace(find[0][1])
                        && int.TryParse(find[0][0], out int first) && first > 0 && int.TryParse(remove[0][0], out int last) && last > first;
                    var secureProperties = Property("SecureCustomProperties").Split(';');
                    foreach (var row in QueryRows(database, "SELECT `UpgradeCode`, `VersionMin`, `VersionMax`, `Language`, `Attributes`, `Remove`, `ActionProperty` FROM `Upgrade`", 7))
                        if (int.TryParse(row[4], out int flags)) rules.Add(new(row[0] ?? "", row[1], row[2], row[3], flags, row[5],
                            row[6] is string property && Regex.IsMatch(property, "^[A-Z_][A-Z_0-9]*$") && secureProperties.Contains(property, StringComparer.Ordinal)));
                }
                catch (InvalidOperationException) { actions = false; rules.Clear(); }
            }
            return new(Property("ProductName"), Property("ProductVersion"), Property("Manufacturer"), Property("ProductCode"), Property("UpgradeCode"), architecture, scope, embedded, rules, actions);
        }
        finally { MsiCloseHandle(database); }
    }
    public static string? ProductProperty(string product, string name)
    {
        uint size = 0; uint result = MsiGetProductInfoW(product, name, null, ref size);
        if (result is not (0 or 234) || size > 4096) return null;
        var buffer = new StringBuilder((int)size + 1); size++;
        return MsiGetProductInfoW(product, name, buffer, ref size) == 0 ? buffer.ToString() : null;
    }
    private static List<string> Rows(uint database, string query) => QueryRows(database, query, 1).Select(x => x[0] ?? "").ToList();
    private static List<string?[]> QueryRows(uint database, string query, uint columns)
    {
        Check(MsiDatabaseOpenViewW(database, query, out uint view));
        try
        {
            Check(MsiViewExecute(view, 0)); var values = new List<string?[]>();
            while (true)
            {
                uint status = MsiViewFetch(view, out uint record);
                if (status == 259) return values;
                Check(status);
                try
                {
                    var row = new string?[columns];
                    for (uint field = 1; field <= columns; field++)
                    {
                        if (MsiRecordIsNull(record, field)) continue;
                        uint length = 0; status = MsiRecordGetStringW(record, field, null, ref length);
                        if (status is not (0 or 234) || length > 4096) throw new InvalidOperationException("MSI metadata exceeds supported limits.");
                        var text = new StringBuilder((int)length + 1); length++; Check(MsiRecordGetStringW(record, field, text, ref length)); row[field - 1] = text.ToString();
                    }
                    values.Add(row);
                    if (values.Count > 100000) throw new InvalidOperationException("MSI metadata exceeds supported limits.");
                }
                finally { MsiCloseHandle(record); }
            }
        }
        finally { MsiCloseHandle(view); }
    }
    private static (string Text, int Number) Summary(uint summary, uint property)
    {
        uint length = 4096; var text = new StringBuilder(4097);
        Check(MsiSummaryInfoGetPropertyW(summary, property, out _, out var number, out _, text, ref length));
        return (text.ToString(), number);
    }
    private static void Check(uint result) { if (result != 0) throw new InvalidOperationException($"Read-only MSI metadata query failed ({result})."); }
    [DllImport("msi.dll", CharSet = CharSet.Unicode)] private static extern uint MsiOpenDatabaseW(string path, IntPtr persist, out uint handle);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)] private static extern uint MsiGetSummaryInformationW(uint database, string? path, uint updateCount, out uint summary);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)] private static extern uint MsiSummaryInfoGetPropertyW(uint summary, uint property, out uint type, out int number, out System.Runtime.InteropServices.ComTypes.FILETIME time, StringBuilder text, ref uint length);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)] private static extern uint MsiDatabaseOpenViewW(uint database, string query, out uint view);
    [DllImport("msi.dll")] private static extern uint MsiViewExecute(uint view, uint record);
    [DllImport("msi.dll")] private static extern uint MsiViewFetch(uint view, out uint record);
    [DllImport("msi.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool MsiRecordIsNull(uint record, uint field);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)] private static extern uint MsiRecordGetStringW(uint record, uint field, StringBuilder? text, ref uint length);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)] private static extern uint MsiGetProductInfoW(string product, string property, StringBuilder? text, ref uint length);
    [DllImport("msi.dll")] private static extern uint MsiCloseHandle(uint handle);
}
