using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
using PcDashboard.Infrastructure;

namespace PcDashboard.App;

public sealed partial class MainWindow
{
    private RegisteredBrowserProfileStore? registeredBrowserStore;
    private RegisteredBrowserCleanupReport? registeredBrowserReport;
    private bool browserProfilesBusy;
    private string? browserProfileNotice;
    private IBrowserProfileIdentityInspector? verificationBrowserIdentity;

    private RegisteredBrowserProfileStore BrowserProfileStore => registeredBrowserStore ??= new(dataDirectory, verificationBrowserIdentity);

    private sealed record BrowserProfileRow(RegisteredBrowserProfile Profile, string Status, string Detail)
    {
        public string Label => Profile.Label;
        public string Browser => Profile.Family.ToString();
        public string Folder => Profile.ProfilePath;
    }

    private StackPanel BrowserProfilesPage()
    {
        var page = Page("Browser profiles");
        page.Children.Add(CompactButton("← Browsers", () => { cleanupGroup = "Browsers"; OpenCleanup(); }));
        var rows = BrowserProfileStore.Load().Select(profile => {
            var status = registeredBrowserReport?.Profiles.FirstOrDefault(x => x.Profile.Id == profile.Id);
            return new BrowserProfileRow(profile, status is null ? "Not checked" : status.Valid ? "Recognized" : "Unavailable", status?.Detail ?? "Check the registered browser and profile before analysis.");
        }).ToArray();
        page.Children.Add(Text("Add profiles outside standard locations. Only supported caches are included.", 12, false, true));
        var table = Table(("Profile", "Label", 220), ("Browser", "Browser", 100), ("Status", "Status", 110));
        table.Height = Math.Clamp(rows.Length * 38 + 45, 120, 250); table.ItemsSource = rows;
        AutomationProperties.SetName(table, "Registered browser profiles"); page.Children.Add(table);
        var detail = Text("", 12, false, true); detail.TextWrapping = TextWrapping.Wrap;
        table.SelectionChanged += (_, _) => detail.Text = table.SelectedItem is BrowserProfileRow row ? row.Folder
            + (row.Profile.FirefoxLocalCachePath is null ? "" : "\nLocal cache: " + row.Profile.FirefoxLocalCachePath) + "\n" + row.Detail : "";
        var actions = new WrapPanel();
        actions.Children.Add(CompactButton("Add profile", EditBrowserProfile));
        var remove = CompactButton("Remove profile", () => {
            if (table.SelectedItem is not BrowserProfileRow row) return;
            try
            {
                bool saved = BrowserProfileStore.Save(BrowserProfileStore.Load().Where(p => p.Id != row.Profile.Id));
                browserProfileNotice = saved ? "Profile removed. Browser files were not changed." : BrowserProfileStore.LastNotice;
                InvalidateBrowserCleanup(); Navigate("Browser profiles");
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { detail.Text = ex.Message; }
        });
        remove.IsEnabled = false; table.SelectionChanged += (_, _) => remove.IsEnabled = table.SelectedItem is BrowserProfileRow;
        actions.Children.Add(remove);
        actions.Children.Add(CompactButton("Check profiles", async () => await CheckBrowserProfilesAsync()));
        actions.IsEnabled = !browserProfilesBusy && !cleanupDiscovering && cleanupCancellation is null; page.Children.Add(actions); page.Children.Add(detail);
        string? notice = BrowserProfileStore.LastNotice ?? browserProfileNotice;
        if (notice is not null) page.Children.Add(Text(notice, 12, false, true));
        var scope = new StackPanel();
        scope.Children.Add(Text("Standard browser profiles appear automatically in Cleanup. Registration adds cache locations only; it does not approve cleanup. Bookmarks, passwords, history, cookies, extensions and session data are excluded from registered-profile categories.", 12, false, true));
        scope.Children.Add(Text("Close all supported browsers before analyzing registered profiles. Browser updates can change the registered executable; remove and register the profile again if its identity changes.", 12, false, true));
        scope.Children.Add(Text("Firefox can use a separate Local Directory, shown in about:profiles. Select it explicitly when adding the profile; only its cache2 folder is included. Replaced local/cache2 directories require registration again.", 12, false, true));
        page.Children.Add(new Expander { Header = "Profile scope", Content = scope, Margin = new Thickness(0, 10, 0, 0) });
        return page;
    }

    private void InvalidateBrowserCleanup()
    {
        registeredBrowserReport = null; cleanupEngine = null; cleanupDiscoveryAttempted = false;
        ClearCleanupAnalysis(); cleanupSelected.Clear();
    }

    private async Task CheckBrowserProfilesAsync()
    {
        if (browserProfilesBusy || cleanupDiscovering || cleanupCancellation is not null) return;
        browserProfilesBusy = true; browserProfileNotice = "Checking profiles…"; Navigate("Browser profiles");
        try
        {
            registeredBrowserReport = await new RegisteredBrowserCleanupProvider(BrowserProfileStore).ReadAsync(lifetime.Token);
            browserProfileNotice = $"{registeredBrowserReport.Profiles.Count(p => p.Valid)} of {registeredBrowserReport.Profiles.Count} profiles recognized · {DateTimeOffset.Now:t}";
        }
        catch (OperationCanceledException) { browserProfileNotice = "Profile check cancelled."; }
        catch (Exception ex) { browserProfileNotice = "Profile check unavailable: " + ex.Message; }
        finally { browserProfilesBusy = false; if (vm.CurrentPage == "Browser profiles") Navigate("Browser profiles"); }
    }

    private void EditBrowserProfile()
    {
        var dialog = new Window { Title = "Add browser profile", Owner = this, Width = 620, Height = 590, MinWidth = 500, MinHeight = 480, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        dialog.SetResourceReference(BackgroundProperty, "BackgroundBrush"); dialog.SetResourceReference(ForegroundProperty, "TextBrush"); dialog.SourceInitialized += (_, _) => App.ApplyTitleBar(dialog);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        dialog.Closed += (_, _) => cancellation.Cancel();
        var body = new StackPanel { Margin = new Thickness(22) };
        TextBox Field(string label) { body.Children.Add(Text(label, 12, false, true)); var input = Input(label); body.Children.Add(input); return input; }
        var label = Field("Profile name");
        body.Children.Add(Text("Browser", 12, false, true));
        var family = new ComboBox { ItemsSource = Enum.GetValues<RegisteredBrowserFamily>(), SelectedIndex = 0, Margin = new Thickness(0, 4, 0, 10) };
        AutomationProperties.SetName(family, "Registered browser family"); body.Children.Add(family);
        var executable = Field("Browser executable");
        body.Children.Add(CompactButton("Choose executable…", () => { var picker = new OpenFileDialog { Title = "Choose the signed browser executable", Filter = "Browser executable (*.exe)|*.exe", CheckFileExists = true }; if (picker.ShowDialog(dialog) == true) executable.Text = picker.FileName; }));
        var profile = Field("Profile folder");
        body.Children.Add(CompactButton("Choose profile…", () => { var picker = new OpenFolderDialog { Title = "Choose one browser profile", Multiselect = false }; if (picker.ShowDialog(dialog) == true) profile.Text = picker.FolderName; }));
        var localPanel = new StackPanel { Visibility = Visibility.Collapsed };
        localPanel.Children.Add(Text("Firefox local folder (optional)", 12, false, true));
        var localCache = Input("Firefox local cache folder"); localPanel.Children.Add(localCache);
        localPanel.Children.Add(CompactButton("Choose local folder…", () => { var picker = new OpenFolderDialog { Title = "Choose Firefox's Local Directory containing cache2", Multiselect = false }; if (picker.ShowDialog(dialog) == true) localCache.Text = picker.FolderName; }));
        body.Children.Add(localPanel);
        var editors = body.Children.OfType<Control>().Concat(localPanel.Children.OfType<Control>()).ToArray();
        var hint = Text("Choose the actual browser .exe and one profile folder containing Preferences.", 12, false, true);
        family.SelectionChanged += (_, _) => {
            bool firefox = family.SelectedItem is RegisteredBrowserFamily.Firefox;
            localPanel.Visibility = firefox ? Visibility.Visible : Visibility.Collapsed;
            hint.Text = firefox ? "Profile folder contains prefs.js. If Firefox uses a separate Local Directory, select that folder from about:profiles; it must contain cache2/entries. Otherwise leave the optional field empty."
                : "Choose the actual browser .exe and one profile folder containing Preferences.";
        };
        hint.TextWrapping = TextWrapping.Wrap; body.Children.Add(hint);
        var error = Text("", 12); error.TextWrapping = TextWrapping.Wrap; body.Children.Add(error);
        var controls = new WrapPanel();
        var save = CompactButton("Verify & save", () => { });
        bool saving = false;
        save.Click += async (_, _) => {
            if (saving) return; saving = true; save.IsEnabled = false;
            foreach (var editor in editors) editor.IsEnabled = false;
            error.Text = "Verifying browser and profile…";
            try
            {
                var selectedFamily = (RegisteredBrowserFamily)family.SelectedItem;
                var request = new BrowserProfileRequest(label.Text, selectedFamily, executable.Text, profile.Text)
                    { FirefoxLocalCachePath = selectedFamily == RegisteredBrowserFamily.Firefox ? localCache.Text : null };
                var validation = await BrowserProfileStore.ValidateAsync(request, cancellation.Token);
                if (!dialog.IsVisible || cancellation.IsCancellationRequested) return;
                if (!validation.Valid || validation.Profile is null) { error.Text = validation.Detail; return; }
                bool saved = BrowserProfileStore.Save(BrowserProfileStore.Load().Append(validation.Profile));
                browserProfileNotice = saved ? "Profile saved. Select its cache in Browsers to analyze." : BrowserProfileStore.LastNotice;
                InvalidateBrowserCleanup(); Navigate("Browser profiles"); dialog.Close();
            }
            catch (OperationCanceledException) { if (dialog.IsVisible) error.Text = "Verification cancelled."; }
            catch (Exception ex) { if (dialog.IsVisible) error.Text = ex.Message; }
            finally { saving = false; save.IsEnabled = true; foreach (var editor in editors) editor.IsEnabled = true; }
        };
        controls.Children.Add(save); controls.Children.Add(CompactButton("Cancel", () => dialog.Close())); body.Children.Add(controls);
        dialog.Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }; dialog.ShowDialog();
    }
}
