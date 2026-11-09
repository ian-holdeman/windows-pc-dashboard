using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PcDashboard.Core;

public enum PlanDisposition { Ready, Held, SkippedVersion, RequiresMajorReview, AppInUse, RestartUnknown, VersionUnknown }
public sealed record UpdatePlanItem(UpdateCandidate Candidate, PlanDisposition Disposition, string Reason);
public sealed record ApprovedPlan(string PlanId, string Fingerprint);
public sealed class UpdatePlan
{
    private int consumed;
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public ImmutableArray<UpdatePlanItem> Items { get; }
    public string Fingerprint { get; }
    internal UpdatePlan(IEnumerable<UpdatePlanItem> items)
    {
        Items = items.ToImmutableArray();
        Fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Id + JsonSerializer.Serialize(Items))));
    }
    public ApprovedPlan Approve() => new(Id, Fingerprint);
    public bool Matches(ApprovedPlan approval) => approval.PlanId == Id && approval.Fingerprint == Fingerprint;
    internal bool TryConsume(ApprovedPlan approval) => Matches(approval) && Interlocked.CompareExchange(ref consumed, 1, 0) == 0;
}
public sealed record ActionOutcome(string TargetId, string Outcome, string Detail, bool Changed);
public interface IUpdateActionAdapter
{
    Task<UpdateCandidate?> RevalidateAsync(string id, CancellationToken cancellationToken);
    Task<ActionOutcome> ExecuteAsync(UpdateCandidate candidate, CancellationToken cancellationToken);
    Task<string?> ReadInstalledVersionAsync(string id, CancellationToken cancellationToken);
}
public static class UpdatePolicy
{
    public static UpdatePlan Create(IEnumerable<UpdateCandidate> candidates, IEnumerable<string> selectedIds,
        UserPreferences preferences, IEnumerable<string>? reviewedMajorIds = null)
    {
        var selected = selectedIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var reviewed = (reviewedMajorIds ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var held = preferences.HeldUpdates.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new List<UpdatePlanItem>();
        foreach (var candidate in candidates.Where(x => selected.Contains(x.Id)).DistinctBy(x => x.Id, StringComparer.OrdinalIgnoreCase))
        {
            var disposition = PlanDisposition.Ready;
            var reason = "Sequential update; exact version will be verified. Rollback is not guaranteed.";
            if (held.Contains(candidate.Id)) { disposition = PlanDisposition.Held; reason = "Updates are held for this app."; }
            else if (preferences.SkippedVersions.TryGetValue(candidate.Id, out var version) && version == candidate.AvailableVersion)
            { disposition = PlanDisposition.SkippedVersion; reason = "This available version was skipped."; }
            else if (!KnownVersion(candidate.InstalledVersion) || !KnownVersion(candidate.AvailableVersion))
            { disposition = PlanDisposition.VersionUnknown; reason = "An exact installed/available version could not be established."; }
            else if (candidate.MajorChange && !reviewed.Contains(candidate.Id))
            { disposition = PlanDisposition.RequiresMajorReview; reason = "Major-version change requires explicit review."; }
            else if (candidate.AppInUse) { disposition = PlanDisposition.AppInUse; reason = "App is in use. Close it yourself after saving work."; }
            else if (!candidate.RestartControlled) { disposition = PlanDisposition.RestartUnknown; reason = "Installer restart behavior cannot be reliably controlled; deferred."; }
            result.Add(new(candidate, disposition, reason));
        }
        return new(result);
    }
    private static bool KnownVersion(string value) => !string.IsNullOrWhiteSpace(value)
        && !new[] { "unknown", "n/a", "—" }.Contains(value.Trim(), StringComparer.OrdinalIgnoreCase);

    public static async Task<IReadOnlyList<ActionOutcome>> ExecuteAsync(UpdatePlan plan, ApprovedPlan approval,
        IUpdateActionAdapter adapter, CancellationToken cancellationToken, Action<ActionOutcome>? onItemCompleted = null)
    {
        if (!plan.TryConsume(approval)) throw new InvalidOperationException("Approval does not match this immutable plan or has already been used.");
        var results = new List<ActionOutcome>();
        bool callbackFailed = false;
        void Record(ActionOutcome outcome)
        {
            results.Add(outcome);
            if (onItemCompleted is null || callbackFailed) return;
            try { onItemCompleted(outcome); }
            catch
            {
                callbackFailed = true;
                results[^1] = outcome with { Detail = outcome.Detail + " The outcome callback failed; remaining actions were stopped. This completed result remains in the returned batch." };
            }
        }
        foreach (var item in plan.Items)
        {
            if (callbackFailed)
            { Record(new(item.Candidate.Id, "Skipped", "Not started because the preceding result could not be delivered to the history callback.", false)); continue; }
            if (cancellationToken.IsCancellationRequested)
            { Record(new(item.Candidate.Id, "Cancelled", "No new action started; preceding completed actions remain in this report.", false)); continue; }
            if (item.Disposition != PlanDisposition.Ready)
            { Record(new(item.Candidate.Id, "Deferred", item.Reason, false)); continue; }
            ActionOutcome? completedOutcome = null;
            bool started = false;
            try
            {
                var fresh = await adapter.RevalidateAsync(item.Candidate.Id, cancellationToken);
                if (fresh is null || !fresh.Id.Equals(item.Candidate.Id, StringComparison.OrdinalIgnoreCase) || fresh.Name != item.Candidate.Name || fresh.InstalledVersion != item.Candidate.InstalledVersion
                    || fresh.AvailableVersion != item.Candidate.AvailableVersion || fresh.Source != item.Candidate.Source
                    || fresh.Architecture != item.Candidate.Architecture || fresh.MajorChange != item.Candidate.MajorChange || fresh.InstallerEvidenceId != item.Candidate.InstallerEvidenceId || !fresh.RestartControlled || fresh.AppInUse)
                { Record(new(item.Candidate.Id, "Changed", "Target or installer evidence changed since review; skipped. Create a new plan.", false)); continue; }
                cancellationToken.ThrowIfCancellationRequested();
                // Once an installer starts, cancellation only stops subsequent items. Never claim an installer was rolled back.
                started = true;
                var outcome = await adapter.ExecuteAsync(fresh, CancellationToken.None);
                completedOutcome = outcome;
                if (outcome.Changed)
                {
                    var actual = await adapter.ReadInstalledVersionAsync(fresh.Id, CancellationToken.None);
                    outcome = actual == fresh.AvailableVersion
                        ? outcome with { Outcome = "Verified", Detail = $"Installed version {actual} verified. " + outcome.Detail }
                        : outcome with { Outcome = "Unverified", Detail = "Installer reported a change, but the requested version could not be verified. " + outcome.Detail };
                }
                Record(outcome);
            }
            catch (OperationCanceledException)
            {
                Record(completedOutcome is not null ? completedOutcome with { Outcome = "Unverified", Detail = "The installer returned an outcome, but verification was interrupted. " + completedOutcome.Detail }
                    : new(item.Candidate.Id, started ? "Unverified" : "Cancelled", started ? "Tracking stopped after installer launch; effects are unknown. The dashboard did not claim rollback or hide preceding completed results." : "Cancelled before installation started.", false));
            }
            catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 1223 && completedOutcome is null)
            {
                Record(new(item.Candidate.Id, "Cancelled", "Windows approval was dismissed. No installer start was confirmed; review the application state before retrying.", false));
            }
            catch (Exception e)
            {
                string reason = (e.Message.Length > 1000 ? e.Message[..1000] + "…" : e.Message).Replace('\0', ' ');
                Record(completedOutcome is not null ? completedOutcome with { Outcome = "Unverified", Detail = $"Installer outcome retained; verification failed ({e.GetType().Name}): {reason} " + completedOutcome.Detail }
                    : new(item.Candidate.Id, "Failed", started ? $"Action failed ({e.GetType().Name}): {reason} Installer effects are unknown; verify the current application state before retrying."
                        : $"Action failed before installation started ({e.GetType().Name}): {reason}", false));
            }
        }
        return results;
    }
}

public sealed record StartupSnapshot(string EntryId, string OriginalState, string AppliedState, DateTimeOffset ChangedUtc);
public interface IStartupStateAdapter
{
    string? Read(string entryId);
    /// <summary>Must persist the original state before editing and atomically compare current to expected.</summary>
    bool CompareExchange(string entryId, string expected, string desired, StartupSnapshot backup);
}
public static class StartupPolicy
{
    public static bool CanEdit(StartupEntry entry) => entry.Kind == "Login" && entry.Scope == "Current user"
        && entry.Source == "Registry Run" && !ProtectedName(entry.Name + " " + entry.Command + " " + entry.Publisher);
    public static bool ProtectedName(string text) => new[] { "defender", "malwarebytes", "security", "antivirus", "anti-cheat", "anticheat", "driver", "riot vanguard", "battleye", "easyanticheat" }
        .Any(x => text.Contains(x, StringComparison.OrdinalIgnoreCase));
    public static bool Restore(StartupSnapshot snapshot, IStartupStateAdapter adapter)
    {
        if (adapter.Read(snapshot.EntryId) != snapshot.AppliedState) return false;
        return adapter.CompareExchange(snapshot.EntryId, snapshot.AppliedState, snapshot.OriginalState, snapshot);
    }
}

public sealed record CounterComparison(string DeviceId, long Current, long? Previous, string Status);
public sealed class DeviceCounterTracker
{
    private readonly Dictionary<(string, string), long> previous = [];
    public CounterComparison Compare(string stableDeviceId, string counter, long current)
    {
        if (string.IsNullOrWhiteSpace(stableDeviceId)) return new("unknown", current, null, "Identity unavailable; trend cannot be established");
        var key = (stableDeviceId, counter);
        var had = previous.TryGetValue(key, out var last);
        previous[key] = current;
        return new(stableDeviceId, current, had ? last : null, !had ? "First reading" : current < last
            ? "Counter decreased; reset or rollover, trend unknown" : current == last ? "Unchanged" : "Increased");
    }
}
public static class ProcessIdentity
{
    public static bool Same(ProcessReading first, ProcessReading second) => first.Pid == second.Pid
        && first.StartTimeTicks > 0 && first.StartTimeTicks == second.StartTimeTicks;
    public static double? CpuPercent(long previousCpuTicks, long currentCpuTicks, TimeSpan elapsed, int logicalProcessors,
        bool sameIdentity) => !sameIdentity || elapsed <= TimeSpan.Zero || logicalProcessors < 1 || currentCpuTicks < previousCpuTicks
        ? null : Math.Clamp(100d * (currentCpuTicks - previousCpuTicks) / TimeSpan.TicksPerSecond / elapsed.TotalSeconds / logicalProcessors, 0, 100);
}
