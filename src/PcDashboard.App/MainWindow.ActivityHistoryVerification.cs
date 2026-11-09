using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PcDashboard.Core;

namespace PcDashboard.App;

public sealed partial class MainWindow
{
    private async Task RunSavedActivityVerificationAsync(string output, Action<string, bool, string> assert)
    {
        var testClock = (VerificationClock)clock;
        var shift = DateTimeOffset.UtcNow - testClock.UtcNow;
        testClock.ShiftUtc(shift);
        try
        {
            var now = clock.UtcNow;
            string sessionA = Guid.NewGuid().ToString("N"), sessionB = Guid.NewGuid().ToString("N");
            ActivityMetricSummary Row(string session, string device, int minutesAgo, double value, double gap = 0) => new(
                Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"), session, "gpu.power", device, "Demo saved sensor", "W",
                now.AddMinutes(-minutesAgo - 5), now.AddMinutes(-minutesAgo), now.AddMinutes(-minutesAgo - 5), now.AddMinutes(-minutesAgo),
                150, 0, gap > 0 ? 1 : 0, value - 2, value + 2, value, 300 - gap, gap, "Window complete");
            store.SaveActivitySummaries(new[] { Row(sessionA, "Demo saved GPU", 20, 22), Row(sessionA, "Demo saved GPU", 15, 26), Row(sessionB, "Demo saved GPU", 5, 31, 120), Row(sessionA, "Different GPU", 5, 999), Row(sessionA, "Demo saved GPU", 1500, 1000) });
            activityCategory = "GPU"; activityDevices["GPU"] = "Demo saved GPU"; activityMetrics["GPU"] = "gpu.power";
            Width = 1000; Height = 680; App.ApplyTheme("Dark"); Navigate("Activity history"); UpdateLayout();
            var table = VisualDescendants<DataGrid>(content).Single();
            for (int attempt = 0; table.ItemsSource is null && attempt < 100; attempt++) await Task.Delay(20);
            UpdateLayout();
            var rows = table.Items.Cast<SummaryRow>().ToArray();
            var chart = VisualDescendants<TrendChart>(content).Single();
            assert("saved activity shows only the selected device and recent window", rows.Length == 3 && rows.All(r => r.Summary.DeviceId == "Demo saved GPU") && chart.Points.Count(p => p.Value.HasValue) == 3 && chart.Points.All(p => p.Value is null or < 100), "Persisted SQLite rows for another device and outside the 24-hour window do not appear in the selected device's chart or table.");
            assert("saved activity preserves session and coverage gaps", chart.Points.Count(p => !p.Value.HasValue) >= 3 && chart.Unit == "W" && chart.WindowDuration == TimeSpan.FromDays(1), "A new session and an observed coverage gap insert missing points; sample means keep their source unit.");
            table.SelectedItem = rows.FirstOrDefault(r => r.Summary.GapSeconds == 120); UpdateLayout();
            var details = VisualDescendants<Expander>(content).Single(); details.IsExpanded = true; UpdateLayout();
            string visible = string.Join("\n", VisualDescendants<TextBlock>(content).Where(t => t.IsVisible).Select(t => t.Text));
            assert("saved activity exposes source and coverage on demand", visible.Contains("Demo saved sensor") && visible.Contains("120s gap") && visible.Contains(sessionB), "The selected row exposes the exact source/session and unmonitored interval rather than presenting a continuous average.");
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(ActualWidth), (int)Math.Ceiling(ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(this); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(output, "21-saved-activity-dark.png")); encoder.Save(file);

            // The means are deliberately close enough for TrendChart to connect them unless the
            // saved clock-change boundary inserts explicit missing points. No coverage was missing.
            string clockSession = Guid.NewGuid().ToString("N");
            ActivityMetricSummary ClockRow(int minutesAgo, double value, string reason) => new(
                Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"), clockSession, "gpu.power", "Demo clock-change GPU", "Demo saved sensor", "W",
                now.AddMinutes(-minutesAgo - 1), now.AddMinutes(-minutesAgo), now.AddMinutes(-minutesAgo - 1), now.AddMinutes(-minutesAgo),
                31, 0, 0, value, value, value, 60, 0, reason);
            store.SaveActivitySummaries(new[] { ClockRow(12, 42, "Window complete"), ClockRow(10, 54, "Clock changed"), ClockRow(8, 66, "Monitoring stopped") });
            activityDevices["GPU"] = "Demo clock-change GPU"; Navigate("Activity history"); UpdateLayout();
            table = VisualDescendants<DataGrid>(content).Single();
            for (int attempt = 0; table.ItemsSource is null && attempt < 100; attempt++) await Task.Delay(20);
            UpdateLayout();
            chart = VisualDescendants<TrendChart>(content).Single();
            var clockPoints = chart.Points.ToArray();
            int[] observed = clockPoints.Select((point, index) => (point, index)).Where(item => item.point.Value.HasValue).Select(item => item.index).ToArray();
            bool breaksOnBothSides = observed.Length == 3 && Enumerable.Range(1, observed.Length - 1).All(index =>
                clockPoints.Skip(observed[index - 1] + 1).Take(observed[index] - observed[index - 1] - 1).Any(point => !point.Value.HasValue));
            var clockRows = table.Items.Cast<SummaryRow>().ToArray();
            assert("saved activity isolates zero-gap clock-change windows", breaksOnBothSides && clockRows.Length == 3
                && clockRows.All(row => row.Summary.GapSeconds == 0 && row.Summary.SessionId == clockSession)
                && (clockPoints[observed[^1]].Time - clockPoints[observed[0]].Time) < chart.MaximumConnectedGap,
                "Three means from one device/source/session are less than six minutes apart with full coverage, but explicit null points prevent connections on either side of the saved clock discontinuity.");
            table.SelectedItem = clockRows.FirstOrDefault(row => row.Summary.EndReason == "Clock changed");
            details = VisualDescendants<Expander>(content).Single(); details.IsExpanded = true; UpdateLayout();
            visible = string.Join("\n", VisualDescendants<TextBlock>(content).Where(t => t.IsVisible).Select(t => t.Text));
            assert("saved activity explains a clock discontinuity", visible.Contains("Clock changed") && visible.Contains("0s gap") && visible.Contains("discontinuous coverage"),
                "The source details distinguish the clock boundary from an unmonitored interval.");

            string memorySession = Guid.NewGuid().ToString("N");
            var availableSummary = ClockRow(6, 40, "Window complete") with { SessionId = memorySession, Key = "memory.availablePercent", DeviceId = "Demo saved RAM", Unit = "%", Minimum = 20, Maximum = 60, Mean = 40 };
            var missingSummary = ClockRow(4, 0, "Window complete") with { SessionId = memorySession, Key = "memory.availablePercent", DeviceId = "Demo saved RAM", Unit = "%", GoodSamples = 0, MissingSamples = 1, Minimum = null, Maximum = null, Mean = null, CoveredSeconds = 0, GapSeconds = 60 };
            store.SaveActivitySummaries([availableSummary, missingSummary]);
            activityCategory = "Memory"; activityDevices["Memory"] = "Demo saved RAM"; activityMetrics.Remove("Memory"); Navigate("Activity history"); UpdateLayout();
            table = VisualDescendants<DataGrid>(content).Single();
            for (int attempt = 0; table.ItemsSource is null && attempt < 100; attempt++) await Task.Delay(20);
            UpdateLayout(); chart = VisualDescendants<TrendChart>(content).Single();
            var memoryRows = table.Items.Cast<SummaryRow>().ToArray();
            assert("saved RAM utilization complements means and reverses extrema", memoryRows.Length == 2 && memoryRows.Single(r => r.Summary.Id == availableSummary.Id) is { Mean: "60%", Range: "40% – 80%" }
                && chart.Points.Where(p => p.Value.HasValue).Select(p => p.Value).SequenceEqual(new double?[] { 60 }) && chart.Unit == "%" && chart.FixedMaximum == 100
                && memoryRows.Single(r => r.Summary.Id == missingSummary.Id).Mean == "—",
                "Existing saved availability summaries display used-memory mean/range; unknown intervals remain gaps rather than 100% utilization.");
            table.SelectedItem = memoryRows.Single(r => r.Summary.Id == availableSummary.Id); details = VisualDescendants<Expander>(content).Single(); details.IsExpanded = true; UpdateLayout();
            visible = string.Join("\n", VisualDescendants<TextBlock>(content).Where(t => t.IsVisible).Select(t => t.Text));
            assert("saved RAM history retains original source values and identity", visible.Contains("Memory · Utilization") && visible.Contains("Source available-memory mean: 40%")
                && table.SelectedItem is SummaryRow { Summary.Key: "memory.availablePercent", Summary.Mean: 40, Summary.Minimum: 20, Summary.Maximum: 60 }
                && store.ReadActivitySummaries("memory.availablePercent", "Demo saved RAM", 10).Any(s => s.Id == availableSummary.Id && s.Mean == 40),
                "Utilization is a view of saved source evidence; no history migration or mutation is required.");
            pageScroll.ScrollToBottom(); UpdateLayout(); Navigate("Overview"); UpdateLayout();
            assert("changing pages returns navigation to the top", pageScroll.VerticalOffset == 0, "A scrolled drill-down cannot leave the next destination halfway down its content.");
        }
        finally { testClock.ShiftUtc(-shift); }
    }
}
