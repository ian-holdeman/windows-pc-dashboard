using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using PcDashboard.Core;

namespace PcDashboard.Infrastructure;

public sealed record DriveReliabilityReading(string StableId, string Name, string DeviceId, string MediaType,
    long? SizeBytes, string Source, DateTimeOffset AcquiredUtc, ReadingQuality Quality,
    IReadOnlyDictionary<string, string> RawValues, string Comparison);
public sealed record DriveReliabilityReport(IReadOnlyList<DriveReliabilityReading> Drives, DateTimeOffset CheckedUtc,
    ReadingQuality Quality, string Status, bool FromCache, long AcquiredTicks);

/// <summary>Manual Windows storage-provider query, throttled to once per hour. Never opens a raw disk or changes device state.</summary>
public sealed class WindowsDriveReliabilityProvider
{
    private readonly object sync = new();
    private readonly IClock clock;
    private readonly string? cacheFile;
    private Task<DriveReliabilityReport>? pending;
    private DriveReliabilityReport? current;
    private Dictionary<string, DriveReliabilityReading> previous = [];
    private sealed record StoredEvidence(int Schema, Dictionary<string, DriveReliabilityReading> Devices);
    private const string Scope = @"root\Microsoft\Windows\Storage";
    private static readonly string[] CounterFields = ["DeviceId", "Temperature", "TemperatureMax", "Wear", "ReadErrorsTotal", "ReadErrorsCorrected", "ReadErrorsUncorrected", "WriteErrorsTotal", "WriteErrorsCorrected", "WriteErrorsUncorrected", "PowerOnHours", "StartStopCycleCount", "LoadUnloadCycleCount", "ReadLatencyMax", "WriteLatencyMax", "FlushLatencyMax"];

    public WindowsDriveReliabilityProvider(string? cacheDirectory = null, IClock? clock = null)
    {
        this.clock = clock ?? new SystemClock();
        if (cacheDirectory == null) return;
        cacheFile = Path.Combine(Path.GetFullPath(cacheDirectory), "drive-reliability-history.json");
        try
        {
            if (File.Exists(cacheFile) && new FileInfo(cacheFile).Length <= 512 * 1024)
            {
                var stored = JsonSerializer.Deserialize<StoredEvidence>(File.ReadAllText(cacheFile));
                if (stored is { Schema: 1, Devices: not null } && stored.Devices.Count <= 100)
                    previous = stored.Devices.Where(pair => pair.Value is not null && pair.Value.RawValues is not null && pair.Key == pair.Value.StableId)
                        .ToDictionary(pair => pair.Key, pair => pair.Value);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
    }

    public async Task<DriveReliabilityReport> ReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task<DriveReliabilityReport> task;
        lock (sync)
        {
            if (current != null && clock.Elapsed(current.AcquiredTicks, clock.Timestamp) < TimeSpan.FromHours(1)) return current with { FromCache = true };
            pending ??= Task.Run(ReadNative);
            task = pending;
        }
        try
        {
            var report = await task.WaitAsync(TimeSpan.FromSeconds(12), cancellationToken).ConfigureAwait(false);
            lock (sync) { current = report; pending = null; }
            return report;
        }
        catch (TimeoutException)
        {
            return new([], clock.UtcNow, ReadingQuality.Unavailable,
                "Windows storage reliability query exceeded 12 seconds. Its single worker remains isolated; no health conclusion is available. Retry later.", false, clock.Timestamp);
        }
    }

    private DriveReliabilityReport ReadNative()
    {
        try
        {
            var disks = WindowsInventoryProvider.WmiQuery(Scope,
                "SELECT DeviceId,UniqueId,SerialNumber,FriendlyName,Size,MediaType,HealthStatus FROM MSFT_PhysicalDisk",
                ["DeviceId", "UniqueId", "SerialNumber", "FriendlyName", "Size", "MediaType", "HealthStatus"]);
            IReadOnlyList<Dictionary<string, string>> counters = [];
            var perDeviceQuality = new Dictionary<string, ReadingQuality>();
            ReadingQuality counterQuality = ReadingQuality.Good;
            string counterNote = "";
            try { counters = WindowsInventoryProvider.WmiQuery(Scope, "SELECT " + string.Join(',', CounterFields) + " FROM MSFT_StorageReliabilityCounter", CounterFields); }
            catch (Exception e) when (e is COMException or UnauthorizedAccessException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
            {
                counterQuality = IsDenied(e) ? ReadingQuality.AccessDenied : ReadingQuality.Unsupported;
                counterNote = counterQuality == ReadingQuality.AccessDenied ? "Reliability counters were denied to this user." : "This Windows storage provider did not supply reliability counters.";
            }
            if (counters.Count == 0 && disks.Count > 0)
            {
                try
                {
                    using var associated = ReadOnlyWindowsCommands.RunAsync(WindowsQuery.StorageReliability, TimeSpan.FromSeconds(8), CancellationToken.None).GetAwaiter().GetResult();
                    var mapped = new List<Dictionary<string, string>>();
                    foreach (var item in associated.RootElement.GetProperty("Items").EnumerateArray())
                    {
                        string deviceId = ReadOnlyWindowsCommands.String(item, "DeviceId");
                        string quality = ReadOnlyWindowsCommands.String(item, "Quality");
                        perDeviceQuality[deviceId] = quality switch { "Good" => ReadingQuality.Good, "AccessDenied" or "2" => ReadingQuality.AccessDenied, "NotSupported" or "InvalidClass" => ReadingQuality.Unsupported, _ => ReadingQuality.Unavailable };
                        if (quality != "Good" || !item.TryGetProperty("Values", out var values)) continue;
                        var row = new Dictionary<string, string> { ["DeviceId"] = deviceId };
                        foreach (var property in values.EnumerateObject()) if (CounterFields.Contains(property.Name)) row[property.Name] = property.Value.ToString();
                        mapped.Add(row);
                    }
                    counters = mapped;
                    counterQuality = perDeviceQuality.Values.Any(x => x == ReadingQuality.AccessDenied) ? ReadingQuality.AccessDenied
                        : perDeviceQuality.Values.Any(x => x != ReadingQuality.Good) ? ReadingQuality.Partial : ReadingQuality.Good;
                    counterNote = counterQuality == ReadingQuality.AccessDenied ? "The Storage association provider denied reliability counters to this user. No elevation was attempted."
                        : counterQuality != ReadingQuality.Good ? "Some device reliability associations are unavailable." : "";
                }
                catch (Exception e) when (e is TimeoutException or InvalidOperationException or JsonException)
                { counterNote += " The bounded Storage association query could not complete."; }
            }
            var acquired = clock.UtcNow; var acquiredTicks = clock.Timestamp;
            var readings = new List<DriveReliabilityReading>();
            var identityCounts = disks.Select(d => StableIdentity(d.GetValueOrDefault("UniqueId"), d.GetValueOrDefault("SerialNumber"), d.GetValueOrDefault("FriendlyName")))
                .Where(id => id.Length > 0).GroupBy(id => id, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count());
            foreach (var disk in disks)
            {
                string id = StableIdentity(disk.GetValueOrDefault("UniqueId"), disk.GetValueOrDefault("SerialNumber"), disk.GetValueOrDefault("FriendlyName"));
                if (id.Length > 0 && identityCounts[id] > 1) id = "";
                var rows = counters.Where(row => row.GetValueOrDefault("DeviceId") == disk["DeviceId"]).ToArray();
                var raw = new Dictionary<string, string> { ["PhysicalDisk.HealthStatus (provider code)"] = disk["HealthStatus"] };
                if (rows.Length == 1)
                    foreach (var field in CounterFields.Where(x => x != "DeviceId"))
                        if (rows[0].TryGetValue(field, out var value) && value != "Unknown" && !string.IsNullOrWhiteSpace(value)) raw[field] = value;
                var ownQuality = perDeviceQuality.GetValueOrDefault(disk["DeviceId"], counterQuality);
                var quality = ownQuality != ReadingQuality.Good ? ownQuality : rows.Length != 1 || raw.Count == 1 ? ReadingQuality.Partial : ReadingQuality.Good;
                var observation = new DriveReliabilityReading(id, disk["FriendlyName"], disk["DeviceId"], disk["MediaType"] switch
                    { "3" => "HDD (provider-reported)", "4" => "SSD (provider-reported)", "5" => "SCM (provider-reported)", _ => "Unspecified by provider" },
                    long.TryParse(disk["Size"], out var size) && size >= 0 ? size : null,
                    "Windows Storage WMI / Get-StorageReliabilityCounter association; DeviceId equality", acquired, quality, raw, "");
                string comparison = id.Length == 0 ? "Stable identity unavailable; readings will not be compared across observations."
                    : previous.TryGetValue(id, out var prior) ? Compare(prior, observation) : "First observation of this stable device identity; no trend established.";
                if (rows.Length > 1) comparison += " Multiple counter records share this DeviceId; no ambiguous counters were attached.";
                if (rows.Length == 0) comparison += " No matching reliability record; health remains unknown.";
                readings.Add(observation with { Comparison = comparison });
            }
            var activeIds = readings.Where(x => x.StableId.Length > 0).Select(x => x.StableId).ToHashSet(StringComparer.Ordinal);
            int missing = previous.Keys.Count(id => !activeIds.Contains(id));
            foreach (var reading in readings.Where(x => x.StableId.Length > 0))
                if (reading.Quality == ReadingQuality.Good || !previous.ContainsKey(reading.StableId)) previous[reading.StableId] = reading;
            previous = previous.OrderByDescending(x => x.Value.AcquiredUtc).Take(100).ToDictionary(x => x.Key, x => x.Value);
            string persistenceNote = Persist();
            string status = $"{readings.Count} physical devices observed. Device-reported values only; unsupported values are unknown, not zero or healthy. " + counterNote +
                (missing > 0 ? $" {missing} prior device identities are absent; their current state is unknown." : "") + persistenceNote;
            return new(readings, acquired, counterQuality != ReadingQuality.Good ? counterQuality : readings.Any(x => x.Quality != ReadingQuality.Good) ? ReadingQuality.Partial : readings.Count == 0 ? ReadingQuality.Unsupported : ReadingQuality.Good, status, false, acquiredTicks);
        }
        catch (Exception e) when (e is COMException or UnauthorizedAccessException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or InvalidOperationException)
        {
            return new([], clock.UtcNow, IsDenied(e) ? ReadingQuality.AccessDenied : ReadingQuality.Unsupported,
                IsDenied(e) ? "Windows denied storage reliability access to this user. No elevation or raw-disk workaround was attempted; drive health remains unknown."
                    : "The Windows storage reliability provider is unavailable or unsupported. No driver was installed and no health conclusion is available.", false, clock.Timestamp);
        }
    }

    public static string StableIdentity(string? uniqueId, string? serial, string? model)
    {
        static bool Known(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Trim().Equals("Unknown", StringComparison.OrdinalIgnoreCase) && value.Trim().Any(ch => ch is not ('0' or ' ' or '-' or '_'));
        if (Known(uniqueId)) return "storage-unique:" + uniqueId!.Trim();
        return Known(serial) && Known(model) ? "storage-serial:" + serial!.Trim() + ":" + model!.Trim() : "";
    }
    public static string Compare(DriveReliabilityReading before, DriveReliabilityReading after)
    {
        if (before.StableId.Length == 0 || before.StableId != after.StableId) return "Different or unknown device identity; no counter comparison.";
        var evidence = new List<string>();
        foreach (var field in new[] { "ReadErrorsTotal", "ReadErrorsUncorrected", "WriteErrorsTotal", "WriteErrorsUncorrected" })
        {
            if (!before.RawValues.TryGetValue(field, out var first) || !after.RawValues.TryGetValue(field, out var second)
                || !ulong.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out var oldValue) || !ulong.TryParse(second, NumberStyles.None, CultureInfo.InvariantCulture, out var newValue)) continue;
            evidence.Add(newValue < oldValue ? $"{field} decreased {oldValue}→{newValue}; reset/rollover possible"
                : newValue == oldValue ? $"{field} unchanged at {newValue}" : $"{field} increased {oldValue}→{newValue}");
        }
        return evidence.Count == 0 ? "No comparable current error counters supplied; prior evidence is retained and current counter status is unknown."
            : string.Join("; ", evidence) + $". Prior acquisition: {before.AcquiredUtc.ToLocalTime():g}. These counters do not establish complete disk health.";
    }
    public static string UnitFor(string name) => name switch
    { "Temperature" or "TemperatureMax" => "°C", "Wear" => "% provider wear indicator", "PowerOnHours" => "hours", "ReadLatencyMax" or "WriteLatencyMax" or "FlushLatencyMax" => "ms", _ => "raw count/code" };
    private static bool IsDenied(Exception e) => e is UnauthorizedAccessException || unchecked((uint)e.HResult) is 0x80041003 or 0x80070005;
    private string Persist()
    {
        if (cacheFile == null) return "";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(cacheFile)!);
            string json = JsonSerializer.Serialize(new StoredEvidence(1, previous));
            if (EncodingLength(json) > 512 * 1024) return " Previous-observation cache exceeded its limit and was not written.";
            File.WriteAllText(cacheFile + ".tmp", json); File.Move(cacheFile + ".tmp", cacheFile, true); return "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return " Previous-observation cache could not be saved; current readings remain available."; }
    }
    private static int EncodingLength(string value) => System.Text.Encoding.UTF8.GetByteCount(value);
}
