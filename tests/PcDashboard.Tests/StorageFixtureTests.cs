using System.Runtime.InteropServices;
using PcDashboard.Core;
using PcDashboard.Infrastructure;

internal static class StorageFixtureTests
{
    public static List<(string Name, bool Passed, string Detail)> Run()
    {
        var results = new List<(string, bool, string)>();
        string root = Path.Combine(Path.GetTempPath(), "PcDashboard-fixtures-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        void Check(string name, Action action)
        {
            try { action(); results.Add((name, true, "")); }
            catch (Exception ex) { results.Add((name, false, ex.Message)); }
        }
        static void Assert(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        try
        {
            string scans = Path.Combine(root, "scan");
            string protectedDir = Path.Combine(scans, "keep");
            string similarDir = Path.Combine(scans, "keep-other");
            Directory.CreateDirectory(protectedDir); Directory.CreateDirectory(similarDir);
            File.WriteAllText(Path.Combine(protectedDir, "private.log"), "protected fixture");
            string log = Path.Combine(similarDir, "débogage-測定.log");
            File.WriteAllText(log, "fixture log");
            var scanner = new StorageScanner();
            var report = scanner.ScanAsync(scans, [protectedDir.ToUpperInvariant()], default).GetAwaiter().GetResult();
            Check("storage protected descendants and case", () => Assert(report.Candidates.All(c => !StoragePathPolicy.Contains(protectedDir, c.Path)), "A protected file was scanned."));
            Check("storage similar prefix and Unicode", () => Assert(report.Candidates.Any(c => c.Path == log), "Similar-prefix path or Unicode file incorrectly excluded."));
            Check("storage default selection off", () => Assert(report.Candidates.All(c => !c.Selected && c.IntendedAction == "Review only"), "A target was preselected."));
            Check("storage selected plan immutable", () =>
            {
                var plan = CleanupReviewPlan.Create(report, [log]);
                Assert(plan.Items.Count == 1 && plan.Items[0].Path == log, "Plan selection changed.");
                Assert(plan.Items is not CleanupCandidate[], "Plan exposes mutable array.");
                Assert(plan.Revalidate([protectedDir])[0].Unchanged, "Unchanged file failed validation.");
            });
            Check("storage rejects unknown plan target", () =>
            {
                bool rejected = false;
                try { CleanupReviewPlan.Create(report, [Path.Combine(scans, "not-scanned.log")]); } catch (ArgumentException) { rejected = true; }
                Assert(rejected, "Unknown target entered plan.");
            });
            Check("storage changed file rejected", () =>
            {
                var plan = CleanupReviewPlan.Create(report, [log]);
                File.AppendAllText(log, "changed fixture");
                Assert(!plan.Revalidate([])[0].Unchanged, "Changed size accepted.");
            });
            Check("storage replaced file rejected", () =>
            {
                var current = scanner.ScanAsync(scans, [protectedDir], default).GetAwaiter().GetResult();
                var plan = CleanupReviewPlan.Create(current, [log]);
                File.Move(log, log + ".old"); File.WriteAllText(log, "replacement");
                Assert(!plan.Revalidate([])[0].Unchanged, "Replaced file accepted.");
            });
            Check("storage new protection invalidates review", () =>
            {
                var current = scanner.ScanAsync(scans, [protectedDir], default).GetAwaiter().GetResult();
                Assert(!CleanupReviewPlan.Create(current, [log]).Revalidate([similarDir])[0].Unchanged, "New protection ignored.");
            });
            Check("storage cancellation accurate", () =>
            {
                using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
                var cancelled = scanner.ScanAsync(scans, [], cancellation.Token).GetAwaiter().GetResult();
                Assert(cancelled.Cancelled && cancelled.ScannedFiles == 0, "Pre-cancelled scan reported complete.");
            });
            Check("storage repository protection", () =>
            {
                string repository = Path.Combine(scans, "project");
                Directory.CreateDirectory(Path.Combine(repository, ".git"));
                File.WriteAllText(Path.Combine(repository, "build.log"), "development fixture");
                var current = scanner.ScanAsync(scans, [protectedDir], default).GetAwaiter().GetResult();
                Assert(current.Candidates.All(c => !StoragePathPolicy.Contains(repository, c.Path)), "Repository content treated as disposable.");
                string nested = Path.Combine(repository, "nested"); Directory.CreateDirectory(nested);
                File.WriteAllText(Path.Combine(nested, "private.log"), "protected subtree");
                var subtree = scanner.ScanAsync(nested, [], default).GetAwaiter().GetResult();
                Assert(subtree.ScannedFiles == 0, "Selecting a repository subtree bypassed protection.");
            });
            Check("storage junction cannot escape approved root", () =>
            {
                string approved = Path.Combine(root, "junction", "approved");
                string outside = Path.Combine(root, "junction", "outside");
                Directory.CreateDirectory(approved); Directory.CreateDirectory(outside);
                File.WriteAllText(Path.Combine(outside, "outside.log"), "must not inspect");
                string junction = Path.Combine(approved, "link"); CreateFixtureJunction(junction, outside);
                try
                {
                    var current = scanner.ScanAsync(approved, [], default).GetAwaiter().GetResult();
                    Assert(current.ScannedFiles == 0 && current.Skipped.Count > 0, "Scanner followed a junction outside the selected root.");
                }
                finally { Directory.Delete(junction); }
            });
            Check("storage metadata scan preserves locked files", () =>
            {
                string lockedDir = Path.Combine(root, "locked"); Directory.CreateDirectory(lockedDir);
                string lockedPath = Path.Combine(lockedDir, "locked.log"); File.WriteAllText(lockedPath, "locked fixture");
                using var locked = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                var current = scanner.ScanAsync(lockedDir, [], default).GetAwaiter().GetResult();
                // Windows permits FILE_READ_ATTRIBUTES even while content access is exclusively locked.
                // A successful metadata observation is not a claim that later removal would succeed.
                Assert(current.ScannedFiles == 1 && current.Candidates.Single().IntendedAction == "Review only", "Locked file metadata should remain review-only.");
                Assert(locked.Length == 14, "Locked fixture was changed.");
            });
            Check("storage hard links counted once", () =>
            {
                string links = Path.Combine(root, "links"); Directory.CreateDirectory(links);
                string first = Path.Combine(links, "a.log"), second = Path.Combine(links, "b.log");
                File.WriteAllText(first, "1234567890");
                if (!CreateHardLinkW(second, first, IntPtr.Zero)) throw new InvalidOperationException("Fixture hard link could not be created: " + Marshal.GetLastWin32Error());
                var current = scanner.ScanAsync(links, [], default).GetAwaiter().GetResult();
                Assert(current.ScannedFiles == 1 && current.ScannedBytes == 10 && current.Skipped.Any(s => s.Reason.Contains("Hard-linked")), "Hard-linked bytes counted twice.");
            });
            Check("storage cloud attributes rejected", () => Assert(StoragePathPolicy.UnsafeAttributes((FileAttributes)0x400000) && StoragePathPolicy.UnsafeAttributes(FileAttributes.Offline) && StoragePathPolicy.UnsafeAttributes(FileAttributes.ReparsePoint), "Placeholder/reparse attribute accepted."));
            Check("storage renamed file rejected", () =>
            {
                var current = scanner.ScanAsync(scans, [protectedDir], default).GetAwaiter().GetResult();
                var plan = CleanupReviewPlan.Create(current, [log]); File.Move(log, log + ".renamed");
                Assert(!plan.Revalidate([])[0].Unchanged, "Renamed file accepted.");
            });
            Check("storage long path", () =>
            {
                string nested = Path.Combine(root, "long", new string('a', 90), new string('b', 90), new string('c', 90));
                Directory.CreateDirectory(nested); string longFile = Path.Combine(nested, "sample.log"); File.WriteAllText(longFile, "long");
                var current = scanner.ScanAsync(Path.Combine(root, "long"), [], default).GetAwaiter().GetResult();
                Assert(current.Candidates.Any(c => c.Path == longFile), "Long path not represented: " + string.Join("; ", current.Errors.Concat(current.Skipped).Select(x => x.Reason)));
            });
            Check("SQLite history/search/preferences round trip", () =>
            {
                using var store = new SqliteHistoryStore(Path.Combine(root, "cache"));
                store.Append(new(DateTimeOffset.UtcNow, "Fixture", "Unicode 測定", "quote ' and % _ are literal search"));
                Assert(store.Read("% _").Count == 1, "Literal search or Unicode failed.");
                store.SavePreferences(new() { Theme = "Dark", ProtectedPaths = [protectedDir], HeldUpdates = ["fixture.package"] });
                var preferences = store.LoadPreferences();
                Assert(preferences.Theme == "Dark" && preferences.ProtectedPaths.Contains(protectedDir), "Preferences round trip failed.");
            });
            Check("SQLite old history expires", () =>
            {
                using var store = new SqliteHistoryStore(Path.Combine(root, "retention"), 2);
                store.Append(new(DateTimeOffset.UtcNow.AddDays(-10), "Fixture", "old", "expired"));
                store.Append(new(DateTimeOffset.UtcNow, "Fixture", "new", "retained"));
                Assert(store.Read().Count == 1 && store.Read()[0].Summary == "new", "Retention did not expire old history.");
            });
            Check("size units and history retention persist with safe defaults", () =>
            {
                string cache = Path.Combine(root, "display-preferences");
                using (var store = new SqliteHistoryStore(cache))
                    store.SavePreferences(new() { SizeUnits = "Decimal", RetentionDays = 7 });
                using (var reopened = new SqliteHistoryStore(cache))
                {
                    var saved = reopened.LoadPreferences();
                    Assert(saved.SizeUnits == "Decimal" && saved.RetentionDays == 7, "Size units or retention lost on reopen.");
                    reopened.Append(new(DateTimeOffset.UtcNow.AddDays(-8), "Fixture", "expired by saved preference", ""));
                    Assert(reopened.Read().Count == 0, "Reloaded retention was not applied.");
                    reopened.SavePreferences(new() { SizeUnits = "invalid", RetentionDays = 999 });
                    var normalized = reopened.LoadPreferences();
                    Assert(normalized.SizeUnits == "Binary" && normalized.RetentionDays == 365, "Invalid persisted settings were not normalized.");
                }
                string invalidDirectory = Path.Combine(root, "display-memory"); File.WriteAllText(invalidDirectory, "fixture");
                using var fallback = new ResilientHistoryStore(invalidDirectory);
                fallback.SavePreferences(new() { SizeUnits = "Decimal", RetentionDays = 14 });
                Assert(fallback.LoadPreferences().SizeUnits == "Decimal" && fallback.LoadPreferences().RetentionDays == 14, "Memory preference clone lost display settings.");
                fallback.SavePreferences(new() { SizeUnits = "invalid", RetentionDays = 0 });
                Assert(fallback.LoadPreferences().SizeUnits == "Binary" && fallback.LoadPreferences().RetentionDays == 1, "Memory settings were not normalized.");
            });
            Check("all saved preferences survive dispose reopen and history expiry", () =>
            {
                string cache = Path.Combine(root, "restart-preferences");
                var expected = new UserPreferences { Theme = "Dark", SizeUnits = "Decimal", MonitorInTray = true, RetentionDays = 7,
                    CpuThreshold = 83, AvailableMemoryThresholdPercent = 13, SustainedSeconds = 61,
                    ProtectedPaths = [protectedDir, similarDir], HeldUpdates = ["Fixture.Held"], SkippedVersions = new() { ["Fixture.Skipped"] = "2.3.4" } };
                using (var store = new SqliteHistoryStore(cache))
                {
                    store.SavePreferences(new() { RetentionDays = 30 });
                    store.Append(new(DateTimeOffset.UtcNow.AddDays(-10), "Fixture", "expires", ""));
                    store.Append(new(DateTimeOffset.UtcNow, "Fixture", "retained", ""));
                    store.SavePreferences(expected);
                }
                using (var reopened = new ResilientHistoryStore(cache))
                {
                    Assert(reopened.IsPersistent, "Reopened preferences unexpectedly used fallback.");
                    Assert(System.Text.Json.JsonSerializer.Serialize(reopened.LoadPreferences()) == System.Text.Json.JsonSerializer.Serialize(expected), "A saved preference was lost on fresh store creation.");
                    Assert(reopened.Read().Single().Summary == "retained", "Preference save removed current history or did not expire old history.");
                    reopened.Append(new(DateTimeOffset.UtcNow, "Fixture", "later history", ""));
                }
                using var secondRestart = new SqliteHistoryStore(cache);
                Assert(System.Text.Json.JsonSerializer.Serialize(secondRestart.LoadPreferences()) == System.Text.Json.JsonSerializer.Serialize(expected)
                    && secondRestart.Read().Count == 2, "History writes or a second restart reset preferences.");
            });
            Check("locked preference write reports session only and preserves saved disk values", () =>
            {
                string cache = Path.Combine(root, "locked-preferences");
                using var store = new ResilientHistoryStore(cache);
                store.SavePreferences(new() { Theme = "Dark", SustainedSeconds = 61 });
                store.Append(new(DateTimeOffset.UtcNow, "Fixture", "history retained", ""));
                using (var held = new FixtureSqlite(Path.Combine(cache, "dashboard.sqlite3")))
                {
                    held.Execute("BEGIN IMMEDIATE;");
                    store.SavePreferences(new() { Theme = "Light", SustainedSeconds = 73 });
                    Assert(!store.IsPersistent && store.LastNotice?.Contains("will not survive Quit") == true, "Failed write silently claimed persistence.");
                    Assert(store.LoadPreferences().SustainedSeconds == 73, "Failed save did not retain honest session-only preferences.");
                    held.Execute("ROLLBACK;");
                }
                using var reopened = new SqliteHistoryStore(cache);
                Assert(reopened.LoadPreferences().Theme == "Dark" && reopened.LoadPreferences().SustainedSeconds == 61
                    && reopened.Read().Single().Summary == "history retained", "Failed write damaged the previous preferences or history.");
            });
            Check("preference readback rejects an ignored replacement instead of reporting saved", () =>
            {
                string cache = Path.Combine(root, "verify-preferences");
                using var store = new ResilientHistoryStore(cache);
                store.SavePreferences(new() { Theme = "Dark", SustainedSeconds = 61 });
                using (var fixture = new FixtureSqlite(Path.Combine(cache, "dashboard.sqlite3")))
                    fixture.Execute("CREATE TRIGGER fixture_ignore_preference BEFORE INSERT ON preferences BEGIN SELECT RAISE(IGNORE); END;");
                store.SavePreferences(new() { Theme = "Light", SustainedSeconds = 73 });
                Assert(!store.IsPersistent && store.LastNotice?.Contains("memory only") == true, "An ignored write was reported as persisted.");
                using var reopened = new SqliteHistoryStore(cache);
                Assert(reopened.LoadPreferences().Theme == "Dark" && reopened.LoadPreferences().SustainedSeconds == 61, "Failed readback did not preserve the previous disk preferences.");
            });
            Check("SQLite entry cap bounds retained history", () =>
            {
                using var store = new SqliteHistoryStore(Path.Combine(root, "bounded"));
                for (int index = 0; index < SqliteHistoryStore.MaximumEntries + 10; index++)
                    store.Append(new(DateTimeOffset.UtcNow, "Fixture", "entry " + index, "bounded history"));
                Assert(store.Read(limit: 10000).Count == SqliteHistoryStore.MaximumEntries, "History entry cap failed.");
                Assert(store.Read("entry 0").Count == 0, "Oldest history entry retained beyond cap.");
                Assert(new FileInfo(store.DatabasePath).Length <= SqliteHistoryStore.MaximumDatabaseBytes, "Database exceeded cap.");
            });
            Check("SQLite damaged cache preserved", () =>
            {
                string cache = Path.Combine(root, "damaged"); Directory.CreateDirectory(cache);
                File.WriteAllText(Path.Combine(cache, "dashboard.sqlite3"), "invalid fixture sqlite");
                using var store = new SqliteHistoryStore(cache);
                Assert(store.RecoveryNotice is not null && Directory.GetFiles(cache, "*.damaged-*").Length == 1, "Damaged cache was not preserved.");
                store.Append(new(DateTimeOffset.UtcNow, "Fixture", "recovered", ""));
                Assert(store.Read().Count == 1, "Recovered store unusable.");
            });
            Check("unavailable cache uses explicit bounded memory fallback", () =>
            {
                string invalidDirectory = Path.Combine(root, "not-a-directory"); File.WriteAllText(invalidDirectory, "preserve fixture");
                using var store = new ResilientHistoryStore(invalidDirectory);
                Assert(!store.IsPersistent && store.LastNotice?.Contains("memory only") == true, "Fallback silently claimed disk persistence.");
                store.Append(new(DateTimeOffset.UtcNow, "Fixture", "memory history", "readings continue"));
                store.SavePreferences(new() { Theme = "Dark", CpuThreshold = double.NaN });
                Assert(store.Read("memory history").Count == 1 && store.LoadPreferences().Theme == "Dark", "Fallback session unusable.");
                Assert(double.IsFinite(store.LoadPreferences().CpuThreshold), "Invalid numeric preference accepted.");
                Assert(File.ReadAllText(invalidDirectory) == "preserve fixture", "Existing file was altered during fallback.");
            });
        }
        finally
        {
            // The generated fixture root is checked before recursive cleanup. No personal directory is a target.
            string canonical = Path.GetFullPath(root);
            if (canonical.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileName(canonical).StartsWith("PcDashboard-fixtures-", StringComparison.Ordinal))
                Directory.Delete(canonical, true);
        }
        results.AddRange(RecyclingFixtureTests.Run());
        results.AddRange(VolumeCapacityFixtureTests.Run());
        results.AddRange(ActivitySummaryFixtureTests.Run());
        results.AddRange(InnoUninstallFixtureTests.RunAsync().GetAwaiter().GetResult());
        results.AddRange(CleanupManagementFixtureTests.Run());
        return results;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CreateHardLinkW(string fileName, string existingFileName, IntPtr security);

    private static void CreateFixtureJunction(string junction, string target)
    {
        Directory.CreateDirectory(junction);
        string substitute = "\\??\\" + Path.GetFullPath(target);
        byte[] substituteBytes = System.Text.Encoding.Unicode.GetBytes(substitute);
        byte[] printBytes = System.Text.Encoding.Unicode.GetBytes(Path.GetFullPath(target));
        byte[] buffer = new byte[16 + substituteBytes.Length + 2 + printBytes.Length + 2];
        BitConverter.GetBytes(0xA0000003U).CopyTo(buffer, 0);
        BitConverter.GetBytes((ushort)(buffer.Length - 8)).CopyTo(buffer, 4);
        BitConverter.GetBytes((ushort)substituteBytes.Length).CopyTo(buffer, 10);
        BitConverter.GetBytes((ushort)(substituteBytes.Length + 2)).CopyTo(buffer, 12);
        BitConverter.GetBytes((ushort)printBytes.Length).CopyTo(buffer, 14);
        substituteBytes.CopyTo(buffer, 16); printBytes.CopyTo(buffer, 18 + substituteBytes.Length);
        using var handle = CreateFileW(junction, 0x40000000, 0, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid || !DeviceIoControl(handle, 0x000900A4, buffer, buffer.Length, IntPtr.Zero, 0, out _, IntPtr.Zero))
            throw new InvalidOperationException("Fixture junction creation failed: " + Marshal.GetLastWin32Error());
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string path, uint access, uint sharing, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle handle, uint control, byte[] input, int inputSize, IntPtr output, int outputSize, out int returned, IntPtr overlapped);

    private sealed class FixtureSqlite : IDisposable
    {
        private IntPtr database;
        public FixtureSqlite(string path)
        {
            int code = sqlite3_open_v2(path, out database, 2, IntPtr.Zero);
            if (code != 0) { Dispose(); throw new IOException("Fixture SQLite open failed: " + code); }
        }
        public void Execute(string sql)
        {
            int code = sqlite3_exec(database, sql, IntPtr.Zero, IntPtr.Zero, out var error);
            if (error != IntPtr.Zero) sqlite3_free(error);
            if (code != 0) throw new IOException("Fixture SQLite statement failed: " + code);
        }
        public void Dispose() { if (database == IntPtr.Zero) return; sqlite3_close_v2(database); database = IntPtr.Zero; }
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr database, int flags, IntPtr vfs);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_exec(IntPtr database, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, IntPtr callback, IntPtr context, out IntPtr error);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_close_v2(IntPtr database);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern void sqlite3_free(IntPtr memory);
    }
}
