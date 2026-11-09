namespace PcDashboard.Core;

public enum ReadingQuality { Good, Partial, Unavailable, Unsupported, AccessDenied, Stale }
public enum Severity { Information, Warning, Critical }
public sealed record MetricSample(string Key, string DeviceId, double? Value, string Unit,
    string Source, ReadingQuality Quality, DateTimeOffset AcquiredUtc, long AcquiredTicks,
    long Sequence, string? Detail = null);
public sealed record MetricDefinition(string Key, string Label, string Unit, double? Minimum,
    double? Maximum, TimeSpan Freshness, TimeSpan Timeout, TimeSpan DeliveryBudget);
public sealed record Finding(string Id, string Title, string Evidence, Severity Severity,
    string Destination, DateTimeOffset FirstObservedUtc, bool CurrentUnknown = false);
public sealed record ProcessReading(int Pid, long StartTimeTicks, string Name, double? CpuPercent,
    long WorkingSetBytes, string Attribution = "Private process identity; working sets can share pages");
public sealed record DeviceInfo(string Id, string Kind, string Name, string Details,
    string Source, ReadingQuality Quality, DateTimeOffset CheckedUtc);
public sealed record VolumeInfo(string Id, string Name, string Format, long TotalBytes, long FreeBytes,
    string Source, DateTimeOffset CheckedUtc);
public sealed record StartupEntry(string Id, string Name, string Command, string Publisher,
    string Scope, string Kind, string State, string Source);
public sealed record InstalledApp(string Id, string Name, string Version, string Publisher,
    string Architecture, string Source, string? UninstallCommand = null);
public sealed record UpdateCandidate(string Id, string Name, string InstalledVersion,
    string AvailableVersion, string Source, string Architecture, DateTimeOffset CheckedUtc,
    bool RestartControlled, bool MajorChange = false, bool AppInUse = false, string? InstallerEvidenceId = null);
public sealed record InventorySnapshot(IReadOnlyList<DeviceInfo> Devices, IReadOnlyList<VolumeInfo> Volumes,
    IReadOnlyList<StartupEntry> Startup, IReadOnlyList<InstalledApp> Apps,
    string OsDescription, string RestartStatus, string SecurityStatus, string UpdateStatus,
    DateTimeOffset CheckedUtc, IReadOnlyList<string> Limitations)
{
    public IReadOnlyList<SecurityStatusReading> SecurityChecks { get; init; } = [];
}
public sealed record SecurityStatusReading(string Category, string Status, ReadingQuality Quality,
    bool NeedsAttention, string Detail, DateTimeOffset CheckedUtc);
public sealed record SampleBatch(IReadOnlyList<MetricSample> Metrics, IReadOnlyList<ProcessReading> Processes);
public interface ISystemMetricsProvider { Task<SampleBatch> SampleAsync(bool includeProcesses, CancellationToken cancellationToken); }
public interface IInventoryProvider { Task<InventorySnapshot> ReadAsync(CancellationToken cancellationToken); }
public interface IUpdateProvider { Task<IReadOnlyList<UpdateCandidate>> CheckAsync(CancellationToken cancellationToken); }
public interface IClock { long Timestamp { get; } DateTimeOffset UtcNow { get; } TimeSpan Elapsed(long earlier, long later); }
public sealed class SystemClock : IClock
{
    public long Timestamp => System.Diagnostics.Stopwatch.GetTimestamp();
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    public TimeSpan Elapsed(long earlier, long later) => System.Diagnostics.Stopwatch.GetElapsedTime(earlier, later);
}
public sealed record HistoryEntry(DateTimeOffset TimestampUtc, string Category, string Summary, string Detail);
public sealed class UserPreferences
{
    public string Theme { get; set; } = "System";
    public string SizeUnits { get; set; } = "Binary";
    public bool MonitorInTray { get; set; }
    public int RetentionDays { get; set; } = 30;
    public double CpuThreshold { get; set; } = 90;
    public double AvailableMemoryThresholdPercent { get; set; } = 10;
    public int SustainedSeconds { get; set; } = 120;
    public List<string> ProtectedPaths { get; set; } = [];
    public List<string> HeldUpdates { get; set; } = [];
    public Dictionary<string, string> SkippedVersions { get; set; } = [];
}
public interface IHistoryStore : IDisposable
{
    void Append(HistoryEntry entry);
    IReadOnlyList<HistoryEntry> Read(string search = "", int limit = 250);
    UserPreferences LoadPreferences();
    void SavePreferences(UserPreferences preferences);
}
