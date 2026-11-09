using PcDashboard.Infrastructure;

public static class ApplicationCacheFixtureTests
{
    public static async Task<List<(string Name, bool Passed, string Detail)>> RunAsync()
    {
        var results = new List<(string, bool, string)>();
        async Task Test(string name, Func<Task> body)
        {
            try { await body(); results.Add(("Application cache " + name, true, "Generated files and injected usage evidence only; no host cache was modified.")); }
            catch (Exception error) { results.Add(("Application cache " + name, false, error.Message)); }
        }
        static void Check(bool condition, string detail) { if (!condition) throw new InvalidOperationException(detail); }
        await Test("VS Code scans only three regenerated cache roots", async () =>
        {
            using var fixture = new Fixture(); string code = fixture.Code("Code");
            var expected = new[] { fixture.Write(code, "Cache/Cache_Data/data_0"), fixture.Write(code, "Code Cache/js/compiled"), fixture.Write(code, "CachedData/build-id/compiled") };
            foreach (string retained in new[] { "User/settings.json", "User/workspaceStorage/chat.log", "User/globalStorage/state.vscdb", "User/History/edit.log", "Backups/unsaved.log", "extensions/extension/code.js", "CachedExtensionVSIXs/extension.vsix", "GPUCache/data_0", "ShaderCache/data_0", "DawnGraphiteCache/data_0", "Local Storage/leveldb/data", "Session Storage/session", "logs/diagnostic.log", "Partitions/vscode-browser/Cache/index" }) fixture.Write(code, retained);
            var category = (await fixture.Provider.ReadAsync(default)).Single();
            Check(category.ApplicationKey == "vscode" && category.RequiresClosedApplications && category.Group == "Applications", "VS Code identity or required closed-app guard is absent.");
            Check(category.Targets.Count == 3 && category.Targets.All(target => new[] { "Cache", "Code Cache", "CachedData" }.Contains(Path.GetFileName(target.Path))), "Selection includes unapproved profile storage.");
            var engine = new ManagedCleanupEngine([category], new WindowsCleanupProcessGuard(new Usage()));
            var scan = await engine.ScanAsync([category.Id], [], default);
            Check(scan.Candidates.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(expected), "Native metadata scan reached settings, backups, workspace data or unapproved caches.");
            Check(scan.Candidates.All(item => item.Action == "Permanently delete") && category.Consequence.Contains("slower"), "Action consequence or next-launch cost is missing.");
        });
        await Test("stable and Insiders are bounded distinct editions", async () =>
        {
            using var fixture = new Fixture();
            foreach (string name in new[] { "Code", "Code - Insiders", "Code - OSS", "Code - Insider", "Code-old" }) fixture.Write(fixture.Code(name), "Cache/data");
            var first = await fixture.Provider.ReadAsync(default); var second = await fixture.Provider.ReadAsync(default);
            Check(first.Count == 2 && first.Select(category => category.Id).Distinct().Count() == 2 && first.Select(category => category.Id).SequenceEqual(second.Select(category => category.Id)), "Edition identities collide or unreviewed editor forks were guessed.");
            Check(first.All(category => category.ApplicationKey == "vscode") && first.Any(category => category.Name.Contains("Insiders")), "Both supported editions are not guarded consistently.");
        });
        await Test("unidentified or non-directory cache roots are omitted", async () =>
        {
            using var fixture = new Fixture(); string root = Path.Combine(fixture.Roaming, "Code");
            fixture.Write(root, "Cache/data");
            Check((await fixture.Provider.ReadAsync(default)).Count == 0, "Arbitrary Cache folder was treated as an editor user-data profile.");
            string insiders = fixture.Code("Code - Insiders"); fixture.Write(insiders, "Cache");
            Check((await fixture.Provider.ReadAsync(default)).Count == 0, "A regular file named Cache was treated as a recursive cleanup root.");
        });
        await Test("both editor process names and resource use block actions", async () =>
        {
            using var fixture = new Fixture(); fixture.Write(fixture.Code("Code"), "Cache/index");
            var category = (await fixture.Provider.ReadAsync(default)).Single(); var usage = new Usage(); var guard = new WindowsCleanupProcessGuard(usage);
            Check((await guard.CheckAsync(category, default)).Safe, "Closed fixture editor refused.");
            Check(usage.Names.SequenceEqual(new[] { "Code", "Code - Insiders" }), "Stable or Insiders processes were omitted from usage checks.");
            foreach (string name in usage.Names)
            {
                usage.Running = name;
                var scan = await new ManagedCleanupEngine([category], guard).ScanAsync([category.Id], [], default);
                Check(scan.Candidates.Count == 0 && scan.Categories.Single().Status == "Blocked", "Running editor was scanned as safe.");
            }
            usage.Running = null; usage.Locked = true;
            Check(!(await guard.CheckAsync(category, default)).Safe, "Locked editor cache index was treated as unused.");
        });
        await Test("explicit protections continue to override editor cache categories", async () =>
        {
            using var fixture = new Fixture(); string code = fixture.Code("Code");
            fixture.Write(code, "Cache/keep"); string permitted = fixture.Write(code, "Code Cache/compiled");
            var category = (await fixture.Provider.ReadAsync(default)).Single();
            var scan = await new ManagedCleanupEngine([category], new WindowsCleanupProcessGuard(new Usage())).ScanAsync([category.Id], [Path.Combine(code, "Cache")], default);
            Check(scan.Candidates.Count == 1 && scan.Candidates[0].Path == permitted && scan.Issues.Any(issue => issue.Reason.Contains("Protected")), "New category bypassed the user's protected location.");
        });
        return results;
    }
    private sealed class Usage : ICleanupUsageProbe
    {
        public string? Running; public bool Locked; public string[] Names = [];
        public CleanupProcessCheck CheckProcesses(IReadOnlyList<string> names)
        { Names = names.ToArray(); return new(Running is null || !names.Contains(Running), "Injected editor process state."); }
        public CleanupProcessCheck CheckResources(IReadOnlyList<string> paths) => new(!Locked, "Injected resource state.");
    }
    private sealed class Fixture : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "PcDashboard-code-cache-fixture-" + Guid.NewGuid().ToString("N"));
        public string Roaming { get; }
        public WindowsCleanupCategoryProvider Provider { get; }
        public Fixture()
        {
            string local = Path.Combine(root, "Local"); Roaming = Path.Combine(root, "Roaming");
            Directory.CreateDirectory(local); Directory.CreateDirectory(Roaming); Provider = new(new(local, Roaming));
        }
        public string Code(string edition) { string path = Path.Combine(Roaming, edition); Directory.CreateDirectory(Path.Combine(path, "User")); return path; }
        public string Write(string folder, string relative)
        { string path = Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar)); Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, "Generated fixture only"); return path; }
        public void Dispose()
        {
            string full = Path.GetFullPath(root);
            if (Path.GetDirectoryName(full) == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) && Path.GetFileName(full).StartsWith("PcDashboard-code-cache-fixture-", StringComparison.Ordinal)) Directory.Delete(full, true);
        }
    }
}
