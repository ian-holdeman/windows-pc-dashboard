using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace PcDashboard.Infrastructure;

public sealed record CleanupDiscoveryPaths(string LocalAppData, string RoamingAppData)
{
    public string? RecentFiles { get; init; }
    public static CleanupDiscoveryPaths CurrentUser() => new(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)) { RecentFiles = Environment.GetFolderPath(Environment.SpecialFolder.Recent) };
}

/// <summary>Known current-user cache locations only. Discovery reads file metadata, never browser databases or browsing content.</summary>
public sealed class WindowsCleanupCategoryProvider(CleanupDiscoveryPaths? paths = null)
{
    private readonly CleanupDiscoveryPaths paths = paths ?? CleanupDiscoveryPaths.CurrentUser();
    private readonly List<string> limitations = [];
    public IReadOnlyList<string> Limitations => new ReadOnlyCollection<string>(limitations.ToArray());
    public const int MaximumProfilesPerBrowser = 40;
    public const int MaximumCategories = 384;
    public const int MaximumErrorReportsPerStore = 64;
    public Task<IReadOnlyList<CleanupCategory>> ReadAsync(CancellationToken cancellationToken) => Task.Run<IReadOnlyList<CleanupCategory>>(() => Read(cancellationToken), cancellationToken);

    private IReadOnlyList<CleanupCategory> Read(CancellationToken ct)
    {
        limitations.Clear();
        var categories = new List<CleanupCategory>();
        if (!OrdinaryLocalDirectory(paths.LocalAppData) || !OrdinaryLocalDirectory(paths.RoamingAppData))
            throw new InvalidOperationException("Current-user application-data directories are unavailable or redirected through links.");
        AddWindows(categories, ct);
        foreach (var browser in new[]
        {
            ("chrome", "Chrome", @"Google\Chrome\User Data"), ("chrome", "Chrome Beta", @"Google\Chrome Beta\User Data"),
            ("chrome", "Chrome Dev", @"Google\Chrome Dev\User Data"), ("chrome", "Chrome Canary", @"Google\Chrome SxS\User Data"),
            ("edge", "Edge", @"Microsoft\Edge\User Data"), ("edge", "Edge Beta", @"Microsoft\Edge Beta\User Data"),
            ("edge", "Edge Dev", @"Microsoft\Edge Dev\User Data"), ("edge", "Edge Canary", @"Microsoft\Edge SxS\User Data"),
            ("brave", "Brave", @"BraveSoftware\Brave-Browser\User Data"), ("brave", "Brave Beta", @"BraveSoftware\Brave-Browser-Beta\User Data"),
            // Brave's Windows install modes give Nightly a separate product/profile directory.
            // https://github.com/brave/brave-core/blob/master/chromium_src/chrome/install_static/chromium_install_modes.h
            ("brave", "Brave Nightly", @"BraveSoftware\Brave-Browser-Nightly\User Data")
        })
        {
            ct.ThrowIfCancellationRequested(); string root = Path.Combine(paths.LocalAppData, browser.Item3);
            foreach (var profile in Profiles(root, chromium: true, ct)) AddChromium(categories, browser.Item1, browser.Item2, profile, profile);
        }
        foreach (string edition in new[] { "Opera Stable", "Opera GX Stable" })
        {
            ct.ThrowIfCancellationRequested();
            string profile = Path.Combine(paths.RoamingAppData, "Opera Software", edition), cache = Path.Combine(paths.LocalAppData, "Opera Software", edition);
            if (OrdinaryLocalDirectory(profile) && OrdinaryFile(Path.Combine(profile, "Preferences"))) AddChromium(categories, "opera", edition == "Opera Stable" ? "Opera" : "Opera GX", profile, cache);
            foreach (var child in Profiles(profile, chromium: true, ct)) AddChromium(categories, "opera", edition == "Opera Stable" ? "Opera" : "Opera GX", child, Path.Combine(cache, Path.GetFileName(child)));
        }
        AddFirefox(categories, ct);
        foreach (var app in new[] { ("discord", "Discord", "discord"), ("discord", "Discord PTB", "discordptb"), ("discord", "Discord Canary", "discordcanary"),
                     ("slack", "Slack", "Slack"), ("teams", "Teams classic", @"Microsoft\Teams") })
        {
            ct.ThrowIfCancellationRequested(); var root = Path.Combine(paths.RoamingAppData, app.Item3);
            var targets = Directories(root, "Cache", "Code Cache");
            if (targets.Count > 0) categories.Add(Category(app.Item1, "Applications", app.Item2 + " cache", "Downloaded interface and code cache.",
                "Permanently removes regenerable cache files. The app may load more slowly next time. Messages, sign-in data, settings and downloads are not selected.", CleanupCategoryKind.Cache, targets, TimeSpan.Zero, root));
        }
        AddCodeCaches(categories, ct);
        AddLauncherCaches(categories, ct);
        // Spotify Storage is intentionally excluded: it may contain deliberately downloaded offline music.
        limitations.Add("Firefox history stays in Firefox because places.sqlite also contains bookmarks. Use Firefox's own Clear History command.");
        limitations.Add("Custom browser profile locations and portable installations are not discovered automatically. Offline site data, sessions, passwords, bookmarks and extensions are not selected.");
        if (categories.Count > MaximumCategories) limitations.Add("Cleanup discovery reached its category limit; remaining profiles were not added.");
        return new ReadOnlyCollection<CleanupCategory>(categories.Take(MaximumCategories).OrderBy(x => GroupOrder(x.Group)).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray());
    }
    private void AddLauncherCaches(List<CleanupCategory> categories, CancellationToken ct)
    {
        // CEF cache roots also contain cookies and persistent HTML5 storage; never delete the whole root.
        // https://github.com/chromiumembedded/cef/blob/master/include/internal/cef_types.h
        // Steam's observed default Windows CEF profile is htmlcache/Default. The older root-level
        // profile is supported only when it has its own Preferences marker; no custom paths are guessed.
        ct.ThrowIfCancellationRequested();
        string steam = Path.Combine(paths.LocalAppData, "Steam", "htmlcache");
        var steamTargets = CefResourceCaches(steam);
        if (steamTargets.Count > 0) categories.Add(Category("steam", "Applications", "Steam web cache",
            "Cached store and library interface resources and compiled web code.",
            "Permanently removes regenerable web caches. Steam may load more slowly next time. Games, saves, downloads, sign-in data, sessions, offline content and GPU/shader caches are not selected.",
            CleanupCategoryKind.Cache, steamTargets, TimeSpan.Zero, steam));
        // Epic documents these exact three web-cache versions. Its full reset is deliberately narrowed
        // to resource/code subdirectories here so login/session data is retained.
        // https://www.epicgames.com/help/en-US/c-Category_Fortnite/c-ConsoleTroubleshooting_ConnectionIssues/a000086158
        ct.ThrowIfCancellationRequested();
        string epic = Path.Combine(paths.LocalAppData, "EpicGamesLauncher", "Saved");
        var epicTargets = new[] { "webcache", "webcache_4147", "webcache_4430" }
            .SelectMany(name => CefResourceCaches(Path.Combine(epic, name))).ToArray();
        if (epicTargets.Length > 0) categories.Add(Category("epic", "Applications", "Epic Games Launcher web cache",
            "Cached launcher web resources and compiled code in supported cache versions.",
            "Permanently removes regenerable web caches. The launcher may load more slowly next time. Games, saves, downloads, sign-in data, sessions, offline content and GPU/shader caches are not selected.",
            CleanupCategoryKind.Cache, epicTargets, TimeSpan.Zero, epic));
    }
    private static IReadOnlyList<CleanupTarget> CefResourceCaches(string root)
    {
        if (!OrdinaryLocalDirectory(root)) return [];
        return new[] { root, Path.Combine(root, "Default") }
            .Where(profile => OrdinaryLocalDirectory(profile) && OrdinaryFile(Path.Combine(profile, "Preferences")))
            .SelectMany(profile => Directories(profile, "Cache", "Code Cache")).ToArray();
    }
    private void AddCodeCaches(List<CleanupCategory> categories, CancellationToken ct)
    {
        // Microsoft identifies Cache/Code Cache/CachedData as regenerated resource/compiled-code caches:
        // https://github.com/microsoft/vscode/issues/243635
        // https://github.com/microsoft/vscode/blob/main/src/vs/code/electron-utility/sharedProcess/contrib/codeCacheCleaner.ts
        // Default Windows user-data roots derive from APPDATA and the product name; custom/portable roots are not guessed:
        // https://github.com/microsoft/vscode/blob/main/src/vs/platform/environment/node/userDataPath.ts
        foreach (var edition in new[] { ("Code", "Visual Studio Code"), ("Code - Insiders", "Visual Studio Code Insiders") })
        {
            ct.ThrowIfCancellationRequested();
            string root = Path.Combine(paths.RoamingAppData, edition.Item1);
            if (!OrdinaryLocalDirectory(root) || !OrdinaryLocalDirectory(Path.Combine(root, "User"))) continue;
            var targets = Directories(root, "Cache", "Code Cache", "CachedData");
            if (targets.Count == 0) continue;
            categories.Add(Category("vscode", "Applications", edition.Item2 + " cache", "Cached web resources and compiled editor code in the default user-data folder.",
                "Permanently removes regenerable resource and compiled-code caches. The next launch may be slower. Settings, unsaved-file backups, extensions, workspace data, edit/chat history and GPU/shader caches are not selected.",
                CleanupCategoryKind.Cache, targets, TimeSpan.Zero, root));
        }
    }
    private void AddWindows(List<CleanupCategory> categories, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string temporary = Path.Combine(paths.LocalAppData, "Temp");
        if (OrdinaryLocalDirectory(temporary)) categories.Add(new("windows.user-temp", "Windows", "Temporary files", "Current-user temporary files older than seven days.",
            "Permanently removes old temporary files. Files in use and protected content are skipped. No Recycle Bin recovery.", CleanupCategoryKind.TemporaryFiles, [new(temporary)], TimeSpan.FromDays(7)));
        string dumps = Path.Combine(paths.LocalAppData, "CrashDumps");
        if (OrdinaryLocalDirectory(dumps))
        {
            var targets = TopFiles(dumps, "*.dmp", 128, ct).Select(x => new CleanupTarget(x, Recursive: false, ExactFile: true)).ToArray();
            if (targets.Length > 0) categories.Add(new("windows.crash-dumps", "Windows", "Crash dumps", "User application crash dumps older than seven days.",
                "Permanently removes crash-diagnostic files. They cannot be used to investigate those crashes afterward.", CleanupCategoryKind.TemporaryFiles, targets, TimeSpan.FromDays(7)));
        }
        AddErrorReports(categories, ct);
        // Recent is a known folder; use Windows' resolved current-user location. Explicit fixture paths
        // may use the documented roaming default. Never invoke SHAddToRecentDocs(NULL), resolve links,
        // or traverse AutomaticDestinations/CustomDestinations (which can contain pinned Jump Lists).
        // https://learn.microsoft.com/en-us/windows/win32/shell/knownfolderid
        // https://learn.microsoft.com/en-us/windows/win32/api/shlobj_core/nf-shlobj_core-shaddtorecentdocs
        string recent = paths.RecentFiles ?? Path.Combine(paths.RoamingAppData, "Microsoft", "Windows", "Recent");
        if (OrdinaryLocalDirectory(recent)) categories.Add(new("windows.recent-shortcuts", "Windows", "Recent file shortcuts",
            "Top-level shortcuts in your Windows Recent folder only.",
            "Permanently removes only the selected Recent-folder shortcuts. Their target files remain. Pinned items, Jump Lists and other application or Quick Access history are not cleared. Windows may create new shortcuts later. No Recycle Bin recovery.",
            CleanupCategoryKind.ShellHistory, [new(recent, Recursive: false, IncludePattern: "*.lnk")], TimeSpan.Zero));
    }
    private void AddErrorReports(List<CleanupCategory> categories, CancellationToken ct)
    {
        // WER distinguishes current-user archive/queue from machine stores; only the ordinary
        // default user stores are offered. Machine-wide reports stay in Windows Storage/Disk Cleanup.
        // https://learn.microsoft.com/en-us/windows/win32/api/werapi/ne-werapi-report_store_types
        // https://learn.microsoft.com/en-us/windows/win32/api/werapi/nf-werapi-werstoreopen
        foreach (var store in new[] { ("ReportArchive", "windows.error-report-archive", "Archived error reports", false),
                                      ("ReportQueue", "windows.error-report-queue", "Queued error reports", true) })
        {
            ct.ThrowIfCancellationRequested();
            string root = Path.Combine(paths.LocalAppData, "Microsoft", "Windows", "WER", store.Item1);
            if (!OrdinaryLocalDirectory(root)) continue;
            string[] reports;
            try { reports = Directory.EnumerateDirectories(root).Take(MaximumErrorReportsPerStore + 1).ToArray(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { limitations.Add("A current-user Windows error-report store could not be enumerated."); continue; }
            if (reports.Length > MaximumErrorReportsPerStore) limitations.Add("Windows error-report discovery reached its 64-report limit per store.");
            var targets = new List<CleanupTarget>();
            foreach (string report in reports.Take(MaximumErrorReportsPerStore))
            {
                ct.ThrowIfCancellationRequested();
                if (OrdinaryLocalDirectory(report) && OrdinaryFile(Path.Combine(report, "Report.wer"))) targets.Add(new(report));
            }
            if (targets.Count == 0) continue;
            categories.Add(new(store.Item2, "Windows", store.Item3,
                "Current-user diagnostic report files older than thirty days.",
                store.Item4 ? "Permanently removes old queued diagnostics, including reports that may not have been sent. Those files cannot be used to investigate the failures afterward. No Recycle Bin recovery."
                            : "Permanently removes old archived diagnostics. Those files cannot be used to investigate the failures afterward. No Recycle Bin recovery.",
                CleanupCategoryKind.TemporaryFiles, targets.AsReadOnly(), TimeSpan.FromDays(30), RequiresClosedApplications: true, ApplicationKey: "windows-wer"));
        }
    }
    private void AddChromium(List<CleanupCategory> categories, string key, string name, string profile, string cacheProfile)
    {
        string label = name + " · " + ProfileLabel(profile);
        var cache = Directories(cacheProfile, "Cache", "Code Cache");
        if (cache.Count > 0) categories.Add(Category(key, "Browsers", label + " cache", "Cached web resources and compiled site code.",
            "Permanently removes regenerable browser cache. Pages may load more slowly next time; passwords, bookmarks, sessions and downloaded files are not selected.", CleanupCategoryKind.Cache, cache, TimeSpan.Zero, profile));
        var history = DatabaseFiles(profile, "History");
        if (history.Count > 0) categories.Add(Category(key, "Browsers", label + " history & download records", "Local visit history and the browser's download list.",
            "Permanently removes local browsing history and download-list records together. Downloaded files, bookmarks, passwords and session files remain. Synced history may return from your account.", CleanupCategoryKind.BrowsingData, history, TimeSpan.Zero, profile));
        var cookies = DatabaseFiles(profile, "Cookies").Concat(DatabaseFiles(Path.Combine(profile, "Network"), "Cookies")).ToArray();
        if (cookies.Length > 0) categories.Add(Category(key, "Browsers", label + " cookies", "Local cookie databases only.",
            "Permanently removes cookies and may sign you out of websites. Saved passwords, bookmarks, local storage, offline site data and extensions are not selected.", CleanupCategoryKind.BrowsingData, cookies, TimeSpan.Zero, profile));
    }
    private void AddFirefox(List<CleanupCategory> categories, CancellationToken ct)
    {
        string roaming = Path.Combine(paths.RoamingAppData, "Mozilla", "Firefox", "Profiles"), local = Path.Combine(paths.LocalAppData, "Mozilla", "Firefox", "Profiles");
        foreach (var profile in Profiles(roaming, chromium: false, ct))
        {
            string localProfile = Path.Combine(local, Path.GetFileName(profile)), label = "Firefox · " + ProfileLabel(profile);
            var cache = Directories(localProfile, "cache2", "startupCache");
            if (cache.Count > 0) categories.Add(Category("firefox", "Browsers", label + " cache", "Firefox HTTP and startup cache.",
                "Permanently removes regenerable cache. Firefox and pages may load more slowly next time; bookmarks, passwords, sessions and extensions are not selected.", CleanupCategoryKind.Cache, cache, TimeSpan.Zero, profile));
            var cookies = DatabaseFiles(profile, "cookies.sqlite");
            if (cookies.Count > 0) categories.Add(Category("firefox", "Browsers", label + " cookies", "Local Firefox cookie database only.",
                "Permanently removes cookies and may sign you out of websites. Bookmarks, passwords, history, local storage and extensions are not selected.", CleanupCategoryKind.BrowsingData, cookies, TimeSpan.Zero, profile));
        }
    }
    private IEnumerable<string> Profiles(string root, bool chromium, CancellationToken ct)
    {
        if (!OrdinaryLocalDirectory(root)) yield break;
        string[] candidates;
        try { candidates = Directory.EnumerateDirectories(root).Take(201).ToArray(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { limitations.Add("A browser profile directory could not be enumerated."); yield break; }
        if (candidates.Length > 200) limitations.Add("Browser profile discovery reached its 200-entry root limit.");
        candidates = candidates.Take(200).Where(directory => !chromium || IsChromiumProfileName(Path.GetFileName(directory))).ToArray();
        if (candidates.Length > MaximumProfilesPerBrowser) limitations.Add("Browser profile discovery reached its 40-profile limit.");
        foreach (var directory in candidates.Take(MaximumProfilesPerBrowser))
        {
            ct.ThrowIfCancellationRequested();
            if (!OrdinaryLocalDirectory(directory)) continue;
            if (!OrdinaryFile(Path.Combine(directory, chromium ? "Preferences" : "prefs.js"))) continue;
            yield return directory;
        }
    }
    private static bool IsChromiumProfileName(string folder) => folder is "Default" or "Guest Profile" || Regex.IsMatch(folder, @"^Profile [0-9]{1,4}$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static IReadOnlyList<CleanupTarget> Directories(string root, params string[] names) => names.Select(x => Path.Combine(root, x)).Where(OrdinaryLocalDirectory).Select(x => new CleanupTarget(x)).ToArray();
    private static IReadOnlyList<CleanupTarget> DatabaseFiles(string root, string name)
    {
        if (!OrdinaryLocalDirectory(root) || !OrdinaryFile(Path.Combine(root, name))) return [];
        // Sidecars are listed explicitly before the main database; generic profile/directory deletion is never used.
        // Include absent sidecar paths too: the engine records their absence and blocks a newly-created WAL/journal at action time.
        return new[] { name + "-journal", name + "-wal", name + "-shm", name }.Select(x => Path.Combine(root, x))
            .Select(x => new CleanupTarget(x, Recursive: false, ExactFile: true)).ToArray();
    }
    private IEnumerable<string> TopFiles(string directory, string pattern, int limit, CancellationToken ct)
    {
        string[] files;
        try { files = Directory.EnumerateFiles(directory, pattern).Take(limit + 1).ToArray(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { limitations.Add("A Windows cleanup directory could not be enumerated."); yield break; }
        if (files.Length > limit) limitations.Add("Windows diagnostic discovery reached its file limit.");
        foreach (var file in files.Take(limit)) { ct.ThrowIfCancellationRequested(); if (OrdinaryFile(file)) yield return file; }
    }
    private static CleanupCategory Category(string key, string group, string name, string description, string consequence, CleanupCategoryKind kind, IReadOnlyList<CleanupTarget> targets, TimeSpan age, string profile)
    {
        string id = key + "." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(StoragePathPolicy.Canonical(profile).ToUpperInvariant() + "|" + name))).ToLowerInvariant()[..16];
        return new(id, group, name, description, consequence, kind, targets, age, RequiresClosedApplications: true, ApplicationKey: key);
    }
    private static string ProfileLabel(string path) => Path.GetFileName(path) is "Opera Stable" or "Opera GX Stable" ? "Default" : Path.GetFileName(path);
    private static int GroupOrder(string group) => group == "Windows" ? 0 : group == "Browsers" ? 1 : 2;
    internal static bool OrdinaryLocalDirectory(string path) => SafePath(path, directory: true);
    internal static bool OrdinaryFile(string path) => SafePath(path, directory: false);
    private static bool SafePath(string path, bool directory)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) || path.IndexOf(':', 2) >= 0) return false;
            var attributes = File.GetAttributes(path);
            if (StoragePathPolicy.UnsafeAttributes(attributes) || ((attributes & FileAttributes.Directory) != 0) != directory) return false;
            for (var parent = Path.GetDirectoryName(path); parent != null; parent = Path.GetDirectoryName(parent))
                if (StoragePathPolicy.UnsafeAttributes(File.GetAttributes(parent))) return false;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }
}
