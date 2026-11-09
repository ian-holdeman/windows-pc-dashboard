using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;

namespace PcDashboard.App;

public sealed partial class MainWindow
{
    // Presentation only: callbacks never grant approval or alter the underlying action plan.
    private sealed record ActionResult(string Status, string Target, string Detail);
    private sealed class ActionPresentation
    {
        private readonly object gate = new();
        private readonly List<ActionResult> results = [];
        private int? total;
        private string unit = "targets", phase = "Applying the reviewed change", note = "";
        public void Begin(int count, string units, string currentPhase, string qualification)
        { lock (gate) { total = count > 0 ? count : null; unit = units; phase = currentPhase; note = qualification; results.Clear(); } }
        public void SetPhase(string value) { lock (gate) phase = value; }
        public void Report(string status, string target, string detail) { lock (gate) results.Add(new(status, target, detail)); }
        public void Reconcile(IEnumerable<ActionResult> completed)
        { var rows = completed.ToArray(); lock (gate) { results.Clear(); results.AddRange(rows); } }
        public (int? Total, string Unit, string Phase, string Note, ActionResult[] Results) Snapshot()
        { lock (gate) return (total, unit, phase, note, results.ToArray()); }
        public (int? Total, string Unit, string Phase, string Note, int Count, ActionResult? Last) ProgressSnapshot()
        { lock (gate) return (total, unit, phase, note, results.Count, results.LastOrDefault()); }
    }

    private FrameworkElement ActionResultGroups(ActionResult[] results)
    {
        var groups = new StackPanel(); AutomationProperties.SetName(groups, "Action results");
        foreach (var status in results.GroupBy(result => result.Status))
        {
            var rows = status.ToArray();
            var group = new Expander { Header = $"{status.Key} · {rows.Length:N0}", Margin = new Thickness(0, 5, 0, 5) };
            AutomationProperties.SetName(group, status.Key + " results");
            // Materialize the virtualized tables only when requested; never build thousands of text rows while cleaning.
            group.Expanded += (_, _) => {
                if (group.Content is not null) return;
                var details = new StackPanel();
                foreach (var sameReason in rows.GroupBy(row => row.Detail))
                {
                    if (!string.IsNullOrWhiteSpace(sameReason.Key)) details.Children.Add(Text(sameReason.Key, 12, false, true));
                    var targets = Table(("File / target", "Target", 440));
                    targets.Columns[0].Width = new DataGridLength(1, DataGridLengthUnitType.Star);
                    var pathStyle = new Style(typeof(TextBlock)); pathStyle.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap));
                    pathStyle.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, new Binding("Target")));
                    ((DataGridTextColumn)targets.Columns[0]).ElementStyle = pathStyle;
                    targets.ItemsSource = sameReason.ToArray(); targets.Height = Math.Clamp(42 + sameReason.Count() * 35, 90, 240);
                    targets.RowHeight = double.NaN; targets.MinRowHeight = 36;
                    targets.EnableRowVirtualization = true; targets.EnableColumnVirtualization = true;
                    ScrollViewer.SetHorizontalScrollBarVisibility(targets, ScrollBarVisibility.Disabled);
                    AutomationProperties.SetName(targets, status.Key + " target paths");
                    details.Children.Add(targets);
                }
                group.Content = details;
            };
            groups.Children.Add(group);
        }
        return groups;
    }
}
