using System.Collections.ObjectModel;
using System.Text.Json;
using PcDashboard.Core;

namespace PcDashboard.Infrastructure;

public sealed record VolumeCapacityObservation(DateTimeOffset CheckedUtc, long TotalBytes, long FreeBytes);
public sealed record VolumeCapacityHistory(string VolumeId, string Name, IReadOnlyList<VolumeCapacityObservation> Observations,
    bool SupportedIdentity, string? Notice)
{
    public VolumeCapacityObservation? Latest => Observations.Count == 0 ? null : Observations[^1];
    public VolumeCapacityObservation? Previous => Observations.Count < 2 ? null : Observations[^2];
    public long? FreeBytesChange => Previous is { } previous && Latest is { } latest ? latest.FreeBytes - previous.FreeBytes : null;
    public long? TotalBytesChange => Previous is { } previous && Latest is { } latest ? latest.TotalBytes - previous.TotalBytes : null;
}

/// <summary>Bounded observed capacity history. Construction and Read do not perform disk I/O; call Record on a worker.</summary>
public sealed class VolumeCapacityHistoryStore
{
    public const int RetentionDays = 30;
    public const int MaximumVolumes = 32;
    public const int MaximumSamplesPerVolume = 180;
    public const int MaximumFileBytes = 500 * 1024;
    private static readonly TimeSpan Cadence = TimeSpan.FromHours(1);
    private readonly object gate = new();
    private readonly IClock clock;
    private readonly Dictionary<string, StoredVolume> volumes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> acceptedTicks = new(StringComparer.OrdinalIgnoreCase);
    private bool loaded;
    private bool persistent;
    private string? notice = "Capacity history has not been loaded yet.";
    private sealed record Envelope(int Version, List<StoredVolume> Volumes);
    private sealed record StoredVolume(string Id, string Name, List<VolumeCapacityObservation> Observations);
    public string CachePath { get; }
    public bool IsPersistent { get { lock (gate) return persistent; } }
    public string? LastNotice { get { lock (gate) return notice; } }

    public VolumeCapacityHistoryStore(string dataDirectory, IClock? clock = null)
    {
        CachePath = Path.Combine(Path.GetFullPath(dataDirectory), "volume-capacity.json");
        this.clock = clock ?? new SystemClock();
    }

    public int Record(IEnumerable<VolumeInfo> observations)
    {
        lock (gate)
        {
            LoadOnce();
            int added = 0;
            foreach (var current in observations.Take(1024))
            {
                if (!TryVolumeId(current.Id, out var id)) continue;
                var now = clock.UtcNow;
                if (!Valid(current.TotalBytes, current.FreeBytes) || current.CheckedUtc > now || current.CheckedUtc < now.AddMinutes(-10)) continue;
                volumes.TryGetValue(id, out var prior);
                var latest = prior?.Observations.LastOrDefault();
                // Both clocks must advance. A wall-clock rollback cannot replace or refresh a prior observation.
                if (latest != null && current.CheckedUtc - latest.CheckedUtc < Cadence) continue;
                if (acceptedTicks.TryGetValue(id, out var accepted) && clock.Elapsed(accepted, clock.Timestamp) < Cadence) continue;
                if (prior == null)
                {
                    prior = new(id, Bound(current.Name, 128), []);
                    volumes.Add(id, prior);
                }
                else if (prior.Name != Bound(current.Name, 128))
                {
                    prior = prior with { Name = Bound(current.Name, 128) };
                    volumes[id] = prior;
                }
                prior.Observations.Add(new(current.CheckedUtc.ToUniversalTime(), current.TotalBytes, current.FreeBytes));
                acceptedTicks[id] = clock.Timestamp;
                added++;
            }
            bool trimmed = Trim();
            if (added > 0 || trimmed) Save();
            return added;
        }
    }

    public VolumeCapacityHistory Read(VolumeInfo volume)
    {
        lock (gate)
        {
            if (!TryVolumeId(volume.Id, out var id))
                return new(volume.Id, Bound(volume.Name, 128), Array.Empty<VolumeCapacityObservation>(), false,
                    "A verified Windows volume GUID is unavailable. Drive letters are not used as persistent identity.");
            var now = clock.UtcNow;
            var retained = volumes.TryGetValue(id, out var stored)
                ? stored.Observations.Where(x => x.CheckedUtc >= now.AddDays(-RetentionDays) && x.CheckedUtc <= now).ToArray()
                : Array.Empty<VolumeCapacityObservation>();
            bool future = stored?.Observations.Any(x => x.CheckedUtc > now) == true;
            string? detail = future ? "A stored timestamp is ahead of the current wall clock. Future-dated points are hidden and earlier observations cannot replace them." : notice;
            return new(id, Bound(volume.Name, 128), new ReadOnlyCollection<VolumeCapacityObservation>(retained), true, detail);
        }
    }

    public static bool TryVolumeId(string? value, out string normalized)
    {
        normalized = "";
        if (value == null || !value.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) || !value.EndsWith(@"}\", StringComparison.Ordinal)
            || value.Length != 49 || !Guid.TryParseExact(value.Substring(11, 36), "D", out var id) || id == Guid.Empty) return false;
        normalized = @"\\?\Volume{" + id.ToString("D") + @"}\";
        return true;
    }

    private void LoadOnce()
    {
        if (loaded) return;
        loaded = true;
        try
        {
            CheckPath();
            if (File.Exists(CachePath))
            {
                using var input = new FileStream(CachePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (input.Length > MaximumFileBytes) throw new InvalidDataException("Capacity history exceeds its file limit.");
                var envelope = JsonSerializer.Deserialize<Envelope>(input);
                if (envelope?.Version != 1 || envelope.Volumes == null || envelope.Volumes.Count > MaximumVolumes)
                    throw new InvalidDataException("Capacity history schema or volume bounds are unsupported.");
                var checkedVolumes = new Dictionary<string, StoredVolume>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in envelope.Volumes)
                {
                    if (item == null || !TryVolumeId(item.Id, out var id) || item.Name == null || item.Name.Length > 128 || item.Observations == null
                        || item.Observations.Count is 0 or > MaximumSamplesPerVolume || checkedVolumes.ContainsKey(id))
                        throw new InvalidDataException("Capacity history identity or sample bounds are invalid.");
                    DateTimeOffset? last = null;
                    foreach (var sample in item.Observations)
                    {
                        if (sample == null || !Valid(sample.TotalBytes, sample.FreeBytes) || sample.CheckedUtc == default
                            || last is { } earlier && sample.CheckedUtc - earlier < Cadence)
                            throw new InvalidDataException("Capacity history contains invalid observations.");
                        last = sample.CheckedUtc;
                    }
                    checkedVolumes.Add(id, item with { Id = id });
                }
                foreach (var (id, value) in checkedVolumes)
                {
                    volumes.Add(id, value);
                    if (value.Observations[^1].CheckedUtc > clock.UtcNow - Cadence) acceptedTicks[id] = clock.Timestamp;
                }
            }
            persistent = true;
            notice = null;
        }
        catch (Exception e) when (StorageFailure(e)) { Fallback(); }
    }

    private bool Trim()
    {
        bool changed = false;
        var cutoff = clock.UtcNow.AddDays(-RetentionDays);
        foreach (var volume in volumes.Values.ToArray())
        {
            changed |= volume.Observations.RemoveAll(x => x.CheckedUtc < cutoff) > 0;
            if (volume.Observations.Count > MaximumSamplesPerVolume)
            {
                volume.Observations.RemoveRange(0, volume.Observations.Count - MaximumSamplesPerVolume);
                changed = true;
            }
            if (volume.Observations.Count == 0) { volumes.Remove(volume.Id); acceptedTicks.Remove(volume.Id); changed = true; }
        }
        while (volumes.Count > MaximumVolumes)
        {
            var oldest = volumes.Values.MinBy(x => x.Observations[^1].CheckedUtc)!;
            volumes.Remove(oldest.Id); acceptedTicks.Remove(oldest.Id); changed = true;
        }
        return changed;
    }

    private void Save()
    {
        // The byte limit is independent of row counts and applies to in-memory fallback as well.
        byte[] bytes;
        while ((bytes = JsonSerializer.SerializeToUtf8Bytes(new Envelope(1, volumes.Values.OrderBy(x => x.Id).ToList()))).Length > MaximumFileBytes)
        {
            int pruneCount = Math.Max(1, (int)Math.Ceiling(volumes.Values.Sum(x => x.Observations.Count) * (1d - (double)MaximumFileBytes / bytes.Length)) + 1);
            for (int i = 0; i < pruneCount && volumes.Count > 0; i++)
            {
                var oldest = volumes.Values.MinBy(x => x.Observations[0].CheckedUtc)!;
                oldest.Observations.RemoveAt(0);
                if (oldest.Observations.Count == 0) { volumes.Remove(oldest.Id); acceptedTicks.Remove(oldest.Id); }
            }
        }
        if (!persistent) return;
        string temporary = CachePath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            CheckPath();
            Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
            CheckPath();
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { output.Write(bytes); output.Flush(true); }
            File.Move(temporary, CachePath, true);
        }
        catch (Exception e) when (StorageFailure(e)) { Fallback(); }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception e) when (StorageFailure(e)) { }
        }
    }

    private void CheckPath()
    {
        if (Directory.Exists(CachePath)) throw new IOException("Capacity cache path is a directory.");
        for (string? path = CachePath; path != null; path = Path.GetDirectoryName(path))
        {
            if ((File.Exists(path) || Directory.Exists(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Capacity cache cannot use a reparse point.");
        }
    }
    private void Fallback()
    {
        persistent = false;
        notice = "Capacity history is using bounded session memory only because its cache is unavailable or invalid. Existing cache files are preserved; new observations will not survive Quit.";
    }
    private static bool StorageFailure(Exception e) => e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or NotSupportedException or System.Security.SecurityException;
    private static bool Valid(long total, long free) => total > 0 && free >= 0 && free <= total;
    private static string Bound(string? value, int limit) => value == null ? "" : value[..Math.Min(value.Length, limit)];
}
