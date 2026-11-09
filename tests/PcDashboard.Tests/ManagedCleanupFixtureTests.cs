using System.Runtime.InteropServices;
using PcDashboard.Core;
using PcDashboard.Infrastructure;

internal static class ManagedCleanupFixtureTests
{
    public static List<(string Name, bool Passed, string Detail)> Run()
    {
        var results = new List<(string, bool, string)>();
        string root = Path.Combine(Path.GetTempPath(), "PcDashboard-managed-cleanup-fixtures-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        void Assert(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        void Reject(Action action) { try { action(); } catch (Exception error) when (error is InvalidOperationException or ArgumentException) { return; } throw new InvalidOperationException("Unsafe request was accepted."); }
        void Test(string name, Action action)
        {
            try { action(); results.Add(("managed cleanup " + name, true, "Only isolated temporary fixture files and fake app-state probes; no personal file targets.")); }
            catch (Exception error) { results.Add(("managed cleanup " + name, false, error.GetType().Name + ": " + error.Message)); }
        }
        string Folder(string name) { string path = Path.Combine(root, name); Directory.CreateDirectory(path); return path; }
        string FileAt(string directory, string name = "old.log", string contents = "temporary fixture content")
        {
            string path = Path.Combine(directory, name); File.WriteAllText(path, contents);
            File.SetCreationTimeUtc(path, DateTime.UtcNow.AddDays(-3)); File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-2)); return path;
        }
        CleanupCategory Category(string directory, CleanupCategoryKind kind = CleanupCategoryKind.Cache, string id = "fixture", bool guarded = false, string pattern = "*", bool recurse = true) =>
            new(id, "Fixtures", "Fixture cache", "Fixture metadata", "Permanent fixture removal", kind, [new(directory, recurse, false, pattern)], TimeSpan.Zero, guarded, guarded ? "fixture-app" : null);
        ManagedCleanupScan Scan(ManagedCleanupEngine engine, string[]? protection = null, CancellationToken token = default) => engine.ScanAsync(engine.Categories.Select(c => c.Id), protection ?? [], token).GetAwaiter().GetResult();
        IReadOnlyList<ManagedCleanupResult> Execute(ManagedCleanupEngine engine, ManagedCleanupPlan plan, string[]? protection = null, CancellationToken token = default, Action<ManagedCleanupResult>? callback = null) => engine.ExecuteAsync(plan, engine.Approve(plan), protection ?? [], token, callback).GetAwaiter().GetResult();
        try
        {
            Test("bounded scans give later categories a turn", () =>
            {
                string large = Folder("fair-large"), small = Folder("fair-small"), last = Folder("fair-last");
                for (int i = 0; i < 80; i++) FileAt(large, i + ".cache");
                string smallFile = FileAt(small), lastFile = FileAt(last);
                var engine = new ManagedCleanupEngine([Category(large, id: "large"), Category(small, id: "small"), Category(last, id: "last")], maximumCandidates: 8);
                var scan = Scan(engine);
                Assert(scan.LimitReached && scan.Candidates.Count == 8 && scan.Candidates.Any(i => i.Path == smallFile) && scan.Candidates.Any(i => i.Path == lastFile), "Large first category starved later categories or exceeded the shared budget.");
                Assert(scan.Categories.Single(c => c.CategoryId == "large").Status == "Limit reached", "Incomplete category looked complete.");
            });
            Test("wide directories are enumerated lazily within the entry budget", () =>
            {
                string wide = Folder("lazy-wide"), last = Folder("lazy-last");
                for (int i = 0; i < 160; i++) FileAt(wide, i + ".cache");
                string lastFile = FileAt(last);
                var engine = new ManagedCleanupEngine([Category(wide, id: "wide"), Category(last, id: "last")], maximumEntries: 12);
                var scan = Scan(engine);
                Assert(scan.LimitReached && scan.VisitedEntries <= 12 && scan.Candidates.Any(i => i.Path == lastFile) && scan.Candidates.Count > 1, "Directory expansion spent the scan budget before processing candidates.");
            });
            Test("incomplete history cohorts cannot enter a cleanup plan", () =>
            {
                string folder = Folder("limited-history"); string history = FileAt(folder, "History"), journal = FileAt(folder, "History-journal");
                var category = Category(folder, CleanupCategoryKind.BrowsingData) with { Targets = [new(history, false, true), new(journal, false, true)] };
                var engine = new ManagedCleanupEngine([category], maximumCandidates: 1);
                var scan = Scan(engine);
                Assert(scan.LimitReached && scan.Candidates.Count == 0 && scan.Categories.Single().Status == "Blocked" && File.Exists(history) && File.Exists(journal), "Truncated history group retained a deletable subset.");
            });
            Test("preflight retains later application and cookie holds after candidate limit", () =>
            {
                string large = Folder("preflight-large"), blocked = Folder("preflight-blocked"), browser = Folder("preflight-cookies");
                for (int i = 0; i < 6; i++) FileAt(large, i + ".cache");
                string held = FileAt(blocked), cookie = FileAt(browser, "Cookies");
                var cookies = Category(browser, CleanupCategoryKind.BrowsingData, "cookies") with { Targets = [new(cookie, false, true)] };
                var engine = new ManagedCleanupEngine([Category(large, id: "large"), Category(blocked, id: "running", guarded: true), cookies], new FakeGuard { Safe = false }, maximumCandidates: 1);
                var scan = Scan(engine);
                Assert(scan.LimitReached && scan.Candidates.Count == 1 && scan.Categories.Single(c => c.CategoryId == "running").Status == "Blocked"
                    && scan.Categories.Single(c => c.CategoryId == "cookies").Status == "Blocked"
                    && scan.Issues.Any(i => i.CategoryId == "running") && scan.Issues.Any(i => i.CategoryId == "cookies")
                    && File.Exists(held) && File.Exists(cookie), "The candidate cap hid a later application/cookie hold or admitted held files.");
            });
            Test("catalog targets are frozen and browsing-data directories rejected", () =>
            {
                string folder = Folder("frozen"); FileAt(folder);
                var targets = new List<CleanupTarget> { new(folder) };
                var category = Category(folder) with { Targets = targets };
                var engine = new ManagedCleanupEngine([category]); targets.Clear();
                Assert(Scan(engine).Candidates.Count == 1 && engine.Categories[0].Targets.Count == 1, "External target mutation changed the trusted catalog.");
                Reject(() => new ManagedCleanupEngine([Category(folder, CleanupCategoryKind.BrowsingData)]));
                Reject(() => new ManagedCleanupEngine([Category(Path.GetPathRoot(folder)!)]));
            });
            Test("selection is exact immutable and cross-category paths are rejected", () =>
            {
                string one = Folder("selection-one"), two = Folder("selection-two"); string a = FileAt(one), b = FileAt(two);
                var adapter = new FakeDelete(); var engine = new ManagedCleanupEngine([Category(one, id: "one"), Category(two, id: "two")], deletionAdapter: adapter);
                var scan = Scan(engine); var choices = new List<string> { a }; var plan = engine.CreatePlan(scan, ["one"], choices); choices.Add(b);
                Assert(plan.Items.Count == 1 && plan.Items[0].Path == a, "Plan changed with caller selection.");
                Reject(() => engine.CreatePlan(scan, ["one"], [b])); Reject(() => engine.CreatePlan(scan, ["missing"]));
                Assert(Execute(engine, plan).Single().Status == "Deleted" && adapter.Paths.SequenceEqual([a]) && File.Exists(a) && File.Exists(b), "Fake action did not obey the selected subset.");
            });
            Test("scan and approval cannot cross engines or replay", () =>
            {
                string folder = Folder("approval"); FileAt(folder);
                var engine = new ManagedCleanupEngine([Category(folder)], deletionAdapter: new FakeDelete());
                var other = new ManagedCleanupEngine([Category(folder)], deletionAdapter: new FakeDelete());
                var scan = Scan(engine); Reject(() => other.CreatePlan(scan, ["fixture"]));
                var plan = engine.CreatePlan(scan, ["fixture"]); var second = engine.CreatePlan(scan, ["fixture"]); var approval = engine.Approve(plan);
                Reject(() => engine.ExecuteAsync(second, approval, [], default).GetAwaiter().GetResult());
                engine.ExecuteAsync(plan, approval, [], default).GetAwaiter().GetResult();
                Reject(() => engine.ExecuteAsync(plan, approval, [], default).GetAwaiter().GetResult());
            });
            Test("monotonic expiry rejects old scans and approvals despite UTC rollback", () =>
            {
                string folder = Folder("expiry"); FileAt(folder); var clock = new FixtureClock();
                var engine = new ManagedCleanupEngine([Category(folder)], clock: clock, deletionAdapter: new FakeDelete());
                var scan = Scan(engine); var plan = engine.CreatePlan(scan, ["fixture"]); var approval = engine.Approve(plan);
                clock.Advance(601); clock.UtcNow = clock.UtcNow.AddYears(-1);
                Reject(() => engine.CreatePlan(scan, ["fixture"])); Reject(() => engine.ExecuteAsync(plan, approval, [], default).GetAwaiter().GetResult());
            });
            Test("minimum age uses creation as well as last modification", () =>
            {
                string folder = Folder("age"); string old = FileAt(folder, "old.tmp"), recent = FileAt(folder, "new.tmp"), future = FileAt(folder, "future.tmp");
                File.SetCreationTimeUtc(recent, DateTime.UtcNow); File.SetLastWriteTimeUtc(future, DateTime.UtcNow.AddDays(1));
                var engine = new ManagedCleanupEngine([Category(folder, CleanupCategoryKind.TemporaryFiles) with { MinimumAge = TimeSpan.FromHours(24) }]);
                Assert(Scan(engine).Candidates.Select(i => i.Path).SequenceEqual([old]), "Recently created/future-dated temporary files were eligible.");
            });
            Test("exact targets filename glob and shallow recursion stay bounded", () =>
            {
                string folder = Folder("rules"), nested = Path.Combine(folder, "child"); Directory.CreateDirectory(nested);
                string selected = FileAt(folder, "one.tmp"); FileAt(folder, "two.log"); FileAt(nested, "deep.tmp");
                var engine = new ManagedCleanupEngine([Category(folder, pattern: "*.tmp", recurse: false)]);
                Assert(Scan(engine).Candidates.Select(i => i.Path).SequenceEqual([selected]), "Filename or recursion rule was not enforced.");
                var exact = new ManagedCleanupEngine([Category(folder, CleanupCategoryKind.BrowsingData) with { Targets = [new(selected, false, true)] }]);
                Assert(Scan(exact).Candidates.Count == 1, "Exact browsing-data file target was lost.");
            });
            Test("managed cache extension allowance never reaches custom personal files", () =>
            {
                string cache = Folder("image-cache"), custom = Folder("personal-like"); string a = FileAt(cache, "cached.jpg"); FileAt(custom, "saved.jpg");
                Assert(Scan(new([Category(cache)])).Candidates.Single().Path == a, "Managed cached image was incorrectly treated as a personal folder.");
                Assert(Scan(new([Category(custom, CleanupCategoryKind.CustomFiles)])).Candidates.Count == 0, "Custom rule bypassed protected personal file types.");
            });
            Test("explicit protection is retained from scan and newly added before action", () =>
            {
                string folder = Folder("protection"); string file = FileAt(folder); var adapter = new FakeDelete();
                var engine = new ManagedCleanupEngine([Category(folder)], deletionAdapter: adapter);
                Assert(Scan(engine, [file]).Candidates.Count == 0, "Explicit file protection ignored at scan.");
                var plan = engine.CreatePlan(Scan(engine), ["fixture"]);
                Assert(Execute(engine, plan, [folder]).Single().Status == "Skipped" && adapter.Paths.Count == 0, "New protection ignored at execution.");
            });
            Test("changed identity or metadata never reaches deletion adapter", () =>
            {
                string folder = Folder("changed"); string file = FileAt(folder); var adapter = new FakeDelete(); var engine = new ManagedCleanupEngine([Category(folder)], deletionAdapter: adapter);
                var plan = engine.CreatePlan(Scan(engine), ["fixture"]); File.AppendAllText(file, "changed");
                Assert(Execute(engine, plan).Single().Status == "Skipped" && adapter.Paths.Count == 0, "Modified file reached deletion.");
                plan = engine.CreatePlan(Scan(engine), ["fixture"]); File.Move(file, file + ".retained"); FileAt(folder);
                Assert(Execute(engine, plan).Single().Status == "Skipped" && adapter.Paths.Count == 0, "Replacement file reached deletion.");
            });
            Test("busy or unknown applications block scan and execution", () =>
            {
                string folder = Folder("guard"); FileAt(folder); var guard = new FakeGuard { Safe = false }; var adapter = new FakeDelete();
                var engine = new ManagedCleanupEngine([Category(folder, guarded: true)], guard, deletionAdapter: adapter);
                Assert(Scan(engine).Categories.Single().Status == "Blocked", "Busy application was not blocked.");
                Assert(Scan(new([Category(folder, guarded: true)])).Candidates.Count == 0, "Absent process guard was treated as safe.");
                guard.Safe = true; var plan = engine.CreatePlan(Scan(engine), ["fixture"]); guard.Safe = false;
                Assert(Execute(engine, plan).Single().Status == "Skipped" && adapter.Paths.Count == 0, "New app usage was ignored.");
            });
            Test("final application recheck can refuse an already reviewed item", () =>
            {
                string folder = Folder("guard-final"); FileAt(folder); var guard = new FakeGuard(); var adapter = new FakeDelete();
                var engine = new ManagedCleanupEngine([Category(folder, guarded: true)], guard, deletionAdapter: adapter);
                var plan = engine.CreatePlan(Scan(engine), ["fixture"]); guard.OnCheck = count => count < 3;
                Assert(Execute(engine, plan).Single().Status == "Failed" && adapter.Paths.Count == 0, "Final callback failed to detect app restart.");
            });
            Test("scan cancellation and explicit bounds are visible", () =>
            {
                string folder = Folder("limits"); for (int index = 0; index < 5; index++) FileAt(folder, index + ".tmp");
                var engine = new ManagedCleanupEngine([Category(folder)], maximumCandidates: 2);
                var scan = Scan(engine); Assert(scan.LimitReached && scan.Candidates.Count == 2, "Candidate bound not explicit.");
                using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
                scan = Scan(engine, token: cancelled.Token); Assert(scan.Cancelled && scan.Candidates.Count == 0, "Pre-cancelled scan returned ordinary empty success.");
            });
            Test("duplicate selected roots count an identity only once", () =>
            {
                string folder = Folder("duplicates"); FileAt(folder);
                var scan = Scan(new([Category(folder, id: "first"), Category(folder, id: "second")]));
                Assert(scan.Candidates.Count == 1 && scan.Categories.Sum(c => c.CandidateCount) == 1, "Overlapping categories double-counted bytes/actions.");
            });
            Test("read-only system and hard-linked files are excluded", () =>
            {
                string folder = Folder("attributes"); string readOnly = FileAt(folder, "read-only.tmp"), system = FileAt(folder, "system.tmp"), link = FileAt(folder, "linked.tmp");
                File.SetAttributes(readOnly, FileAttributes.ReadOnly); File.SetAttributes(system, FileAttributes.System);
                Assert(CreateHardLinkW(Path.Combine(folder, "alias.tmp"), link, IntPtr.Zero), "Fixture hard link creation failed.");
                try { Assert(Scan(new([Category(folder)])).Candidates.Count == 0, "Unsafe ordinary-file attributes or multiple links were eligible."); }
                finally { File.SetAttributes(readOnly, FileAttributes.Normal); File.SetAttributes(system, FileAttributes.Normal); }
            });
            Test("callback failure preserves completion and stops later work", () =>
            {
                string folder = Folder("callback"); FileAt(folder, "a.tmp"); FileAt(folder, "b.tmp"); var adapter = new FakeDelete(); var engine = new ManagedCleanupEngine([Category(folder)], deletionAdapter: adapter);
                var outcomes = Execute(engine, engine.CreatePlan(Scan(engine), ["fixture"]), callback: _ => throw new IOException("Fixture log unavailable"));
                Assert(outcomes[0].Status == "Deleted" && outcomes[0].Detail.Contains("callback failed") && outcomes[1].Status == "Skipped" && adapter.Paths.Count == 1, "Logging failure lost completion or allowed more actions.");
            });
            Test("mid-batch cancellation preserves prior deletion", () =>
            {
                string folder = Folder("cancel"); FileAt(folder, "a.tmp"); FileAt(folder, "b.tmp"); using var cancellation = new CancellationTokenSource();
                var adapter = new FakeDelete { AfterDelete = cancellation.Cancel }; var engine = new ManagedCleanupEngine([Category(folder)], deletionAdapter: adapter);
                var outcomes = Execute(engine, engine.CreatePlan(Scan(engine), ["fixture"]), token: cancellation.Token);
                Assert(outcomes[0].Status == "Deleted" && outcomes[1].Status == "Cancelled" && adapter.Paths.Count == 1, "Cancellation hid prior completion or allowed another file.");
            });
            Test("unverified removal cannot report reclaimed bytes", () =>
            {
                string folder = Folder("unverified"); FileAt(folder); var adapter = new FakeDelete { Outcome = new(false, false, "Fixture uncertainty", true) };
                var engine = new ManagedCleanupEngine([Category(folder)], deletionAdapter: adapter); var outcome = Execute(engine, engine.CreatePlan(Scan(engine), ["fixture"])).Single();
                Assert(outcome.Status == "Unverified" && outcome.ReclaimedBytesEstimate == 0, "Unverified result claimed successful reclamation.");
            });
            Test("custom rules always recycle and claim no reclaimed space", () =>
            {
                string folder = Folder("custom"); string file = FileAt(folder); var recycler = new FakeRecycle(); var deletion = new FakeDelete();
                var engine = new ManagedCleanupEngine([Category(folder, CleanupCategoryKind.CustomFiles)], deletionAdapter: deletion, recycleAdapter: recycler);
                var outcome = Execute(engine, engine.CreatePlan(Scan(engine), ["fixture"])).Single();
                Assert(outcome.Status == "Recycled" && outcome.ReclaimedBytesEstimate == 0 && recycler.Calls == 1 && deletion.Paths.Count == 0 && File.Exists(file), "Custom rule used permanent cleanup or reported freed bin space.");
            });
            Test("native disposition removes only the temporary reviewed file", () =>
            {
                string folder = Folder("native"); string selected = FileAt(folder, "selected.tmp"), retained = FileAt(folder, "retained.tmp");
                var engine = new ManagedCleanupEngine([Category(folder)]); var plan = engine.CreatePlan(Scan(engine), ["fixture"], [selected]);
                var outcome = Execute(engine, plan).Single();
                Assert(outcome.Status == "Deleted" && !File.Exists(selected) && File.Exists(retained) && Directory.Exists(folder) && outcome.ReclaimedBytesEstimate == plan.Items[0].Bytes, "Native deletion failed or touched the unselected file/directory: " + outcome.Detail);
            });
            Test("native exclusive lease refuses a content writer before disposition", () =>
            {
                string folder = Folder("native-lease"); string selected = FileAt(folder); bool writerBlocked = false; var guard = new FakeGuard();
                var engine = new ManagedCleanupEngine([Category(folder, guarded: true)], guard); var plan = engine.CreatePlan(Scan(engine), ["fixture"]);
                guard.OnCheck = count =>
                {
                    if (count == 3) { try { using var write = new FileStream(selected, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete); } catch (IOException) { writerBlocked = true; } }
                    return true;
                };
                var outcome = Execute(engine, plan).Single(); Assert(writerBlocked && outcome.Status == "Deleted", "Native handle did not exclude writers during final validation: " + outcome.Detail);
            });
            Test("native locked file is preserved", () =>
            {
                string folder = Folder("native-locked"); string selected = FileAt(folder); var engine = new ManagedCleanupEngine([Category(folder)]); var plan = engine.CreatePlan(Scan(engine), ["fixture"]);
                using var reader = new FileStream(selected, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                Assert(Execute(engine, plan).Single().Status == "Skipped" && File.Exists(selected), "File in use was permanently deleted.");
            });
            CleanupCategory Database(string folder) => Category(folder, CleanupCategoryKind.BrowsingData, guarded: true) with
            { Targets = new[] { "History", "History-wal", "History-shm", "History-journal" }.Select(name => new CleanupTarget(Path.Combine(folder, name), false, true)).ToArray() };
            Test("browser database cohort rejects partial selection", () =>
            {
                string folder = Folder("db-selection"); string main = FileAt(folder, "History"); FileAt(folder, "History-wal");
                var engine = new ManagedCleanupEngine([Database(folder)], new FakeGuard()); var scan = Scan(engine);
                Assert(scan.Candidates.Count == 2, "Existing main and sidecar were not analyzed together.");
                Reject(() => engine.CreatePlan(scan, ["fixture"], [main]));
            });
            Test("unsafe database sidecar blocks the entire scan group", () =>
            {
                string folder = Folder("db-readonly"); FileAt(folder, "History"); string wal = FileAt(folder, "History-wal"); File.SetAttributes(wal, FileAttributes.ReadOnly);
                try
                {
                    var scan = Scan(new([Database(folder)], new FakeGuard()));
                    Assert(scan.Candidates.Count == 0 && scan.Categories.Single().Status == "Blocked", "Unsafe sidecar was skipped while main remained eligible.");
                }
                finally { File.SetAttributes(wal, FileAttributes.Normal); }
            });
            Test("new sidecar after analysis blocks deletion of every reviewed database file", () =>
            {
                string folder = Folder("db-new-sidecar"); string main = FileAt(folder, "History"); var engine = new ManagedCleanupEngine([Database(folder)], new FakeGuard());
                var plan = engine.CreatePlan(Scan(engine), ["fixture"]); string wal = FileAt(folder, "History-wal");
                Assert(Execute(engine, plan).All(result => result.Status == "Skipped") && File.Exists(main) && File.Exists(wal), "Late WAL was ignored and main database removed.");
            });
            Test("native database cohort acquires every lease before removing any file", () =>
            {
                string folder = Folder("db-locked"); string main = FileAt(folder, "History"), wal = FileAt(folder, "History-wal"); var engine = new ManagedCleanupEngine([Database(folder)], new FakeGuard());
                var plan = engine.CreatePlan(Scan(engine), ["fixture"]);
                using var reader = new FileStream(wal, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var outcomes = Execute(engine, plan);
                Assert(outcomes.Count == 2 && outcomes.All(result => result.Status == "Failed" && result.ReclaimedBytesEstimate == 0) && File.Exists(main) && File.Exists(wal), "Locking a sidecar still removed the main file.");
            });
            Test("native database commit removes all exact main and sidecar files", () =>
            {
                string folder = Folder("db-commit"); string main = FileAt(folder, "History"), wal = FileAt(folder, "History-wal"), journal = FileAt(folder, "History-journal");
                string bookmarks = FileAt(folder, "Bookmarks"); var engine = new ManagedCleanupEngine([Database(folder)], new FakeGuard());
                var outcomes = Execute(engine, engine.CreatePlan(Scan(engine), ["fixture"]));
                Assert(outcomes.Count == 3 && outcomes.All(result => result.Status == "Deleted") && !File.Exists(main) && !File.Exists(wal) && !File.Exists(journal)
                    && File.Exists(bookmarks) && Directory.Exists(folder), "Exact database group did not commit, or unrelated data was removed: " + string.Join("; ", outcomes.Select(o => o.Detail)));
            });
            Test("database cancellation before commit preserves the complete group", () =>
            {
                string folder = Folder("db-cancel"); string main = FileAt(folder, "History"), wal = FileAt(folder, "History-wal"); using var cancellation = new CancellationTokenSource(); var guard = new FakeGuard();
                var engine = new ManagedCleanupEngine([Database(folder)], guard); var plan = engine.CreatePlan(Scan(engine), ["fixture"]);
                guard.OnCheck = count => { if (count == 3) cancellation.Cancel(); return true; };
                var outcomes = Execute(engine, plan, token: cancellation.Token);
                Assert(outcomes.All(result => result.Status == "Cancelled") && File.Exists(main) && File.Exists(wal), "Cancellation between acquisition and commit removed part of the group.");
            });
            Test("Windows-managed bin paths are excluded from custom rules", () =>
            {
                string folder = Folder("bin-parent"), bin = Path.Combine(folder, "$Recycle.Bin"); Directory.CreateDirectory(bin); FileAt(bin);
                Assert(Scan(new([Category(bin, CleanupCategoryKind.CustomFiles)])).Candidates.Count == 0, "Custom rule reached a Recycle Bin target outside dedicated bin review.");
            });
        }
        finally
        {
            if (!Path.GetFullPath(root).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Fixture cleanup escaped temporary root.");
            Directory.Delete(root, true);
        }
        return results;
    }
    private sealed class FakeDelete : IPermanentCleanupAdapter
    {
        public List<string> Paths { get; } = [];
        public Action? AfterDelete { get; init; }
        public PermanentCleanupOutcome Outcome { get; init; } = new(true, false, "Synthetic adapter confirmed deletion; fixture file intentionally retained.");
        public PermanentCleanupOutcome Delete(ManagedCleanupItem item, Func<bool> revalidate, CancellationToken token)
        {
            if (!revalidate()) return new(false, false, "Final validation refused.");
            Paths.Add(item.Path); AfterDelete?.Invoke(); return Outcome;
        }
    }
    private sealed class FakeRecycle : IRecyclingAdapter
    {
        public int Calls { get; private set; }
        public RecyclingOutcome Recycle(CleanupCandidate item, Func<bool> revalidate, CancellationToken token)
        { if (!revalidate()) return new(false, false, "Fixture revalidation refused"); Calls++; return new(true, false, "Fake recycle; fixture retained."); }
    }
    private sealed class FakeGuard : ICleanupProcessGuard
    {
        public bool Safe { get; set; } = true;
        public Func<int, bool>? OnCheck { get; set; }
        private int count;
        public Task<CleanupProcessCheck> CheckAsync(CleanupCategory category, CancellationToken token) { count++; return Task.FromResult(new CleanupProcessCheck(OnCheck?.Invoke(count) ?? Safe, "Fixture process state")); }
    }
    private sealed class FixtureClock : IClock
    {
        public long Timestamp { get; private set; }
        public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.UtcNow;
        public TimeSpan Elapsed(long earlier, long later) => TimeSpan.FromTicks(later - earlier);
        public void Advance(double seconds) { Timestamp += TimeSpan.FromSeconds(seconds).Ticks; UtcNow += TimeSpan.FromSeconds(seconds); }
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string link, string target, IntPtr security);
}
