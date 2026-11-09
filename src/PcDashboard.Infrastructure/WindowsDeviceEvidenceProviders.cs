using System.Runtime.InteropServices;
using System.Text.Json;

namespace PcDashboard.Infrastructure;

public sealed record DriverInfo(string Name, string DeviceId, string Version, string Provider, string DriverDate,
    string DeviceClass, string OfficialSupportUrl, string Source, DateTimeOffset CheckedUtc, string SignatureStatus);

/// <summary>Manual inventory of display, network, storage, audio and USB signed-driver records.</summary>
public sealed class WindowsDriverInventoryProvider
{
    private readonly object sync = new();
    private Task<IReadOnlyList<DriverInfo>>? pending;
    public string LastStatus { get; private set; } = "Not checked";
    public async Task<IReadOnlyList<DriverInfo>> ReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task<IReadOnlyList<DriverInfo>> task;
        lock (sync) { if (pending == null || pending.IsCompleted) pending = Task.Run(Read); task = pending; }
        try
        {
            var result = await task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
            LastStatus = $"{result.Count} primary-class driver records. A signature record does not establish that an update is needed or safe for this PC.";
            return result;
        }
        catch (TimeoutException) { LastStatus = "Driver inventory timed out; existing query remains isolated. Retry later."; throw new InvalidOperationException(LastStatus); }
        catch (Exception e) when (e is COMException or UnauthorizedAccessException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        { LastStatus = "Driver inventory unavailable or access denied. Use Device Manager or Windows Update for supported device details."; throw new InvalidOperationException(LastStatus, e); }
    }
    private static IReadOnlyList<DriverInfo> Read()
    {
        var rows = WindowsInventoryProvider.WmiQuery(@"root\cimv2", "SELECT DeviceName,DeviceID,DriverVersion,DriverProviderName,DriverDate,DeviceClass,IsSigned FROM Win32_PnPSignedDriver WHERE DeviceClass='DISPLAY' OR DeviceClass='NET' OR DeviceClass='HDC' OR DeviceClass='SCSIADAPTER' OR DeviceClass='MEDIA' OR DeviceClass='USB'",
            ["DeviceName", "DeviceID", "DriverVersion", "DriverProviderName", "DriverDate", "DeviceClass", "IsSigned"]);
        return rows.Select(row => new DriverInfo(row["DeviceName"], row["DeviceID"], row["DriverVersion"], row["DriverProviderName"],
            WindowsInventoryProvider.ReadableWmiTime(row["DriverDate"]), row["DeviceClass"], OfficialDriverRoutes.ForProvider(row["DriverProviderName"]),
            "WMI Win32_PnPSignedDriver (read-only)", DateTimeOffset.UtcNow, "Windows record IsSigned: " + row["IsSigned"]))
            .OrderBy(x => x.DeviceClass).ThenBy(x => x.Name).ToArray();
    }
}

public static class OfficialDriverRoutes
{
    // Fixed verified vendor support pages; never generates model-specific downloads or passes device text into a URL.
    public static string ForProvider(string provider) => provider.Trim().ToUpperInvariant() switch
    {
        "NVIDIA" or "NVIDIA CORPORATION" => "https://www.nvidia.com/en-us/drivers/",
        "INTEL" or "INTEL CORPORATION" or "INTEL(R) CORPORATION" => "https://www.intel.com/content/www/us/en/download-center/home.html",
        "AMD" or "ADVANCED MICRO DEVICES, INC." or "ADVANCED MICRO DEVICES, INC" => "https://www.amd.com/en/support/download/drivers.html",
        _ => "ms-settings:windowsupdate"
    };
}

public sealed record HardwareEventSummary(string Provider, int EventId, int Count, DateTimeOffset LastUtc, string Level,
    string Source, string Interpretation);
public sealed record HardwareEventReport(IReadOnlyList<HardwareEventSummary> Events, DateTimeOffset CheckedUtc,
    bool Partial, string Coverage);

public sealed class WindowsEventSummaryProvider
{
    private readonly SemaphoreSlim gate = new(1, 1);
    public async Task<HardwareEventReport> ReadAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var document = await ReadOnlyWindowsCommands.RunAsync(WindowsQuery.RecentHardwareEvents, TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
            return Parse(document.RootElement);
        }
        finally { gate.Release(); }
    }
    public static HardwareEventReport Parse(JsonElement root)
    {
        if (!root.TryGetProperty("Items", out var items) || items.ValueKind != JsonValueKind.Array) throw new InvalidOperationException("Event response has no verified item list.");
        var rows = new List<HardwareEventSummary>();
        foreach (var item in items.EnumerateArray())
        {
            if (!item.TryGetProperty("EventId", out var id) || !id.TryGetInt32(out var eventId) || !item.TryGetProperty("Count", out var count) || !count.TryGetInt32(out var occurrences) || occurrences < 1
                || !DateTimeOffset.TryParse(ReadOnlyWindowsCommands.String(item, "LastUtc"), out var last)) throw new InvalidOperationException("An event record could not be verified.");
            string level = item.TryGetProperty("Level", out var severity) && severity.TryGetInt32(out var number) ? number switch
            { 1 => "Critical event", 2 => "Error event", 3 => "Warning event", _ => "Unspecified event" } : "Unspecified event";
            rows.Add(new(ReadOnlyWindowsCommands.String(item, "Provider"), eventId, occurrences, last, level, "Windows System event log · last 7 days",
                "Historical event evidence; not proof of a current fault. Review its context in Event Viewer."));
        }
        bool partial = root.TryGetProperty("Truncated", out var truncated) && truncated.ValueKind == JsonValueKind.True;
        if (!DateTimeOffset.TryParse(ReadOnlyWindowsCommands.String(root, "CheckedUtc"), out var checkedUtc)) throw new InvalidOperationException("Event acquisition time is unavailable.");
        return new(rows.OrderByDescending(x => x.LastUtc).ToArray(), checkedUtc, partial,
            "Selected WHEA, disk, display, storahci and stornvme warning/error/critical events in the last 7 days; at most 200 records. Messages, paths and document titles are not collected. " +
            (partial ? "The cap was reached; counts are partial." : "Absence of matching events is not a clean bill of health."));
    }
}
