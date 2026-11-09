using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using PcDashboard.Core;

namespace PcDashboard.Infrastructure;

/// <summary>Read-only native counters. No shell, service, elevated access or background scanning.</summary>
public sealed class WindowsMetricsProvider : ISystemMetricsProvider, IDisposable
{
    private readonly IClock clock;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly PdhMetrics pdh = new();
    private readonly NvmlMetrics gpu = new();
    private readonly Dictionary<string, (long Received, long Sent, long Tick)> networks = [];
    private readonly Dictionary<(int Pid, long Start), (double Cpu, long Tick)> processes = [];
    private (ulong Idle, ulong Kernel, ulong User)? lastCpu;
    private long sequence;
    private long? lastSampleTick;
    private bool disposed;
    public WindowsMetricsProvider(IClock? clock = null) => this.clock = clock ?? new SystemClock();

    public async Task<SampleBatch> SampleAsync(bool includeProcesses, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return await Task.Run(() => Sample(includeProcesses, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    private SampleBatch Sample(bool includeProcesses, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (lastSampleTick.HasValue && clock.Elapsed(lastSampleTick.Value, clock.Timestamp) > TimeSpan.FromSeconds(30))
        {
            // Do not present a rate spanning a sleep/collection gap as an ordinary live interval.
            lastCpu = null; networks.Clear(); processes.Clear(); pdh.ResetBaseline();
        }
        lastSampleTick = clock.Timestamp;
        var samples = new List<MetricSample>();
        var seq = Interlocked.Increment(ref sequence);
        void Add(string key, double? value, string unit, string source, string id = "system", string? detail = null,
            ReadingQuality quality = ReadingQuality.Good) => samples.Add(new(key, id, value, unit, source,
                value.HasValue ? quality : quality == ReadingQuality.Good ? ReadingQuality.Unavailable : quality,
                clock.UtcNow, clock.Timestamp, seq, detail));

        if (Native.GetSystemTimes(out var idle, out var kernel, out var user))
        {
            double? load = null;
            if (lastCpu is { } previous && kernel >= previous.Kernel && user >= previous.User && idle >= previous.Idle)
            {
                var elapsed = (kernel - previous.Kernel) + (user - previous.User);
                var idleDelta = idle - previous.Idle;
                if (elapsed > 0 && idleDelta <= elapsed) load = 100d * (elapsed - idleDelta) / elapsed;
            }
            lastCpu = (idle, kernel, user);
            Add("cpu.utilization", load, "%", "GetSystemTimes", detail: load.HasValue ? "CPU time across logical processors; not effective clock" : "Waiting for a second counter sample");
        }
        else Add("cpu.utilization", null, "%", "GetSystemTimes", detail: "Windows did not return CPU counters");

        var memory = new Native.MemoryStatus { Length = (uint)Marshal.SizeOf<Native.MemoryStatus>() };
        if (Native.GlobalMemoryStatusEx(ref memory))
        {
            Add("memory.available", memory.AvailablePhysical, "bytes", "GlobalMemoryStatusEx");
            Add("memory.total", memory.TotalPhysical, "bytes", "GlobalMemoryStatusEx");
            Add("memory.availablePercent", memory.TotalPhysical == 0 ? null : 100d * memory.AvailablePhysical / memory.TotalPhysical, "%", "GlobalMemoryStatusEx");
        }
        else foreach (var key in new[] { "memory.available", "memory.total", "memory.availablePercent" })
            Add(key, null, key.EndsWith("Percent") ? "%" : "bytes", "GlobalMemoryStatusEx");
        var perf = new Native.PerformanceInfo { Size = (uint)Marshal.SizeOf<Native.PerformanceInfo>() };
        if (Native.GetPerformanceInfo(ref perf, perf.Size))
        {
            Add("memory.commit", (double)perf.CommitTotal * (double)perf.PageSize, "bytes", "GetPerformanceInfo", detail: "System committed virtual memory");
            Add("memory.commitLimit", (double)perf.CommitLimit * (double)perf.PageSize, "bytes", "GetPerformanceInfo");
        }
        else
        {
            Add("memory.commit", null, "bytes", "GetPerformanceInfo");
            Add("memory.commitLimit", null, "bytes", "GetPerformanceInfo");
        }
        token.ThrowIfCancellationRequested();
        foreach (var item in pdh.Read()) Add(item.Key, item.Value, item.Unit, "Windows PDH", item.Id, item.Detail, item.Quality);
        try
        {
            var active = new HashSet<string>();
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback || adapter.OperationalStatus != OperationalStatus.Up) continue;
                active.Add(adapter.Id);
                try
                {
                    var stats = adapter.GetIPStatistics();
                    var now = clock.Timestamp;
                    double? receive = null, send = null;
                    if (networks.TryGetValue(adapter.Id, out var previous))
                    {
                        var seconds = clock.Elapsed(previous.Tick, now).TotalSeconds;
                        if (seconds > 0 && stats.BytesReceived >= previous.Received && stats.BytesSent >= previous.Sent)
                        { receive = (stats.BytesReceived - previous.Received) / seconds; send = (stats.BytesSent - previous.Sent) / seconds; }
                    }
                    networks[adapter.Id] = (stats.BytesReceived, stats.BytesSent, now);
                    Add("network.receive", receive, "B/s", "NetworkInterface.GetIPStatistics", "network:" + adapter.Id, adapter.Name + "; interface total, not app attribution");
                    Add("network.send", send, "B/s", "NetworkInterface.GetIPStatistics", "network:" + adapter.Id, adapter.Name + "; interface total, not app attribution");
                }
                catch (NetworkInformationException) { Add("network.receive", null, "B/s", "NetworkInterface.GetIPStatistics", "network:" + adapter.Id, "Interface counters unavailable"); }
            }
            foreach (var id in networks.Keys.Where(id => !active.Contains(id)).ToArray()) networks.Remove(id);
            if (active.Count == 0) Add("network.receive", null, "B/s", "NetworkInterface", "network:none", "No active non-loopback interface");
        }
        catch (NetworkInformationException) { Add("network.receive", null, "B/s", "NetworkInterface", "network:none", "Interface inventory unavailable"); }
        foreach (var item in gpu.Read()) Add(item.Key, item.Value, item.Unit, "NVIDIA NVML", item.Id, item.Detail, item.Quality);
        return new(samples, includeProcesses ? ReadProcesses(token) : []);
    }

    private IReadOnlyList<ProcessReading> ReadProcesses(CancellationToken token)
    {
        var result = new List<ProcessReading>();
        var seen = new HashSet<(int Pid, long Start)>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var identity = (process.Id, process.StartTime.ToUniversalTime().Ticks);
                    var cpu = process.TotalProcessorTime.TotalSeconds;
                    var now = clock.Timestamp;
                    double? percent = null;
                    if (processes.TryGetValue(identity, out var previous))
                    {
                        var seconds = clock.Elapsed(previous.Tick, now).TotalSeconds;
                        if (seconds > 0 && cpu >= previous.Cpu) percent = Math.Clamp((cpu - previous.Cpu) / seconds / Environment.ProcessorCount * 100, 0, 100);
                    }
                    processes[identity] = (cpu, now); seen.Add(identity);
                    result.Add(new(process.Id, identity.Item2, process.ProcessName, percent, process.WorkingSet64,
                        "PID + start time; CPU normalized to all logical processors; working sets may share pages"));
                }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { }
            }
        }
        foreach (var id in processes.Keys.Where(id => !seen.Contains(id)).ToArray()) processes.Remove(id);
        return result.OrderByDescending(p => p.CpuPercent ?? 0).ThenByDescending(p => p.WorkingSetBytes).Take(300).ToArray();
    }

    public void Dispose() { disposed = true; pdh.Dispose(); gpu.Dispose(); }

    private static class Native
    {
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
        [DllImport("psapi.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetPerformanceInfo(ref PerformanceInfo info, uint size);
        [StructLayout(LayoutKind.Sequential)] internal struct MemoryStatus
        { public uint Length, MemoryLoad; public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual; }
        [StructLayout(LayoutKind.Sequential)] internal struct PerformanceInfo
        { public uint Size; public nuint CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache, KernelTotal, KernelPaged, KernelNonpaged, PageSize; public uint HandleCount, ProcessCount, ThreadCount; }
    }
}

internal sealed record NativeMetric(string Key, string Id, double? Value, string Unit, string? Detail = null, ReadingQuality Quality = ReadingQuality.Good);

internal sealed class PdhMetrics : IDisposable
{
    private IntPtr query;
    private readonly List<(string Key, string Unit, double Factor, IntPtr Handle)> counters = [];
    private bool first = true;
    private bool initialized;
    private Task<IReadOnlyList<NativeMetric>>? pending;
    private readonly object sync = new();
    private bool disposed;
    public void ResetBaseline() { lock (sync) first = true; }
    private void Initialize()
    {
        initialized = true;
        if (PdhOpenQuery(null, IntPtr.Zero, out query) != 0) return;
        Add("memory.pagesPerSecond", "pages/s", @"\Memory\Pages/sec");
        Add("disk.read", "B/s", @"\PhysicalDisk(*)\Disk Read Bytes/sec");
        Add("disk.write", "B/s", @"\PhysicalDisk(*)\Disk Write Bytes/sec");
        Add("disk.latency", "ms", @"\PhysicalDisk(*)\Avg. Disk sec/Transfer", 1000);
        Add("disk.active", "%", @"\PhysicalDisk(*)\% Idle Time", -1);
    }
    private void Add(string key, string unit, string path, double factor = 1)
    { if (PdhAddEnglishCounter(query, path, IntPtr.Zero, out var handle) == 0) counters.Add((key, unit, factor, handle)); }
    public IReadOnlyList<NativeMetric> Read()
    {
        lock (sync)
        {
            if (disposed || pending is { IsCompleted: false })
                return [new("disk.active", "disk:unavailable", null, "%", "Disk counter query is delayed; CPU and memory collection continue")];
            pending = Task.Run(ReadNative);
            if (!pending.Wait(TimeSpan.FromMilliseconds(350)))
                return [new("disk.active", "disk:unavailable", null, "%", "Disk counter query exceeded its 350 ms budget")];
            return pending.GetAwaiter().GetResult();
        }
    }
    private IReadOnlyList<NativeMetric> ReadNative()
    {
        if (!initialized) Initialize();
        var result = new List<NativeMetric>();
        if (query == IntPtr.Zero || PdhCollectQueryData(query) != 0)
            return [new("disk.active", "disk:unavailable", null, "%", "Performance counters unavailable", ReadingQuality.Unavailable)];
        if (first) { first = false; return [new("disk.active", "disk:baseline", null, "%", "Waiting for the next disk counter sample")]; }
        foreach (var counter in counters)
        {
            if (counter.Key.StartsWith("memory."))
            {
                var status = PdhGetFormattedCounterValue(counter.Handle, 0x200, out _, out var value);
                result.Add(new(counter.Key, "system", status == 0 && value.Status <= 1 ? value.Value : null, counter.Unit,
                    "Pages read from or written to disk; not all paging indicates pressure"));
                continue;
            }
            uint bytes = 0, count = 0;
            PdhGetFormattedCounterArray(counter.Handle, 0x200, ref bytes, ref count, IntPtr.Zero);
            if (bytes == 0 || bytes > 1024 * 1024) continue;
            var buffer = Marshal.AllocHGlobal((int)bytes);
            try
            {
                if (PdhGetFormattedCounterArray(counter.Handle, 0x200, ref bytes, ref count, buffer) != 0) continue;
                var size = Marshal.SizeOf<CounterItem>();
                for (var index = 0; index < count; index++)
                {
                    var item = Marshal.PtrToStructure<CounterItem>(IntPtr.Add(buffer, index * size));
                    var name = Marshal.PtrToStringUni(item.Name) ?? "unknown";
                    if (name == "_Total") continue;
                    var raw = counter.Factor == -1 ? Math.Clamp(100 - item.Value.Value, 0, 100) : item.Value.Value * counter.Factor;
                    result.Add(new(counter.Key, "disk:" + name, item.Value.Status <= 1 && double.IsFinite(raw) && raw >= 0 ? raw : null,
                        counter.Unit, "PhysicalDisk instance " + name + "; runtime mapping, not persistent device identity"));
                }
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        if (!result.Any(x => x.Key == "disk.active")) result.Add(new("disk.active", "disk:unavailable", null, "%", "No readable physical-disk performance counters"));
        return result;
    }
    public void Dispose()
    {
        lock (sync)
        {
            disposed = true;
            if (pending is { IsCompleted: false }) return;
            if (query != IntPtr.Zero) { PdhCloseQuery(query); query = IntPtr.Zero; }
        }
    }
    [StructLayout(LayoutKind.Sequential)] private struct CounterValue { public uint Status; public double Value; }
    [StructLayout(LayoutKind.Sequential)] private struct CounterItem { public IntPtr Name; public CounterValue Value; }
    [DllImport("pdh.dll", CharSet = CharSet.Unicode, EntryPoint = "PdhOpenQueryW")] private static extern uint PdhOpenQuery(string? source, IntPtr user, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode, EntryPoint = "PdhAddEnglishCounterW")] private static extern uint PdhAddEnglishCounter(IntPtr query, string path, IntPtr user, out IntPtr counter);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(IntPtr query);
    [DllImport("pdh.dll")] private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, out uint type, out CounterValue value);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode, EntryPoint = "PdhGetFormattedCounterArrayW")] private static extern uint PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint bytes, ref uint count, IntPtr items);
}
