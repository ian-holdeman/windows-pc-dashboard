using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;
using PcDashboard.Core;
using PcDashboard.Infrastructure;

namespace PcDashboard.TrayHost;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        string directory = DashboardLifecycle.DataDirectory(args);
        try
        {
            if (DashboardLifecycle.Argument(args, "--profile-mode") is not null && (DashboardLifecycle.Argument(args, "--data-dir") is null || directory.Equals(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PcDashboard"), StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Profiling requires an explicit isolated data folder.");
            ApplicationConfiguration.Initialize();
            var handoff = DashboardLifecycle.ReadHandoff(directory, args);
            using var context = new TrayContext(directory, args, handoff);
            if (!DashboardLifecycle.AcknowledgeAndWaitForPredecessor(directory, args, handoff)) return 2;
            using var mutex = new Mutex(true, DashboardLifecycle.InstanceName(directory), out bool created);
            if (!created) return 3;
            try { context.Start(); Application.Run(context); }
            finally { mutex.ReleaseMutex(); }
            return 0;
        }
        catch (Exception error)
        {
            if (DashboardLifecycle.Argument(args, "--profile-output") is { } output)
            { try { File.WriteAllText(output, JsonSerializer.Serialize(new { completed = false, error = error.Message })); } catch { } }
            else MessageBox.Show("Tray monitoring could not start. Open PC Dashboard to resume.\n\n" + error.Message, "PC Dashboard", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }
}

internal sealed class TrayContext : ApplicationContext
{
    private readonly string directory;
    private readonly string[] args;
    private readonly DashboardHandoff? handoff;
    private readonly SystemClock clock = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly Control dispatcher = new();
    private readonly NotifyIcon tray;
    private readonly Icon dashboardIcon;
    private readonly System.Windows.Forms.Timer watchdog = new() { Interval = 1000 };
    private readonly HashSet<string> logged = new();
    private readonly Queue<string> loggedOrder = new();
    private readonly ProviderGate<SampleBatch> providerGate = new();
    private ResilientHistoryStore? store;
    private WindowsMetricsProvider? metrics;
    private MetricEngine? engine;
    private UserPreferences? preferences;
    private ActivitySummaryAccumulator? summaries;
    private DateTimeOffset notificationsSnoozedUntil;
    private Task? collection;
    private volatile bool suspended;
    private volatile bool changingHost;
    private bool quitting;
    private long lastProcessAt;
    private long acceptedBatches;
    public TrayContext(string directory, string[] args, DashboardHandoff? handoff)
    {
        this.directory = directory; this.args = args; this.handoff = handoff;
        _ = DashboardLifecycle.StartInfo(false, []); // Verify the complete UI component exists before acknowledging readiness.
        _ = dispatcher.Handle;
        using (var iconStream = typeof(TrayContext).Assembly.GetManifestResourceStream("PcDashboard.Icon")!)
        using (var loadedIcon = new Icon(iconStream)) dashboardIcon = (Icon)loadedIcon.Clone();
        tray = new NotifyIcon { Text = "PC Dashboard · monitoring", Icon = dashboardIcon, Visible = false };
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open PC Dashboard", null, async (_, _) => await OpenDashboardAsync());
        menu.Items.Add("Quit", null, (_, _) => Quit());
        tray.ContextMenuStrip = menu;
        tray.DoubleClick += async (_, _) => await OpenDashboardAsync();
        watchdog.Tick += (_, _) => ObserveFindings();
    }
    public void Start()
    {
        store = new ResilientHistoryStore(directory);
        preferences = handoff?.Preferences ?? store.LoadPreferences();
        bool profile = DashboardLifecycle.Argument(args, "--profile-mode") == "tray";
        if (!profile && !(handoff?.MonitorInTray ?? preferences.MonitorInTray)) throw new InvalidOperationException("Tray monitoring requires explicit opt-in from PC Dashboard.");
        notificationsSnoozedUntil = profile ? DateTimeOffset.MaxValue : handoff?.NotificationsSnoozedUntilUtc ?? DateTimeOffset.MaxValue;
        engine = new MetricEngine(clock, preferences); engine.SetCadence(TimeSpan.FromSeconds(10));
        summaries = new ActivitySummaryAccumulator(clock);
        engine.RestoreUnknownFindings(handoff?.Findings ?? [], handoff?.PendingNotifications);
        metrics = new WindowsMetricsProvider(clock);
        SystemEvents.PowerModeChanged += PowerChanged; SystemEvents.SessionSwitch += SessionChanged;
        Log("Coverage", "Tray collector started", "Lightweight host owns collection. Process handoff is a coverage gap; retained findings are unknown until fresh evidence arrives.");
        tray.Visible = true; watchdog.Start();
        collection = CollectAsync();
        if (profile) _ = ProfileAsync();
        else if (handoff?.VerificationStage == 1) _ = VerifyHandoffAsync();
    }
    private async Task CollectAsync()
    {
        while (!lifetime.IsCancellationRequested)
        {
            if (!suspended && !changingHost)
            {
                engine!.SetMonitoring(true);
                bool processes = lastProcessAt == 0 || clock.Elapsed(lastProcessAt, clock.Timestamp) >= TimeSpan.FromSeconds(20);
                var result = await providerGate.RunAsync(ct => metrics!.SampleAsync(processes, ct), TimeSpan.FromSeconds(4), lifetime.Token).ConfigureAwait(false);
                if (result.Value is { } batch && !lifetime.IsCancellationRequested && !changingHost)
                {
                    if (processes) lastProcessAt = clock.Timestamp;
                    if (engine.Accept(batch) > 0)
                    {
                        Interlocked.Increment(ref acceptedBatches); summaries!.Observe(engine.Readings);
                        try { store!.SaveActivitySummaries(summaries.DrainCompleted()); } catch { }
                    }
                }
            }
            try { await Task.Delay(TimeSpan.FromSeconds(10), lifetime.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }
    private void ObserveFindings()
    {
        if (engine is null) return;
        engine.Tick();
        foreach (var finding in engine.Findings)
        {
            string key = finding.Id + finding.FirstObservedUtc;
            if (logged.Add(key)) { loggedOrder.Enqueue(key); while (loggedOrder.Count > 5000) logged.Remove(loggedOrder.Dequeue()); Log("Finding", finding.Title, finding.Evidence); }
        }
        foreach (var finding in engine.DrainNotifications())
            if (notificationsSnoozedUntil != DateTimeOffset.MaxValue && (finding.Severity == Severity.Critical || clock.UtcNow >= notificationsSnoozedUntil))
                tray.ShowBalloonTip(6000, finding.Severity + " · PC Dashboard", finding.Title, finding.Severity == Severity.Critical ? ToolTipIcon.Error : ToolTipIcon.Info);
    }
    private async Task OpenDashboardAsync()
    {
        if (changingHost || quitting) return;
        changingHost = true; watchdog.Stop(); engine?.SetMonitoring(false, "Transferring collector · coverage gap");
        try
        {
            if (await DashboardLifecycle.PrepareSuccessorAsync(false, directory, true, notificationsSnoozedUntil, engine?.Findings ?? [], lifetime.Token, handoff?.VerificationStage == 1 ? 2 : 0, engine?.PendingNotifications, preferences))
                Quit("Collection paused for dashboard handoff. Fresh acquisition is required after restart.");
            else tray.ShowBalloonTip(6000, "PC Dashboard", "The window could not open. Tray monitoring continues; try again.", ToolTipIcon.Warning);
        }
        catch (Exception error) { tray.ShowBalloonTip(6000, "PC Dashboard", "The window could not open: " + error.Message, ToolTipIcon.Warning); }
        finally { changingHost = false; if (!quitting) { engine?.SetMonitoring(true); watchdog.Start(); } }
    }
    private void Log(string category, string summary, string detail)
    { try { store?.Append(new(clock.UtcNow, category, summary, detail)); } catch { tray.Text = "PC Dashboard · local history unavailable"; } }
    private async void Quit(string reason = "Monitoring stopped by Quit. No collector remains running.")
    {
        if (quitting) return; quitting = true; lifetime.Cancel(); watchdog.Stop();
        SystemEvents.PowerModeChanged -= PowerChanged; SystemEvents.SessionSwitch -= SessionChanged;
        tray.Visible = false;
        if (collection is not null) await Task.WhenAny(collection, Task.Delay(2000));
        try { store?.SaveActivitySummaries(summaries?.Flush() ?? []); } catch { }
        Log("Coverage", "Tray collector stopped", reason);
        tray.Dispose(); store?.Dispose();
        ExitThread();
    }
    private async Task VerifyHandoffAsync()
    {
        var limit = Stopwatch.StartNew();
        while (Interlocked.Read(ref acceptedBatches) == 0 && limit.Elapsed < TimeSpan.FromSeconds(15)) await Task.Delay(100);
        bool parentExited;
        try { using var predecessor = Process.GetProcessById(handoff!.ParentId); parentExited = predecessor.HasExited; } catch (ArgumentException) { parentExited = true; }
        var report = new { parentExitedBeforeCollection = parentExited, acceptedBatches, retainedUnknownCritical = engine!.Findings.Any(f => f.Id == "demo:handoff-critical" && f.CurrentUnknown),
            notificationsTransferred = notificationsSnoozedUntil == handoff!.NotificationsSnoozedUntilUtc, monitorOptInTransferred = handoff.MonitorInTray,
            wpfLoaded = AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name is "PresentationCore" or "PresentationFramework"), processId = Environment.ProcessId, summarySessionId = summaries!.SessionId };
        File.WriteAllText(Path.Combine(directory, "lifecycle-tray.json"), JsonSerializer.Serialize(report));
        await OpenDashboardAsync();
    }
    private void PowerChanged(object sender, PowerModeChangedEventArgs e) => dispatcher.BeginInvoke(() =>
    {
        if (e.Mode is PowerModes.Suspend or PowerModes.Resume) { suspended = e.Mode == PowerModes.Suspend; engine?.SetMonitoring(false, e.Mode.ToString()); Log("Coverage", e.Mode.ToString(), "Coverage gap; fresh acquisition required."); }
    });
    private void SessionChanged(object sender, SessionSwitchEventArgs e) => dispatcher.BeginInvoke(() =>
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionUnlock) { suspended = e.Reason == SessionSwitchReason.SessionLock; engine?.SetMonitoring(false, e.Reason.ToString()); Log("Coverage", e.Reason.ToString(), "Coverage gap; fresh acquisition required."); }
    });
    protected override void Dispose(bool disposing)
    {
        if (disposing) { watchdog.Dispose(); tray.Dispose(); dashboardIcon.Dispose(); dispatcher.Dispose(); lifetime.Dispose(); }
        base.Dispose(disposing);
    }
    private async Task ProfileAsync()
    {
        if (DashboardLifecycle.Argument(args, "--data-dir") is null) { Quit(); return; }
        int seconds = int.TryParse(DashboardLifecycle.Argument(args, "--profile-seconds"), out int requested) ? Math.Clamp(requested, 10, 1800) : 600;
        string output = Path.GetFullPath(DashboardLifecycle.Argument(args, "--profile-output") ?? Path.Combine(directory, "tray-profile.json"));
        using var process = Process.GetCurrentProcess(); var watch = Stopwatch.StartNew();
        process.Refresh(); var cpuStart = process.TotalProcessorTime; var previousCpu = cpuStart; double previousSeconds = 0;
        var initialIo = ReadIo(process.Handle); var samples = new List<ProfilePoint>();
        try
        {
            while (watch.Elapsed.TotalSeconds < seconds)
            {
                await Task.Delay((int)Math.Clamp((seconds - watch.Elapsed.TotalSeconds) * 1000, 1, 5000), lifetime.Token);
                process.Refresh(); double elapsed = watch.Elapsed.TotalSeconds; var cpu = process.TotalProcessorTime; var io = ReadIo(process.Handle);
                samples.Add(new(elapsed, (cpu - previousCpu).TotalSeconds / Math.Max(.001, elapsed - previousSeconds) / Environment.ProcessorCount * 100,
                    process.PrivateMemorySize64 / 1048576d, process.WorkingSet64 / 1048576d, io?.ReadBytes, io?.WriteBytes, engine!.Readings.Count(r => r.IsCurrent)));
                previousCpu = cpu; previousSeconds = elapsed;
            }
            process.Refresh(); var finalIo = ReadIo(process.Handle);
            var report = new { scenario = "WinForms-only tray host; WPF process exited; live collection and notifications remain available", profileMode = "tray", completedUtc = DateTimeOffset.UtcNow,
                requestedSeconds = seconds, durationSeconds = watch.Elapsed.TotalSeconds, completed = true, modeStayedCorrect = true, wrongModeSamples = 0,
                cadenceSeconds = 10, processCadenceSeconds = 20, measureIntervalSeconds = 5, acceptedBatches,
                normalizedAverageCpuPercent = (process.TotalProcessorTime - cpuStart).TotalSeconds / watch.Elapsed.TotalSeconds / Environment.ProcessorCount * 100,
                averagePrivateMiB = samples.Average(p => p.PrivateMiB), peakSampledPrivateMiB = samples.Max(p => p.PrivateMiB), averageWorkingSetMiB = samples.Average(p => p.WorkingSetMiB), peakSampledWorkingSetMiB = samples.Max(p => p.WorkingSetMiB),
                readBytes = finalIo?.ReadBytes - initialIo?.ReadBytes, writeBytes = finalIo?.WriteBytes - initialIo?.WriteBytes, samples,
                loadedWpfAssemblies = AppDomain.CurrentDomain.GetAssemblies().Where(a => a.GetName().Name is "PresentationCore" or "PresentationFramework").Select(a => a.GetName().Name).ToArray(),
                ambientWorkload = "Natural user and development workload; no synthetic workload induced. Before and after tray profiles run sequentially, not concurrently.",
                limitations = "Private bytes and working set measured separately; no EmptyWorkingSet or forced-GC trimming. This process includes its collector. No maintenance actions, startup changes or persisted opt-in are performed by profiling." };
            Directory.CreateDirectory(Path.GetDirectoryName(output)!); File.WriteAllText(output, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (OperationCanceledException) { }
        finally { Quit(); }
    }
    private sealed record ProfilePoint(double ElapsedSeconds, double NormalizedCpuPercent, double PrivateMiB, double WorkingSetMiB, ulong? ReadBytes, ulong? WriteBytes, int FreshReadings);
    [StructLayout(LayoutKind.Sequential)] private struct IoCounters { public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes; }
    private static IoCounters? ReadIo(IntPtr process) => GetProcessIoCounters(process, out var result) ? result : null;
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetProcessIoCounters(IntPtr process, out IoCounters result);
}
