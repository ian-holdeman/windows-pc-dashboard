using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using PcDashboard.Core;
using PcDashboard.Infrastructure;

public static class BrowserPrivacyFixtureTests
{
    public static async Task<List<(string Name, bool Passed, string Detail)>> RunAsync()
    {
        var results = new List<(string, bool, string)>();
        async Task Test(string name, Func<Task> action)
        {
            try { await action(); results.Add(("Cookie records " + name, true, "Generated SQLite profiles only; no personal cookie database was read or changed.")); }
            catch (Exception error) { results.Add(("Cookie records " + name, false, error.Message)); }
        }
        static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
        await Test("Chromium exact selection preserves encrypted kept and unselected records", async () =>
        {
            using var f = new Fixture(); f.Populate(); var original = f.Rows(); string retainedFile = f.RetainedHash();
            var plan = await f.Analyze(new(BrowserCookieRange.Last24Hours, ["keep.example"]));
            Check(plan.Summary.TotalCookies == 6 && plan.Summary.SelectedCookies == 2 && plan.Summary.KeptByDomain == 2 && plan.Summary.OutsideTimeRange == 1 && plan.Summary.UnsupportedCookies == 1, "Selection counts are incorrect or SQLite type conversion lost valid rows.");
            var outcome = await f.Manager.ExecuteAsync(plan, f.Manager.Approve(plan), default);
            Check(outcome.Status == "Completed" && outcome.DeletedCookies == 2 && outcome.PreservedCookies == 4, outcome.Status + ": " + outcome.Detail);
            var after = f.Rows(); Check(after.Keys.SequenceEqual(new long[] { 1, 2, 4, 6 }) && after.All(row => original[row.Key] == row.Value), "Kept/old/unknown records changed, including encrypted bytes.");
            Check(f.RetainedHash() == retainedFile && f.Integrity() == "ok", "Credentials, bookmarks, preferences or database integrity changed.");
        });
        await Test("exact Edge24 metadata integers and nulls survive selective removal", async () =>
        {
            using var f = new Fixture(applicationKey: "edge", edgeMetadata: true); f.Populate();
            using (var db = new Db(f.DatabasePath)) db.Execute("UPDATE cookies SET is_edgelegacycookie=CASE WHEN rowid%2=0 THEN NULL ELSE -9223372036854775808 END,browser_provenance=CASE WHEN rowid%2=0 THEN 9223372036854775807 ELSE NULL END;");
            var original = f.Rows(); string unrelated = f.RetainedHash();
            var plan = await f.Analyze(new(BrowserCookieRange.Last24Hours, ["keep.example"]));
            Check(plan.Summary.SelectedCookies == 2 && plan.Summary.Detail.Contains("exact Edge metadata variant", StringComparison.Ordinal), "Exact Edge layout was not recognized.");
            var outcome = await f.Manager.ExecuteAsync(plan, f.Manager.Approve(plan), default);
            var after = f.Rows();
            Check(outcome.Status == "Completed" && after.Keys.SequenceEqual(new long[] { 1, 2, 4, 6 }) && after.All(row => original[row.Key] == row.Value), "Edge opaque metadata or retained encrypted records changed: " + outcome.Detail);
            Check(f.RetainedHash() == unrelated && f.Integrity() == "ok", "Unrelated files or native Edge-shaped database integrity changed.");
        });
        await Test("Edge metadata changes invalidate approval and fresh review preserves new values", async () =>
        {
            foreach (string mutation in new[] { "is_edgelegacycookie=27", "browser_provenance=41", "is_edgelegacycookie=NULL,browser_provenance=NULL" })
            {
                using var f = new Fixture(applicationKey: "edge", edgeMetadata: true); f.Populate();
                using (var db = new Db(f.DatabasePath)) db.Execute("UPDATE cookies SET is_edgelegacycookie=1,browser_provenance=2");
                var plan = await f.Analyze(new(BrowserCookieRange.Last24Hours, ["keep.example"])); var approval = f.Manager.Approve(plan);
                using (var db = new Db(f.DatabasePath)) db.Execute("UPDATE cookies SET " + mutation + " WHERE rowid=1");
                string changed = f.Hash(); var expected = f.Rows();
                var held = await f.Manager.ExecuteAsync(plan, approval, default);
                Check(held.Status == "Held" && held.DeletedCookies == 0 && f.Hash() == changed, "Changed opaque Edge metadata executed an old approval.");
                var refreshed = await f.Analyze(new(BrowserCookieRange.Last24Hours, ["keep.example"]));
                var completed = await f.Manager.ExecuteAsync(refreshed, f.Manager.Approve(refreshed), default);
                Check(completed.Status == "Completed" && f.Rows().All(row => expected[row.Key] == row.Value), "Fresh review did not preserve the new opaque Edge values.");
            }
        });
        await Test("Edge metadata variant is not inferred for Chrome Brave or Opera", async () =>
        {
            foreach (string applicationKey in new[] { "chrome", "brave", "opera" })
            {
                using var f = new Fixture(applicationKey: applicationKey, edgeMetadata: true); f.Populate(); string hash = f.Hash();
                var analysis = await f.Manager.AnalyzeAsync(f.Source, new(BrowserCookieRange.AllTime, []), default);
                Check(!analysis.Supported && f.Hash() == hash, "Edge metadata layout was inferred for another browser: " + applicationKey);
            }
        });
        await Test("Edge metadata layout rejects missing changed reordered and extra fields", async () =>
        {
            foreach (string columns in new[] { "is_edgelegacycookie INTEGER", "is_edgelegacycookie TEXT,browser_provenance INTEGER", "is_edgelegacycookie INTEGER NOT NULL DEFAULT 0,browser_provenance INTEGER", "browser_provenance INTEGER,is_edgelegacycookie INTEGER", "is_edgelegacycookie INTEGER,browser_provenance INTEGER,unknown_metadata INTEGER" })
            {
                using var f = new Fixture(applicationKey: "edge"); f.Populate();
                using (var db = new Db(f.DatabasePath)) foreach (string column in columns.Split(',')) db.Execute("ALTER TABLE cookies ADD " + column);
                string hash = f.Hash(); var analysis = await f.Manager.AnalyzeAsync(f.Source, new(BrowserCookieRange.AllTime, []), default);
                Check(!analysis.Supported && f.Hash() == hash, "An unobserved Edge metadata layout was accepted.");
            }
            using var future = new Fixture(applicationKey: "edge", edgeMetadata: true); future.Populate();
            using (var db = new Db(future.DatabasePath)) db.Execute("UPDATE meta SET value='25' WHERE key='version'");
            Check(!(await future.Manager.AnalyzeAsync(future.Source, new(BrowserCookieRange.AllTime, []), default)).Supported, "An Edge variant bypassed the schema-version restriction.");
        });
        await Test("Firefox15 through17 preserve origin attributes and all unselected values", async () =>
        {
            foreach (int version in new[] { 15, 16, 17 })
            {
                using var f = new Fixture(BrowserCookieFamily.Firefox, version); f.Populate(); var original = f.Rows();
                var plan = await f.Analyze(new(BrowserCookieRange.Last24Hours, ["keep.example"]));
                Check(plan.Summary.SelectedCookies == 2 && plan.Summary.KeptByDomain == 2, "Firefox time/domain interpretation is wrong.");
                var result = await f.Manager.ExecuteAsync(plan, f.Manager.Approve(plan), default);
                Check(result.Status == "Completed" && f.Rows().All(row => original[row.Key] == row.Value) && f.Rows().Count == 4, "Firefox transaction failed or changed preserved container records: " + result.Detail);
                Check(f.Version() == version && f.Integrity() == "ok", "Firefox schema was migrated or damaged.");
            }
        });
        await Test("all creation-time ranges use inclusive lower and exclusive future bounds", async () =>
        {
            foreach (var (range, duration) in new[] { (BrowserCookieRange.LastHour, TimeSpan.FromHours(1)), (BrowserCookieRange.Last24Hours, TimeSpan.FromDays(1)), (BrowserCookieRange.Last7Days, TimeSpan.FromDays(7)), (BrowserCookieRange.Last4Weeks, TimeSpan.FromDays(28)) })
            {
                using var f = new Fixture(); f.Add(1, "edge.example", f.Clock.UtcNow - duration); f.Add(2, "old.example", f.Clock.UtcNow - duration - TimeSpan.FromTicks(10));
                f.Add(3, "now.example", f.Clock.UtcNow); f.Add(4, "future.example", f.Clock.UtcNow.AddTicks(10));
                var plan = await f.Analyze(new(range, []));
                Check(plan.Summary.SelectedCookies == 2 && plan.Summary.OutsideTimeRange == 1 && plan.Summary.UnsupportedCookies == 1 && plan.Summary.CreatedSinceUtc == f.Clock.UtcNow - duration, "Creation-time boundary differs for " + range);
            }
        });
        await Test("keep domains normalize IDN and match only exact host or true subdomain", async () =>
        {
            using var f = new Fixture();
            foreach (var (id, host) in new[] { (1, ".Example.COM"), (2, "sub.example.com"), (3, "notexample.com"), (4, "example.com.attacker.invalid"), (5, "xn--bcher-kva.example"), (6, "127.0.0.1") }) f.Add(id, host, f.Clock.UtcNow.AddHours(-1));
            var options = BrowserPrivacyManager.NormalizeOptions(new(BrowserCookieRange.AllTime, [" .EXAMPLE.com. ", "example.com", "bücher.example", "127.0.0.1"]));
            Check(options.KeepDomains.Count == 3 && options.KeepDomains.Contains("xn--bcher-kva.example"), "Domain normalization lost IDN/dedup semantics.");
            var plan = await f.Analyze(options); Check(plan.Summary.KeptByDomain == 4 && plan.Summary.SelectedCookies == 2, "Keep boundary matched an unrelated suffix or missed a subdomain.");
            foreach (string invalid in new[] { "https://example.com", "example.com:443", "*.example.com", "example.com/path", "..example.com", "a b.example" })
            {
                bool rejected = false; try { BrowserPrivacyManager.NormalizeOptions(new(BrowserCookieRange.AllTime, [invalid])); } catch (ArgumentException) { rejected = true; }
                Check(rejected, "Invalid keep entry was accepted.");
            }
        });
        await Test("immutable analysis changes no main or sidecar bytes", async () =>
        {
            using var f = new Fixture(); f.Populate(); string hash = f.Hash(); var files = Directory.GetFiles(f.Profile, "*", SearchOption.AllDirectories).Order().ToArray();
            await f.Analyze(new(BrowserCookieRange.AllTime, []));
            Check(f.Hash() == hash && Directory.GetFiles(f.Profile, "*", SearchOption.AllDirectories).Order().SequenceEqual(files), "Read-only analysis wrote a database or created sidecars.");
        });
        await Test("cleanly closed WAL-mode database commits and reopens correctly", async () =>
        {
            using var f = new Fixture(BrowserCookieFamily.Firefox, 17, wal: true); f.Populate();
            Check(!File.Exists(f.DatabasePath + "-wal") && !File.Exists(f.DatabasePath + "-shm"), "Fixture writer did not close cleanly.");
            var plan = await f.Analyze(new(BrowserCookieRange.AllTime, ["keep.example"]));
            var result = await f.Manager.ExecuteAsync(plan, f.Manager.Approve(plan), default);
            Check(result.Status == "Completed" && result.DeletedCookies == 3 && f.Integrity() == "ok", "WAL transaction/reopen failed: " + result.Detail);
            using var db = new Db(f.DatabasePath); Check(db.Scalar("PRAGMA journal_mode") == "wal", "Adapter changed WAL mode.");
        });
        await Test("existing empty Chromium TRUNCATE journal remains bound and usable", async () =>
        {
            using var f = new Fixture(); f.Populate(); File.WriteAllBytes(f.DatabasePath + "-journal", []);
            var plan = await f.Analyze(new(BrowserCookieRange.AllTime, ["keep.example"]));
            var result = await f.Manager.ExecuteAsync(plan, f.Manager.Approve(plan), default);
            Check(result.Status == "Completed" && new FileInfo(f.DatabasePath + "-journal").Length == 0 && f.Integrity() == "ok", "Pinned empty journal could not commit using TRUNCATE: " + result.Detail);
        });
        await Test("residual WAL SHM and nonempty journal are held without deleting them", async () =>
        {
            foreach (string suffix in new[] { "-wal", "-shm", "-journal" })
            {
                using var f = new Fixture(); f.Populate(); File.WriteAllText(f.DatabasePath + suffix, "generated pending sidecar"); string hash = f.Hash();
                var result = await f.Manager.AnalyzeAsync(f.Source, new(BrowserCookieRange.AllTime, []), default);
                Check(!result.Supported && result.Detail.Contains("checkpoint", StringComparison.Ordinal) && f.Hash() == hash && File.ReadAllText(f.DatabasePath + suffix) == "generated pending sidecar", "Pending sidecar was ignored/changed.");
            }
        });
        await Test("late sidecars and changed same-path databases invalidate approval", async () =>
        {
            foreach (string change in new[] { "wal", "empty-journal", "row", "replacement" })
            {
                using var f = new Fixture(); f.Populate(); var plan = await f.Analyze(new(BrowserCookieRange.AllTime, [])); var approval = f.Manager.Approve(plan);
                if (change == "wal") File.WriteAllText(f.DatabasePath + "-wal", "late WAL");
                else if (change == "empty-journal") File.WriteAllBytes(f.DatabasePath + "-journal", []);
                else if (change == "row") f.Add(10, "new.example", f.Clock.UtcNow);
                else { File.Move(f.DatabasePath, f.DatabasePath + ".old"); File.Copy(f.DatabasePath + ".old", f.DatabasePath); }
                string afterChange = f.Hash(); var outcome = await f.Manager.ExecuteAsync(plan, approval, default);
                Check(outcome.Status == "Held" && outcome.DeletedCookies == 0 && f.Hash() == afterChange, "Changed database/cohort executed old approval: " + change);
            }
        });
        await Test("unknown versions columns indexes triggers and extra tables are held", async () =>
        {
            foreach (string mutation in new[] { "UPDATE meta SET value='25' WHERE key='version'", "UPDATE meta SET value='24garbage' WHERE key='version'", "UPDATE meta SET value='24.9' WHERE key='last_compatible_version'", "UPDATE meta SET value=CAST(X'32340067617262616765' AS TEXT) WHERE key='version'", "ALTER TABLE cookies ADD unknown_value TEXT", "CREATE INDEX unexpected ON cookies(name)", "CREATE TRIGGER bad AFTER DELETE ON cookies BEGIN DELETE FROM cookies; END", "CREATE TABLE bookmarks(id INTEGER)" })
            {
                using var f = new Fixture(); f.Populate(); using (var db = new Db(f.DatabasePath)) db.Execute(mutation);
                string hash = f.Hash(); var result = await f.Manager.AnalyzeAsync(f.Source, new(BrowserCookieRange.AllTime, []), default);
                Check(!result.Supported && f.Hash() == hash, "Unknown schema was accepted or changed.");
            }
            using var firefox = new Fixture(BrowserCookieFamily.Firefox, 17); using (var db = new Db(firefox.DatabasePath)) db.Execute("PRAGMA user_version=18");
            Check(!(await firefox.Manager.AnalyzeAsync(firefox.Source, new(BrowserCookieRange.AllTime, []), default)).Supported, "Future Firefox schema accepted.");
        });
        await Test("locked and running-browser analysis fails without a plan", async () =>
        {
            using var f = new Fixture(); f.Populate();
            f.Guard.BlockAt = 1; Check(!(await f.Manager.AnalyzeAsync(f.Source, new(BrowserCookieRange.AllTime, []), default)).Supported, "Running browser analyzed.");
            f.Guard.BlockAt = 0;
            using var lease = new FileStream(f.DatabasePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Check(!(await f.Manager.AnalyzeAsync(f.Source, new(BrowserCookieRange.AllTime, []), default)).Supported, "Locked database analyzed.");
        });
        await Test("embedded NUL hosts remain unsupported instead of being truncated into valid domains", async () =>
        {
            using var f = new Fixture(); f.Add(1, "valid.example", f.Clock.UtcNow);
            using (var db = new Db(f.DatabasePath)) db.Execute("UPDATE cookies SET host_key=CAST(X'76616C69642E6578616D706C650067617262616765' AS TEXT)");
            var before = f.Rows(); var plan = await f.Analyze(new(BrowserCookieRange.AllTime, []));
            Check(plan.Summary.SelectedCookies == 0 && plan.Summary.UnsupportedCookies == 1, "NUL-containing host was truncated into a deletable record.");
            var outcome = await f.Manager.ExecuteAsync(plan, f.Manager.Approve(plan), default);
            Check(outcome.Status == "NoChange" && f.Rows().SequenceEqual(before), "Malformed host record changed.");
        });
        await Test("hard-linked readonly and corrupt databases are preserved", async () =>
        {
            using var f = new Fixture(); f.Populate(); string hash = f.Hash(), alias = Path.Combine(f.Root, "aliased-cookie.db");
            if (!CreateHardLinkW(alias, f.DatabasePath, IntPtr.Zero)) throw new InvalidOperationException("Generated hard-link fixture could not be created: " + Marshal.GetLastWin32Error());
            Check(!(await f.Manager.AnalyzeAsync(f.Source, new(BrowserCookieRange.AllTime, []), default)).Supported && f.Hash() == hash, "Hard-linked cookie database accepted.");
            File.Delete(alias);
            File.SetAttributes(f.DatabasePath, File.GetAttributes(f.DatabasePath) | FileAttributes.ReadOnly);
            try { Check(!(await f.Manager.AnalyzeAsync(f.Source, new(BrowserCookieRange.AllTime, []), default)).Supported && f.Hash() == hash, "Read-only database accepted."); }
            finally { File.SetAttributes(f.DatabasePath, FileAttributes.Normal); }
            File.WriteAllBytes(f.DatabasePath, new byte[4096]); string corruptHash = f.Hash();
            Check(!(await f.Manager.AnalyzeAsync(f.Source, new(BrowserCookieRange.AllTime, []), default)).Supported && f.Hash() == corruptHash, "Corrupt database was recovered/changed instead of held.");
        });
        await Test("native ancestor lease prevents profile replacement during the transaction", async () =>
        {
            using var f = new Fixture(); f.Populate(); var plan = await f.Analyze(new(BrowserCookieRange.AllTime, ["keep.example"])); bool replacementBlocked = false;
            int attemptAt = f.Guard.Calls + 3;
            f.Guard.OnCheck = number => { if (number == attemptAt) { try { Directory.Move(f.Profile, f.Profile + "-moved"); } catch (IOException) { replacementBlocked = true; } catch (UnauthorizedAccessException) { replacementBlocked = true; } } };
            var outcome = await f.Manager.ExecuteAsync(plan, f.Manager.Approve(plan), default);
            Check(replacementBlocked && outcome.Status == "Completed" && Directory.Exists(f.Profile) && f.Integrity() == "ok", "Native ancestor lease did not pin the exact profile: " + outcome.Detail);
        });
        await Test("browser restart after tentative deletes rolls back every row", async () =>
        {
            using var f = new Fixture(); f.Populate(); var before = f.Rows(); var plan = await f.Analyze(new(BrowserCookieRange.AllTime, []));
            f.Guard.BlockAt = f.Guard.Calls + 3;
            var result = await f.Manager.ExecuteAsync(plan, f.Manager.Approve(plan), default);
            Check(result.Status == "Held" && result.Detail.Contains("rolled back", StringComparison.Ordinal) && f.Rows().SequenceEqual(before) && f.Integrity() == "ok", "Process restart did not roll back tentative deletion: " + result.Detail);
        });
        await Test("cancellation after tentative deletes rolls back and leaves a reopenable database", async () =>
        {
            using var f = new Fixture(); f.Populate(); var before = f.Rows(); var plan = await f.Analyze(new(BrowserCookieRange.AllTime, [])); using var cancellation = new CancellationTokenSource();
            int cancelAt = f.Guard.Calls + 3; f.Guard.OnCheck = number => { if (number == cancelAt) cancellation.Cancel(); };
            var result = await f.Manager.ExecuteAsync(plan, f.Manager.Approve(plan), cancellation.Token);
            Check(result.Status == "Cancelled" && result.DeletedCookies == 0 && f.Rows().SequenceEqual(before) && f.Integrity() == "ok", "Cancellation did not roll back all records.");
        });
        await Test("approval is exact single-use session-bound and expires monotonically", async () =>
        {
            using var f = new Fixture(); f.Populate(); var first = await f.Analyze(new(BrowserCookieRange.AllTime, [])); var second = await f.Analyze(new(BrowserCookieRange.LastHour, []));
            Check((await f.Manager.ExecuteAsync(second, f.Manager.Approve(first), default)).Status == "Held", "Approval transferred to a different option selection.");
            var expires = f.Manager.Approve(first); f.Clock.Advance(TimeSpan.FromMinutes(10));
            Check((await f.Manager.ExecuteAsync(first, expires, default)).Status == "Held", "Expired approval executed.");
            var current = await f.Analyze(new(BrowserCookieRange.AllTime, [])); var approval = f.Manager.Approve(current);
            var completed = await f.Manager.ExecuteAsync(current, approval, default); Check(completed.Status == "Completed", completed.Detail);
            Check((await f.Manager.ExecuteAsync(current, approval, default)).Status == "Held", "Approval replay executed.");
            using var other = new Fixture(); bool refused = false; try { other.Manager.Approve(current); } catch (InvalidOperationException) { refused = true; }
            Check(refused, "Another manager approved a foreign plan.");
        });
        await Test("reviewed and newly added protection remain authoritative without truncation", async () =>
        {
            using var f = new Fixture(); f.Populate();
            Check(!(await f.Manager.AnalyzeAsync(f.Source, new(BrowserCookieRange.AllTime, []), default, [f.DatabasePath])).Supported, "Analysis bypassed explicit database protection.");
            var plan = await f.Analyze(new(BrowserCookieRange.AllTime, [])); var original = f.Rows();
            Check((await f.Manager.ExecuteAsync(plan, f.Manager.Approve(plan), default, [f.Profile])).Status == "Held" && f.Rows().SequenceEqual(original), "New profile protection was ignored.");
            var tooMany = Enumerable.Repeat(Path.Combine(f.Root, "unrelated"), 257).Append(f.Profile);
            var bounded = await f.Manager.AnalyzeAsync(f.Source, new(BrowserCookieRange.AllTime, []), default, tooMany);
            Check(!bounded.Supported && bounded.Detail.Contains("discarded", StringComparison.Ordinal), "Duplicate protections hid later entries through truncation.");
        });
        await Test("source contract cannot be repurposed for history credentials or an unguarded path", async () =>
        {
            using var f = new Fixture(); f.Populate();
            foreach (var source in new[] { f.Source with { DatabasePath = Path.Combine(f.Profile, "Login Data") }, f.Source with { GuardCategory = f.Source.GuardCategory with { RequiresClosedApplications = false } }, f.Source with { GuardCategory = f.Source.GuardCategory with { Kind = CleanupCategoryKind.Cache } }, f.Source with { GuardCategory = f.Source.GuardCategory with { ApplicationKey = "unknown" } } })
                Check(!(await f.Manager.AnalyzeAsync(source, new(BrowserCookieRange.AllTime, []), default)).Supported, "Unsupported source contract accepted.");
        });
        await Test("mutable input selections are frozen and zero-match review is a no-op", async () =>
        {
            using var f = new Fixture(); f.Add(1, "keep.example", f.Clock.UtcNow); var domains = new List<string> { "keep.example" }; var targets = f.Source.GuardCategory.Targets.ToList();
            var result = await f.Manager.AnalyzeAsync(f.Source with { GuardCategory = f.Source.GuardCategory with { Targets = targets } }, new(BrowserCookieRange.AllTime, domains), default);
            Check(result.Supported, result.Detail); domains.Clear(); targets.Clear();
            var plan = result.Plan!; Check(plan.Options.KeepDomains.Count == 1 && plan.Source.GuardCategory.Targets.Count == 4 && plan.Summary.SelectedCookies == 0, "Plan retained mutable caller lists.");
            var outcome = await f.Manager.ExecuteAsync(plan, f.Manager.Approve(plan), default); Check(outcome.Status == "NoChange" && f.Rows().Count == 1, "No-match plan changed records.");
        });
        await Test("plan serialization and outcomes contain no discovered names hosts or values", async () =>
        {
            using var f = new Fixture(); f.Add(1, "private-host.fixture", f.Clock.UtcNow); var plan = await f.Analyze(new(BrowserCookieRange.AllTime, []));
            string serialized = System.Text.Json.JsonSerializer.Serialize(plan);
            Check(!serialized.Contains("private-host.fixture", StringComparison.Ordinal) && !serialized.Contains("fixture-cookie-1", StringComparison.Ordinal) && !serialized.Contains("PRIVATE_VALUE", StringComparison.Ordinal), "Plan leaked cookie data.");
            var outcome = await f.Manager.ExecuteAsync(plan, f.Manager.Approve(plan), default);
            Check(!outcome.Detail.Contains("private-host.fixture", StringComparison.Ordinal) && !outcome.Detail.Contains("PRIVATE_VALUE", StringComparison.Ordinal), "Outcome leaked cookie values.");
        });
        return results;
    }
    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "PcDashboardCookieFixture-" + Guid.NewGuid().ToString("N"));
        public string Profile => Path.Combine(Root, "profile");
        public string DatabasePath { get; }
        public BrowserCookieFamily Family { get; }
        public BrowserCookieSource Source { get; }
        public TestClock Clock { get; } = new();
        public Guard Guard { get; } = new();
        public BrowserPrivacyManager Manager { get; }
        private readonly int version;
        private readonly bool edgeMetadata;
        public Fixture(BrowserCookieFamily family = BrowserCookieFamily.Chromium, int version = 24, bool wal = false, string? applicationKey = null, bool edgeMetadata = false)
        {
            Family = family; this.version = version; this.edgeMetadata = edgeMetadata;
            DatabasePath = family == BrowserCookieFamily.Chromium ? Path.Combine(Profile, "Network", "Cookies") : Path.Combine(Profile, "cookies.sqlite");
            Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!); File.WriteAllText(Path.Combine(Profile, family == BrowserCookieFamily.Chromium ? "Preferences" : "prefs.js"), family == BrowserCookieFamily.Chromium ? "{\"profile\":{}}" : "// Mozilla User Preferences");
            foreach (string name in new[] { "Bookmarks", "Login Data", "places.sqlite", "sessionstore.jsonlz4" }) File.WriteAllText(Path.Combine(Profile, name), "retained generated fixture data");
            using (var db = new Db(DatabasePath))
            {
                if (wal) db.Execute("PRAGMA journal_mode=WAL");
                if (family == BrowserCookieFamily.Chromium)
                {
                    db.Execute("CREATE TABLE meta(key LONGVARCHAR NOT NULL UNIQUE PRIMARY KEY,value LONGVARCHAR); INSERT INTO meta VALUES('version','24'),('last_compatible_version','24'); CREATE TABLE cookies(" + string.Join(',', Chromium.Select(c => c + " NOT NULL")) + "); CREATE UNIQUE INDEX cookies_unique_index ON cookies(host_key,top_frame_site_key,has_cross_site_ancestor,name,path,source_scheme,source_port);");
                    if (edgeMetadata) db.Execute("ALTER TABLE cookies ADD is_edgelegacycookie INTEGER; ALTER TABLE cookies ADD browser_provenance INTEGER;");
                }
                else db.Execute("PRAGMA user_version=" + version + "; CREATE TABLE moz_cookies(" + string.Join(',', Firefox.Where(c => version == 17 || !c.StartsWith("updateTime", StringComparison.Ordinal))) + ",CONSTRAINT moz_uniqueid UNIQUE(name,host,path,originAttributes));");
            }
            var targets = new[] { "-journal", "-wal", "-shm", "" }.Select(suffix => new CleanupTarget(DatabasePath + suffix, false, true)).ToArray();
            var category = new CleanupCategory("fixture.cookies", "Browsers", "Fixture cookies", "", "", CleanupCategoryKind.BrowsingData, targets, TimeSpan.Zero, true, applicationKey ?? (family == BrowserCookieFamily.Chromium ? "chrome" : "firefox"));
            Source = new("fixture.cookie-source", "Fixture browser", family, DatabasePath, category); Manager = new(Guard, Clock);
        }
        public void Populate()
        {
            Add(1, ".keep.example", Clock.UtcNow.AddHours(-2)); Add(2, "sub.keep.example", Clock.UtcNow.AddHours(-2));
            Add(3, "remove.example", Clock.UtcNow.AddHours(-2)); Add(4, "old.example", Clock.UtcNow.AddDays(-10));
            Add(5, "also-remove.example", Clock.UtcNow); Add(6, "future.example", Clock.UtcNow.AddDays(1));
        }
        public void Add(int id, string host, DateTimeOffset created)
        {
            long micros = (created - (Family == BrowserCookieFamily.Chromium ? new DateTimeOffset(1601, 1, 1, 0, 0, 0, TimeSpan.Zero) : DateTimeOffset.UnixEpoch)).Ticks / 10;
            using var db = new Db(DatabasePath);
            if (Family == BrowserCookieFamily.Chromium) db.Execute($"INSERT INTO cookies(rowid,creation_utc,host_key,top_frame_site_key,name,value,encrypted_value,path,expires_utc,is_secure,is_httponly,last_access_utc,has_expires,is_persistent,priority,samesite,source_scheme,source_port,last_update_utc,source_type,has_cross_site_ancestor) VALUES({id},{micros},{Literal(host)},'https://partition.example',{Literal("fixture-cookie-" + id)},'PRIVATE_VALUE_{id}',X'76323000{id:X8}','/',0,1,1,{micros},1,1,1,0,2,443,{micros},1,0)");
            else db.Execute($"INSERT INTO moz_cookies(id,originAttributes,name,value,host,path,expiry,lastAccessed,creationTime,isSecure,isHttpOnly,inBrowserElement,sameSite,schemeMap,isPartitionedAttributeSet{(version == 17 ? ",updateTime" : "")}) VALUES({id},'^userContextId=2',{Literal("fixture-cookie-" + id)},'PRIVATE_VALUE_{id}',{Literal(host)},'/',0,{micros},{micros},1,1,0,0,1,1{(version == 17 ? "," + micros : "")})");
        }
        public async Task<BrowserCookiePlan> Analyze(BrowserCookieOptions options)
        {
            var result = await Manager.AnalyzeAsync(Source, options, default); if (!result.Supported || result.Plan == null) throw new InvalidOperationException(result.Detail); return result.Plan;
        }
        public SortedDictionary<long, string> Rows()
        {
            using var db = new Db(DatabasePath); var result = new SortedDictionary<long, string>();
            using var statement = db.Query(Family == BrowserCookieFamily.Chromium ? "SELECT rowid,hex(name),hex(value),hex(encrypted_value),hex(host_key),hex(top_frame_site_key),creation_utc" + (edgeMetadata ? ",typeof(is_edgelegacycookie),quote(is_edgelegacycookie),typeof(browser_provenance),quote(browser_provenance)" : "") + " FROM cookies ORDER BY rowid" : "SELECT id,hex(name),hex(value),hex(originAttributes),hex(host),creationTime FROM moz_cookies ORDER BY id");
            while (statement.Step()) result.Add(long.Parse(statement.Text(0), CultureInfo.InvariantCulture), string.Join('|', Enumerable.Range(1, Family == BrowserCookieFamily.Chromium ? edgeMetadata ? 10 : 6 : 5).Select(statement.Text)));
            return result;
        }
        public string Hash() => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(DatabasePath)));
        public string RetainedHash() => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join('|', new[] { "Bookmarks", "Login Data", "places.sqlite", "sessionstore.jsonlz4", Family == BrowserCookieFamily.Chromium ? "Preferences" : "prefs.js" }.Select(name => File.ReadAllText(Path.Combine(Profile, name)))))));
        public string Integrity() { using var db = new Db(DatabasePath); return db.Scalar("PRAGMA quick_check"); }
        public int Version() { using var db = new Db(DatabasePath); return int.Parse(db.Scalar("PRAGMA user_version"), CultureInfo.InvariantCulture); }
        public void Dispose()
        {
            string path = Path.GetFullPath(Root), temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) + Path.DirectorySeparatorChar;
            if (!path.StartsWith(temp, StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(path).StartsWith("PcDashboardCookieFixture-", StringComparison.Ordinal)) throw new InvalidOperationException("Fixture root escaped temporary directory.");
            Directory.Delete(path, true);
        }
    }
    private static readonly string[] Chromium = ["creation_utc INTEGER", "host_key TEXT", "top_frame_site_key TEXT", "name TEXT", "value TEXT", "encrypted_value BLOB", "path TEXT", "expires_utc INTEGER", "is_secure INTEGER", "is_httponly INTEGER", "last_access_utc INTEGER", "has_expires INTEGER", "is_persistent INTEGER", "priority INTEGER", "samesite INTEGER", "source_scheme INTEGER", "source_port INTEGER", "last_update_utc INTEGER", "source_type INTEGER", "has_cross_site_ancestor INTEGER"];
    private static readonly string[] Firefox = ["id INTEGER PRIMARY KEY", "originAttributes TEXT NOT NULL DEFAULT ''", "name TEXT", "value TEXT", "host TEXT", "path TEXT", "expiry INTEGER", "lastAccessed INTEGER", "creationTime INTEGER", "isSecure INTEGER", "isHttpOnly INTEGER", "inBrowserElement INTEGER DEFAULT 0", "sameSite INTEGER DEFAULT 0", "schemeMap INTEGER DEFAULT 0", "isPartitionedAttributeSet INTEGER DEFAULT 0", "updateTime INTEGER"];
    private static string Literal(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string newName, string existingName, IntPtr security);
    private sealed class TestClock : IClock
    {
        public long Timestamp { get; private set; } = 1;
        public DateTimeOffset UtcNow { get; private set; } = new(2026, 11, 8, 12, 0, 0, TimeSpan.Zero);
        public TimeSpan Elapsed(long earlier, long later) => TimeSpan.FromTicks(later - earlier);
        public void Advance(TimeSpan duration) { Timestamp += duration.Ticks; UtcNow += duration; }
    }
    private sealed class Guard : ICleanupProcessGuard
    {
        public int Calls, BlockAt; public Action<int>? OnCheck;
        public Task<CleanupProcessCheck> CheckAsync(CleanupCategory category, CancellationToken ct)
        {
            int call = ++Calls; OnCheck?.Invoke(call);
            return Task.FromResult(new CleanupProcessCheck(BlockAt == 0 || call < BlockAt, "Generated browser-use evidence."));
        }
    }
    private sealed class Db : IDisposable
    {
        private IntPtr db;
        public Db(string path) { Check(N.sqlite3_open_v2(path, out db, 2 | 4 | 0x10000, IntPtr.Zero)); }
        public void Execute(string sql) { int result = N.sqlite3_exec(db, sql, IntPtr.Zero, IntPtr.Zero, out var error); if (error != IntPtr.Zero) N.sqlite3_free(error); Check(result); }
        public string Scalar(string sql) { using var statement = Query(sql); if (!statement.Step()) throw new InvalidOperationException("Fixture scalar missing."); return statement.Text(0); }
        public QueryStatement Query(string sql) => new(db, sql);
        public void Dispose() { if (db != IntPtr.Zero) { N.sqlite3_close_v2(db); db = IntPtr.Zero; } }
        private static void Check(int value) { if (value is not (0 or 100 or 101)) throw new InvalidOperationException("Generated SQLite fixture code " + value); }
        public sealed class QueryStatement : IDisposable
        {
            private IntPtr statement;
            public QueryStatement(IntPtr db, string sql) { Check(N.sqlite3_prepare_v2(db, sql, -1, out statement, IntPtr.Zero)); }
            public bool Step() { int result = N.sqlite3_step(statement); Check(result); return result == 100; }
            public string Text(int column) => Marshal.PtrToStringUTF8(N.sqlite3_column_text(statement, column)) ?? "";
            public void Dispose() { if (statement != IntPtr.Zero) { N.sqlite3_finalize(statement); statement = IntPtr.Zero; } }
        }
        private static class N
        {
            [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] internal static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr db, int flags, IntPtr vfs);
            [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] internal static extern int sqlite3_close_v2(IntPtr db);
            [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] internal static extern int sqlite3_exec(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, IntPtr callback, IntPtr context, out IntPtr error);
            [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] internal static extern void sqlite3_free(IntPtr pointer);
            [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] internal static extern int sqlite3_prepare_v2(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int length, out IntPtr statement, IntPtr tail);
            [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] internal static extern int sqlite3_step(IntPtr statement);
            [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] internal static extern IntPtr sqlite3_column_text(IntPtr statement, int column);
            [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] internal static extern int sqlite3_finalize(IntPtr statement);
        }
    }
}
