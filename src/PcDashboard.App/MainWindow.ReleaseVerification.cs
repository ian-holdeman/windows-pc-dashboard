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
using PcDashboard.Core;
using PcDashboard.Infrastructure;

namespace PcDashboard.App;

public sealed partial class MainWindow
{
    /// <summary>Actual WPF controls with injected inventory and callbacks; no native maintenance or Settings launch.</summary>
    private async Task RunReleaseVerificationAsync(string output, Action<string, bool, string> assert)
    {
        if (IsStandardProfile || clock is not VerificationClock testClock)
            throw new InvalidOperationException("Release verification requires the isolated UI fixture profile and clock.");
        var originalInventory = vm.Inventory; var originalAcquired = inventoryAcquiredAt;
        var originalSettings = verificationSettingsLaunch; string originalPage = vm.CurrentPage, originalView = storageView;
        var originalUtc = testClock.UtcNow; double originalWidth = Width, originalHeight = Height;
        bool originalPaused = maintenancePaused, originalBusy = maintenanceBusy;
        string? originalNotice = operationNotice;
        var originalActive = activeActionCancellation; var originalCleanupCancellation = cleanupCancellation;
        var originalScanCancellation = scanCancellation; var originalUpdateCancellation = updateCancellation;
        var originalScan = cleanupScan; var originalFiles = cleanupFiles.ToList();
        var originalCookieAnalyses = cookieAnalyses.ToDictionary(pair => pair.Key, pair => pair.Value.ToList(), StringComparer.Ordinal);
        var originalAnalyzed = analyzedCleanupCategories.ToArray();
        using var fixtureCleanupCancellation = new CancellationTokenSource();
        using var fixtureScanCancellation = new CancellationTokenSource();
        using var fixtureUpdateCancellation = new CancellationTokenSource();
        var launched = new List<string>();
        string tag = "Release fixture " + Guid.NewGuid().ToString("N");
        Button Named(DependencyObject root, string name) => VisualDescendants<Button>(root).Single(button => AutomationProperties.GetName(button) == name);
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        async Task Settle()
        {
            await Dispatcher.InvokeAsync(() => UpdateLayout(), DispatcherPriority.ContextIdle);
            await Task.Delay(20); UpdateLayout();
        }
        async Task Until(Func<bool> condition)
        {
            var elapsed = Stopwatch.StartNew();
            while (!condition()) { if (elapsed.Elapsed > TimeSpan.FromSeconds(5)) throw new TimeoutException("Release fixture did not settle."); await Task.Delay(15); }
        }
        string[] CardText(string title) => VisualDescendants<Border>(content)
            .Where(border => border.Child is StackPanel panel && panel.Children.OfType<TextBlock>().Any(text => text.Text == title))
            .SelectMany(border => VisualDescendants<TextBlock>(border)).Select(text => text.Text).ToArray();
        void Capture(Window window, string filename)
        {
            window.UpdateLayout(); var bitmap = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth), (int)Math.Ceiling(window.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(window); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(Path.Combine(output, filename)); encoder.Save(stream);
        }
        async Task InspectDialog(string title, Func<CancellationToken, Task<string>> execute, Func<Window, Button, Task> inspect)
        {
            var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(async () =>
            {
                var dialog = Application.Current.Windows.OfType<Window>().LastOrDefault(window => window != this && window.Title == title);
                if (dialog is null) { assert(title, false, "The fixture modal did not open."); complete.TrySetResult(); return; }
                try { await inspect(dialog, Named(dialog, "Run release fixture only")); }
                catch (Exception error) { assert(title, false, error.ToString()); }
                finally
                {
                    activeActionCancellation?.Cancel();
                    await Until(() => !maintenanceBusy);
                    dialog.Close(); complete.TrySetResult();
                }
            }));
            ShowActionDialog(title, Section("Generated fixture", "Only injected callbacks run. No files, applications, settings or maintenance adapters are invoked."), "Run release fixture only", execute);
            await complete.Task;
        }
        try
        {
            testClock.ShiftUtc(DateTimeOffset.UtcNow - testClock.UtcNow);
            maintenancePaused = false; maintenanceBusy = false; activeActionCancellation = null;
            cleanupCancellation = fixtureCleanupCancellation; scanCancellation = fixtureScanCancellation; updateCancellation = fixtureUpdateCancellation;
            verificationSettingsLaunch = launched.Add;
            var device = new DeviceInfo("release-fixture-device", "Demo", "Generated device", "Injected evidence", "Fixture", ReadingQuality.Good, clock.UtcNow);
            var app = new InstalledApp("release-fixture-app", "Generated application", "1.0", "Fixture", "x64", "Fixture");
            vm.Inventory = new([device], [], [], [app], "Generated Windows inventory", "Restart status unknown", "Injected Windows Security category states", "Not checked", clock.UtcNow, [])
            {
                SecurityChecks = [new("Antivirus", "Poor", ReadingQuality.Good, true, "Generated poor category result", clock.UtcNow),
                    new("Firewall", "Snoozed", ReadingQuality.Good, true, "Generated snoozed category result", clock.UtcNow),
                    new("Automatic updates", "Good", ReadingQuality.Good, false, "Generated category result; not a malware verdict", clock.UtcNow)]
            };
            inventoryAcquiredAt = clock.Timestamp; Width = 800; Height = 600; Navigate("Overview"); await Settle();
            assert("security poor and snoozed categories appear as fresh warnings",
                CardText("Antivirus · Poor").Contains("Warning") && CardText("Firewall · Snoozed").Contains("Warning")
                    && CardText("Automatic updates · Good").Length == 0,
                "Real Overview cards use injected documented category states; Good creates no finding and is not interpreted as a clean malware scan.");
            testClock.ShiftUtc(TimeSpan.FromDays(1)); RefreshVisible(); await Settle();
            bool wallClockIndependent = CardText("Antivirus · Poor").Contains("Warning");
            testClock.ShiftUtc(TimeSpan.FromDays(-1)); inventoryAcquiredAt = clock.Timestamp - TimeSpan.FromMinutes(16).Ticks; RefreshVisible(); await Settle();
            bool oldUnknown = CardText("Antivirus · Poor").Contains("Warning · current status unknown") && CardText("Firewall · Snoozed").Contains("Warning · current status unknown");
            inventoryAcquiredAt = null; RefreshVisible(); await Settle();
            bool absentUnknown = CardText("Antivirus · Poor").Contains("Warning · current status unknown");
            inventoryAcquiredAt = clock.Timestamp + 1; RefreshVisible(); await Settle();
            assert("security freshness uses monotonic acquisition and exposes missing or invalid age", wallClockIndependent && oldUnknown && absentUnknown
                && CardText("Antivirus · Poor").Contains("Warning · current status unknown"),
                "A wall-clock jump cannot age the evidence; sixteen elapsed minutes, missing acquisition and negative elapsed time all display current status unknown.");
            inventoryAcquiredAt = clock.Timestamp;
            Navigate("Devices"); await Settle();
            var hardware = VisualDescendants<DataGrid>(content).Single(grid => grid.ItemsSource is IReadOnlyList<DeviceInfo>);
            var inspectDevice = Named(content, "Inspect selected device"); bool initiallyDisabled = !inspectDevice.IsEnabled;
            hardware.SelectedItem = device; bool selectedEnabled = inspectDevice.IsEnabled; hardware.SelectedItem = null;
            assert("device inspection requires a current table selection", initiallyDisabled && selectedEnabled && !inspectDevice.IsEnabled,
                "The actual selected-only button follows the generated table selection; no external device or driver action is called.");
            var coverage = VisualDescendants<Expander>(content).Single(expander => expander.Header?.ToString() == "Coverage & unavailable checks"); coverage.IsExpanded = true; await Settle();
            var securityTable = VisualDescendants<DataGrid>(coverage).Single();
            Click(Named(coverage, "Windows Security ↗"));
            assert("Devices exposes category evidence and an exact intercepted Windows Security route", securityTable.Items.Count == 3
                && launched.SequenceEqual(["ms-settings:windowsdefender"]),
                "The real settings button passes only the allowlisted URI to a fixture sink; Windows Settings is never launched.");
            inventoryAcquiredAt = clock.Timestamp - TimeSpan.FromMinutes(16).Ticks; Navigate("Devices"); await Settle();
            coverage = VisualDescendants<Expander>(content).Single(expander => expander.Header?.ToString() == "Coverage & unavailable checks"); coverage.IsExpanded = true; await Settle();
            securityTable = VisualDescendants<DataGrid>(coverage).Single();
            assert("Devices labels every older security category as earlier evidence", securityTable.Items.Count == 3
                && securityTable.Items.Cast<object>().All(row => row.GetType().GetProperty("Status")?.GetValue(row)?.ToString()?.EndsWith(" · earlier", StringComparison.Ordinal) == true)
                && VisualDescendants<TextBlock>(coverage).Any(text => text.Text.StartsWith("Earlier check · refresh inventory", StringComparison.Ordinal)),
                "The actual displayed table retains prior reported states with an earlier label and a refresh instruction after the fifteen-minute evidence window.");
            pageScroll.ScrollToBottom(); await Settle(); Capture(this, "32-release-security-details.png");

            storageView = "Apps"; Navigate("Storage & Apps"); await Settle();
            var apps = VisualDescendants<DataGrid>(content).Single(); var manage = Named(content, "Manage selected application");
            bool manageInitiallyDisabled = !manage.IsEnabled; apps.SelectedItem = app; bool manageSelectedEnabled = manage.IsEnabled;
            var appSearch = VisualDescendants<TextBox>(content).Single(text => AutomationProperties.GetName(text) == "Filter installed applications");
            appSearch.Text = "No matching generated app"; await Settle();
            assert("application management loses selection when filtering hides the row", manageInitiallyDisabled && manageSelectedEnabled && apps.Items.Count == 0 && !manage.IsEnabled,
                "The real manage button starts disabled, enables for the exact selected app, and disables after the filter removes that row. No removal adapter is consulted.");

            // The history rows belong only to this explicitly isolated fixture data directory.
            for (int i = 0; i < 270; i++) store.Append(new(DateTimeOffset.UtcNow.AddMilliseconds(i), "ReleaseFixture", tag + " " + i.ToString("D3"), "Generated history paging evidence; no personal data."));
            Navigate("History"); await Settle();
            var historySearch = VisualDescendants<TextBox>(content).Single(text => AutomationProperties.GetName(text) == "Search history");
            historySearch.Text = tag; await Settle(); var historyTable = VisualDescendants<DataGrid>(content).Single(); var older = Named(content, "Show older entries");
            bool firstPage = historyTable.Items.Count == 250 && older.Visibility == Visibility.Visible;
            Click(older); await Settle(); bool allRows = historyTable.Items.Count == 270 && older.Visibility == Visibility.Collapsed;
            historySearch.Text = tag + " no match"; await Settle();
            assert("history reveals older retained matches and resets paging with search", firstPage && allRows && historyTable.Items.Count == 0 && older.Visibility == Visibility.Collapsed,
                "270 generated retained rows were searched through the real UI: 250 initially, 270 after Show older entries, then no rows after a new unmatched search.");

            cleanupScan = await new ManagedCleanupEngine([]).ScanAsync([], [], default);
            cleanupFiles = [new() { Item = new("release-fixture", Path.Combine(dataDirectory, "never-created-fixture.log"), 1, "fixture", clock.UtcNow, clock.UtcNow, "No action") }];
            analyzedCleanupCategories.Add("release-fixture");
            int callbacks = 0; bool cancelled = false;
            await InspectDialog("Generated recovery fixture", async token =>
            {
                callbacks++; RecordAction("Cleanup", tag + " before cancellation", "Synthetic completed outcome; no maintenance adapter invoked.");
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                catch (OperationCanceledException) { cancelled = token.IsCancellationRequested; }
                RecordAction("Cleanup", tag + " after cancellation", "Synthetic completion evidence remains loggable after recovery pause.");
                return "Generated action cancelled; outcomes preserved.";
            }, async (dialog, confirm) =>
            {
                Click(confirm); await Until(() => activeActionCancellation is not null);
                using var brokenCallback = fixtureCleanupCancellation.Token.Register(() => throw new InvalidOperationException("Generated throwing cancellation callback"));
                PauseMaintenanceAfterUnexpectedError(new InvalidOperationException("Generated recovery fixture"));
                await Until(() => !maintenanceBusy);
                assert("unexpected-error recovery cancels active work and invalidates analyzed cleanup", maintenancePaused && cancelled
                    && fixtureCleanupCancellation.IsCancellationRequested && fixtureScanCancellation.IsCancellationRequested && fixtureUpdateCancellation.IsCancellationRequested
                    && cleanupScan is null && cleanupFiles.Count == 0 && analyzedCleanupCategories.Count == 0,
                    "The real recovery method cancels the running fake callback and remaining tokens even when an injected cancellation callback throws, then clears prepared file/category analysis.");
                bool planRejected = false;
                try { RecordAction("Plan", tag + " forbidden plan", "This approval must never be recorded."); } catch (InvalidOperationException) { planRejected = true; }
                var recorded = store.Read(tag, 1000);
                Click(confirm);
                assert("recovery blocks plan approval and replay while retaining completed outcomes", planRejected && callbacks == 1
                    && recorded.Any(row => row.Summary == tag + " before cancellation") && recorded.Any(row => row.Summary == tag + " after cancellation")
                    && !recorded.Any(row => row.Summary == tag + " forbidden plan"),
                    "Routed clicks cannot repeat execution after pause. Already completed outcomes are still durable while new Plan records are rejected.");
                Capture(dialog, "33-release-paused-action.png");
            });
            await InspectDialog("Generated paused confirmation fixture", _ => { callbacks++; return Task.FromResult("Must not execute"); }, async (dialog, confirm) =>
            {
                bool disabled = !confirm.IsEnabled; Click(confirm); await Settle();
                assert("new action dialogs remain blocked even by a routed click after recovery", disabled && !confirm.IsEnabled && callbacks == 1
                    && VisualDescendants<TextBlock>(dialog).Any(text => text.Text == MaintenancePausedMessage),
                    "A newly opened production modal exposes the recovery message and its handler refuses a synthetic click despite bypassing the disabled visual control.");
            });
        }
        finally
        {
            vm.Inventory = originalInventory; inventoryAcquiredAt = originalAcquired; verificationSettingsLaunch = originalSettings;
            maintenancePaused = originalPaused; maintenanceBusy = originalBusy; operationNotice = originalNotice;
            activeActionCancellation = originalActive; cleanupCancellation = originalCleanupCancellation; scanCancellation = originalScanCancellation; updateCancellation = originalUpdateCancellation;
            cleanupScan = originalScan; cleanupFiles = originalFiles; cookieAnalyses.Clear();
            foreach (var pair in originalCookieAnalyses) cookieAnalyses.Add(pair.Key, pair.Value);
            analyzedCleanupCategories.Clear(); foreach (string id in originalAnalyzed) analyzedCleanupCategories.Add(id);
            testClock.ShiftUtc(originalUtc - testClock.UtcNow); Width = originalWidth; Height = originalHeight; storageView = originalView;
            Navigate(originalPage); await Settle();
        }
    }
}
