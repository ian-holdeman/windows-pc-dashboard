using System;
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

namespace PcDashboard.App;

public sealed partial class MainWindow
{
    private async Task RunHistoryPolishVerificationAsync(string output, Action<string, bool, string> assert)
    {
        if (IsStandardProfile || clock is not VerificationClock) throw new InvalidOperationException("History fixtures require an isolated UI profile.");
        string originalPage = vm.CurrentPage, originalTheme = vm.Preferences.Theme;
        double originalWidth = Width, originalHeight = Height;
        string marker = "history-polish-" + Guid.NewGuid().ToString("N");
        string qualifier = "Logical bytes are an estimate; no reclaimed-space promise.";
        string exactDetail = "C:\\Generated fixture\\Cache\\one.cache\n" + marker + ".exact\n" + qualifier + "\nUnicode evidence: café · Ω";
        var entry = new HistoryEntry(DateTimeOffset.UtcNow, "Cleanup", "Deleted · generated cache file", exactDetail);
        Button Named(DependencyObject root, string name) => VisualDescendants<Button>(root).Single(button => AutomationProperties.GetName(button) == name);
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        async Task Settle()
        {
            await Dispatcher.InvokeAsync(() => UpdateLayout(), DispatcherPriority.Render);
            await Task.Delay(20); UpdateLayout();
        }
        void Capture(Window window, string name)
        {
            window.UpdateLayout(); var bitmap = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth), (int)Math.Ceiling(window.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(window); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(output, name)); encoder.Save(file);
        }
        async Task InspectModal(string title, Button trigger, Action<Window> inspect)
        {
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                var dialog = Application.Current.Windows.OfType<Window>().LastOrDefault(window => window != this && window.Title == title);
                try
                {
                    if (dialog is null) throw new InvalidOperationException("The expected generated-history dialog did not open.");
                    dialog.UpdateLayout(); inspect(dialog);
                }
                catch (Exception error) { assert(title, false, error.ToString()); }
                finally { dialog?.Close(); completed.TrySetResult(); }
            }));
            Click(trigger); await completed.Task;
        }
        try
        {
            store.Append(entry); store.Append(new(DateTimeOffset.UtcNow, "Fixture", "Other generated history", marker + ".other"));
            Width = 800; Height = 600; App.ApplyTheme("Dark"); Navigate("History"); await Settle();
            var search = VisualDescendants<TextBox>(content).Single(text => AutomationProperties.GetName(text) == "Search history");
            search.Text = marker; await Settle();
            var table = VisualDescendants<DataGrid>(content).Single(); var details = Named(content, "View details");
            bool noSelection = !details.IsEnabled;
            assert("compact history keeps evidence out of the summary grid", table.Columns.Count == 3 && table.Items.Count == 2 && noSelection
                && !table.Columns.Any(column => column.Header?.ToString() == "Evidence")
                && VisualDescendants<ScrollViewer>(table).All(scroll => scroll.ExtentWidth <= scroll.ViewportWidth + 1),
                "At 800×600 the actual three-column grid fits horizontally; full evidence is available only on deliberate selection, not repeated in every summary row.");
            Capture(this, "history-compact-dark.png");

            search.Text = marker + ".exact"; await Settle();
            var row = table.Items.Cast<HistoryRow>().SingleOrDefault(); table.SelectedItem = row;
            assert("history search still matches evidence outside the summary grid", row?.Entry == entry && details.IsEnabled
                && !VisualDescendants<TextBlock>(content).Any(text => text.Text.Contains(qualifier, StringComparison.Ordinal)),
                "A keyword present only in stored evidence finds its exact entry, while the summary page avoids repeating its detailed qualifier.");
            await InspectModal("History entry", details, dialog =>
            {
                var evidence = VisualDescendants<TextBox>(dialog).Single(text => AutomationProperties.GetName(text) == "History entry evidence");
                evidence.SelectAll();
                assert("history details retain the exact path qualifier and copyable evidence", evidence.IsReadOnly && evidence.Text == exactDetail
                    && evidence.SelectedText == exactDetail && evidence.TextWrapping == TextWrapping.Wrap
                    && VisualDescendants<TextBlock>(dialog).Any(text => text.Text == entry.Summary),
                    "The real read-only detail control preserves the complete stored path, shared qualifier, newlines and Unicode; selection is exercised without writing to the system clipboard.");
                Capture(dialog, "history-entry-details.png");
            });
            await InspectModal("Preview redacted report", Named(content, "Preview redacted export"), dialog =>
            {
                string json = VisualDescendants<TextBox>(dialog).Single().Text;
                assert("compact history preserves the searched redacted export route", json.Contains(marker + ".exact", StringComparison.Ordinal)
                    && json.Contains("[local path]", StringComparison.Ordinal) && !json.Contains(marker + ".other", StringComparison.Ordinal),
                    "The existing preview uses the same full-text filter and redacts the generated path. No save picker, file export or external sharing is invoked.");
            });
            search.Text = marker + ".other"; await Settle();
            assert("history filtering invalidates an old detail selection", table.Items.Count == 1 && table.SelectedItem is null && !details.IsEnabled,
                "A changed search cannot retain a selected entry from the preceding result set or open its detail accidentally.");
            App.ApplyTheme("Light"); search.Text = marker; await Settle(); Capture(this, "history-compact-light.png");
        }
        finally
        {
            Width = originalWidth; Height = originalHeight; App.ApplyTheme(originalTheme); Navigate(originalPage); await Settle();
        }
    }
}
