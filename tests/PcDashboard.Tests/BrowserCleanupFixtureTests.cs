using System.Diagnostics;
using PcDashboard.Infrastructure;

public static class BrowserCleanupFixtureTests
{
    public static async Task<List<(string Name, bool Passed, string Detail)>> RunAsync()
    {
        var results = new List<(string, bool, string)>();
        async Task Test(string name, Func<Task> body)
        { try { await body(); results.Add(("Browser cleanup " + name, true, "Generated profiles or injected process evidence only; no real browser data cleared.")); } catch (Exception e) { results.Add(("Browser cleanup " + name, false, e.Message)); } }
        static void Check(bool condition, string detail) { if (!condition) throw new InvalidOperationException(detail); }
        await Test("Chromium cache, history and cookies remain separate exact targets", async () =>
        {
            using var fixture = new ProfilesFixture(); string profile = fixture.Chromium("Google\\Chrome\\User Data", "Default");
            fixture.Write(profile, "Cache\\Cache_Data\\data_0"); fixture.Write(profile, "Code Cache\\js\\fixture"); fixture.Write(profile, "History"); fixture.Write(profile, "History-wal");
            fixture.Write(profile, "Network\\Cookies"); fixture.Write(profile, "Network\\Cookies-journal");
            foreach (var retained in new[] { "Bookmarks", "Login Data", "Sessions\\Session_1", "Extensions\\test\\settings", "IndexedDB\\offline", "Local Storage\\leveldb\\data" }) fixture.Write(profile, retained);
            var rows = await fixture.Provider.ReadAsync(default);
            Check(rows.Count(x => x.Group == "Browsers") == 3, "Expected separate cache/history/cookie categories.");
            Check(rows.Single(x => x.Kind == CleanupCategoryKind.Cache).Targets.All(x => !x.ExactFile && Path.GetFileName(x.Path) is "Cache" or "Code Cache"), "Cache widened beyond approved roots.");
            Check(rows.Where(x => x.Kind == CleanupCategoryKind.BrowsingData).SelectMany(x => x.Targets).All(x => x.ExactFile && !x.Recursive), "Browser database category recursively targets a profile.");
            Check(rows.SelectMany(x => x.Targets).All(x => !new[] { "Bookmarks", "Login Data", "Sessions", "Extensions", "IndexedDB", "Local Storage" }.Contains(Path.GetFileName(x.Path))), "Personal browser data was selected.");
            Check(rows.All(x => x.RequiresClosedApplications && x.ApplicationKey == "chrome"), "Closed-browser guard is missing.");
        });
        await Test("multiple channels and profiles have distinct stable identities", async () =>
        {
            using var fixture = new ProfilesFixture();
            foreach (var (root, profile) in new[] { ("Google\\Chrome\\User Data", "Default"), ("Google\\Chrome\\User Data", "Profile 1"), ("Google\\Chrome Beta\\User Data", "Default"), ("Microsoft\\Edge\\User Data", "Default"), ("BraveSoftware\\Brave-Browser\\User Data", "Default") })
                fixture.Write(fixture.Chromium(root, profile), "Cache\\cache.bin");
            var first = await fixture.Provider.ReadAsync(default); var second = await fixture.Provider.ReadAsync(default);
            Check(first.Count == 5 && first.Select(x => x.Id).Distinct().Count() == 5 && first.Select(x => x.Id).SequenceEqual(second.Select(x => x.Id)), "Profile IDs collide or change between discovery passes.");
        });
        await Test("Firefox shared bookmark-history database is never selected", async () =>
        {
            using var fixture = new ProfilesFixture(); string profile = fixture.Firefox("fixture.default-release");
            foreach (var file in new[] { "places.sqlite", "places.sqlite-wal", "favicons.sqlite", "logins.json", "key4.db", "sessionstore-backups\\recovery.jsonlz4", "cookies.sqlite", "cookies.sqlite-wal" }) fixture.Write(profile, file);
            fixture.Write(Path.Combine(fixture.Local, "Mozilla", "Firefox", "Profiles", "fixture.default-release"), "cache2\\entries\\generated");
            var rows = await fixture.Provider.ReadAsync(default);
            Check(rows.Count == 2 && rows.Any(x => x.Kind == CleanupCategoryKind.Cache) && rows.Any(x => x.Name.EndsWith("cookies")), "Firefox cache/cookies were not discovered.");
            Check(rows.SelectMany(x => x.Targets).All(x => !Path.GetFileName(x.Path).StartsWith("places", StringComparison.Ordinal) && Path.GetFileName(x.Path) != "logins.json"), "Firefox bookmark/history/password database selected.");
            Check(fixture.Provider.Limitations.Any(x => x.Contains("places.sqlite", StringComparison.Ordinal)), "Firefox history limitation is hidden.");
        });
        await Test("Opera roaming database and local cache roots stay distinct", async () =>
        {
            using var fixture = new ProfilesFixture(); string roaming = Path.Combine(fixture.Roaming, "Opera Software", "Opera Stable"), local = Path.Combine(fixture.Local, "Opera Software", "Opera Stable");
            fixture.Write(roaming, "Preferences"); fixture.Write(roaming, "History"); fixture.Write(local, "Cache\\generated");
            var rows = await fixture.Provider.ReadAsync(default);
            Check(rows.Count == 2 && rows.Single(x => x.Kind == CleanupCategoryKind.Cache).Targets.All(x => x.Path.StartsWith(local, StringComparison.Ordinal)), "Opera cache location incorrect.");
            Check(rows.Single(x => x.Kind == CleanupCategoryKind.BrowsingData).Targets.All(x => x.Path.StartsWith(roaming, StringComparison.Ordinal)), "Opera database location incorrect.");
        });
        await Test("application cache excludes offline media and credentials", async () =>
        {
            using var fixture = new ProfilesFixture();
            foreach (var app in new[] { "discord", "Slack", "Microsoft\\Teams" }) { fixture.Write(Path.Combine(fixture.Roaming, app), "Cache\\generated"); fixture.Write(Path.Combine(fixture.Roaming, app), "Local Storage\\leveldb\\secret"); }
            fixture.Write(Path.Combine(fixture.Local, "Spotify"), "Storage\\offline-music");
            var rows = await fixture.Provider.ReadAsync(default);
            Check(rows.Count == 3 && rows.All(x => x.Group == "Applications" && x.Targets.All(y => Path.GetFileName(y.Path) == "Cache")), "Application selection exceeds exact cache roots.");
        });
        await Test("Windows temp and dump age bounds exclude recent work", async () =>
        {
            using var fixture = new ProfilesFixture(); fixture.Write(fixture.Local, "Temp\\old.tmp"); fixture.Write(fixture.Local, "CrashDumps\\fixture.dmp"); fixture.Write(fixture.Local, "CrashDumps\\personal.txt");
            var rows = await fixture.Provider.ReadAsync(default);
            Check(rows.Count == 2 && rows.All(x => x.Group == "Windows" && x.MinimumAge == TimeSpan.FromDays(7)), "Windows minimum age missing.");
            Check(rows.Single(x => x.Name == "Crash dumps").Targets.All(x => x.ExactFile && x.Path.EndsWith(".dmp", StringComparison.OrdinalIgnoreCase)), "Crash dump discovery selected other files.");
        });
        await Test("discovery is bounded and cancellation is honored", async () =>
        {
            using var fixture = new ProfilesFixture();
            for (int i = 0; i < 45; i++) fixture.Write(fixture.Chromium("Google\\Chrome\\User Data", "Profile " + i), "Cache\\data");
            var rows = await fixture.Provider.ReadAsync(default); Check(rows.Count <= WindowsCleanupCategoryProvider.MaximumProfilesPerBrowser && fixture.Provider.Limitations.Any(x => x.Contains("limit", StringComparison.Ordinal)), "Profile cap was not enforced.");
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            try { await fixture.Provider.ReadAsync(cancelled.Token); throw new InvalidOperationException("Cancelled discovery continued."); } catch (OperationCanceledException) { }
        });
        await Test("running, unknown and newly running apps block cleanup", async () =>
        {
            using var fixture = new ProfilesFixture(); fixture.Write(fixture.Chromium("Google\\Chrome\\User Data", "Default"), "Cache\\index");
            var category = (await fixture.Provider.ReadAsync(default)).Single(); var probe = new Usage(); var guard = new WindowsCleanupProcessGuard(probe);
            Check((await guard.CheckAsync(category, default)).Safe, "Closed app refused.");
            probe.Running = true; Check(!(await guard.CheckAsync(category, default)).Safe, "New running app was missed.");
            Check(!(await guard.CheckAsync(category with { ApplicationKey = "unknown-app" }, default)).Safe, "Unknown application was assumed closed.");
            probe.Running = false; probe.Locked = true; Check(!(await guard.CheckAsync(category, default)).Safe, "Resource use was missed.");
        });
        await Test("resource anchors never enumerate or read whole profiles", async () =>
        {
            using var fixture = new ProfilesFixture(); string profile = fixture.Chromium("Google\\Chrome\\User Data", "Default");
            fixture.Write(profile, "Cache\\Cache_Data\\index"); fixture.Write(profile, "History"); fixture.Write(profile, "Bookmarks"); fixture.Write(profile, "Cache\\random-entry");
            var rows = await fixture.Provider.ReadAsync(default); var cache = rows.Single(x => x.Kind == CleanupCategoryKind.Cache);
            var anchors = WindowsCleanupProcessGuard.ResourceAnchors(cache);
            Check(anchors.Count == 1 && anchors.Single().EndsWith("index", StringComparison.Ordinal), "Guard traversed unrelated profile content.");
        });
        await Test("native resource query tolerates its own exact lease", () =>
        {
            using var fixture = new ProfilesFixture(); string file = fixture.Write(fixture.Local, "native-fixture.bin");
            using var held = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var check = new NativeCleanupUsageProbe().CheckResources([file]);
            Check(check.Safe, "Own exclusive fixture lease was mistaken for an external app: " + check.Detail);
            Check(!new NativeCleanupUsageProbe().CheckProcesses([Process.GetCurrentProcess().ProcessName]).Safe, "Actual running process was not detected.");
            return Task.CompletedTask;
        });
        results.AddRange(await ApplicationCacheFixtureTests.RunAsync());
        return results;
    }
    private sealed class Usage : ICleanupUsageProbe
    {
        public bool Running, Locked;
        public CleanupProcessCheck CheckProcesses(IReadOnlyList<string> names) => new(!Running, Running ? "Running fixture app" : "Closed fixture app");
        public CleanupProcessCheck CheckResources(IReadOnlyList<string> paths) => new(!Locked, Locked ? "Locked fixture files" : "Unlocked fixture files");
    }
    private sealed class ProfilesFixture : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "PcDashboard-browser-fixture-" + Guid.NewGuid().ToString("N"));
        public string Local { get; }
        public string Roaming { get; }
        public WindowsCleanupCategoryProvider Provider { get; }
        public ProfilesFixture() { Local = Path.Combine(root, "Local"); Roaming = Path.Combine(root, "Roaming"); Directory.CreateDirectory(Local); Directory.CreateDirectory(Roaming); Provider = new(new(Local, Roaming)); }
        public string Write(string folder, string relative) { string file = Path.Combine(folder, relative); Directory.CreateDirectory(Path.GetDirectoryName(file)!); File.WriteAllText(file, "generated fixture only"); return file; }
        public string Chromium(string rootName, string profile) { string folder = Path.Combine(Local, rootName, profile); Write(folder, "Preferences"); return folder; }
        public string Firefox(string profile) { string folder = Path.Combine(Roaming, "Mozilla", "Firefox", "Profiles", profile); Write(folder, "prefs.js"); return folder; }
        public void Dispose() { if (Directory.Exists(root) && Path.GetFullPath(root).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)) Directory.Delete(root, true); }
    }
}
