using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using PcDashboard.Core;

namespace PcDashboard.App;

public sealed partial class MainWindow
{
    private ActivitySummaryAccumulator? activitySummaries;
    private readonly SemaphoreSlim summaryPersistence = new(1, 1);
    private void InitializeActivitySummaries() => activitySummaries = new ActivitySummaryAccumulator(clock);
    private async Task RecordActivitySummariesAsync()
    {
        if (activitySummaries is null) return;
        activitySummaries.Observe(vm.Engine.Readings);
        var completed = activitySummaries.DrainCompleted();
        if (completed.Count == 0) return;
        await SaveSummariesAsync(completed);
    }
    private async Task FlushActivitySummariesAsync()
    {
        if (activitySummaries is null) return;
        var completed = activitySummaries.Flush();
        await SaveSummariesAsync(completed);
    }
    private async Task SaveSummariesAsync(System.Collections.Generic.IReadOnlyList<ActivityMetricSummary> summaries)
    {
        await summaryPersistence.WaitAsync();
        try { if (summaries.Count > 0) await Task.Run(() => store.SaveActivitySummaries(summaries)); }
        catch { operationNotice = "Past readings could not be saved. Live readings continue."; }
        finally { summaryPersistence.Release(); }
    }

    private StackPanel ActivityHistoryPage()
    {
        var page = Page("Past readings");
        page.Children.Add(CompactButton("← Activity", () => Navigate("Activity")));
        string key = activityMetrics.TryGetValue(activityCategory, out var selected) ? selected : CategoryMetrics(activityCategory)[0];
        string? device = activityDevices.TryGetValue(activityCategory, out var selectedDevice) ? selectedDevice : null;
        page.Children.Add(Text(activityCategory + " · " + MetricName(key), 17, true));
        var state = Text("Loading…", 12, false, true); page.Children.Add(state);
        var chart = new TrendChart { Height = 190, WindowDuration = TimeSpan.FromDays(1), WindowLabel = "24 hours · sample means", MaximumConnectedGap = TimeSpan.FromMinutes(6), ReferenceTime = clock.UtcNow, AccentColor = MetricColor(key) }; page.Children.Add(Card(chart));
        var table = Table(("Observed", "Time", 155), ("Mean", "Mean", 105), ("Range", "Range", 180), ("Samples", "Samples", 80), ("Observed span", "Span", 125)); table.Height = 280; page.Children.Add(table);
        var detail = Text("Select a row for source and coverage details.", 12, false, true);
        var evidence = new Expander { Header = "Source & coverage", Content = detail, Margin = new Thickness(0, 8, 0, 0) }; page.Children.Add(evidence);
        table.SelectionChanged += (_, _) => { if (table.SelectedItem is SummaryRow row) { var summary = row.Summary; detail.Text = (key == "memory.availablePercent" ? MemoryUtilizationEvidence + "\nSource available-memory mean: " + SummaryValue(summary.Mean, summary.Unit) + "\n" : "") + summary.Source + "\n" + summary.DeviceId + "\n" + "Session: " + summary.SessionId + "\n" + $"{summary.GoodSamples} good · {summary.PartialSamples} partial · {summary.MissingSamples} missing samples\n{summary.CoveredSeconds:0}s observed coverage · {summary.GapSeconds:0}s gap\n" + summary.EndReason; } };
        async Task Load()
        {
            try
            {
                var summaries = await Task.Run(() => store.ReadActivitySummaries(key, device, 500));
                var recent = summaries.Where(s => s.EndedUtc >= clock.UtcNow.AddDays(-1) && s.EndedUtc <= clock.UtcNow).OrderBy(s => s.StartedUtc).ToArray();
                chart.Points = Array.Empty<(DateTimeOffset, double?)>();
                var points = new System.Collections.Generic.List<(DateTimeOffset, double?)>(); ActivityMetricSummary? previous = null;
                foreach (var summary in recent)
                {
                    // Clock adjustments can seal fully observed windows with no measured gap. Isolate
                    // those points on both sides because UTC ordering may reverse after a rollback.
                    bool clockChanged = summary.EndReason == "Clock changed";
                    if (previous is null || previous.SessionId != summary.SessionId || previous.DeviceId != summary.DeviceId || previous.Source != summary.Source || previous.Unit != summary.Unit || summary.GapSeconds > 0 || clockChanged || previous.EndReason == "Clock changed") points.Add((summary.StartedUtc, null));
                    points.Add((summary.LastObservedUtc, ActivityValue(key, summary.Mean)));
                    if (summary.GapSeconds > 0 || clockChanged) points.Add((summary.EndedUtc, null));
                    previous = summary;
                }
                chart.Points = points; chart.Unit = recent.FirstOrDefault()?.Unit ?? ""; chart.FixedMaximum = chart.Unit == "%" ? 100 : null; ScaleChartUnits(chart, chart.Unit); chart.InvalidateVisual();
                table.ItemsSource = recent.Reverse().Select(s => new SummaryRow(s.LastObservedUtc.ToLocalTime().ToString("g"), SummaryValue(ActivityValue(key, s.Mean), s.Unit), SummaryValue(ActivityValue(key, key == "memory.availablePercent" ? s.Maximum : s.Minimum), s.Unit) + " – " + SummaryValue(ActivityValue(key, key == "memory.availablePercent" ? s.Minimum : s.Maximum), s.Unit), s.NumericSamples, TimeSpan.FromSeconds(s.CoveredSeconds).ToString(@"m\:ss"), s)).ToArray();
                state.Text = recent.Length == 0 ? "No saved readings yet. Summaries are saved every five minutes and when monitoring stops." : "Five-minute sample summaries · gaps mark missing or discontinuous coverage";
            }
            catch { state.Text = "History is unavailable. Live monitoring continues."; }
        }
        _ = Load();
        return page;
    }
    private string SummaryValue(double? value, string unit) => value is null ? "—" : unit == "bytes" ? Bytes((long)value.Value) : unit == "B/s" ? Bytes((long)value.Value) + "/s" : value.Value.ToString("0.#") + (unit == "%" ? "%" : " " + unit);
    private sealed record SummaryRow(string Time, string Mean, string Range, int Samples, string Span, ActivityMetricSummary Summary);
}
