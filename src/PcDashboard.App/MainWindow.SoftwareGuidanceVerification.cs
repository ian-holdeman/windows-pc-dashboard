using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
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
    private async Task RunSoftwareGuidanceVerificationAsync(string output, Action<string, bool, string> assert)
    {
        var previousChoices = updateChoices; var previousView = updateView; var previousSearch = updateSearch; var previousState = updateState;
        var launched = new List<ProcessStartInfo>(); verificationSoftwareLaunch = launched.Add;
        Button Named(DependencyObject owner, string name) => VisualDescendants<Button>(owner).Single(b => AutomationProperties.GetName(b) == name);
        void Click(DependencyObject owner, string name) => Named(owner, name).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        void Inspect(string title, Action open, Action<Window> inspect)
        {
            bool observed = false;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => {
                var dialog = Application.Current.Windows.OfType<Window>().LastOrDefault(w => w != this && w.Title == title);
                if (dialog == null) return;
                observed = true;
                try { dialog.UpdateLayout(); inspect(dialog); }
                catch (Exception error) { assert(title + " guidance inspection", false, error.Message); }
                finally { dialog.Close(); }
            }));
            open(); assert(title + " guidance opens without a metadata request", observed, "The actual modal is opened and closed with fake external navigation; no network/installer action occurs.");
        }
        try
        {
            var manual = new UpdateCandidate("OBSProject.OBSStudio", "Fixture OBS Studio", "32.0.0", "33.0.1", "WinGet / winget", "x64", clock.UtcNow, false, true);
            var ready = manual with { Id = "Fixture.Editor", Name = "Fixture editor" };
            updateChoices = [new() { Candidate = manual, InstallerReview = new(manual, false, "Use the vendor workflow for this installer.", "nullsoft", "Unknown", "Unknown", "x64", "machine", "OBS Project", "No direct installer selected.") },
                new() { Candidate = ready, InstallerReview = new(ready, true, "Exact fixture metadata reviewed.", "msi", "https://fixture.invalid/not-downloaded.msi", "fixture", "x64", "machine", "Fixture", "Fixture only.") },
                new() { Candidate = ready with { Id = "Fixture.Unreviewed", Name = "Unreviewed fixture" } }];
            updateView = "Available"; updateSearch = ""; updateState = "Demo data · manual options fixture";
            App.ApplyTheme("Dark"); Navigate("Updates"); await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            var table = VisualDescendants<DataGrid>(content).Single();
            assert("update list separates reviewed actions from unknown support", table.Columns.Any(c => c.Header?.ToString() == "Action")
                && updateChoices.Select(c => c.Action).SequenceEqual(new[] { "Manual steps", "Review", "Not reviewed" }), "Support is derived from explicit review only; known available updates remain visible without bulk metadata fetching.");
            table.SelectedItem = updateChoices[0];
            var beforeCandidates = updateChoices.Select(x => x.Candidate).ToArray();
            Inspect("Update options", () => Click(content, "Details & options"), dialog => {
                Click(dialog, "Open vendor guide in browser ↗"); Click(dialog, "Open package source in browser ↗");
                dialog.UpdateLayout();
                assert("manual update browser routes are explicit and validated", launched.Count == 2 && launched[0].FileName == "https://obsproject.com/kb/windows-installation"
                    && launched[1].FileName.EndsWith("/o/OBSProject/OBSStudio/33.0.1") && launched.All(x => x.UseShellExecute && x.Arguments.Length == 0), "Actual buttons call a fixture sink with page destinations only; no payload or registry command can run.");
                var bitmap = new RenderTargetBitmap((int)Math.Ceiling(dialog.ActualWidth), (int)Math.Ceiling(dialog.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(dialog); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); using var image = File.Create(Path.Combine(output, "40-update-options-dark.png")); encoder.Save(image);
            });
            assert("manual guidance leaves update decisions and approvals unchanged", beforeCandidates.SequenceEqual(updateChoices.Select(x => x.Candidate))
                && updateChoices.All(x => !x.Selected) && updateChoices.All(x => !x.Candidate.RestartControlled), "Opening manual options does not approve an update, remove its discovery row or mark a vendor action verified.");
            var unsupported = new InstalledApp("Fixture/unsupported", "Fixture unsupported app", "1.0", "Fixture publisher", "Unknown", "Fixture registry", "cmd.exe /c never-execute-this");
            Inspect("Manage application", () => ShowInstalledApp(unsupported), dialog => {
                assert("unsupported removal has a direct manual route", VisualDescendants<TextBlock>(dialog).Any(x => x.Text == "Manual removal")
                    && !VisualDescendants<Button>(dialog).Any(x => AutomationProperties.GetName(x) == "Review uninstall…"), "Unsupported registration is clearly manual; no uninstall command is offered for execution.");
                Click(dialog, "Windows Installed Apps ↗");
                assert("manual removal opens only Windows Installed Apps", launched.Last().FileName == ManualSoftwareGuidance.InstalledApps && launched.Last().Arguments.Length == 0,
                    "The fake launch records the exact Settings page, never the registry command; no host app is removed.");
            });
        }
        finally
        {
            verificationSoftwareLaunch = null; updateChoices = previousChoices; updateView = previousView; updateSearch = previousSearch; updateState = previousState;
            App.ApplyTheme(vm.Preferences.Theme); Navigate("Updates");
        }
    }
}
