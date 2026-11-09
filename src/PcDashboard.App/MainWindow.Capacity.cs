using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using PcDashboard.Core;
using PcDashboard.Infrastructure;

namespace PcDashboard.App;

public sealed partial class MainWindow
{
    private VolumeCapacityHistoryStore? capacityHistory;

    private async Task RecordVolumeCapacityAsync(IReadOnlyList<VolumeInfo> volumes)
    {
        try
        {
            await Task.Run(() =>
            {
                capacityHistory ??= new VolumeCapacityHistoryStore(dataDirectory, clock);
                capacityHistory.Record(volumes);
            }, lifetime.Token);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch { operationNotice = "Volume history could not be saved. Current inventory is still available."; }
    }

    private void ShowVolumeCapacity(VolumeInfo volume)
    {
        var body = Page(volume.Name + " · Free-space history");
        body.Children.Add(Text($"Current inventory: {Bytes(volume.FreeBytes)} free of {Bytes(volume.TotalBytes)} · {volume.CheckedUtc.ToLocalTime():g}", 15, true));
        var history = capacityHistory?.Read(volume);
        if (history is null || history.Observations.Count == 0)
        {
            body.Children.Add(Text(history?.Notice ?? "No saved observations for this volume yet. Refresh inventory to record supported fixed-volume identities.", 13));
        }
        else
        {
            var points = history.Observations.OrderBy(p => p.CheckedUtc).ToArray();
            DateTimeOffset end = clock.UtcNow;
            var duration = end - points[0].CheckedUtc;
            if (duration < TimeSpan.FromHours(1)) duration = TimeSpan.FromHours(1);
            if (duration > TimeSpan.FromDays(30)) duration = TimeSpan.FromDays(30);
            bool decimalUnits = vm.Preferences.SizeUnits == "Decimal"; double divisor = decimalUnits ? 1_000_000_000d : 1_073_741_824d;
            var chart = new TrendChart { Height = 210, AccentColor = MetricColor("disk"), ReferenceTime = end, Unit = decimalUnits ? "GB free" : "GiB free", WindowDuration = duration, WindowLabel = "observed history", MaximumConnectedGap = TimeSpan.FromMinutes(90), Points = points.Select(p => (p.CheckedUtc, (double?)(p.FreeBytes / divisor))).ToArray() };
            body.Children.Add(Card(chart));
            if (history.FreeBytesChange is { } delta)
                body.Children.Add(Text($"Latest observed change: {Bytes(Math.Abs(delta))} {(delta >= 0 ? "more" : "less")} free space." + (history.TotalBytesChange is { } capacityDelta && capacityDelta != 0 ? " Total volume capacity also changed by " + Bytes(capacityDelta) + "." : ""), 14, true));
            var rows = Table(("Observed locally", "Time", 180), ("Free", "Free", 130), ("Capacity", "Capacity", 130)); rows.Height = Math.Clamp(56 + points.Length * 36, 96, 250); rows.ItemsSource = points.Reverse().Select(p => new { Time = p.CheckedUtc.ToLocalTime().ToString("g"), Free = Bytes(p.FreeBytes), Capacity = Bytes(p.TotalBytes) }).ToArray(); body.Children.Add(rows);
        }
        body.Children.Add(new Expander { Header = "Source & coverage", Margin = new Thickness(0, 8, 0, 0), Content = Section("Volume identity", volume.Id, history?.Notice ?? capacityHistory?.LastNotice ?? "Recorded at most hourly when inventory is refreshed. Keeps up to 30 days and 180 observations per volume. Gaps are unobserved; no future capacity or physical-disk health is inferred.") });
        ShowReadOnlyDialog("Volume capacity history", body);
    }
}
