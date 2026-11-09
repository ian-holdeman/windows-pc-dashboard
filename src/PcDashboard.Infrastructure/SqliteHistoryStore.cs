using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using PcDashboard.Core;

namespace PcDashboard.Infrastructure;

/// <summary>Small per-user cache using the SQLite library serviced with Windows. No process details are retained.</summary>
public sealed partial class SqliteHistoryStore : IHistoryStore, IActivitySummaryStore
{
    private readonly object gate = new();
    private IntPtr database;
    private int retentionDays;
    public string DatabasePath { get; }
    public string? RecoveryNotice { get; private set; }
    public const int MaximumEntries = 5000;
    public const long MaximumDatabaseBytes = 100L * 1024 * 1024;

    public SqliteHistoryStore(string directory, int retentionDays = 30)
    {
        this.retentionDays = Math.Clamp(retentionDays, 1, 365);
        Directory.CreateDirectory(directory);
        DatabasePath = Path.Combine(Path.GetFullPath(directory), "dashboard.sqlite3");
        try { Open(); }
        catch (SqliteException ex) when (ex.Code is 11 or 26)
        {
            Close();
            // Only our named cache is recovered; nothing in a scanned location is touched.
            var preserved = DatabasePath + ".damaged-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..6];
            File.Move(DatabasePath, preserved);
            foreach (string suffix in new[] { "-journal", "-wal", "-shm" })
                if (File.Exists(DatabasePath + suffix)) File.Move(DatabasePath + suffix, preserved + suffix);
            RecoveryNotice = "The local cache was damaged. It was preserved beside the new cache; history and preferences have restarted.";
            try { Open(); } catch { Close(); throw; }
        }
        catch { Close(); throw; }
    }

    private void Open()
    {
        Check(Native.sqlite3_open_v2(DatabasePath, out database, 2 | 4 | 0x10000, IntPtr.Zero));
        Native.sqlite3_busy_timeout(database, 1500);
        Execute("PRAGMA page_size=4096; PRAGMA max_page_count=25600; PRAGMA journal_mode=DELETE; PRAGMA synchronous=NORMAL;");
        using (var size = Prepare("PRAGMA page_size"))
        {
            if (size.Step()) Execute($"PRAGMA max_page_count={MaximumDatabaseBytes / size.Int(0)};");
        }
        if (new FileInfo(DatabasePath).Length > MaximumDatabaseBytes)
            throw new InvalidOperationException("The local cache exceeds 100 MiB. Select a new data folder and preserve the existing cache for review.");
        using (var check = Prepare("PRAGMA quick_check(1)"))
        {
            if (check.Step() && check.Text(0) != "ok") throw new SqliteException(11, "Cache integrity check failed.");
        }
        int version;
        using (var query = Prepare("PRAGMA user_version")) version = query.Step() ? query.Int(0) : 0;
        if (version > 2) throw new InvalidOperationException("This cache belongs to a newer PC Dashboard. Use that version or select a new data folder.");
        try
        {
            Execute("BEGIN IMMEDIATE; CREATE TABLE IF NOT EXISTS history (id INTEGER PRIMARY KEY, utc TEXT NOT NULL, category TEXT NOT NULL, summary TEXT NOT NULL, detail TEXT NOT NULL); CREATE INDEX IF NOT EXISTS history_utc ON history(utc); CREATE TABLE IF NOT EXISTS preferences (id INTEGER PRIMARY KEY CHECK(id=1), json TEXT NOT NULL); CREATE TABLE IF NOT EXISTS activity_summary (id TEXT PRIMARY KEY, ended_utc TEXT NOT NULL, metric TEXT NOT NULL, device TEXT NOT NULL, json TEXT NOT NULL); CREATE INDEX IF NOT EXISTS activity_summary_time ON activity_summary(ended_utc); CREATE INDEX IF NOT EXISTS activity_summary_metric_device ON activity_summary(metric,device,ended_utc); PRAGMA user_version=2; COMMIT;");
        }
        catch { try { Execute("ROLLBACK;"); } catch { } throw; }
        LoadPreferences();
        Prune();
        PruneActivity();
    }

    public void Append(HistoryEntry entry)
    {
        lock (gate)
        {
            EnsureOpen();
            // Leave headroom for a new bounded row; reclaimed SQLite pages are reused.
            if (new FileInfo(DatabasePath).Length > 90L * 1024 * 1024)
                Execute("DELETE FROM history WHERE id IN (SELECT id FROM history ORDER BY id LIMIT 500);");
            using var insert = Prepare("INSERT INTO history(utc,category,summary,detail) VALUES(?1,?2,?3,?4)");
            insert.Bind(1, entry.TimestampUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            insert.Bind(2, Limit(entry.Category, 80));
            insert.Bind(3, Limit(entry.Summary, 500));
            insert.Bind(4, Limit(entry.Detail, 4000));
            insert.Step();
            Prune();
        }
    }

    public IReadOnlyList<HistoryEntry> Read(string search = "", int limit = 250)
    {
        lock (gate)
        {
            EnsureOpen();
            Prune();
            using var query = Prepare("SELECT utc,category,summary,detail FROM history WHERE instr(lower(category || ' ' || summary || ' ' || detail), lower(?1)) > 0 ORDER BY id DESC LIMIT ?2");
            query.Bind(1, Limit(search, 500));
            query.Bind(2, Math.Clamp(limit, 1, MaximumEntries));
            var rows = new List<HistoryEntry>();
            while (query.Step())
                if (DateTimeOffset.TryParse(query.Text(0), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var utc))
                    rows.Add(new(utc, query.Text(1), query.Text(2), query.Text(3)));
            return rows.AsReadOnly();
        }
    }

    public UserPreferences LoadPreferences()
    {
        lock (gate)
        {
            EnsureOpen();
            using var query = Prepare("SELECT json FROM preferences WHERE id=1");
            if (!query.Step()) return new();
            try
            {
                var result = JsonSerializer.Deserialize<UserPreferences>(query.Text(0)) ?? new();
                Normalize(result);
                retentionDays = result.RetentionDays;
                return result;
            }
            catch (JsonException)
            {
                RecoveryNotice = "Saved preferences could not be read. Defaults are active; history is preserved.";
                return new();
            }
        }
    }

    public void SavePreferences(UserPreferences preferences)
    {
        lock (gate)
        {
            EnsureOpen();
            Normalize(preferences);
            string json = JsonSerializer.Serialize(preferences);
            if (json.Length > 256 * 1024) throw new InvalidOperationException("Preferences exceed the local storage limit. Reduce the number of saved paths or update decisions.");
            // Settings are rare explicit writes: commit them durably without changing the collector's history-write budget.
            Execute("PRAGMA synchronous=FULL;");
            try
            {
                Execute("BEGIN IMMEDIATE;");
                try
                {
                    using (var insert = Prepare("INSERT OR REPLACE INTO preferences(id,json) VALUES(1,?1)"))
                    { insert.Bind(1, json); insert.Step(); }
                    using (var saved = Prepare("SELECT json FROM preferences WHERE id=1"))
                        if (!saved.Step() || !string.Equals(saved.Text(0), json, StringComparison.Ordinal))
                            throw new IOException("Saved preferences could not be verified; the change was not committed.");
                    Execute("COMMIT;");
                }
                catch { try { Execute("ROLLBACK;"); } catch { } throw; }
            }
            finally { Execute("PRAGMA synchronous=NORMAL;"); }
            retentionDays = preferences.RetentionDays;
            Prune();
            PruneActivity();
        }
    }

    private static void Normalize(UserPreferences preferences)
    {
        if (preferences.Theme is not ("Light" or "Dark" or "System")) preferences.Theme = "System";
        if (preferences.SizeUnits is not ("Binary" or "Decimal")) preferences.SizeUnits = "Binary";
        preferences.RetentionDays = Math.Clamp(preferences.RetentionDays, 1, 365);
        preferences.CpuThreshold = double.IsFinite(preferences.CpuThreshold) ? Math.Clamp(preferences.CpuThreshold, 50, 100) : 90;
        preferences.AvailableMemoryThresholdPercent = double.IsFinite(preferences.AvailableMemoryThresholdPercent) ? Math.Clamp(preferences.AvailableMemoryThresholdPercent, 1, 30) : 10;
        preferences.SustainedSeconds = Math.Clamp(preferences.SustainedSeconds, 10, 1800);
        preferences.ProtectedPaths ??= [];
        preferences.HeldUpdates ??= [];
        preferences.SkippedVersions ??= [];
    }

    private void Prune()
    {
        using var expire = Prepare("DELETE FROM history WHERE utc < ?1");
        expire.Bind(1, DateTimeOffset.UtcNow.AddDays(-retentionDays).ToString("O", CultureInfo.InvariantCulture));
        expire.Step();
        // IDs are assigned only by this store. A primary-key range keeps at most the last 5,000
        // insertions without re-sorting the complete table on every appended event.
        Execute($"DELETE FROM history WHERE id <= (SELECT COALESCE(MAX(id),0) FROM history) - {MaximumEntries};");
    }

    private static string Limit(string? value, int length) => value is null ? "" : value[..Math.Min(length, value.Length)];
    private void EnsureOpen() { if (database == IntPtr.Zero) throw new ObjectDisposedException(nameof(SqliteHistoryStore)); }
    private void Execute(string sql)
    {
        int result = Native.sqlite3_exec(database, sql, IntPtr.Zero, IntPtr.Zero, out var error);
        if (error != IntPtr.Zero) Native.sqlite3_free(error);
        Check(result);
    }
    private Statement Prepare(string sql) => new(this, sql);
    private void Check(int result)
    {
        if (result is 0 or 100 or 101) return;
        throw new SqliteException(result & 0xff, Marshal.PtrToStringUTF8(Native.sqlite3_errmsg(database)) ?? "SQLite cache operation failed.");
    }
    private void Close() { if (database != IntPtr.Zero) { Native.sqlite3_close_v2(database); database = IntPtr.Zero; } }
    public void Dispose() { lock (gate) Close(); }

    private sealed class Statement : IDisposable
    {
        private readonly SqliteHistoryStore owner;
        private IntPtr handle;
        internal Statement(SqliteHistoryStore owner, string sql)
        {
            this.owner = owner;
            owner.Check(Native.sqlite3_prepare_v2(owner.database, sql, -1, out handle, IntPtr.Zero));
        }
        internal void Bind(int position, string value) => owner.Check(Native.sqlite3_bind_text(handle, position, value, -1, new IntPtr(-1)));
        internal void Bind(int position, int value) => owner.Check(Native.sqlite3_bind_int(handle, position, value));
        internal bool Step() { int result = Native.sqlite3_step(handle); owner.Check(result); return result == 100; }
        internal string Text(int column) => Marshal.PtrToStringUTF8(Native.sqlite3_column_text(handle, column)) ?? "";
        internal int Int(int column) => Native.sqlite3_column_int(handle, column);
        public void Dispose() { if (handle != IntPtr.Zero) { Native.sqlite3_finalize(handle); handle = IntPtr.Zero; } }
    }
    private sealed class SqliteException(int code, string message) : Exception(message) { public int Code { get; } = code; }
    private static class Native
    {
        private const string Library = "winsqlite3.dll";
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string name, out IntPtr db, int flags, IntPtr vfs);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int sqlite3_close_v2(IntPtr db);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int sqlite3_busy_timeout(IntPtr db, int milliseconds);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern IntPtr sqlite3_errmsg(IntPtr db);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int sqlite3_exec(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, IntPtr callback, IntPtr args, out IntPtr error);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void sqlite3_free(IntPtr pointer);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int sqlite3_prepare_v2(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int bytes, out IntPtr statement, IntPtr tail);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int sqlite3_bind_text(IntPtr statement, int position, [MarshalAs(UnmanagedType.LPUTF8Str)] string text, int bytes, IntPtr destructor);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int sqlite3_bind_int(IntPtr statement, int position, int value);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int sqlite3_step(IntPtr statement);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern IntPtr sqlite3_column_text(IntPtr statement, int column);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int sqlite3_column_int(IntPtr statement, int column);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int sqlite3_finalize(IntPtr statement);
    }
}
