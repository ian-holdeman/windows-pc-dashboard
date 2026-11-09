using System.Text;
using System.Text.Json;
using PcDashboard.Infrastructure;

public static class BrowserCookieControlsFixtureTests
{
    public static async Task<List<(string Name, bool Passed, string Detail)>> RunAsync()
    {
        var results = new List<(string, bool, string)>();
        async Task Test(string name, Func<Task> body)
        {
            try { await body(); results.Add(("Cookie controls " + name, true, "Generated controls/files and injected recycler only; no real browser data accessed.")); }
            catch (Exception error) { results.Add(("Cookie controls " + name, false, error.Message)); }
        }
        static void Check(bool condition, string detail) { if (!condition) throw new InvalidOperationException(detail); }
        static byte[] Envelope(int version, BrowserCookieOptions? options) => JsonSerializer.SerializeToUtf8Bytes(new { Version = version, Options = options });
        static void MustReject(Action action)
        {
            try { action(); }
            catch (ArgumentException) { return; }
            throw new InvalidOperationException("Invalid cookie controls were accepted.");
        }

        await Test("new profile has usable defaults without writing a file", () =>
        {
            using var fixture = new Fixture(); var store = new BrowserCookieOptionsStore(fixture.Controls);
            var options = store.Load();
            Check(options.Range == BrowserCookieRange.AllTime && options.KeepDomains.Count == 0, "Fresh controls have unexpected defaults.");
            Check(store.HasUsableOptions && store.IsPersistent && store.LastNotice is null, "A new writable profile was treated as corrupt or session-only.");
            Check(!File.Exists(store.CachePath), "Reading defaults wrote a controls file or approval.");
            return Task.CompletedTask;
        });
        await Test("normalized keep domains and time range survive a fresh store", () =>
        {
            using var fixture = new Fixture(); var store = new BrowserCookieOptionsStore(fixture.Controls);
            Check(store.Save(new(BrowserCookieRange.Last7Days, [" Example.COM ", ".sub.Example.COM.", "example.com"])), "Valid controls were not saved.");
            var fresh = new BrowserCookieOptionsStore(fixture.Controls); var saved = fresh.Load();
            Check(saved.Range == BrowserCookieRange.Last7Days && saved.KeepDomains.SequenceEqual(new[] { "example.com", "sub.example.com" }), "Normalization, deduplication or cold-load persistence changed.");
            Check(fresh.IsPersistent && fresh.HasUsableOptions && fresh.LastNotice is null, "Verified saved controls are unusable.");
            Check(Directory.GetFiles(fixture.Controls).Length == 1, "Controls left temporary files or unexpected approval state.");
            return Task.CompletedTask;
        });
        await Test("invalid domains and enum values cannot replace saved controls", () =>
        {
            using var fixture = new Fixture(); var store = new BrowserCookieOptionsStore(fixture.Controls);
            Check(store.Save(new(BrowserCookieRange.Last24Hours, ["keep.example"])), "Fixture controls did not save.");
            byte[] before = File.ReadAllBytes(store.CachePath);
            foreach (var invalid in new[] { new BrowserCookieOptions((BrowserCookieRange)999, ["keep.example"]),
                new BrowserCookieOptions(BrowserCookieRange.AllTime, ["https://example.com/path"]),
                new BrowserCookieOptions(BrowserCookieRange.AllTime, ["*.example.com"]),
                new BrowserCookieOptions(BrowserCookieRange.AllTime, ["example.com:443"]) })
            {
                MustReject(() => store.Save(invalid));
                Check(File.ReadAllBytes(store.CachePath).SequenceEqual(before), "Invalid controls changed the saved file.");
                var current = store.Load();
                Check(current.Range == BrowserCookieRange.Last24Hours && current.KeepDomains.SequenceEqual(new[] { "keep.example" }) && store.HasUsableOptions, "A rejected edit changed valid in-memory controls.");
            }
            return Task.CompletedTask;
        });
        await Test("corrupt future null and oversized cold loads fail closed and preserve bytes", () =>
        {
            var valid = new BrowserCookieOptions(BrowserCookieRange.AllTime, ["keep.example"]);
            foreach (byte[] bytes in new[] { Encoding.UTF8.GetBytes("{broken"), Envelope(2, valid), Encoding.UTF8.GetBytes("null"), Envelope(1, null),
                Encoding.UTF8.GetBytes(new string(' ', BrowserCookieOptionsStore.MaximumFileBytes + 1)),
                Envelope(1, new((BrowserCookieRange)999, ["keep.example"])), Envelope(1, new(BrowserCookieRange.AllTime, ["https://example.com"])) })
            {
                using var fixture = new Fixture(); var store = new BrowserCookieOptionsStore(fixture.Controls);
                File.WriteAllBytes(store.CachePath, bytes);
                _ = store.Load();
                Check(!store.HasUsableOptions && !store.IsPersistent && store.LastNotice is not null, "Invalid stored controls silently became usable defaults.");
                Check(File.ReadAllBytes(store.CachePath).SequenceEqual(bytes), "Invalid controls were overwritten or truncated.");
                _ = store.Load();
                Check(!store.HasUsableOptions, "A repeated load silently re-enabled failed controls.");
            }
            return Task.CompletedTask;
        });
        await Test("external replacement blocks cleaning until an explicit session-only review save", () =>
        {
            using var fixture = new Fixture(); var store = new BrowserCookieOptionsStore(fixture.Controls);
            Check(store.Save(new(BrowserCookieRange.LastHour, ["old.example"])), "Fixture controls did not save.");
            byte[] external = Envelope(1, new(BrowserCookieRange.AllTime, ["external.example"])); File.WriteAllBytes(store.CachePath, external);
            _ = store.Load();
            Check(!store.HasUsableOptions && !store.IsPersistent && store.LastNotice is not null, "An external edit was trusted by the active session.");
            Check(!store.Save(new(BrowserCookieRange.Last4Weeks, ["reviewed.example"])), "A conflict was reported as a persistent save.");
            var reviewed = store.Load();
            Check(store.HasUsableOptions && !store.IsPersistent && reviewed.Range == BrowserCookieRange.Last4Weeks
                && reviewed.KeepDomains.SequenceEqual(new[] { "reviewed.example" }), "Explicitly reviewed session controls were not distinguished from failed disk persistence.");
            Check(File.ReadAllBytes(store.CachePath).SequenceEqual(external), "Session review overwrote the externally changed file.");
            return Task.CompletedTask;
        });
        await Test("oversized replacement and cold-load corruption require explicit review", () =>
        {
            foreach (bool loadBeforeDamage in new[] { true, false })
            {
                using var fixture = new Fixture(); var store = new BrowserCookieOptionsStore(fixture.Controls);
                if (loadBeforeDamage) Check(store.Save(new(BrowserCookieRange.LastHour, ["old.example"])), "Fixture controls did not save.");
                byte[] oversized = Encoding.UTF8.GetBytes(new string('x', BrowserCookieOptionsStore.MaximumFileBytes + 1));
                File.WriteAllBytes(store.CachePath, oversized); _ = store.Load();
                Check(!store.HasUsableOptions && !store.IsPersistent, "Oversized controls did not block cookie cleaning.");
                Check(!store.Save(new(BrowserCookieRange.Last24Hours, ["reviewed.example"])), "Corrupt storage was silently replaced.");
                Check(store.HasUsableOptions && !store.IsPersistent && store.LastNotice is not null, "Explicit session-only review status was lost.");
                Check(File.ReadAllBytes(store.CachePath).SequenceEqual(oversized), "Explicit review destroyed the original damaged file.");
            }
            return Task.CompletedTask;
        });
        await Test("cache and custom scans exclude all cookie names and sidecars", async () =>
        {
            using var fixture = new Fixture(); string folder = fixture.Portable;
            foreach (string name in CookieNames) fixture.Write(folder, name);
            string permitted = fixture.Write(folder, "ordinary.log");
            foreach (var kind in new[] { CleanupCategoryKind.Cache, CleanupCategoryKind.CustomFiles })
            {
                var category = Category("fixture." + kind, kind, [new(folder)]);
                var scan = await new ManagedCleanupEngine([category]).ScanAsync([category.Id], [], default);
                Check(scan.Candidates.Count == 1 && scan.Candidates[0].Path == permitted, "Generic category selected cookie database or sidecar content.");
                Check(CookieNames.All(name => scan.Issues.Any(issue => issue.Path.EndsWith(name, StringComparison.OrdinalIgnoreCase)
                    && issue.Reason.Contains("cookie", StringComparison.OrdinalIgnoreCase))), "Cookie exclusion was silent or incomplete.");
            }
        });
        await Test("whole-database and sidecar-only browsing categories cannot bypass controls", async () =>
        {
            using var fixture = new Fixture();
            foreach (string name in CookieNames) fixture.Write(fixture.Portable, name);
            foreach (bool includeMain in new[] { true, false })
            {
                var targets = CookieNames.Where(name => includeMain || !BrowserCookieFiles.IsDatabase(name))
                    .Select(name => new CleanupTarget(Path.Combine(fixture.Portable, name), Recursive: false, ExactFile: true)).ToArray();
                var category = Category("fixture.browsing", CleanupCategoryKind.BrowsingData, targets);
                var scan = await new ManagedCleanupEngine([category]).ScanAsync([category.Id], [], default);
                Check(scan.Candidates.Count == 0 && scan.Issues.Any(issue => issue.Reason.Contains("cookie", StringComparison.OrdinalIgnoreCase)), "Cookie whole-file or sidecar-only deletion bypassed controls.");
                Check(CookieNames.All(name => File.Exists(Path.Combine(fixture.Portable, name))), "Read-only scanning changed a fixture database.");
            }
        });
        await Test("shared path policy rejects portable cookie files but permits unrelated logs", () =>
        {
            using var fixture = new Fixture(); var policy = new StoragePathPolicy(fixture.Portable, []);
            foreach (string name in CookieNames)
            {
                string path = fixture.Write(fixture.Portable, name);
                Check(!policy.Allows(path, out string reason) && reason.Contains("cookie", StringComparison.OrdinalIgnoreCase), "Cookie name passed ordinary file protection.");
            }
            Check(policy.Allows(fixture.Write(fixture.Portable, "Cookies-export.log"), out _), "Cookie protection broadened to unrelated filename prefixes.");
            return Task.CompletedTask;
        });
        await Test("large portable cookie files never become recycling candidates", async () =>
        {
            using var fixture = new Fixture(); string current = fixture.Write(fixture.Portable, "Cookies");
            using (var stream = new FileStream(current, FileMode.Open, FileAccess.Write, FileShare.None)) stream.SetLength(101L * 1024 * 1024);
            string permitted = fixture.Write(fixture.Portable, "ordinary.log");
            foreach (string name in CookieNames)
            {
                string next = Path.Combine(fixture.Portable, name);
                if (!current.Equals(next, StringComparison.Ordinal)) { File.Move(current, next); current = next; }
                var scan = await new StorageScanner().ScanAsync(fixture.Portable, [], default);
                Check(scan.Candidates.Count == 1 && scan.Candidates[0].Path == permitted, "A large cookie database or sidecar bypassed the category workflow.");
                Check(scan.Skipped.Any(issue => issue.Path.Equals(current, StringComparison.OrdinalIgnoreCase)
                    && issue.Reason.Contains("cookie", StringComparison.OrdinalIgnoreCase)), "Large cookie exclusion was not explained.");
            }
        });
        await Test("recycling revalidation rejects an old whole-cookie plan before adapter use", async () =>
        {
            using var fixture = new Fixture(); string path = fixture.Write(fixture.Portable, "Cookies"); var file = new FileInfo(path);
            // Public report construction models an old/untrusted whole-file proposal. The action boundary
            // must reject cookie data even when no current scanner would offer this proposal.
            var candidate = new CleanupCandidate(path, file.Length, "Legacy fixture", "Generated proposal", "fixture-identity", file.CreationTimeUtc, file.LastWriteTimeUtc);
            var report = new StorageScanReport(fixture.Portable, [candidate], [], [], [], false, false, 1, file.Length, DateTimeOffset.UtcNow);
            var plan = CleanupReviewPlan.Create(report, [path]);
            Check(!plan.Revalidate([]).Single().Unchanged, "Legacy whole-cookie proposal passed revalidation.");
            var recycler = new Recycler(); var executor = new RecyclingActionExecutor(recycler);
            var outcomes = await executor.ExecuteAsync(plan, executor.Approve(plan), [], default);
            Check(recycler.Calls == 0 && outcomes.Single().Status == "Skipped" && File.Exists(path), "Whole-cookie proposal reached the recycling adapter.");
        });
        return results;
    }
    private static readonly string[] CookieNames = ["Cookies", "COOKIES-WAL", "Cookies-shm", "Cookies-journal", "cookies.sqlite", "COOKIES.SQLITE-WAL", "cookies.sqlite-shm", "cookies.sqlite-journal"];
    private static CleanupCategory Category(string id, CleanupCategoryKind kind, IReadOnlyList<CleanupTarget> targets) =>
        new(id, "Fixture", "Generated fixture", "Generated files only", "No action is executed", kind, targets, TimeSpan.Zero);
    private sealed class Recycler : IRecyclingAdapter
    {
        public int Calls;
        public RecyclingOutcome Recycle(CleanupCandidate item, Func<bool> revalidate, CancellationToken cancellationToken)
        { Calls++; return new(false, false, "Fixture adapter must never receive cookie files."); }
    }
    private sealed class Fixture : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "PcDashboard-cookie-controls-fixture-" + Guid.NewGuid().ToString("N"));
        public string Controls { get; }
        public string Portable { get; }
        public Fixture()
        {
            Controls = Path.Combine(root, "Controls"); Portable = Path.Combine(root, "UnknownPortableBrowser");
            Directory.CreateDirectory(Controls); Directory.CreateDirectory(Portable);
        }
        public string Write(string folder, string name) { string path = Path.Combine(folder, name); File.WriteAllText(path, "Generated fixture only"); return path; }
        public void Dispose()
        {
            string full = Path.GetFullPath(root);
            if (Path.GetDirectoryName(full) == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) && Path.GetFileName(full).StartsWith("PcDashboard-cookie-controls-fixture-", StringComparison.Ordinal)) Directory.Delete(full, true);
        }
    }
}
