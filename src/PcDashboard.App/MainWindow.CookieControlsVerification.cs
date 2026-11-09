using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PcDashboard.Infrastructure;

namespace PcDashboard.App;

public sealed partial class MainWindow
{
    private async Task RunCookieControlsVerificationAsync(string output, Action<string, bool, string> assert)
    {
        string root = Path.Combine(Path.GetTempPath(), "PcDashboard-cookie-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string database = Path.Combine(root, "cookies.sqlite"), bookmark = Path.Combine(root, "places.sqlite");
        File.WriteAllText(Path.Combine(root, "prefs.js"), "// Mozilla User Preferences");
        File.WriteAllText(bookmark, "Generated bookmark/history sentinel");
        long recent = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeMilliseconds() * 1000;
        long older = DateTimeOffset.UtcNow.AddDays(-2).ToUnixTimeMilliseconds() * 1000;
        using (var db = new CookieUiDatabase(database))
        {
            db.Execute("PRAGMA user_version=17; CREATE TABLE moz_cookies(id INTEGER PRIMARY KEY,originAttributes TEXT NOT NULL DEFAULT '',name TEXT,value TEXT,host TEXT,path TEXT,expiry INTEGER,lastAccessed INTEGER,creationTime INTEGER,isSecure INTEGER,isHttpOnly INTEGER,inBrowserElement INTEGER DEFAULT 0,sameSite INTEGER DEFAULT 0,schemeMap INTEGER DEFAULT 0,isPartitionedAttributeSet INTEGER DEFAULT 0,updateTime INTEGER,CONSTRAINT moz_uniqueid UNIQUE(name,host,path,originAttributes));");
            db.Execute($"INSERT INTO moz_cookies(id,originAttributes,name,value,host,path,creationTime) VALUES(1,'','keep','keep-secret','keep.example.test','/',{recent}),(2,'','drop','remove-secret','drop.example.test','/',{recent}),(3,'','older','old-secret','older.example.test','/',{older});");
        }
        var previousStore = cookieOptionsStore; var previousProtection = vm.Preferences.ProtectedPaths.ToArray();
        var previousHistoryHook = verificationBeforeRecordAction;
        var fixtureClock = (VerificationClock)clock; var clockShift = DateTimeOffset.UtcNow - fixtureClock.UtcNow; fixtureClock.ShiftUtc(clockShift);
        var previousCategories = verificationCleanupCategories; var previousGuard = verificationCleanupGuard;
        vm.Preferences.ProtectedPaths.Clear(); cookieOptionsStore = new(Path.Combine(root, "controls"));
        verificationCleanupCategories = [new("fixture.cookies", "Browsers", "Firefox · Fixture cookies", "Generated cookies", "Remove selected cookie records.", CleanupCategoryKind.BrowsingData,
            new[] { "", "-journal", "-wal", "-shm" }.Select(s => new CleanupTarget(database + s, false, true)).ToArray(), TimeSpan.Zero, true, "firefox")];
        verificationCleanupGuard = new VerificationCleanupGuard(); cleanupEngine = null; ClearCleanupAnalysis(); cleanupSelected.Clear();
        Button ButtonNamed(DependencyObject owner, string name) => VisualDescendants<Button>(owner).Single(b => AutomationProperties.GetName(b) == name);
        void Click(DependencyObject owner, string name) { ButtonNamed(owner, name).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)); UpdateLayout(); }
        void Save(Window window, string name)
        {
            window.UpdateLayout(); var bitmap = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth), (int)Math.Ceiling(window.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(window); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); using var file = File.Create(Path.Combine(output, name)); encoder.Save(file);
        }
        string Scalar(string sql) { using var db = new CookieUiDatabase(database); return db.Scalar(sql); }
        async Task Modal(string title, Action open, Func<Window, Task> inspect)
        {
            var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var watch = Stopwatch.StartNew();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
            timer.Tick += async (_, _) => {
                var dialog = Application.Current.Windows.OfType<Window>().LastOrDefault(w => w != this && w.Title == title);
                if (dialog is null) { if (watch.Elapsed > TimeSpan.FromSeconds(20)) { timer.Stop(); complete.TrySetException(new TimeoutException(title + " did not open.")); } return; }
                timer.Stop();
                try { await inspect(dialog); }
                catch (Exception ex) { assert(title, false, ex.ToString()); }
                finally { if (dialog.IsVisible) dialog.Close(); complete.TrySetResult(); }
            };
            timer.Start(); open(); await complete.Task; timer.Stop();
        }
        try
        {
            App.ApplyTheme("Dark"); Width = 800; Height = 600; cleanupGroup = "Browsers"; await DiscoverCleanupAsync(); OpenCleanup(); UpdateLayout();
            assert("cookie controls stay inside the browser cleanup group", ButtonNamed(content, "Cookie controls").IsEnabled && cleanupSelected.Count == 0
                && !navigation.ContainsKey("Cookie controls"), "No additional primary destination or automatic cleanup is introduced.");
            VisualDescendants<CheckBox>(content).Single().IsChecked = true;
            await Modal("Cookie controls", EditCookieControls, dialog => {
                VisualDescendants<ComboBox>(dialog).Single().SelectedValue = BrowserCookieRange.Last24Hours;
                VisualDescendants<TextBox>(dialog).Single(t => AutomationProperties.GetName(t) == "Domains whose cookies must be kept").Text = ".KEEP.EXAMPLE.TEST";
                Save(dialog, "31-cookie-controls-dark.png"); Click(dialog, "Save controls"); return Task.CompletedTask;
            });
            var reopened = new BrowserCookieOptionsStore(Path.Combine(root, "controls")).Load();
            assert("cookie range and keep domains persist without approval", reopened.Range == BrowserCookieRange.Last24Hours && reopened.KeepDomains.SequenceEqual(new[] { "keep.example.test" })
                && cleanupSelected.SetEquals(new[] { "fixture.cookies" }) && cleanupScan is null, "Domain normalization survives reopening the store; category choice remains but analysis must be renewed.");
            await AnalyzeCleanupAsync(); UpdateLayout();
            var entries = SelectedCookiePlans();
            assert("cookie analysis selects records while respecting keep domains and time", entries.Length == 1 && entries[0].Analysis.Plan!.Summary is { SelectedCookies: 1, KeptByDomain: 1, OutsideTimeRange: 1 }
                && cleanupFiles.Count == 0 && Scalar("SELECT count(*) FROM moz_cookies") == "3", string.Join(" | ", cookieAnalyses.Values.SelectMany(x => x).Select(x => x.Analysis.Detail)));
            Save(this, "32-cookie-analysis-compact-dark.png");
            assert("cookie category fits compact cleanup checklist", VisualDescendants<ScrollViewer>(content).Where(s => AutomationProperties.GetName(s) == "Cleanup category checklist").All(s => s.ExtentWidth <= s.ViewportWidth + 1)
                && ButtonNamed(content, "Review cleanup").IsEnabled, "Cookie counts replace byte estimates in the existing row and cookie-only review is available.");
            await Modal("Review cleanup", ReviewManagedCleanup, dialog => {
                var confirm = ButtonNamed(dialog, "Clean reviewed items"); confirm.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                string text = string.Join(" ", VisualDescendants<TextBlock>(dialog).Select(t => t.Text));
                assert("cookie review exposes keep policy and requires acknowledgement", !confirm.IsEnabled && Scalar("SELECT count(*) FROM moz_cookies") == "3"
                    && text.Contains("keep.example.test") && text.Contains("Past 24 hours") && text.Contains("may sign you out") && text.Contains(database)
                    && !text.Contains("keep-secret") && !text.Contains("remove-secret"), "The preview contains policy and counts, never cookie values; unchecked confirmation cannot modify the database.");
                Save(dialog, "33-cookie-review-dark.png"); return Task.CompletedTask;
            });
            await Modal("Review cleanup", ReviewManagedCleanup, async dialog => {
                VisualDescendants<CheckBox>(dialog).Single().IsChecked = true; Click(dialog, "Clean reviewed items");
                var watch = Stopwatch.StartNew(); while (maintenanceBusy) { if (watch.Elapsed > TimeSpan.FromSeconds(30)) throw new TimeoutException("Cookie fixture cleanup did not settle."); await Task.Delay(25); }
                assert("cookie action deletes only the approved generated record", Scalar("SELECT group_concat(id,',') FROM (SELECT id FROM moz_cookies ORDER BY id)") == "1,3"
                    && Scalar("SELECT value FROM moz_cookies WHERE id=1") == "keep-secret" && Scalar("SELECT value FROM moz_cookies WHERE id=3") == "old-secret"
                    && Scalar("PRAGMA quick_check") == "ok" && File.ReadAllText(bookmark) == "Generated bookmark/history sentinel", "Actual native SQLite action on generated rows. " + cleanupStatus);
                assert("used cookie approval expires and history omits private values", cookieAnalyses.Count == 0 && cleanupScan is null
                    && store.Read("Firefox · Fixture cookies").Any(r => r.Summary.Contains("Completed"))
                    && store.Read("keep-secret").Count == 0 && store.Read("remove-secret").Count == 0, "Only aggregate outcomes enter local history; analysis is discarded after execution. " + string.Join(" | ", store.Read("Fixture cookies").Select(r => r.Summary + " " + r.Detail)));
            });
            await AnalyzeCleanupAsync(); UpdateLayout();
            assert("zero matching cookies cannot create another cleanup approval", SelectedCookiePlans().Length == 0 && !ButtonNamed(content, "Review cleanup").IsEnabled, "Kept and older records remain without a redundant destructive action.");
            await Modal("Cookie controls", EditCookieControls, dialog => {
                App.ApplyTheme("Light"); Save(dialog, "34-cookie-controls-light.png"); Click(dialog, "Save controls"); return Task.CompletedTask;
            });
            assert("saving cookie controls invalidates previous analysis", cookieAnalyses.Count == 0 && analyzedCleanupCategories.Count == 0 && cleanupSelected.Count == 1, "Explicit selection survives while stale analysis and approval do not.");
            string cache = Path.Combine(root, "Cache", "generated.cache"); Directory.CreateDirectory(Path.GetDirectoryName(cache)!); File.WriteAllText(cache, "Generated mixed-cleanup fixture");
            using (var db = new CookieUiDatabase(database)) db.Execute($"INSERT INTO moz_cookies(id,originAttributes,name,value,host,path,creationTime) VALUES(4,'','mixed','fixture-only','mixed.example.test','/',{recent})");
            verificationCleanupCategories = verificationCleanupCategories!.Append(new CleanupCategory("fixture.cookie-cache", "Browsers", "Firefox · Fixture cache", "Generated cache", "Removes generated cache only.",
                CleanupCategoryKind.Cache, [new(Path.GetDirectoryName(cache)!)], TimeSpan.Zero, true, "firefox")).ToArray();
            await DiscoverCleanupAsync(); cleanupSelected.UnionWith(new[] { "fixture.cookies", "fixture.cookie-cache" });
            await AnalyzeCleanupAsync(); UpdateLayout();
            assert("mixed analysis separates file bytes from cookie records", cleanupFiles.Count == 1 && cleanupFiles[0].Path == cache && SelectedCookiePlans().Sum(x => x.Analysis.Plan!.Summary.SelectedCookies) == 1,
                "The database itself never enters the selected-file pipeline.");
            await Modal("Review cleanup", ReviewManagedCleanup, async dialog => {
                assert("mixed review includes exact files and separate cookie counts", VisualDescendants<DataGrid>(dialog).Count() == 2 && File.Exists(cache), "One approval presents both scopes before either action starts.");
                VisualDescendants<CheckBox>(dialog).Single().IsChecked = true; Click(dialog, "Clean reviewed items");
                var watch = Stopwatch.StartNew(); while (maintenanceBusy) { if (watch.Elapsed > TimeSpan.FromSeconds(30)) throw new TimeoutException("Mixed fixture cleanup did not settle."); await Task.Delay(25); }
                assert("mixed cleanup preserves protected cookie records and unrelated data", !File.Exists(cache) && Scalar("SELECT group_concat(id,',') FROM (SELECT id FROM moz_cookies ORDER BY id)") == "1,3"
                    && File.ReadAllText(bookmark) == "Generated bookmark/history sentinel" && cookieAnalyses.Count == 0, "Only the generated approved cache file and new matching cookie were removed. " + cleanupStatus);
            });
            File.WriteAllText(cache, "Generated mixed-cleanup history-failure fixture");
            using (var db = new CookieUiDatabase(database)) db.Execute($"INSERT INTO moz_cookies(id,originAttributes,name,value,host,path,creationTime) VALUES(5,'','history-stop','history-stop-secret','history-stop.example.test','/',{recent})");
            await AnalyzeCleanupAsync(); UpdateLayout();
            int injectedHistoryFailures = 0;
            verificationBeforeRecordAction = (category, _, detail) => {
                if (category == "Cleanup" && detail.StartsWith(cache + " · ", StringComparison.OrdinalIgnoreCase))
                {
                    injectedHistoryFailures++;
                    throw new IOException("Generated outcome-delivery failure after the exact fixture file completed.");
                }
            };
            await Modal("Review cleanup", ReviewManagedCleanup, async dialog => {
                VisualDescendants<CheckBox>(dialog).Single().IsChecked = true; Click(dialog, "Clean reviewed items");
                var watch = Stopwatch.StartNew(); while (maintenanceBusy) { if (watch.Elapsed > TimeSpan.FromSeconds(30)) throw new TimeoutException("History-failure fixture cleanup did not settle."); await Task.Delay(25); }
                var resultHost = VisualDescendants<StackPanel>(dialog).Single(panel => AutomationProperties.GetName(panel) == "Action results");
                foreach (var group in VisualDescendants<Expander>(resultHost).ToArray()) group.IsExpanded = true;
                UpdateLayout();
                var outcomes = VisualDescendants<DataGrid>(resultHost).SelectMany(table => table.Items.Cast<ActionResult>()).ToArray();
                assert("a file outcome delivery failure prevents the next cookie transaction", injectedHistoryFailures == 1 && store.IsPersistent && !File.Exists(cache)
                    && Scalar("SELECT value FROM moz_cookies WHERE id=5") == "history-stop-secret" && Scalar("SELECT count(*) FROM moz_cookies") == "3"
                    && outcomes.Any(row => row.Status == "Deleted" && row.Target == cache && row.Detail.Contains("callback failed", StringComparison.OrdinalIgnoreCase))
                    && outcomes.Any(row => row.Status == "Skipped" && row.Target == database && row.Detail.Contains("History could not be saved", StringComparison.Ordinal)),
                    "The production mixed workflow sees an injected callback failure after a generated cache deletion. Its historyStopped boundary preserves the still-approved cookie database even while the History store itself remains usable.");
                assert("mixed failure results retain both terminal targets without private cookie values", outcomes.Length == 2 && cookieAnalyses.Count == 0 && cleanupScan is null
                    && VisualDescendants<TextBlock>(dialog).Any(text => AutomationProperties.GetName(text) == "Action progress summary" && text.Text.Contains("2 / 2", StringComparison.Ordinal) && text.Text.Contains("100%", StringComparison.Ordinal))
                    && store.Read("history-stop-secret").Count == 0 && File.ReadAllText(bookmark) == "Generated bookmark/history sentinel",
                    "Final reconciliation retains the completed file plus the unstarted database, shows processed-target progress, clears old approval evidence, and never records cookie values.");
                Save(dialog, "37-cookie-history-failure-results.png");
            });
            verificationBeforeRecordAction = previousHistoryHook;
            File.WriteAllText(CookieControlsStore.CachePath, "{ damaged controls"); await AnalyzeCleanupAsync();
            assert("damaged saved cookie controls hold analysis rather than dropping exclusions", SelectedCookiePlans().Length == 0 && !CookieControlsStore.HasUsableOptions
                && cookieAnalyses.Values.SelectMany(x => x).All(x => !x.Analysis.Supported) && Scalar("SELECT count(*) FROM moz_cookies") == "3", "Externally changed/unreadable controls cannot silently become an empty keep list.");
        }
        finally
        {
            verificationBeforeRecordAction = previousHistoryHook;
            cookieOptionsStore = previousStore; cookieManager = null; cookieSources.Clear(); ClearCleanupAnalysis(); cleanupSelected.Clear(); cleanupEngine = null;
            verificationCleanupCategories = previousCategories; verificationCleanupGuard = previousGuard;
            vm.Preferences.ProtectedPaths.Clear(); vm.Preferences.ProtectedPaths.AddRange(previousProtection);
            fixtureClock.ShiftUtc(-clockShift);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private sealed class CookieUiDatabase : IDisposable
    {
        private IntPtr db;
        public CookieUiDatabase(string path) { Check(N.sqlite3_open_v2(path, out db, 2 | 4 | 0x10000, IntPtr.Zero)); }
        public void Execute(string sql) { int result = N.sqlite3_exec(db, sql, IntPtr.Zero, IntPtr.Zero, out var error); if (error != IntPtr.Zero) N.sqlite3_free(error); Check(result); }
        public string Scalar(string sql)
        {
            Check(N.sqlite3_prepare_v2(db, sql, -1, out var statement, IntPtr.Zero));
            try { Check(N.sqlite3_step(statement)); return Marshal.PtrToStringUTF8(N.sqlite3_column_text(statement, 0)) ?? ""; }
            finally { N.sqlite3_finalize(statement); }
        }
        public void Dispose() { if (db != IntPtr.Zero) { N.sqlite3_close_v2(db); db = IntPtr.Zero; } }
        private static void Check(int code) { if (code is not (0 or 100 or 101)) throw new InvalidOperationException("Generated cookie UI database code " + code); }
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
