using System.Globalization;
using System.Text.Json;
using PcDashboard.Core;

namespace PcDashboard.Infrastructure;

public sealed partial class SqliteHistoryStore
{
    public const int MaximumActivitySummaries = 20000;
    public void SaveActivitySummaries(IEnumerable<ActivityMetricSummary> summaries)
    {
        var values = summaries.Take(ActivitySummaryAccumulator.MaximumPendingSummaries).ToArray();
        if (values.Any(x => !ActivitySummaryValidation.IsValid(x))) throw new ArgumentException("Invalid activity summary; no summary from this batch was saved.", nameof(summaries));
        lock (gate)
        {
            EnsureOpen();
            if (values.Length == 0) return;
            try
            {
                Execute("BEGIN IMMEDIATE;");
                // Reserve free pages for action history/preferences inside the shared 100 MiB limit.
                if (new FileInfo(DatabasePath).Length > 85L * 1024 * 1024)
                    Execute("DELETE FROM activity_summary WHERE id IN (SELECT id FROM activity_summary ORDER BY ended_utc LIMIT 2000);");
                foreach (var summary in values)
                {
                    string json = JsonSerializer.Serialize(summary);
                    if (json.Length > 8192) throw new ArgumentException("Activity summary exceeds its row bound.", nameof(summaries));
                    using var insert = Prepare("INSERT OR IGNORE INTO activity_summary(id,ended_utc,metric,device,json) VALUES(?1,?2,?3,?4,?5)");
                    insert.Bind(1, summary.Id);
                    insert.Bind(2, summary.EndedUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                    insert.Bind(3, summary.Key); insert.Bind(4, summary.DeviceId); insert.Bind(5, json); insert.Step();
                }
                PruneActivity();
                Execute("COMMIT;");
            }
            catch { try { Execute("ROLLBACK;"); } catch { } throw; }
        }
    }

    public IReadOnlyList<ActivityMetricSummary> ReadActivitySummaries(string? metricKey = null, string? deviceId = null, int limit = 500)
    {
        lock (gate)
        {
            EnsureOpen(); PruneActivity();
            using var query = Prepare("SELECT json FROM activity_summary WHERE (?1='' OR metric=?1) AND (?2='' OR device=?2) AND ended_utc<=?3 ORDER BY ended_utc DESC,id LIMIT ?4");
            query.Bind(1, Limit(metricKey, 80)); query.Bind(2, Limit(deviceId, 256));
            query.Bind(3, DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            query.Bind(4, Math.Clamp(limit, 1, MaximumActivitySummaries));
            var result = new List<ActivityMetricSummary>();
            while (query.Step())
            {
                try
                {
                    var row = JsonSerializer.Deserialize<ActivityMetricSummary>(query.Text(0));
                    if (row != null && ActivitySummaryValidation.IsValid(row)) result.Add(row);
                    else RecoveryNotice = "Some invalid activity summary rows were omitted. Other history is preserved.";
                }
                catch (JsonException) { RecoveryNotice = "Some unreadable activity summary rows were omitted. Other history is preserved."; }
            }
            return result.AsReadOnly();
        }
    }

    private void PruneActivity()
    {
        using var expire = Prepare("DELETE FROM activity_summary WHERE ended_utc < ?1");
        expire.Bind(1, DateTimeOffset.UtcNow.AddDays(-retentionDays).ToString("O", CultureInfo.InvariantCulture)); expire.Step();
        // This runs only for completed summary batches, history preference changes and explicit reads.
        Execute($"DELETE FROM activity_summary WHERE id IN (SELECT id FROM activity_summary ORDER BY ended_utc DESC,id LIMIT -1 OFFSET {MaximumActivitySummaries});");
    }
}
