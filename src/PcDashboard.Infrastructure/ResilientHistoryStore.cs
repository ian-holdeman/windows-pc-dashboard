using PcDashboard.Core;

namespace PcDashboard.Infrastructure;

/// <summary>Keeps monitoring usable when local persistence fails. Notices explicitly distinguish memory from disk.</summary>
public sealed partial class ResilientHistoryStore : IHistoryStore, IActivitySummaryStore
{
    private readonly object gate = new();
    private SqliteHistoryStore? persistent;
    private readonly Queue<HistoryEntry> recent = new();
    private UserPreferences preferences = new();
    private bool disposed;
    public string? LastNotice { get; private set; }
    public bool IsPersistent { get { lock (gate) return persistent is not null; } }

    public ResilientHistoryStore(string directory)
    {
        try
        {
            persistent = new(directory);
            LastNotice = persistent.RecoveryNotice;
        }
        catch (Exception exception) { FallBack(exception); }
    }

    public void Append(HistoryEntry entry)
    {
        lock (gate)
        {
            EnsureOpen();
            recent.Enqueue(entry with { Category = Bound(entry.Category, 80), Summary = Bound(entry.Summary, 500), Detail = Bound(entry.Detail, 4000) });
            Trim();
            TrimActivity();
            try { persistent?.Append(entry); }
            catch (Exception exception) { FallBack(exception); }
        }
    }

    public IReadOnlyList<HistoryEntry> Read(string search = "", int limit = 250)
    {
        lock (gate)
        {
            EnsureOpen();
            try { if (persistent is not null) return persistent.Read(search, limit); }
            catch (Exception exception) { FallBack(exception); }
            Trim();
            TrimActivity();
            return recent.Reverse().Where(e => $"{e.Category} {e.Summary} {e.Detail}".Contains(search, StringComparison.OrdinalIgnoreCase))
                .Take(Math.Clamp(limit, 1, SqliteHistoryStore.MaximumEntries)).ToArray();
        }
    }

    public UserPreferences LoadPreferences()
    {
        lock (gate)
        {
            EnsureOpen();
            try
            {
                if (persistent is not null)
                {
                    preferences = persistent.LoadPreferences();
                    if (persistent.RecoveryNotice is not null) LastNotice = persistent.RecoveryNotice;
                }
            }
            catch (Exception exception) { FallBack(exception); }
            return Clone(preferences);
        }
    }

    public void SavePreferences(UserPreferences value)
    {
        lock (gate)
        {
            EnsureOpen();
            preferences = Clone(value);
            try { persistent?.SavePreferences(preferences); }
            catch (Exception exception) { FallBack(exception); }
            Trim();
            TrimActivity();
        }
    }

    private void FallBack(Exception exception)
    {
        try { persistent?.Dispose(); } catch { /* The broken cache is never rewritten as part of fallback. */ }
        persistent = null;
        string reason = exception switch
        {
            UnauthorizedAccessException => "access denied",
            IOException => "storage unavailable",
            DllNotFoundException or EntryPointNotFoundException => "Windows SQLite unavailable",
            _ => "cache unavailable"
        };
        LastNotice = $"Local storage: {reason}. This session uses memory only; new history and preference changes will not survive Quit. Existing files are preserved.";
    }
    private void Trim()
    {
        while (recent.Count > SqliteHistoryStore.MaximumEntries) recent.Dequeue();
        DateTimeOffset cutoff = DateTimeOffset.UtcNow.AddDays(-Math.Clamp(preferences.RetentionDays, 1, 365));
        // Entries normally arrive in order; also remove backdated records supplied by imported fixtures.
        if (recent.Any(e => e.TimestampUtc < cutoff))
        {
            var retained = recent.Where(e => e.TimestampUtc >= cutoff).ToArray(); recent.Clear();
            foreach (var entry in retained) recent.Enqueue(entry);
        }
    }
    private static UserPreferences Clone(UserPreferences source) => new()
    {
        Theme = source.Theme is "Light" or "Dark" or "System" ? source.Theme : "System",
        SizeUnits = source.SizeUnits is "Binary" or "Decimal" ? source.SizeUnits : "Binary",
        MonitorInTray = source.MonitorInTray,
        RetentionDays = Math.Clamp(source.RetentionDays, 1, 365),
        CpuThreshold = double.IsFinite(source.CpuThreshold) ? Math.Clamp(source.CpuThreshold, 50, 100) : 90,
        AvailableMemoryThresholdPercent = double.IsFinite(source.AvailableMemoryThresholdPercent) ? Math.Clamp(source.AvailableMemoryThresholdPercent, 1, 30) : 10,
        SustainedSeconds = Math.Clamp(source.SustainedSeconds, 10, 1800),
        ProtectedPaths = source.ProtectedPaths?.ToList() ?? [],
        HeldUpdates = source.HeldUpdates?.ToList() ?? [],
        SkippedVersions = source.SkippedVersions is null ? [] : new(source.SkippedVersions)
    };
    private static string Bound(string? value, int limit) => value is null ? "" : value[..Math.Min(value.Length, limit)];
    private void EnsureOpen() { if (disposed) throw new ObjectDisposedException(nameof(ResilientHistoryStore)); }
    public void Dispose() { lock (gate) { if (disposed) return; try { persistent?.Dispose(); } finally { persistent = null; disposed = true; } } }
}
