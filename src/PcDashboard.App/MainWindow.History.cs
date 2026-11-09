using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using PcDashboard.Core;

namespace PcDashboard.App;

public sealed partial class MainWindow
{
    private sealed record HistoryRow(HistoryEntry Entry)
    {
        public string Time => Entry.TimestampUtc.ToLocalTime().ToString("g");
        public string Category => Entry.Category;
        public string Summary => Entry.Summary;
    }

    private StackPanel HistoryPage()
    {
        var page = Page("History");
        var search = Input("Search history"); page.Children.Add(search);
        var table = Table(("Local time", "Time", 148), ("Category", "Category", 100), ("Summary", "Summary", 200));
        table.Height = Math.Clamp(ActualHeight - 290, 180, 380);
        table.Columns[2].Width = new DataGridLength(1, DataGridLengthUnitType.Star);
        var compactSummary = new Style(typeof(TextBlock));
        compactSummary.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
        compactSummary.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.NoWrap));
        compactSummary.Setters.Add(new Setter(ToolTipProperty, new Binding(nameof(HistoryRow.Summary))));
        ((DataGridTextColumn)table.Columns[2]).ElementStyle = compactSummary;
        var actions = new WrapPanel();
        var details = CompactButton("View details", () => { if (table.SelectedItem is HistoryRow row) ShowHistoryEntry(row.Entry); });
        details.IsEnabled = false; table.SelectionChanged += (_, _) => details.IsEnabled = table.SelectedItem is HistoryRow;
        actions.Children.Add(details);
        int limit = 250; var more = CompactButton("Show older entries", () => { }); actions.Children.Add(more);
        actions.Children.Add(CompactButton("Preview redacted export", () => PreviewExport(search.Text))); page.Children.Add(actions);
        var count = Text("", 12, false, true); page.Children.Add(count); page.Children.Add(table);
        void Filter()
        {
            var rows = store.Read(search.Text, limit).Select(entry => new HistoryRow(entry)).ToArray();
            table.ItemsSource = rows;
            count.Text = rows.Length == 0 ? "No matching history." : rows.Length.ToString("N0") + " entries shown";
            more.Visibility = rows.Length == limit && limit < 5000 ? Visibility.Visible : Visibility.Collapsed;
        }
        more.Click += (_, _) => { limit = Math.Min(5000, limit + 250); Filter(); };
        search.TextChanged += (_, _) => { limit = 250; Filter(); }; Filter();
        return page;
    }

    private void ShowHistoryEntry(HistoryEntry entry)
    {
        var body = new StackPanel();
        body.Children.Add(Text(entry.Category + " · " + entry.TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz"), 12, false, true));
        var summary = Text(entry.Summary, 17, true); summary.TextWrapping = TextWrapping.Wrap; body.Children.Add(summary);
        var evidence = Input("History entry evidence", entry.Detail);
        evidence.IsReadOnly = true; evidence.AcceptsReturn = true; evidence.TextWrapping = TextWrapping.Wrap;
        evidence.VerticalScrollBarVisibility = ScrollBarVisibility.Auto; evidence.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        evidence.Height = 320; evidence.Margin = new Thickness(0, 12, 0, 0);
        AutomationProperties.SetHelpText(evidence, "Exact stored evidence for the selected entry. Read-only; text can be selected and copied.");
        body.Children.Add(evidence);
        ShowReadOnlyDialog("History entry", body);
    }
}
