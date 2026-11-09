using PcDashboard.Core;

namespace PcDashboard.Infrastructure;

public sealed partial class ResilientHistoryStore
{
    // Session shadow is deliberately smaller than disk retention to keep failure handling lightweight.
    public const int MaximumMemoryActivitySummaries = 2000;
    private readonly Dictionary<string, ActivityMetricSummary> activity = new(StringComparer.Ordinal);
    public void SaveActivitySummaries(IEnumerable<ActivityMetricSummary> summaries)
    {
        var values = summaries.Take(ActivitySummaryAccumulator.MaximumPendingSummaries).ToArray();
        if (values.Any(x => !ActivitySummaryValidation.IsValid(x))) throw new ArgumentException("Invalid activity summary.", nameof(summaries));
        lock (gate)
        {
            EnsureOpen();
            foreach (var summary in values) activity.TryAdd(summary.Id, summary);
            TrimActivity();
            try { persistent?.SaveActivitySummaries(values); }
            catch (Exception exception) { FallBack(exception); }
        }
    }
    public IReadOnlyList<ActivityMetricSummary> ReadActivitySummaries(string? metricKey = null, string? deviceId = null, int limit = 500)
    {
        lock (gate)
        {
            EnsureOpen();
            try
            {
                if (persistent != null)
                {
                    var result = persistent.ReadActivitySummaries(metricKey, deviceId, limit);
                    if (persistent.RecoveryNotice != null) LastNotice = persistent.RecoveryNotice;
                    return result;
                }
            }
            catch (Exception exception) { FallBack(exception); }
            TrimActivity();
            return Array.AsReadOnly(activity.Values.Where(x => (string.IsNullOrEmpty(metricKey) || x.Key == metricKey)
                && (string.IsNullOrEmpty(deviceId) || x.DeviceId == deviceId) && x.EndedUtc <= DateTimeOffset.UtcNow)
                .OrderByDescending(x => x.EndedUtc).ThenBy(x => x.Id).Take(Math.Clamp(limit, 1, MaximumMemoryActivitySummaries)).ToArray());
        }
    }
    private void TrimActivity()
    {
        DateTimeOffset cutoff = DateTimeOffset.UtcNow.AddDays(-Math.Clamp(preferences.RetentionDays, 1, 365));
        foreach (var item in activity.Values.Where(x => x.EndedUtc < cutoff).ToArray()) activity.Remove(item.Id);
        foreach (var item in activity.Values.OrderByDescending(x => x.EndedUtc).ThenBy(x => x.Id).Skip(MaximumMemoryActivitySummaries).ToArray()) activity.Remove(item.Id);
    }
}
