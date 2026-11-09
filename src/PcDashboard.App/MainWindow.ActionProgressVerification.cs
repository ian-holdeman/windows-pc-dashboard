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
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace PcDashboard.App;

public sealed partial class MainWindow
{
    // Exercises the production modal and presentation with generated callbacks only. No maintenance adapter runs.
    private async Task RunActionProgressVerificationAsync(string output, Action<string, bool, string> assert)
    {
        if (IsStandardProfile || clock is not VerificationClock)
            throw new InvalidOperationException("Action progress verification requires the isolated UI fixture profile.");
        bool originalPaused = maintenancePaused, originalBusy = maintenanceBusy;
        var originalCancellation = activeActionCancellation;
        string originalPage = vm.CurrentPage;
        const string confirmation = "Run generated progress fixture";
        static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        T Named<T>(DependencyObject root, string name) where T : DependencyObject => VisualDescendants<T>(root).Single(item => AutomationProperties.GetName(item) == name);
        double Percent(Window dialog)
        {
            var bar = Named<ProgressBar>(dialog, "Action progress");
            return (bar.Value - bar.Minimum) * 100 / (bar.Maximum - bar.Minimum);
        }
        string Summary(Window dialog) => Named<TextBlock>(dialog, "Action progress summary").Text;
        string State(Window dialog) => Named<TextBlock>(dialog, "Action phase").Text;
        async Task Settle()
        {
            await Task.Delay(160);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ContextIdle);
        }
        async Task Until(Func<bool> predicate)
        {
            var timer = Stopwatch.StartNew();
            while (!predicate())
            {
                if (timer.Elapsed > TimeSpan.FromSeconds(6)) throw new TimeoutException("Generated action progress did not settle.");
                await Task.Delay(20);
            }
            await Settle();
        }
        void Capture(Window window, string filename)
        {
            window.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth), (int)Math.Ceiling(window.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(window); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(output, filename)); encoder.Save(file);
        }
        async Task Modal(string title, ActionPresentation presentation, Func<CancellationToken, Task<string>> execute, Func<Window, Button, Task> inspect)
        {
            var completed = Signal();
            _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(async () =>
            {
                var dialog = Application.Current.Windows.OfType<Window>().LastOrDefault(window => window != this && window.Title == title);
                if (dialog is null) { assert(title, false, "The generated action modal did not open."); completed.TrySetResult(); return; }
                try { await inspect(dialog, Named<Button>(dialog, confirmation)); }
                catch (Exception error) { assert(title, false, error.ToString()); }
                finally
                {
                    activeActionCancellation?.Cancel();
                    try { await Until(() => !maintenanceBusy); }
                    catch (Exception error) { assert(title + " cleanup", false, error.Message); }
                    if (dialog.IsVisible) dialog.Close(); completed.TrySetResult();
                }
            }));
            ShowActionDialog(title, Section("Generated progress fixture", "Only injected callbacks run. No personal file or maintenance adapter is used."), confirmation, execute, presentation: presentation);
            await completed.Task;
        }
        try
        {
            maintenancePaused = false; maintenanceBusy = false; activeActionCancellation = null;
            var normal = new ActionPresentation(); var normalStarted = Signal(); var first = Signal(); var second = Signal();
            await Modal("Generated determinate progress", normal, async ct =>
            {
                normal.Begin(2, "targets", "Preparing generated files", ""); normalStarted.TrySetResult();
                await first.Task.WaitAsync(ct);
                await Task.Run(() => normal.Report("Deleted", @"C:\Generated fixture\first.tmp", "Generated deletion verified."), ct);
                normal.SetPhase("Cleaning generated files");
                await second.Task.WaitAsync(ct);
                await Task.Run(() => normal.Report("Skipped", @"C:\Generated fixture\second.tmp", "Generated target changed after review."), ct);
                return "Generated results only.";
            }, async (dialog, confirm) =>
            {
                Click(confirm); await normalStarted.Task; await Settle();
                bool zero = !Named<ProgressBar>(dialog, "Action progress").IsIndeterminate && Percent(dialog) == 0 && Summary(dialog).Contains("0%", StringComparison.Ordinal);
                first.TrySetResult(); await Until(() => Math.Abs(Percent(dialog) - 50) < .01);
                bool half = Summary(dialog).Contains("50%", StringComparison.Ordinal) && Named<TextBlock>(dialog, "Action phase").Text == "Cleaning generated files";
                Capture(dialog, "34-action-progress-half.png"); second.TrySetResult(); await Until(() => !maintenanceBusy);
                assert("action progress advances 0 to 50 to 100 from terminal target evidence", zero && half && Math.Abs(Percent(dialog) - 100) < .01
                    && Summary(dialog).Contains("100%", StringComparison.Ordinal) && normal.Snapshot().Results.Length == 2,
                    "The actual progress bar is held at each stage by task gates; callbacks run on a worker thread. One deleted and one skipped target each count once, independently of duration or bytes.");
                assert("terminal progress does not turn skipped targets into successful cleanup", State(dialog).Contains("Finished", StringComparison.OrdinalIgnoreCase)
                    && normal.Snapshot().Results.Count(row => row.Status == "Deleted") == 1 && normal.Snapshot().Results.Count(row => row.Status == "Skipped") == 1,
                    "100% means reviewed targets received outcomes. Success and skipped outcomes remain separate and the confirmation cannot run twice.");
            });

            var grouped = new ActionPresentation();
            const string note = "Fixture qualifier: recycled files still occupy space; no exact free-space increase is promised.";
            const string skippedReason = "Generated outcome recording failed; no later target was started.";
            string lastTarget = @"C:\Generated fixture\folder & [literal]\" + new string('a', 70) + @"\" + new string('b', 70) + @"\" + new string('c', 70) + @"\last-Ω-漢字.tmp";
            var groupedRows = Enumerable.Range(0, 66).Select(index => new ActionResult(index == 0 ? "Deleted" : "Skipped",
                index == 65 ? lastTarget : @"C:\Generated fixture\item-" + index.ToString("D3") + ".tmp",
                index == 0 ? "Generated deletion verified. Outcome recording failed; later targets stopped." : skippedReason)).ToArray();
            await Modal("Generated grouped results", grouped, async ct =>
            {
                grouped.Begin(groupedRows.Length, "targets", "Processing generated results", note);
                await Task.Run(() => grouped.Report("Deleted", groupedRows[0].Target, "Generated deletion verified."), ct);
                grouped.Reconcile(groupedRows); return "Generated batch returned with retained outcomes.";
            }, async (dialog, confirm) =>
            {
                dialog.Width = 560; dialog.Height = 540; Click(confirm); await Until(() => !maintenanceBusy);
                var groups = VisualDescendants<Expander>(Named<StackPanel>(dialog, "Action results")).ToArray();
                bool collapsed = groups.Length == 2 && groups.All(group => !group.IsExpanded);
                foreach (var group in groups) group.IsExpanded = true;
                await Settle();
                var tables = VisualDescendants<DataGrid>(Named<StackPanel>(dialog, "Action results")).ToArray();
                var rendered = tables.SelectMany(table => table.Items.Cast<ActionResult>()).ToArray();
                var finalTable = tables.Single(table => table.Items.Cast<ActionResult>().Any(row => row.Target == lastTarget));
                finalTable.ScrollIntoView(finalTable.Items.Cast<ActionResult>().Single(row => row.Target == lastTarget)); await Settle();
                assert("grouped results reconcile suppressed callbacks without duplication or loss", collapsed && rendered.Length == 66
                    && rendered.Select(row => row.Target).Distinct(StringComparer.Ordinal).Count() == 66
                    && rendered.Single(row => row.Target == groupedRows[0].Target).Detail == groupedRows[0].Detail,
                    "The authoritative returned batch replaces the earlier callback result, retaining its amended recording-failure detail and all65 unstarted targets. Status groups start collapsed.");
                assert("result qualifiers appear once and all literal paths remain available beyond 60 items", rendered.Any(row => row.Target == lastTarget)
                    && VisualDescendants<TextBlock>(dialog).Count(text => text.Text == note) == 1
                    && VisualDescendants<TextBlock>(dialog).Count(text => text.Text == skippedReason) == 1
                    && double.IsNaN(finalTable.RowHeight)
                    && VisualDescendants<TextBlock>(finalTable).Any(text => text.Text == lastTarget && text.TextWrapping == TextWrapping.Wrap && text.ActualHeight > 36),
                    "The long Unicode/ampersand/bracket target remains literal in the actual virtualized table. The shared qualifier and identical skipped reason each render once; no 60-row truncation is used.");
                assert("grouped action results fit the 560px minimum dialog", tables.All(table => ScrollViewer.GetHorizontalScrollBarVisibility(table) == ScrollBarVisibility.Disabled
                    && table.ActualWidth <= dialog.ActualWidth) && Named<Button>(dialog, confirmation).ActualWidth < dialog.ActualWidth,
                    "The minimum-width modal uses wrapping target cells and virtualized vertically scrollable tables, retaining reachable confirmation and close controls.");
                Capture(dialog, "35-action-grouped-results-minimum.png");
            });

            var cancelled = new ActionPresentation(); var cancelReady = Signal();
            await Modal("Generated cancelled progress", cancelled, async ct =>
            {
                cancelled.Begin(3, "targets", "Waiting before the next generated target", "Completed changes remain completed after cancellation.");
                cancelled.Report("Deleted", @"C:\Generated fixture\completed.tmp", "Generated completion retained."); cancelReady.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); } catch (OperationCanceledException) { }
                cancelled.Reconcile([new("Deleted", @"C:\Generated fixture\completed.tmp", "Generated completion retained."),
                    new("Cancelled", @"C:\Generated fixture\unstarted-1.tmp", "Not started."), new("Cancelled", @"C:\Generated fixture\unstarted-2.tmp", "Not started.")]);
                return "Generated cancellation outcomes recorded.";
            }, async (dialog, confirm) =>
            {
                Click(confirm); await cancelReady.Task; await Settle();
                bool partial = Percent(dialog) > 32 && Percent(dialog) < 34;
                dialog.Close(); await Until(() => !maintenanceBusy);
                assert("cancelled work retains completed results and reports stopped rather than full success", partial && dialog.IsVisible
                    && State(dialog).Contains("Stopped", StringComparison.OrdinalIgnoreCase) && Math.Abs(Percent(dialog) - 100) < .01
                    && cancelled.Snapshot().Results.Count(row => row.Status == "Deleted") == 1 && cancelled.Snapshot().Results.Count(row => row.Status == "Cancelled") == 2,
                    "Closing during fake work requests cancellation and keeps the modal open. All three reviewed targets have terminal results, while only the first was completed.");
                Capture(dialog, "36-action-cancelled-results.png");
            });

            var failed = new ActionPresentation();
            await Modal("Generated interrupted progress", failed, async ct =>
            {
                failed.Begin(4, "targets", "Generated first completion", "An interrupted run must retain its known outcomes.");
                await Task.Run(() => failed.Report("Deleted", @"C:\Generated fixture\known-result.tmp", "Generated completion retained."), ct);
                throw new IOException("Generated interruption before remaining outcomes were returned.");
            }, async (dialog, confirm) =>
            {
                Click(confirm); await Until(() => !maintenanceBusy);
                string state = State(dialog);
                assert("an exception preserves partial progress instead of inventing 100 percent", Math.Abs(Percent(dialog) - 25) < .01
                    && (state.Contains("Stopped", StringComparison.OrdinalIgnoreCase) || state.Contains("Failed", StringComparison.OrdinalIgnoreCase) || state.Contains("Could not finish", StringComparison.OrdinalIgnoreCase))
                    && failed.Snapshot().Results.Length == 1 && VisualDescendants<TextBlock>(dialog).Any(text => text.Text.Contains("Generated interruption", StringComparison.Ordinal)),
                    "Only one of four reviewed targets has an outcome. The real catch path retains that result and the failure reason without claiming unknown targets completed.");
            });

            var unknown = new ActionPresentation(); var unknownReady = Signal(); var finishUnknown = Signal();
            await Modal("Generated unknown-length phase", unknown, async ct =>
            {
                unknown.Begin(0, "targets", "Waiting for a generated native operation", "No duration or byte estimate is available."); unknownReady.TrySetResult();
                await finishUnknown.Task.WaitAsync(ct); return "Generated operation finished.";
            }, async (dialog, confirm) =>
            {
                Click(confirm); await unknownReady.Task; await Settle();
                assert("unknown-size phases remain indeterminate without a fabricated percentage", Named<ProgressBar>(dialog, "Action progress").IsIndeterminate
                    && !Summary(dialog).Contains('%') && Named<TextBlock>(dialog, "Action phase").Text.Contains("native operation", StringComparison.Ordinal),
                    "The same modal honestly presents an unknown-length operation while waiting; no elapsed-time animation is converted into claimed work completion.");
                finishUnknown.TrySetResult(); await Until(() => !maintenanceBusy);
            });
        }
        finally
        {
            maintenancePaused = originalPaused; maintenanceBusy = originalBusy; activeActionCancellation = originalCancellation;
            Navigate(originalPage); await Settle();
        }
    }
}
