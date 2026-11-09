using System;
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
    private async Task RunBrowserProfilesVerificationAsync(string output, Action<string, bool, string> assert)
    {
        string fixture = Path.Combine(Path.GetTempPath(), "PcDashboard-browser-ui-" + Guid.NewGuid().ToString("N"));
        string profile = Path.Combine(fixture, "Portable profile"), cache = Path.Combine(profile, "Cache");
        Directory.CreateDirectory(cache);
        string executable = Path.Combine(fixture, "chrome.exe"); File.WriteAllBytes(executable, new byte[128]);
        File.WriteAllText(Path.Combine(profile, "Preferences"), "{\"profile\":{\"name\":\"Generated fixture\"}}");
        File.WriteAllText(Path.Combine(cache, "generated.cache"), "Fixture cache; never selected for cleanup.");
        File.WriteAllText(Path.Combine(profile, "Bookmarks"), "Preserved fixture bookmarks");
        var previousStore = registeredBrowserStore;
        verificationBrowserIdentity = new VerificationBrowserInspector(); registeredBrowserStore = new(dataDirectory, verificationBrowserIdentity);
        Button ButtonNamed(DependencyObject owner, string name) => VisualDescendants<Button>(owner).Single(b => AutomationProperties.GetName(b) == name);
        void Click(DependencyObject owner, string name) { ButtonNamed(owner, name).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)); UpdateLayout(); }
        void Save(Window window, string name)
        {
            window.UpdateLayout(); var bitmap = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth), (int)Math.Ceiling(window.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(window); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); using var file = File.Create(Path.Combine(output, name)); encoder.Save(file);
        }
        try
        {
            registeredBrowserStore.Save([]); registeredBrowserReport = null; cleanupGroup = "Browsers"; OpenCleanup(); UpdateLayout();
            Click(content, "Browser profiles");
            assert("browser registration is a storage drill-down with empty initial selection", vm.CurrentPage == "Browser profiles" && !ButtonNamed(content, "Remove profile").IsEnabled
                && !navigation.ContainsKey("Browser profiles"), "The four primary navigation areas remain unchanged; only explicit registration can add a custom profile.");
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var watch = Stopwatch.StartNew();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
            timer.Tick += async (_, _) => {
                var dialog = Application.Current.Windows.OfType<Window>().LastOrDefault(w => w != this && w.Title == "Add browser profile");
                if (dialog is null) { if (watch.Elapsed > TimeSpan.FromSeconds(20)) { timer.Stop(); completion.TrySetException(new TimeoutException("Profile editor did not open.")); } return; }
                timer.Stop();
                try
                {
                    TextBox Field(string name) => VisualDescendants<TextBox>(dialog).Single(t => AutomationProperties.GetName(t) == name);
                    Field("Profile name").Text = "Portable fixture"; Field("Browser executable").Text = executable; Field("Profile folder").Text = profile;
                    VisualDescendants<ComboBox>(dialog).Single().SelectedItem = RegisteredBrowserFamily.Chrome;
                    Save(dialog, "28-browser-profile-editor-dark.png"); Click(dialog, "Verify & save");
                    while (dialog.IsVisible && watch.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(25);
                    assert("browser profile editor validates and saves without cleaning", !dialog.IsVisible && registeredBrowserStore.Load().Count == 1
                        && File.Exists(Path.Combine(cache, "generated.cache")) && File.Exists(Path.Combine(profile, "Bookmarks")), "Only a generated profile definition is stored. Identity inspector is synthetic; no personal browser files or processes are changed.");
                }
                catch (Exception ex) { assert("browser profile editor", false, ex.ToString()); }
                finally { if (dialog.IsVisible) dialog.Close(); completion.TrySetResult(); }
            };
            App.ApplyTheme("Dark"); timer.Start(); Click(content, "Add profile"); await completion.Task; timer.Stop();
            var reopened = new RegisteredBrowserProfileStore(dataDirectory, verificationBrowserIdentity).Load();
            assert("registered browser definition survives reopening its store", reopened.Count == 1 && reopened[0].ProfilePath == profile && reopened[0].Label == "Portable fixture",
                "The registration is saved in the same isolated app profile; no selected categories, files or cleanup approval are stored.");
            await CheckBrowserProfilesAsync(); Width = 800; Height = 600; Navigate("Browser profiles"); UpdateLayout(); Save(this, "29-browser-profiles-compact-dark.png");
            assert("registered browser list remains compact and reports verified identity", registeredBrowserReport?.Profiles.Count(p => p.Valid) == 1
                && VisualDescendants<ScrollViewer>(content).All(s => s.ExtentWidth <= s.ViewportWidth + 1), "At 800×600 the profile list does not require horizontal scrolling; the full selected path is available below the table.");
            App.ApplyTheme("Light"); Navigate("Browser profiles"); UpdateLayout(); Save(this, "30-browser-profiles-light.png");
            await DiscoverCleanupAsync(); cleanupGroup = "Browsers"; OpenCleanup(); UpdateLayout();
            assert("registered profile contributes only unselected cache scope", cleanupEngine!.Categories.Count(c => c.Group == "Browsers") == 1
                && cleanupEngine.Categories.Where(c => c.Group == "Browsers").All(c => c.Kind == CleanupCategoryKind.Cache && c.Targets.All(t => t.Path.StartsWith(profile, StringComparison.OrdinalIgnoreCase)))
                && cleanupSelected.Count == 0 && cleanupScan is null, "The registration enters the existing analyze/review workflow without cookies, history, bookmarks or prior approval.");
            Navigate("Browser profiles"); UpdateLayout(); var table = VisualDescendants<DataGrid>(content).Single(); table.SelectedItem = table.Items[0]; Click(content, "Remove profile");
            assert("removing a browser registration invalidates analysis and preserves files", new RegisteredBrowserProfileStore(dataDirectory, verificationBrowserIdentity).Load().Count == 0
                && cleanupEngine is null && cleanupSelected.Count == 0 && File.Exists(Path.Combine(cache, "generated.cache")) && File.Exists(Path.Combine(profile, "Bookmarks")), "Remove profile changes only the saved definition; it does not delete a browser profile or cache.");

            string firefoxProfile = Path.Combine(fixture, "Firefox persistent"), firefoxLocal = Path.Combine(fixture, "Firefox local");
            string firefoxCache = Path.Combine(firefoxLocal, "cache2", "entries"), firefoxExe = Path.Combine(fixture, "firefox.exe");
            Directory.CreateDirectory(firefoxProfile); Directory.CreateDirectory(firefoxCache); File.WriteAllBytes(firefoxExe, new byte[128]);
            File.WriteAllText(Path.Combine(firefoxProfile, "prefs.js"), "// Mozilla User Preferences\nuser_pref(\"fixture\", true);");
            File.WriteAllText(Path.Combine(firefoxProfile, "places.sqlite"), "Preserved generated bookmark/history file");
            File.WriteAllText(Path.Combine(firefoxCache, "generated.cache"), "Generated cache only; no cleanup executed.");
            var firefoxDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var firefoxWatch = Stopwatch.StartNew();
            var firefoxTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
            firefoxTimer.Tick += async (_, _) => {
                var dialog = Application.Current.Windows.OfType<Window>().LastOrDefault(w => w != this && w.Title == "Add browser profile");
                if (dialog is null) { if (firefoxWatch.Elapsed > TimeSpan.FromSeconds(20)) { firefoxTimer.Stop(); firefoxDone.TrySetException(new TimeoutException("Firefox editor did not open.")); } return; }
                firefoxTimer.Stop();
                try
                {
                    TextBox Field(string name) => VisualDescendants<TextBox>(dialog).Single(t => AutomationProperties.GetName(t) == name);
                    var family = VisualDescendants<ComboBox>(dialog).Single(); var local = Field("Firefox local cache folder");
                    bool hiddenForChrome = !local.IsVisible; family.SelectedItem = RegisteredBrowserFamily.Firefox; dialog.UpdateLayout();
                    Field("Profile name").Text = "Firefox local fixture"; Field("Browser executable").Text = firefoxExe;
                    Field("Profile folder").Text = firefoxProfile; local.Text = firefoxLocal;
                    dialog.Width = 500; dialog.Height = 480; dialog.UpdateLayout();
                    local.BringIntoView(); dialog.UpdateLayout(); var localPoint = local.TranslatePoint(new Point(), dialog);
                    bool localReachable = localPoint.Y >= 0 && localPoint.Y + local.ActualHeight <= dialog.ActualHeight;
                    var editorScroll = VisualDescendants<ScrollViewer>(dialog).First(view => view.Content is StackPanel); editorScroll.ScrollToBottom(); dialog.UpdateLayout();
                    var saveButton = ButtonNamed(dialog, "Verify & save"); var savePoint = saveButton.TranslatePoint(new Point(), dialog);
                    assert("Firefox local-folder control is conditional and reachable", hiddenForChrome && local.IsVisible && localReachable
                        && savePoint.Y >= 0 && savePoint.Y + saveButton.ActualHeight <= dialog.ActualHeight && editorScroll.ExtentWidth <= editorScroll.ViewportWidth + 1,
                        "At 500×480 the optional Firefox field and save action can each scroll into the editor viewport without horizontal scrolling; no additional navigation route.");
                    Save(dialog, "31-firefox-local-cache-editor.png"); Click(dialog, "Verify & save");
                    while (dialog.IsVisible && firefoxWatch.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(25);
                    var savedFirefox = new RegisteredBrowserProfileStore(dataDirectory, verificationBrowserIdentity).Load().SingleOrDefault();
                    assert("Firefox local association saves both folder identities through the editor", !dialog.IsVisible && savedFirefox is not null && savedFirefox.FirefoxLocalCachePath == firefoxLocal
                        && !string.IsNullOrWhiteSpace(savedFirefox.FirefoxLocalCacheDirectoryIdentity) && !string.IsNullOrWhiteSpace(savedFirefox.FirefoxCacheDirectoryIdentity),
                        "Generated persistent and local folders are separately chosen and survive a fresh store; no association is inferred.");
                }
                catch (Exception ex) { assert("Firefox local editor", false, ex.ToString()); }
                finally { if (dialog.IsVisible) dialog.Close(); firefoxDone.TrySetResult(); }
            };
            Navigate("Browser profiles");
            await Dispatcher.InvokeAsync(() => UpdateLayout(), DispatcherPriority.Render);
            firefoxTimer.Start(); Click(content, "Add profile"); await firefoxDone.Task; firefoxTimer.Stop();
            await CheckBrowserProfilesAsync(); await DiscoverCleanupAsync();
            var firefoxCategories = cleanupEngine!.Categories.Where(category => category.Id.StartsWith("registered-browser.", StringComparison.Ordinal)).ToArray();
            assert("registered Firefox exposes only the explicit local cache and starts unselected", firefoxCategories.Length == 1
                && firefoxCategories[0].Targets.Count == 1 && firefoxCategories[0].Targets[0].Path == Path.Combine(firefoxLocal, "cache2")
                && cleanupSelected.Count == 0 && File.Exists(Path.Combine(firefoxProfile, "places.sqlite")),
                "Persistent bookmark/history files and cookie controls remain outside registration; only the selected local cache2 enters existing analysis.");
            registeredBrowserStore.Save([]); InvalidateBrowserCleanup();
        }
        finally
        {
            registeredBrowserStore = previousStore; verificationBrowserIdentity = null; registeredBrowserReport = null;
            cleanupEngine = null; cleanupScan = null; cleanupSelected.Clear(); cleanupFiles.Clear();
            if (Directory.Exists(fixture)) Directory.Delete(fixture, true);
        }
    }

    private sealed class VerificationBrowserInspector : IBrowserProfileIdentityInspector
    {
        public Task<SignedExecutableEvidence> InspectAsync(string executablePath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool firefox = Path.GetFileName(executablePath).Equals("firefox.exe", StringComparison.OrdinalIgnoreCase);
            string company = firefox ? "Mozilla Corporation" : "Google LLC";
            return Task.FromResult(new SignedExecutableEvidence(executablePath, new string('A', 64), "CN=" + company, company, "Synthetic", company,
                firefox ? "Firefox" : "Google Chrome", "1.0.0.0", "1.0.0.0", "x64", firefox ? "firefox.exe" : "chrome.exe"));
        }
    }
}
