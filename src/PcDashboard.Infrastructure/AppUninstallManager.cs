using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PcDashboard.Core;

namespace PcDashboard.Infrastructure;

public sealed record AppUninstallApproval(string PlanId, string Fingerprint);
public sealed class AppUninstallPlan
{
    private int consumed;
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public InstalledApp App { get; }
    public string Kind { get; }
    public string Consequence { get; }
    public string CommandPreview { get; }
    public string ReviewEvidence { get; }
    public string Fingerprint { get; }
    public PackageProcessCheck? Usage { get; }
    internal MsiUninstallPlan? Msi { get; }
    internal AppxRemovalSnapshot? Package { get; }
    internal InnoUninstallSnapshot? Inno { get; }
    internal long Created { get; }
    internal AppUninstallPlan(InstalledApp app, MsiUninstallPlan? msi, AppxRemovalSnapshot? package, PackageProcessCheck? usage, long created, InnoUninstallSnapshot? inno = null)
    {
        App = app; Msi = msi; Package = package; Usage = usage; Created = created; Inno = inno;
        Kind = msi != null ? "Windows Installer" : inno != null ? "Signed Inno Setup" : "Current-user Appx/MSIX";
        Consequence = msi?.Consequence ?? (inno != null
            ? "Run this publisher's reviewed uninstaller. App settings and app-owned data may be deleted; there is no automatic undo. Save work and close the app. App-file use and exact files are checked before launch, then file locks are released for the vendor: a short local-writer and app-reopen race remains. The Inno engine receives no-restart arguments, but vendor custom code is trusted. Do not reopen the app during removal. Once started, removal is not safely cancellable."
            : "Remove this exact package for your Windows account. App settings and app-owned data may be deleted; there is no automatic undo. Save work and close the app first. Exact package processes and package-file users are checked again immediately before removal. The dashboard never kills a process or restarts Windows. Windows package removal can close an app started during the short check-to-removal race; do not reopen it while removal is running. Once started, removal is not safely cancellable.");
        CommandPreview = msi?.CommandPreview ?? (inno != null ? "\"" + inno.ExecutablePath + "\" /SILENT /NORESTART" : "Windows package API: remove exact current-user package " + package!.PackageFullName);
        ReviewEvidence = inno == null ? "" : $"{inno.Scope} · executable {inno.Architecture}\nVerified signer: {inno.SignerName}\nCertificate SHA-256: {inno.SignerThumbprint}\nExecutable SHA-256: {inno.ExecutableSha256}\nData SHA-256: {inno.DataFile.Sha256}\nMessage SHA-256: {inno.MessageFile?.Sha256 ?? "Absent at review"}\nWindows cached trust evidence; no fresh online revocation claim.";
        if (inno?.PublisherAnchor is { } anchor) ReviewEvidence += $"\nPublisher continuity: {anchor.Path}\nMain executable SHA-256: {anchor.Sha256}\nMain file identity: {anchor.FileIdentity}";
        Fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { Id, App, Kind, package, inno, MsiFingerprint = msi?.Fingerprint, Created }))));
    }
    public AppUninstallApproval Approve() => new(Id, Fingerprint);
    internal bool Consume(AppUninstallApproval approval) => approval.PlanId == Id && approval.Fingerprint == Fingerprint && Interlocked.CompareExchange(ref consumed, 1, 0) == 0;
}

public sealed class AppUninstallManager
{
    private readonly MsiUninstallManager msi;
    private readonly IAppxRemovalBackend appx;
    private readonly IInnoUninstallBackend inno;
    private readonly IClock clock;
    private static readonly SemaphoreSlim Gate = new(1, 1);
    public AppUninstallManager(IAppUninstallBackend? msiBackend = null, IAppxRemovalBackend? appxBackend = null, IClock? clock = null, IInnoUninstallBackend? innoBackend = null)
    { msi = new(msiBackend); appx = appxBackend ?? new WindowsAppxRemovalBackend(); inno = innoBackend ?? new WindowsInnoUninstallBackend(); this.clock = clock ?? new SystemClock(); }
    public bool CanPrepare(InstalledApp app, out string reason)
    {
        if (!app.Id.StartsWith("appx:", StringComparison.Ordinal))
        { if (msi.CanPrepare(app, out reason)) return true; return inno.CanPrepare(app, out reason); }
        try { WindowsAppxRemovalBackend.ValidateFullName(app.Id[5..]); reason = ""; return true; }
        catch (InvalidOperationException e) { reason = e.Message; return false; }
    }
    public async Task<AppUninstallPlan> PrepareAsync(InstalledApp app, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!CanPrepare(app, out var reason)) throw new InvalidOperationException(reason);
        if (!app.Id.StartsWith("appx:", StringComparison.Ordinal))
        {
            if (msi.CanPrepare(app, out _)) return new(app, msi.Prepare(app), null, null, clock.Timestamp);
            var reviewed = await inno.PrepareAsync(app, cancellationToken).ConfigureAwait(false);
            if (reviewed.App != app) throw new InvalidOperationException("The uninstaller review does not match the selected app.");
            return new(app, null, null, null, clock.Timestamp, reviewed);
        }
        var snapshot = await appx.ReadAsync(app.Id[5..], cancellationToken).ConfigureAwait(false);
        if (snapshot == null || snapshot.App != app) throw new InvalidOperationException("The selected package changed since inventory; refresh before reviewing removal.");
        if (!WindowsAppxRemovalBackend.CanRemove(snapshot, out reason)) throw new InvalidOperationException(reason);
        var usage = await appx.CheckUsageAsync(snapshot, cancellationToken).ConfigureAwait(false);
        if (usage.UnresolvedProcesses > 0) throw new InvalidOperationException("Package usage could not be fully checked. Nothing will be removed; use Windows Installed Apps or retry after closing the app.");
        return new(app, null, snapshot, usage, clock.Timestamp);
    }
    public async Task<MsiUninstallResult> ExecuteAsync(AppUninstallPlan plan, AppUninstallApproval approval, bool appsClosedConfirmed, CancellationToken cancellationToken)
    {
        if (!appsClosedConfirmed) return new(false, false, "Not confirmed", "Save work and close the selected app before confirming removal.", false);
        if (!plan.Consume(approval)) return new(false, false, "Rejected", "Approval does not match this exact plan or has already been used.", false);
        if (clock.Elapsed(plan.Created, clock.Timestamp) > TimeSpan.FromMinutes(15)) return new(false, false, "Expired", "Review a fresh removal plan.", false);
        bool acquired = false, started = false, changed = false;
        try
        {
            acquired = await Gate.WaitAsync(0, cancellationToken).ConfigureAwait(false);
            if (!acquired) return new(false, false, "Busy", "Another dashboard removal is running.", false);
            if (plan.Msi != null) return await msi.ExecuteAsync(plan.Msi, plan.Msi.Approve(), appsClosedConfirmed, cancellationToken).ConfigureAwait(false);
            if (plan.Inno != null)
            {
                if (!await inno.RevalidateAsync(plan.Inno, cancellationToken).ConfigureAwait(false)) return new(false, false, "Changed", "The selected app or reviewed vendor uninstaller changed. Nothing was launched.", false);
                cancellationToken.ThrowIfCancellationRequested(); started = true;
                return await inno.ExecuteAsync(plan.Inno).ConfigureAwait(false);
            }
            var package = plan.Package ?? throw new InvalidOperationException("Missing package plan.");
            var current = await appx.ReadAsync(package.PackageFullName, cancellationToken).ConfigureAwait(false);
            if (current != package || !WindowsAppxRemovalBackend.CanRemove(current, out _)) return new(false, false, "Changed", "The package no longer matches the reviewed identity and protection state.", false);
            var usage = await appx.CheckUsageAsync(current, cancellationToken).ConfigureAwait(false);
            if (!usage.Clear) return new(false, false, "In use", "The app or a package file is in use, or usage is unresolved. Save work and close it; nothing was removed.", false);
            cancellationToken.ThrowIfCancellationRequested(); started = true;
            var result = await appx.RemoveAsync(package).ConfigureAwait(false);
            if (!result.Removed) return new(false, false, result.Status, result.Detail, false, result.EffectsUnknown);
            changed = true;
            var after = await appx.ReadAsync(package.PackageFullName, CancellationToken.None).ConfigureAwait(false);
            return after == null ? new(true, true, "Removed", result.Detail, false) : new(false, true, "Unverified", "Windows reported removal, but the package is still registered. Refresh before retrying.", false, true);
        }
        catch (OperationCanceledException) when (!started) { return new(false, false, "Cancelled", "Cancelled before removal started.", false); }
        catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException or TimeoutException or JsonException or System.ComponentModel.Win32Exception or OperationCanceledException)
        { return new(false, changed, started ? "Unverified" : "Failed", "Application removal did not verify (" + error.GetType().Name + "). " + (started ? "Refresh to check possible partial effects." : "No removal was started."), false, started); }
        finally { if (acquired) Gate.Release(); }
    }
}
