using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PcDashboard.Infrastructure;

internal sealed class BrowserPrivacySqlite : IDisposable
{
    private IntPtr database;
    private readonly CancellationToken cancellation;
    private readonly Native.Progress progress;
    private readonly Native.Authorizer authorizer;
    private bool allowDelete;
    private bool commitBoundary;
    private string? cookieTable;
    internal BrowserPrivacySqlite(string path, bool readOnly, CancellationToken ct)
    {
        cancellation = ct; progress = _ => ct.IsCancellationRequested ? 1 : 0;
        authorizer = Authorize;
        try
        {
            // Immutable is safe only while our native read lease denies writes/deletion and all pending sidecars are absent.
            string name = readOnly ? new Uri(path).AbsoluteUri + "?mode=ro&immutable=1" : path;
            Check(Native.sqlite3_open_v2(name, out database, (readOnly ? 1 | 0x40 : 2) | 0x10000, IntPtr.Zero));
            Check(Native.sqlite3_busy_timeout(database, 250));
            Native.sqlite3_progress_handler(database, 1000, progress, IntPtr.Zero);
            _ = Native.sqlite3_limit(database, 0, 1024 * 1024); // SQLITE_LIMIT_LENGTH: individual values/schema must stay bounded.
            _ = Native.sqlite3_limit(database, 1, 64 * 1024);
            Execute("PRAGMA trusted_schema=OFF; PRAGMA foreign_keys=ON; PRAGMA temp_store=MEMORY;");
            Check(Native.sqlite3_set_authorizer(database, authorizer, IntPtr.Zero));
        }
        catch { Dispose(); throw; }
    }
    internal StorageFileIdentity NativeIdentity()
    {
        Check(Native.sqlite3_file_control(database, "main", 29, out var handle));
        if (handle == IntPtr.Zero || handle == new IntPtr(-1)) throw new InvalidOperationException("SQLite's native database identity is unavailable.");
        using var borrowed = new SafeFileHandle(handle, ownsHandle: false);
        return StorageFileIdentity.Read(borrowed);
    }
    internal Schema ValidateSchema(BrowserCookieFamily family, string? applicationKey)
    {
        string table = family == BrowserCookieFamily.Chromium ? "cookies" : "moz_cookies";
        int version;
        var schemaRows = new List<string>();
        using (var schema = Prepare("SELECT type,name,tbl_name,sql FROM sqlite_master ORDER BY type,name"))
        {
            int count = 0;
            while (schema.Step())
            {
                if (++count > 16) throw new InvalidOperationException("Cookie database has an unsupported schema object count.");
                string type = schema.Text(0), name = schema.Text(1), owner = schema.Text(2), sql = schema.Text(3);
                if (type is not ("table" or "index") || (type == "table" && name != table && !(family == BrowserCookieFamily.Chromium && name == "meta"))
                    || (type == "index" && owner != table && !(family == BrowserCookieFamily.Chromium && owner == "meta")))
                    throw new InvalidOperationException("Cookie database contains unsupported tables, views or triggers; use the browser's own controls.");
                schemaRows.Add(type + "\0" + name + "\0" + owner + "\0" + sql);
            }
        }
        if (family == BrowserCookieFamily.Chromium)
        {
            version = Integer("SELECT value FROM meta WHERE key='version'");
            if (version != 24 || Integer("SELECT value FROM meta WHERE key='last_compatible_version'") != 24)
                throw new InvalidOperationException("Chromium cookie schema is unsupported; this adapter recognizes version 24 only.");
        }
        else
        {
            version = Integer("PRAGMA user_version");
            if (version is < 15 or > 17) throw new InvalidOperationException("Firefox cookie schema is unsupported; this adapter recognizes versions 15–17 only.");
        }
        var expected = family == BrowserCookieFamily.Chromium ? ChromiumColumns : FirefoxColumns.Where(x => version == 17 || x.Name != "updateTime").ToArray();
        var actual = new List<Column>();
        using (var columns = Prepare("PRAGMA table_xinfo(" + table + ")"))
        {
            while (columns.Step())
            {
                if (actual.Count >= 32 || columns.Int64(6) != 0) throw new InvalidOperationException("Cookie schema has unknown or generated columns.");
                actual.Add(new(columns.Text(1), columns.Text(2).ToUpperInvariant(), columns.Int64(3) == 1, columns.Int64(5) == 1));
            }
        }
        // Native disposable-profile evidence: signed Edge 157.0.4341.42 adds exactly these two nullable
        // INTEGER fields to schema 24. Their semantics are deliberately opaque; both are preserved and
        // hashed with every other field. Never infer this variant for other Chromium-family browsers.
        bool edgeMetadataVariant = family == BrowserCookieFamily.Chromium && applicationKey == "edge"
            && actual.SequenceEqual(EdgeChromiumColumns);
        if (edgeMetadataVariant) expected = EdgeChromiumColumns;
        if (actual.Count != expected.Length || !actual.OrderBy(x => x.Name, StringComparer.Ordinal).SequenceEqual(expected.OrderBy(x => x.Name, StringComparer.Ordinal)))
            throw new InvalidOperationException("Cookie column names, types or constraints do not match the supported browser schema.");
        using (var foreignKeys = Prepare("PRAGMA foreign_key_list(" + table + ")"))
            if (foreignKeys.Step()) throw new InvalidOperationException("Cookie schema contains unsupported foreign-key behavior.");
        string? indexName = null;
        using (var indexes = Prepare("PRAGMA index_list(" + table + ")"))
        {
            while (indexes.Step())
            {
                if (indexName != null || indexes.Int64(2) != 1 || indexes.Int64(4) != 0) throw new InvalidOperationException("Cookie indexes do not match the supported unique-key schema.");
                indexName = indexes.Text(1);
            }
        }
        string expectedIndex = family == BrowserCookieFamily.Chromium ? "cookies_unique_index" : "sqlite_autoindex_moz_cookies_1";
        if (indexName != expectedIndex) throw new InvalidOperationException("Cookie identity index is missing or unfamiliar.");
        var keys = new List<string>();
        using (var index = Prepare("PRAGMA index_xinfo(" + expectedIndex + ")"))
        {
            while (index.Step())
            {
                if (index.Int64(5) == 0) continue;
                if (index.Int64(1) < 0 || index.Int64(3) != 0 || index.Text(4) != "BINARY") throw new InvalidOperationException("Cookie index uses unsupported expressions or ordering.");
                keys.Add(index.Text(2));
            }
        }
        string[] expectedKeys = family == BrowserCookieFamily.Chromium
            ? ["host_key", "top_frame_site_key", "has_cross_site_ancestor", "name", "path", "source_scheme", "source_port"]
            : ["name", "host", "path", "originAttributes"];
        if (!keys.SequenceEqual(expectedKeys)) throw new InvalidOperationException("Cookie unique-key columns are unfamiliar.");
        using (var check = Prepare("PRAGMA quick_check(1)"))
            if (!check.Step() || check.Text(0) != "ok" || check.Step()) throw new InvalidOperationException("Cookie database integrity check failed; no cleanup is available.");
        cookieTable = table;
        string fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(version.ToString(CultureInfo.InvariantCulture) + "\0" + string.Join("\n", schemaRows))));
        return new(table, version, expected.Select(x => x.Name).ToArray(), fingerprint, edgeMetadataVariant);
    }
    internal Rows ReadRows(Schema schema, BrowserCookieFamily family, BrowserCookieOptions options, DateTimeOffset now, DateTimeOffset? since)
    {
        var all = new SortedDictionary<long, string>(); var selected = new HashSet<long>();
        int kept = 0, outside = 0, unsupported = 0; long totalBytes = 0;
        string hostColumn = family == BrowserCookieFamily.Chromium ? "host_key" : "host", timeColumn = family == BrowserCookieFamily.Chromium ? "creation_utc" : "creationTime";
        int hostIndex = Array.IndexOf(schema.Columns, hostColumn) + 1, timeIndex = Array.IndexOf(schema.Columns, timeColumn) + 1;
        using var rows = Prepare("SELECT rowid," + string.Join(',', schema.Columns) + " FROM " + schema.Table + " ORDER BY rowid");
        while (rows.Step())
        {
            cancellation.ThrowIfCancellationRequested();
            if (all.Count >= BrowserPrivacyManager.MaximumCookies) throw new InvalidOperationException("Cookie database exceeds the 50,000-record analysis limit; use the browser's own controls.");
            // Capture classification before blob/text hashing can ask SQLite to convert a column representation.
            int hostType = rows.Type(hostIndex), timeType = rows.Type(timeIndex);
            string hostValue = hostType == 3 ? rows.Text(hostIndex) : "";
            long creationValue = timeType == 1 ? rows.Int64(timeIndex) : 0;
            long id = rows.Int64(0); using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (int column = 0; column <= schema.Columns.Length; column++)
            {
                int type = rows.Type(column); byte[] bytes = rows.Bytes(column); totalBytes += bytes.Length;
                if (totalBytes > 128L * 1024 * 1024) throw new InvalidOperationException("Cookie records exceed the 128 MiB analysis limit.");
                hash.AppendData(BitConverter.GetBytes(type)); hash.AppendData(BitConverter.GetBytes(bytes.Length)); hash.AppendData(bytes);
                // Plain/encrypted values are hashed in memory only, never decrypted, exposed by the plan, or written to a log.
                CryptographicOperations.ZeroMemory(bytes);
            }
            if (!all.TryAdd(id, Convert.ToHexString(hash.GetHashAndReset()))) throw new InvalidOperationException("Cookie record identities are not unique.");
            if (hostType != 3 || !BrowserPrivacyManager.TryNormalizeHost(hostValue, out var host)) { unsupported++; continue; }
            if (options.KeepDomains.Any(domain => host == domain || host.EndsWith("." + domain, StringComparison.Ordinal))) { kept++; continue; }
            if (timeType != 1 || !CreationTime(creationValue, family, out var created) || created > now) { unsupported++; continue; }
            if (since != null && created < since.Value) { outside++; continue; }
            selected.Add(id);
        }
        return new(all, selected, kept, outside, unsupported);
    }
    internal void DeleteRows(Schema schema, IReadOnlySet<long> selected)
    {
        allowDelete = true;
        try
        {
            using var remove = Prepare("DELETE FROM " + schema.Table + " WHERE rowid=?1");
            foreach (long row in selected.Order())
            {
                cancellation.ThrowIfCancellationRequested(); remove.Bind(row);
                if (remove.Step() || Native.sqlite3_changes(database) != 1) throw new InvalidOperationException("An exact cookie record changed during cleanup.");
                remove.Reset();
            }
        }
        finally { allowDelete = false; }
    }
    internal void Execute(string sql)
    {
        if (!commitBoundary) cancellation.ThrowIfCancellationRequested();
        int result = Native.sqlite3_exec(database, sql, IntPtr.Zero, IntPtr.Zero, out var error);
        if (error != IntPtr.Zero) Native.sqlite3_free(error); Check(result);
    }
    internal void PrepareCommit()
    {
        cancellation.ThrowIfCancellationRequested(); commitBoundary = true;
        Native.sqlite3_progress_handler(database, 0, null, IntPtr.Zero);
    }
    internal void Rollback()
    {
        // Cancellation must not interrupt rollback. Restore the progress callback for subsequent queries.
        Native.sqlite3_progress_handler(database, 0, null, IntPtr.Zero);
        int result = Native.sqlite3_exec(database, "ROLLBACK", IntPtr.Zero, IntPtr.Zero, out var error);
        if (error != IntPtr.Zero) Native.sqlite3_free(error);
        Native.sqlite3_progress_handler(database, 1000, progress, IntPtr.Zero);
        if (result != 0 && Native.sqlite3_get_autocommit(database) == 0) throw new InvalidOperationException("SQLite could not confirm transaction rollback.");
    }
    internal bool InTransaction => Native.sqlite3_get_autocommit(database) == 0;
    internal string JournalMode() { using var query = Prepare("PRAGMA journal_mode"); if (!query.Step()) throw new InvalidOperationException("Cookie journaling format is unavailable."); return query.Text(0); }
    private int Integer(string sql)
    {
        using var query = Prepare(sql);
        if (!query.Step() || query.Type(0) is not (1 or 3)) throw new InvalidOperationException("Cookie schema version is missing or has an unsupported type.");
        string text = query.Text(0);
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value) || text != value.ToString(CultureInfo.InvariantCulture) || query.Step())
            throw new InvalidOperationException("Cookie schema version is malformed or ambiguous.");
        return value;
    }
    private int Authorize(IntPtr context, int action, IntPtr arg1, IntPtr arg2, IntPtr databaseName, IntPtr trigger)
    {
        if (trigger != IntPtr.Zero) return 1;
        if (action == 9) return allowDelete && Marshal.PtrToStringUTF8(arg1) == cookieTable && Marshal.PtrToStringUTF8(databaseName) == "main" ? 0 : 1;
        return action is 19 or 20 or 21 or 22 or 31 ? 0 : 1; // Fixed PRAGMA/read/select/transaction/function statements only; no attach/schema/write-other-table.
    }
    internal static bool CreationTime(long value, BrowserCookieFamily family, out DateTimeOffset utc)
    {
        utc = default;
        if (value <= 0) return false;
        try { utc = (family == BrowserCookieFamily.Chromium ? new DateTimeOffset(1601, 1, 1, 0, 0, 0, TimeSpan.Zero) : DateTimeOffset.UnixEpoch).AddTicks(checked(value * 10)); return utc >= DateTimeOffset.UnixEpoch; }
        catch (ArgumentOutOfRangeException) { return false; } catch (OverflowException) { return false; }
    }
    internal Statement Prepare(string sql) => new(this, sql);
    private void Check(int result)
    {
        if (result is 0 or 100 or 101) return;
        if (!commitBoundary) cancellation.ThrowIfCancellationRequested();
        throw new InvalidOperationException((result & 0xff) is 5 or 6 ? "Cookie database is locked or in use; close the browser normally and analyze again."
            : "SQLite cookie operation failed (code " + (result & 0xff).ToString(CultureInfo.InvariantCulture) + "); no unverified success is reported.");
    }
    public void Dispose() { if (database != IntPtr.Zero) { Native.sqlite3_close_v2(database); database = IntPtr.Zero; } GC.KeepAlive(progress); GC.KeepAlive(authorizer); }
    internal sealed record Column(string Name, string Type, bool NotNull = false, bool PrimaryKey = false);
    internal sealed record Schema(string Table, int Version, string[] Columns, string Fingerprint, bool EdgeMetadataVariant);
    internal sealed record Rows(SortedDictionary<long, string> All, HashSet<long> Selected, int Kept, int Outside, int Unsupported);
    internal static readonly Column[] ChromiumColumns = [new("creation_utc", "INTEGER", true), new("host_key", "TEXT", true), new("top_frame_site_key", "TEXT", true),
        new("name", "TEXT", true), new("value", "TEXT", true), new("encrypted_value", "BLOB", true), new("path", "TEXT", true), new("expires_utc", "INTEGER", true),
        new("is_secure", "INTEGER", true), new("is_httponly", "INTEGER", true), new("last_access_utc", "INTEGER", true), new("has_expires", "INTEGER", true),
        new("is_persistent", "INTEGER", true), new("priority", "INTEGER", true), new("samesite", "INTEGER", true), new("source_scheme", "INTEGER", true),
        new("source_port", "INTEGER", true), new("last_update_utc", "INTEGER", true), new("source_type", "INTEGER", true), new("has_cross_site_ancestor", "INTEGER", true)];
    private static readonly Column[] EdgeChromiumColumns = [.. ChromiumColumns, new("is_edgelegacycookie", "INTEGER"), new("browser_provenance", "INTEGER")];
    internal static readonly Column[] FirefoxColumns = [new("id", "INTEGER", PrimaryKey: true), new("originAttributes", "TEXT", true), new("name", "TEXT"), new("value", "TEXT"),
        new("host", "TEXT"), new("path", "TEXT"), new("expiry", "INTEGER"), new("lastAccessed", "INTEGER"), new("creationTime", "INTEGER"), new("isSecure", "INTEGER"),
        new("isHttpOnly", "INTEGER"), new("inBrowserElement", "INTEGER"), new("sameSite", "INTEGER"), new("schemeMap", "INTEGER"), new("isPartitionedAttributeSet", "INTEGER"), new("updateTime", "INTEGER")];
    internal sealed class Statement : IDisposable
    {
        private readonly BrowserPrivacySqlite owner; private IntPtr handle;
        internal Statement(BrowserPrivacySqlite owner, string sql) { this.owner = owner; owner.Check(Native.sqlite3_prepare_v2(owner.database, sql, -1, out handle, IntPtr.Zero)); }
        internal bool Step() { owner.cancellation.ThrowIfCancellationRequested(); int result = Native.sqlite3_step(handle); owner.Check(result); return result == 100; }
        internal void Bind(long value) => owner.Check(Native.sqlite3_bind_int64(handle, 1, value));
        internal void Reset() => owner.Check(Native.sqlite3_reset(handle));
        internal int Type(int column) => Native.sqlite3_column_type(handle, column);
        internal long Int64(int column) => Native.sqlite3_column_int64(handle, column);
        internal string Text(int column)
        {
            IntPtr pointer = Native.sqlite3_column_text(handle, column);
            int bytes = Native.sqlite3_column_bytes(handle, column);
            if (bytes < 0 || bytes > 1024 * 1024) throw new InvalidOperationException("Cookie text field exceeds supported bounds.");
            // SQLite TEXT can contain embedded NUL. Never truncate malformed versions/hosts into an apparently valid value.
            return pointer == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(pointer, bytes) ?? "";
        }
        internal byte[] Bytes(int column)
        {
            int size = Native.sqlite3_column_bytes(handle, column); if (size < 0 || size > 1024 * 1024) throw new InvalidOperationException("Cookie field exceeds supported bounds.");
            byte[] bytes = new byte[size]; if (size > 0) Marshal.Copy(Native.sqlite3_column_blob(handle, column), bytes, 0, size); return bytes;
        }
        public void Dispose() { if (handle != IntPtr.Zero) { Native.sqlite3_finalize(handle); handle = IntPtr.Zero; } }
    }
    private static class Native
    {
        private const string Library = "winsqlite3.dll";
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int Progress(IntPtr context);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int Authorizer(IntPtr context, int action, IntPtr one, IntPtr two, IntPtr database, IntPtr trigger);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string name, out IntPtr db, int flags, IntPtr vfs);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int sqlite3_close_v2(IntPtr db);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int sqlite3_busy_timeout(IntPtr db, int milliseconds);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int sqlite3_file_control(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int operation, out IntPtr handle);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int sqlite3_limit(IntPtr db, int id, int value);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int sqlite3_set_authorizer(IntPtr db, Authorizer callback, IntPtr context);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void sqlite3_progress_handler(IntPtr db, int instructions, Progress? callback, IntPtr context);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int sqlite3_exec(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, IntPtr callback, IntPtr args, out IntPtr error);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void sqlite3_free(IntPtr pointer);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int sqlite3_prepare_v2(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int bytes, out IntPtr statement, IntPtr tail);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int sqlite3_bind_int64(IntPtr statement, int position, long value);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int sqlite3_step(IntPtr statement);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int sqlite3_reset(IntPtr statement);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern IntPtr sqlite3_column_text(IntPtr statement, int column);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern IntPtr sqlite3_column_blob(IntPtr statement, int column);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int sqlite3_column_bytes(IntPtr statement, int column);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int sqlite3_column_type(IntPtr statement, int column);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern long sqlite3_column_int64(IntPtr statement, int column);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int sqlite3_finalize(IntPtr statement);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int sqlite3_changes(IntPtr db);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int sqlite3_get_autocommit(IntPtr db);
    }
}
