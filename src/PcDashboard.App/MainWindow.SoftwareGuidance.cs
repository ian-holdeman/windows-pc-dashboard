using System;
using System.Diagnostics;
using System.Windows.Controls;
using PcDashboard.Infrastructure;

namespace PcDashboard.App;

public sealed partial class MainWindow
{
    // Only the isolated UI fixture supplies this sink; production uses the user's default browser/Settings.
    private Action<ProcessStartInfo>? verificationSoftwareLaunch;

    private WrapPanel SoftwareGuidanceButtons(SoftwareGuidance guidance, TextBlock feedback)
    {
        var buttons = new WrapPanel();
        foreach (var link in guidance.Links)
        {
            var open = CompactButton(link.Label, () => {
                try
                {
                    var start = ManualSoftwareGuidance.CreateStartInfo(link.Uri);
                    if (verificationSoftwareLaunch != null) verificationSoftwareLaunch(start);
                    else { using var process = Process.Start(start); }
                    feedback.Text = link.Uri.Scheme == "ms-settings" ? "Opened Windows Installed Apps." : "Opened in your browser.";
                }
                catch (Exception ex) { feedback.Text = "Could not open this destination: " + ex.Message; }
            });
            open.ToolTip = link.Uri.AbsoluteUri; buttons.Children.Add(open);
        }
        return buttons;
    }

    private void ShowUpdateOptions(UpdateChoice choice)
    {
        var body = Page(choice.Name);
        body.Children.Add(Text(choice.Installed + " → " + choice.Available, 16, true));
        body.Children.Add(Text(choice.Decision + " · " + choice.Action, 12, false, true));
        if (choice.InstallerReview is { } review)
            body.Children.Add(new Expander { Header = "Last installer review", Content = Text(review.Reason, 12, false, true), IsExpanded = !review.Eligible });
        else body.Children.Add(Text("Use Review selected to check direct installation support.", 12, false, true));
        var guidance = ManualSoftwareGuidance.ForUpdate(choice.Candidate);
        body.Children.Add(Text(guidance.Note, 12, false, true));
        var feedback = Text("", 12, false, true);
        body.Children.Add(SoftwareGuidanceButtons(guidance, feedback)); body.Children.Add(feedback);
        body.Children.Add(new Expander { Header = "Package identity", Content = Section("Source", choice.Candidate.Id, choice.Source, "Availability checked: " + choice.Candidate.CheckedUtc.ToLocalTime().ToString("g")) });
        ShowReadOnlyDialog("Update options", body);
    }
}
