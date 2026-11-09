using System.Net;
using System.Security.Cryptography;
using System.Text;
using PcDashboard.Core;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.Serialization;

namespace PcDashboard.Infrastructure;

/// <summary>Manual-only bounded typed metadata from Microsoft's public winget-pkgs repository; never downloads installers.</summary>
public sealed class WinGetInstallerManifestProvider
{
    public sealed class ArpEntry
    {
        public string? DisplayName { get; set; }
        public string? Publisher { get; set; }
        public string? DisplayVersion { get; set; }
        public string? ProductCode { get; set; }
        public string? UpgradeCode { get; set; }
    }
    public sealed class Switches
    {
        public string? Silent { get; set; }
        public string? SilentWithProgress { get; set; }
        public string? Custom { get; set; }
        public string? Upgrade { get; set; }
    }
    public sealed class PackageDependency { public string PackageIdentifier { get; set; } = ""; public string? MinimumVersion { get; set; } }
    public sealed class Dependencies
    {
        public List<PackageDependency>? PackageDependencies { get; set; }
        public List<string>? WindowsFeatures { get; set; }
        public List<string>? WindowsLibraries { get; set; }
        public List<string>? ExternalDependencies { get; set; }
        public bool Any => (PackageDependencies?.Count ?? 0) + (WindowsFeatures?.Count ?? 0) + (WindowsLibraries?.Count ?? 0) + (ExternalDependencies?.Count ?? 0) > 0;
    }
    public class Installer
    {
        public string? Architecture { get; set; }
        public string? Scope { get; set; }
        public string? InstallerType { get; set; }
        public string? InstallerUrl { get; set; }
        public string? InstallerSha256 { get; set; }
        public string? ProductCode { get; set; }
        public string? UpgradeBehavior { get; set; }
        public List<ArpEntry>? AppsAndFeaturesEntries { get; set; }
        public Switches? InstallerSwitches { get; set; }
        public Dependencies? Dependencies { get; set; }
    }
    public sealed class Document : Installer
    {
        public string PackageIdentifier { get; set; } = "";
        public string PackageVersion { get; set; } = "";
        public string ManifestType { get; set; } = "";
        public string ManifestVersion { get; set; } = "";
        public List<Installer> Installers { get; set; } = [];
    }
    public sealed record ManifestFile(Document Document, string Sha256);

    public static ManifestFile Parse(string yaml, string expectedId, string expectedVersion)
    {
        if (Encoding.UTF8.GetByteCount(yaml) > 512 * 1024) throw new InvalidOperationException("Installer manifest exceeds its512KiB metadata limit.");
        // Validate the event stream before any object construction: no aliases, anchors, explicit tags, or deep graphs.
        var parser = new Parser(new StringReader(yaml)); int depth = 0, events = 0, documents = 0;
        try
        {
            while (parser.MoveNext())
            {
                if (++events > 25000) throw new InvalidOperationException("Installer manifest has too many nodes.");
                var current = parser.Current;
                if (current is AnchorAlias || current is NodeEvent node && (!node.Anchor.IsEmpty || !node.Tag.IsEmpty)) throw new InvalidOperationException("YAML aliases, anchors and object tags are unsupported.");
                if (current is MappingStart or SequenceStart) { if (++depth > 16) throw new InvalidOperationException("Installer manifest nesting exceeds16levels."); }
                if (current is MappingEnd or SequenceEnd) depth--;
                if (current is DocumentStart && ++documents > 1) throw new InvalidOperationException("A single manifest document is required.");
                if (current is Scalar scalar && scalar.Value.Length > 16384) throw new InvalidOperationException("Installer manifest scalar exceeds supported limits.");
            }
            var document = new DeserializerBuilder().IgnoreUnmatchedProperties().WithDuplicateKeyChecking().WithMaximumRecursion(16).Build().Deserialize<Document>(yaml);
            if (document == null || document.PackageIdentifier != expectedId || document.PackageVersion != expectedVersion
                || document.ManifestType != "installer" || !System.Version.TryParse(document.ManifestVersion, out var schema) || schema.Major != 1 || schema.Minor > 28
                || document.Installers == null || document.Installers.Count is 0 or > 100 || document.Installers.Any(x => x == null))
                throw new InvalidOperationException("Manifest identity, version or installer schema differs from the selected package.");
            foreach (var row in document.Installers.Prepend(document))
                if (row.AppsAndFeaturesEntries?.Any(x => x == null) == true || row.Dependencies?.PackageDependencies?.Any(x => x == null || string.IsNullOrWhiteSpace(x.PackageIdentifier)) == true)
                    throw new InvalidOperationException("Manifest contains missing installer identity or dependency rows.");
            return new(document, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(yaml))));
        }
        catch (YamlException error) { throw new InvalidOperationException("Installer YAML did not pass bounded typed validation.", error); }
    }
    public static string Url(string id, string version)
    {
        WindowsPackageUpdateManager.ValidateCandidate(new(id, id, version, version, "WinGet / winget", "Unknown", DateTimeOffset.UtcNow, false));
        return "https://raw.githubusercontent.com/microsoft/winget-pkgs/master/manifests/" + char.ToLowerInvariant(id[0]) + "/"
            + string.Join('/', id.Split('.').Select(Uri.EscapeDataString)) + "/" + Uri.EscapeDataString(version) + "/" + Uri.EscapeDataString(id) + ".installer.yaml";
    }
    public async Task<ManifestFile?> ReadAsync(string id, string version, CancellationToken cancellationToken)
    {
        try { return await ReadCoreAsync(id, version, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new TimeoutException("Official installer metadata query exceeded its15second budget."); }
        catch (DecoderFallbackException error) { throw new InvalidOperationException("Installer manifest is not valid UTF-8.", error); }
    }
    private async Task<ManifestFile?> ReadCoreAsync(string id, string version, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var response = await client.GetAsync(Url(id, version), HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > 512 * 1024) throw new InvalidOperationException("Installer manifest exceeds512KiB.");
        using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var result = new MemoryStream(); var buffer = new byte[8192]; int count;
        while ((count = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
        {
            if (result.Length + count > 512 * 1024) throw new InvalidOperationException("Installer manifest exceeds512KiB.");
            result.Write(buffer, 0, count);
        }
        return Parse(new UTF8Encoding(false, true).GetString(result.ToArray()), id, version);
    }
    public static IReadOnlyList<Installer> Expand(Document source) => source.Installers.Select(row => new Installer
    {
        Architecture = row.Architecture, Scope = row.Scope ?? source.Scope, InstallerType = row.InstallerType ?? source.InstallerType,
        InstallerUrl = row.InstallerUrl, InstallerSha256 = row.InstallerSha256, ProductCode = row.ProductCode ?? source.ProductCode,
        UpgradeBehavior = row.UpgradeBehavior ?? source.UpgradeBehavior ?? "install", AppsAndFeaturesEntries = row.AppsAndFeaturesEntries ?? source.AppsAndFeaturesEntries,
        InstallerSwitches = row.InstallerSwitches ?? source.InstallerSwitches, Dependencies = row.Dependencies ?? source.Dependencies
    }).ToArray();

    public static PackageManifestEvidence Bind(PackageInstallerMetadata metadata, UpdateCandidate candidate, ManifestFile available, ManifestFile? installed,
        IReadOnlyList<InstalledApp> apps, string? architecture, string? scope, Func<InstalledApp, InstalledMsiIdentity?>? nativeIdentity = null)
    {
        var targets = Expand(available.Document).Where(row => row.InstallerType == metadata.InstallerType && row.InstallerUrl == metadata.InstallerUrl
            && string.Equals(row.InstallerSha256, metadata.InstallerSha256, StringComparison.OrdinalIgnoreCase)
            && (architecture == null || row.Architecture == architecture) && (scope == null || row.Scope == null || row.Scope == scope)).ToArray();
        if (targets.Length == 0 || targets.Select(x => x.Architecture).Distinct().Count() != 1 || targets[0].Architecture is not ("x86" or "x64" or "arm64")) throw new InvalidOperationException("CLI installer bytes do not uniquely match the official architecture/scope manifest.");
        if (targets.Any(x => x.UpgradeBehavior != "install")) throw new InvalidOperationException("The manifest requires a different uninstall/deny workflow.");
        var matches = new List<(InstalledApp App, string Code)>();
        if (installed != null)
            foreach (var old in Expand(installed.Document).Where(x => architecture == null || x.Architecture == architecture))
            {
                var rows = old.AppsAndFeaturesEntries ?? [];
                var codes = rows.Select(x => (Code: x.ProductCode, Version: x.DisplayVersion, Name: x.DisplayName, Publisher: x.Publisher)).ToList();
                if (!string.IsNullOrWhiteSpace(old.ProductCode)) codes.Add((old.ProductCode, null, null, null));
                foreach (var code in codes.Where(x => !string.IsNullOrWhiteSpace(x.Code)))
                foreach (var app in apps.Where(x => x.Id.Split('/').Last().Equals(code.Code, StringComparison.OrdinalIgnoreCase)
                    && x.Version == (code.Version ?? candidate.InstalledVersion) && (code.Name == null || x.Name == code.Name) && (code.Publisher == null || x.Publisher == code.Publisher)))
                    matches.Add((app, code.Code!));
            }
        // Exact display mapping remains supported where native identity verifies it; there is no fuzzy name comparison.
        if (matches.Count == 0 && nativeIdentity != null)
        {
            var families = targets.SelectMany(x => x.AppsAndFeaturesEntries ?? []).Select(x => x.UpgradeCode).Where(x => Guid.TryParse(x, out _)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var app in apps.Where(x => x.Version == candidate.InstalledVersion))
            {
                var identity = families.Count == 0 ? null : nativeIdentity(app);
                if (identity != null && identity.InstallerKind == "msi" && families.Contains(identity.UpgradeCode)
                    && targets.Any(x => x.Architecture == identity.Architecture && (x.Scope == null || x.Scope == identity.Scope))) matches.Add((app, identity.ProductCode));
            }
        }
        if (matches.Count == 0)
            matches.AddRange(apps.Where(app => app.Name == metadata.Name && app.Version == candidate.InstalledVersion && app.Publisher == metadata.Publisher)
                .Select(app => (app, app.Id.Split('/').Last())));
        var unique = matches.DistinctBy(x => x.App.Id).ToArray();
        if (unique.Length != 1) throw new InvalidOperationException("Official installed-version product codes did not identify one exact registered application.");
        var selected = unique[0];
        string registryScope = selected.App.Id.StartsWith("LocalMachine/", StringComparison.Ordinal) ? "machine" : selected.App.Id.StartsWith("CurrentUser/", StringComparison.Ordinal) ? "user" : "Unknown";
        var scoped = targets.Where(x => x.Scope == null || x.Scope == (scope ?? registryScope)).ToArray();
        if (scoped.Length != 1) throw new InvalidOperationException("The exact registry scope did not select one official installer manifest.");
        var target = scoped[0];
        if (target.InstallerType == "inno" && target.Scope is not ("user" or "machine")) throw new InvalidOperationException("An Inno manifest must explicitly declare its default installation scope.");
        var targetEntries = target.AppsAndFeaturesEntries ?? [];
        var targetEntry = targetEntries.Count == 1 ? targetEntries[0] : null;
        if (targetEntries.Count > 1) throw new InvalidOperationException("Multiple target registrations require a separate package-specific plan.");
        string custom = target.InstallerSwitches?.Custom ?? "";
        // Only a known no-launch VS Code task toggle is accepted; arbitrary manifest command strings never run.
        if (custom.Length > 0 && !(candidate.Id == "Microsoft.VisualStudioCode" && custom.Equals("/mergetasks=!runcode", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("The package requires custom installer arguments outside this adapter's reviewed command profile.");
        if (!string.IsNullOrWhiteSpace(target.InstallerSwitches?.Upgrade)) throw new InvalidOperationException("The manifest has vendor-specific upgrade arguments requiring another adapter.");
        return new(target.Architecture!, target.Scope ?? scope ?? "Unknown", selected.Code, selected.App.Name, selected.App.Version, selected.App.Publisher,
            targetEntry?.ProductCode ?? target.ProductCode ?? "", targetEntry?.DisplayName ?? "", targetEntry?.DisplayVersion ?? metadata.Version,
            targetEntry?.Publisher ?? "", target.UpgradeBehavior!, available.Sha256, installed?.Sha256 ?? "Unavailable", custom,
            target.Dependencies?.Any == true ? "Unverified dependencies" : "No declared dependencies");
    }
}
