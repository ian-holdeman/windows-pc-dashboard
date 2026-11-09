using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using PcDashboard.Core;
using PcDashboard.Infrastructure;

internal static class ActivitySummaryFixtureTests
{
    public static List<(string Name, bool Passed, string Detail)> Run()
    {
        var results = new List<(string, bool, string)>();
        string root = Path.Combine(Path.GetTempPath(), "PcDashboard-summaries-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        void Check(string name, Action action)
        {
            try { action(); results.Add((name, true, "")); }
            catch (Exception e) { results.Add((name, false, e.Message)); }
        }
        static void Assert(bool condition, string detail) { if (!condition) throw new InvalidOperationException(detail); }
        static MetricReading Reading(SummaryClock clock, long sequence, double? value = 20, ReadingQuality quality = ReadingQuality.Good,
            string device = "fixture-cpu", string source = "Fixture", string unit = "%")
        {
            var sample = new MetricSample("cpu.utilization", device, value, unit, source, quality, clock.UtcNow, clock.Timestamp, sequence);
            return new(sample, new("cpu.utilization", "CPU", "%", 0, 100, TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(4)),
                quality, TimeSpan.Zero, quality is ReadingQuality.Good or ReadingQuality.Partial && value.HasValue, "", "");
        }
        static string Hash(int value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.ToString())));
        try
        {
            Check("activity summaries preserve sampled statistics and quality", () =>
            {
                var clock = new SummaryClock(); var accumulator = new ActivitySummaryAccumulator(clock);
                accumulator.Observe([Reading(clock, 1, 20)]); clock.Advance(2);
                accumulator.Observe([Reading(clock, 2, 40, ReadingQuality.Partial)]); clock.Advance(2);
                accumulator.Observe([Reading(clock, 3, null, ReadingQuality.Unavailable)]); clock.Advance(2);
                var summary = accumulator.Flush().Single();
                Assert(summary.Mean == 30 && summary.Minimum == 20 && summary.Maximum == 40 && summary.GoodSamples == 1 && summary.PartialSamples == 1 && summary.MissingSamples == 1,
                    "Missing values became numbers or statistics/quality counts changed.");
                Assert(summary.CoveredSeconds == 2 && summary.GapSeconds == 4 && ActivitySummaryValidation.IsValid(summary), "Sampled coverage or missing interval was invented.");
                Assert(summary.SessionId == accumulator.SessionId && summary.DeviceId == "fixture-cpu" && summary.Source == "Fixture" && summary.Unit == "%", "Provenance lost.");
            });
            Check("activity duplicate stale invalid and out-of-order values cannot become evidence", () =>
            {
                var clock = new SummaryClock(); var accumulator = new ActivitySummaryAccumulator(clock);
                var first = Reading(clock, 1); accumulator.Observe([first, first]); clock.Advance(2);
                accumulator.Observe([Reading(clock, 0, 99), Reading(clock, 2, 80) with { IsCurrent = false, Quality = ReadingQuality.Stale }]); clock.Advance(2);
                accumulator.Observe([Reading(clock, 3, 500)]); clock.Advance(2);
                accumulator.Observe([Reading(clock, 4, double.NaN)]);
                var summary = accumulator.Flush().Single();
                Assert(summary.NumericSamples == 1 && summary.MissingSamples == 3 && summary.Mean == 20 && accumulator.RejectedSamples == 2, "Rejected/stale/invalid samples changed numeric evidence.");
            });
            Check("activity windows expire despite a missing collector and never synthesize zeros", () =>
            {
                var clock = new SummaryClock(); var accumulator = new ActivitySummaryAccumulator(clock);
                var observed = Reading(clock, 1, 75); accumulator.Observe([observed]); clock.Advance(600);
                accumulator.Observe([observed with { IsCurrent = false, Quality = ReadingQuality.Stale }]);
                var summary = accumulator.DrainCompleted().Single();
                Assert(summary.NumericSamples == 1 && summary.Mean == 75 && summary.CoveredSeconds == 0 && summary.GapSeconds == 300, "A stale repaint refreshed or filled a missing interval.");
                Assert(accumulator.Flush().Count == 0, "Empty unobserved windows were manufactured.");
            });
            Check("activity long gaps and source replacements stay separate", () =>
            {
                var clock = new SummaryClock(); var accumulator = new ActivitySummaryAccumulator(clock);
                accumulator.Observe([Reading(clock, 1)]); clock.Advance(20); accumulator.Observe([Reading(clock, 2, 60)]);
                accumulator.Observe([Reading(clock, 1, 90, source: "Replacement provider")]);
                var values = accumulator.Flush();
                Assert(values.Count == 2 && values.Select(x => x.Source).Distinct().Count() == 2 && values.All(x => x.CoveredSeconds == 0), "Source identity or a long gap was merged.");
                Assert(values.Single(x => x.Source == "Fixture").GapSeconds == 20, "Unobserved time counted as coverage.");
            });
            Check("activity clock rollback creates separate windows without rewriting acquisition", () =>
            {
                var clock = new SummaryClock(); var accumulator = new ActivitySummaryAccumulator(clock);
                var first = Reading(clock, 1); accumulator.Observe([first]); clock.Advance(2); clock.UtcNow = clock.UtcNow.AddHours(-1);
                var after = Reading(clock, 2, 50); accumulator.Observe([after]);
                var values = accumulator.Flush();
                Assert(values.Count == 2 && values[0].EndReason == "Clock changed" && values[0].FirstObservedUtc == first.Sample.AcquiredUtc
                    && values[1].FirstObservedUtc == after.Sample.AcquiredUtc && values.Select(x => x.Id).Distinct().Count() == 2, "Clock discontinuity was silently joined or timestamps refreshed.");
                Assert(values.All(ActivitySummaryValidation.IsValid), "Clock-discontinuity rows are not valid.");
            });
            Check("activity high-resolution streams and pending rollups remain bounded", () =>
            {
                var clock = new SummaryClock(); var accumulator = new ActivitySummaryAccumulator(clock);
                for (int i = 0; i < 2000; i++) accumulator.Observe([Reading(clock, 1, device: "fixture-" + i)]);
                var rows = accumulator.Flush();
                Assert(rows.Count == ActivitySummaryAccumulator.MaximumPendingSummaries && accumulator.DroppedSummaries > 0, "Series/pending summary bounds failed.");
                Assert(rows.All(ActivitySummaryValidation.IsValid), "Bounded summaries became invalid.");
            });
            var sampleClock = new SummaryClock(); var sampleAccumulator = new ActivitySummaryAccumulator(sampleClock);
            sampleAccumulator.Observe([Reading(sampleClock, 1)]); sampleClock.Advance(2); sampleAccumulator.Observe([Reading(sampleClock, 2, 40)]);
            ActivityMetricSummary template = sampleAccumulator.Flush().Single();
            Check("activity SQLite summary roundtrip is immutable exact and filtered", () =>
            {
                string directory = Path.Combine(root, "roundtrip");
                using (var store = new SqliteHistoryStore(directory))
                {
                    store.SaveActivitySummaries([template]);
                    store.SaveActivitySummaries([template with { Mean = 35 }]);
                    store.SaveActivitySummaries([template with { Id = Hash(1), DeviceId = "different-volume", Source = "Other" }]);
                }
                using var reopened = new SqliteHistoryStore(directory);
                var rows = reopened.ReadActivitySummaries("cpu.utilization", "fixture-cpu");
                Assert(rows.Count == 1 && rows[0] == template && reopened.ReadActivitySummaries("unknown").Count == 0, "Immutable row or exact key/device filter failed.");
            });
            Check("activity schema v1 migration preserves action history and preferences", () =>
            {
                string directory = Path.Combine(root, "migration"), file;
                using (var before = new SqliteHistoryStore(directory))
                {
                    file = before.DatabasePath; before.SavePreferences(new() { Theme = "Dark", RetentionDays = 365 });
                    before.Append(new(DateTimeOffset.UtcNow.AddDays(-60), "Fixture", "preserve older approved history", ""));
                }
                Sql(file, "DROP TABLE activity_summary; PRAGMA user_version=1;");
                using var after = new SqliteHistoryStore(directory);
                Assert(after.LoadPreferences().Theme == "Dark" && after.Read().Count == 1, "Migration lost preferences or applied the wrong saved retention before loading.");
                after.SaveActivitySummaries([template]); Assert(after.ReadActivitySummaries().Count == 1, "Schema migration did not create usable summary storage.");
            });
            Check("activity newer schema stays preserved with explicit memory fallback", () =>
            {
                string directory = Path.Combine(root, "newer"), file;
                using (var before = new SqliteHistoryStore(directory)) { file = before.DatabasePath; before.Append(new(DateTimeOffset.UtcNow, "Fixture", "preserve", "")); }
                Sql(file, "PRAGMA user_version=99;");
                using var fallback = new ResilientHistoryStore(directory); fallback.SaveActivitySummaries([template]);
                Assert(!fallback.IsPersistent && fallback.LastNotice?.Contains("memory only") == true && fallback.ReadActivitySummaries().Count == 1, "Newer schema was accepted or monitoring could not continue.");
                Assert(Scalar(file, "PRAGMA user_version;") == 99 && Scalar(file, "SELECT COUNT(*) FROM history;") == 1, "Future schema or existing history was overwritten.");
            });
            Check("activity retained summary count and shared database bytes stay bounded", () =>
            {
                using var store = new SqliteHistoryStore(Path.Combine(root, "bounded"));
                var rows = Enumerable.Range(0, SqliteHistoryStore.MaximumActivitySummaries + 10).Select(i => template with { Id = Hash(i) }).ToArray();
                foreach (var batch in rows.Chunk(400)) store.SaveActivitySummaries(batch);
                Assert(store.ReadActivitySummaries(limit: 30000).Count == SqliteHistoryStore.MaximumActivitySummaries, "Summary row retention failed.");
                Assert(new FileInfo(store.DatabasePath).Length <= SqliteHistoryStore.MaximumDatabaseBytes, "Shared database cap exceeded.");
            });
            Check("activity invalid batch rolls back and old/future summaries remain honest", () =>
            {
                using var store = new SqliteHistoryStore(Path.Combine(root, "expiry"));
                bool rejected = false;
                try { store.SaveActivitySummaries([template, template with { Id = Hash(3), Mean = double.NaN }]); } catch (ArgumentException) { rejected = true; }
                Assert(rejected && store.ReadActivitySummaries().Count == 0, "Invalid batch was partially written.");
                static ActivityMetricSummary Shift(ActivityMetricSummary s, int days) => s with { Id = Hash(days), StartedUtc = s.StartedUtc.AddDays(days), EndedUtc = s.EndedUtc.AddDays(days), FirstObservedUtc = s.FirstObservedUtc.AddDays(days), LastObservedUtc = s.LastObservedUtc.AddDays(days) };
                store.SaveActivitySummaries([Shift(template, -40), Shift(template, 1), template]);
                Assert(store.ReadActivitySummaries().Count == 1, "Expired or future timestamps were shown as ordinary history.");
            });
            Check("activity memory fallback remains bounded and preserves observed session evidence", () =>
            {
                string directory = Path.Combine(root, "memory-file"); File.WriteAllText(directory, "preserve");
                using var store = new ResilientHistoryStore(directory);
                foreach (var batch in Enumerable.Range(0, 2010).Select(i => template with { Id = Hash(i) }).Chunk(400)) store.SaveActivitySummaries(batch);
                Assert(!store.IsPersistent && store.ReadActivitySummaries(limit: 5000).Count == ResilientHistoryStore.MaximumMemoryActivitySummaries && File.ReadAllText(directory) == "preserve", "Fallback cap or existing data preservation failed.");
            });
        }
        finally
        {
            string canonical = Path.GetFullPath(root), temporary = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) + Path.DirectorySeparatorChar;
            if (canonical.StartsWith(temporary, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(canonical).StartsWith("PcDashboard-summaries-", StringComparison.Ordinal)) Directory.Delete(canonical, true);
        }
        return results;
    }
    private sealed class SummaryClock : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.UtcNow.AddMinutes(-10);
        public long Timestamp { get; private set; }
        public TimeSpan Elapsed(long earlier, long later) => TimeSpan.FromTicks(later - earlier);
        public void Advance(double seconds) { var interval = TimeSpan.FromSeconds(seconds); UtcNow += interval; Timestamp += interval.Ticks; }
    }
    private static void Sql(string path, string sql)
    {
        if (sqlite3_open_v2(path, out var database, 2, IntPtr.Zero) != 0) throw new InvalidOperationException("Fixture SQLite open failed.");
        try { if (sqlite3_exec(database, sql, IntPtr.Zero, IntPtr.Zero, out var error) != 0) { sqlite3_free(error); throw new InvalidOperationException("Fixture SQLite command failed."); } }
        finally { sqlite3_close_v2(database); }
    }
    private static int Scalar(string path, string sql)
    {
        if (sqlite3_open_v2(path, out var database, 1, IntPtr.Zero) != 0) throw new InvalidOperationException("Fixture SQLite read failed.");
        try
        {
            if (sqlite3_prepare_v2(database, sql, -1, out var statement, IntPtr.Zero) != 0) throw new InvalidOperationException("Fixture SQLite prepare failed.");
            try { return sqlite3_step(statement) == 100 ? sqlite3_column_int(statement, 0) : -1; }
            finally { sqlite3_finalize(statement); }
        }
        finally { sqlite3_close_v2(database); }
    }
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr database, int flags, IntPtr vfs);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_exec(IntPtr database, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, IntPtr callback, IntPtr argument, out IntPtr error);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern void sqlite3_free(IntPtr value);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_close_v2(IntPtr database);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_prepare_v2(IntPtr database, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int bytes, out IntPtr statement, IntPtr tail);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_step(IntPtr statement);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_column_int(IntPtr statement, int column);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_finalize(IntPtr statement);
}
