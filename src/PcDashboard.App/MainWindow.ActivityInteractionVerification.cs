using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using PcDashboard.Core;

namespace PcDashboard.App;

public sealed partial class MainWindow
{
    private async Task RunActivityInteractionVerificationAsync(Action<string, bool, string> assert)
    {
        var testClock = (VerificationClock)clock;
        long sequence = 100000;
        const string cpu = "Demo interaction CPU", gpu = "Demo recovered GPU";
        MetricSample Reading(string key, string device, double? value, string unit, ReadingQuality quality = ReadingQuality.Good) =>
            new(key, device, value, unit, "Demo interaction provider", quality, clock.UtcNow, clock.Timestamp, ++sequence, device + "; fixture");
        void Feed(params ProcessReading[] processes)
        {
            testClock.Advance(1); vm.Engine.Accept(new([Reading("cpu.utilization", cpu, 1, "%")], processes)); RefreshVisible(); UpdateLayout();
        }
        Width = 1000; Height = 680; vm.Engine.SetMonitoring(true);
        activityCategory = "CPU"; activityDevices["CPU"] = cpu; pinnedActivityDevices.Add("CPU");
        long started = clock.UtcNow.UtcTicks;
        var unknown = new ProcessReading(70001, started, "Demo zero CPU", null, 100_000_000);
        Feed(unknown); Navigate("Activity"); UpdateLayout();
        string AppValue() => string.Join(" ", VisualDescendants<TextBlock>(VisualDescendants<Button>(content).Single(b => AutomationProperties.GetName(b) == "Demo zero CPU process details")).Select(t => t.Text));
        bool unknownVisible = AppValue().Contains("—");
        var measured = unknown with { CpuPercent = 0 };
        Feed(measured);
        assert("top apps updates unknown CPU to measured zero", unknownVisible && AppValue().Contains(0d.ToString("0.0") + "%"), "Only CPU availability changed; name, identity, working set and zero contribution stayed the same.");
        Navigate("Processes"); UpdateLayout();
        var table = VisualDescendants<DataGrid>(content).Single();
        var inspectProcess = VisualDescendants<Button>(content).Single(button => AutomationProperties.GetName(button) == "Inspect selected");
        bool noProcessSelection = !inspectProcess.IsEnabled; table.SelectedItem = table.Items.Cast<ProcessRow>().Single();
        assert("process inspection requires an exact selected snapshot row", noProcessSelection && inspectProcess.IsEnabled,
            "The actual inspection control starts disabled and enables for a generated process identity; no process or executable is opened.");
        var source = table.ItemsSource;
        for (int i = 0; i < 3; i++) RefreshVisible();
        assert("process rows remain stable between snapshot changes", ReferenceEquals(source, table.ItemsSource) && table.SelectedItem is ProcessRow { Pid: 70001 }, "Freshness watchdog ticks preserve the actual row source and current selection.");
        Feed(measured with { Name = "Demo reused PID", StartTimeTicks = started + TimeSpan.TicksPerSecond });
        assert("process selection does not follow a reused PID", table.SelectedItem is null && !inspectProcess.IsEnabled && table.Items.Cast<ProcessRow>().Single().Name == "Demo reused PID", "A changed start time creates a different process identity even when its PID is unchanged, and disables the former selection's action.");

        testClock.Advance(1); vm.Engine.Accept(new([Reading("gpu.utilization", "gpu:unavailable", null, "%", ReadingQuality.Unavailable)], []));
        activityCategory = "GPU"; activityDevices["GPU"] = "gpu:unavailable"; pinnedActivityDevices.Remove("GPU"); Navigate("Activity"); UpdateLayout();
        testClock.Advance(1); vm.Engine.Accept(new([Reading("gpu.utilization", gpu, 12, "%"), Reading("gpu.temperature", gpu, 44, "°C")], [])); RefreshVisible(); UpdateLayout();
        assert("an unpinned unavailable GPU recovers to fresh device evidence", activityDevices["GPU"] == gpu && selectedTrend.EndsWith("|" + gpu, StringComparison.Ordinal), "The live category and selected chart recover after an initial provider failure without requiring a manual device choice.");
        assert("unavailable GPU identity is never assigned a hardware name", DeviceLabel("GPU", "gpu:unavailable", vm.Engine.Readings) == "GPU readings unavailable", "A provider-wide placeholder stays distinct from every discovered GPU identity.");
        activityDevices["GPU"] = "gpu:unavailable"; pinnedActivityDevices.Add("GPU"); RefreshVisible();
        assert("explicit unavailable GPU selection stays pinned", activityDevices["GPU"] == "gpu:unavailable" && selectedTrend.EndsWith("|gpu:unavailable", StringComparison.Ordinal), "Automatic recovery does not overwrite the user's deliberate device selection.");

        testClock.Advance(1); vm.Engine.Accept(new([Reading("disk.active", "disk:Demo A", 10, "%"), Reading("disk.active", "disk:Demo B", 98, "%"), Reading("disk.latency", "disk:Demo B", 75, "ms")], []));
        activityDevices["Disk"] = "disk:Demo A"; pinnedActivityDevices.Add("Disk");
        testClock.Advance(9); // The retained condition must stay unknown after its confirming samples expire.
        var diskFinding = new Finding("disk:disk:Demo B", "Demo disk pressure", "Exact Demo B pressure evidence", Severity.Warning, "Activity", clock.UtcNow, true);
        vm.Engine.RestoreUnknownFindings([diskFinding]); OpenFinding(diskFinding); UpdateLayout();
        string visible = string.Join("\n", VisualDescendants<TextBlock>(content).Where(t => t.IsVisible).Select(t => t.Text));
        assert("disk finding opens its exact device with evidence and unknown state", activityCategory == "Disk" && activityDevices["Disk"] == "disk:Demo B" && selectedTrend == "disk.active|disk:Demo B" && visible.Contains(diskFinding.Evidence) && visible.Contains("current status unknown"), "A warning for diskB overrides the prior diskA selection using its exact finding identity.");
        var retained = new Finding("critical:gpu:Demo absent:thermal.critical", "Demo retained thermal limit", "Retained exact device evidence", Severity.Critical, "Devices", clock.UtcNow, true);
        vm.Engine.RestoreUnknownFindings([retained]); OpenFinding(retained); UpdateLayout();
        assert("retained finding opens the original device without a current metric", activityDevices["GPU"] == "gpu:Demo absent" && selectedTrend == "gpu.temperature|gpu:Demo absent" && VisualDescendants<TrendChart>(content).Single().Points.Count == 0, "A retained thermal finding can open its unavailable device without falling back to another GPU or requiring the original sample.");

        const string memory = "Demo interaction RAM";
        activityCategory = "Memory"; activityDevices["Memory"] = memory; pinnedActivityDevices.Add("Memory"); activityMetrics.Remove("Memory");
        void FeedMemory(double? available, ReadingQuality quality = ReadingQuality.Good)
        {
            testClock.Advance(1);
            vm.Engine.Accept(new([Reading("memory.availablePercent", memory, available, "%", quality), Reading("memory.available", memory, available * 10000, "bytes", quality), Reading("memory.total", memory, 1_000_000, "bytes")], []));
            RefreshVisible(); UpdateLayout();
        }
        string MemoryTile() => string.Join(" ", VisualDescendants<TextBlock>(VisualDescendants<Button>(content).Single(b => AutomationProperties.GetName(b) == "Memory section")).Select(t => t.Text));
        FeedMemory(60); Navigate("Activity"); UpdateLayout();
        var memoryChart = VisualDescendants<TrendChart>(content).Single();
        assert("RAM defaults to utilization in the category metric and chart", MemoryTile().Contains("40%") && MemoryTile().Contains("utilization")
            && selectedTrend == "memory.availablePercent|" + memory && memoryChart.Unit == "%" && memoryChart.FixedMaximum == 100 && memoryChart.Points.Last().Value == 40
            && VisualDescendants<Button>(content).Any(b => AutomationProperties.GetName(b) == "Memory · Utilization"),
            "A 60% available source displays 40% used consistently while retaining its canonical acquisition identity.");
        var memoryDetails = VisualDescendants<Expander>(content).Single(); memoryDetails.IsExpanded = true; RefreshVisible(); UpdateLayout();
        var memoryRows = VisualDescendants<DataGrid>(content).Single().Items.Cast<ActivityReadingDetail>().ToArray();
        assert("RAM details preserve original available-memory evidence", memoryRows.Any(r => r.Label == "Utilization" && r.Value == "40%")
            && memoryRows.Any(r => r.Label == "Available (%)" && r.Value == "60%") && memoryRows.Any(r => r.Label == "Available")
            && vm.Engine.Readings.Single(r => r.Sample.Key == "memory.availablePercent" && r.Sample.DeviceId == memory).Sample.Value == 60,
            "The display complement does not rewrite pressure inputs, available bytes, source percentage or stored identity.");
        memoryDetails.IsExpanded = false; FeedMemory(25, ReadingQuality.Partial);
        assert("RAM utilization preserves partial coverage", MemoryTile().Contains("75%") && MemoryTile().Contains("Partial") && memoryChart.Points.Last().Value == 75,
            "A partial available-memory sample remains partial after conversion to utilization.");
        testClock.Advance(vm.Engine.Freshness.TotalSeconds + 1); RefreshVisible(); UpdateLayout();
        assert("stale RAM utilization hides the current number and keeps a chart gap", MemoryTile().Contains("—") && MemoryTile().Contains("Stale") && memoryChart.Points.Last().Value is null
            && memoryChart.Points.Where(p => p.Value.HasValue).Select(p => p.Value).SequenceEqual(new double?[] { 40, 75 }),
            "Expiry does not turn missing availability into zero or 100% used; previous observed utilization remains historical evidence.");
        FeedMemory(null, ReadingQuality.Unavailable);
        assert("missing RAM source never becomes full utilization", MemoryTile().Contains("—") && MemoryTile().Contains("Unavailable") && memoryChart.Points.Last().Value is null,
            "Null source samples and engine gaps remain null under the display projection.");
        FeedMemory(100); bool empty = memoryChart.Points.Last().Value == 0 && MemoryTile().Contains("0%");
        FeedMemory(0);
        assert("RAM utilization handles exact bounds and fresh recovery", empty && memoryChart.Points.Last().Value == 100 && MemoryTile().Contains("100%") && !MemoryTile().Contains("Stale"),
            "100% available is 0% used; 0% available is 100% used, with currentness restored only by fresh evidence.");
        int sustained = vm.Preferences.SustainedSeconds;
        double availableThreshold = vm.Preferences.AvailableMemoryThresholdPercent;
        try
        {
            vm.Preferences.SustainedSeconds = 10; vm.Preferences.AvailableMemoryThresholdPercent = 10;
            for (int index = 0; index < 12; index++)
            {
                FeedMemory(1);
                vm.Engine.Accept(new([Reading("memory.pagesPerSecond", memory, 200, "pages/s")], []));
            }
            RefreshVisible();
            assert("RAM utilization leaves available-memory pressure detection intact", vm.Engine.Findings.Any(f => f.Id == "memory:" + memory)
                && vm.Engine.Readings.Single(r => r.Sample.Key == "memory.availablePercent" && r.Sample.DeviceId == memory).Sample.Value == 1 && MemoryTile().Contains("99%"),
                "Sustained low availability plus paging still raises the existing memory-pressure finding while the tile shows used percentage.");
        }
        finally { vm.Preferences.SustainedSeconds = sustained; vm.Preferences.AvailableMemoryThresholdPercent = availableThreshold; }
        await Task.CompletedTask;
    }
}
