using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PcDashboard.Core;

namespace PcDashboard.Infrastructure;

public enum CleanupCategoryKind { TemporaryFiles, Cache, BrowsingData, CustomFiles, ShellHistory }
public sealed record CleanupTarget(string Path, bool Recursive = true, bool ExactFile = false, string IncludePattern = "*");
public sealed record CleanupCategory(string Id, string Group, string Name, string Description, string Consequence,
    CleanupCategoryKind Kind, IReadOnlyList<CleanupTarget> Targets, TimeSpan MinimumAge,
    bool RequiresClosedApplications = false, string? ApplicationKey = null);
public sealed record CleanupProcessCheck(bool Safe, string Detail);
public interface ICleanupProcessGuard { Task<CleanupProcessCheck> CheckAsync(CleanupCategory category, CancellationToken cancellationToken); }
public sealed record ManagedCleanupItem(string CategoryId, string Path, long Bytes, string Identity,
    DateTimeOffset CreationUtc, DateTimeOffset LastWriteUtc, string Action);
public sealed record ManagedCleanupIssue(string CategoryId, string Path, string Reason);
public sealed record ManagedCleanupProgress(string CategoryId, int VisitedEntries, int CandidateCount, long CandidateBytes);
public sealed record ManagedCleanupCategoryScan(string CategoryId, string Status, int CandidateCount, long Bytes, int SkippedCount);
public sealed record ManagedCleanupResult(string CategoryId, string Path, string Status, string Detail, long Bytes, long ReclaimedBytesEstimate = 0);
public sealed record PermanentCleanupOutcome(bool Deleted, bool Cancelled, string Detail, bool Unverified = false);
public interface IPermanentCleanupAdapter
{
    PermanentCleanupOutcome Delete(ManagedCleanupItem item, Func<bool> revalidate, CancellationToken cancellationToken);
}
public interface IPermanentCleanupBatchAdapter : IPermanentCleanupAdapter
{
    IReadOnlyList<PermanentCleanupOutcome> DeleteBatch(IReadOnlyList<ManagedCleanupItem> items, Func<bool> revalidate, CancellationToken cancellationToken);
}

public sealed class ManagedCleanupScan
{
    internal object Owner { get; }
    internal long CreatedTicks { get; }
    internal IReadOnlyList<string> ProtectedPaths { get; }
    public IReadOnlyList<ManagedCleanupItem> Candidates { get; }
    public IReadOnlyList<ManagedCleanupCategoryScan> Categories { get; }
    public IReadOnlyList<ManagedCleanupIssue> Issues { get; }
    public DateTimeOffset CheckedUtc { get; }
    public bool Cancelled { get; }
    public bool LimitReached { get; }
    public int VisitedEntries { get; }
    internal ManagedCleanupScan(object owner, long ticks, DateTimeOffset utc, IEnumerable<string> protection,
        IEnumerable<ManagedCleanupItem> candidates, IEnumerable<ManagedCleanupCategoryScan> categories,
        IEnumerable<ManagedCleanupIssue> issues, bool cancelled, bool limited, int visited)
    {
        Owner = owner; CreatedTicks = ticks; CheckedUtc = utc;
        ProtectedPaths = Array.AsReadOnly(protection.ToArray()); Candidates = Array.AsReadOnly(candidates.ToArray());
        Categories = Array.AsReadOnly(categories.ToArray()); Issues = Array.AsReadOnly(issues.ToArray());
        Cancelled = cancelled; LimitReached = limited; VisitedEntries = visited;
    }
}
public sealed class ManagedCleanupPlan
{
    internal object Owner { get; }
    internal long CreatedTicks { get; }
    internal IReadOnlyList<string> ProtectedPaths { get; }
    public IReadOnlyList<ManagedCleanupItem> Items { get; }
    public IReadOnlyList<CleanupCategory> Categories { get; }
    public DateTimeOffset CreatedUtc { get; }
    public string Fingerprint { get; }
    public long TotalBytes => Items.Sum(item => item.Bytes);
    internal ManagedCleanupPlan(object owner, IClock clock, IEnumerable<ManagedCleanupItem> items, IEnumerable<CleanupCategory> categories, IEnumerable<string> protection)
    {
        Owner = owner; CreatedTicks = clock.Timestamp; CreatedUtc = clock.UtcNow;
        Items = Array.AsReadOnly(items.ToArray()); Categories = Array.AsReadOnly(categories.ToArray()); ProtectedPaths = Array.AsReadOnly(protection.ToArray());
        Fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { CreatedUtc, Items, Categories, ProtectedPaths }))));
    }
}
public sealed class ManagedCleanupApproval
{
    private readonly ManagedCleanupPlan plan;
    private int consumed;
    internal ManagedCleanupApproval(ManagedCleanupPlan plan) => this.plan = plan;
    internal bool Consume(ManagedCleanupPlan target, IClock clock) => ReferenceEquals(plan, target)
        && clock.Elapsed(plan.CreatedTicks, clock.Timestamp) is var elapsed && elapsed >= TimeSpan.Zero && elapsed < TimeSpan.FromMinutes(10)
        && Interlocked.Exchange(ref consumed, 1) == 0;
}

/// <summary>Manual category scans and exact selected-file actions. No directory deletion, wiping, process termination or elevation.</summary>
public sealed class ManagedCleanupEngine
{
    public const int MaximumCandidates = 5000, MaximumEntries = 100000, MaximumIssues = 500;
    private readonly object owner = new();
    private readonly IReadOnlyDictionary<string, CleanupCategory> catalog;
    private readonly ICleanupProcessGuard? processGuard;
    private readonly IPermanentCleanupAdapter permanent;
    private readonly IRecyclingAdapter? recycling;
    private readonly IClock clock;
    private readonly int maximumCandidates, maximumEntries;
    private readonly SemaphoreSlim execution = new(1, 1);
    public IReadOnlyList<CleanupCategory> Categories { get; }

    public ManagedCleanupEngine(IEnumerable<CleanupCategory> categories, ICleanupProcessGuard? processGuard = null,
        IClock? clock = null, IPermanentCleanupAdapter? deletionAdapter = null, IRecyclingAdapter? recycleAdapter = null,
        int maximumCandidates = MaximumCandidates, int maximumEntries = MaximumEntries)
    {
        if (maximumCandidates is < 1 or > MaximumCandidates || maximumEntries is < 1 or > MaximumEntries) throw new ArgumentOutOfRangeException(nameof(maximumCandidates), "Scan limits can only lower the production bounds.");
        this.maximumCandidates = maximumCandidates; this.maximumEntries = maximumEntries;
        var frozen = categories.Take(513).Select(Freeze).ToArray();
        if (frozen.Length > 512 || frozen.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count() != frozen.Length)
            throw new ArgumentException("Cleanup category IDs must be unique and bounded.");
        catalog = new ReadOnlyDictionary<string, CleanupCategory>(frozen.ToDictionary(c => c.Id, StringComparer.Ordinal));
        Categories = Array.AsReadOnly(frozen); this.processGuard = processGuard; this.clock = clock ?? new SystemClock();
        permanent = deletionAdapter ?? new WindowsPermanentCleanupAdapter(); recycling = recycleAdapter;
    }
    private static CleanupCategory Freeze(CleanupCategory category)
    {
        if (string.IsNullOrWhiteSpace(category.Id) || category.Id.Length > 240 || string.IsNullOrWhiteSpace(category.Name)
            || !Enum.IsDefined(category.Kind) || category.MinimumAge < TimeSpan.Zero || category.MinimumAge > TimeSpan.FromDays(3650)
            || category.Targets.Count is 0 or > 128) throw new ArgumentException("Invalid cleanup category.");
        var targets = category.Targets.Select(target =>
        {
            string path = LocalPath(target.Path);
            if (path.Equals(Path.GetPathRoot(path), StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrEmpty(target.IncludePattern) || target.IncludePattern.Length > 160 || target.IncludePattern.IndexOfAny(['/', '\\', ':']) >= 0
                || target.IncludePattern is "." or ".." || category.Kind == CleanupCategoryKind.BrowsingData && !target.ExactFile)
                throw new ArgumentException("Cleanup targets must be narrow local directories or exact files with filename-only patterns; browsing data requires exact files.");
            foreach (string broad in new[] { Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) })
                if (!string.IsNullOrWhiteSpace(broad) && path.Equals(StoragePathPolicy.Canonical(broad), StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("An entire profile or application-data folder cannot be a cleanup category.");
            return target with { Path = path };
        }).ToArray();
        return category with { Targets = Array.AsReadOnly(targets) };
    }
    private static string LocalPath(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("A fully qualified cleanup path is required.");
        string result = StoragePathPolicy.Canonical(path);
        if (result.StartsWith(@"\\", StringComparison.Ordinal) || result.AsSpan(2).Contains(':')) throw new ArgumentException("Network paths and alternate streams are excluded.");
        return result;
    }
    private CleanupCategory[] SelectCategories(IEnumerable<string> ids)
    {
        var selected = ids.Distinct(StringComparer.Ordinal).Take(513).ToArray();
        if (selected.Length > 512 || selected.Any(id => !catalog.ContainsKey(id))) throw new ArgumentException("Every selected category must belong to this discovered catalog.");
        return selected.Select(id => catalog[id]).ToArray();
    }
    public Task<ManagedCleanupScan> ScanAsync(IEnumerable<string> categoryIds, IEnumerable<string> protectedPaths,
        CancellationToken cancellationToken, IProgress<ManagedCleanupProgress>? progress = null)
    {
        var selected = SelectCategories(categoryIds); var protection = protectedPaths.Select(LocalPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return Task.Run(() => Scan(selected, protection, cancellationToken, progress));
    }
    private async Task<ManagedCleanupScan> Scan(CleanupCategory[] selected, string[] protection, CancellationToken token, IProgress<ManagedCleanupProgress>? progress)
    {
        var items = new List<ManagedCleanupItem>(); var reports = new List<ManagedCleanupCategoryScan>(); var issues = new List<ManagedCleanupIssue>();
        var scanPolicies = new ScanPolicies(protection);
        var identities = new HashSet<string>(StringComparer.Ordinal); int visited = 0; long total = 0; bool limited = false;
        long began = clock.Timestamp; var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var cursors = selected.Select(c => new CleanupScanCursor(c)).ToArray();
        void Issue(CleanupScanCursor cursor, string path, string reason)
        { cursor.Skipped++; if (issues.Count < MaximumIssues) issues.Add(new(cursor.Category.Id, path, reason)); }
        try
        {
            // Preflight each category, then visit one entry per category per round. Large early
            // caches cannot spend the entire candidate budget before later apps are considered.
            foreach (var cursor in cursors)
            {
                if (token.IsCancellationRequested) break;
                if (elapsed.Elapsed > TimeSpan.FromSeconds(60)) { limited = true; break; }
                if (BrowserCookieFiles.IsCookieCategory(cursor.Category))
                { cursor.State = "Blocked"; Issue(cursor, "", "Cookie records require the cookie-controls workflow; whole-file cookie deletion is disabled."); continue; }
                CleanupProcessCheck guard;
                try { guard = await Guard(cursor.Category, token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                cursor.State = guard.Safe ? "Scanning" : "Blocked";
                if (!guard.Safe) Issue(cursor, "", guard.Detail);
            }
            while (!token.IsCancellationRequested && !limited && cursors.Any(c => c.State == "Scanning"))
            foreach (var cursor in cursors.Where(c => c.State == "Scanning"))
            {
                if (token.IsCancellationRequested) break;
                if (visited >= maximumEntries || elapsed.Elapsed > TimeSpan.FromSeconds(60) || items.Count >= maximumCandidates) { limited = true; break; }
                if (!cursor.TryNext((path, reason) => Issue(cursor, path, reason), out var current)) { cursor.State = "Complete"; continue; }
                visited++; var category = cursor.Category;
                try
                {
                    if (!Allowed(category, current.Target, current.Path, protection, out var reason, scanPolicies)) { Issue(cursor, current.Path, reason); continue; }
                    var attrs = File.GetAttributes(current.Path);
                    if ((attrs & FileAttributes.Directory) != 0)
                    {
                        if (current.Target.ExactFile) { Issue(cursor, current.Path, "Expected a file, found a directory"); continue; }
                        if (current.Depth > 0 && (!current.Target.Recursive || current.Depth > 64)) { Issue(cursor, current.Path, "Subdirectory outside selected recursion depth"); continue; }
                        if (cursors.Sum(c => c.OpenDirectories) >= 256)
                        { cursor.State = "Limit reached"; Issue(cursor, current.Path, "Directory traversal limit reached; select fewer categories or a narrower custom folder."); cursor.Dispose(); continue; }
                        cursor.Descend(current); continue;
                    }
                    if (!FileSystemName.MatchesSimpleExpression(current.Target.IncludePattern, Path.GetFileName(current.Path), true)) { Issue(cursor, current.Path, "Filename does not match the reviewed category rule"); continue; }
                    var actual = StorageFileIdentity.Read(current.Path);
                    if (!Eligible(actual, category, current.Path, out reason)) { Issue(cursor, current.Path, reason); continue; }
                    if (!Allowed(category, current.Target, actual.FinalPath, protection, out reason, scanPolicies)) { Issue(cursor, current.Path, reason); continue; }
                    if (!identities.Add(actual.Identity)) { Issue(cursor, current.Path, "Already included by another selected target"); continue; }
                    var item = new ManagedCleanupItem(category.Id, actual.FinalPath, actual.Length, actual.Identity, actual.CreationUtc, actual.LastWriteUtc,
                        category.Kind == CleanupCategoryKind.CustomFiles ? "Recycle" : "Permanently delete");
                    items.Add(item); total += item.Bytes;
                }
                catch (Exception error) when (current.Target.ExactFile && error is FileNotFoundException or DirectoryNotFoundException) { /* Missing known sidecars are part of the exact target contract. */ }
                catch (Exception error) when (FileFailure(error)) { Issue(cursor, current.Path, Failure(error)); }
                if (visited % 100 == 0) progress?.Report(new(category.Id, visited, items.Count, total));
            }
        }
        finally { foreach (var cursor in cursors) cursor.Dispose(); }
        foreach (var cursor in cursors)
        {
            var category = cursor.Category;
            var found = items.Where(i => i.CategoryId == category.Id).ToArray();
            bool incomplete = cursor.State is not ("Complete" or "Blocked");
            bool cohortBlocked = cursor.State != "Blocked" && category.Kind == CleanupCategoryKind.BrowsingData && (incomplete || !ValidateCohort(category, found, protection));
            if (cohortBlocked)
            {
                foreach (var item in found) { total -= item.Bytes; identities.Remove(item.Identity); }
                items.RemoveAll(i => i.CategoryId == category.Id); found = [];
                Issue(cursor, "", "Browser data group is incomplete, unsafe, inaccessible or changed. The whole group is blocked; analyze that category separately.");
            }
            string state = token.IsCancellationRequested && incomplete ? "Cancelled" : cursor.State == "Blocked" || cohortBlocked ? "Blocked"
                : incomplete ? "Limit reached" : cursor.Skipped > 0 ? "Partial" : "Ready";
            reports.Add(new(category.Id, state, found.Length, found.Sum(i => i.Bytes), cursor.Skipped));
            progress?.Report(new(category.Id, visited, items.Count, total));
        }
        limited |= cursors.Any(c => c.State == "Limit reached");
        return new(owner, began, clock.UtcNow, protection, items, reports, issues, token.IsCancellationRequested, limited, visited);
    }
    private readonly record struct CleanupScanEntry(string Path, CleanupTarget Target, int Depth);
    private sealed class CleanupScanCursor(CleanupCategory category) : IDisposable
    {
        private readonly Stack<(CleanupScanEntry Parent, IEnumerator<string> Children)> directories = new();
        private int nextTarget;
        public CleanupCategory Category { get; } = category;
        public string State { get; set; } = "Not started";
        public int Skipped { get; set; }
        public int OpenDirectories => directories.Count;
        public bool TryNext(Action<string, string> issue, out CleanupScanEntry entry)
        {
            while (directories.TryPeek(out var directory))
            {
                try
                {
                    if (directory.Children.MoveNext()) { entry = new(directory.Children.Current, directory.Parent.Target, directory.Parent.Depth + 1); return true; }
                }
                catch (Exception error) when (FileFailure(error)) { issue(directory.Parent.Path, Failure(error)); }
                directories.Pop().Children.Dispose();
            }
            if (nextTarget < Category.Targets.Count) { var target = Category.Targets[nextTarget++]; entry = new(target.Path, target, 0); return true; }
            entry = default; return false;
        }
        public void Descend(CleanupScanEntry parent) => directories.Push((parent, Directory.EnumerateFileSystemEntries(parent.Path).GetEnumerator()));
        public void Dispose() { while (directories.TryPop(out var directory)) directory.Children.Dispose(); }
    }
    public ManagedCleanupPlan CreatePlan(ManagedCleanupScan scan, IEnumerable<string> selectedCategoryIds, IEnumerable<string>? selectedFilePaths = null)
    {
        if (!ReferenceEquals(scan.Owner, owner) || clock.Elapsed(scan.CreatedTicks, clock.Timestamp) is var age && (age < TimeSpan.Zero || age >= TimeSpan.FromMinutes(10)))
            throw new InvalidOperationException("This scan is expired or belongs to another cleanup catalog. Analyze again.");
        var categories = SelectCategories(selectedCategoryIds);
        var ids = categories.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        if (ids.Any(id => !scan.Categories.Any(c => c.CategoryId == id))) throw new ArgumentException("Selected category was not analyzed.");
        var paths = selectedFilePaths?.Select(LocalPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var items = scan.Candidates.Where(item => ids.Contains(item.CategoryId) && (paths == null || paths.Contains(item.Path))).OrderBy(i => i.CategoryId, StringComparer.Ordinal).ThenBy(i => i.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        if (paths != null && items.Length != paths.Count) throw new ArgumentException("Every selected file must be in the selected categories of this exact scan.");
        foreach (var category in categories.Where(c => c.Kind == CleanupCategoryKind.BrowsingData))
        {
            int count = items.Count(item => item.CategoryId == category.Id);
            if (count != 0 && count != scan.Candidates.Count(item => item.CategoryId == category.Id))
                throw new InvalidOperationException("Browser data files form one reviewed group. Select all analyzed files of that category or exclude the category.");
        }
        return new(owner, clock, items, categories, scan.ProtectedPaths);
    }
    public ManagedCleanupApproval Approve(ManagedCleanupPlan plan)
    {
        if (!ReferenceEquals(plan.Owner, owner) || plan.Items.Count == 0) throw new InvalidOperationException("Review at least one exact file from this cleanup engine.");
        return new(plan);
    }
    public async Task<IReadOnlyList<ManagedCleanupResult>> ExecuteAsync(ManagedCleanupPlan plan, ManagedCleanupApproval approval,
        IEnumerable<string> currentProtectedPaths, CancellationToken cancellationToken, Action<ManagedCleanupResult>? onItemCompleted = null)
    {
        var protection = currentProtectedPaths.Concat(plan.ProtectedPaths).Select(LocalPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        await execution.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(plan.Owner, owner) || !approval.Consume(plan, clock)) throw new InvalidOperationException("Cleanup approval is expired, used or for another exact plan. Review again.");
            return await Task.Run(async () =>
            {
                var results = new List<ManagedCleanupResult>(); bool callbackFailed = false;
                var completedCohorts = new HashSet<string>(StringComparer.Ordinal);
                void Record(ManagedCleanupResult result)
                {
                    results.Add(result);
                    if (onItemCompleted == null || callbackFailed) return;
                    try { onItemCompleted(result); }
                    catch { callbackFailed = true; results[^1] = result with { Detail = result.Detail + " History callback failed; further actions stopped. This result remains in the returned batch." }; }
                }
                foreach (var item in plan.Items)
                {
                    if (completedCohorts.Contains(item.CategoryId)) continue;
                    if (callbackFailed || cancellationToken.IsCancellationRequested)
                    { Record(new(item.CategoryId, item.Path, callbackFailed ? "Skipped" : "Cancelled", "Not started; preceding completed actions remain completed.", item.Bytes)); continue; }
                    var category = catalog[item.CategoryId];
                    try
                    {
                        if (category.Kind == CleanupCategoryKind.BrowsingData)
                        {
                            completedCohorts.Add(category.Id);
                            var cohort = plan.Items.Where(i => i.CategoryId == category.Id).ToArray();
                            bool CohortReady() => !cancellationToken.IsCancellationRequested && ValidateCohort(category, cohort, protection)
                                && Guard(category, cancellationToken).GetAwaiter().GetResult().Safe;
                            if (!CohortReady() || permanent is not IPermanentCleanupBatchAdapter batch)
                            {
                                foreach (var member in cohort) Record(new(member.CategoryId, member.Path, "Skipped", "Browser data group or application state changed, a new sidecar appeared, or group preparation is unsupported. Nothing in this group was started; analyze again.", member.Bytes));
                                continue;
                            }
                            IReadOnlyList<PermanentCleanupOutcome> outcomes;
                            try
                            {
                                outcomes = batch.DeleteBatch(Array.AsReadOnly(cohort), CohortReady, cancellationToken);
                                if (outcomes.Count != cohort.Length) throw new InvalidOperationException("Missing browser group outcomes.");
                            }
                            catch (OperationCanceledException) { outcomes = cohort.Select(_ => new PermanentCleanupOutcome(false, true, "Browser group cancelled before its commit.")).ToArray(); }
                            catch (Exception error) when (FileFailure(error)) { outcomes = cohort.Select(_ => new PermanentCleanupOutcome(false, false, "Browser group adapter did not return complete verified outcomes; inspect this profile before retrying. " + Failure(error), true)).ToArray(); }
                            for (int index = 0; index < cohort.Length; index++)
                            {
                                var member = cohort[index]; var outcome = outcomes[index];
                                Record(new(member.CategoryId, member.Path, outcome.Deleted ? "Deleted" : outcome.Cancelled ? "Cancelled" : outcome.Unverified ? "Unverified" : "Failed", outcome.Detail, member.Bytes, outcome.Deleted ? member.Bytes : 0));
                            }
                            continue;
                        }
                        var guard = await Guard(category, cancellationToken).ConfigureAwait(false);
                        if (!guard.Safe) { Record(new(item.CategoryId, item.Path, "Skipped", guard.Detail, item.Bytes)); continue; }
                        bool Revalidate() => !cancellationToken.IsCancellationRequested && RevalidateItem(item, category, protection)
                            && Guard(category, cancellationToken).GetAwaiter().GetResult().Safe;
                        if (!RevalidateItem(item, category, protection)) { Record(new(item.CategoryId, item.Path, "Skipped", "File, age, protection or selected rule changed; analyze again.", item.Bytes)); continue; }
                        if (category.Kind == CleanupCategoryKind.CustomFiles)
                        {
                            var target = category.Targets.First(t => Matches(t, item.Path));
                            var candidate = new CleanupCandidate(item.Path, item.Bytes, category.Name, category.Consequence, item.Identity, item.CreationUtc, item.LastWriteUtc);
                            var oldScan = new StorageScanReport(target.ExactFile ? Path.GetDirectoryName(target.Path)! : target.Path, [candidate], [], [], [], false, false, 1, item.Bytes, clock.UtcNow);
                            var oldPlan = CleanupReviewPlan.Create(oldScan, [item.Path]);
                            var executor = new RecyclingActionExecutor(new GuardedRecycler(recycling ?? new WindowsRecycleBinAdapter(), Revalidate));
                            var outcome = (await executor.ExecuteAsync(oldPlan, executor.Approve(oldPlan), protection, cancellationToken).ConfigureAwait(false)).Single();
                            Record(new(item.CategoryId, item.Path, outcome.Status, outcome.Detail, item.Bytes));
                        }
                        else
                        {
                            var outcome = permanent.Delete(item, Revalidate, cancellationToken);
                            Record(new(item.CategoryId, item.Path, outcome.Deleted ? "Deleted" : outcome.Cancelled ? "Cancelled" : outcome.Unverified ? "Unverified" : "Failed", outcome.Detail, item.Bytes, outcome.Deleted ? item.Bytes : 0));
                        }
                    }
                    catch (OperationCanceledException) { Record(new(item.CategoryId, item.Path, "Cancelled", "Cancelled before verified completion.", item.Bytes)); }
                    catch (Exception error) when (FileFailure(error)) { Record(new(item.CategoryId, item.Path, "Skipped", Failure(error), item.Bytes)); }
                }
                return (IReadOnlyList<ManagedCleanupResult>)results.AsReadOnly();
            }).ConfigureAwait(false);
        }
        finally { execution.Release(); }
    }
    private sealed class GuardedRecycler(IRecyclingAdapter inner, Func<bool> guard) : IRecyclingAdapter
    {
        public RecyclingOutcome Recycle(CleanupCandidate item, Func<bool> revalidate, CancellationToken cancellationToken) => inner.Recycle(item, () => guard() && revalidate(), cancellationToken);
    }
    private async Task<CleanupProcessCheck> Guard(CleanupCategory category, CancellationToken token)
    {
        if (!category.RequiresClosedApplications) return new(true, "No application closure requirement.");
        if (processGuard == null) return new(false, "Application state cannot be checked; close the app and use a supported category.");
        try { return await processGuard.CheckAsync(category, token).WaitAsync(TimeSpan.FromSeconds(3), token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return new(false, "Application check cancelled."); }
        catch (Exception error) when (error is TimeoutException or IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception)
        { return new(false, "Application state could not be verified; nothing was cleaned."); }
    }
    private bool RevalidateItem(ManagedCleanupItem item, CleanupCategory category, string[] protection)
    {
        var target = category.Targets.FirstOrDefault(t => Matches(t, item.Path));
        if (target == null || !Allowed(category, target, item.Path, protection, out _) || !FileSystemName.MatchesSimpleExpression(target.IncludePattern, Path.GetFileName(item.Path), true)) return false;
        var actual = StorageFileIdentity.Read(item.Path);
        return Eligible(actual, category, item.Path, out _) && actual.Identity == item.Identity && actual.Length == item.Bytes
            && actual.CreationUtc == item.CreationUtc && actual.LastWriteUtc == item.LastWriteUtc;
    }
    private bool ValidateCohort(CleanupCategory category, IReadOnlyList<ManagedCleanupItem> items, string[] protection)
    {
        try
        {
            if (items.Any(item => !RevalidateItem(item, category, protection))) return false;
            var paths = items.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var target in category.Targets)
            {
                if (!target.ExactFile) return false;
                if (paths.Contains(target.Path)) continue;
                try { _ = StorageFileIdentity.Read(target.Path); return false; }
                catch (Win32Exception error) when (error.NativeErrorCode is 2 or 3) { }
            }
            return true;
        }
        catch (Exception error) when (FileFailure(error)) { return false; }
    }
    private bool Eligible(StorageFileIdentity actual, CleanupCategory category, string path, out string reason)
    {
        if (!actual.FinalPath.Equals(StoragePathPolicy.Canonical(path), StringComparison.OrdinalIgnoreCase) || actual.LinkCount != 1
            || StoragePathPolicy.UnsafeAttributes(actual.Attributes) || (actual.Attributes & (FileAttributes.Directory | FileAttributes.System | FileAttributes.ReadOnly)) != 0)
        { reason = "File is linked, cloud-managed, read-only, system-owned or no longer at the selected path"; return false; }
        var newest = actual.LastWriteUtc > actual.CreationUtc ? actual.LastWriteUtc : actual.CreationUtc;
        if (newest > clock.UtcNow || clock.UtcNow - newest < category.MinimumAge)
        { reason = "File is newer than the selected minimum age or has a future timestamp"; return false; }
        reason = ""; return true;
    }
    private static bool Matches(CleanupTarget target, string path) => target.ExactFile ? target.Path.Equals(path, StringComparison.OrdinalIgnoreCase)
        : StoragePathPolicy.Contains(target.Path, path) && (target.Recursive || target.Path.Equals(Path.GetDirectoryName(path), StringComparison.OrdinalIgnoreCase));
    private sealed class ScanPolicies(string[] protection)
    {
        private readonly string[] customProtection = protection.Concat(StorageScanner.DefaultProtectedPaths()).ToArray();
        private readonly Dictionary<CleanupTarget, StoragePathPolicy> custom = new();
        internal string[] ManagedProtection { get; } = ManagedProtectedPaths(protection).Select(StoragePathPolicy.Canonical).ToArray();
        internal StoragePathPolicy Custom(CleanupTarget target)
        {
            if (!custom.TryGetValue(target, out var policy)) custom[target] = policy = new StoragePathPolicy(target.ExactFile ? Path.GetDirectoryName(target.Path)! : target.Path, customProtection, true);
            return policy;
        }
    }
    private static IEnumerable<string> ManagedProtectedPaths(string[] protection) => protection.Concat(new[] {
        Environment.GetFolderPath(Environment.SpecialFolder.Windows), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
        Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), AppContext.BaseDirectory,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PcDashboard") }).Where(p => !string.IsNullOrWhiteSpace(p));
    private static bool Allowed(CleanupCategory category, CleanupTarget target, string path, string[] protection, out string reason, ScanPolicies? scanPolicies = null)
    {
        path = StoragePathPolicy.Canonical(path);
        if (BrowserCookieFiles.IsDatabaseOrSidecar(path)) { reason = "Cookie databases require selective cookie controls; custom or cache rules cannot remove the whole file"; return false; }
        if (!target.ExactFile && !StoragePathPolicy.ContainsCanonical(target.Path, path) || target.ExactFile && !target.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) { reason = "Outside the exact category target"; return false; }
        for (string? ancestor = path; ancestor != null; ancestor = Path.GetDirectoryName(ancestor))
            if (Path.GetFileName(ancestor).Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(ancestor).Equals("System Volume Information", StringComparison.OrdinalIgnoreCase))
            { reason = "Windows-managed storage requires its dedicated workflow"; return false; }
        if (category.Kind is CleanupCategoryKind.CustomFiles or CleanupCategoryKind.TemporaryFiles)
            return (scanPolicies?.Custom(target) ?? new StoragePathPolicy(target.ExactFile ? Path.GetDirectoryName(target.Path)! : target.Path, protection.Concat(StorageScanner.DefaultProtectedPaths()), true)).Allows(path, out reason);
        var denied = scanPolicies?.ManagedProtection ?? ManagedProtectedPaths(protection).Select(StoragePathPolicy.Canonical).ToArray();
        if (denied.Any(p => StoragePathPolicy.ContainsCanonical(p, path))) { reason = "Protected location"; return false; }
        for (string? cursor = path; cursor != null; cursor = Path.GetDirectoryName(cursor))
        {
            var attributes = File.GetAttributes(cursor);
            if (StoragePathPolicy.UnsafeAttributes(attributes)) { reason = "Link, reparse point or offline/cloud placeholder in path"; return false; }
            if ((attributes & FileAttributes.Directory) != 0 && new[] { ".git", ".hg", ".svn" }.Any(marker => Directory.Exists(Path.Combine(cursor, marker)) || File.Exists(Path.Combine(cursor, marker))))
            { reason = "Development repository is protected"; return false; }
        }
        reason = ""; return true;
    }
    private static bool FileFailure(Exception error) => error is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException or NotSupportedException;
    private static string Failure(Exception error) => error switch
    {
        Win32Exception native => $"Windows could not access or lock this exact file (error {native.NativeErrorCode}); skipped.",
        UnauthorizedAccessException => "Access denied; no elevation attempted.",
        IOException => "File or ancestor is missing, locked or changed; skipped.",
        _ => error.Message.Length <= 500 ? error.Message : error.Message[..500]
    };
}
