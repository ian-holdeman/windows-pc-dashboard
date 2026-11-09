using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PcDashboard.Core;
using PcDashboard.Infrastructure;
using Microsoft.Win32;

namespace PcDashboard.App;

public sealed partial class MainWindow
{
    // Non-null only in the explicitly labeled --verify-ui fixture. Production uses the Windows notification sink.
    private Action<Finding>? verificationNotificationSink;
    private IAppUninstallBackend? verificationUninstallBackend;
    private IAppxRemovalBackend? verificationAppxBackend;
    private IInnoUninstallBackend? verificationInnoBackend;

    private sealed class VerificationClock : IClock
    {
        public long Timestamp { get; private set; }
        public DateTimeOffset UtcNow { get; private set; } = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        public TimeSpan Elapsed(long earlier, long later) => TimeSpan.FromTicks(later - earlier);
        public void Advance(double seconds) { Timestamp += TimeSpan.FromSeconds(seconds).Ticks; UtcNow += TimeSpan.FromSeconds(seconds); }
        public void ShiftUtc(TimeSpan amount) => UtcNow += amount;
    }

    private async Task RunVerificationAsync(string[] args)
    {
        int outputArg = Array.IndexOf(args, "--verification-output");
        string output = outputArg >= 0 && args.Length > outputArg + 1 ? Path.GetFullPath(args[outputArg + 1]) : Path.Combine(dataDirectory, "ui-verification");
        Directory.CreateDirectory(output);
        var results = new List<object>();
        var dispatches = new List<Finding>();
        var timings = new List<double>();
        bool allPassed = true;
        var testClock = (VerificationClock)clock;
        verificationNotificationSink = dispatches.Add;
        verificationCleanupCategories = [];
        Title = "PC Dashboard · Demo data · UI verification";
        vm.Preferences.SustainedSeconds = 10;
        foreach (var text in VisualDescendants<TextBlock>(this))
            if (text.Text == Environment.MachineName) text.Text = "DEMO-PC · Demo data";

        MetricSample Sample(string key, double? value, long sequence, string device = "system", ReadingQuality quality = ReadingQuality.Good, long? acquired = null)
        {
            string unit = key switch { "cpu.utilization" or "memory.availablePercent" or "gpu.utilization" or "disk.active" => "%", "memory.available" or "memory.total" or "gpu.memory.used" or "memory.commit" or "memory.commitLimit" => "bytes", "gpu.power" => "W", "gpu.temperature" => "°C", "gpu.clock" => "MHz", "network.receive" or "network.send" or "disk.read" or "disk.write" => "B/s", "disk.latency" => "ms", "memory.pagesPerSecond" => "pages/s", _ => "flag" };
            return new(key, device, value, unit, "Demo data / scripted provider", quality, testClock.UtcNow,
                acquired ?? testClock.Timestamp, sequence, device + "; synthetic fixture, no hardware load or maintenance action.");
        }
        async Task Present(string page, params MetricSample[] samples)
        {
            var watch = Stopwatch.StartNew();
            if (samples.Length > 0) vm.Engine.Accept(new(samples, []));
            Navigate(page); RefreshVisible();
            subtitle.Text = "Demo data · scripted provider and deterministic clock";
            await Dispatcher.InvokeAsync(() => UpdateLayout(), DispatcherPriority.Render);
            await Task.Delay(30);
            UpdateLayout(); timings.Add(watch.Elapsed.TotalMilliseconds);
        }
        string VisibleText() => string.Join("\n", VisualDescendants<TextBlock>(content).Where(x => x.IsVisible).Select(x => x.Text));
        void Assert(string name, bool condition, string detail)
        { allPassed &= condition; results.Add(new { name, passed = condition, detail }); }
        async Task Capture(string name, int width, int height, string theme, double scale)
        {
            Width = width; Height = height; vm.Preferences.Theme = theme; App.ApplyTheme(theme);
            await Dispatcher.InvokeAsync(() => UpdateLayout(), DispatcherPriority.Render);
            Navigate(vm.CurrentPage); RefreshVisible(); subtitle.Text = "Demo data · scripted provider and deterministic clock";
            await Task.Delay(60); UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(ActualWidth * scale), (int)Math.Ceiling(ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            bitmap.Render(this); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(Path.Combine(output, name)); encoder.Save(stream);
        }
        async Task ChooseCategory(string category)
        {
            var control = VisualDescendants<Button>(content).Single(x => AutomationProperties.GetName(x) == category + " section");
            control.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            await Dispatcher.InvokeAsync(() => UpdateLayout(), DispatcherPriority.Render);
        }
        try
        {
            App.ApplyTheme("Light"); Width = 1000; Height = 680;
            var seedCpu = Enumerable.Range(0, 60).Select(i => 18 + 8 * Math.Sin(i * .31) + 3 * Math.Sin(i * .83)).ToArray();
            for (int i = 0; i < seedCpu.Length; i++) { vm.Engine.Accept(new([Sample("cpu.utilization", seedCpu[i], i + 1)], [])); testClock.Advance(2); }
            await Present("Activity details", Sample("cpu.utilization", 15, 61), Sample("gpu.power", 22, 1, "Demo GPU"),
                Sample("gpu.utilization", 20, 1, "Demo GPU"), Sample("memory.availablePercent", 60, 1),
                Sample("memory.available", 10_307_921_510, 1), Sample("memory.total", 17_179_869_184, 1), Sample("disk.active", 4, 1, "Demo disk"),
                Sample("gpu.temperature", 46, 1, "Demo GPU"), Sample("gpu.memory.used", 2_147_483_648, 1, "Demo GPU"), Sample("gpu.clock", 210, 1, "Demo GPU"),
                Sample("network.receive", 524288, 1, "Demo Ethernet"), Sample("network.send", 32768, 1, "Demo Ethernet"));
            vm.Engine.Accept(new([Sample("memory.commit", 8_000_000_000, 1)], new[] { new ProcessReading(100, testClock.UtcNow.UtcTicks, "Demo browser", 8, 750_000_000), new ProcessReading(101, testClock.UtcNow.UtcTicks, "Demo editor", 4, 500_000_000), new ProcessReading(102, testClock.UtcNow.UtcTicks, "Demo desktop", 2, 200_000_000), new ProcessReading(103, testClock.UtcNow.UtcTicks, "Demo player", 1, 100_000_000) })); RefreshVisible();
            await Dispatcher.InvokeAsync(() => UpdateLayout(), DispatcherPriority.Render);
            Assert("fresh CPU samples reach the category summary", VisibleText().Contains("15%"), "Actual visible WPF category value inspected.");
            Assert("CPU overview shows the current top apps", VisibleText().Contains("Demo browser") && VisibleText().Contains("8.0%"), "A current process snapshot appears beside the CPU chart with measured CPU contribution.");
            await ChooseCategory("GPU");
            Assert("GPU metrics are grouped under one visible category", VisibleText().Contains("22 W") && VisibleText().Contains("Power") && VisibleText().Contains("Temperature") && VisibleText().Contains("GPU memory") && !VisualDescendants<ComboBox>(content).Any(), "GPU submetrics share the selected device and no long metric dropdown is present.");
            var powerButton = VisualDescendants<Button>(content).Single(x => AutomationProperties.GetName(x) == "GPU · Power"); powerButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)); RefreshVisible();
            Assert("metric buttons select the correct device series", selectedTrend == "gpu.power|Demo GPU" && VisualDescendants<TrendChart>(content).Single().Unit == "W", "The live chart follows the clicked Power metric.");
            await Capture("18-gpu-category-dark.png", 1000, 680, "Dark", 1);
            vm.Engine.Accept(new([Sample("gpu.utilization", 65, 1, "Demo second GPU"), Sample("gpu.power", 45, 1, "Demo second GPU")], [])); RefreshVisible();
            var secondGpu = VisualDescendants<Button>(content).Single(x => AutomationProperties.GetName(x) == "GPU device Demo second GPU"); secondGpu.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)); RefreshVisible();
            var gpuCategoryButton = VisualDescendants<Button>(content).Single(x => AutomationProperties.GetName(x) == "GPU section");
            Assert("selected device drives both category value and detail chart", string.Join(" ", VisualDescendants<TextBlock>(gpuCategoryButton).Select(t => t.Text)).Contains("65%") && selectedTrend == "gpu.power|Demo second GPU" && VisibleText().Contains("45 W"), "A two-GPU fixture selects one exact device; the category does not display another device's busiest value.");
            activityDevices["GPU"] = "Demo GPU"; RefreshVisible();
            await ChooseCategory("Network");
            Assert("network has a dedicated section without metric dropdowns", VisibleText().Contains("Receive") && VisibleText().Contains("Send") && !VisualDescendants<ComboBox>(content).Any(), "Interface receive/send metrics are grouped together.");
            await ChooseCategory("CPU");
            await Present("Activity");
            var displayedChart = VisualDescendants<TrendChart>(content).Single();
            var originalAges = displayedChart.Points.Select(p => displayedChart.ReferenceTime - p.Time).ToArray();
            testClock.ShiftUtc(TimeSpan.FromHours(6)); RefreshVisible();
            bool forwardPreserved = originalAges.SequenceEqual(displayedChart.Points.Select(p => displayedChart.ReferenceTime - p.Time));
            testClock.ShiftUtc(TimeSpan.FromHours(-12)); RefreshVisible();
            bool backwardPreserved = originalAges.SequenceEqual(displayedChart.Points.Select(p => displayedChart.ReferenceTime - p.Time));
            testClock.ShiftUtc(TimeSpan.FromHours(6)); RefreshVisible();
            Assert("wall-clock changes preserve rendered chart positions", originalAges.Length > 30 && forwardPreserved && backwardPreserved, "The actual TrendChart projects monotonic acquisition ages; six-hour UTC jumps do not hide or collapse its points.");
            var historyChart = new TrendChart { Width = 400, Height = 150, ReferenceTime = testClock.UtcNow, WindowDuration = TimeSpan.FromDays(2.5), WindowLabel = "observed 60 hours", MaximumConnectedGap = TimeSpan.FromHours(12), Unit = "GiB",
                Points = [(testClock.UtcNow.AddDays(-3), 999), (testClock.UtcNow.AddDays(-2), 4), (testClock.UtcNow.AddDays(-1), 7)] };
            historyChart.Measure(new Size(400, 150)); historyChart.Arrange(new Rect(0, 0, 400, 150)); historyChart.UpdateLayout();
            var historyBitmap = new RenderTargetBitmap(400, 150, 96, 96, PixelFormats.Pbgra32); historyBitmap.Render(historyChart);
            byte[] gapPixel = new byte[4]; historyBitmap.CopyPixels(new Int32Rect(186, 43, 1, 1), gapPixel, 4, 0);
            string historyName = AutomationProperties.GetName(historyChart);
            Assert("longer observation charts preserve their window and missing intervals", historyName.Contains("observed 60 hours") && historyName.Contains("Minimum 4") && historyName.Contains("maximum 7") && !historyName.Contains("999") && gapPixel[3] == 0,
                "Rendered configurable history chart excludes older values from its accessible range and leaves a 24-hour observation gap unconnected.");
            await Capture("01-activity-light-1000x680.png", 1000, 680, "Light", 1);
            for (int i = 62; i <= 68; i++) { testClock.Advance(2); vm.Engine.Accept(new([Sample("cpu.utilization", 99, i)], [])); }
            await Present("Overview");
            Assert("Overview has one device route and no duplicate coverage button", VisualDescendants<Button>(content).Count(b => AutomationProperties.GetName(b) == "Devices") == 1 && !VisualDescendants<Button>(content).Any(b => AutomationProperties.GetName(b).StartsWith("Coverage")), "Coverage is a passive status; Devices is the single route.");
            Assert("sustained CPU status reaches rendered Overview", VisibleText().Contains("Sustained CPU load"), "High CPU is informational; no hardware fault inferred.");
            int ordinaryNotifications = dispatches.Count;
            vm.Engine.SnoozeNotifications(TimeSpan.FromHours(1)); testClock.Advance(2);
            var critical = Sample("thermal.critical", 1, 1, "Demo GPU");
            await Present("Overview", critical);
            Assert("critical signal reaches rendered Overview immediately", VisibleText().Contains("Critical") && VisibleText().Contains("Device reports a thermal limit"), "No ordinary sustained-load debounce applied.");
            Assert("critical bypasses ordinary notification cooldown and snooze", dispatches.Skip(ordinaryNotifications).Any(x => x.Severity == Severity.Critical), "MainWindow notification dispatch branch invoked a fixture sink; no OS toast was sent.");
            await Capture("02-critical-dark-1000x680.png", 1000, 680, "Dark", 1);
            OpenFinding(vm.Engine.Findings.Single(f => f.Severity == Severity.Critical)); UpdateLayout();
            Assert("critical finding opens the exact GPU and its evidence", vm.CurrentPage == "Activity" && activityCategory == "GPU" && activityDevices["GPU"] == "Demo GPU" && selectedTrend == "gpu.temperature|Demo GPU" && VisualDescendants<Expander>(content).Any(e => e.IsExpanded), "The Overview action opens the affected device and temperature chart with the finding evidence expanded.");
            await ChooseCategory("CPU");
            Assert("manual category selection clears the previous finding detail", activityFinding is null && !VisualDescendants<Expander>(content).Any(e => e.IsExpanded), "Exploring another category does not carry an unrelated warning's expanded details.");
            testClock.Advance(9); await Present("Overview");
            Assert("lost critical sensor stays visible with unknown status", VisibleText().Contains("Critical · current status unknown") && !VisibleText().Contains("No new issues observed"), "Expired warning retained; no false all-clear.");
            await Capture("03-missing-sensor-dark-200percent.png", 1000, 680, "Dark", 2);
            await Present("Activity details");
            Assert("expired readings become visibly stale", VisibleText().Contains("Stale"), "Rendered Activity table inspected after 8-second freshness limit plus 1-second UI interval.");
            await Present("Activity");
            await Capture("04-stale-activity-small.png", 800, 600, "Dark", 1);
            await Present("Overview", Sample("thermal.critical", 0, 2, "Demo GPU", acquired: critical.AcquiredTicks));
            Assert("old normal cannot clear rendered critical condition", VisibleText().Contains("Critical"), "Out-of-order acquisition rejected across provider → engine → rendered status.");
            testClock.Advance(1);
            await Present("Activity details", Sample("cpu.utilization", 42, 120), Sample("gpu.temperature", null, 2, "Demo GPU", ReadingQuality.Unsupported));
            await ChooseCategory("GPU");
            Assert("partial failure preserves healthy category summaries and explicit sensor states", VisibleText().Contains("42%") && VisibleText().Contains("Unsupported"), "Unavailable GPU temperature stays explicit while CPU continues.");
            await ChooseCategory("CPU");
            await Present("Activity");
            await Capture("05-partial-light-200percent.png", 1000, 680, "Light", 2);
            testClock.Advance(1); await Present("Overview", Sample("thermal.critical", 0, 3, "Demo GPU"));
            Assert("fresh explicit recovery clears critical rendered status", !VisibleText().Contains("Critical"), "Only fresh explicit device recovery clears the critical condition.");
            vm.Engine.SetMonitoring(false, "Demo pause"); vm.Engine.SetMonitoring(true);
            await Present("Activity details");
            Assert("resume waits for new acquisition before current state", VisibleText().Contains("Stale") && vm.Engine.Readings.All(x => !x.IsCurrent), "Opt-out/resume coverage gap remains visible.");
            Assert("provider-to-render latency stays within 4-second budget", timings.All(x => x <= 4000), $"Worst measured dispatcher/layout delivery: {timings.Max():F1} ms.");
            testClock.Advance(1); activityCategory = "CPU"; await Present("Activity", Sample("cpu.utilization", 37, 121, quality: ReadingQuality.Partial));
            Assert("partial fresh evidence remains explicitly partial", VisibleText().Contains("37%") && VisibleText().Contains("Partial"), "Partial quality is visible on the category and current chart, not silently labeled only Live.");
            testClock.Advance(1);
            await Present("Activity details", Enumerable.Range(0, MetricEngine.MaximumSeries).Select(i => Sample("gpu.power", 20 + i, 1, "Demo rotating " + i.ToString("000"))).ToArray());
            await ChooseCategory("GPU");
            var deviceSelector = VisualDescendants<ListBox>(content).Single(x => AutomationProperties.GetName(x) == "GPU devices");
            int beforeReplacement = deviceSelector.Items.Count;
            testClock.Advance(1); vm.Engine.Accept(new([Sample("gpu.power", 45, 1, "Demo replacement")], [])); RefreshVisible();
            deviceSelector = VisualDescendants<ListBox>(content).Single(x => AutomationProperties.GetName(x) == "GPU devices");
            Assert("device choices refresh identity when the bounded series count is unchanged", beforeReplacement == MetricEngine.MaximumSeries && deviceSelector.Items.Count == beforeReplacement && deviceSelector.Items.Cast<Choice>().Any(c => c.Id == "Demo replacement"),
                "The bounded device list follows identity, and does not mix metric keys into device choices.");
            activityDevices["GPU"] = "Demo removed"; pinnedActivityDevices.Add("GPU"); RefreshVisible();
            Assert("missing selected device clears its previous rendered trend", VisualDescendants<TrendChart>(content).Single().Points.Count == 0 && VisibleText().Contains("Selected device or reading is unavailable"),
                "An unavailable identity cannot leave a previous device's chart labeled as current.");
            await RunMaintenanceVerificationAsync(output, Assert);
            await RunActionDialogFailureVerificationAsync(Assert);
            await RunAccessibilityVerification(Assert);
            await RunActivityInteractionVerificationAsync(Assert);
            await RunSavedActivityVerificationAsync(output, Assert);
            await RunCleanupVerificationAsync(output, Assert);
            await RunBrowserProfilesVerificationAsync(output, Assert);
            await RunCookieControlsVerificationAsync(output, Assert);
            await RunSoftwareGuidanceVerificationAsync(output, Assert);
            await RunReleaseVerificationAsync(output, Assert);
            await RunHistoryPolishVerificationAsync(output, Assert);
            await RunActionProgressVerificationAsync(output, Assert);
        }
        catch (Exception error)
        { allPassed = false; results.Add(new { name = "UI verification execution", passed = false, detail = error.ToString() }); }
        finally
        {
            watchdog.Stop(); verificationNotificationSink = null;
            var json = JsonSerializer.Serialize(new
            {
                completedUtc = DateTimeOffset.UtcNow,
                applicationVersion = typeof(App).Assembly.GetName().Version?.ToString(),
                demoData = true,
                tests = results,
                worstDeliveryMilliseconds = timings.Count > 0 ? timings.Max() : (double?)null,
                deliveryBudgetMilliseconds = 4000,
                visibleFreshnessSeconds = 8,
                uiRefreshSeconds = 1,
                notificationDispatches = dispatches.Count,
                limitations = "App-native WPF bitmaps at 100% and simulated 200% DPI, actual UI Automation peers, routed keyboard navigation and WPF focus traversal. Physical mixed-DPI monitors, OS high-contrast, physical keyboard/screen-reader behavior and Windows notification presentation were not automated. Fixture sink verifies MainWindow dispatch without creating OS notifications. Live sensor accuracy is a separate probe."
            }, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(Path.Combine(output, "ui-verification.json"), json);
            Quit(); Environment.ExitCode = allPassed ? 0 : 1;
        }
    }

    private static IEnumerable<T> VisualDescendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed) yield return typed;
            foreach (var nested in VisualDescendants<T>(child)) yield return nested;
        }
    }

    private async Task RunMaintenanceVerificationAsync(string output, Action<string, bool, string> assert)
    {
        const string product = "{12345678-1234-1234-1234-123456789ABC}";
        var app = new InstalledApp("CurrentUser/Registry64/" + product, "Demo editor", "1.0.0", "Demo vendor", "64-bit registry", "Demo data / fixture registry", "MsiExec.exe /I" + product);
        var startup = new StartupEntry("CurrentUser/Registry64/Run/Demo notes", "Demo notes", "\"C:\\Demo Apps\\Notes.exe\" --quiet", "Demo publisher", "Current user", "Login · registry Run", "Enabled · Demo data", "Demo data / fixture registry");
        var fakeRegistry = new VerificationStartupRegistry(startup.Command);
        var fakeUninstall = new VerificationUninstallBackend(app);
        var fakePackage = new VerificationPackageBackend(app);
        startupManager = new StartupManager(dataDirectory, fakeRegistry);
        verificationUninstallBackend = fakeUninstall;
        verificationPackageBackend = fakePackage;
        vm.Inventory = new([], [], [startup], [app], "Demo Windows / no live OS assertion", "Demo data · restart unknown", "Demo data · scan status unavailable", "Demo data · manual update check", clock.UtcNow, ["Synthetic maintenance inventory; no real maintenance actions executed."]);
        updateChoices = new()
        {
            new() { Candidate = new("Demo.Editor", "Demo editor", "1.0.0", "2.0.0", "Demo source", "x64", clock.UtcNow, false, true) },
            new() { Candidate = new("Demo.Notes", "Demo notes", "3.0", "3.1", "Demo source", "x64", clock.UtcNow, false) }
        };
        updateState = "Demo data · two scripted available versions. No network request was made.";
        string fixtureRoot = Path.Combine(Path.GetTempPath(), "PcDashboard-ui-fixtures-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixtureRoot);
        string logPath = Path.Combine(fixtureRoot, "Demo review log.log");
        string secondLog = Path.Combine(fixtureRoot, "Unselected demo log.log");
        File.WriteAllText(logPath, "Demo data. UI review fixture; never recycle this during verification.");
        File.WriteAllText(secondLog, "Demo data. This file must remain unselected.");

        async Task Paint(string page, string theme)
        {
            Width = 1000; Height = 680; vm.Preferences.Theme = theme; App.ApplyTheme(theme); Navigate(page);
            await Dispatcher.InvokeAsync(() => UpdateLayout(), DispatcherPriority.Render);
            await Task.Delay(30); RefreshVisible(); subtitle.Text = "Demo data · review verification; no maintenance execution"; UpdateLayout();
        }
        string TextOf(DependencyObject parent) => string.Join("\n", VisualDescendants<TextBlock>(parent).Select(x => x.Text));
        void SaveWindow(Window target, string filename)
        {
            target.UpdateLayout(); var bitmap = new RenderTargetBitmap((int)Math.Ceiling(target.ActualWidth), (int)Math.Ceiling(target.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(target); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(output, filename)); encoder.Save(file);
        }
        void InspectModal(string title, Action open, Action<Window> inspect, string filename)
        {
            bool observed = false;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                var dialog = Application.Current.Windows.OfType<Window>().LastOrDefault(w => w != this && w.Title == title);
                if (dialog is null) { assert(title + " rendered", false, "Expected review window was not created."); return; }
                observed = true;
                try { dialog.UpdateLayout(); inspect(dialog); SaveWindow(dialog, filename); }
                catch (Exception error) { assert(title + " inspection", false, error.Message); }
                finally { dialog.Close(); } // Never click the confirmation button or execute a real mutation.
            }));
            open(); assert(title + " rendered", observed, "Actual modal inspected and closed without approving execution.");
        }
        try
        {
            await Paint("Updates", "Dark");
            assert("update selection defaults off in actual controls", updateChoices.All(x => !x.Selected) && VisualDescendants<CheckBox>(content).All(x => x.IsChecked != true), "Both model selections and rendered selection checkboxes were inspected.");
            SaveWindow(this, "06-updates-dark.png");
            void ClickUpdateButton(string name) { VisualDescendants<Button>(content).Single(b => AutomationProperties.GetName(b) == name).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)); UpdateLayout(); }
            updateChoices[1].Selected = true; ClickUpdateButton("Hold selected");
            bool heldHidden = VisualDescendants<DataGrid>(content).Single().Items.Count == 1 && updateChoices.All(c => !c.Selected);
            ClickUpdateButton("Held updates");
            assert("held update view persists policy and excludes it from available results", heldHidden && VisualDescendants<DataGrid>(content).Single().Items.Cast<UpdateChoice>().Single().Candidate.Id == "Demo.Notes" && store.LoadPreferences().HeldUpdates.Contains("Demo.Notes"), "The actual Hold and Held controls persist the decision, move the exact app and clear previous selections.");
            updateChoices[1].Selected = true; ClickUpdateButton("Clear decisions"); ClickUpdateButton("Available updates");
            updateChoices[1].Selected = true; ClickUpdateButton("Skip this version"); ClickUpdateButton("Skipped updates");
            bool skippedVisible = VisualDescendants<DataGrid>(content).Single().Items.Cast<UpdateChoice>().Single().Available == "3.1";
            updateChoices[1] = new() { Candidate = updateChoices[1].Candidate with { AvailableVersion = "3.2" } }; ClickUpdateButton("Available updates");
            assert("skipped view is limited to the exact skipped version", skippedVisible && VisualDescendants<DataGrid>(content).Single().Items.Count == 2 && store.LoadPreferences().SkippedVersions["Demo.Notes"] == "3.1", "Version3.1 appears under Skipped; a later3.2 candidate returns to Available without losing the saved version decision.");
            updateChoices[1].Selected = true;
            var updateQuery = VisualDescendants<TextBox>(content).Single(x => AutomationProperties.GetName(x) == "Search available, held or skipped updates"); updateQuery.Text = "editor"; UpdateLayout();
            assert("update search clears selections that could become hidden", VisualDescendants<DataGrid>(content).Single().Items.Cast<UpdateChoice>().Single().Candidate.Id == "Demo.Editor" && updateChoices.All(c => !c.Selected), "Changing the displayed update set cannot leave a hidden app selected for the next action.");
            updateQuery.Text = ""; updateChoices[1].Selected = true; ClickUpdateButton("Clear decisions");
            updateChoices[1] = new() { Candidate = updateChoices[1].Candidate with { AvailableVersion = "3.1" } };
            updateChoices[0].Selected = true;
            InspectModal("Update plan", ShowUpdatePlan, dialog =>
            {
                string text = TextOf(dialog);
                assert("update review shows exact selected version and deferral", text.Contains("Demo editor") && text.Contains("1.0.0 → 2.0.0") && text.Contains("RequiresMajorReview") && !text.Contains("Demo notes"), "Unsupported installer source cannot execute; unselected package is excluded.");
            }, "07-update-plan-dark.png");
            updateChoices[0].Selected = false;

            fakePackage.OfficialSource = true;
            updateChoices[0] = new() { Candidate = updateChoices[0].Candidate with { Source = "WinGet / winget" }, Selected = true };
            InspectModal("Update plan", ShowUpdatePlan, dialog =>
            {
                var confirm = VisualDescendants<Button>(dialog).Single(x => AutomationProperties.GetName(x) == "Install eligible reviewed updates");
                var checks = VisualDescendants<CheckBox>(dialog).Where(x => x.Visibility == Visibility.Visible).ToArray();
                var savedWork = checks.Single(x => x.Content?.ToString()?.Contains("saved my work") == true);
                var major = checks.Single(x => x.Content?.ToString()?.Contains("major-version") == true);
                assert("eligible update requires both major-version and saved-work acknowledgement", !confirm.IsEnabled && major.IsChecked != true && savedWork.IsChecked != true, "The actual update modal initially blocks installation despite verified MSI fixture metadata.");
                savedWork.IsChecked = true;
                bool blockedWithoutMajor = !confirm.IsEnabled;
                major.IsChecked = true;
                bool allowedOnlyAfterBoth = confirm.IsEnabled;
                savedWork.IsChecked = false;
                confirm.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                assert("update acknowledgement changes gate the exact review without installing", blockedWithoutMajor && allowedOnlyAfterBoth && !confirm.IsEnabled && fakePackage.StageCalls == 0 && fakePackage.InstallCalls == 0, "Both independent acknowledgements were exercised; unchecking saved-work reblocks the handler. No payload staged or installer launched.");
                foreach (var evidence in VisualDescendants<Expander>(dialog)) evidence.IsExpanded = true;
                dialog.UpdateLayout();
                var evidenceTitle = VisualDescendants<TextBlock>(dialog).Single(x => x.Text == "Exact installer");
                assert("expanded installer evidence stays readable in dark mode", evidenceTitle.Foreground is SolidColorBrush titleBrush && FindResource("TextBrush") is SolidColorBrush themeBrush && titleBrush.Color == themeBrush.Color,
                    "The rendered expanded title inherits the theme text brush rather than a black default.");
            }, "15-eligible-update-review-dark.png");
            updateChoices[0].Selected = false;

            scanReport = await new StorageScanner().ScanAsync(fixtureRoot, [], System.Threading.CancellationToken.None);
            fileChoices = scanReport.Candidates.Select(c => new FileChoice { Candidate = c }).ToList();
            await Paint("Folder review", "Light");
            assert("cleanup fixture scan reaches actual review controls", fileChoices.Count == 2 && fileChoices.All(x => !x.Selected), "Two isolated temporary log files; selection defaults off.");
            SaveWindow(this, "08-storage-light.png");
            if (fileChoices.Count == 2)
            {
                fileChoices.Single(c => c.Path == logPath).Selected = true;
                InspectModal("Review selected cleanup", ReviewCleanup, dialog =>
                {
                    string text = TextOf(dialog); var confirm = VisualDescendants<Button>(dialog).SingleOrDefault(x => AutomationProperties.GetName(x) == "Move reviewed files to Recycle Bin");
                    assert("cleanup confirmation exposes exact selected path and consequences", text.Contains(logPath) && !text.Contains(secondLog) && text.Contains("Space is freed only when they leave the bin") && text.Contains("No permanent deletion") && confirm is not null, "Actual dialog names the exact file, Recycle Bin action, delayed space recovery and no permanent deletion; no confirmation is clicked.");
                }, "09-cleanup-review-light.png");
                assert("closing cleanup review preserves fixture files", File.Exists(logPath) && File.Exists(secondLog), "Both exact fixture files remain after closing the review.");
            }

            await Paint("Startup", "Dark"); SaveWindow(this, "10-startup-dark.png");
            var startupTable = VisualDescendants<DataGrid>(content).First(); startupTable.SelectedItem = startup;
            var reviewStartup = VisualDescendants<Button>(content).Single(x => AutomationProperties.GetName(x) == "Review disabling selected entry");
            InspectModal("Review startup change", () => reviewStartup.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)), dialog =>
            {
                string text = TextOf(dialog);
                assert("startup review shows exact command and accessible confirmation", text.Contains(startup.Command) && text.Contains(startup.Id) && VisualDescendants<Button>(dialog).Any(x => AutomationProperties.GetName(x) == "Disable this startup entry"), "The real startup review control opened a plan against a fake registry backend.");
            }, "11-startup-review-dark.png");
            assert("startup review close executes no mutation", fakeRegistry.ExchangeCalls == 0, "No fake or real registry exchange executed.");

            InspectModal("Manage application", () => ShowInstalledApp(app), outer =>
            {
                var review = VisualDescendants<Button>(outer).Single(x => AutomationProperties.GetName(x) == "Review uninstall…");
                InspectModal("Review application removal", () => review.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)), dialog =>
                {
                    foreach (var details in VisualDescendants<Expander>(dialog).ToArray()) details.IsExpanded = true;
                    dialog.UpdateLayout();
                    string text = TextOf(dialog); var confirm = VisualDescendants<Button>(dialog).Single(x => AutomationProperties.GetName(x) == "Uninstall this application");
                    var acknowledgement = VisualDescendants<CheckBox>(dialog).Single(x => x.Visibility == Visibility.Visible);
                    assert("uninstall review requires saved-work acknowledgement", !confirm.IsEnabled && acknowledgement.IsChecked != true && text.Contains(product) && text.Contains("/norestart") && text.Contains("no automatic undo"), "Exact MSI product and command visible; destructive confirmation initially disabled.");
                }, "13-uninstall-review-dark.png");
            }, "12-manage-app-dark.png");
            assert("uninstall review close starts no installer", fakeUninstall.InstallerCalls == 0, "The installer backend was never invoked.");
            var packageApp = new InstalledApp("appx:Demo.Reader_1.0.0.0_x64__abcdefghijklm", "Demo reader", "1.0.0.0", "Demo publisher", "x64", "Current-user Appx/MSIX package API");
            var fakePackageRemoval = new VerificationAppxBackend(packageApp); verificationAppxBackend = fakePackageRemoval;
            InspectModal("Manage application", () => ShowInstalledApp(packageApp), outer =>
            {
                var review = VisualDescendants<Button>(outer).Single(x => AutomationProperties.GetName(x) == "Review uninstall…");
                InspectModal("Review application removal", () => review.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)), dialog =>
                {
                    foreach (var expander in VisualDescendants<Expander>(dialog)) expander.IsExpanded = true; dialog.UpdateLayout();
                    var confirm = VisualDescendants<Button>(dialog).Single(x => AutomationProperties.GetName(x) == "Uninstall this application");
                    assert("current-user package review exposes exact target and blocks unacknowledged removal", TextOf(dialog).Contains(packageApp.Id) && TextOf(dialog).Contains("Windows account") && !confirm.IsEnabled && fakePackageRemoval.RemovalCalls == 0, "Real Appx review UI used a fake package backend. No host package was inspected or removed.");
                }, "19-appx-removal-review-dark.png");
            }, "20-appx-details-dark.png");
            verificationAppxBackend = null;
            var innoApp = new InstalledApp("CurrentUser/Registry64/DemoInno_is1", "Demo Inno app", "1.0", "Demo signer", "Registry view", "Demo fixture", "\"C:\\Demo Inno\\unins000.exe\"");
            var fakeInno = new VerificationInnoBackend(innoApp); verificationInnoBackend = fakeInno;
            InspectModal("Manage application", () => ShowInstalledApp(innoApp), outer =>
            {
                var review = VisualDescendants<Button>(outer).Single(x => AutomationProperties.GetName(x) == "Review uninstall…");
                InspectModal("Review application removal", () => review.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)), dialog =>
                {
                    foreach (var expander in VisualDescendants<Expander>(dialog).ToArray()) expander.IsExpanded = true; dialog.UpdateLayout();
                    var confirm = VisualDescendants<Button>(dialog).Single(x => AutomationProperties.GetName(x) == "Uninstall this application");
                    string text = TextOf(dialog);
                    assert("signed Inno review exposes signer, exact files and acknowledgement", text.Contains("Signed Inno Setup") && text.Contains("Verified signer: Demo signer") && text.Contains(new string('B', 64)) && text.Contains("/NORESTART") && !confirm.IsEnabled && fakeInno.ExecutionCalls == 0, "Actual review uses a fake Inno backend; sidecar fingerprint and publisher evidence are inspectable, and no vendor program runs.");
                }, "22-inno-removal-review-dark.png");
            }, "23-inno-details-dark.png");
            verificationInnoBackend = null;

            startupAuxiliaryReport = new(
                [new("service:demo", "Demo service", "C:\\Demo Apps\\Service.exe", "Not verified", "Machine service", "Service", "Running · start mode: Auto", "Demo data / read-only service provider")],
                [new("task:demo", "Demo scheduled task", "C:\\Demo Apps\\Task.exe", "Not verified", "Scheduled task", "Task", "Enablement unknown · Ready", "Demo data / read-only task provider")],
                clock.UtcNow, true, "Demo data · partial service/task coverage. Arguments and principals are not collected.");
            startupAuxiliaryStatus = startupAuxiliaryReport.Status;
            await Paint("Services & tasks", "Dark");
            assert("service and task inventory exposes no mutation controls", VisualDescendants<Button>(content).All(b =>
                !AutomationProperties.GetName(b).Contains("Disable", StringComparison.OrdinalIgnoreCase)
                && !AutomationProperties.GetName(b).Contains("Restore", StringComparison.OrdinalIgnoreCase)
                && !AutomationProperties.GetName(b).Contains("Remove", StringComparison.OrdinalIgnoreCase))
                && TextOf(content).Contains("partial"), "The actual service/task drilldown remains read-only with partial coverage visible.");
            SaveWindow(this, "14-services-tasks-dark.png");

            await Paint("Settings", "Dark");
            var sizeUnits = VisualDescendants<RadioButton>(content).Single(x => AutomationProperties.GetName(x) == "Decimal size units");
            var retention = VisualDescendants<TextBox>(content).Single(x => AutomationProperties.GetName(x) == "History retention days");
            var savePreferences = VisualDescendants<Button>(content).Single(x => AutomationProperties.GetName(x) == "Save preferences");
            int originalRetention = vm.Preferences.RetentionDays;
            retention.Text = "366"; savePreferences.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            assert("settings reject out-of-range retention without applying it", vm.Preferences.RetentionDays == originalRetention && TextOf(content).Contains("1–365"), "The actual Settings save handler validates the history boundary.");
            retention.Text = "90"; sizeUnits.IsChecked = true; savePreferences.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            var savedPreferences = store.LoadPreferences();
            assert("display units and retention save through actual settings controls", savedPreferences.SizeUnits == "Decimal" && savedPreferences.RetentionDays == 90 && Bytes(1_000_000_000) == $"{1d:0.0} GB",
                "Only local verification-profile preferences changed; raw metric values retain their source units.");
            SaveWindow(this, "16-settings-dark.png");

            var capacityClock = new VerificationClock(); capacityClock.ShiftUtc(TimeSpan.FromDays(-2));
            capacityHistory = new VolumeCapacityHistoryStore(Path.Combine(dataDirectory, "capacity-fixture-" + Guid.NewGuid().ToString("N")), capacityClock);
            const long gib = 1_073_741_824;
            VolumeInfo volume = new("\\\\?\\Volume{12345678-1234-1234-1234-123456789ABC}\\", "Demo volume", "NTFS", 500 * gib, 120 * gib, "Demo data / synthetic volume", capacityClock.UtcNow);
            capacityHistory.Record([volume]); capacityClock.Advance(86400);
            volume = volume with { FreeBytes = 100 * gib, CheckedUtc = capacityClock.UtcNow }; capacityHistory.Record([volume]); capacityClock.Advance(86400);
            volume = volume with { FreeBytes = 110 * gib, CheckedUtc = capacityClock.UtcNow }; capacityHistory.Record([volume]);
            vm.Inventory = vm.Inventory! with { Volumes = [volume] };
            await Paint("Devices", "Dark");
            var capacityReview = VisualDescendants<Button>(content).Single(x => AutomationProperties.GetName(x) == "Free-space history");
            InspectModal("Volume capacity history", () => capacityReview.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)), dialog =>
            {
                foreach (var source in VisualDescendants<Expander>(dialog).ToArray()) source.IsExpanded = true; dialog.UpdateLayout();
                var chart = VisualDescendants<TrendChart>(dialog).Single(); var table = VisualDescendants<DataGrid>(dialog).Single();
                assert("volume capacity observations reach the actual history drilldown", chart.Points.Count == 3 && chart.Unit == "GB free" && table.Items.Count == 3 && TextOf(dialog).Contains("more free space") && TextOf(dialog).Contains(volume.Id),
                    "Three generated daily observations use one synthetic volume GUID; no real drive or personal path is queried.");
            }, "17-capacity-history-dark.png");
        }
        finally
        {
            verificationUninstallBackend = null; verificationPackageBackend = null; verificationAppxBackend = null; verificationInnoBackend = null; scanReport = null; fileChoices.Clear();
            string canonical = Path.GetFullPath(fixtureRoot), temp = Path.GetFullPath(Path.GetTempPath());
            if (canonical.StartsWith(temp, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(canonical).StartsWith("PcDashboard-ui-fixtures-", StringComparison.Ordinal)) Directory.Delete(canonical, true);
        }
    }
    private sealed class VerificationStartupRegistry(string command) : IStartupRegistry
    {
        public int ExchangeCalls { get; private set; }
        public StartupRegistryValue? Read(RegistryView view, string name) => StartupRegistryValue.FromString(command);
        public bool CompareExchange(RegistryView view, string name, StartupRegistryValue? expected, StartupRegistryValue? desired)
        { ExchangeCalls++; throw new InvalidOperationException("UI verification must never execute a startup change."); }
    }
    private sealed class VerificationAppxBackend(InstalledApp app) : IAppxRemovalBackend
    {
        public int RemovalCalls { get; private set; }
        public Task<AppxRemovalSnapshot?> ReadAsync(string fullName, System.Threading.CancellationToken cancellationToken) => Task.FromResult<AppxRemovalSnapshot?>(new(app, app.Id[5..], "Demo.Reader_abcdefghijklm", "C:\\DemoPackages\\Reader", false, false, false, "Store", "Ok", 0, false));
        public Task<PackageProcessCheck> CheckUsageAsync(AppxRemovalSnapshot package, System.Threading.CancellationToken cancellationToken) => Task.FromResult(new PackageProcessCheck(0, 0));
        public Task<AppxRemovalOutcome> RemoveAsync(AppxRemovalSnapshot package) { RemovalCalls++; throw new InvalidOperationException("UI verification must not remove a package."); }
    }
    private sealed class VerificationUninstallBackend(InstalledApp app) : IAppUninstallBackend
    {
        public int InstallerCalls { get; private set; }
        public InstalledApp? ReadInstalledEntry(string id) => app;
        public int QueryProductState(string productCode) => 5;
        public bool MatchesProductIdentity(InstalledApp selected, string productCode) => selected == app;
        public Task<int> RunUninstallAsync(string productCode)
        { InstallerCalls++; throw new InvalidOperationException("UI verification must never run an installer."); }
    }
    private sealed class VerificationPackageBackend(InstalledApp app) : IWindowsPackageUpdateBackend
    {
        public bool OfficialSource;
        public int StageCalls, InstallCalls;
        public Task<bool> IsOfficialSourceAsync(System.Threading.CancellationToken cancellationToken) => Task.FromResult(OfficialSource);
        public Task<PackageInstallerMetadata> ReadMetadataAsync(UpdateCandidate candidate, string? architecture, string? scope, System.Threading.CancellationToken cancellationToken)
            => Task.FromResult(new PackageInstallerMetadata(candidate.Id, app.Name, candidate.AvailableVersion, app.Publisher, "msi", "https://demo.invalid/editor.msi", new string('A', 64), false));
        public InstalledMsiIdentity? ReadInstalledIdentity(InstalledApp selected) => selected == app ? new(app, "{12345678-1234-1234-1234-123456789ABC}", "{11111111-2222-3333-4444-555555555555}", "x64", "user", "Demo-only-cache.msi") : null;
        public Task<IPinnedMsiPayload> StageAsync(PackageInstallerMetadata metadata, InstalledMsiIdentity installed, System.Threading.CancellationToken cancellationToken)
        { StageCalls++; throw new InvalidOperationException("UI review verification must never stage a payload."); }
        public Task<int> InstallAsync(IPinnedMsiPayload payload)
        { InstallCalls++; throw new InvalidOperationException("UI review verification must never run an installer."); }
        public Task<string?> ReadInstalledVersionAsync(InstalledMsiIdentity before, string expectedVersion, System.Threading.CancellationToken cancellationToken) => Task.FromResult<string?>(null);
    }

    private async Task RunActionDialogFailureVerificationAsync(Action<string, bool, string> assert)
    {
        async Task WaitUntil(Func<bool> condition)
        {
            var timer = Stopwatch.StartNew();
            while (!condition()) { if (timer.Elapsed > TimeSpan.FromSeconds(3)) throw new TimeoutException("Fixture action UI did not settle."); await Task.Delay(15); }
        }
        async Task InspectAction(string title, Func<System.Threading.CancellationToken, Task<string>> fakeExecute,
            Func<Window, Button, Button, CheckBox, Task> inspect, bool requireAcknowledgement = false)
        {
            var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(async () =>
            {
                var dialog = Application.Current.Windows.OfType<Window>().LastOrDefault(w => w != this && w.Title == title);
                if (dialog is null) { assert(title, false, "Fixture dialog did not open."); complete.TrySetResult(); return; }
                try
                {
                    dialog.UpdateLayout();
                    var confirm = VisualDescendants<Button>(dialog).Single(b => AutomationProperties.GetName(b) == "Run Demo fixture only");
                    var close = VisualDescendants<Button>(dialog).Single(b => AutomationProperties.GetName(b) == "Cancel");
                    var acknowledgement = VisualDescendants<CheckBox>(dialog).Single();
                    await inspect(dialog, confirm, close, acknowledgement);
                }
                catch (Exception error) { assert(title, false, error.Message); }
                finally { dialog.Close(); complete.TrySetResult(); }
            }));
            // All callbacks below are test lambdas. No production action manager or process adapter is called.
            ShowActionDialog(title, Section("Demo data · action-state verification", "Synthetic callback only. No Windows maintenance operation is invoked."), "Run Demo fixture only", fakeExecute, requireAcknowledgement);
            await complete.Task;
        }
        int acknowledgedCalls = 0;
        await InspectAction("Demo acknowledgement fixture", async _ => { acknowledgedCalls++; await Task.Delay(25); return "Demo fixture completed"; }, async (dialog, confirm, close, acknowledgement) =>
        {
            confirm.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            assert("unchecked acknowledgement blocks the execution handler", acknowledgedCalls == 0, "Programmatic click event cannot bypass the actual saved-work guard.");
            acknowledgement.IsChecked = true;
            confirm.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            confirm.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            await WaitUntil(() => !maintenanceBusy);
            confirm.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            assert("running and completed confirmation cannot execute twice", acknowledgedCalls == 1 && !confirm.IsEnabled, "The production modal's running/finished guards were exercised with a fake-only callback.");
        }, true);

        int failureCalls = 0;
        await InspectAction("Demo failure fixture", async _ => { failureCalls++; await Task.Delay(20); throw new IOException("Synthetic action failure"); }, async (dialog, confirm, close, _) =>
        {
            confirm.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)); await WaitUntil(() => !maintenanceBusy);
            string text = string.Join("\n", VisualDescendants<TextBlock>(dialog).Select(t => t.Text));
            assert("action failure is visibly distinct from completion", text.Contains("could not finish") && text.Contains("Synthetic action failure") && close.Content?.ToString() == "Close" && failureCalls == 1, "Failure remained visible; the modal unlocked without repeating its callback.");
        });

        bool priorResultRecorded = false;
        await InspectAction("Demo cancellation fixture", async token =>
        {
            store.Append(new(DateTimeOffset.UtcNow, "Demo verification", "Synthetic first item completed", "No real maintenance operation executed."));
            priorResultRecorded = true; await Task.Delay(TimeSpan.FromSeconds(10), token); return "Unexpected fixture completion";
        }, async (dialog, confirm, close, _) =>
        {
            confirm.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)); await WaitUntil(() => priorResultRecorded);
            close.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)); await WaitUntil(() => !maintenanceBusy);
            string text = string.Join("\n", VisualDescendants<TextBlock>(dialog).Select(t => t.Text));
            assert("cancellation waits for callback and retains earlier recorded outcomes", dialog.IsVisible && text.Contains("cancelled", StringComparison.OrdinalIgnoreCase)
                && store.Read("Synthetic first item completed").Count > 0, "The modal did not close mid-operation or erase the earlier fixture history entry.");
        });
    }
}
