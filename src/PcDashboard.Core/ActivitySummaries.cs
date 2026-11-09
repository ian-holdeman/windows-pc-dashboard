using System.Security.Cryptography;
using System.Text;

namespace PcDashboard.Core;

public sealed record ActivityMetricSummary(string Id, string SessionId, string Key, string DeviceId, string Source, string Unit,
    DateTimeOffset StartedUtc, DateTimeOffset EndedUtc, DateTimeOffset FirstObservedUtc, DateTimeOffset LastObservedUtc,
    int GoodSamples, int PartialSamples, int MissingSamples, double? Minimum, double? Maximum, double? Mean,
    double CoveredSeconds, double GapSeconds, string EndReason)
{
    public int NumericSamples => GoodSamples + PartialSamples;
    public int ObservedSamples => NumericSamples + MissingSamples;
    public string IdentityScope => "Collector session";
}

public interface IActivitySummaryStore
{
    void SaveActivitySummaries(IEnumerable<ActivityMetricSummary> summaries);
    IReadOnlyList<ActivityMetricSummary> ReadActivitySummaries(string? metricKey = null, string? deviceId = null, int limit = 500);
}

/// <summary>Sample statistics, not continuous monitoring or a time-weighted mean. No process details are accepted.</summary>
public sealed class ActivitySummaryAccumulator
{
    public const int MaximumSeries = 128;
    public const int MaximumPendingSummaries = 512;
    public static readonly TimeSpan BucketDuration = TimeSpan.FromMinutes(5);
    private readonly object gate = new();
    private readonly IClock clock;
    private readonly Dictionary<(string Key, string Device, string Source, string Unit), Series> series = new();
    private readonly Queue<ActivityMetricSummary> completed = new();
    private static readonly string[] AllowedPrefixes = ["cpu.", "memory.", "gpu.", "disk.", "network.", "thermal."];
    private long ordinal;
    public string SessionId { get; } = Guid.NewGuid().ToString("N");
    public int RejectedSamples { get; private set; }
    public int DroppedSummaries { get; private set; }
    private sealed class Series
    {
        public required MetricSample Last;
        public required TimeSpan LastFreshness;
        public bool LastNumeric;
        public Bucket? Active;
        public long? SealedStartTicks;
        public TimeSpan SealedDuration;
    }
    private sealed class Bucket(MetricSample sample)
    {
        public MetricSample First { get; } = sample;
        public MetricSample Last { get; set; } = sample;
        public int Good, Partial, Missing;
        public double? Minimum, Maximum, Mean;
        public double Covered;
    }
    public ActivitySummaryAccumulator(IClock clock) { this.clock = clock; }

    /// <summary>Call after MetricEngine.Accept with its Readings. Duplicate snapshots cannot add evidence.</summary>
    public void Observe(IEnumerable<MetricReading> acceptedReadings)
    {
        lock (gate)
        {
            foreach (var existing in series.Values)
                if (existing.Active is { } active && clock.Elapsed(active.First.AcquiredTicks, clock.Timestamp) >= BucketDuration + existing.LastFreshness)
                    Complete(existing, "Window complete", duration: BucketDuration);
            foreach (var reading in acceptedReadings.Take(1024))
            {
                var sample = reading.Sample;
                var age = clock.Elapsed(sample.AcquiredTicks, clock.Timestamp);
                if (!Allowed(sample) || reading.Definition.Key != sample.Key || age < TimeSpan.Zero
                    || sample.AcquiredUtc > clock.UtcNow.AddSeconds(5)) { RejectedSamples++; continue; }
                var identity = (sample.Key, sample.DeviceId, sample.Source, sample.Unit);
                series.TryGetValue(identity, out var state);
                if (state != null && (sample.Sequence <= state.Last.Sequence || sample.AcquiredTicks <= state.Last.AcquiredTicks))
                { RejectedSamples++; continue; }
                if (state?.SealedStartTicks is { } sealedStart && clock.Elapsed(sealedStart, sample.AcquiredTicks) < state.SealedDuration)
                { RejectedSamples++; continue; }
                bool numeric = reading.IsCurrent && reading.Quality is ReadingQuality.Good or ReadingQuality.Partial
                    && age <= reading.Definition.Freshness && sample.Unit == reading.Definition.Unit
                    && sample.Value is { } value && double.IsFinite(value)
                    && (!reading.Definition.Minimum.HasValue || value >= reading.Definition.Minimum.Value)
                    && (!reading.Definition.Maximum.HasValue || value <= reading.Definition.Maximum.Value);
                if (state == null)
                {
                    if (series.Count >= MaximumSeries)
                    {
                        var oldest = series.MinBy(x => x.Value.Last.AcquiredTicks);
                        Complete(oldest.Value, "Series limit", endAtLast: true);
                        series.Remove(oldest.Key);
                    }
                    state = new() { Last = sample, LastFreshness = reading.Definition.Freshness };
                    series.Add(identity, state);
                }
                else
                {
                    var elapsed = clock.Elapsed(state.Last.AcquiredTicks, sample.AcquiredTicks);
                    var utcElapsed = sample.AcquiredUtc - state.Last.AcquiredUtc;
                    if (Math.Abs((utcElapsed - elapsed).TotalSeconds) > 5)
                        Complete(state, "Clock changed", endAtLast: true);
                    else if (state.Active is { } active && clock.Elapsed(active.First.AcquiredTicks, sample.AcquiredTicks) >= BucketDuration)
                        Complete(state, "Window complete", duration: BucketDuration);
                    if (state.Active != null && state.LastNumeric && numeric && elapsed > TimeSpan.Zero
                        && elapsed <= state.LastFreshness && elapsed <= reading.Definition.Freshness)
                        state.Active.Covered += elapsed.TotalSeconds;
                }
                state.Active ??= new(sample);
                var bucket = state.Active;
                bucket.Last = sample;
                if (numeric)
                {
                    if (reading.Quality == ReadingQuality.Partial) bucket.Partial++; else bucket.Good++;
                    int count = bucket.Good + bucket.Partial;
                    double current = sample.Value!.Value;
                    bucket.Minimum = bucket.Minimum.HasValue ? Math.Min(bucket.Minimum.Value, current) : current;
                    bucket.Maximum = bucket.Maximum.HasValue ? Math.Max(bucket.Maximum.Value, current) : current;
                    // Dividing before adding avoids overflow from summing large finite values.
                    bucket.Mean = count == 1 ? current : Math.Clamp(bucket.Mean!.Value * ((double)(count - 1) / count) + current / count, bucket.Minimum.Value, bucket.Maximum.Value);
                }
                else bucket.Missing++;
                state.Last = sample;
                state.LastFreshness = reading.Definition.Freshness;
                state.LastNumeric = numeric;
            }
        }
    }

    public IReadOnlyList<ActivityMetricSummary> DrainCompleted()
    {
        lock (gate) { var result = completed.ToArray(); completed.Clear(); return Array.AsReadOnly(result); }
    }

    /// <summary>Ends observed windows without manufacturing a final value. Use when monitoring stops or exits.</summary>
    public IReadOnlyList<ActivityMetricSummary> Flush()
    {
        lock (gate)
        {
            foreach (var state in series.Values) Complete(state, "Monitoring stopped");
            return DrainCompleted();
        }
    }

    private void Complete(Series state, string reason, bool endAtLast = false, TimeSpan? duration = null)
    {
        if (state.Active is not { } bucket) return;
        double seconds = Math.Clamp((duration ?? clock.Elapsed(bucket.First.AcquiredTicks,
            endAtLast ? bucket.Last.AcquiredTicks : clock.Timestamp)).TotalSeconds, 0, BucketDuration.TotalSeconds);
        double covered = Math.Clamp(bucket.Covered, 0, seconds);
        string identity = string.Join("\n", SessionId, (++ordinal).ToString(System.Globalization.CultureInfo.InvariantCulture), bucket.First.Key, bucket.First.DeviceId, bucket.First.Source, bucket.First.Unit);
        var summary = new ActivityMetricSummary(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))), SessionId,
            bucket.First.Key, bucket.First.DeviceId, bucket.First.Source, bucket.First.Unit,
            bucket.First.AcquiredUtc, bucket.First.AcquiredUtc.AddSeconds(seconds), bucket.First.AcquiredUtc, bucket.Last.AcquiredUtc,
            bucket.Good, bucket.Partial, bucket.Missing, bucket.Minimum, bucket.Maximum, bucket.Mean, covered, seconds - covered, reason);
        completed.Enqueue(summary);
        while (completed.Count > MaximumPendingSummaries) { completed.Dequeue(); DroppedSummaries++; }
        state.Active = null;
        state.LastNumeric = false;
        state.SealedStartTicks = bucket.First.AcquiredTicks;
        state.SealedDuration = TimeSpan.FromSeconds(seconds);
    }

    private static bool Allowed(MetricSample sample) => !string.IsNullOrWhiteSpace(sample.Key) && sample.Key.Length <= 80
        && AllowedPrefixes.Any(prefix => sample.Key.StartsWith(prefix, StringComparison.Ordinal))
        && !string.IsNullOrWhiteSpace(sample.DeviceId) && sample.DeviceId.Length <= 256
        && !string.IsNullOrWhiteSpace(sample.Source) && sample.Source.Length <= 160
        && !string.IsNullOrWhiteSpace(sample.Unit) && sample.Unit.Length <= 24;
}

public static class ActivitySummaryValidation
{
    public static bool IsValid(ActivityMetricSummary summary)
    {
        if (summary == null || summary.Id?.Length != 64 || !summary.Id.All(Uri.IsHexDigit)
            || summary.SessionId?.Length != 32 || !Guid.TryParseExact(summary.SessionId, "N", out _)
            || string.IsNullOrWhiteSpace(summary.Key) || summary.Key.Length > 80
            || string.IsNullOrWhiteSpace(summary.DeviceId) || summary.DeviceId.Length > 256
            || string.IsNullOrWhiteSpace(summary.Source) || summary.Source.Length > 160
            || string.IsNullOrWhiteSpace(summary.Unit) || summary.Unit.Length > 24
            || string.IsNullOrWhiteSpace(summary.EndReason) || summary.EndReason.Length > 80
            || summary.StartedUtc == default || summary.EndedUtc < summary.StartedUtc
            || summary.FirstObservedUtc != summary.StartedUtc || summary.LastObservedUtc < summary.FirstObservedUtc
            || summary.LastObservedUtc > summary.EndedUtc.AddSeconds(5)
            || summary.GoodSamples < 0 || summary.PartialSamples < 0 || summary.MissingSamples < 0
            || (long)summary.GoodSamples + summary.PartialSamples + summary.MissingSamples is <= 0 or > 100000
            || !double.IsFinite(summary.CoveredSeconds) || !double.IsFinite(summary.GapSeconds)
            || summary.CoveredSeconds < 0 || summary.GapSeconds < 0
            || Math.Abs(summary.CoveredSeconds + summary.GapSeconds - (summary.EndedUtc - summary.StartedUtc).TotalSeconds) > .01
            || (summary.EndedUtc - summary.StartedUtc) > ActivitySummaryAccumulator.BucketDuration) return false;
        if (summary.NumericSamples == 0) return summary.Minimum == null && summary.Maximum == null && summary.Mean == null;
        return summary.Minimum is { } min && double.IsFinite(min) && summary.Maximum is { } max && double.IsFinite(max)
            && summary.Mean is { } mean && double.IsFinite(mean) && min <= max && mean >= min - 1e-9 && mean <= max + 1e-9;
    }
}
