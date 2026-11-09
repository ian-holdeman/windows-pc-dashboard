using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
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
    private async Task RunCleanupVerificationAsync(string output, Action<string, bool, string> assert)
    {
        string root = Path.Combine(Path.GetTempPath(), "PcDashboard-cleanup-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string FileAt(string folder, string name)
        {
            string directory = Path.Combine(root, folder); Directory.CreateDirectory(directory);
            string file = Path.Combine(directory, name); File.WriteAllText(file, "Generated cleanup UI fixture; no personal data."); return file;
        }
        string cache = FileAt("Cache", "selected.cache"), excluded = FileAt("Cache", "excluded.cache"), temporary = FileAt("Temp", "generated.tmp"), history = FileAt("Browser", "History");
        var deletion = new VerificationCleanupDeletion(root); var bins = new VerificationBinBackend();
        var testClock = (VerificationClock)clock; var clockShift = DateTimeOffset.UtcNow - testClock.UtcNow; testClock.ShiftUtc(clockShift);
        var previousBinService = recycleBinService; var previousProtection = vm.Preferences.ProtectedPaths.ToArray();
        vm.Preferences.ProtectedPaths.Clear();
        verificationCleanupCategories = [
            new("fixture.temp", "Windows", "Temporary files", "Generated temporary data", "Permanently removes fixture temporary files.", CleanupCategoryKind.TemporaryFiles, [new(Path.GetDirectoryName(temporary)!)], TimeSpan.Zero),
            new("fixture.cache", "Browsers", "Demo browser · Default cache", "Generated cache data", "Permanently removes fixture cache. Bookmarks and passwords remain.", CleanupCategoryKind.Cache, [new(Path.GetDirectoryName(cache)!)], TimeSpan.Zero, true, "fixture"),
            new("fixture.history", "Browsers", "Demo browser · Default history", "Generated history database", "Permanently removes local browsing history; synced history may return.", CleanupCategoryKind.BrowsingData, [new(history, false, true)], TimeSpan.Zero, true, "fixture")];
        verificationCleanupGuard = new VerificationCleanupGuard(); verificationCleanupDeletion = deletion; recycleBinService = new(bins);
        cleanupEngine = null; cleanupDiscoveryAttempted = true; cleanupRuleStore = new(dataDirectory); cleanupRuleStore.Save([]);
        Button NamedButton(DependencyObject owner, string name) => VisualDescendants<Button>(owner).Single(b => AutomationProperties.GetName(b) == name);
        void Click(DependencyObject owner, string name) { NamedButton(owner, name).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)); UpdateLayout(); }
        void Save(Window window, string filename)
        {
            window.UpdateLayout(); var bitmap = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth), (int)Math.Ceiling(window.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(window); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); using var file = File.Create(Path.Combine(output, filename)); encoder.Save(file);
        }
        async Task WaitUntil(Func<bool> predicate)
        {
            var watch = Stopwatch.StartNew(); while (!predicate()) { if (watch.Elapsed > TimeSpan.FromSeconds(20)) throw new TimeoutException("Cleanup fixture did not settle."); await Task.Delay(20); }
        }
        async Task Modal(string title, Func<Task> open, Func<Window, Task> inspect, string? image = null)
        {
            var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var watch = Stopwatch.StartNew();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
            timer.Tick += async (_, _) => {
                var dialog = Application.Current.Windows.OfType<Window>().LastOrDefault(w => w != this && w.Title == title);
                if (dialog is null) { if (watch.Elapsed > TimeSpan.FromSeconds(20)) { timer.Stop(); assert(title, false, "Expected cleanup dialog did not open."); complete.TrySetResult(); } return; }
                timer.Stop();
                try { dialog.UpdateLayout(); await inspect(dialog); if (image is not null) Save(dialog, image); }
                catch (Exception ex) { assert(title, false, ex.Message); }
                finally { dialog.Close(); complete.TrySetResult(); }
            };
            timer.Start(); await open(); await complete.Task; timer.Stop();
        }
        Task Open(Action action) { action(); return Task.CompletedTask; }
        try
        {
            Width = 1000; Height = 680; App.ApplyTheme("Dark"); storageView = "Cleanup"; cleanupGroup = "Windows";
            await DiscoverCleanupAsync(); OpenCleanup(); UpdateLayout();
            assert("cleanup checklist defaults off and uses compact groups", cleanupSelected.Count == 0 && !NamedButton(content, "Analyze selected").IsEnabled
                && VisualDescendants<Button>(content).Count(b => AutomationProperties.GetName(b).StartsWith("Cleanup ")) == 4
                && !VisualDescendants<ComboBox>(content).Any(), "Four direct category groups; no selection or maintenance runs on opening the page.");
            Click(content, "Caches & temp");
            assert("cleanup quick selection excludes browsing data and custom rules", cleanupSelected.SetEquals(["fixture.temp", "fixture.cache"]), "Caches & temp never opts into browser history/cookies or custom personal folders.");
            await AnalyzeCleanupAsync(); UpdateLayout();
            assert("category analysis exposes only selected fixture files", cleanupFiles.Count == 3 && File.Exists(history) && deletion.Calls == 0, "Read-only scan populated exact metadata candidates from the two selected categories.");
            Click(content, "Cleanup Browsers"); Save(this, "22-cleanup-dark.png");
            assert("cleanup groups retain checked state and analyzed counts", cleanupSelected.Count == 2 && VisualDescendants<CheckBox>(content).Single(c => AutomationProperties.GetName(c).Contains("cache")).IsChecked == true
                && NamedButton(content, "Review cleanup").IsEnabled, "Group switches preserve explicit choices; the review action becomes available only after analysis.");
            var historyCheck = VisualDescendants<CheckBox>(content).Single(c => AutomationProperties.GetName(c).Contains("history")); historyCheck.IsChecked = true;
            assert("newly checked categories require another analysis", !NamedButton(content, "Review cleanup").IsEnabled, "A category checked after scanning cannot silently disappear from the next approval."); historyCheck.IsChecked = false;
            await Modal("Review cleanup files", () => Open(ShowCleanupFiles), dialog => {
                var table = VisualDescendants<DataGrid>(dialog).Single();
                var filter = VisualDescendants<TextBox>(dialog).Single(t => AutomationProperties.GetName(t) == "Filter cleanup files");
                filter.Text = "excluded.cache"; Click(dialog, "Exclude all listed");
                assert("cleanup file search changes only the displayed selection", table.Items.Count == 1 && cleanupFiles.Single(f => f.Path == excluded).Selected == false
                    && cleanupFiles.Where(f => f.Path != excluded).All(f => f.Selected), "Filtering never silently removes hidden selections or includes unrelated files.");
                filter.Text = "";
                return Task.CompletedTask;
            }, "23-cleanup-files-dark.png");
            assert("file exclusions reduce the exact cleanup selection", SelectedCleanupFiles().Count() == 2 && cleanupFiles.Single(f => f.Path == excluded).Selected == false, "An excluded file remains in the preview but leaves the approved plan.");
            await Modal("Review cleanup", () => Open(ReviewManagedCleanup), dialog => {
                dialog.Width = 560; dialog.UpdateLayout();
                var confirm = NamedButton(dialog, "Clean reviewed items"); var ack = VisualDescendants<CheckBox>(dialog).Single();
                var table = VisualDescendants<DataGrid>(dialog).Single(); var selected = table.Items.Cast<ManagedCleanupItem>().ToArray();
                confirm.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                assert("cleanup approval names exact files and gates irreversible actions", !confirm.IsEnabled && deletion.Calls == 0
                    && selected.Length == 2 && selected.All(i => i.Path != excluded && i.Path != history)
                    && ack.Content.ToString()!.Contains("cannot be undone") && ack.Content.ToString()!.Contains("closed"), "Unchecked acknowledgement cannot invoke the adapter, and the reviewed plan excludes unchecked files and categories.");
                var ackText = VisualDescendants<TextBlock>(ack).Single();
                assert("cleanup acknowledgement wraps in the smallest review window", ackText.TextWrapping == TextWrapping.Wrap && ackText.ActualHeight > 25 && ackText.ActualWidth < 500, "Irreversible-action and closed-app terms stay readable at the review dialog's minimum width.");
                return Task.CompletedTask;
            }, "24-cleanup-approval-dark.png");
            await Modal("Review cleanup", () => Open(ReviewManagedCleanup), async dialog => {
                VisualDescendants<CheckBox>(dialog).Single().IsChecked = true; Click(dialog, "Clean reviewed items");
                await WaitUntil(() => !maintenanceBusy);
                assert("reviewed cleanup executes only generated selected fixtures", deletion.Calls == 2 && !File.Exists(cache) && !File.Exists(temporary) && File.Exists(excluded) && File.Exists(history)
                    && cleanupScan is null && cleanupFiles.Count == 0, "The actual action handler used a root-confined native deletion wrapper; excluded files survived and used scan state was invalidated.");
                assert("cleanup outcomes persist in local history", store.Read("selected.cache").Any(r => r.Summary.Contains("Deleted")), "Per-file verified outcomes are recorded in the isolated UI test profile.");
            });
            App.ApplyTheme("Light"); OpenCleanup(); UpdateLayout(); Save(this, "25-cleanup-light.png");
            Navigate("Custom rules");
            await Modal("Add cleanup rule", () => Open(() => EditCustomRule(null)), dialog => {
                TextBox Field(string name) => VisualDescendants<TextBox>(dialog).Single(t => AutomationProperties.GetName(t) == name);
                Field("Rule name").Text = "Generated logs"; Field("Folder").Text = root; Field("Filename pattern").Text = "*.log"; Field("Minimum age in days").Text = "14";
                Click(dialog, "Save rule"); return Task.CompletedTask;
            });
            var saved = new CustomCleanupRuleStore(dataDirectory).Load();
            assert("custom rule editor persists folder pattern age and recursion only", saved.Count == 1 && saved[0].Path == root && saved[0].IncludePattern == "*.log" && saved[0].MinimumAgeDays == 14 && saved[0].Recursive && cleanupEngine is null,
                "The real editor saved a bounded definition and invalidated earlier analysis; no approval or selected file list was persisted.");
            await DiscoverCleanupAsync(); cleanupGroup = "Custom"; OpenCleanup(); UpdateLayout();
            assert("saved custom rule appears as an unselected cleanup category", cleanupEngine!.Categories.Any(c => c.Id == "custom." + saved[0].Id) && cleanupSelected.Count == 0, "Reloaded rules need a new explicit selection and analysis.");
            await Modal("Edit cleanup rule", () => Open(() => EditCustomRule(saved[0])), dialog => {
                VisualDescendants<TextBox>(dialog).Single(t => AutomationProperties.GetName(t) == "Minimum age in days").Text = "30"; Click(dialog, "Save rule"); return Task.CompletedTask;
            });
            assert("custom rule edits replace the definition and expire scan state", new CustomCleanupRuleStore(dataDirectory).Load().Single().MinimumAgeDays == 30 && cleanupEngine is null, "The real edit dialog updates the stable rule ID without duplicating it or carrying an approval forward.");
            Navigate("Custom rules"); UpdateLayout(); var rulesTable = VisualDescendants<DataGrid>(content).Single(); rulesTable.SelectedItem = rulesTable.Items[0]; Click(content, "Remove rule");
            assert("remove custom rule leaves matching files untouched", new CustomCleanupRuleStore(dataDirectory).Load().Count == 0 && File.Exists(excluded) && File.Exists(history), "Removing a definition performs no cleanup.");

            App.ApplyTheme("Dark"); Navigate("Recycle Bin"); await InspectRecycleBinsAsync(); UpdateLayout();
            assert("recycle bin inspection defaults all volumes off", recycleBins.Count == 2 && recycleBins.All(b => !b.Selected) && bins.EmptyCalls == 0, "Synthetic volume inspection does not approve or empty any bin.");
            recycleBins[0].Selected = true;
            await Modal("Review Recycle Bin", ReviewRecycleBinsAsync, dialog => {
                var confirm = NamedButton(dialog, "Permanently empty reviewed bins"); var ack = VisualDescendants<CheckBox>(dialog).Single();
                var selected = VisualDescendants<DataGrid>(dialog).Single().Items.Cast<RecycleBinVolume>().ToArray(); confirm.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                assert("bin review requires whole-bin permanent acknowledgement", !confirm.IsEnabled && bins.EmptyCalls == 0 && selected.Length == 1 && selected[0].RootPath == "C:\\"
                    && ack.Content.ToString()!.Contains("arriving"), "Exact selected volume and new-arrival consequence are shown; unchecked confirmation cannot execute."); return Task.CompletedTask;
            }, "26-recycle-bin-review-dark.png");
            await Modal("Review Recycle Bin", ReviewRecycleBinsAsync, async dialog => {
                VisualDescendants<CheckBox>(dialog).Single().IsChecked = true; Click(dialog, "Permanently empty reviewed bins"); await WaitUntil(() => !maintenanceBusy);
                assert("bin action empties only the approved fake volume", bins.EmptyCalls == 1 && bins.EmptiedRoot == "C:\\" && recycleBins.Count == 0, "Fake backend only: no Windows Shell empty call or actual bin change. Snapshot selection is invalidated after execution.");
            });
            await DiscoverCleanupAsync(); Width = 800; Height = 600; cleanupGroup = "Browsers"; OpenCleanup(); UpdateLayout(); Save(this, "27-cleanup-compact-dark.png");
            assert("cleanup checklist fits the compact window without horizontal scrolling", VisualDescendants<ScrollViewer>(content).Where(s => AutomationProperties.GetName(s) == "Cleanup category checklist").All(s => s.ExtentWidth <= s.ViewportWidth + 1)
                && VisualDescendants<CheckBox>(content).Count() == 2, "Populated category names wrap and direct group buttons fit the compact window.");
        }
        finally
        {
            verificationCleanupCategories = []; verificationCleanupGuard = null; verificationCleanupDeletion = null; cleanupEngine = null;
            cleanupScan = null; cleanupFiles.Clear(); cleanupSelected.Clear(); recycleBinService = previousBinService; recycleBins.Clear();
            vm.Preferences.ProtectedPaths.Clear(); vm.Preferences.ProtectedPaths.AddRange(previousProtection);
            testClock.ShiftUtc(-clockShift);
            // Only this generated GUID directory is removed; no discovered category is a fixture cleanup target.
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
    private sealed class VerificationCleanupGuard : ICleanupProcessGuard
    {
        public Task<CleanupProcessCheck> CheckAsync(CleanupCategory category, CancellationToken cancellationToken) => Task.FromResult(new CleanupProcessCheck(true, "Synthetic closed-app fixture"));
    }
    private sealed class VerificationCleanupDeletion(string root) : IPermanentCleanupAdapter
    {
        public int Calls { get; private set; }
        public PermanentCleanupOutcome Delete(ManagedCleanupItem item, Func<bool> revalidate, CancellationToken cancellationToken)
        {
            if (!Path.GetFullPath(item.Path).StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Fixture target escaped its generated root.");
            Calls++; return new WindowsPermanentCleanupAdapter().Delete(item, revalidate, cancellationToken);
        }
    }
    private sealed class VerificationBinBackend : IRecycleBinBackend
    {
        public int EmptyCalls { get; private set; }
        public string? EmptiedRoot { get; private set; }
        public IReadOnlyList<string> GetVolumeRoots() => ["C:\\", "D:\\"];
        public Task<RecycleBinVolume> InspectAsync(string root, CancellationToken cancellationToken) => Task.FromResult(new RecycleBinVolume(
            root == "C:\\" ? @"\\?\Volume{11111111-1111-1111-1111-111111111111}\" : @"\\?\Volume{22222222-2222-2222-2222-222222222222}\",
            root, EmptiedRoot == root ? 0 : 2, EmptiedRoot == root ? 0 : 512, DateTimeOffset.UtcNow, true, "Synthetic bin metadata", new string('A', 64)));
        public Task<RecycleBinNativeOutcome> EmptyAsync(RecycleBinVolume expected) { EmptyCalls++; EmptiedRoot = expected.RootPath; return Task.FromResult(new RecycleBinNativeOutcome(true, 0, "Fake bin only")); }
    }
}
