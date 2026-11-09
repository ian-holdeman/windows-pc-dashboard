using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PcDashboard.Core;

namespace PcDashboard.Infrastructure;

public sealed record PackageManifestEvidence(string Architecture, string Scope, string InstalledProductCode, string InstalledName,
    string InstalledVersion, string InstalledPublisher, string TargetProductCode, string TargetName, string TargetVersion,
    string TargetPublisher, string UpgradeBehavior, string AvailableManifestHash, string InstalledManifestHash, string AdditionalArguments, string DependencyProof = "");
public sealed record PackageInstallerMetadata(string Id, string Name, string Version, string Publisher,
    string InstallerType, string InstallerUrl, string InstallerSha256, bool HasDependencies, PackageManifestEvidence? Manifest = null);
public sealed record InstalledMsiIdentity(InstalledApp App, string ProductCode, string UpgradeCode,
    string Architecture, string Scope, string LocalPackage, string Language = "", string InstallerKind = "msi", string InstallDirectory = "", string ExecutableEvidence = "");
public sealed record PackageUpdateReview(UpdateCandidate Candidate, bool Eligible, string Reason, string InstallerType,
    string InstallerUrl, string InstallerSha256, string Architecture, string Scope, string Publisher, string Consequences);
public sealed record PackageUpdatePreparation(IReadOnlyList<UpdateCandidate> Candidates, IReadOnlyList<PackageUpdateReview> Reviews);
public interface IPinnedMsiPayload : IDisposable { string Path { get; } }
public interface IWindowsPackageUpdateBackend
{
    Task<bool> IsOfficialSourceAsync(CancellationToken cancellationToken);
    Task<PackageInstallerMetadata> ReadMetadataAsync(UpdateCandidate candidate, string? architecture, string? scope, CancellationToken cancellationToken);
    InstalledMsiIdentity? ReadInstalledIdentity(InstalledApp app);
    Task<IPinnedMsiPayload> StageAsync(PackageInstallerMetadata metadata, InstalledMsiIdentity installed, CancellationToken cancellationToken);
    Task<int> InstallAsync(IPinnedMsiPayload payload);
    Task<string?> ReadInstalledVersionAsync(InstalledMsiIdentity before, string expectedVersion, CancellationToken cancellationToken);
}

/// <summary>Only reviewed, pinned payloads from supported installer profiles with verified installed identity/architecture can execute.</summary>
public sealed class WindowsPackageUpdateManager : IUpdateActionAdapter, IDisposable
{
    private readonly IWindowsPackageUpdateBackend backend;
    private readonly IClock clock;
    private readonly Dictionary<string, Prepared> prepared = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim gate = new(1, 1);
    private bool disposed;
    private volatile bool disposalRequested;
    private sealed class Prepared(UpdateCandidate candidate, PackageInstallerMetadata metadata, InstalledMsiIdentity installed, long created)
    {
        public UpdateCandidate Candidate { get; } = candidate;
        public PackageInstallerMetadata Metadata { get; } = metadata;
        public InstalledMsiIdentity Installed { get; } = installed;
        public long Created { get; } = created;
        public bool AppsClosed { get; set; }
        public bool Consumed { get; set; }
        public IPinnedMsiPayload? Payload { get; set; }
    }
    public const string Consequences = "The exact reviewed installer is downloaded and hash/identity checked only after confirmation. It may show progress and request Windows administrator consent or credentials; declining permission is respected. Fixed Windows Installer or Inno controls suppress restart and automatic app closure. Save work and close the app yourself. Vendor custom actions are still trusted installer code. Dependencies are not installed. An installer already running is not safely cancellable; cancellation stops subsequent items. Rollback and preservation of every app setting are not guaranteed.";
    public WindowsPackageUpdateManager(string? dataDirectory = null, IWindowsPackageUpdateBackend? backend = null, IClock? clock = null)
    {
        this.clock = clock ?? new SystemClock();
        this.backend = backend ?? new WindowsPackageUpdateBackend(dataDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PcDashboard"));
    }

    public async Task<PackageUpdatePreparation> PrepareAsync(IEnumerable<UpdateCandidate> candidates, IReadOnlyList<InstalledApp> inventoryApps, CancellationToken cancellationToken)
    {
        var selected = candidates.DistinctBy(x => x.Id, StringComparer.OrdinalIgnoreCase).ToArray();
        if (selected.Length > 50) throw new InvalidOperationException("Review at most 50 updates in one plan.");
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed || disposalRequested, this);
            foreach (var old in prepared.Values) old.Payload?.Dispose();
            prepared.Clear();
            var reviews = new List<PackageUpdateReview>();
            bool official;
            try { official = await backend.IsOfficialSourceAsync(cancellationToken).ConfigureAwait(false); }
            catch (UpdateInventoryException) { official = false; }
            foreach (var candidate in selected)
            {
                cancellationToken.ThrowIfCancellationRequested();
                PackageInstallerMetadata? metadata = null;
                InstalledMsiIdentity? installed = null;
                string? reason = null;
                try
                {
                    ValidateCandidate(candidate);
                    if (!official) throw new InvalidOperationException("The configured winget source was not verified as Microsoft's official source.");
                    metadata = await backend.ReadMetadataAsync(candidate, null, null, cancellationToken).ConfigureAwait(false);
                    ValidateMetadata(candidate, metadata);
                    var proof = metadata.Manifest;
                    var matches = inventoryApps.Where(app => proof != null
                        ? Equal(app.Id.Split('/').Last(), proof.InstalledProductCode) && Equal(app.Name, proof.InstalledName) && Equal(app.Version, proof.InstalledVersion) && Equal(app.Publisher, proof.InstalledPublisher)
                        : Equal(app.Name, metadata.Name) && Equal(app.Version, candidate.InstalledVersion) && Equal(app.Publisher, metadata.Publisher)).ToArray();
                    if (matches.Length != 1) throw new InvalidOperationException("An exact unique installed name, version and publisher match was not established. No approximate name mapping is used.");
                    if (MsiUninstallManager.Protected(matches[0].Name + " " + matches[0].Publisher))
                        throw new InvalidOperationException("Security, driver and anti-cheat software requires its own vendor workflow.");
                    installed = backend.ReadInstalledIdentity(matches[0]);
                    if (installed == null) throw new InvalidOperationException("The registered installer identity, architecture and scope could not be verified by a supported adapter.");
                    string framework = metadata.InstallerType == "wix" ? "msi" : metadata.InstallerType;
                    if (framework != installed.InstallerKind) throw new InvalidOperationException("A change of installer framework requires a separate vendor workflow.");
                    metadata = await backend.ReadMetadataAsync(candidate, installed.Architecture, installed.Scope, cancellationToken).ConfigureAwait(false);
                    ValidateMetadata(candidate, metadata);
                    if (metadata.InstallerType == "inno") InnoUpdateEvidence.ValidateProfile(metadata, installed);
                    if (metadata.InstallerType == "nullsoft") NotepadPlusPlusUpdateEvidence.ValidateProfile(metadata, installed);
                    if (metadata.Manifest is { } selectedManifest
                        ? selectedManifest.Architecture != installed.Architecture || selectedManifest.Scope != installed.Scope || !Equal(selectedManifest.InstalledProductCode, installed.ProductCode)
                        : !Equal(metadata.Name, installed.App.Name) || !Equal(metadata.Publisher, installed.App.Publisher))
                        throw new InvalidOperationException("The architecture/scope-specific package changed its name or publisher; deferred.");
                    var evidenceId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { candidate.Id, candidate.InstalledVersion, candidate.AvailableVersion, candidate.Source, metadata, installed }))));
                    var ready = candidate with { Name = installed.App.Name, Architecture = installed.Architecture, RestartControlled = true, InstallerEvidenceId = evidenceId };
                    prepared[candidate.Id] = new(ready, metadata, installed, clock.Timestamp);
                    reviews.Add(new(ready, true, "Exact registered identity, installer metadata and architecture/scope verified. The pinned payload is verified again before execution.", metadata.InstallerType, metadata.InstallerUrl, metadata.InstallerSha256, installed.Architecture, installed.Scope, metadata.Publisher,
                        metadata.InstallerType == "nullsoft" ? NotepadPlusPlusUpdateEvidence.Consequences : Consequences));
                    continue;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception e) when (e is InvalidOperationException or IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException or UpdateInventoryException or HttpRequestException or TimeoutException)
                { reason = e.Message; }
                var deferred = candidate with { RestartControlled = false, InstallerEvidenceId = null };
                reviews.Add(new(deferred, false, reason ?? "Installer metadata could not be verified.", metadata?.InstallerType ?? "Unknown", metadata?.InstallerUrl ?? "Unknown", metadata?.InstallerSha256 ?? "Unknown", installed?.Architecture ?? "Unknown", installed?.Scope ?? "Unknown", metadata?.Publisher ?? "Unknown", Consequences));
            }
            return new(reviews.Select(x => x.Candidate).ToArray(), reviews);
        }
        finally { Release(); }
    }

    /// <summary>Call only after the review UI's explicit save-work/closed-apps confirmation.</summary>
    public void ConfirmApplicationsClosed(IEnumerable<UpdateCandidate> candidates)
    {
        if (!gate.Wait(0)) throw new InvalidOperationException("An update operation is already running.");
        try
        {
            ObjectDisposedException.ThrowIf(disposed || disposalRequested, this);
            foreach (var candidate in candidates)
                if (prepared.TryGetValue(candidate.Id, out var item) && item.Candidate == candidate) item.AppsClosed = true;
        }
        finally { Release(); }
    }

    public async Task<UpdateCandidate?> RevalidateAsync(string id, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
        if (disposed || disposalRequested) return null;
        prepared.TryGetValue(id, out var item);
        if (item != null) { item.Payload?.Dispose(); item.Payload = null; }
        if (item == null || item.Consumed || !item.AppsClosed || clock.Elapsed(item.Created, clock.Timestamp) > TimeSpan.FromMinutes(15)) return null;
        if (!await backend.IsOfficialSourceAsync(cancellationToken).ConfigureAwait(false)) return null;
        if (backend.ReadInstalledIdentity(item.Installed.App) != item.Installed) return null;
        var metadata = await backend.ReadMetadataAsync(item.Candidate, item.Installed.Architecture, item.Installed.Scope, cancellationToken).ConfigureAwait(false);
        if (metadata != item.Metadata) return null;
        item.Payload?.Dispose(); item.Payload = null;
        item.Payload = await backend.StageAsync(item.Metadata, item.Installed, cancellationToken).ConfigureAwait(false);
        if (backend.ReadInstalledIdentity(item.Installed.App) != item.Installed) { item.Payload.Dispose(); item.Payload = null; return null; }
        return item.Candidate;
        }
        finally { Release(); }
    }

    public async Task<ActionOutcome> ExecuteAsync(UpdateCandidate candidate, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            prepared.TryGetValue(candidate.Id, out var item);
            if (disposed || disposalRequested || item == null || item.Consumed || !item.AppsClosed || item.Payload == null || item.Candidate != candidate
                || clock.Elapsed(item.Created, clock.Timestamp) > TimeSpan.FromMinutes(15))
                return new(candidate.Id, "Rejected", "No unexpired reviewed and revalidated installer payload is available.", false);
            item.Consumed = true;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (backend.ReadInstalledIdentity(item.Installed.App) != item.Installed) return new(candidate.Id, "Changed", "Installed app changed before launch; skipped.", false);
            int exit = await backend.InstallAsync(item.Payload).ConfigureAwait(false);
            if (exit is 0 or 3010) return new(candidate.Id, "Installed", exit == 3010 ? "Installer completed and reports restart required. The dashboard did not restart the PC. Version verification follows." : "Installer completed; installed-version verification follows.", true);
            if (item.Metadata.InstallerType == "inno" && exit is 2 or 5) return new(candidate.Id, "Cancelled", exit == 5 ? "Inno setup was cancelled during installation; partial effects cannot be ruled out. Refresh before retrying." : "Inno setup was cancelled before installation.", false);
            if (item.Metadata.Id == NotepadPlusPlusUpdateEvidence.PackageId && item.Metadata.InstallerType == "nullsoft" && exit == 5)
                return new(candidate.Id, "In use", "Notepad++ reported a running instance and stopped its silent setup. Close the app and refresh before retrying; the dashboard did not close it.", false);
            return new(candidate.Id, exit is 1602 or 1223 ? "Cancelled" : "Failed", $"Installer returned {exit}; installation was not verified and partial effects cannot be ruled out. No subsequent action is implied.", false);
        }
        finally { item.Payload.Dispose(); item.Payload = null; }
        }
        finally { Release(); }
    }
    public async Task<string?> ReadInstalledVersionAsync(string id, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            prepared.TryGetValue(id, out var item);
            return item == null ? null : await backend.ReadInstalledVersionAsync(item.Installed, item.Candidate.AvailableVersion, cancellationToken).ConfigureAwait(false);
        }
        finally { Release(); }
    }
    public void Dispose()
    {
        disposalRequested = true;
        if (!gate.Wait(0)) { _ = DisposeWhenIdleAsync(); return; } // Never dispose a lease or kill an installer already running.
        Release();
    }
    private async Task DisposeWhenIdleAsync() { await gate.WaitAsync().ConfigureAwait(false); Release(); }
    private void Release()
    {
        if (disposalRequested && !disposed)
        {
            foreach (var item in prepared.Values) { item.Payload?.Dispose(); item.Payload = null; }
            disposed = true;
        }
        gate.Release();
    }
    private static bool Equal(string a, string b) => a.Trim().Equals(b.Trim(), StringComparison.OrdinalIgnoreCase);
    internal static void ValidateCandidate(UpdateCandidate candidate)
    {
        if (candidate.Source != "WinGet / winget" || !Regex.IsMatch(candidate.Id, @"^[A-Za-z0-9][A-Za-z0-9._+\-]{1,199}$")
            || !Regex.IsMatch(candidate.AvailableVersion, @"^[A-Za-z0-9][A-Za-z0-9._+\-]{0,99}$")
            || !Regex.IsMatch(candidate.InstalledVersion, @"^[A-Za-z0-9][A-Za-z0-9._+\-]{0,99}$")
            || Equal(candidate.InstalledVersion, "Unknown") || Equal(candidate.AvailableVersion, "Unknown"))
            throw new InvalidOperationException("Exact known versions from the official winget source are required.");
    }
    internal static void ValidateMetadata(UpdateCandidate candidate, PackageInstallerMetadata metadata)
    {
        if (metadata.Id != candidate.Id || metadata.Version != candidate.AvailableVersion)
            throw new InvalidOperationException("The package identity or version differs from the selected update; refresh and review it again.");
        // WinGet's own manifest implementation classifies Wix as MSI; Burn is the EXE bootstrapper type.
        if (metadata.InstallerType is not ("msi" or "wix" or "inno") && !(metadata.InstallerType == "nullsoft" && metadata.Id == NotepadPlusPlusUpdateEvidence.PackageId))
            throw new InvalidOperationException($"Installer type '{metadata.InstallerType}' requires another vendor adapter. MSI/WiX, signed Inno and the reviewed Notepad++ NSIS profile are supported; other EXE/Burn/NSIS, Store and portable installers remain held.");
        if (metadata.InstallerType == "inno" && metadata.Manifest == null) throw new InvalidOperationException("Inno updates require a matching bounded official installer manifest.");
        if (metadata.InstallerType == "nullsoft") NotepadPlusPlusUpdateEvidence.ValidateMetadata(metadata);
        if (metadata.Id == "Git.Git") throw new InvalidOperationException("Git's vendor installer includes custom process shutdown outside standard Inno no-close controls. Use its vendor workflow after closing work.");
        if (metadata.InstallerType is "inno" or "nullsoft" ? !InnoUpdateEvidence.VersionIncrease(candidate.InstalledVersion, metadata.Version) : !WindowsPackageUpdateBackend.IsMsiVersionIncrease(candidate.InstalledVersion, metadata.Version))
            throw new InvalidOperationException("A verified increase in the first three MSI version fields is required. Unknown, nonnumeric, or fourth-field-only changes need a vendor-specific update workflow.");
        if (metadata.HasDependencies) throw new InvalidOperationException("This package declares dependencies requiring their own verified plan; no dependency installers will be launched.");
        if (metadata.Manifest?.DependencyProof == "Unverified dependencies") throw new InvalidOperationException("Installer manifest dependencies were not verified as already installed.");
        if (!Uri.TryCreate(metadata.InstallerUrl, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.UserInfo.Length != 0 || !Regex.IsMatch(metadata.InstallerSha256, "^[A-Fa-f0-9]{64}$")
            || string.IsNullOrWhiteSpace(metadata.Name) || string.IsNullOrWhiteSpace(metadata.Publisher)) throw new InvalidOperationException("Exact HTTPS URL, SHA-256, application name and publisher evidence are required.");
    }
}
