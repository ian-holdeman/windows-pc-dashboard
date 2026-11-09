using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace PcDashboard.App;

public sealed partial class MainWindow
{
    /// <summary>Explicit bounded resource probe. It never saves tray opt-in or enables autostart.</summary>
    private async Task RunProfileAsync(string[] args)
    {
        string? Argument(string name)
        {
            int index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }
        string? mode = Argument("--profile-mode");
        if (mode is not ("minimized" or "tray")) throw new ArgumentException("Profile mode must be minimized or tray.");
        if (Argument("--data-dir") is null || Path.GetFullPath(dataDirectory).Equals(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PcDashboard"), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Profiling requires an explicit isolated --data-dir.");
        string output = Path.GetFullPath(Argument("--profile-output") ?? Path.Combine(dataDirectory, "profile-" + mode + ".json"));
        int requestedSeconds = int.TryParse(Argument("--profile-seconds"), out int parsed) ? Math.Clamp(parsed, 10, 1800) : 600;
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        Title = "PC Dashboard · resource profile · " + mode;
        notificationsSnoozedUntil = DateTimeOffset.MaxValue;
        if (mode == "tray") { vm.Preferences.MonitorInTray = true; Hide(); tray.Visible = true; }
        else WindowState = WindowState.Minimized;
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

        using var process = Process.GetCurrentProcess();
        process.Refresh();
        var watch = Stopwatch.StartNew();
        var initialCpu = process.TotalProcessorTime;
        var previousCpu = initialCpu;
        var initialIo = ReadProfileIo(process.Handle);
        double previousSeconds = 0;
        long initialDatabaseBytes = ProfileDatabaseBytes();
        var samples = new List<ProfilePoint>();
        bool cancelled = false;
        try
        {
            while (watch.Elapsed.TotalSeconds < requestedSeconds && !lifetime.IsCancellationRequested)
            {
                int delay = (int)Math.Clamp((requestedSeconds - watch.Elapsed.TotalSeconds) * 1000, 1, 5000);
                await Task.Delay(delay, lifetime.Token);
                process.Refresh();
                double seconds = watch.Elapsed.TotalSeconds;
                var cpu = process.TotalProcessorTime;
                var io = ReadProfileIo(process.Handle);
                samples.Add(new(seconds,
                    (cpu - previousCpu).TotalSeconds / Math.Max(0.001, seconds - previousSeconds) / Environment.ProcessorCount * 100,
                    process.PrivateMemorySize64 / 1048576d, process.WorkingSet64 / 1048576d,
                    io?.ReadBytes, io?.WriteBytes, IsVisible, WindowState == WindowState.Minimized,
                    vm.IsCollecting, vm.Engine.Readings.Count(reading => reading.IsCurrent)));
                previousCpu = cpu; previousSeconds = seconds;
            }
        }
        catch (OperationCanceledException) { cancelled = true; }
        finally
        {
            process.Refresh();
            var finalIo = ReadProfileIo(process.Handle);
            double elapsed = watch.Elapsed.TotalSeconds;
            double averageCpu = (process.TotalProcessorTime - initialCpu).TotalSeconds / Math.Max(elapsed, 0.001) / Environment.ProcessorCount * 100;
            int wrongModeSamples = samples.Count(sample => mode == "tray" ? sample.Visible : !sample.Minimized);
            var report = new
            {
                scenario = mode == "tray" ? "Legacy hidden WPF comparison mode with per-session tray opt-in; live collection continues" : "WPF main window minimized; live collection continues",
                profileMode = mode,
                completedUtc = DateTimeOffset.UtcNow,
                requestedSeconds,
                durationSeconds = elapsed,
                completed = !cancelled && elapsed >= requestedSeconds,
                modeStayedCorrect = wrongModeSamples == 0,
                wrongModeSamples,
                cadenceSeconds = 10,
                processCadenceSeconds = 20,
                measureIntervalSeconds = 5,
                normalizedAverageCpuPercent = averageCpu,
                averagePrivateMiB = samples.Count > 0 ? samples.Average(sample => sample.PrivateMiB) : (double?)null,
                peakSampledPrivateMiB = samples.Count > 0 ? samples.Max(sample => sample.PrivateMiB) : (double?)null,
                averageWorkingSetMiB = samples.Count > 0 ? samples.Average(sample => sample.WorkingSetMiB) : (double?)null,
                peakSampledWorkingSetMiB = samples.Count > 0 ? samples.Max(sample => sample.WorkingSetMiB) : (double?)null,
                readBytes = finalIo.HasValue && initialIo.HasValue ? finalIo.Value.ReadBytes - initialIo.Value.ReadBytes : (ulong?)null,
                writeBytes = finalIo.HasValue && initialIo.HasValue ? finalIo.Value.WriteBytes - initialIo.Value.WriteBytes : (ulong?)null,
                initialDatabaseBytes,
                finalDatabaseBytes = ProfileDatabaseBytes(),
                samples,
                ambientWorkload = "Natural development and user workload is uncontrolled. Profile-TrayComparison runs its two isolated scenarios sequentially, without an induced stress workload.",
                limitations = "Measures this WPF process only, including its in-process collector. Includes collection/inventory warm-up after mode switch. This is not an app-off baseline, controlled idle-power comparison or causal whole-system load attribution. Hidden/minimized chart repaint is suppressed by MainWindow.RefreshVisible; the one-second freshness watchdog continues. Tray opt-in was changed in memory only and not saved. No maintenance action or permanent system setting is part of profiling."
            };
            File.WriteAllText(output, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            Quit();
        }
    }

    private long ProfileDatabaseBytes()
    {
        try { string path = Path.Combine(dataDirectory, "dashboard.sqlite3"); return File.Exists(path) ? new FileInfo(path).Length : 0; }
        catch { return -1; }
    }
    private sealed record ProfilePoint(double ElapsedSeconds, double NormalizedCpuPercent, double PrivateMiB,
        double WorkingSetMiB, ulong? ReadBytes, ulong? WriteBytes, bool Visible, bool Minimized,
        bool Collecting, int FreshReadings);
    private static ProfileIo? ReadProfileIo(IntPtr process) => GetProcessIoCounters(process, out var counters) ? counters : null;
    [StructLayout(LayoutKind.Sequential)] private struct ProfileIo
    {
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
    }
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessIoCounters(IntPtr process, out ProfileIo counters);
}
