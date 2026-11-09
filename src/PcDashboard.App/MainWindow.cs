using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Microsoft.Win32;
using PcDashboard.Core;
using PcDashboard.Infrastructure;
using Forms = System.Windows.Forms;

namespace PcDashboard.App;
public sealed partial class MainWindow : Window
{
    private readonly IClock clock;
    private readonly WindowsMetricsProvider metrics;
    private readonly WindowsInventoryProvider inventory = new();
    private readonly ResilientHistoryStore store;
    private readonly ProviderGate<InventorySnapshot> inventoryGate = new();
    private readonly DashboardViewModel vm;
    private readonly CancellationTokenSource lifetime = new();
    private readonly ContentControl content = new();
    private readonly ScrollViewer pageScroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly TextBlock footer = new();
    private readonly TextBlock subtitle = new();
    private readonly Dictionary<string, Button> navigation = new();
    private readonly Forms.NotifyIcon tray;
    private readonly System.Drawing.Icon dashboardIcon;
    private readonly DispatcherTimer watchdog;
    private Action? repaint;
    private bool quitting, inventoryBusy, suspended;
    private long? inventoryAcquiredAt;
    private CancellationTokenSource? scanCancellation, investigationCancellation;
    private StorageScanReport? scanReport;
    private string selectedTrend = "cpu.utilization|system";
    private readonly string dataDirectory;
    private readonly List<SampleBatch> investigation = new();
    private long investigationStart, lastProcessAt;
    private DateTimeOffset notificationsSnoozedUntil = DateTimeOffset.MaxValue;
    private readonly HashSet<string> loggedFindings = new();
    private readonly Queue<string> loggedFindingOrder = new();
    private string? operationNotice;
    private TextBlock? settingsSaveFeedback;
    private bool IsStandardProfile => dataDirectory.Equals(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PcDashboard"), StringComparison.OrdinalIgnoreCase);

    public MainWindow(string[] args)
    {
        bool fixture = args.Contains("--verify-ui") || App.IsSettingsVerification(args);
        clock = fixture ? new VerificationClock() : new SystemClock();
        Title = "PC Dashboard"; Width = 1120; Height = 780; MinWidth = 640; MinHeight = 480;
        SetResourceReference(BackgroundProperty, "BackgroundBrush"); SetResourceReference(ForegroundProperty, "TextBrush");
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dataDirectory = DashboardLifecycle.DataDirectory(args);
        if (!IsStandardProfile) Title = "PC Dashboard · custom profile";
        store = new ResilientHistoryStore(dataDirectory);
        var preferences = ((App)Application.Current).StartupHandoff?.Preferences ?? store.LoadPreferences();
        if (preferences.ProtectedPaths.Count == 0) preferences.ProtectedPaths.AddRange(StorageScanner.DefaultProtectedPaths());
        vm = new DashboardViewModel(clock, preferences); DataContext = vm;
        InitializeActivitySummaries();
        metrics = new WindowsMetricsProvider(clock);
        App.ApplyTheme(preferences.Theme);
        SourceInitialized += (_, _) => App.ApplyTitleBar(this);
        using (var iconStream = typeof(MainWindow).Assembly.GetManifestResourceStream("PcDashboard.Icon")!)
        using (var loadedIcon = new System.Drawing.Icon(iconStream)) dashboardIcon = (System.Drawing.Icon)loadedIcon.Clone();
        Icon = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(dashboardIcon.Handle, Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
        tray = new Forms.NotifyIcon { Text = "PC Dashboard", Icon = dashboardIcon, Visible = false };
        tray.DoubleClick += (_, _) => Dispatcher.Invoke(ShowDashboard);
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open PC Dashboard", null, (_, _) => Dispatcher.Invoke(ShowDashboard));
        menu.Items.Add("Quit", null, (_, _) => Dispatcher.Invoke(Quit)); tray.ContextMenuStrip = menu;
        BuildShell(); Navigate("Overview");
        watchdog = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => RefreshVisible(), Dispatcher);
        InitializeLifecycle();
        Loaded += async (_, _) => { if (App.IsSettingsVerification(args)) { await RunSettingsRestartVerificationAsync(args); return; } if (fixture) { await RunVerificationAsync(args); return; } collectionTask = CollectLoopAsync(); if (args.Contains("--verify-lifecycle") || lifecycleVerificationStage == 2) { await VerifyLifecycleAsync(args); return; } if (args.Contains("--profile-mode")) _ = RunProfileAsync(args); await RefreshInventoryAsync(); };
        Closing += async (_, e) => { if (maintenanceBusy || changingHost && !quitting) { e.Cancel = true; return; } if (!quitting && preferences.MonitorInTray) { e.Cancel = true; await BeginTrayHandoffAsync(); } else if (!quitting) { e.Cancel = true; Quit(); } };
        SystemEvents.PowerModeChanged += PowerChanged;
        SystemEvents.SessionSwitch += SessionChanged;
        SystemEvents.UserPreferenceChanged += PreferenceChanged;
        Log("Monitoring", "Dashboard opened", "Standard-user read-only collection. No maintenance action executed.");
    }

    private void BuildShell()
    {
        var shell = new Grid(); shell.ColumnDefinitions.Add(new() { Width = new GridLength(180) }); shell.ColumnDefinitions.Add(new());
        var rail = new Border { Padding = new Thickness(18, 24, 12, 16), BorderThickness = new Thickness(0, 0, 1, 0) };
        rail.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush"); rail.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        var nav = new DockPanel(); rail.Child = nav;
        var brand = new StackPanel { Margin = new Thickness(6, 0, 0, 28) };
        var mark = Text("◈", 33, true); mark.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush"); brand.Children.Add(mark); brand.Children.Add(Text("PC Dashboard", 16, true)); brand.Children.Add(Text("YOUR PC, AT A GLANCE", 9, false, true)); DockPanel.SetDock(brand, Dock.Top); nav.Children.Add(brand);
        var bottom = new StackPanel(); DockPanel.SetDock(bottom, Dock.Bottom);
        foreach (var name in new[] { "History", "Settings" }) bottom.Children.Add(NavButton(name));
        bottom.Children.Add(Button("Quit", Quit)); nav.Children.Add(bottom);
        var mainNav = new StackPanel(); foreach (var name in new[] { "Overview", "Activity", "Updates", "Storage & Apps" }) mainNav.Children.Add(NavButton(name)); nav.Children.Add(mainNav);
        shell.Children.Add(rail);
        var body = new Grid { Margin = new Thickness(24, 18, 24, 10) }; Grid.SetColumn(body, 1);
        body.RowDefinitions.Add(new() { Height = GridLength.Auto }); body.RowDefinitions.Add(new()); body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        var refresh = CompactButton("↻", async () => await RefreshInventoryAsync()); refresh.ToolTip = "Refresh inventory"; AutomationProperties.SetName(refresh, "Refresh device and application inventory"); DockPanel.SetDock(refresh, Dock.Right); header.Children.Add(refresh);
        subtitle.FontSize = 11; subtitle.VerticalAlignment = VerticalAlignment.Center; subtitle.Margin = new Thickness(8, 0, 12, 0); subtitle.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush"); DockPanel.SetDock(subtitle, Dock.Right); header.Children.Add(subtitle);
        var machine = Text(Environment.MachineName, 12, true, true); machine.VerticalAlignment = VerticalAlignment.Center; header.Children.Add(machine); body.Children.Add(header);
        pageScroll.Content = content; Grid.SetRow(pageScroll, 1); body.Children.Add(pageScroll);
        footer.FontSize = 11; footer.Margin = new Thickness(0, 12, 0, 0); footer.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush"); Grid.SetRow(footer, 2); body.Children.Add(footer); shell.Children.Add(body); Content = shell;
    }
    private Button NavButton(string name)
    {
        var button = Button(name, () => Navigate(name));
        string icon = name switch { "Overview" => "\uE80F", "Activity" => "\uE9D9", "Updates" => "\uE895", "Storage & Apps" => "\uEDA2", "History" => "\uE81C", _ => "\uE713" };
        var row = new StackPanel { Orientation = Orientation.Horizontal }; row.Children.Add(new TextBlock { Text = icon, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 15, Margin = new Thickness(0, 3, 11, 0) }); row.Children.Add(Text(name, 13)); button.Content = row;
        button.HorizontalContentAlignment = HorizontalAlignment.Left; button.Margin = new Thickness(0, 0, 0, 7); button.BorderThickness = new Thickness(0); navigation[name] = button; return button;
    }
    private void Navigate(string page)
    {
        bool changedPage = vm.CurrentPage != page;
        vm.CurrentPage = page; repaint = null;
        string primary = page switch { "Processes" or "Activity details" or "Startup" or "Services & tasks" or "Activity history" => "Activity", "Devices" or "Hardware events" or "Drive reliability" => "Overview", "Drivers" => "Updates", "Folder review" or "Recycle Bin" or "Custom rules" or "Browser profiles" => "Storage & Apps", _ => page };
        foreach (var pair in navigation) { pair.Value.SetResourceReference(Control.BackgroundProperty, pair.Key == primary ? "SelectionBrush" : "SurfaceBrush"); AutomationProperties.SetHelpText(pair.Value, pair.Key == primary ? "Current area" : "Open " + pair.Key); }
        content.Content = page switch { "Activity" => ActivityPage(), "Activity details" => ActivityDetailsPage(), "Processes" => ProcessesPage(), "Activity history" => ActivityHistoryPage(), "Updates" => DailyUpdatesPage(), "Drivers" => DriversPage(), "Hardware events" => HardwareEventsPage(), "Drive reliability" => DriveReliabilityPage(), "Services & tasks" => StartupAuxiliaryPage(), "Storage & Apps" => StoragePage(), "Folder review" => FolderReviewPage(), "Recycle Bin" => RecycleBinPage(), "Custom rules" => CustomRulesPage(), "Browser profiles" => BrowserProfilesPage(), "Settings" => SettingsPage(), "History" => HistoryPage(), "Devices" => DevicesPage(), "Startup" => DailyStartupPage(), _ => OverviewPage() };
        RefreshVisible();
        if (changedPage) pageScroll.ScrollToTop();
    }
    private StackPanel Page(string title, string? description = null)
    {
        var panel = new StackPanel(); var heading = Text(title, 25, true); heading.Margin = new Thickness(0, 0, 0, description is null ? 14 : 3); panel.Children.Add(heading);
        if (!string.IsNullOrWhiteSpace(description)) { var detail = Text(description, 12, false, true); detail.Margin = new Thickness(0, 0, 0, 14); panel.Children.Add(detail); }
        return panel;
    }
    private StackPanel OverviewPage()
    {
        var page = Page("Overview");
        var status = new WrapPanel();
        var devices = CompactButton("Devices", () => Navigate("Devices"));
        var coverage = Text("Partial coverage", 12, false, true); coverage.VerticalAlignment = VerticalAlignment.Center; coverage.Margin = new Thickness(6, 0, 0, 6); coverage.ToolTip = "Coverage depends on your hardware and Windows providers. See Devices for checked sources and unavailable readings.";
        status.Children.Add(devices); status.Children.Add(coverage); page.Children.Add(status);
        var heading = Text("Needs attention", 17, true); heading.Margin = new Thickness(0, 18, 0, 4); page.Children.Add(heading);
        var findings = new StackPanel(); page.Children.Add(findings);
        string previous = "";
        repaint = () => {
            var readings = vm.Engine.Readings; var fresh = readings.Count(r => r.IsCurrent);
            devices.Content = vm.Inventory is null ? "Devices" : $"Devices · {vm.Inventory.Devices.Count}";
            var all = vm.Engine.Findings.ToList();
            foreach (var check in vm.Inventory?.SecurityChecks.Where(s => s.NeedsAttention) ?? [])
                all.Add(new Finding("security:" + check.Category, check.Category + " · " + check.Status, check.Detail, Severity.Warning, "Devices", check.CheckedUtc,
                    !inventoryAcquiredAt.HasValue || clock.Elapsed(inventoryAcquiredAt.Value, clock.Timestamp) is var securityAge && (securityAge < TimeSpan.Zero || securityAge > TimeSpan.FromMinutes(15))));
            int available = updateChoices.Count(c => !vm.Preferences.HeldUpdates.Contains(c.Candidate.Id, StringComparer.OrdinalIgnoreCase) && (!vm.Preferences.SkippedVersions.TryGetValue(c.Candidate.Id, out var skipped) || skipped != c.Available));
            if (available > 0 && updateProvider?.LastCheckedUtc is { } checkedAt) all.Add(new Finding("available-updates", $"{available} application updates available", "Review versions, sources and restart constraints in Updates. Held and skipped versions are excluded.", Severity.Information, "Updates", checkedAt, updateCheckFailed || !updateAcquiredAt.HasValue || clock.Elapsed(updateAcquiredAt.Value, clock.Timestamp) > TimeSpan.FromHours(24)));
            string signature = string.Join("|", all.Select(f => f.Id + f.Title + f.CurrentUnknown + f.Evidence)) + (fresh > 0);
            if (signature == previous) return; previous = signature; findings.Children.Clear(); heading.Visibility = all.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (all.Count == 0)
            {
                var quiet = new StackPanel(); quiet.Children.Add(Text(fresh > 0 ? "No new issues observed" : "Waiting for current evidence", 19, true));
                quiet.Children.Add(Text(fresh > 0 ? "Within the available checks." : "No fresh readings yet.", 12, false, true));
                findings.Children.Add(Card(quiet));
            }
            foreach (var f in all.OrderByDescending(f => f.Severity))
            {
                var stack = new StackPanel(); var severity = Text(f.Severity + (f.CurrentUnknown ? " · current status unknown" : ""), 11, true, true); if (!SystemParameters.HighContrast && f.Severity == Severity.Critical) severity.Foreground = new SolidColorBrush(Color.FromRgb(224, 104, 104)); stack.Children.Add(severity); stack.Children.Add(Text(f.Title, 17, true)); stack.Children.Add(new Expander { Header = "Evidence", Content = Text(f.Evidence, 12, false, true), Margin = new Thickness(0, 4, 0, 0) });
                var action = Button(f.Destination == "Updates" ? "Review updates →" : FindingActivityTarget(f) is null && f.Destination.Contains("Device", StringComparison.OrdinalIgnoreCase) ? "View devices →" : "Open activity →", () => OpenFinding(f)); action.HorizontalAlignment = HorizontalAlignment.Left; action.Margin = new Thickness(0, 12, 0, 0); stack.Children.Add(action); findings.Children.Add(Card(stack));
            }
        }; return page;
    }
    private StackPanel StoragePage()
    {
        var page = Page("Storage & Apps");
        var tabs = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        foreach (string view in new[] { "Cleanup", "Apps" }) { var tab = CompactButton(view, () => { storageView = view; Navigate("Storage & Apps"); }); if (storageView == view) tab.SetResourceReference(BackgroundProperty, "SelectionBrush"); tabs.Children.Add(tab); } page.Children.Add(tabs);
        if (storageView == "Apps") { BuildInstalledApps(page); return page; }
        BuildCleanupPage(page); return page;
    }
    private StackPanel FolderReviewPage()
    {
        var page = Page("Folder review");
        page.Children.Add(CompactButton("← Cleanup", OpenCleanup));
        var actions = new WrapPanel(); var choose = Button("Choose folder to scan", async () => await ScanAsync()); choose.IsEnabled = scanCancellation is null; actions.Children.Add(choose); if (scanCancellation is not null) actions.Children.Add(Button("Cancel scan", () => scanCancellation?.Cancel())); actions.Children.Add(Button("Open Recycle Bin ↗", () => Process.Start(new ProcessStartInfo("explorer.exe", "shell:RecycleBinFolder") { UseShellExecute = true }))); page.Children.Add(actions);
        var state = Text(scanCancellation is null ? "Select a location to scan." : "Scanning…", 12, false, true); state.Margin = new Thickness(0, 8, 0, 10); page.Children.Add(state);
        if (scanCancellation is null) { var quick = new WrapPanel(); quick.Children.Add(Button("Review Downloads", async () => { var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"); if (Directory.Exists(path)) await ScanFolderAsync(path); else await ScanAsync(); })); page.Children.Add(quick); }
        if (scanReport is { } report)
        {
            state.Text = $"{(report.Cancelled ? "Cancelled" : report.LimitReached || report.Errors.Count > 0 ? "Partial scan" : "Scan complete within allowed scope")} · {report.ScannedFiles:N0} files · {Bytes(report.ScannedBytes)} observed · {report.CheckedUtc.ToLocalTime():g}";
            page.Children.Add(Text(report.Root, 12, false, true));
            page.Children.Add(Text("Largest observed folders", 17, true)); var folders = Table(("Folder", "Path", 440), ("Bytes", "Bytes", 140), ("Files", "FileCount", 90)); folders.Height = Math.Clamp(56 + report.Folders.Count * 36, 96, 180); folders.ItemsSource = report.Folders.Take(50); page.Children.Add(folders);
            page.Children.Add(Text("Review candidates", 17, true)); var candidates = SelectionTable(("Exact path", "Path", 400), ("Size", "Size", 100), ("Category", "Category", 130), ("Why listed", "Reason", 280)); candidates.Height = 260; foreach (var choice in fileChoices) choice.SizeUnits = vm.Preferences.SizeUnits; candidates.ItemsSource = fileChoices; page.Children.Add(candidates);
            page.Children.Add(Button("Review selected cleanup", () => { candidates.CommitEdit(); ReviewCleanup(); }));
            page.Children.Add(new Expander { Header = "Scan details & exclusions", Margin = new Thickness(0, 10, 0, 0), Content = Section("Scan coverage", $"Bound reached: {report.LimitReached}", string.Join("\n", report.Skipped.Take(20)), string.Join("\n", report.Errors.Take(10))) });
        }
        return page;
    }
    private string storageView = "Cleanup";
    private void BuildInstalledApps(StackPanel page)
    {
        page.Children.Add(Text(vm.Inventory is { } loaded ? $"{loaded.Apps.Count} installed apps" : inventoryBusy ? "Loading applications…" : "Use Refresh to load installed applications.", 12, false, true));
        page.Children.Add(Text("Search apps", 12, false, true)); var search = Input("Filter installed applications"); page.Children.Add(search);
        var apps = Table(("Application", "Name", 250), ("Installed", "Version", 130), ("Publisher", "Publisher", 240)); apps.Height = 360; page.Children.Add(apps);
        void Filter() => apps.ItemsSource = vm.Inventory?.Apps.Where(a => a.Name.Contains(search.Text, StringComparison.OrdinalIgnoreCase)).ToList(); search.TextChanged += (_, _) => Filter(); Filter();
        var manage = Button("Manage selected application", () => { if (apps.SelectedItem is InstalledApp selected) ShowInstalledApp(selected); }); manage.IsEnabled = false;
        apps.SelectionChanged += (_, _) => manage.IsEnabled = apps.SelectedItem is InstalledApp; page.Children.Add(manage);
        page.Children.Add(new Expander { Header = "Inventory details", Margin = new Thickness(0, 14, 0, 0), Content = Text("Registry and current-user packages. Portable apps may be absent. Last use is unknown.", 12, false, true) });
    }
    private StackPanel SettingsPage()
    {
        var page = Page("Settings");
        page.Children.Add(Text("Appearance", 17, true)); var themes = new WrapPanel(); foreach (var theme in new[] { "System", "Light", "Dark" }) { var option = new RadioButton { Content = theme, GroupName = "Appearance", IsChecked = vm.Preferences.Theme == theme }; option.Checked += (_, _) => { vm.Preferences.Theme = theme; App.ApplyTheme(theme); SavePreferences(); }; themes.Children.Add(option); } page.Children.Add(themes);
        var displaySettings = new WrapPanel { Margin = new Thickness(0, 18, 0, 8) };
        var sizeUnits = new WrapPanel(); var binaryUnits = new RadioButton { Content = "GiB / MiB", GroupName = "SizeUnits", IsChecked = vm.Preferences.SizeUnits != "Decimal" }; var decimalUnits = new RadioButton { Content = "GB / MB", GroupName = "SizeUnits", IsChecked = vm.Preferences.SizeUnits == "Decimal" }; AutomationProperties.SetName(binaryUnits, "Binary size units"); AutomationProperties.SetName(decimalUnits, "Decimal size units"); sizeUnits.Children.Add(binaryUnits); sizeUnits.Children.Add(decimalUnits);
        var unitsField = new StackPanel { Margin = new Thickness(0, 0, 16, 0) }; unitsField.Children.Add(Text("Storage and process sizes", 12, false, true)); unitsField.Children.Add(sizeUnits); displaySettings.Children.Add(unitsField);
        var retention = Input("History retention days", vm.Preferences.RetentionDays.ToString()); var retentionField = new StackPanel { Width = 170 }; retentionField.Children.Add(Text("History retention · days", 12, false, true)); retentionField.Children.Add(retention); displaySettings.Children.Add(retentionField); page.Children.Add(displaySettings);
        page.Children.Add(Text("Shorter retention removes older history. Sensor charts keep their labeled units.", 12, false, true));
        var trayCheck = new CheckBox { Content = "Keep monitoring in the tray when I close the window", IsChecked = vm.Preferences.MonitorInTray }; trayCheck.Checked += (_, _) => { vm.Preferences.MonitorInTray = true; SavePreferences(); }; trayCheck.Unchecked += (_, _) => { vm.Preferences.MonitorInTray = false; SavePreferences(); }; page.Children.Add(trayCheck);
        page.Children.Add(Text("Quit stops monitoring.", 12, false, true));
        var notify = new CheckBox { Content = "Show meaningful finding notifications for this session", IsChecked = notificationsSnoozedUntil != DateTimeOffset.MaxValue }; notify.Checked += (_, _) => notificationsSnoozedUntil = DateTimeOffset.MinValue; notify.Unchecked += (_, _) => notificationsSnoozedUntil = DateTimeOffset.MaxValue; page.Children.Add(notify); page.Children.Add(Button("Snooze notifications · 1 hour", () => { notificationsSnoozedUntil = clock.UtcNow.AddHours(1); footer.Text = "Notifications snoozed. Findings remain visible in Overview."; }));
        var thresholds = new WrapPanel { Margin = new Thickness(0, 20, 0, 14) }; var cpu = Input("Sustained CPU threshold percent", vm.Preferences.CpuThreshold.ToString()); var memory = Input("Memory usage threshold percent", (100 - vm.Preferences.AvailableMemoryThresholdPercent).ToString()); var duration = Input("Sustained duration seconds", vm.Preferences.SustainedSeconds.ToString()); foreach (var pair in new[] { ("CPU load %", cpu), ("Memory usage %", memory), ("Sustained seconds", duration) }) { var field = new StackPanel { Width = 150, Margin = new Thickness(0, 0, 12, 0) }; field.Children.Add(Text(pair.Item1, 12, false, true)); field.Children.Add(pair.Item2); thresholds.Children.Add(field); } page.Children.Add(thresholds);
        var paths = Input("Protected locations", string.Join(Environment.NewLine, vm.Preferences.ProtectedPaths)); paths.AcceptsReturn = true; paths.Height = 180; paths.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        var protectedBody = new StackPanel(); protectedBody.Children.Add(Text("One full folder path per line. Excluded from scans and cleanup.", 12, false, true)); protectedBody.Children.Add(paths);
        page.Children.Add(new Expander { Header = "Protected locations", Content = protectedBody, Margin = new Thickness(0, 12, 0, 14) });
        var feedback = Text("", 12); settingsSaveFeedback = feedback; AutomationProperties.SetName(feedback, "Preferences save status"); page.Children.Add(feedback);
        page.Children.Add(Button("Save preferences", () => {
            if (!double.TryParse(cpu.Text, out var c) || !double.IsFinite(c) || c < 50 || c > 100 || !double.TryParse(memory.Text, out var memoryUsage) || !double.IsFinite(memoryUsage) || memoryUsage < 70 || memoryUsage > 99 || !int.TryParse(duration.Text, out var seconds) || seconds < 10 || seconds > 1800) { feedback.Text = "Use CPU 50–100%, memory usage 70–99%, and duration 10–1800 seconds."; return; }
            if (!int.TryParse(retention.Text, out var retentionDays) || retentionDays < 1 || retentionDays > 365) { feedback.Text = "History retention must be 1–365 days."; return; }
            var protectedPaths = paths.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim()).ToList();
            if (protectedPaths.Count > 256) { feedback.Text = "Use at most 256 protected locations. Existing saved locations are unchanged."; return; }
            if (protectedPaths.Any(p => !Path.IsPathFullyQualified(p))) { feedback.Text = "Each protected location must be an absolute directory path."; return; }
            vm.Preferences.ProtectedPaths = protectedPaths; vm.Preferences.CpuThreshold = c; vm.Preferences.AvailableMemoryThresholdPercent = 100 - memoryUsage; vm.Preferences.SustainedSeconds = seconds; vm.Preferences.SizeUnits = decimalUnits.IsChecked == true ? "Decimal" : "Binary"; vm.Preferences.RetentionDays = retentionDays; SavePreferences();
        }));
        var storageDetails = new StackPanel(); storageDetails.Children.Add(Text(IsStandardProfile ? "Standard user profile" : "Custom profile · normal launches use a different folder", 12, false, true));
        storageDetails.Children.Add(Text("PC Dashboard " + typeof(MainWindow).Assembly.GetName().Version?.ToString(3) + " · Windows x64", 12, false, true));
        var folder = Input("Settings storage folder", dataDirectory); folder.IsReadOnly = true; folder.TextWrapping = TextWrapping.Wrap; storageDetails.Children.Add(folder);
        page.Children.Add(new Expander { Header = "Settings storage", Content = storageDetails, Margin = new Thickness(0, 12, 0, 0) });
        return page;
    }
    private async Task CollectLoopAsync()
    {
        Task<SampleBatch>? pending = null;
        while (!lifetime.IsCancellationRequested)
        {
            bool active = !suspended && !changingHost && (IsVisible || vm.Preferences.MonitorInTray);
            if (!active) { vm.Engine.SetMonitoring(false, "Monitoring paused"); await Delay(1000); continue; }
            double cadence = vm.Investigating ? 1 : IsVisible && WindowState != WindowState.Minimized ? 2 : 10;
            vm.Engine.SetCadence(TimeSpan.FromSeconds(cadence)); vm.Engine.SetMonitoring(true, "Collecting");
            bool processes = lastProcessAt == 0 || clock.Elapsed(lastProcessAt, clock.Timestamp).TotalSeconds >= 20;
            if (pending is null) pending = Task.Run(() => metrics.SampleAsync(processes, lifetime.Token), lifetime.Token);
            try
            {
                var batch = await pending.WaitAsync(TimeSpan.FromSeconds(4), lifetime.Token); pending = null;
                if (processes) lastProcessAt = clock.Timestamp;
                if (changingHost || lifetime.IsCancellationRequested) continue;
                vm.Engine.Accept(batch); await RecordActivitySummariesAsync(); vm.IsCollecting = true; vm.ProviderStatus = "Read-only collection";
                if (vm.Investigating)
                {
                    var accepted = vm.Engine.Readings.Where(r => r.IsCurrent && batch.Metrics.Any(s => s.Key == r.Sample.Key && s.DeviceId == r.Sample.DeviceId && s.Sequence == r.Sample.Sequence && s.AcquiredTicks == r.Sample.AcquiredTicks)).Select(r => r.Sample).ToArray();
                    if (accepted.Length > 0) investigation.Add(new(accepted, vm.Engine.ProcessesCurrent ? batch.Processes : Array.Empty<ProcessReading>())); int elapsed = (int)clock.Elapsed(investigationStart, clock.Timestamp).TotalSeconds;
                    vm.InvestigationStatus = $"Recording {Math.Min(elapsed, 120)} / 120 seconds · {investigation.Count} samples. You can continue browsing.";
                    if (elapsed >= 120) FinishInvestigation(false);
                }
            }
            catch (TimeoutException) { vm.ProviderStatus = "Provider delayed · previous readings age normally"; }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { break; }
            catch (Exception ex) { pending = null; vm.ProviderStatus = "Readings unavailable · retrying"; Log("Provider", "Sampling failed", ex.GetType().Name); }
            await Delay((int)(cadence * 1000));
        }
    }
    private async Task Delay(int milliseconds) { try { await Task.Delay(milliseconds, lifetime.Token); } catch (OperationCanceledException) { } }
    private void RefreshVisible()
    {
        vm.Engine.Tick();
        if (vm.Investigating && clock.Elapsed(investigationStart, clock.Timestamp) >= TimeSpan.FromSeconds(120)) FinishInvestigation(false);
        subtitle.Text = inventoryBusy ? "Refreshing…" : vm.Inventory is null ? "Inventory pending" : "Checked " + vm.Inventory.CheckedUtc.ToLocalTime().ToString("t");
        footer.Text = store.LastNotice ?? operationNotice ?? ((vm.ProviderStatus is "Read-only collection" or "Connecting to Windows…" ? vm.Engine.CoverageStatus.StartsWith("Collection active") ? "Live" : vm.Engine.CoverageStatus : vm.ProviderStatus) + "  ·  " + (vm.Investigating ? "1s investigation" : IsVisible && WindowState != WindowState.Minimized ? "2s refresh" : "10s refresh"));
        if (IsVisible && WindowState != WindowState.Minimized) repaint?.Invoke();
        foreach (var finding in vm.Engine.Findings)
        {
            var key = finding.Id + finding.FirstObservedUtc;
            if (!loggedFindings.Add(key)) continue;
            loggedFindingOrder.Enqueue(key);
            while (loggedFindingOrder.Count > 5000) loggedFindings.Remove(loggedFindingOrder.Dequeue());
            Log("Finding", finding.Title, finding.Evidence);
        }
        foreach (var finding in vm.Engine.DrainNotifications())
            if (verificationNotificationSink is not null) verificationNotificationSink(finding);
            else if (notificationsSnoozedUntil != DateTimeOffset.MaxValue && (finding.Severity == Severity.Critical || clock.UtcNow >= notificationsSnoozedUntil)) { tray.Visible = true; tray.ShowBalloonTip(6000, finding.Severity + " · PC Dashboard", finding.Title, finding.Severity == Severity.Critical ? Forms.ToolTipIcon.Error : Forms.ToolTipIcon.Info); }
    }
    private async Task RefreshInventoryAsync()
    {
        if (inventoryBusy) return; inventoryBusy = true; operationNotice = null;
        try { var result = await inventoryGate.RunAsync(inventory.ReadAsync, TimeSpan.FromSeconds(20), lifetime.Token); if (result.Value is { } acquired) { vm.Inventory = acquired; inventoryAcquiredAt = clock.Timestamp; await RecordVolumeCapacityAsync(acquired.Volumes); Log("Inventory", "Device and application inventory refreshed", $"{vm.Inventory.Devices.Count} devices; {vm.Inventory.Apps.Count} app entries. Coverage is partial."); } else operationNotice = result.Detail; }
        catch (OperationCanceledException) { }
        catch (Exception ex) { operationNotice = "Inventory unavailable · use Refresh to retry"; Log("Provider", "Inventory could not finish", ex.GetType().Name); }
        finally { inventoryBusy = false; if (vm.CurrentPage is "Devices" or "Updates" or "Startup" or "Storage & Apps") Navigate(vm.CurrentPage); }
    }
    private void ToggleInvestigation()
    {
        if (vm.Investigating) { FinishInvestigation(true); return; }
        investigation.Clear(); investigationStart = clock.Timestamp; vm.Investigating = true; vm.InvestigationStatus = "Starting two-minute sample…"; investigationCancellation = new(); Log("Investigation", "Two-minute investigation started", "Read-only sampling; no workload or stress test is launched.");
    }
    private void FinishInvestigation(bool cancelled)
    {
        vm.Investigating = false; investigationCancellation?.Cancel(); investigationCancellation?.Dispose(); investigationCancellation = null;
        var cpu = investigation.SelectMany(b => b.Metrics).Where(m => m.Key == "cpu.utilization" && m.Quality == ReadingQuality.Good && m.Value.HasValue).Select(m => m.Value!.Value).ToArray();
        var contributors = investigation.SelectMany(b => b.Processes).Where(p => p.CpuPercent.HasValue).GroupBy(p => (p.Pid, p.StartTimeTicks, p.Name)).Select(g => (Name: g.Key.Name, Cpu: g.Average(p => p.CpuPercent!.Value))).OrderByDescending(p => p.Cpu).Take(3).ToArray();
        string measured = cpu.Length > 0 ? $"Mean CPU {cpu.Average():0.0}%; peak {cpu.Max():0.0}%." : "CPU coverage unavailable.";
        vm.InvestigationStatus = $"{(cancelled ? "Cancelled" : "Finished")} · {investigation.Count} samples. {measured} " + (contributors.Length > 0 ? "Largest measured CPU contributors: " + string.Join(", ", contributors.Select(p => $"{p.Name} ({p.Cpu:0.0}%)")) + ". " : "No process attribution available. ") + "Correlation does not establish the cause of a slowdown.";
        Log("Investigation", cancelled ? "Investigation cancelled" : "Investigation completed", vm.InvestigationStatus); investigation.Clear();
    }
    private async Task ScanAsync()
    {
        var picker = new OpenFolderDialog { Title = "Choose a folder for a read-only storage scan", Multiselect = false };
        if (picker.ShowDialog(this) != true) return;
        await ScanFolderAsync(picker.FolderName);
    }
    private async Task ScanFolderAsync(string folder)
    {
        if (scanCancellation is not null) return;
        scanReport = null; operationNotice = null; fileChoices.Clear(); scanCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token); Navigate("Folder review");
        try { scanReport = await new StorageScanner().ScanAsync(folder, vm.Preferences.ProtectedPaths.ToArray(), scanCancellation.Token); fileChoices = scanReport.Candidates.Select(c => new FileChoice { Candidate = c }).ToList(); Log("Storage", scanReport.Cancelled ? "Folder scan cancelled" : "Folder scan completed", $"{scanReport.ScannedFiles} files observed. Scan only; no files changed."); }
        catch (Exception ex) { Log("Storage", "Folder scan unavailable", ex.GetType().Name); operationNotice = "Folder could not be scanned. Check access or choose another folder."; }
        finally { scanCancellation.Dispose(); scanCancellation = null; if (vm.CurrentPage == "Folder review") Navigate("Folder review"); }
    }
    private void PreviewExport(string search)
    {
        string json = JsonSerializer.Serialize(store.Read(search).Select(h => new { h.TimestampUtc, h.Category, Summary = Redact(h.Summary), Detail = Redact(h.Detail) }), new JsonSerializerOptions { WriteIndented = true });
        var dialog = new Window { Title = "Preview redacted report", Owner = this, Width = 760, Height = 580, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var panel = new DockPanel { Margin = new Thickness(20) }; var instructions = Text("Review before sharing. Usernames and common local paths are redacted; other identifying details may remain.", 13); DockPanel.SetDock(instructions, Dock.Top); panel.Children.Add(instructions);
        var save = Button("Save reviewed report…", () => { var picker = new SaveFileDialog { FileName = "pc-dashboard-report.json", Filter = "JSON report|*.json" }; if (picker.ShowDialog(dialog) == true) { File.WriteAllText(picker.FileName, json); dialog.Close(); } }); DockPanel.SetDock(save, Dock.Bottom); panel.Children.Add(save);
        panel.Children.Add(new TextBox { Text = json, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 12, 0, 12) }); dialog.Content = panel; dialog.ShowDialog();
    }
    private static string Redact(string value)
    {
        value = value.Replace(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "[user profile]", StringComparison.OrdinalIgnoreCase).Replace(Environment.UserName, "[user]", StringComparison.OrdinalIgnoreCase);
        return System.Text.RegularExpressions.Regex.Replace(value, @"[A-Za-z]:\\[^\r\n\""<>|]+", "[local path]");
    }
    private void SavePreferences()
    {
        store.SavePreferences(vm.Preferences);
        string status = store.IsPersistent ? (IsStandardProfile ? "Saved to disk" : "Saved to disk · custom profile") : "Save not confirmed · storage unavailable";
        if (settingsSaveFeedback is not null) settingsSaveFeedback.Text = status;
        if (!store.IsPersistent) operationNotice = status;
    }
    private void Log(string category, string summary, string detail) { try { store.Append(new(clock.UtcNow, category, summary, detail)); } catch { vm.ProviderStatus = "Local history unavailable · readings continue"; } }
    private void ShowDashboard() { Show(); WindowState = WindowState.Normal; Activate(); tray.Visible = false; }
    private async void Quit()
    {
        if (quitting || maintenanceBusy) return;
        quitting = true; lifetime.Cancel(); scanCancellation?.Cancel(); cleanupCancellation?.Cancel(); updateCancellation?.Cancel(); watchdog.Stop();
        SystemEvents.PowerModeChanged -= PowerChanged; SystemEvents.SessionSwitch -= SessionChanged; SystemEvents.UserPreferenceChanged -= PreferenceChanged;
        tray.Dispose(); dashboardIcon.Dispose();
        await FlushActivitySummariesAsync();
        Log("Monitoring", exitToTray ? "Window handed off to tray" : "Dashboard quit", exitToTray ? "Window collector stops before the lightweight tray collector starts. Fresh acquisition follows the coverage gap." : "Collection stopped; no monitoring while app is closed.");
        store.Dispose(); Close(); Application.Current.Shutdown();
    }
    private void PowerChanged(object sender, PowerModeChangedEventArgs args) => Dispatcher.BeginInvoke(() => { suspended = args.Mode == PowerModes.Suspend; if (args.Mode is PowerModes.Suspend or PowerModes.Resume) { vm.Engine.SetMonitoring(false, args.Mode.ToString()); Log("Coverage", args.Mode.ToString(), "Coverage gap; fresh readings required before resumed status."); } });
    private void SessionChanged(object sender, SessionSwitchEventArgs args) => Dispatcher.BeginInvoke(() => { if (args.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionUnlock) { suspended = args.Reason == SessionSwitchReason.SessionLock; vm.Engine.SetMonitoring(false, args.Reason.ToString()); Log("Coverage", args.Reason.ToString(), "Session coverage gap; fresh readings required when collection resumes."); } });
    private void PreferenceChanged(object sender, UserPreferenceChangedEventArgs e) => Dispatcher.BeginInvoke(() => App.ApplyTheme(vm.Preferences.Theme));
    private Action<string>? verificationSettingsLaunch;
    private void OpenSettings(string uri)
    {
        if (uri is not ("ms-settings:windowsupdate" or "ms-settings:appsfeatures" or "ms-settings:storagesense" or "ms-settings:windowsdefender")) throw new ArgumentException("Unsupported Windows Settings destination.");
        try { if (verificationSettingsLaunch is not null) verificationSettingsLaunch(uri); else Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); }
        catch { MessageBox.Show("Windows Settings could not open. Open Settings from Start to review this area.", "PC Dashboard"); }
    }
    private sealed record Choice(string Id, string Name);
    private static TextBlock Text(string text, double size = 14, bool bold = false, bool muted = false) { var t = new TextBlock { Text = text, FontSize = size, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, Margin = new Thickness(0, 2, 0, 4) }; if (muted) t.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush"); return t; }
    private static TextBox Input(string name, string text = "") { var t = new TextBox { Text = text }; AutomationProperties.SetName(t, name); return t; }
    private static Button Button(string name, Action click) { var b = new Button { Content = name }; AutomationProperties.SetName(b, name); b.Click += (_, _) => click(); return b; }
    private static Border Card(UIElement child) { var b = new Border { Child = child, Padding = new Thickness(18), Margin = new Thickness(0, 10, 0, 10), CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1) }; b.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush"); b.SetResourceReference(Border.BorderBrushProperty, "BorderBrush"); if (!SystemParameters.HighContrast) b.Effect = new DropShadowEffect { Color = Colors.Black, Opacity = .045, BlurRadius = 13, ShadowDepth = 3 }; return b; }
    private static Color MetricColor(string key)
    {
        if (SystemParameters.HighContrast) return SystemColors.WindowTextColor;
        bool dark = Application.Current.TryFindResource("BackgroundBrush") is SolidColorBrush background && background.Color.R < 100;
        string value = key.StartsWith("cpu") ? dark ? "#9AA6FF" : "#5865C8" : key.StartsWith("memory") ? dark ? "#61D0DF" : "#168290" : key.StartsWith("gpu") ? dark ? "#CAA0FF" : "#9351BE" : key.StartsWith("disk") ? dark ? "#E7B45B" : "#A46B18" : dark ? "#79C9B9" : "#226B63";
        return (Color)ColorConverter.ConvertFromString(value);
    }
    private static StackPanel Section(string title, params string[] lines) { var s = new StackPanel(); s.Children.Add(Text(title, 17, true)); foreach (var line in lines.Where(l => !string.IsNullOrWhiteSpace(l))) s.Children.Add(Text(line, 13, false, true)); return s; }
    private static DataGrid Table(params (string Header, string Path, double Width)[] columns) { var grid = new DataGrid { Margin = new Thickness(0, 10, 0, 10) }; AutomationProperties.SetName(grid, string.Join(", ", columns.Select(c => c.Header))); foreach (var c in columns) grid.Columns.Add(new DataGridTextColumn { Header = c.Header, Binding = new Binding(c.Path), Width = c.Width }); return grid; }
    private string Bytes(long value) => FormatBytes(value, vm.Preferences.SizeUnits);
    private static string FormatBytes(long value, string units)
    {
        double scale = units == "Decimal" ? 1000 : 1024; string[] labels = units == "Decimal" ? new[] { "B", "KB", "MB", "GB", "TB" } : new[] { "B", "KiB", "MiB", "GiB", "TiB" };
        double amount = value; int index = 0; while (Math.Abs(amount) >= scale && index < labels.Length - 1) { amount /= scale; index++; }
        return index == 0 ? $"{value} B" : $"{amount:0.0} {labels[index]}";
    }
}
