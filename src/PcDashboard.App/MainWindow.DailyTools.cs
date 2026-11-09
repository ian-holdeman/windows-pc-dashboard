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
using System.Windows.Data;
using System.Windows.Media;
using PcDashboard.Core;
using PcDashboard.Infrastructure;

namespace PcDashboard.App;

public sealed partial class MainWindow
{
    private WindowsUpdateProvider? updateProvider;
    private CancellationTokenSource? updateCancellation;
    private List<UpdateChoice> updateChoices = new();
    private List<FileChoice> fileChoices = new();
    private string updateState = "Check for available application updates.";
    private Action<string, string, string>? verificationBeforeRecordAction;
    private string updateView = "Available", updateSearch = "";
    private bool maintenanceBusy;
    private StartupManager? startupManager;
    private IReadOnlyList<DriverInfo>? drivers;
    private HardwareEventReport? eventReport;
    private string driverStatus = "Read installed driver versions.";
    private string eventStatus = "Read hardware events from the last seven days.";
    private bool driversBusy, eventsBusy;
    private long? updateAcquiredAt;
    private bool updateCheckFailed;
    private IWindowsPackageUpdateBackend? verificationPackageBackend;
    private readonly WindowsDriverInventoryProvider driverProvider = new();
    private readonly WindowsEventSummaryProvider eventsProvider = new();
    private WindowsDriveReliabilityProvider? driveProvider;
    private DriveReliabilityReport? driveReport;
    private bool driveBusy;
    private readonly WindowsStartupAuxiliaryProvider startupAuxiliary = new();
    private StartupAuxiliaryReport? startupAuxiliaryReport;
    private bool startupAuxiliaryBusy;
    private string startupAuxiliaryStatus = "Read services and scheduled tasks.";
    private sealed class UpdateChoice
    {
        public required UpdateCandidate Candidate { get; init; }
        public bool Selected { get; set; }
        public string Name => Candidate.Name;
        public string Installed => Candidate.InstalledVersion;
        public string Available => Candidate.AvailableVersion;
        public string Source => Candidate.Source;
        public string Decision { get; set; } = "Available";
        public PackageUpdateReview? InstallerReview { get; set; }
        public string Action => InstallerReview is null ? "Not reviewed" : InstallerReview.Eligible ? "Review" : "Manual steps";
    }
    private sealed class FileChoice
    {
        public required CleanupCandidate Candidate { get; init; }
        public bool Selected { get; set; }
        public string Path => Candidate.Path;
        public string SizeUnits { get; set; } = "Binary";
        public string Size => FormatBytes(Candidate.Bytes, SizeUnits);
        public string Category => Candidate.Category;
        public string Reason => Candidate.Reason;
    }
    private StackPanel DailyUpdatesPage()
    {
        var page = Page("Updates");
        var controls = new WrapPanel(); var check = CompactButton("Check updates", async () => await CheckUpdatesAsync()); check.IsEnabled = updateCancellation is null;
        controls.Children.Add(check); if (updateCancellation is not null) controls.Children.Add(CompactButton("Cancel", () => updateCancellation?.Cancel())); controls.Children.Add(CompactButton("Windows Update ↗", () => OpenSettings("ms-settings:windowsupdate"))); controls.Children.Add(CompactButton("Drivers", () => Navigate("Drivers"))); page.Children.Add(controls);
        page.Children.Add(Text(updateState, 12, false, true));
        if (updateCancellation is not null)
        {
            var checking = new ProgressBar { Height = 5, IsIndeterminate = true, Margin = new Thickness(0, 4, 0, 8) };
            checking.SetResourceReference(Control.ForegroundProperty, "AccentBrush"); checking.SetResourceReference(Control.BackgroundProperty, "BorderBrush");
            AutomationProperties.SetName(checking, "Update check in progress"); page.Children.Add(checking);
        }
        var table = SelectionTable(("Application", "Name", 210), ("Installed", "Installed", 100), ("Available", "Available", 100), ("Decision", "Decision", 100), ("Action", "Action", 105));
        foreach (var choice in updateChoices) choice.Decision = vm.Preferences.HeldUpdates.Contains(choice.Candidate.Id, StringComparer.OrdinalIgnoreCase) ? "On hold" : vm.Preferences.SkippedVersions.TryGetValue(choice.Candidate.Id, out var skipped) && skipped == choice.Available ? "Version skipped" : choice.Candidate.MajorChange ? "Major update" : "Available";
        if (updateChoices.Count > 0)
        {
            var views = new WrapPanel { Margin = new Thickness(0, 8, 0, 4) };
            foreach (string view in new[] { "Available", "Held", "Skipped" })
            {
                int count = updateChoices.Count(c => UpdateViewOf(c) == view);
                var option = CompactButton(view + " · " + count, () => { table.CommitEdit(); foreach (var choice in updateChoices) choice.Selected = false; updateView = view; Navigate("Updates"); });
                AutomationProperties.SetName(option, view + " updates");
                if (updateView == view) option.SetResourceReference(BackgroundProperty, "SelectionBrush");
                views.Children.Add(option);
            }
            page.Children.Add(views);
            page.Children.Add(Text("Search updates", 12, false, true)); var search = Input("Search available, held or skipped updates"); search.Text = updateSearch; page.Children.Add(search);
            var empty = Text("", 12, false, true);
            void Filter()
            {
                var visible = updateChoices.Where(c => UpdateViewOf(c) == updateView && (c.Name + " " + c.Candidate.Id).Contains(updateSearch, StringComparison.OrdinalIgnoreCase)).ToArray();
                table.ItemsSource = visible; table.Height = Math.Clamp(56 + visible.Length * 36, 96, 300); table.Visibility = visible.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                empty.Text = visible.Length == 0 ? string.IsNullOrWhiteSpace(updateSearch) ? "No " + updateView.ToLowerInvariant() + " updates." : "No matching updates." : "";
                empty.Visibility = visible.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            search.TextChanged += (_, _) => { table.CommitEdit(); foreach (var choice in updateChoices) choice.Selected = false; updateSearch = search.Text; Filter(); };
            Filter(); page.Children.Add(table); page.Children.Add(empty);
        }
        var decisions = new WrapPanel();
        var reviewSelected = Button("Review selected", () => { table.CommitEdit(); ShowUpdatePlan(); }); decisions.Children.Add(reviewSelected);
        var detailsSelected = Button("Details & options", () => {
            table.CommitEdit();
            var checkedChoices = updateChoices.Where(c => c.Selected).Take(2).ToArray();
            var choice = checkedChoices.Length == 1 ? checkedChoices[0] : table.SelectedItem as UpdateChoice;
            if (choice is null) { MessageBox.Show(this, "Select one update to view its options.", "Update options"); return; }
            ShowUpdateOptions(choice);
        }); decisions.Children.Add(detailsSelected);
        var holdSelected = Button("Hold selected", () => ChangeUpdateDecision("hold", table)); decisions.Children.Add(holdSelected);
        var skipSelected = Button("Skip this version", () => ChangeUpdateDecision("skip", table)); decisions.Children.Add(skipSelected);
        var clearSelected = Button("Clear decisions", () => ChangeUpdateDecision("clear", table)); decisions.Children.Add(clearSelected);
        void RefreshSelectionActions()
        {
            bool selected = updateChoices.Any(c => c.Selected), available = updateCancellation is null;
            reviewSelected.IsEnabled = holdSelected.IsEnabled = skipSelected.IsEnabled = clearSelected.IsEnabled = selected && available;
            detailsSelected.IsEnabled = available && (selected || table.SelectedItem is UpdateChoice);
        }
        table.SelectionChanged += (_, _) => RefreshSelectionActions();
        table.AddHandler(System.Windows.Controls.Primitives.ToggleButton.CheckedEvent, new RoutedEventHandler((_, _) => Dispatcher.BeginInvoke(new Action(RefreshSelectionActions))));
        table.AddHandler(System.Windows.Controls.Primitives.ToggleButton.UncheckedEvent, new RoutedEventHandler((_, _) => Dispatcher.BeginInvoke(new Action(RefreshSelectionActions))));
        RefreshSelectionActions();
        if (updateChoices.Count > 0) page.Children.Add(decisions);
        page.Children.Add(new Expander { Header = "Windows status", Margin = new Thickness(0, 18, 0, 0), Content = Section("Windows", vm.Inventory?.UpdateStatus ?? "Not checked", vm.Inventory?.RestartStatus ?? "Restart status unknown", "Support / ESU: unverified") });
        return page;
    }
    private static string UpdateViewOf(UpdateChoice choice) => choice.Decision == "On hold" ? "Held" : choice.Decision == "Version skipped" ? "Skipped" : "Available";
    private async Task CheckUpdatesAsync()
    {
        if (updateCancellation is not null) return;
        foreach (var choice in updateChoices) { choice.Selected = false; choice.InstallerReview = null; }
        updateCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token); updateState = "Checking updates…"; Navigate("Updates");
        try
        {
            long started = clock.Timestamp;
            updateProvider ??= new WindowsUpdateProvider();
            var result = await updateProvider.CheckAsync(updateCancellation.Token);
            updateAcquiredAt = started; updateCheckFailed = false;
            updateChoices = result.Select(c => new UpdateChoice { Candidate = c }).ToList();
            updateState = $"{result.Count} available update{(result.Count == 1 ? "" : "s")} · checked {DateTimeOffset.Now:t}";
            Log("Updates", "Available update check completed", $"{result.Count} package updates reported; installed software unchanged.");
        }
        catch (OperationCanceledException) { updateCheckFailed = true; updateState = "Check cancelled. Earlier results, if shown, are not refreshed."; }
        catch (Exception ex) { updateCheckFailed = true; updateState = "Check unavailable: " + ex.Message + " Earlier results, if shown, are not refreshed."; Log("Updates", "Update check unavailable", ex.Message); }
        finally { updateCancellation.Dispose(); updateCancellation = null; if (vm.CurrentPage == "Updates") Navigate("Updates"); }
    }
    private void ChangeUpdateDecision(string decision, DataGrid grid)
    {
        grid.CommitEdit();
        foreach (var choice in updateChoices.Where(c => c.Selected))
        {
            var id = choice.Candidate.Id;
            if (decision == "hold" && !vm.Preferences.HeldUpdates.Contains(id, StringComparer.OrdinalIgnoreCase)) vm.Preferences.HeldUpdates.Add(id);
            if (decision == "skip") vm.Preferences.SkippedVersions[id] = choice.Available;
            if (decision == "clear") { vm.Preferences.HeldUpdates.RemoveAll(x => x.Equals(id, StringComparison.OrdinalIgnoreCase)); vm.Preferences.SkippedVersions.Remove(id); }
        }
        foreach (var choice in updateChoices) choice.Selected = false;
        SavePreferences(); Navigate("Updates");
    }
    private void ShowUpdatePlan() => _ = PrepareUpdateReviewAsync();
    private async Task PrepareUpdateReviewAsync()
    {
        if (updateCancellation is not null) return;
        var selected = updateChoices.Where(c => c.Selected).Select(c => c.Candidate).ToArray();
        if (selected.Length == 0) { MessageBox.Show(this, "Select one or more updates to review.", "Review updates"); return; }
        updateCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token); updateState = "Checking selected installers…"; Navigate("Updates");
        using var manager = new WindowsPackageUpdateManager(dataDirectory, verificationPackageBackend, clock);
        try
        {
            var preparation = await manager.PrepareAsync(selected, vm.Inventory?.Apps ?? Array.Empty<InstalledApp>(), updateCancellation.Token);
            foreach (var review in preparation.Reviews)
            {
                var choice = updateChoices.FirstOrDefault(c => c.Candidate.Id == review.Candidate.Id && c.Candidate.AvailableVersion == review.Candidate.AvailableVersion);
                if (choice != null) choice.InstallerReview = review;
            }
            updateState = preparation.Reviews.Count(r => r.Eligible) + " eligible installers · review ready";
            var body = Page("Review updates");
            body.Children.Add(Text("Save work and close the selected apps. No automatic restart is requested; rollback isn't guaranteed.", 13, false, true));
            var major = new CheckBox { Content = "Allow the listed major-version updates", IsChecked = false, Visibility = preparation.Candidates.Any(c => c.MajorChange) ? Visibility.Visible : Visibility.Collapsed }; body.Children.Add(major);
            var items = new StackPanel(); body.Children.Add(items);
            UpdatePlan plan = UpdatePolicy.Create(preparation.Candidates, selected.Select(c => c.Id), vm.Preferences);
            void RenderPlan()
            {
                plan = UpdatePolicy.Create(preparation.Candidates, selected.Select(c => c.Id), vm.Preferences, major.IsChecked == true ? preparation.Candidates.Where(c => c.MajorChange).Select(c => c.Id) : Array.Empty<string>());
                items.Children.Clear();
                foreach (var item in plan.Items)
                {
                    var review = preparation.Reviews.First(r => r.Candidate.Id == item.Candidate.Id);
                    string reason = !review.Eligible ? string.Join(" ", new[] { review.Reason, item.Reason }.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal)) : item.Reason;
                    var entry = Section(item.Candidate.Name + "  " + item.Candidate.InstalledVersion + " → " + item.Candidate.AvailableVersion, item.Disposition + " · " + reason, item.Candidate.Source + " · " + review.Architecture + " · " + review.Scope);
                    if (review.Eligible && review.InstallerType == "nullsoft") entry.Children.Add(Text("Also updates bundled plugins and Explorer integration.", 12, false, true));
                    if (!review.Eligible)
                    {
                        var help = ManualSoftwareGuidance.ForUpdate(item.Candidate);
                        entry.Children.Add(Text(help.Note, 12, false, true));
                        var routeFeedback = Text("", 12, false, true);
                        entry.Children.Add(SoftwareGuidanceButtons(help, routeFeedback)); entry.Children.Add(routeFeedback);
                    }
                    var consequences = Text(review.Consequences, 12, false, true); consequences.TextWrapping = TextWrapping.Wrap;
                    entry.Children.Add(new Expander { Header = "Installation details", Content = consequences, Margin = new Thickness(0, 4, 0, 8) });
                    var evidence = new Expander { Header = "Source and installer evidence", Margin = new Thickness(0, 8, 0, 0), Content = Section("Exact installer", "Package ID: " + item.Candidate.Id, "Type: " + review.InstallerType, "Publisher: " + review.Publisher, "URL: " + review.InstallerUrl, "SHA-256: " + review.InstallerSha256) }; entry.Children.Add(evidence); items.Children.Add(Card(entry));
                }
            }
            major.Checked += (_, _) => RenderPlan(); major.Unchecked += (_, _) => RenderPlan(); RenderPlan();
            if (!preparation.Reviews.Any(r => r.Eligible)) { ShowReadOnlyDialog("Update plan", body); return; }
            var presentation = new ActionPresentation();
            ShowActionDialog("Update plan", body, "Install eligible reviewed updates", async ct => {
                var approved = plan;
                presentation.Begin(approved.Items.Length, "apps", "Processing reviewed updates", "An installer already started must finish before stopping.");
                RecordAction("Plan", "Update plan approved", $"{approved.Items.Length} reviewed items · fingerprint {approved.Fingerprint}");
                manager.ConfirmApplicationsClosed(approved.Items.Where(i => i.Disposition == PlanDisposition.Ready).Select(i => i.Candidate));
                var outcomes = await UpdatePolicy.ExecuteAsync(approved, approved.Approve(), manager, ct, result => { presentation.Report(result.Outcome, result.TargetId, result.Detail); RecordAction("Update", result.TargetId + " · " + result.Outcome, result.Detail); });
                presentation.Reconcile(outcomes.Select(result => new ActionResult(result.Outcome, result.TargetId, result.Detail)));
                var verified = outcomes.Where(o => o.Outcome == "Verified").Select(o => o.TargetId).ToHashSet(StringComparer.OrdinalIgnoreCase); updateChoices.RemoveAll(c => verified.Contains(c.Candidate.Id));
                updateState = $"{verified.Count} updates verified · check again for current availability.";
                presentation.SetPhase("Refreshing application inventory"); await RefreshInventoryAsync();
                return updateState + (store.IsPersistent ? "\nOutcomes saved in History." : "\nHistory could not be saved; retain these outcomes before closing.");
            }, requireClosedApps: true, closedAppsLabel: "I saved my work and closed the selected apps.", readyToExecute: () => plan.Items.Any(i => i.Disposition == PlanDisposition.Ready), presentation: presentation);
        }
        catch (OperationCanceledException) { updateState = "Installer review cancelled. No new installer started during preparation."; }
        catch (Exception ex) { updateState = "Installer review unavailable: " + ex.Message; Log("Updates", "Installer review unavailable", ex.Message); }
        finally { updateCancellation.Dispose(); updateCancellation = null; if (vm.CurrentPage == "Updates") Navigate("Updates"); }
    }
    private StackPanel DailyStartupPage()
    {
        startupManager ??= new StartupManager(dataDirectory);
        var page = Page("Startup");
        var navigation = new WrapPanel(); navigation.Children.Add(Button("← Activity", () => Navigate("Activity"))); navigation.Children.Add(Button("Services & scheduled tasks", () => Navigate("Services & tasks"))); page.Children.Add(navigation);
        page.Children.Add(Text("Search startup apps", 12, false, true)); var filter = Input("Filter startup entries"); page.Children.Add(filter);
        var entries = Table(("Application", "Name", 220), ("State", "State", 160), ("Scope", "Scope", 150), ("Publisher", "Publisher", 150)); entries.Height = Math.Clamp(56 + (vm.Inventory?.Startup.Count ?? 0) * 36, 96, 300);
        void Filter() => entries.ItemsSource = vm.Inventory?.Startup.Where(x => (x.Name + x.Command).Contains(filter.Text, StringComparison.OrdinalIgnoreCase)).ToList(); filter.TextChanged += (_, _) => Filter(); Filter(); page.Children.Add(entries);
        var entryDetails = Text("Select an entry to inspect its exact command and source.", 12, false, true);
        entries.SelectionChanged += (_, _) => { if (entries.SelectedItem is StartupEntry entry) entryDetails.Text = entry.Command + "\n" + entry.Source + "\n" + entry.Id; };
        page.Children.Add(new Expander { Header = "Entry details", Content = entryDetails, Margin = new Thickness(0, 8, 0, 8) });
        page.Children.Add(CompactButton("Review disabling selected entry", () => {
            if (entries.SelectedItem is not StartupEntry selected) { MessageBox.Show(this, "Select one startup entry first.", "Startup"); return; }
            try { ShowStartupPlan(startupManager.PrepareDisable(selected)); } catch (Exception ex) { MessageBox.Show(this, ex.Message, "Startup review"); }
        }));
        page.Children.Add(Text("Current-user Run entries can be changed. Protected and other entries are read-only.", 12, false, true));
        var backups = startupManager.ReadBackups();
        if (backups.Count > 0)
        {
            page.Children.Add(Text("Saved original settings", 18, true));
            var saved = Table(("Entry", "Entry.Name", 180), ("Current state", "Status", 380), ("Backup time (UTC)", "DisabledUtc", 170)); saved.Height = 180; saved.ItemsSource = backups; page.Children.Add(saved);
            page.Children.Add(Button("Review restoring selected backup", () => { if (saved.SelectedItem is not StartupBackupInfo backup) { MessageBox.Show(this, "Select a saved entry first.", "Startup restore"); return; } try { ShowStartupPlan(startupManager.PrepareRestore(backup.BackupId)); } catch (Exception ex) { MessageBox.Show(this, ex.Message, "Startup restore"); } }));
        }
        if (startupManager.LastReadNotice is { } notice) page.Children.Add(Text(notice, 12));
        return page;
    }
    private void ShowStartupPlan(StartupChangePlan plan)
    {
        var body = Section(plan.Name, plan.Action + " · Current user · " + plan.RegistryView, "Exact registry entry: " + plan.EntryId, "Original command: " + plan.Command, "Value type: " + plan.ValueKind, plan.Consequence, "A newer setting is never overwritten during restoration.");
        var presentation = new ActionPresentation();
        ShowActionDialog("Review startup change", body, plan.Action == StartupChangeAction.Disable ? "Disable this startup entry" : "Restore this startup entry", async ct => {
            presentation.Begin(1, "entry", "Applying the reviewed startup change", "The saved original setting is retained for a reviewed restoration.");
            ct.ThrowIfCancellationRequested(); RecordAction("Plan", "Startup plan approved", plan.Action + " · " + plan.EntryId + " · fingerprint " + plan.Fingerprint);
            var result = await Task.Run(() => startupManager!.Execute(plan, plan.Approve(), ct));
            presentation.Report(result.Status, plan.EntryId, result.Detail); presentation.SetPhase("Refreshing startup inventory");
            Log("Startup", plan.Name + " · " + result.Status, plan.EntryId + " · " + result.Detail);
            await RefreshInventoryAsync(); return result.Status;
        }, presentation: presentation);
    }
    private void ReviewCleanup()
    {
        if (scanReport is null) return;
        var selected = fileChoices.Where(c => c.Selected).ToArray();
        if (selected.Length == 0) { MessageBox.Show(this, "Select the exact files you want to review. Nothing is selected automatically.", "Review cleanup"); return; }
        CleanupReviewPlan plan;
        try { plan = CleanupReviewPlan.Create(scanReport, selected.Select(c => c.Path)); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Review cleanup"); return; }
        var body = Section($"{plan.Items.Count} files · {Bytes(plan.Items.Sum(c => c.Bytes))}", "Move the selected files to Recycle Bin. Space is freed only when they leave the bin.", "Changed or protected files are skipped. No permanent deletion.");
        var table = Table(("Exact path", "Path", 430), ("Bytes", "Bytes", 100), ("Reason", "Reason", 300)); table.Height = 260; table.ItemsSource = plan.Items; body.Children.Add(table);
        var presentation = new ActionPresentation();
        ShowActionDialog("Review selected cleanup", body, "Move reviewed files to Recycle Bin", async cancellation => {
            presentation.Begin(plan.Items.Count, "files", "Moving reviewed files to Recycle Bin", "Recycled files continue to occupy space until the bin is emptied.");
            RecordAction("Plan", "Cleanup plan approved", $"{plan.Items.Count} exact targets · {plan.Items.Sum(i => i.Bytes)} bytes · fingerprint {plan.Fingerprint}");
            var executor = new RecyclingActionExecutor(); var results = await executor.ExecuteAsync(plan, executor.Approve(plan), vm.Preferences.ProtectedPaths.ToArray(), cancellation,
                result => { presentation.Report(result.Status, result.Path, result.Detail); RecordAction("Cleanup", result.Status + " · " + Path.GetFileName(result.Path), result.Path + " · " + result.Detail); });
            presentation.Reconcile(results.Select(result => new ActionResult(result.Status, result.Path, result.Detail)));
            fileChoices.Clear(); scanReport = null;
            return string.Join(" · ", results.GroupBy(r => r.Status).Select(group => $"{group.Count():N0} {group.Key.ToLowerInvariant()}"))
                + (store.IsPersistent ? "\nOutcomes saved in History." : "\nHistory could not be saved; retain these outcomes before closing.");
        }, presentation: presentation);
    }
    private void ShowActionDialog(string title, FrameworkElement body, string confirmLabel, Func<CancellationToken, Task<string>> execute, bool requireClosedApps = false, string closedAppsLabel = "I saved my work and closed this application.", Func<bool>? readyToExecute = null, ActionPresentation? presentation = null)
    {
        var dialog = new Window { Title = title, Owner = this, Width = 800, Height = 650, MinWidth = 560, MinHeight = 420, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        dialog.SourceInitialized += (_, _) => App.ApplyTitleBar(dialog);
        dialog.SetResourceReference(BackgroundProperty, "BackgroundBrush"); dialog.SetResourceReference(ForegroundProperty, "TextBrush");
        var dock = new DockPanel { Margin = new Thickness(22) }; var controls = new StackPanel(); DockPanel.SetDock(controls, Dock.Bottom);
        var acknowledgement = new CheckBox { Content = closedAppsLabel, Visibility = requireClosedApps ? Visibility.Visible : Visibility.Collapsed };
        var acknowledgementText = new FrameworkElementFactory(typeof(TextBlock)); acknowledgementText.SetBinding(TextBlock.TextProperty, new Binding()); acknowledgementText.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        acknowledgement.ContentTemplate = new DataTemplate { VisualTree = acknowledgementText }; AutomationProperties.SetName(acknowledgement, closedAppsLabel); controls.Children.Add(acknowledgement);
        var resultText = Text(maintenancePaused ? MaintenancePausedMessage : "", 13); resultText.TextWrapping = TextWrapping.Wrap; AutomationProperties.SetName(resultText, "Action state");
        var resultScroll = new ScrollViewer { Content = resultText, MaxHeight = 160, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }; controls.Children.Add(resultScroll);
        var buttons = new WrapPanel(); var confirm = new Button { Content = confirmLabel, IsEnabled = !requireClosedApps }; AutomationProperties.SetName(confirm, confirmLabel); var cancel = Button("Cancel", () => dialog.Close()); buttons.Children.Add(confirm); buttons.Children.Add(cancel); controls.Children.Add(buttons); dock.Children.Add(controls);
        var bodyScroll = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }; dock.Children.Add(bodyScroll); dialog.Content = dock;
        presentation ??= new ActionPresentation();
        var phase = Text("Preparing the reviewed plan", 17, true); AutomationProperties.SetName(phase, "Action phase");
        var progressSummary = Text("", 15, true); AutomationProperties.SetName(progressSummary, "Action progress summary");
        var progressBar = new ProgressBar { Minimum = 0, Maximum = 100, Height = 6, Margin = new Thickness(0, 5, 0, 10), IsIndeterminate = true };
        progressBar.SetResourceReference(Control.ForegroundProperty, "AccentBrush"); progressBar.SetResourceReference(Control.BackgroundProperty, "BorderBrush"); AutomationProperties.SetName(progressBar, "Action progress");
        var elapsedText = Text("", 12, false, true); var note = Text("", 12, false, true); var outcomeHost = new StackPanel();
        var latest = Text("", 12, false, true); latest.TextWrapping = TextWrapping.NoWrap; latest.TextTrimming = TextTrimming.CharacterEllipsis; AutomationProperties.SetName(latest, "Latest action outcome");
        var work = new StackPanel(); foreach (var element in new FrameworkElement[] { phase, progressSummary, progressBar, elapsedText, latest, note, outcomeHost }) work.Children.Add(element);
        var elapsed = new Stopwatch();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token); bool running = false, finished = false;
        void RenderProgress()
        {
            var state = presentation.ProgressSnapshot(); int count = state.Count;
            if (running) phase.Text = cancellation.IsCancellationRequested ? "Stopping after the current operation" : state.Phase;
            progressBar.IsIndeterminate = running && state.Total is null;
            if (state.Total is > 0)
            {
                double percent = Math.Floor(100d * Math.Min(count, state.Total.Value) / state.Total.Value);
                progressBar.Value = percent;
                progressSummary.Text = $"{count:N0} / {state.Total:N0} {state.Unit} processed · {percent:0}%";
            }
            else progressSummary.Text = running ? "In progress" : "";
            progressBar.Visibility = running || state.Total is > 0 ? Visibility.Visible : Visibility.Collapsed;
            elapsedText.Text = $"{(int)elapsed.Elapsed.TotalMinutes}:{elapsed.Elapsed.Seconds:00} elapsed";
            latest.Visibility = running && state.Last is not null ? Visibility.Visible : Visibility.Collapsed;
            latest.Text = state.Last is null ? "" : "Last processed · " + state.Last.Status + " · " + state.Last.Target; latest.ToolTip = latest.Text;
            note.Text = state.Note;
            note.Visibility = string.IsNullOrWhiteSpace(state.Note) ? Visibility.Collapsed : Visibility.Visible;
        }
        var progressTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        progressTimer.Tick += (_, _) => RenderProgress();
        void RefreshConfirmation() => confirm.IsEnabled = !maintenancePaused && !running && !finished && (!requireClosedApps || acknowledgement.IsChecked == true) && (readyToExecute?.Invoke() ?? true);
        acknowledgement.Checked += (_, _) => RefreshConfirmation(); acknowledgement.Unchecked += (_, _) => RefreshConfirmation(); body.AddHandler(System.Windows.Controls.Primitives.ToggleButton.CheckedEvent, new RoutedEventHandler((_, _) => RefreshConfirmation())); body.AddHandler(System.Windows.Controls.Primitives.ToggleButton.UncheckedEvent, new RoutedEventHandler((_, _) => RefreshConfirmation())); RefreshConfirmation();
        dialog.Closing += (_, e) => { if (running) { e.Cancel = true; if (!cancellation.IsCancellationRequested) cancellation.Cancel(); cancel.IsEnabled = false; cancel.Content = "Stopping…"; resultText.Text = "Cancellation requested. Completed changes remain recorded."; RenderProgress(); } };
        confirm.Click += async (_, _) => {
            if (maintenancePaused) { resultText.Text = MaintenancePausedMessage; RefreshConfirmation(); return; }
            if (running || finished || requireClosedApps && acknowledgement.IsChecked != true || !(readyToExecute?.Invoke() ?? true)) return;
            if (!store.IsPersistent) { resultText.Text = "Local history is unavailable. Restore access to the app data folder before running maintenance."; return; }
            running = true; maintenanceBusy = true; activeActionCancellation = cancellation; confirm.IsEnabled = false; acknowledgement.IsEnabled = false; acknowledgement.Visibility = Visibility.Collapsed; body.IsEnabled = false; cancel.Content = "Stop remaining work"; resultText.Text = "";
            bodyScroll.Content = null;
            work.Children.Add(new Expander { Header = "Reviewed plan", Content = body, Margin = new Thickness(0, 15, 0, 0) }); bodyScroll.Content = work;
            elapsed.Start(); RenderProgress(); progressTimer.Start(); bool completedNormally = false;
            try { resultText.Text = await execute(cancellation.Token); completedNormally = true; }
            catch (OperationCanceledException) { resultText.Text = "Operation cancelled. Review History for any completed changes."; }
            catch (Exception ex) { resultText.Text = "The operation could not finish. " + ex.Message; Log("Action", "Action failed", ex.GetType().Name + " · " + ex.Message); }
            finally {
                progressTimer.Stop(); elapsed.Stop(); running = false; finished = true; maintenanceBusy = false; activeActionCancellation = null;
                phase.Text = cancellation.IsCancellationRequested ? "Stopped" : completedNormally ? "Finished" : "Could not finish";
                RenderProgress(); outcomeHost.Children.Add(ActionResultGroups(presentation.Snapshot().Results)); cancel.Content = "Close"; cancel.IsEnabled = true;
            }
        };
        try { dialog.ShowDialog(); } finally { progressTimer.Stop(); }
        if (vm.CurrentPage is "Startup" or "Storage & Apps" or "Folder review" or "Recycle Bin") Navigate(vm.CurrentPage);
    }
    private void ShowProcessDetails(string name)
    {
        var processes = vm.Engine.Processes.Where(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        var page = Page(name, "Current snapshot · PID and process start time identify each process.");
        var table = Table(("PID", "Pid", 75), ("CPU %", "Cpu", 85), ("Working set", "Memory", 135), ("Started", "Started", 170)); table.Height = 220;
        table.ItemsSource = processes.Select(p => new { p.Pid, Cpu = vm.Engine.ProcessesCurrent ? p.CpuPercent?.ToString("0.0") ?? "Unknown" : "—", Memory = vm.Engine.ProcessesCurrent ? Bytes(p.WorkingSetBytes) : "—", Started = new DateTime(p.StartTimeTicks, DateTimeKind.Utc).ToLocalTime().ToString("g") }).ToArray(); page.Children.Add(table);
        if (!vm.Engine.ProcessesCurrent) page.Children.Add(Text("Earlier snapshot · current values unavailable", 12, false, true));
        page.Children.Add(Text("Working sets include shared pages.", 12, false, true));
        var actions = new WrapPanel();
        actions.Children.Add(Button("Open executable location", () => {
            try { var saved = processes.First(); using var process = Process.GetProcessById(saved.Pid); if (process.StartTime.ToUniversalTime().Ticks != saved.StartTimeTicks) throw new InvalidOperationException("This process has exited or its ID was reused."); string? path = process.MainModule?.FileName; if (path is null || !File.Exists(path)) throw new IOException("The executable path is not available."); var info = new ProcessStartInfo("explorer.exe") { UseShellExecute = false }; info.ArgumentList.Add("/select,"); info.ArgumentList.Add(path); Process.Start(info); }
            catch (Exception ex) { MessageBox.Show("Could not open the executable location. " + ex.Message, "Process details"); }
        }));
        page.Children.Add(actions); ShowReadOnlyDialog("Process details · " + name, page);
    }
    private void ShowInstalledApp(InstalledApp app)
    {
        var page = Page(app.Name, app.Version + " · " + app.Publisher);
        page.Children.Add(new Expander { Header = "Application details", Content = Section("Identity", app.Id, app.Source, app.Architecture, "Last use: unknown"), Margin = new Thickness(0, 0, 0, 14) });
        var feedback = Text("", 12, false, true); page.Children.Add(feedback);
        var manager = new AppUninstallManager(msiBackend: verificationUninstallBackend, appxBackend: verificationAppxBackend, clock: clock, innoBackend: verificationInnoBackend);
        if (manager.CanPrepare(app, out var reason))
        {
            bool removalVerified = false;
            var review = Button("Review uninstall…", () => { });
            review.Click += async (_, _) => {
                review.IsEnabled = false; feedback.Text = "Checking removal support…";
                try
                {
                    var plan = await manager.PrepareAsync(app, lifetime.Token);
                    if (!page.IsVisible) return;
                    feedback.Text = "";
                    var details = Section(app.Name + " · " + app.Version, plan.Kind, plan.Consequence);
                    details.Children.Add(new Expander { Header = "Exact removal target", Content = Section("Identity", app.Id, plan.CommandPreview, plan.ReviewEvidence), Margin = new Thickness(0, 10, 0, 0) });
                    if (plan.Usage?.MatchingProcesses > 0) details.Children.Add(Text("App is running. Save your work and close it before continuing.", 13, true));
                    var presentation = new ActionPresentation();
                    ShowActionDialog("Review application removal", details, "Uninstall this application", async ct => {
                        presentation.Begin(1, "app", "Removing " + app.Name, "Removal includes Windows verification. A removal already started must finish before stopping.");
                        ct.ThrowIfCancellationRequested(); RecordAction("Plan", "Uninstall plan approved", app.Name + " " + app.Version + " · " + app.Id + " · fingerprint " + plan.Fingerprint);
                        var result = await manager.ExecuteAsync(plan, plan.Approve(), true, ct);
                        presentation.Report(result.Status, app.Name, result.Detail); Log("Uninstall", app.Name + " · " + result.Status, result.Detail);
                        removalVerified = result.Succeeded; if (removalVerified) feedback.Text = "Removal verified. Close this window to return to the refreshed app list.";
                        presentation.SetPhase("Refreshing application inventory"); await RefreshInventoryAsync();
                        return result.Status + (store.IsPersistent ? "" : "\nHistory could not be saved; retain this outcome before closing.");
                    }, requireClosedApps: true, presentation: presentation);
                }
                catch (Exception ex) { feedback.Text = "Removal unavailable: " + ex.Message; }
                finally { review.IsEnabled = !removalVerified; }
            };
            page.Children.Add(review);
        }
        else
        {
            page.Children.Add(Text("Manual removal", 13, true));
            page.Children.Add(new Expander { Header = "Why direct removal is unavailable", Content = Text(reason, 12, false, true), Margin = new Thickness(0, 4, 0, 8) });
        }
        var guidance = ManualSoftwareGuidance.ForUninstall(app);
        page.Children.Add(Text(guidance.Note, 12, false, true));
        page.Children.Add(SoftwareGuidanceButtons(guidance, feedback));
        ShowReadOnlyDialog("Manage application", page);
    }
    private StackPanel DriversPage()
    {
        var page = Page("Drivers"); var controls = new WrapPanel(); controls.Children.Add(Button("← Updates", () => Navigate("Updates")));
        var check = Button("Read driver inventory", async () => { if (driversBusy) return; driversBusy = true; driverStatus = "Reading signed-driver inventory…"; Navigate("Drivers"); try { drivers = await driverProvider.ReadAsync(lifetime.Token); driverStatus = $"{drivers.Count} primary driver entries · checked {DateTimeOffset.Now:g}."; } catch (Exception ex) { driverStatus = "Driver inventory unavailable: " + ex.Message; } finally { driversBusy = false; if (vm.CurrentPage == "Drivers") Navigate("Drivers"); } }); check.IsEnabled = !driversBusy; controls.Children.Add(check); page.Children.Add(controls); page.Children.Add(Text(driverStatus, 13, false, true));
        var table = Table(("Device", "Name", 230), ("Version", "Version", 130), ("Provider", "Provider", 160), ("Signature", "SignatureStatus", 150), ("Class", "DeviceClass", 100)); table.Height = 370; table.ItemsSource = drivers; page.Children.Add(table);
        page.Children.Add(Button("Open official support for selected device ↗", () => { if (table.SelectedItem is not DriverInfo driver) { MessageBox.Show(this, "Select one driver first.", "Driver support"); return; } try { Process.Start(new ProcessStartInfo(driver.OfficialSupportUrl) { UseShellExecute = true }); } catch { MessageBox.Show(this, "The official support route could not open. Use Windows Update.", "Driver support"); } }));
        page.Children.Add(Text("Inventory only · installs are managed by the vendor or Windows Update.", 12, false, true)); return page;
    }
    private StackPanel HardwareEventsPage()
    {
        var page = Page("Hardware events"); var controls = new WrapPanel(); controls.Children.Add(Button("← Devices", () => Navigate("Devices")));
        var read = Button("Read recent events", async () => { if (eventsBusy) return; eventsBusy = true; eventStatus = "Reading selected events from the last seven days…"; Navigate("Hardware events"); try { eventReport = await eventsProvider.ReadAsync(lifetime.Token); eventStatus = eventReport.Coverage; } catch (Exception ex) { eventStatus = "Event coverage unavailable: " + ex.Message; } finally { eventsBusy = false; if (vm.CurrentPage == "Hardware events") Navigate("Hardware events"); } }); read.IsEnabled = !eventsBusy; controls.Children.Add(read); page.Children.Add(controls); page.Children.Add(Text(eventStatus, 13, false, true));
        var table = Table(("Provider", "Provider", 200), ("Event ID", "EventId", 85), ("Count", "Count", 75), ("Last (UTC)", "LastUtc", 190), ("Interpretation", "Interpretation", 340)); table.Height = 350; table.ItemsSource = eventReport?.Events; page.Children.Add(table);
        page.Children.Add(Text("No matching events does not establish hardware health. Windows may omit events, and historical events may not describe current conditions.", 12, false, true)); return page;
    }
    private StackPanel DriveReliabilityPage()
    {
        var page = Page("Drive reliability"); var actions = new WrapPanel(); actions.Children.Add(Button("← Devices", () => Navigate("Devices")));
        var read = Button("Read available drive evidence", async () => { if (driveBusy) return; driveBusy = true; Navigate("Drive reliability"); try { driveProvider ??= new WindowsDriveReliabilityProvider(dataDirectory, clock); driveReport = await driveProvider.ReadAsync(lifetime.Token); Log("Devices", "Drive reliability evidence checked", driveReport.Quality + " · " + driveReport.Status); } catch (Exception ex) { Log("Provider", "Drive evidence unavailable", ex.Message); } finally { driveBusy = false; if (vm.CurrentPage == "Drive reliability") Navigate("Drive reliability"); } }); read.IsEnabled = !driveBusy; actions.Children.Add(read); page.Children.Add(actions);
        if (driveReport is not { } report) { page.Children.Add(Text(driveBusy ? "Querying the Windows storage provider…" : "Not checked. Manual reads are limited to once per hour to avoid unnecessary disk polling.", 13, false, true)); return page; }
        bool stale = clock.Elapsed(report.AcquiredTicks, clock.Timestamp) > TimeSpan.FromHours(1);
        page.Children.Add(Text((stale ? "Stale · " : "") + report.Quality + $" · checked {report.CheckedUtc.ToLocalTime():g}" + (report.FromCache ? " · cached acquisition" : ""), 13, true)); page.Children.Add(Text(report.Status, 13, false, true));
        foreach (var drive in report.Drives) { var info = Section(drive.Name, drive.MediaType + (drive.SizeBytes.HasValue ? " · " + Bytes(drive.SizeBytes.Value) : ""), drive.Quality + " · " + drive.Source, "Stable identity: " + drive.StableId, drive.Comparison); foreach (var raw in drive.RawValues) info.Children.Add(Text(raw.Key + "  ·  " + raw.Value, 13)); page.Children.Add(Card(info)); }
        page.Children.Add(Text("Provider health codes and raw wear/error counters are not a universal health score or lifetime estimate. Device replacement and counter decreases reset comparisons.", 12, false, true)); return page;
    }
    private StackPanel StartupAuxiliaryPage()
    {
        var page = Page("Services & scheduled tasks"); var controls = new WrapPanel(); controls.Children.Add(Button("← Startup", () => Navigate("Startup")));
        var read = Button("Read services and tasks", async () => { if (startupAuxiliaryBusy) return; startupAuxiliaryBusy = true; startupAuxiliaryStatus = "Reading Windows services and Task Scheduler…"; Navigate("Services & tasks"); try { startupAuxiliaryReport = await startupAuxiliary.ReadAsync(lifetime.Token); startupAuxiliaryStatus = startupAuxiliaryReport.Status; } catch (Exception ex) { startupAuxiliaryStatus = "Unavailable: " + ex.Message; } finally { startupAuxiliaryBusy = false; if (vm.CurrentPage == "Services & tasks") Navigate("Services & tasks"); } }); read.IsEnabled = !startupAuxiliaryBusy; controls.Children.Add(read); page.Children.Add(controls); page.Children.Add(Text(startupAuxiliaryStatus, 13, false, true));
        if (startupAuxiliaryReport is { } observed) page.Children.Add(Text($"Checked {observed.CheckedUtc.ToLocalTime():g} · {(observed.Partial ? "Partial coverage" : "Reported scope complete")}", 12, false, true));
        var filter = Input("Filter services and scheduled tasks"); page.Children.Add(filter); var table = Table(("Name", "Name", 220), ("Kind", "Kind", 100), ("State", "State", 180), ("Executable path", "Command", 350), ("Source", "Source", 160)); table.Height = 400; page.Children.Add(table);
        void Filter() => table.ItemsSource = startupAuxiliaryReport?.Services.Concat(startupAuxiliaryReport.Tasks).Where(s => (s.Name + s.Kind).Contains(filter.Text, StringComparison.OrdinalIgnoreCase)).ToArray(); filter.TextChanged += (_, _) => Filter(); Filter();
        page.Children.Add(Text("Arguments and task principals are not collected. Security, service and task settings cannot be changed here.", 12, false, true)); return page;
    }
    private void ShowReadOnlyDialog(string title, FrameworkElement body)
    {
        var dialog = new Window { Title = title, Owner = this, Width = 760, Height = 620, MinWidth = 540, MinHeight = 400, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        dialog.SourceInitialized += (_, _) => App.ApplyTitleBar(dialog);
        dialog.SetResourceReference(BackgroundProperty, "BackgroundBrush"); dialog.SetResourceReference(ForegroundProperty, "TextBrush");
        var dock = new DockPanel { Margin = new Thickness(22) }; var close = Button("Close", () => dialog.Close()); close.HorizontalAlignment = HorizontalAlignment.Right; DockPanel.SetDock(close, Dock.Bottom); dock.Children.Add(close); dock.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }); dialog.Content = dock; dialog.ShowDialog();
    }
    private static DataGrid SelectionTable(params (string Header, string Path, double Width)[] columns)
    {
        var grid = Table(columns); grid.IsReadOnly = false;
        foreach (var column in grid.Columns) column.IsReadOnly = true;
        var factory = new FrameworkElementFactory(typeof(CheckBox)); factory.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, new Binding("Selected") { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged }); factory.SetBinding(AutomationProperties.NameProperty, new Binding(columns[0].Path)); factory.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center); factory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center); factory.SetValue(FrameworkElement.MarginProperty, new Thickness(0));
        var template = new DataTemplate { VisualTree = factory }; grid.Columns.Insert(0, new DataGridTemplateColumn { Header = "Select", CellTemplate = template, CellEditingTemplate = template, Width = 60 });
        return grid;
    }
    private void RecordAction(string category, string summary, string detail)
    {
        if (maintenancePaused && category == "Plan") throw new InvalidOperationException(MaintenancePausedMessage);
        if (!IsStandardProfile) verificationBeforeRecordAction?.Invoke(category, summary, detail);
        store.Append(new(clock.UtcNow, category, summary, detail));
        if (!store.IsPersistent) throw new IOException("History could not be saved. Remaining work was stopped; review the displayed item outcomes.");
    }
}
