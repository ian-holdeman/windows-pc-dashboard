using PcDashboard.Infrastructure;
using System.Runtime.InteropServices;

public static class SystemApplicationCleanupFixtureTests
{
    public static async Task<List<(string Name, bool Passed, string Detail)>> RunAsync()
    {
        var results = new List<(string, bool, string)>();
        async Task Test(string name, Func<Task> body)
        {
            try { await body(); results.Add(("System/application cleanup " + name, true, "Generated fixtures and injected process state only; no host data removed.")); }
            catch (Exception error) { results.Add(("System/application cleanup " + name, false, error.Message)); }
        }
        static void Check(bool condition, string detail) { if (!condition) throw new InvalidOperationException(detail); }
        await Test("Steam targets resources and compiled code without user or shader data", async () =>
        {
            using var fixture = new Fixture(); string profile = fixture.Cef("Steam/htmlcache/Default");
            var expected = new[] { fixture.Write(profile, "Cache/Cache_Data/data_0"), fixture.Write(profile, "Code Cache/js/compiled") };
            foreach (string retained in new[] { "Network/Cookies", "Login Data", "Sessions/restore", "Local Storage/leveldb/offline", "IndexedDB/offline", "Service Worker/CacheStorage/offline", "GPUCache/data", "ShaderCache/data", "DawnCache/data", "DawnGraphiteCache/data", "GrShaderCache/data", "Preferences" }) fixture.Write(profile, retained);
            fixture.Write(fixture.Local, "Steam/userdata/game/save.dat"); fixture.Write(fixture.Local, "Steam/steamapps/shadercache/game/cache");
            var category = (await fixture.Provider.ReadAsync(default)).Single();
            Check(category.ApplicationKey == "steam" && category.RequiresClosedApplications && category.Targets.Count == 2, "Steam guard or exact resource roots changed.");
            var scan = await new ManagedCleanupEngine([category], new WindowsCleanupProcessGuard(new Usage())).ScanAsync([category.Id], [], default);
            Check(scan.Candidates.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(expected), "Steam scan reached persistent or shader data.");
            Check(category.Consequence.Contains("sign-in") && category.Consequence.Contains("shader"), "Preserved-data consequences are missing.");
        });
        await Test("legacy and current Steam layouts require their own profile marker", async () =>
        {
            using var fixture = new Fixture(); string root = Path.Combine(fixture.Local, "Steam", "htmlcache");
            fixture.Write(root, "Cache/index"); fixture.Write(root, "Default/Code Cache/compiled");
            Check((await fixture.Provider.ReadAsync(default)).Count == 0, "Unidentified cache directories were guessed.");
            fixture.Write(root, "Preferences");
            var legacy = (await fixture.Provider.ReadAsync(default)).Single();
            Check(legacy.Targets.Count == 1 && legacy.Targets[0].Path == Path.Combine(root, "Cache"), "Unmarked Default profile was included.");
            fixture.Write(root, "Default/Preferences");
            var current = (await fixture.Provider.ReadAsync(default)).Single();
            Check(current.Id == legacy.Id && current.Targets.Count == 2, "Stable app category identity changed with supported profile layout.");
        });
        await Test("Epic versions are explicitly bounded and retain account and saved data", async () =>
        {
            using var fixture = new Fixture();
            foreach (string version in new[] { "webcache", "webcache_4147", "webcache_4430", "webcache_9999", "webcache-backup" })
            {
                string profile = fixture.Cef("EpicGamesLauncher/Saved/" + version + "/Default");
                fixture.Write(profile, "Cache/Cache_Data/data_0"); fixture.Write(profile, "Code Cache/js/compiled");
                fixture.Write(profile, "Network/Cookies"); fixture.Write(profile, "Local Storage/offline"); fixture.Write(profile, "GPUCache/shaders");
            }
            fixture.Write(fixture.Local, "EpicGamesLauncher/Saved/Config/settings.ini");
            var category = (await fixture.Provider.ReadAsync(default)).Single();
            Check(category.ApplicationKey == "epic" && category.RequiresClosedApplications && category.Targets.Count == 6, "Unsupported Epic version or persistent data selected.");
            var scan = await new ManagedCleanupEngine([category], new WindowsCleanupProcessGuard(new Usage())).ScanAsync([category.Id], [], default);
            Check(scan.Candidates.Count == 6 && scan.Candidates.All(item => item.Path.EndsWith("data_0", StringComparison.Ordinal) || item.Path.EndsWith("compiled", StringComparison.Ordinal)), "Epic scan selected non-cache content.");
            Check(scan.Candidates.All(item => !item.Path.Contains("9999", StringComparison.Ordinal) && !item.Path.Contains("backup", StringComparison.Ordinal)), "Future or backup cache roots were inferred.");
        });
        await Test("Windows report archives and queue remain separate user-only diagnostic choices", async () =>
        {
            using var fixture = new Fixture();
            foreach (string store in new[] { "ReportArchive", "ReportQueue" })
            {
                fixture.Write(fixture.Wer(store, "AppCrash_fixture"), "Report.wer");
                fixture.Write(fixture.Wer(store, "Unidentified"), "attachment.dmp");
            }
            fixture.Write(fixture.Local, "Microsoft/Windows/WER/Temp/Report.wer");
            var categories = await fixture.Provider.ReadAsync(default);
            Check(categories.Count == 2 && categories.All(category => category.Targets.Count == 1 && category.MinimumAge == TimeSpan.FromDays(30)
                && category.RequiresClosedApplications && category.ApplicationKey == "windows-wer" && category.Kind == CleanupCategoryKind.TemporaryFiles), "WER scope, age or active-report guard widened.");
            Check(categories.Single(category => category.Id.EndsWith("queue", StringComparison.Ordinal)).Consequence.Contains("may not have been sent"), "Queued report loss is not disclosed.");
            Check(categories.All(category => category.Consequence.Contains("diagnostics") && category.Consequence.Contains("No Recycle Bin")), "Diagnostic-loss/permanent consequence missing.");
            Check(categories.All(category => WindowsCleanupProcessGuard.ResourceAnchors(category).Count == 1), "Exact report marker was omitted from resource-use checks.");
        });
        await Test("report age uses both creation and modification and protects personal document types", async () =>
        {
            using var fixture = new Fixture(); string report = fixture.Wer("ReportArchive", "AppCrash_fixture");
            string expected = fixture.Old(fixture.Write(report, "Report.wer"));
            string oldDump = fixture.Old(fixture.Write(report, "old.dmp"));
            string recentCreation = fixture.Write(report, "new.dmp"); File.SetLastWriteTimeUtc(recentCreation, DateTime.UtcNow.AddDays(-40));
            string recentWrite = fixture.Write(report, "updated.dmp"); File.SetCreationTimeUtc(recentWrite, DateTime.UtcNow.AddDays(-40));
            fixture.Old(fixture.Write(report, "kept.pdf"));
            var category = (await fixture.Provider.ReadAsync(default)).Single();
            var engine = new ManagedCleanupEngine([category], new WindowsCleanupProcessGuard(new Usage()));
            var scan = await engine.ScanAsync([category.Id], [], default);
            Check(scan.Candidates.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals([expected, oldDump]), "Recent diagnostic or protected document became eligible.");
            var protectedScan = await engine.ScanAsync([category.Id], [report], default);
            Check(protectedScan.Candidates.Count == 0, "Explicit report protection was bypassed.");
        });
        await Test("WER discovery has a per-store cap and cancellation", async () =>
        {
            using var fixture = new Fixture();
            for (int i = 0; i <= WindowsCleanupCategoryProvider.MaximumErrorReportsPerStore; i++) fixture.Write(fixture.Wer("ReportQueue", "AppCrash_" + i), "Report.wer");
            var category = (await fixture.Provider.ReadAsync(default)).Single();
            Check(category.Targets.Count == WindowsCleanupCategoryProvider.MaximumErrorReportsPerStore && fixture.Provider.Limitations.Any(message => message.Contains("64-report")), "Report enumeration cap or partial notice missing.");
            using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
            try { await fixture.Provider.ReadAsync(cancellation.Token); throw new InvalidOperationException("Cancelled report discovery completed."); }
            catch (OperationCanceledException) { }
        });
        await Test("launcher helpers and reporting processes all block cleanup", async () =>
        {
            using var fixture = new Fixture(); fixture.Write(fixture.Cef("Steam/htmlcache/Default"), "Cache/index");
            fixture.Write(fixture.Cef("EpicGamesLauncher/Saved/webcache"), "Cache/index"); fixture.Write(fixture.Wer("ReportArchive", "AppCrash_fixture"), "Report.wer");
            var expected = new Dictionary<string, string[]> { ["steam"] = ["steam", "steamwebhelper"],
                ["epic"] = ["EpicGamesLauncher", "EpicWebHelper", "EpicGamesLauncher-Win64-Shipping", "EpicGamesLauncher-Win32-Shipping"],
                ["windows-wer"] = ["WerFault", "WerFaultSecure", "wermgr"] };
            foreach (var category in await fixture.Provider.ReadAsync(default))
            {
                var usage = new Usage(); var guard = new WindowsCleanupProcessGuard(usage);
                Check((await guard.CheckAsync(category, default)).Safe && usage.Names.SequenceEqual(expected[category.ApplicationKey!]), "Expected helper processes were omitted.");
                foreach (string name in usage.Names)
                {
                    usage.Running = name;
                    var scan = await new ManagedCleanupEngine([category], guard).ScanAsync([category.Id], [], default);
                    Check(scan.Candidates.Count == 0 && scan.Categories.Single().Status == "Blocked", "A running application or reporting helper permitted scanning.");
                }
                usage.Running = null; usage.Locked = true;
                Check(!(await guard.CheckAsync(category, default)).Safe, "Resource use was ignored after process checks.");
            }
        });
        await Test("Brave Nightly adds the known channel without broad profile traversal", async () =>
        {
            using var fixture = new Fixture(); string root = "BraveSoftware/Brave-Browser-Nightly/User Data/";
            fixture.Write(fixture.Cef(root + "Default"), "Cache/Cache_Data/data_0");
            fixture.Write(fixture.Cef(root + "Unrecognized"), "Cache/Cache_Data/data_0");
            var first = (await fixture.Provider.ReadAsync(default)).Single(); var second = (await fixture.Provider.ReadAsync(default)).Single();
            Check(first.Name.StartsWith("Brave Nightly", StringComparison.Ordinal) && first.ApplicationKey == "brave" && first.Kind == CleanupCategoryKind.Cache
                && first.RequiresClosedApplications && first.Id == second.Id, "Nightly identity, guard or bounded profile rules changed.");
        });
        await Test("Recent shortcuts scan stays top-level and preserves Jump List and pinned data", async () =>
        {
            using var fixture = new Fixture();
            string document = fixture.Write(fixture.Local, "Documents/kept.txt");
            string shortcut = fixture.Shortcut("recent.lnk", document);
            string upperCase = fixture.Write(fixture.Recent, "also.LNK");
            foreach (string retained in new[] { "AutomaticDestinations/pinned.automaticDestinations-ms", "AutomaticDestinations/nested.lnk",
                "CustomDestinations/pinned.customDestinations-ms", "CustomDestinations/nested.lnk", "Pinned/nested.lnk", "desktop.ini", "kept.txt" }) fixture.Write(fixture.Recent, retained);
            var category = (await fixture.Provider.ReadAsync(default)).Single();
            Check(category.Id == "windows.recent-shortcuts" && category.Kind == CleanupCategoryKind.ShellHistory && !category.RequiresClosedApplications,
                "Recent history was mislabeled as a cache or requires terminating Explorer.");
            Check(category.Targets.Count == 1 && !category.Targets[0].Recursive && !category.Targets[0].ExactFile && category.Targets[0].IncludePattern == "*.lnk",
                "Recent selection is recursive or broader than shortcut files.");
            var scan = await new ManagedCleanupEngine([category]).ScanAsync([category.Id], [], default);
            Check(scan.Candidates.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals([shortcut, upperCase]), "Recent scan reached target documents, subfolders or pinned data.");
            Check(category.Consequence.Contains("target files remain") && category.Consequence.Contains("Quick Access") && category.Consequence.Contains("not cleared"), "Partial history scope or target preservation is not disclosed.");
        });
        await Test("native reviewed Recent shortcut deletion preserves target unselected link and pinned files", async () =>
        {
            using var fixture = new Fixture();
            string document = fixture.Write(fixture.Local, "Documents/kept.txt"); byte[] original = File.ReadAllBytes(document);
            string selected = fixture.Shortcut("selected.lnk", document), unselected = fixture.Shortcut("unselected.lnk", document);
            string automatic = fixture.Write(fixture.Recent, "AutomaticDestinations/pinned.automaticDestinations-ms");
            string custom = fixture.Write(fixture.Recent, "CustomDestinations/pinned.customDestinations-ms");
            var category = (await fixture.Provider.ReadAsync(default)).Single(); var engine = new ManagedCleanupEngine([category]);
            var scan = await engine.ScanAsync([category.Id], [], default); var plan = engine.CreatePlan(scan, [category.Id], [selected]);
            var resultsForPlan = await engine.ExecuteAsync(plan, engine.Approve(plan), [], default);
            Check(resultsForPlan.Count == 1 && resultsForPlan[0].Status == "Deleted" && !File.Exists(selected), "The reviewed generated shortcut did not pass native exact-file deletion.");
            Check(File.ReadAllBytes(document).SequenceEqual(original) && File.Exists(unselected) && File.Exists(automatic) && File.Exists(custom), "Shortcut cleanup changed a target, unselected shortcut or pinned Jump List.");
        });
        await Test("protected or newly locked Recent shortcuts are left untouched", async () =>
        {
            using var fixture = new Fixture(); string document = fixture.Write(fixture.Local, "Documents/kept.txt");
            string shortcut = fixture.Shortcut("locked.lnk", document); var category = (await fixture.Provider.ReadAsync(default)).Single();
            var engine = new ManagedCleanupEngine([category]);
            var protectedScan = await engine.ScanAsync([category.Id], [fixture.Recent], default);
            Check(protectedScan.Candidates.Count == 0, "Explicit Recent-folder protection was bypassed.");
            var scan = await engine.ScanAsync([category.Id], [], default); var plan = engine.CreatePlan(scan, [category.Id], [shortcut]);
            using var locked = new FileStream(shortcut, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var outcomes = await engine.ExecuteAsync(plan, engine.Approve(plan), [], default);
            Check(outcomes.Count == 1 && outcomes[0].Status != "Deleted" && File.Exists(shortcut) && File.Exists(document), "A locked shortcut or its target was removed.");
        });
        return results;
    }
    private sealed class Usage : ICleanupUsageProbe
    {
        public string? Running; public bool Locked; public string[] Names = [];
        public CleanupProcessCheck CheckProcesses(IReadOnlyList<string> names)
        { Names = names.ToArray(); return new(Running is null || !names.Contains(Running), "Injected process evidence."); }
        public CleanupProcessCheck CheckResources(IReadOnlyList<string> paths) => new(!Locked, "Injected resource evidence.");
    }
    private sealed class Fixture : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "PcDashboard-system-app-cache-fixture-" + Guid.NewGuid().ToString("N"));
        public string Local { get; }
        public string Recent { get; }
        public WindowsCleanupCategoryProvider Provider { get; }
        public Fixture()
        {
            Local = Path.Combine(root, "Local"); string roaming = Path.Combine(root, "Roaming");
            Recent = Path.Combine(roaming, "Microsoft", "Windows", "Recent");
            Directory.CreateDirectory(Local); Directory.CreateDirectory(roaming); Provider = new(new(Local, roaming));
        }
        public string Shortcut(string name, string target)
        {
            Directory.CreateDirectory(Recent); string path = Path.Combine(Recent, name);
            object? shell = null, shortcut = null;
            try
            {
                shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("Windows shortcut fixture creation is unavailable."));
                dynamic automation = shell!; shortcut = automation.CreateShortcut(path);
                dynamic link = shortcut; link.TargetPath = target; link.Save();
                return path;
            }
            finally
            {
                if (shortcut != null && Marshal.IsComObject(shortcut)) Marshal.FinalReleaseComObject(shortcut);
                if (shell != null && Marshal.IsComObject(shell)) Marshal.FinalReleaseComObject(shell);
            }
        }
        public string Cef(string relative) { string path = Path.Combine(Local, relative.Replace('/', Path.DirectorySeparatorChar)); Write(path, "Preferences"); return path; }
        public string Wer(string store, string report) => Path.Combine(Local, "Microsoft", "Windows", "WER", store, report);
        public string Write(string folder, string relative)
        { string path = Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar)); Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, "Generated fixture only"); return path; }
        public string Old(string path) { File.SetCreationTimeUtc(path, DateTime.UtcNow.AddDays(-40)); File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-40)); return path; }
        public void Dispose()
        {
            string full = Path.GetFullPath(root);
            if (Path.GetDirectoryName(full) == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) && Path.GetFileName(full).StartsWith("PcDashboard-system-app-cache-fixture-", StringComparison.Ordinal)) Directory.Delete(full, true);
        }
    }
}
