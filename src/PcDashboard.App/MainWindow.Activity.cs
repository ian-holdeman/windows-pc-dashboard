using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PcDashboard.Core;

namespace PcDashboard.App;

public sealed partial class MainWindow
{
    private static readonly string[] ActivityCategories = { "CPU", "Memory", "GPU", "Disk", "Network" };
    private string activityCategory = "CPU";
    private readonly Dictionary<string, string> activityDevices = new();
    private readonly HashSet<string> pinnedActivityDevices = new();
    private readonly Dictionary<string, string> activityMetrics = new();
    private Finding? activityFinding;

    private static string[] CategoryMetrics(string category) => category switch
    {
        "CPU" => new[] { "cpu.utilization" },
        "Memory" => new[] { "memory.availablePercent", "memory.commit", "memory.pagesPerSecond", "memory.total", "memory.commitLimit" },
        "GPU" => new[] { "gpu.utilization", "gpu.power", "gpu.temperature", "gpu.memory.used", "gpu.clock" },
        "Disk" => new[] { "disk.active", "disk.read", "disk.write", "disk.latency" },
        _ => new[] { "network.receive", "network.send" }
    };
    private static bool InCategory(MetricReading reading, string category) =>
        reading.Sample.Key.StartsWith(category.ToLowerInvariant() + ".", StringComparison.Ordinal)
        || category == "GPU" && reading.Sample.Key == "thermal.critical";
    private static string MetricName(string key) => key switch
    {
        "cpu.utilization" or "gpu.utilization" or "memory.availablePercent" => "Utilization",
        "memory.available" => "Available",
        "memory.commit" => "Committed",
        "memory.total" => "Physical memory",
        "memory.commitLimit" => "Commit limit",
        "memory.pagesPerSecond" => "Paging",
        "gpu.power" => "Power",
        "gpu.temperature" => "Temperature",
        "gpu.memory.used" => "GPU memory",
        "gpu.clock" => "Clock",
        "disk.active" => "Active time",
        "disk.read" => "Read",
        "disk.write" => "Write",
        "disk.latency" => "Response time",
        "network.receive" => "Receive",
        "network.send" => "Send",
        "thermal.critical" => "Thermal limit",
        "gpu.throttled" => "Throttling",
        _ => key
    };
    private string ReadingValue(MetricReading? reading)
    {
        if (reading is not { IsCurrent: true } || reading.Sample.Value is not { } value) return "—";
        if (reading.Sample.Key == "memory.availablePercent") return MetricEngine.Format(ActivityValue(reading.Sample.Key, value), "%");
        if (reading.Sample.Unit == "bytes") return Bytes((long)value);
        if (reading.Sample.Unit == "B/s") return Bytes((long)value) + "/s";
        return reading.DisplayValue;
    }
    // Keep acquisition/history identity and pressure evidence as available memory. Only the displayed
    // physical-memory percentage is complemented; a missing or invalid source never becomes 100% used.
    private static double? ActivityValue(string key, double? value) => key == "memory.availablePercent"
        ? value is { } available && double.IsFinite(available) && available is >= 0 and <= 100 ? 100 - available : null
        : value;
    private const string MemoryUtilizationEvidence = "Physical memory utilization = 100% − available physical memory. Available memory remains the original source reading.";
    private static string ReadingState(MetricReading? reading) => reading is null ? "Unavailable" : reading.IsCurrent && reading.Quality == ReadingQuality.Good ? "" : reading.Quality.ToString();
    private string DeviceLabel(string category, string id, IEnumerable<MetricReading> readings)
    {
        if (id == "system") return category == "Memory" ? "System memory" : "Processor";
        if (id.EndsWith(":unavailable", StringComparison.Ordinal) || id.EndsWith(":none", StringComparison.Ordinal)) return category + " readings unavailable";
        var match = readings.FirstOrDefault(r => r.Sample.DeviceId == id);
        if (category is "Network" or "GPU" && match?.Sample.Detail is { } detail && detail.Contains(';')) return detail.Split(';')[0];
        return id.StartsWith("disk:", StringComparison.Ordinal) ? "Disk " + id[5..] : id;
    }
    private static Button CompactButton(string name, Action action)
    {
        var button = Button(name, action); button.Padding = new Thickness(11, 7, 11, 7); button.Margin = new Thickness(0, 0, 7, 6); button.HorizontalAlignment = HorizontalAlignment.Left; return button;
    }
    private void SelectActivityCategory(string category, bool focusCategory = false)
    {
        activityFinding = null;
        activityCategory = category;
        Navigate("Activity");
        if (focusCategory)
            _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
            {
                if (vm.CurrentPage != "Activity" || activityCategory != category) return;
                var selected = VisualDescendants<Button>(content).FirstOrDefault(button => AutomationProperties.GetName(button) == category + " section");
                selected?.BringIntoView();
                selected?.Focus();
            }));
    }
    private StackPanel ActivityDetailsPage() => ActivityPage();

    private StackPanel ActivityPage()
    {
        var page = Page("Activity");
        var toolbar = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        var investigate = CompactButton("Investigate · 2 min", ToggleInvestigation); toolbar.Children.Add(investigate);
        toolbar.Children.Add(CompactButton("Processes", () => Navigate("Processes")));
        toolbar.Children.Add(CompactButton("Startup", () => Navigate("Startup")));
        toolbar.Children.Add(CompactButton("Past readings", () => Navigate("Activity history")));
        var title = (FrameworkElement)page.Children[0]; page.Children.RemoveAt(0);
        var header = new Grid { Margin = new Thickness(0, 0, 0, 6) }; header.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); header.ColumnDefinitions.Add(new()); header.RowDefinitions.Add(new() { Height = GridLength.Auto }); header.RowDefinitions.Add(new() { Height = GridLength.Auto }); header.Children.Add(title); header.Children.Add(toolbar); page.Children.Add(header);
        var investigationText = Text("", 12, false, true); investigationText.Visibility = Visibility.Collapsed; page.Children.Add(investigationText);

        var categories = new System.Windows.Controls.Primitives.UniformGrid { Columns = 5, Margin = new Thickness(0, 0, -8, 12) };
        var categoryValues = new Dictionary<string, TextBlock>();
        var categoryStates = new Dictionary<string, TextBlock>();
        foreach (string category in ActivityCategories)
        {
            var color = MetricColor(category.ToLowerInvariant());
            var body = new StackPanel(); var label = Text(category, 11, true); label.Margin = new Thickness(0); body.Children.Add(label);
            var value = Text("—", category == "Network" ? 17 : 22, true); value.Margin = new Thickness(0, 3, 0, 0); value.Foreground = new SolidColorBrush(color); body.Children.Add(value);
            var state = Text("", 10, false, true); state.Margin = new Thickness(0, 1, 0, 0); body.Children.Add(state);
            categoryValues[category] = value; categoryStates[category] = state;
            var tab = Button(category + " section", () => SelectActivityCategory(category));
            AutomationProperties.SetHelpText(tab, category == activityCategory ? "Selected category" : "Show " + category + " readings");
            tab.Content = body; tab.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            tab.Padding = new Thickness(12, 10, 12, 8); tab.Margin = new Thickness(0, 0, 8, 8);
            tab.BorderThickness = new Thickness(category == activityCategory ? 2 : 1);
            if (category == activityCategory) tab.BorderBrush = new SolidColorBrush(color);
            if (!SystemParameters.HighContrast)
            {
                var surface = ((SolidColorBrush)FindResource("SurfaceBrush")).Color;
                tab.Background = new LinearGradientBrush(surface, Color.FromRgb((byte)(surface.R * .88 + color.R * .12), (byte)(surface.G * .88 + color.G * .12), (byte)(surface.B * .88 + color.B * .12)), 55);
            }
            tab.KeyDown += (_, e) =>
            {
                if (e.Key is not (Key.Left or Key.Right)) return;
                int index = Array.IndexOf(ActivityCategories, category);
                SelectActivityCategory(ActivityCategories[(index + (e.Key == Key.Right ? 1 : 4)) % ActivityCategories.Length], focusCategory: true); e.Handled = true;
            };
            categories.Children.Add(tab);
        }
        page.Children.Add(categories);

        var alert = Text("", 12, true); alert.Visibility = Visibility.Collapsed; if (!SystemParameters.HighContrast) alert.Foreground = new SolidColorBrush(Color.FromRgb(230, 115, 110)); page.Children.Add(alert);
        var deviceChoices = new WrapPanel { Margin = new Thickness(0, 4, 0, 7) }; page.Children.Add(deviceChoices);
        var metricChoices = new WrapPanel { Margin = new Thickness(0, 4, -8, 4) }; page.Children.Add(metricChoices);
        var metricValues = new Dictionary<string, TextBlock>(); var metricStates = new Dictionary<string, TextBlock>(); var metricButtons = new Dictionary<string, Button>();
        foreach (string key in CategoryMetrics(activityCategory))
        {
            var cell = new StackPanel(); var label = Text(MetricName(key), 11, false, true); label.Margin = new Thickness(0); cell.Children.Add(label);
            var value = Text("—", 18, true); value.Margin = new Thickness(0, 3, 0, 0); value.Foreground = new SolidColorBrush(MetricColor(key)); cell.Children.Add(value);
            var status = Text("", 10, false, true); status.Margin = new Thickness(0); status.Visibility = Visibility.Collapsed; cell.Children.Add(status);
            var button = Button(activityCategory + " · " + MetricName(key), () => { activityMetrics[activityCategory] = key; RefreshVisible(); });
            button.Content = cell; button.Width = activityCategory == "Memory" ? 126 : 120; button.Padding = new Thickness(10, 7, 10, 7);
            button.Margin = new Thickness(0, 0, 8, 8); button.HorizontalContentAlignment = HorizontalAlignment.Left;
            metricValues[key] = value; metricStates[key] = status; metricButtons[key] = button; metricChoices.Children.Add(button);
        }
        if (metricValues.Count == 1) metricChoices.Visibility = Visibility.Collapsed;

        var chart = new TrendChart { Height = 175 }; var chartTitle = Text("", 14, true); var chartState = Text("", 11, false, true); AutomationProperties.SetLabeledBy(chart, chartTitle);
        var chartBody = new StackPanel(); chartBody.Children.Add(chartTitle); chartBody.Children.Add(chart); chartBody.Children.Add(chartState);
        var chartCard = Card(chartBody); chartCard.Margin = new Thickness(0, 0, 0, 10);
        var lower = new Grid(); lower.ColumnDefinitions.Add(new()); lower.ColumnDefinitions.Add(new() { Width = new GridLength(0) }); lower.Children.Add(chartCard);
        var appBody = new StackPanel(); appBody.Children.Add(Text(activityCategory == "Memory" ? "Largest apps" : "Top apps", 14, true));
        var appsState = Text("", 10, false, true); appBody.Children.Add(appsState); var apps = new StackPanel(); appBody.Children.Add(apps);
        var appCard = Card(appBody); appCard.Margin = new Thickness(10, 0, 0, 10); Grid.SetColumn(appCard, 1); lower.Children.Add(appCard); page.Children.Add(lower);

        var details = new StackPanel(); var sourceText = Text("", 12, false, true); details.Children.Add(sourceText);
        var detailsTable = Table(("Reading", "Label", 155), ("Value", "Value", 120), ("Status", "State", 140)); detailsTable.Height = 210; details.Children.Add(detailsTable);
        var evidence = new Expander { Header = "Source & details", Content = details, Margin = new Thickness(0, 3, 0, 0), IsExpanded = activityFinding is not null }; page.Children.Add(evidence);
        string deviceSignature = "", appsSignature = "";
        repaint = () =>
        {
            var readings = vm.Engine.Readings;
            foreach (var category in ActivityCategories)
            {
                var options = readings.Where(r => InCategory(r, category)).ToArray();
                string primaryKey = category switch { "Memory" => "memory.availablePercent", "Network" => "network.receive", _ => CategoryMetrics(category)[0] };
                var candidates = options.Where(r => r.Sample.Key == primaryKey).OrderByDescending(r => r.IsCurrent).ThenByDescending(r => ActivityValue(r.Sample.Key, r.Sample.Value) ?? 0).ToArray();
                var current = activityDevices.TryGetValue(category, out var selectedDevice) ? candidates.FirstOrDefault(r => r.Sample.DeviceId == selectedDevice) : null;
                if (!pinnedActivityDevices.Contains(category))
                    current = current is null ? candidates.FirstOrDefault() : !current.IsCurrent ? candidates.FirstOrDefault(c => c.IsCurrent) ?? current : current;
                if (current is not null) activityDevices[category] = current.Sample.DeviceId;
                categoryValues[category].Text = ReadingValue(current);
                categoryStates[category].Text = current is not { IsCurrent: true } ? ReadingState(current) : (current.Quality == ReadingQuality.Partial ? "Partial · " : "") + (category switch { "Network" => "receive", "Disk" => "active", _ => "utilization" });
            }
            var group = readings.Where(r => InCategory(r, activityCategory)).ToArray();
            var devices = group.Select(r => r.Sample.DeviceId).Distinct().OrderBy(id => id).ToArray();
            if (!activityDevices.TryGetValue(activityCategory, out var device))
            {
                device = group.OrderByDescending(r => r.IsCurrent).Select(r => r.Sample.DeviceId).FirstOrDefault() ?? "system";
                if (devices.Length > 0) activityDevices[activityCategory] = device;
            }
            string signature = string.Join("|", devices) + "|selected:" + device;
            if (deviceSignature != signature)
            {
                deviceSignature = signature; deviceChoices.Children.Clear();
                if (devices.Length > 1 || devices.Length == 1 && devices[0] != device)
                {
                    if (devices.Length <= 6)
                        foreach (var id in devices)
                        {
                            var pick = CompactButton(DeviceLabel(activityCategory, id, group), () => { activityDevices[activityCategory] = id; pinnedActivityDevices.Add(activityCategory); RefreshVisible(); });
                            AutomationProperties.SetName(pick, activityCategory + " device " + id); pick.ToolTip = id;
                            if (id == device) pick.SetResourceReference(BackgroundProperty, "SelectionBrush"); deviceChoices.Children.Add(pick);
                        }
                    else
                    {
                        var list = new ListBox { Width = 390, MaxHeight = 120, ItemsSource = devices.Select(id => new Choice(id, DeviceLabel(activityCategory, id, group))).ToArray(), DisplayMemberPath = "Name", SelectedValuePath = "Id", SelectedValue = device };
                        AutomationProperties.SetName(list, activityCategory + " devices");
                        list.SelectionChanged += (_, _) => { if (list.SelectedItem is Choice selected) { activityDevices[activityCategory] = selected.Id; pinnedActivityDevices.Add(activityCategory); RefreshVisible(); } }; deviceChoices.Children.Add(list);
                    }
                }
                else if (devices.Length == 1 && activityCategory is not ("CPU" or "Memory")) deviceChoices.Children.Add(Text(DeviceLabel(activityCategory, devices[0], group), 12, false, true));
                deviceChoices.Visibility = deviceChoices.Children.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            }
            var selectedReadings = group.Where(r => r.Sample.DeviceId == device).ToArray();
            bool openedHere = activityFinding is not null && FindingActivityTarget(activityFinding) is { } openedTarget && openedTarget.Category == activityCategory && openedTarget.Device == device;
            var focusedFinding = vm.Engine.Findings.FirstOrDefault(f => f.Severity == Severity.Critical && f.Id.StartsWith("critical:" + device + ":", StringComparison.Ordinal))
                ?? (openedHere ? vm.Engine.Findings.FirstOrDefault(f => f.Id == activityFinding!.Id) : null);
            alert.Visibility = focusedFinding is null ? Visibility.Collapsed : Visibility.Visible; alert.Text = focusedFinding is null ? "" : focusedFinding.Title + (focusedFinding.CurrentUnknown ? " · current status unknown" : "");
            if (!SystemParameters.HighContrast) alert.Foreground = new SolidColorBrush(focusedFinding?.Severity == Severity.Critical ? Color.FromRgb(230, 115, 110) : MetricColor(activityCategory.ToLowerInvariant()));
            if (!activityMetrics.TryGetValue(activityCategory, out var selectedKey)) selectedKey = CategoryMetrics(activityCategory)[0];
            selectedTrend = selectedKey + "|" + device;
            foreach (var key in metricValues.Keys)
            {
                var reading = selectedReadings.FirstOrDefault(r => r.Sample.Key == key);
                metricValues[key].Text = ReadingValue(reading);
                metricStates[key].Text = ReadingState(reading); metricStates[key].Visibility = string.IsNullOrEmpty(metricStates[key].Text) ? Visibility.Collapsed : Visibility.Visible;
                metricButtons[key].SetResourceReference(BackgroundProperty, "SurfaceBrush");
                metricButtons[key].BorderThickness = new Thickness(key == selectedKey ? 2 : 1);
                if (key == selectedKey) metricButtons[key].BorderBrush = new SolidColorBrush(MetricColor(key)); else metricButtons[key].SetResourceReference(BorderBrushProperty, "BorderBrush");
                AutomationProperties.SetHelpText(metricButtons[key], key == selectedKey ? "Selected chart metric" : "Show " + MetricName(key) + " chart");
                metricButtons[key].ToolTip = reading is null ? "No supported reading" : (key == "memory.availablePercent" ? MemoryUtilizationEvidence + "\n" : "") + reading.Sample.Source + " · " + reading.Status + " · " + reading.Sample.Detail;
            }
            var selected = selectedReadings.FirstOrDefault(r => r.Sample.Key == selectedKey);
            chartTitle.Text = MetricName(selectedKey);
            if (selected is not null)
            {
                chart.Unit = selected.Sample.Unit; chart.FixedMaximum = selected.Sample.Unit == "%" ? 100 : null; chart.AccentColor = MetricColor(selected.Sample.Key);
                chart.SetTimeline(vm.Engine.Timeline(selected.Sample.Key, selected.Sample.DeviceId), clock);
                if (selected.Sample.Key == "memory.availablePercent") chart.Points = chart.Points.Select(point => (point.Time, ActivityValue(selected.Sample.Key, point.Value))).ToArray();
                ScaleChartUnits(chart, selected.Sample.Unit);
                chartState.Text = selected.IsCurrent ? (selected.Quality == ReadingQuality.Partial ? "Partial" : "Live") + " · " + selected.Age.TotalSeconds.ToString("0") + "s ago" : selected.Status + " · " + selected.Age.TotalSeconds.ToString("0") + "s ago";
            }
            else { chart.Points = Array.Empty<(DateTimeOffset, double?)>(); chartState.Text = "Selected device or reading is unavailable"; }
            chart.InvalidateVisual();
            sourceText.Text = (openedHere ? (focusedFinding ?? activityFinding)!.Evidence + "\n" : "") + (selectedKey == "memory.availablePercent" ? MemoryUtilizationEvidence + "\n" : "") + (selected is null ? "No source available." : selected.Sample.Source + "\n" + selected.Sample.DeviceId + (string.IsNullOrWhiteSpace(selected.Sample.Detail) ? "" : "\n" + selected.Sample.Detail));
            if (evidence.IsExpanded)
            {
                var rows = selectedReadings.Select(r => new ActivityReadingDetail(MetricName(r.Sample.Key), ReadingValue(r), r.Quality + " · " + r.Age.TotalSeconds.ToString("0") + "s")).ToList();
                if (selectedReadings.FirstOrDefault(r => r.Sample.Key == "memory.availablePercent") is { } available)
                    rows.Add(new("Available (%)", available.IsCurrent ? available.DisplayValue : "—", available.Quality + " · " + available.Age.TotalSeconds.ToString("0") + "s"));
                detailsTable.ItemsSource = rows;
            }
            bool showApps = activityCategory is "CPU" or "Memory" && ActualWidth >= 900;
            appCard.Visibility = showApps ? Visibility.Visible : Visibility.Collapsed; lower.ColumnDefinitions[0].Width = new GridLength(3, GridUnitType.Star); lower.ColumnDefinitions[1].Width = new GridLength(showApps ? 2 : 0, GridUnitType.Star);
            if (showApps)
            {
                var groups = vm.Engine.Processes.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Select(g => new { Name = g.Key, Cpu = g.Sum(p => p.CpuPercent ?? 0), HasCpu = g.Any(p => p.CpuPercent.HasValue), Memory = g.Sum(p => p.WorkingSetBytes) }).OrderByDescending(g => activityCategory == "Memory" ? g.Memory : g.Cpu).Take(5).ToArray();
                var next = vm.Engine.ProcessesCurrent + string.Join("|", groups.Select(g => g.Name + g.HasCpu + g.Cpu.ToString("0.0") + g.Memory));
                appsState.Text = groups.Length == 0 ? "No current process snapshot" : vm.Engine.ProcessesCurrent ? activityCategory == "Memory" ? "Working set · shared pages included" : "Measured CPU" : "Earlier snapshot · values unavailable";
                if (next != appsSignature)
                {
                    appsSignature = next; apps.Children.Clear();
                    foreach (var app in groups)
                    {
                        var row = new DockPanel(); var value = Text(!vm.Engine.ProcessesCurrent ? "—" : activityCategory == "Memory" ? Bytes(app.Memory) : app.HasCpu ? app.Cpu.ToString("0.0") + "%" : "—", 12, true); value.Foreground = new SolidColorBrush(MetricColor(activityCategory.ToLowerInvariant())); DockPanel.SetDock(value, Dock.Right); row.Children.Add(value);
                        var label = Text(app.Name, 12); label.TextWrapping = TextWrapping.NoWrap; label.TextTrimming = TextTrimming.CharacterEllipsis; row.Children.Add(label);
                        var inspect = Button(app.Name + " process details", () => ShowProcessDetails(app.Name)); inspect.Content = row; inspect.Background = Brushes.Transparent; inspect.BorderThickness = new Thickness(0); inspect.Padding = new Thickness(0, 4, 0, 4); inspect.Margin = new Thickness(0); inspect.HorizontalContentAlignment = HorizontalAlignment.Stretch; apps.Children.Add(inspect);
                    }
                }
            }
            investigate.Content = vm.Investigating ? "Stop investigation" : "Investigate · 2 min";
            investigationText.Text = vm.InvestigationStatus; investigationText.Visibility = string.IsNullOrWhiteSpace(vm.InvestigationStatus) ? Visibility.Collapsed : Visibility.Visible;
            categories.Columns = ActualWidth >= 900 ? 5 : ActualWidth >= 720 ? 3 : 2;
            Grid.SetRow(toolbar, ActualWidth >= 900 ? 0 : 1); Grid.SetColumn(toolbar, ActualWidth >= 900 ? 1 : 0); Grid.SetColumnSpan(toolbar, ActualWidth >= 900 ? 1 : 2); toolbar.HorizontalAlignment = ActualWidth >= 900 ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        };
        evidence.Expanded += (_, _) => RefreshVisible();
        return page;
    }

    private StackPanel ProcessesPage()
    {
        var page = Page("Processes"); page.Children.Add(CompactButton("← Activity", () => Navigate("Activity")));
        page.Children.Add(Text("Search by name or PID", 12, false, true)); var filter = Input("Filter processes"); page.Children.Add(filter);
        var status = Text("", 12, false, true); page.Children.Add(status);
        var grid = Table(("Process", "Name", 240), ("PID", "Pid", 75), ("CPU %", "Cpu", 100), ("Memory", "Memory", 130));
        grid.Columns[2].SortMemberPath = "CpuValue"; grid.Columns[3].SortMemberPath = "MemoryBytes"; grid.Height = 400; page.Children.Add(grid);
        var inspect = CompactButton("Inspect selected", () => { if (grid.SelectedItem is ProcessRow row) ShowProcessDetails(row.Name); }); inspect.IsEnabled = false;
        grid.SelectionChanged += (_, _) => inspect.IsEnabled = grid.SelectedItem is ProcessRow; page.Children.Add(inspect);
        ProcessReading[]? previousSnapshot = null; bool previousCurrent = false; string previousFilter = "", previousUnits = "";
        repaint = () =>
        {
            bool current = vm.Engine.ProcessesCurrent; var snapshot = vm.Engine.Processes.ToArray();
            status.Text = snapshot.Length == 0 ? "No current process snapshot" : current ? "Current · ~20s refresh" : "Earlier snapshot · values unavailable";
            if (previousSnapshot is not null && previousCurrent == current && previousFilter == filter.Text && previousUnits == vm.Preferences.SizeUnits && previousSnapshot.SequenceEqual(snapshot)) return;
            previousSnapshot = snapshot; previousCurrent = current; previousFilter = filter.Text; previousUnits = vm.Preferences.SizeUnits;
            var sorts = grid.Items.SortDescriptions.ToArray(); var selected = grid.SelectedItem as ProcessRow;
            var scroll = VisualDescendants<ScrollViewer>(grid).FirstOrDefault(); double offset = scroll?.VerticalOffset ?? 0;
            grid.ItemsSource = snapshot.Where(p => p.Name.Contains(filter.Text, StringComparison.OrdinalIgnoreCase) || p.Pid.ToString().Contains(filter.Text)).OrderByDescending(p => p.CpuPercent ?? 0).Select(p => new ProcessRow(p.Name, p.Pid, p.StartTimeTicks, current ? p.CpuPercent : null, p.WorkingSetBytes, current ? p.CpuPercent?.ToString("0.0") ?? "Unknown" : "—", current ? Bytes(p.WorkingSetBytes) : "—")).ToArray();
            foreach (var sort in sorts) grid.Items.SortDescriptions.Add(sort);
            grid.SelectedItem = selected is null ? null : grid.Items.Cast<ProcessRow>().FirstOrDefault(p => p.Pid == selected.Pid && p.StartTimeTicks == selected.StartTimeTicks);
            if (scroll is not null) scroll.ScrollToVerticalOffset(offset);
        };
        filter.TextChanged += (_, _) => RefreshVisible();
        return page;
    }
    private sealed record ProcessRow(string Name, int Pid, long StartTimeTicks, double? CpuValue, long MemoryBytes, string Cpu, string Memory);

    private void OpenFinding(Finding finding)
    {
        if (finding.Destination == "Updates") { Navigate("Updates"); return; }
        if (FindingActivityTarget(finding) is { } target)
        {
            activityCategory = target.Category; activityDevices[target.Category] = target.Device; pinnedActivityDevices.Add(target.Category);
            activityMetrics[target.Category] = target.Metric; activityFinding = finding; Navigate("Activity"); return;
        }
        if (finding.Destination.Contains("Device", StringComparison.OrdinalIgnoreCase)) { Navigate("Devices"); return; }
        activityFinding = null; Navigate("Activity");
    }
    private static (string Category, string Device, string Metric)? FindingActivityTarget(Finding finding)
    {
        foreach (var target in new[] { (Prefix: "cpu:", Category: "CPU", Metric: "cpu.utilization"), (Prefix: "memory:", Category: "Memory", Metric: "memory.availablePercent"), (Prefix: "disk:", Category: "Disk", Metric: "disk.active") })
            if (finding.Id.StartsWith(target.Prefix, StringComparison.Ordinal) && finding.Id.Length > target.Prefix.Length)
                return (target.Category, finding.Id[target.Prefix.Length..], target.Metric);
        if (finding.Id.StartsWith("critical:", StringComparison.Ordinal))
        {
            int last = finding.Id.LastIndexOf(':');
            if (last > "critical:".Length && finding.Id[(last + 1)..] is "thermal.critical" or "gpu.throttled")
                return ("GPU", finding.Id["critical:".Length..last], "gpu.temperature");
        }
        return null;
    }

    private void ScaleChartUnits(TrendChart chart, string unit)
    {
        if (unit is not ("bytes" or "B/s")) return;
        bool decimalUnits = vm.Preferences.SizeUnits == "Decimal"; double step = decimalUnits ? 1000 : 1024;
        string[] labels = decimalUnits ? new[] { "B", "KB", "MB", "GB", "TB" } : new[] { "B", "KiB", "MiB", "GiB", "TiB" };
        double peak = chart.Points.Where(p => p.Value.HasValue).Select(p => p.Value!.Value).DefaultIfEmpty(0).Max();
        double divisor = 1; int index = 0; while (peak / divisor >= step && index < labels.Length - 1) { divisor *= step; index++; }
        chart.Unit = labels[index] + (unit == "B/s" ? "/s" : "");
        chart.Points = chart.Points.Select(p => (p.Time, p.Value / divisor)).ToArray();
    }
    private sealed record ActivityReadingDetail(string Label, string Value, string State);
}
