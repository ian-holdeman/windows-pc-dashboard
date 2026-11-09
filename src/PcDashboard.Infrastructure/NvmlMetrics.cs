using System.Runtime.InteropServices;
using System.Text;
using PcDashboard.Core;

namespace PcDashboard.Infrastructure;

/// <summary>Loads the already-installed NVIDIA user-mode library from known absolute paths only.</summary>
internal sealed class NvmlMetrics : IDisposable
{
    private IntPtr library;
    private bool attempted;
    private bool disposed;
    private Task<IReadOnlyList<NativeMetric>>? pending;
    private readonly object sync = new();
    private Delegate0? shutdown;
    private CountDelegate? count;
    private HandleDelegate? getHandle;
    private TextDelegate? getName, getUuid;
    private UtilizationDelegate? utilization;
    private MemoryDelegate? memory;
    private UIntDelegate? power;
    private SelectorDelegate? temperature, clocks, threshold;
    private ReasonsDelegate? reasons;

    public IReadOnlyList<NativeMetric> Read()
    {
        lock (sync)
        {
            if (disposed) return Unavailable("GPU provider stopped");
            // At most one native query is outstanding. A hung driver never creates a thread per tick.
            if (pending is { IsCompleted: false }) return Unavailable("GPU query timed out; other counters continue");
            pending = Task.Run(ReadNative);
            if (!pending.Wait(TimeSpan.FromMilliseconds(350))) return Unavailable("GPU query exceeded its 350 ms budget");
            return pending.GetAwaiter().GetResult();
        }
    }

    private IReadOnlyList<NativeMetric> ReadNative()
    {
        try
        {
            if (!attempted) Initialize();
            if (library == IntPtr.Zero || count == null || getHandle == null || count(out var n) != 0)
                return Unavailable("An installed NVIDIA NVML provider was not available; other vendors and CPU temperature are unsupported", ReadingQuality.Unsupported);
            var result = new List<NativeMetric>();
            for (uint index = 0; index < Math.Min(n, 16); index++)
            {
                if (getHandle(index, out var device) != 0) continue;
                var uuid = new StringBuilder(128); var name = new StringBuilder(128);
                var hasUuid = getUuid != null && getUuid(device, uuid, (uint)uuid.Capacity) == 0;
                getName?.Invoke(device, name, (uint)name.Capacity);
                var id = hasUuid ? "gpu:" + uuid : "gpu:runtime-index:" + index;
                var label = name.Length > 0 ? name.ToString() : "NVIDIA adapter " + index;
                void Add(string key, double? value, string unit, string semantics) => result.Add(new(key, id, value, unit,
                    label + "; " + semantics, value.HasValue ? ReadingQuality.Good : ReadingQuality.Unsupported));
                Add("gpu.utilization", utilization != null && utilization(device, out var use) == 0 ? use.Gpu : null, "%", "NVML GPU busy time during its sample period; not a sum of engine counters");
                Add("gpu.memory.used", memory != null && memory(device, out var mem) == 0 ? mem.Used : null, "bytes", "Device framebuffer usage; unavailable on some WDDM drivers");
                uint temp = 0;
                var hasTemp = temperature != null && temperature(device, 0, out temp) == 0;
                Add("gpu.temperature", hasTemp ? temp : null, "°C", "GPU temperature sensor");
                Add("gpu.power", power != null && power(device, out var watts) == 0 ? watts / 1000d : null, "W", "NVML device power reading; sampling semantics depend on device");
                Add("gpu.clock", clocks != null && clocks(device, 0, out var mhz) == 0 ? mhz : null, "MHz", "Current graphics clock, not CPU effective clock");
                ulong reason = 0;
                var hasReason = reasons != null && reasons(device, out reason) == 0;
                var thermalThrottle = hasReason && (reason & 0x60UL) != 0;
                uint limit = 0;
                var hasLimit = threshold != null && threshold(device, 1, out limit) == 0 && limit > 0;
                if (hasReason || hasTemp && hasLimit)
                    Add("thermal.critical", thermalThrottle || hasTemp && hasLimit && temp >= limit ? 1 : 0, "flag",
                        hasLimit ? $"Device-reported slowdown limit {limit} °C; explicit thermal throttle flags 0x20/0x40" : "Explicit device thermal-throttle flags; temperature limit unavailable");
            }
            return result.Count == 0 ? Unavailable("No NVML-compatible device found", ReadingQuality.Unsupported) : result;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or SEHException or InvalidOperationException)
        { return Unavailable("The installed GPU provider could not return readings"); }
    }

    private void Initialize()
    {
        attempted = true;
        var paths = new[]
        {
            Path.Combine(Environment.SystemDirectory, "nvml.dll"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", "nvml.dll")
        };
        foreach (var path in paths) if (File.Exists(path) && NativeLibrary.TryLoad(path, out library)) break;
        if (library == IntPtr.Zero) return;
        var init = Get<Delegate0>("nvmlInit_v2");
        if (init == null || init() != 0) { NativeLibrary.Free(library); library = IntPtr.Zero; return; }
        shutdown = Get<Delegate0>("nvmlShutdown");
        count = Get<CountDelegate>("nvmlDeviceGetCount_v2");
        getHandle = Get<HandleDelegate>("nvmlDeviceGetHandleByIndex_v2");
        getName = Get<TextDelegate>("nvmlDeviceGetName");
        getUuid = Get<TextDelegate>("nvmlDeviceGetUUID");
        utilization = Get<UtilizationDelegate>("nvmlDeviceGetUtilizationRates");
        memory = Get<MemoryDelegate>("nvmlDeviceGetMemoryInfo");
        power = Get<UIntDelegate>("nvmlDeviceGetPowerUsage");
        temperature = Get<SelectorDelegate>("nvmlDeviceGetTemperature");
        clocks = Get<SelectorDelegate>("nvmlDeviceGetClockInfo");
        threshold = Get<SelectorDelegate>("nvmlDeviceGetTemperatureThreshold");
        reasons = Get<ReasonsDelegate>("nvmlDeviceGetCurrentClocksThrottleReasons");
    }
    private T? Get<T>(string export) where T : Delegate => NativeLibrary.TryGetExport(library, export, out var address) ? Marshal.GetDelegateForFunctionPointer<T>(address) : null;
    private static IReadOnlyList<NativeMetric> Unavailable(string message, ReadingQuality quality = ReadingQuality.Unavailable) =>
        [new("gpu.utilization", "gpu:unavailable", null, "%", message, quality)];
    public void Dispose()
    {
        lock (sync)
        {
            disposed = true;
            // Never unload a DLL with a native query in flight. The OS reclaims it at process exit.
            if (pending is { IsCompleted: false }) return;
            if (library != IntPtr.Zero) { shutdown?.Invoke(); NativeLibrary.Free(library); library = IntPtr.Zero; }
        }
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Delegate0();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int CountDelegate(out uint count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int HandleDelegate(uint index, out IntPtr device);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)] private delegate int TextDelegate(IntPtr device, StringBuilder text, uint size);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int UtilizationDelegate(IntPtr device, out Utilization value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int MemoryDelegate(IntPtr device, out Memory value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int UIntDelegate(IntPtr device, out uint value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SelectorDelegate(IntPtr device, uint selector, out uint value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ReasonsDelegate(IntPtr device, out ulong value);
    [StructLayout(LayoutKind.Sequential)] private struct Utilization { public uint Gpu, Memory; }
    [StructLayout(LayoutKind.Sequential)] private struct Memory { public ulong Total, Free, Used; }
}
