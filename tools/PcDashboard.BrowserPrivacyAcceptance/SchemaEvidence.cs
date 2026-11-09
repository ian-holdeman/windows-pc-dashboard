using System.Runtime.InteropServices;

// Schema metadata only, from the harness-created closed profile. No cookie record query exists in this helper.
internal sealed record SchemaColumn(string Name, string Type, bool NotNull, int PrimaryKey);
internal sealed record SchemaEvidence(string Version, string LastCompatibleVersion, IReadOnlyList<SchemaColumn> Columns)
{
    internal static SchemaEvidence Read(string generatedDatabase)
    {
        int result = Native.Open(generatedDatabase, out IntPtr database, 1, IntPtr.Zero);
        if (result != 0) { if (database != IntPtr.Zero) Native.Close(database); throw new InvalidOperationException("Generated schema diagnostic open failed."); }
        try
        {
            Native.Busy(database, 1000);
            string version = Scalar("SELECT value FROM meta WHERE key='version';"), compatible = Scalar("SELECT value FROM meta WHERE key='last_compatible_version';");
            var columns = new List<SchemaColumn>();
            Query("PRAGMA table_info(cookies);", row =>
            {
                if (columns.Count >= 64) throw new InvalidOperationException("Generated schema diagnostic exceeded its column bound.");
                columns.Add(new(Text(row, 1), Text(row, 2), Native.Integer(row, 3) != 0, Native.Integer(row, 5)));
            });
            return new(version, compatible, columns.AsReadOnly());
            string Scalar(string sql) { string? value = null; Query(sql, row => { if (value != null) throw new InvalidOperationException("Generated schema diagnostic returned duplicate version rows."); value = Text(row, 0); }); return value ?? "<missing>"; }
            void Query(string sql, Action<IntPtr> row)
            {
                if (Native.Prepare(database, sql, -1, out IntPtr statement, IntPtr.Zero) != 0) throw new InvalidOperationException("Generated schema diagnostic prepare failed.");
                try { int step; while ((step = Native.Step(statement)) == 100) row(statement); if (step != 101) throw new InvalidOperationException("Generated schema diagnostic query failed."); }
                finally { Native.Finalize(statement); }
            }
        }
        finally { Native.Close(database); }
    }
    private static string Text(IntPtr statement, int column)
    {
        IntPtr text = Native.Text(statement, column); int length = Native.Bytes(statement, column);
        if (length > 4096) throw new InvalidOperationException("Generated schema diagnostic field exceeded its bound.");
        return text == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(text, length) ?? "";
    }
    private static class Native
    {
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_open_v2", CallingConvention = CallingConvention.Cdecl)] internal static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr database, int flags, IntPtr vfs);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_close_v2", CallingConvention = CallingConvention.Cdecl)] internal static extern int Close(IntPtr database);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_busy_timeout", CallingConvention = CallingConvention.Cdecl)] internal static extern int Busy(IntPtr database, int milliseconds);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_prepare_v2", CallingConvention = CallingConvention.Cdecl)] internal static extern int Prepare(IntPtr database, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int bytes, out IntPtr statement, IntPtr tail);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_step", CallingConvention = CallingConvention.Cdecl)] internal static extern int Step(IntPtr statement);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_finalize", CallingConvention = CallingConvention.Cdecl)] internal static extern int Finalize(IntPtr statement);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_text", CallingConvention = CallingConvention.Cdecl)] internal static extern IntPtr Text(IntPtr statement, int column);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_bytes", CallingConvention = CallingConvention.Cdecl)] internal static extern int Bytes(IntPtr statement, int column);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_int", CallingConvention = CallingConvention.Cdecl)] internal static extern int Integer(IntPtr statement, int column);
    }
}
