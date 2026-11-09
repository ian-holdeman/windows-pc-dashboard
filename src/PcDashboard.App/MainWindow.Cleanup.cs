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
using Microsoft.Win32;
using PcDashboard.Infrastructure;

namespace PcDashboard.App;

public sealed partial class MainWindow
{
    private ManagedCleanupEngine? cleanupEngine;
    private ManagedCleanupScan? cleanupScan;
    private readonly HashSet<string> cleanupSelected = new(StringComparer.Ordinal);
    private List<CleanupFileChoice> cleanupFiles = [];
    private string cleanupGroup = "Windows", cleanupStatus = "Choose categories, then analyze.";
    private IReadOnlyList<string> cleanupLimitations = [];
    private CancellationTokenSource? cleanupCancellation;
    private bool cleanupDiscovering, cleanupDiscoveryAttempted;
    private Action? updateCleanupSummary;
    private CustomCleanupRuleStore? cleanupRuleStore;
    private RecycleBinService recycleBinService = new();
    private List<BinChoice> recycleBins = [];
    private string recycleBinStatus = "Inspect your bins before selecting a volume.";
    private bool recycleBinBusy;
    // Only assigned by the explicitly isolated --verify-ui fixture.
    private IReadOnlyList<CleanupCategory>? verificationCleanupCategories;
    private ICleanupProcessGuard? verificationCleanupGuard;
    private IPermanentCleanupAdapter? verificationCleanupDeletion;

    private sealed class CleanupFileChoice
    {
        public required ManagedCleanupItem Item { get; init; }
        public bool Selected { get; set; } = true;
        public string Path => Item.Path;
        public string Size { get; init; } = "";
        public string Action => Item.Action;
    }
    private sealed class BinChoice
    {
        public required RecycleBinVolume Volume { get; init; }
        public bool Selected { get; set; }
        public string Drive => Volume.RootPath;
        public string Items => Volume.ItemCount?.ToString("N0") ?? "—";
        public string Size { get; init; } = "";
        public string Status => !Volume.Available ? "Unavailable" : Volume.ItemCount == 0 ? "Empty" : "Ready";
    }
    private void OpenCleanup() { storageView = "Cleanup"; Navigate("Storage & Apps"); }
    private void RefreshCleanupPage()
    {
        if (vm.CurrentPage == "Storage & Apps" && storageView == "Cleanup") Navigate("Storage & Apps");
    }
    private IEnumerable<CleanupFileChoice> SelectedCleanupFiles() => cleanupFiles.Where(f => f.Selected && cleanupSelected.Contains(f.Item.CategoryId));
    private void BuildCleanupPage(StackPanel page)
    {
        bool busy = cleanupDiscovering || cleanupCancellation is not null;
        var tools = new WrapPanel();
        tools.Children.Add(CompactButton("Folder review", () => Navigate("Folder review")));
        if (cleanupGroup == "Custom") tools.Children.Add(CompactButton("Custom rules", () => Navigate("Custom rules")));
        tools.Children.Add(CompactButton("Recycle Bin", () => { Navigate("Recycle Bin"); if (recycleBins.Count == 0) _ = InspectRecycleBinsAsync(); }));
        var discover = CompactButton("Refresh categories", async () => await DiscoverCleanupAsync()); discover.IsEnabled = !busy; tools.Children.Add(discover); page.Children.Add(tools);
        if (cleanupGroup == "Browsers")
        {
            var profiles = CompactButton("Browser profiles", () => Navigate("Browser profiles")); profiles.IsEnabled = !busy; tools.Children.Add(profiles);
            var cookies = CompactButton("Cookie controls", EditCookieControls); cookies.IsEnabled = !busy; tools.Children.Add(cookies);
        }
        if (cleanupGroup == "Windows") tools.Children.Add(CompactButton("Windows storage ↗", () => OpenSettings("ms-settings:storagesense")));

        var groups = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        var groupButtons = new Dictionary<string, Button>();
        foreach (string group in new[] { "Windows", "Browsers", "Applications", "Custom" })
        {
            var button = CompactButton(group, () => { cleanupGroup = group; RefreshCleanupPage(); });
            AutomationProperties.SetName(button, "Cleanup " + group);
            if (group == cleanupGroup) button.SetResourceReference(BackgroundProperty, "SelectionBrush");
            groups.Children.Add(button); groupButtons[group] = button;
        }
        page.Children.Add(groups);
        var rows = new StackPanel();
        var checks = new Dictionary<string, CheckBox>();
        var categories = cleanupEngine?.Categories.Where(c => c.Group == cleanupGroup).ToArray() ?? [];
        foreach (var category in categories)
        {
            var report = cleanupScan?.Categories.FirstOrDefault(c => c.CategoryId == category.Id);
            var row = new Grid { Margin = new Thickness(0, 1, 0, 1) };
            row.ColumnDefinitions.Add(new ColumnDefinition()); row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
            var label = Text(category.Name, 13); label.TextWrapping = TextWrapping.Wrap;
            var check = new CheckBox { Content = label, IsChecked = cleanupSelected.Contains(category.Id), IsEnabled = !busy,
                VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(8, 8, 4, 8), ToolTip = category.Description + "\n" + category.Consequence };
            AutomationProperties.SetName(check, category.Name); AutomationProperties.SetHelpText(check, category.Description + " " + category.Consequence);
            check.Checked += (_, _) => { cleanupSelected.Add(category.Id); updateCleanupSummary?.Invoke(); };
            check.Unchecked += (_, _) => { cleanupSelected.Remove(category.Id); updateCleanupSummary?.Invoke(); };
            row.Children.Add(check); checks[category.Id] = check;
            var value = CompactButton(CookieCategoryStatus(category.Id) ?? (report is null ? "Details" : Bytes(report.Bytes) + " · " + report.Status), () => ShowCleanupCategory(category));
            value.HorizontalAlignment = HorizontalAlignment.Right; value.VerticalAlignment = VerticalAlignment.Center;
            value.Margin = new Thickness(0, 2, 0, 2); value.FontSize = 11;
            if (report?.Bytes > 0 && !SystemParameters.HighContrast) value.Foreground = new SolidColorBrush(MetricColor("disk"));
            AutomationProperties.SetName(value, "Details for " + category.Name); Grid.SetColumn(value, 1); row.Children.Add(value);
            var border = new Border { Child = row, BorderThickness = new Thickness(0, 0, 0, 1) }; border.SetResourceReference(Border.BorderBrushProperty, "BorderBrush"); rows.Children.Add(border);
        }
        if (categories.Length == 0) rows.Children.Add(Text(busy ? "Finding cleanup categories…" : cleanupGroup == "Custom" ? "Add a custom rule to scan your own folders." : "No supported locations found in this group.", 13, false, true));
        var checklist = new ScrollViewer { Content = rows, Height = Math.Clamp(categories.Length * 48, 110, 220), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        AutomationProperties.SetName(checklist, "Cleanup category checklist");
        var card = Card(checklist); card.Padding = new Thickness(10, 4, 10, 4); page.Children.Add(card);

        var selection = new WrapPanel();
        var caches = CompactButton("Caches & temp", () => {
            cleanupSelected.Clear(); foreach (var category in cleanupEngine?.Categories ?? []) if (category.Kind is CleanupCategoryKind.Cache or CleanupCategoryKind.TemporaryFiles) cleanupSelected.Add(category.Id);
            foreach (var pair in checks) pair.Value.IsChecked = cleanupSelected.Contains(pair.Key); updateCleanupSummary?.Invoke();
        }); caches.IsEnabled = !busy && cleanupEngine is not null; selection.Children.Add(caches);
        var clear = CompactButton("Clear selection", () => { cleanupSelected.Clear(); foreach (var check in checks.Values) check.IsChecked = false; updateCleanupSummary?.Invoke(); }); clear.IsEnabled = !busy; selection.Children.Add(clear); page.Children.Add(selection);

        var summary = Text("", 15, true); page.Children.Add(summary);
        if (!SystemParameters.HighContrast) summary.Foreground = new SolidColorBrush(MetricColor("disk"));
        var state = Text(cleanupStatus, 12, false, true); state.TextWrapping = TextWrapping.Wrap; page.Children.Add(state);
        if (busy)
        {
            var scanning = new ProgressBar { Height = 5, IsIndeterminate = true, Margin = new Thickness(0, 4, 0, 6), ToolTip = "Discovering files; the total is not known yet." };
            scanning.SetResourceReference(Control.ForegroundProperty, "AccentBrush"); scanning.SetResourceReference(Control.BackgroundProperty, "BorderBrush");
            AutomationProperties.SetName(scanning, "Cleanup analysis in progress"); page.Children.Add(scanning);
        }
        var actions = new WrapPanel();
        var analyze = CompactButton("Analyze selected", async () => await AnalyzeCleanupAsync()); actions.Children.Add(analyze);
        var review = CompactButton("Review cleanup", ReviewManagedCleanup); actions.Children.Add(review);
        var files = CompactButton("Review files", ShowCleanupFiles); actions.Children.Add(files);
        if (cleanupCancellation is not null) actions.Children.Add(CompactButton("Cancel scan", () => cleanupCancellation?.Cancel()));
        page.Children.Add(actions);
        updateCleanupSummary = () => {
            var selected = SelectedCleanupFiles().ToArray();
            int cookieCount = SelectedCookiePlans().Sum(p => p.Analysis.Plan!.Summary.SelectedCookies);
            summary.Text = cleanupScan is null ? $"{cleanupSelected.Count} categories selected" : selected.Length == 0 && cookieCount > 0 ? CookieCountLabel(cookieCount)
                : $"{Bytes(selected.Sum(f => f.Item.Bytes))} · {selected.Length:N0} files" + (cookieCount > 0 ? " · " + CookieCountLabel(cookieCount) : "");
            int unscanned = cleanupSelected.Count(id => !analyzedCleanupCategories.Contains(id));
            analyze.IsEnabled = !busy && cleanupSelected.Count > 0; review.IsEnabled = !busy && (selected.Length > 0 || cookieCount > 0) && unscanned == 0; files.IsEnabled = !busy && cleanupFiles.Any(f => cleanupSelected.Contains(f.Item.CategoryId));
            state.Text = cleanupScan is not null && unscanned > 0 ? $"{unscanned} selected categories need analysis." : cleanupStatus;
            foreach (var pair in groupButtons)
            {
                int count = cleanupEngine?.Categories.Count(c => c.Group == pair.Key && cleanupSelected.Contains(c.Id)) ?? 0;
                pair.Value.Content = pair.Key + (count == 0 ? "" : " · " + count);
            }
        };
        updateCleanupSummary();
        // Primary actions precede the bounded checklist so they stay reachable in compact windows.
        page.Children.Remove(summary); page.Children.Remove(state); page.Children.Remove(actions);
        var commandRow = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(actions, Dock.Right); commandRow.Children.Add(actions); summary.VerticalAlignment = VerticalAlignment.Center; commandRow.Children.Add(summary);
        page.Children.Insert(3, commandRow); page.Children.Insert(4, state);
        var details = new StackPanel();
        details.Children.Add(Text("File scans read metadata. Cookie analysis reads database records locally without displaying values. Cleanup requires review; custom files go to Recycle Bin. Listed bytes are not guaranteed free-space gains.", 12, false, true));
        if (CookieControlsStore.LastNotice is { } cookieNotice) details.Children.Add(Text(cookieNotice, 12, false, true));
        foreach (string limitation in cleanupLimitations) details.Children.Add(Text(limitation, 12, false, true));
        if (vm.Inventory is { } inventory) details.Children.Add(Text(string.Join(" · ", inventory.Volumes.Select(v => v.Name + " " + Bytes(v.FreeBytes) + " free")), 12, false, true));
        page.Children.Add(new Expander { Header = "Coverage & storage", Content = details, Margin = new Thickness(0, 10, 0, 0) });
        if (!cleanupDiscoveryAttempted && !cleanupDiscovering) Dispatcher.BeginInvoke(async () => await DiscoverCleanupAsync());
    }
    private async Task DiscoverCleanupAsync()
    {
        if (cleanupDiscovering || cleanupCancellation is not null) return;
        cleanupDiscovering = true; cleanupDiscoveryAttempted = true; cleanupStatus = "Finding cleanup categories…"; RefreshCleanupPage();
        try
        {
            var provider = new WindowsCleanupCategoryProvider();
            var discovered = verificationCleanupCategories ?? await provider.ReadAsync(lifetime.Token);
            registeredBrowserReport = await new RegisteredBrowserCleanupProvider(BrowserProfileStore).ReadAsync(lifetime.Token);
            var registered = registeredBrowserReport.Categories.Where(category => !category.Targets.All(target => discovered.Any(known =>
                known.Kind == CleanupCategoryKind.Cache && known.Targets.Any(existing => string.Equals(existing.Path, target.Path, StringComparison.OrdinalIgnoreCase))))).ToArray();
            // The engine reserves 128 of its 512 categories for custom rules. Explicit registrations share the managed-category budget.
            var managed = registered.Concat(discovered.Take(Math.Max(0, 384 - registered.Length))).Select(category => BrowserCookieFiles.IsCookieCategory(category)
                ? category with { Description = "Cookie records matching your creation-time range and saved domain exclusions.",
                    Consequence = "Permanently removes selected cookie records and may sign you out. Kept domains and other records remain. Passwords, bookmarks, history and offline site data are not selected." }
                : category).ToArray();
            cleanupRuleStore ??= new(dataDirectory);
            var rules = cleanupRuleStore.Load();
            var custom = rules.Select(r => new CleanupCategory("custom." + r.Id, "Custom", r.Name,
                r.IncludePattern + " · " + r.MinimumAgeDays + "+ days · " + (r.Recursive ? "Include subfolders" : "This folder only"),
                "Move matched files to Recycle Bin. Disk space is reclaimed after the bin is emptied. Protected and personal-file exclusions still apply.",
                CleanupCategoryKind.CustomFiles, [new(r.Path, r.Recursive, IncludePattern: r.IncludePattern)], TimeSpan.FromDays(r.MinimumAgeDays)));
            var guard = new RegisteredBrowserCleanupGuard(BrowserProfileStore, verificationCleanupGuard ?? new WindowsCleanupProcessGuard());
            cleanupEngine = new ManagedCleanupEngine(managed.Concat(custom), guard, deletionAdapter: verificationCleanupDeletion);
            ConfigureCookieCleanup(cleanupEngine.Categories, guard);
            cleanupLimitations = provider.Limitations
                .Concat(registeredBrowserReport.Profiles.Where(p => !p.Valid).Select(p => p.Profile.Label + ": " + p.Detail))
                .Concat(discovered.Count + registered.Length > 384 ? ["The managed category limit was reached. Some automatically discovered categories were omitted."] : Array.Empty<string>()).ToArray();
            cleanupSelected.Clear(); ClearCleanupAnalysis(); CookieControlsStore.Load();
            cleanupStatus = cleanupRuleStore.LastNotice ?? BrowserProfileStore.LastNotice ?? CookieControlsStore.LastNotice ?? "Choose categories, then analyze.";
        }
        catch (OperationCanceledException) { cleanupStatus = "Discovery cancelled."; }
        catch (Exception ex) { cleanupStatus = "Discovery unavailable: " + ex.Message; }
        finally { cleanupDiscovering = false; RefreshCleanupPage(); }
    }
    private async Task AnalyzeCleanupAsync()
    {
        if (cleanupEngine is null || cleanupCancellation is not null || cleanupDiscovering || cleanupSelected.Count == 0) return;
        var engine = cleanupEngine; var selected = cleanupSelected.ToArray();
        ClearCleanupAnalysis(); cleanupCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        cleanupStatus = "Analyzing selected categories…"; RefreshCleanupPage();
        try
        {
            var progress = new Progress<ManagedCleanupProgress>(p => { cleanupStatus = $"Analyzing · {p.VisitedEntries:N0} entries · {Bytes(p.CandidateBytes)} found"; updateCleanupSummary?.Invoke(); });
            cleanupScan = await engine.ScanAsync(selected.Where(id => !cookieSources.ContainsKey(id)), vm.Preferences.ProtectedPaths.ToArray(), cleanupCancellation.Token, progress);
            foreach (var report in cleanupScan.Categories) analyzedCleanupCategories.Add(report.CategoryId);
            cleanupFiles = cleanupScan.Candidates.Select(item => new CleanupFileChoice { Item = item, Size = Bytes(item.Bytes) }).ToList();
            await AnalyzeSelectedCookiesAsync(selected, cleanupCancellation.Token);
            int blocked = cleanupScan.Categories.Count(c => c.Status == "Blocked") + cookieAnalyses.Count(pair => pair.Value.Any(row => !row.Analysis.Supported));
            cleanupStatus = (cleanupScan.Cancelled ? "Cancelled · partial results" : cleanupScan.LimitReached ? "Preview limit reached · narrow your selection for a complete scan" : "Analysis complete")
                + (blocked > 0 ? $" · {blocked} blocked; open category details" : "") + $" · {cleanupScan.CheckedUtc.ToLocalTime():t}";
            Log("Storage", "Cleanup analysis completed", $"{selected.Length} categories · {cleanupFiles.Count} file candidates · {SelectedCookiePlans().Sum(p => p.Analysis.Plan!.Summary.SelectedCookies)} matching cookies · no changes.");
        }
        catch (OperationCanceledException) { cleanupStatus = "Analysis cancelled."; }
        catch (Exception ex) { cleanupStatus = "Analysis unavailable: " + ex.Message; }
        finally { cleanupCancellation.Dispose(); cleanupCancellation = null; RefreshCleanupPage(); }
    }
    private void ShowCleanupCategory(CleanupCategory category)
    {
        var body = Section(category.Name, category.Description, category.Consequence);
        AddCookieCategoryDetails(body, category);
        var report = cleanupScan?.Categories.FirstOrDefault(c => c.CategoryId == category.Id);
        if (report is not null) body.Children.Add(Text($"{report.Status} · {report.CandidateCount:N0} files · {Bytes(report.Bytes)} · {report.SkippedCount:N0} skipped", 13, true));
        if (report?.Status == "Limit reached") body.Children.Add(CompactButton("Analyze only this category", async () => {
            Window.GetWindow(body)?.Close(); cleanupSelected.Clear(); cleanupSelected.Add(category.Id); await AnalyzeCleanupAsync();
        }));
        var targets = Table(("Exact location", "Path", 590)); targets.Height = 150; targets.ItemsSource = category.Targets; body.Children.Add(targets);
        if (cleanupScan is { } scan)
        {
            var issues = Table(("Skipped location", "Path", 340), ("Reason", "Reason", 350)); issues.Height = 180; issues.ItemsSource = scan.Issues.Where(i => i.CategoryId == category.Id); body.Children.Add(issues);
        }
        ShowReadOnlyDialog("Cleanup category", body);
    }
    private void ShowCleanupFiles()
    {
        var body = Section("Review files", "Uncheck files to exclude them from this scan's cleanup.");
        var table = SelectionTable(("Exact path", "Path", 430), ("Size", "Size", 85), ("Action", "Action", 150)); table.Height = 360;
        var databaseIds = cleanupEngine!.Categories.Where(c => c.Kind == CleanupCategoryKind.BrowsingData).Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var allFiles = SelectedCategoryFiles().Where(f => !databaseIds.Contains(f.Item.CategoryId)).ToArray(); var visible = allFiles;
        var search = Input("Filter cleanup files"); search.Visibility = allFiles.Length > 0 ? Visibility.Visible : Visibility.Collapsed; body.Children.Add(search);
        search.TextChanged += (_, _) => { table.CommitEdit(); visible = allFiles.Where(f => f.Path.Contains(search.Text, StringComparison.OrdinalIgnoreCase)).ToArray(); table.ItemsSource = visible; };
        table.ItemsSource = visible;
        table.Visibility = visible.Length > 0 ? Visibility.Visible : Visibility.Collapsed; body.Children.Add(table);
        var buttons = new WrapPanel();
        buttons.Children.Add(CompactButton("Include all listed", () => { table.CommitEdit(); foreach (var item in visible) item.Selected = true; table.Items.Refresh(); }));
        buttons.Children.Add(CompactButton("Exclude all listed", () => { table.CommitEdit(); foreach (var item in visible) item.Selected = false; table.Items.Refresh(); })); buttons.Visibility = visible.Length > 0 ? Visibility.Visible : Visibility.Collapsed; body.Children.Add(buttons);
        var databases = SelectedCategoryFiles().Where(f => databaseIds.Contains(f.Item.CategoryId)).ToArray();
        if (databases.Length > 0)
        {
            body.Children.Add(Text("Browser databases are selected together. Uncheck their category to exclude them.", 12, false, true));
            var databaseTable = Table(("Exact database path", "Path", 480), ("Size", "Size", 100)); databaseTable.Height = 180; databaseTable.ItemsSource = databases; body.Children.Add(databaseTable);
        }
        ShowReadOnlyDialog("Review cleanup files", body); table.CommitEdit(); updateCleanupSummary?.Invoke();
        CleanupFileChoice[] SelectedCategoryFiles() => cleanupFiles.Where(f => cleanupSelected.Contains(f.Item.CategoryId)).ToArray();
    }
    private void ReviewManagedCleanup()
    {
        if (cleanupEngine is null || cleanupScan is null || cleanupCancellation is not null) return;
        if (cleanupSelected.Any(id => !analyzedCleanupCategories.Contains(id))) return;
        var engine = cleanupEngine; var privacy = cookieManager; var chosen = SelectedCleanupFiles().ToArray(); var cookies = SelectedCookiePlans();
        if (chosen.Length == 0 && cookies.Length == 0) return;
        ManagedCleanupPlan? plan = null;
        try { if (chosen.Length > 0) plan = engine.CreatePlan(cleanupScan, chosen.Select(f => f.Item.CategoryId).Distinct(), chosen.Select(f => f.Path)); }
        catch (Exception ex) { cleanupStatus = ex.Message; RefreshCleanupPage(); return; }
        int cookieCount = cookies.Sum(row => row.Analysis.Plan!.Summary.SelectedCookies);
        var body = Section(chosen.Length == 0 ? CookieCountLabel(cookieCount) : $"{chosen.Length:N0} files · {Bytes(plan?.TotalBytes ?? 0)}" + (cookieCount > 0 ? " · " + CookieCountLabel(cookieCount) : ""), "Only the reviewed targets are approved. Changed, locked or protected data is skipped.");
        foreach (var category in plan?.Categories ?? Array.Empty<CleanupCategory>())
        {
            body.Children.Add(Text(category.Name, 14, true)); body.Children.Add(Text(category.Consequence, 12, false, true));
        }
        if (plan is not null)
        {
            var table = Table(("Exact path", "Path", 430), ("Bytes", "Bytes", 85), ("Action", "Action", 150)); table.Height = 220; table.ItemsSource = plan.Items; body.Children.Add(table);
        }
        AddCookiePlanReview(body, cookies);
        var heldCookies = cookieAnalyses.Where(pair => cleanupSelected.Contains(pair.Key)).SelectMany(pair => pair.Value).Where(row => !row.Analysis.Supported).ToArray();
        if (heldCookies.Length > 0) body.Children.Add(new Expander { Header = $"{heldCookies.Length} cookie databases held", Content = Section("Not included", heldCookies.Select(row => row.Source.Label + " · " + row.Analysis.Detail).ToArray()) });
        bool permanent = cookies.Length > 0 || plan?.Items.Any(i => i.Action == "Permanently delete") == true;
        string acknowledgement = permanent ? "I understand the listed permanent deletions cannot be undone." : "I reviewed the exact files to move to Recycle Bin.";
        if (cookies.Length > 0 || plan?.Categories.Any(c => c.RequiresClosedApplications) == true) acknowledgement += " I saved my work and closed the listed apps.";
        var presentation = new ActionPresentation();
        ShowActionDialog("Review cleanup", body, "Clean reviewed items", async ct => {
            string units = cookies.Length == 0 ? "files" : chosen.Length == 0 ? "databases" : "targets";
            presentation.Begin(chosen.Length + cookies.Length, units, cookies.Length > 0 && chosen.Length == 0 ? "Preparing reviewed cookie databases" : "Cleaning reviewed files",
                string.Join(" ", new[] {
                    plan?.Items.Any(item => item.Action != "Permanently delete") == true ? "Recycled files still occupy space." : "",
                    cookies.Length > 0 ? "Cookie removal may not shrink databases." : ""
                }.Where(note => note.Length > 0)));
            RecordAction("Plan", "Category cleanup approved", $"{chosen.Length} files · {plan?.TotalBytes ?? 0} bytes · {cookieCount} cookie records · file plan {plan?.Fingerprint ?? "none"}");
            try
            {
                var approvals = cookies.Select(row => privacy!.Approve(row.Analysis.Plan!)).ToArray();
                bool historyStopped = false;
                IReadOnlyList<ManagedCleanupResult> results = plan is null ? Array.Empty<ManagedCleanupResult>()
                    : await engine.ExecuteAsync(plan, engine.Approve(plan), vm.Preferences.ProtectedPaths.ToArray(), ct,
                        result => {
                            presentation.Report(result.Status, result.Path, result.Detail);
                            try { RecordAction("Cleanup", result.Status + " · " + Path.GetFileName(result.Path), result.Path + " · " + result.Detail); }
                            catch { historyStopped = true; throw; }
                        });
                var displayed = results.Select(result => new ActionResult(result.Status, result.Path, result.Detail)).ToList();
                presentation.Reconcile(displayed);
                var cookieResults = new List<(string Profile, BrowserCookieOutcome Result)>();
                for (int index = 0; index < cookies.Length; index++)
                {
                    var row = cookies[index]; var cookiePlan = row.Analysis.Plan!;
                    presentation.SetPhase("Cleaning cookie database · " + row.Source.Label);
                    var outcome = ct.IsCancellationRequested ? new BrowserCookieOutcome("Cancelled", "No cookie changes started for this database.", 0, cookiePlan.Summary.TotalCookies)
                        : historyStopped || !store.IsPersistent ? new BrowserCookieOutcome("Skipped", "History could not be saved; this database was not changed.", 0, cookiePlan.Summary.TotalCookies)
                        : !CurrentCookieControlsMatch(cookiePlan) ? new BrowserCookieOutcome("Skipped", "Cookie controls changed or became unavailable; analyze again.", 0, cookiePlan.Summary.TotalCookies)
                        : await privacy!.ExecuteAsync(cookiePlan, approvals[index], ct, vm.Preferences.ProtectedPaths.ToArray());
                    cookieResults.Add((row.Source.Label, outcome));
                    string detail = $"{outcome.DeletedCookies:N0} cookies removed · {outcome.PreservedCookies:N0} preserved. {outcome.Detail}";
                    displayed.Add(new(outcome.Status, row.Source.DatabasePath, detail)); presentation.Reconcile(displayed);
                    if (!historyStopped)
                        try { RecordAction("Cleanup", outcome.Status + " · " + row.Source.Label, detail); }
                        catch { historyStopped = true; }
                }
                long removed = results.Sum(r => r.ReclaimedBytesEstimate);
                cleanupStatus = results.Count == 0 ? "" : string.Join(" · ", results.GroupBy(r => r.Status).Select(g => g.Count() + " " + g.Key.ToLowerInvariant())) + " · " + Bytes(removed) + " removed (estimate)";
                if (cookieResults.Count > 0) cleanupStatus += (cleanupStatus.Length == 0 ? "" : " · ") + cookieResults.Sum(r => r.Result.DeletedCookies).ToString("N0") + " cookies removed"
                    + (cookieResults.Any(r => r.Result.Status is not ("Completed" or "NoChange")) ? " · " + string.Join(", ", cookieResults.Where(r => r.Result.Status is not ("Completed" or "NoChange")).Select(r => r.Result.Status.ToLowerInvariant()).Distinct()) : "");
                return cleanupStatus + (historyStopped || !store.IsPersistent ? "\nHistory could not be saved. Remaining actions stopped; retain the displayed outcomes before closing." : "\nOutcomes saved in History.");
            }
            finally { ClearCleanupAnalysis(); }
        }, requireClosedApps: true, closedAppsLabel: acknowledgement, presentation: presentation);
    }
    private StackPanel CustomRulesPage()
    {
        cleanupRuleStore ??= new(dataDirectory); var rules = cleanupRuleStore.Load();
        var page = Page("Custom rules"); page.Children.Add(CompactButton("← Cleanup", OpenCleanup));
        page.Children.Add(Text("Match files by folder, age and filename. Matched files go to Recycle Bin.", 12, false, true));
        var table = Table(("Rule", "Name", 180), ("Folder", "Path", 290), ("Pattern", "IncludePattern", 90), ("Days", "MinimumAgeDays", 55)); table.Height = 280; table.ItemsSource = rules; page.Children.Add(table);
        var actions = new WrapPanel();
        actions.Children.Add(CompactButton("Add rule", () => EditCustomRule(null)));
        actions.Children.Add(CompactButton("Edit rule", () => { if (table.SelectedItem is CustomCleanupRule rule) EditCustomRule(rule); }));
        actions.Children.Add(CompactButton("Remove rule", () => { if (table.SelectedItem is CustomCleanupRule rule) SaveCustomRules(rules.Where(r => r.Id != rule.Id)); }));
        actions.IsEnabled = cleanupCancellation is null && !cleanupDiscovering; page.Children.Add(actions);
        if (cleanupRuleStore.LastNotice is { } notice) page.Children.Add(Text(notice, 12, false, true));
        return page;
    }
    private void SaveCustomRules(IEnumerable<CustomCleanupRule> rules)
    {
        cleanupRuleStore ??= new(dataDirectory); cleanupRuleStore.Save(rules);
        cleanupEngine = null; cleanupDiscoveryAttempted = false; ClearCleanupAnalysis(); cleanupSelected.Clear();
        Navigate("Custom rules");
    }
    private void EditCustomRule(CustomCleanupRule? original)
    {
        var dialog = new Window { Title = original is null ? "Add cleanup rule" : "Edit cleanup rule", Owner = this, Width = 620, Height = 570, MinWidth = 500, MinHeight = 480, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        dialog.SetResourceReference(BackgroundProperty, "BackgroundBrush"); dialog.SetResourceReference(ForegroundProperty, "TextBrush"); dialog.SourceInitialized += (_, _) => App.ApplyTitleBar(dialog);
        var body = new StackPanel { Margin = new Thickness(22) };
        TextBox Field(string label, string value) { body.Children.Add(Text(label, 12, false, true)); var input = Input(label, value); body.Children.Add(input); return input; }
        var name = Field("Rule name", original?.Name ?? ""); var path = Field("Folder", original?.Path ?? "");
        body.Children.Add(CompactButton("Choose folder…", () => { var picker = new OpenFolderDialog { Title = "Choose a custom cleanup folder", Multiselect = false }; if (picker.ShowDialog(dialog) == true) path.Text = picker.FolderName; }));
        var pattern = Field("Filename pattern", original?.IncludePattern ?? "*.tmp"); var age = Field("Minimum age in days", (original?.MinimumAgeDays ?? 7).ToString());
        var recursive = new CheckBox { Content = "Include subfolders", IsChecked = original?.Recursive ?? true, Margin = new Thickness(0, 10, 0, 8) }; body.Children.Add(recursive);
        var error = Text("", 12); body.Children.Add(error);
        var controls = new WrapPanel();
        controls.Children.Add(CompactButton("Save rule", () => {
            try
            {
                if (!int.TryParse(age.Text, out int days)) throw new ArgumentException("Enter a whole number of days.");
                var rule = CustomCleanupRuleStore.Validate(new(original?.Id ?? Guid.NewGuid().ToString("N"), name.Text, path.Text, pattern.Text, days, recursive.IsChecked == true));
                cleanupRuleStore ??= new(dataDirectory); var next = cleanupRuleStore.Load().Where(r => r.Id != rule.Id).Append(rule).ToArray();
                SaveCustomRules(next); dialog.Close();
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { error.Text = ex.Message; }
        }));
        controls.Children.Add(CompactButton("Cancel", () => dialog.Close())); body.Children.Add(controls);
        dialog.Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }; dialog.ShowDialog();
    }
    private StackPanel RecycleBinPage()
    {
        var page = Page("Recycle Bin"); page.Children.Add(CompactButton("← Cleanup", OpenCleanup));
        page.Children.Add(Text(recycleBinStatus, 12, false, true));
        var table = SelectionTable(("Volume", "Drive", 100), ("Items", "Items", 100), ("Size", "Size", 110), ("Status", "Status", 140)); table.Height = 220; table.ItemsSource = recycleBins; table.IsEnabled = !recycleBinBusy; page.Children.Add(table);
        var actions = new WrapPanel();
        var inspect = CompactButton("Inspect bins", async () => await InspectRecycleBinsAsync()); inspect.IsEnabled = !recycleBinBusy; actions.Children.Add(inspect);
        var review = CompactButton("Review emptying", async () => { table.CommitEdit(); await ReviewRecycleBinsAsync(); }); review.IsEnabled = !recycleBinBusy && recycleBins.Any(b => b.Volume.Available && b.Volume.ItemCount > 0); actions.Children.Add(review);
        actions.Children.Add(CompactButton("Open Recycle Bin ↗", OpenWindowsRecycleBin)); page.Children.Add(actions);
        page.Children.Add(Text("Emptying permanently removes your bin's contents on the selected volumes.", 12, false, true));
        var details = new StackPanel(); foreach (var bin in recycleBins) details.Children.Add(Text(bin.Drive + " · " + bin.Volume.Detail, 12, false, true));
        page.Children.Add(new Expander { Header = "Inspection details", Content = details }); return page;
    }
    private async Task InspectRecycleBinsAsync()
    {
        if (recycleBinBusy) return; recycleBinBusy = true; recycleBinStatus = "Inspecting bins…";
        if (vm.CurrentPage == "Recycle Bin") Navigate("Recycle Bin");
        try
        {
            var bins = await recycleBinService.InspectAsync(lifetime.Token); recycleBins = bins.Select(b => new BinChoice { Volume = b, Size = b.Bytes is { } bytes ? Bytes(bytes) : "—" }).ToList();
            recycleBinStatus = $"{bins.Count(b => b.Available)} volumes inspected · {DateTimeOffset.Now:t}";
        }
        catch (Exception ex) { recycleBins.Clear(); recycleBinStatus = "Inspection unavailable: " + ex.Message; }
        finally { recycleBinBusy = false; if (vm.CurrentPage == "Recycle Bin") Navigate("Recycle Bin"); }
    }
    private async Task ReviewRecycleBinsAsync()
    {
        if (recycleBinBusy) return; var selected = recycleBins.Where(b => b.Selected).Select(b => b.Volume).ToArray();
        if (selected.Length == 0) { recycleBinStatus = "Select a nonempty volume first."; Navigate("Recycle Bin"); return; }
        recycleBinBusy = true; recycleBinStatus = "Rechecking selected bins…"; Navigate("Recycle Bin");
        try
        {
            var plan = await recycleBinService.PrepareAsync(selected, lifetime.Token);
            if (vm.CurrentPage != "Recycle Bin" || lifetime.IsCancellationRequested) return;
            var body = Section("Permanently empty selected bins", plan.Consequence);
            var table = Table(("Volume", "RootPath", 110), ("Items", "ItemCount", 110), ("Reported bytes", "Bytes", 150)); table.Height = 200; table.ItemsSource = plan.Volumes; body.Children.Add(table);
            var presentation = new ActionPresentation();
            ShowActionDialog("Review Recycle Bin", body, "Permanently empty reviewed bins", async ct => {
                presentation.Begin(plan.Volumes.Count, "bins", "Emptying reviewed Recycle Bins", "A Windows empty operation already started must finish before stopping.");
                RecordAction("Plan", "Recycle Bin empty approved", string.Join(", ", plan.Volumes.Select(v => v.RootPath)) + " · fingerprint " + plan.Fingerprint);
                try
                {
                    var results = await recycleBinService.ExecuteAsync(plan, plan.Approve(), true, ct,
                        result => { presentation.Report(result.Status, result.RootPath, result.Detail); RecordAction("Cleanup", "Recycle Bin " + result.RootPath + " · " + result.Status, result.Detail); });
                    presentation.Reconcile(results.Select(result => new ActionResult(result.Status, result.RootPath, result.Detail)));
                    recycleBinStatus = string.Join(" · ", results.Select(r => r.RootPath + " " + r.Status));
                    return recycleBinStatus + (store.IsPersistent ? "\nOutcomes saved in History." : "\nHistory could not be saved; retain these outcomes before closing.");
                }
                finally { recycleBins.Clear(); }
            }, requireClosedApps: true, closedAppsLabel: "I understand removal is permanent and may include items arriving during emptying.", presentation: presentation);
        }
        catch (Exception ex) { recycleBinStatus = ex.Message; }
        finally { recycleBinBusy = false; if (vm.CurrentPage == "Recycle Bin") Navigate("Recycle Bin"); }
    }
    private void OpenWindowsRecycleBin()
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", "shell:RecycleBinFolder") { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(this, "Recycle Bin could not open. " + ex.Message, "Recycle Bin"); }
    }
}
