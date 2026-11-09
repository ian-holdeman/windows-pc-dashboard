using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PcDashboard.Infrastructure;

internal sealed record BrowserPrivacyFileSnapshot(StorageFileIdentity Database, StorageFileIdentity? EmptyJournal,
    IReadOnlyList<(string Path, string Identity)> Ancestors)
{
    internal bool SameAs(BrowserPrivacyFileSnapshot other) => Database == other.Database && EmptyJournal == other.EmptyJournal
        && Ancestors.SequenceEqual(other.Ancestors);
}

/// <summary>Pins path ancestors and the exact main file; SQLite owns transaction journals and no sidecar is deleted by this adapter.</summary>
internal sealed class BrowserPrivacyFiles : IDisposable
{
    private readonly string databasePath;
    private readonly List<SafeFileHandle> parents = [];
    private readonly List<(string Path, string Identity)> identities = [];
    private SafeFileHandle? database, journal;
    internal BrowserPrivacyFileSnapshot Snapshot { get; }
    internal BrowserPrivacyFiles(string path, bool writable, IReadOnlyList<string> protection)
    {
        databasePath = path;
        try
        {
            ValidateProtection(path, protection);
            var drive = new DriveInfo(Path.GetPathRoot(path)!);
            if (drive.DriveType != DriveType.Fixed || !drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Selective cookie cleanup requires an ordinary local fixed NTFS profile.");
            for (string? parent = Path.GetDirectoryName(path); parent != null; parent = Path.GetDirectoryName(parent))
            {
                var handle = Open(parent, 0x80, 1, directory: true); parents.Add(handle);
                var identity = StorageFileIdentity.Read(handle);
                if (StoragePathPolicy.UnsafeAttributes(identity.Attributes) || !identity.FinalPath.Equals(parent, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Cookie database ancestor is linked, cloud-only or resolves elsewhere.");
                identities.Add((parent, identity.Identity));
            }
            // Analysis denies write/delete. Execution permits SQLite's writer while preventing replacement/rename.
            database = Open(path, writable ? 0x80U : 0x80000000U | 0x80U, writable ? 3U : 1U, directory: false);
            var main = StorageFileIdentity.Read(database); ValidateFile(main, path);
            if (main.Length is < 100 or > BrowserPrivacyManager.MaximumDatabaseBytes)
                throw new InvalidOperationException("Cookie database size is outside the supported 100-byte–128-MiB bound.");
            var sidecars = InspectSidecars(path, protection);
            if (sidecars != null)
            {
                journal = Open(path + "-journal", writable ? 0x80U : 0x80000000U | 0x80U, writable ? 3U : 1U, directory: false);
                var actual = StorageFileIdentity.Read(journal);
                if (actual != sidecars) throw new InvalidOperationException("The rollback journal changed while being pinned.");
            }
            Snapshot = new(main, sidecars, Array.AsReadOnly(identities.ToArray()));
        }
        catch { Dispose(); throw; }
    }
    internal void VerifyInitialSnapshot(BrowserPrivacyFileSnapshot expected, IReadOnlyList<string> protection)
    {
        ValidateProtection(databasePath, protection);
        var now = new BrowserPrivacyFileSnapshot(StorageFileIdentity.Read(database!), InspectSidecars(databasePath, protection), identities);
        if (!now.SameAs(expected)) throw new InvalidOperationException("Cookie database, journal or profile identity changed since analysis; analyze again.");
    }
    internal void VerifySqliteHandle(StorageFileIdentity actual, bool unchanged)
    {
        ValidateFile(actual, databasePath);
        if (actual.Identity != Snapshot.Database.Identity || actual.CreationUtc != Snapshot.Database.CreationUtc
            || (unchanged && actual != Snapshot.Database)) throw new InvalidOperationException("SQLite opened a different or changed cookie database identity.");
    }
    internal void VerifyTransactionPaths(IReadOnlyList<string> protection)
    {
        ValidateProtection(databasePath, protection);
        var actual = StorageFileIdentity.Read(database!); VerifySqliteHandle(actual, unchanged: false);
        foreach (string suffix in new[] { "-journal", "-wal", "-shm" })
        {
            string path = databasePath + suffix;
            var current = TryIdentity(path);
            if (current == null) continue;
            ValidateProtection(path, protection); ValidateFile(current, path);
            if (current.Length > BrowserPrivacyManager.MaximumDatabaseBytes) throw new InvalidOperationException("A transaction sidecar exceeds the supported size bound.");
            if (suffix == "-journal" && Snapshot.EmptyJournal != null && current.Identity != Snapshot.EmptyJournal.Identity)
                throw new InvalidOperationException("The reviewed empty rollback journal was replaced.");
        }
    }
    internal static void ValidateProtection(string path, IReadOnlyList<string> protection)
    {
        string parent = Path.GetDirectoryName(path)!;
        if (!new StoragePathPolicy(parent, protection.Concat(StorageScanner.DefaultProtectedPaths())).AllowsCookieRecords(path, out var reason))
            throw new InvalidOperationException("Cookie records are protected or inaccessible: " + reason + ".");
    }
    private static StorageFileIdentity? InspectSidecars(string path, IReadOnlyList<string> protection)
    {
        StorageFileIdentity? emptyJournal = null;
        foreach (string suffix in new[] { "-journal", "-wal", "-shm" })
        {
            string sidecar = path + suffix; var identity = TryIdentity(sidecar);
            if (identity == null) continue;
            ValidateProtection(sidecar, protection); ValidateFile(identity, sidecar);
            if (suffix != "-journal" || identity.Length != 0)
                throw new InvalidOperationException("Pending cookie journal/WAL files remain. Close the browser normally; if necessary reopen and close it so it can checkpoint, then analyze again. Sidecars are never deleted to bypass this check.");
            emptyJournal = identity;
        }
        return emptyJournal;
    }
    private static StorageFileIdentity? TryIdentity(string path)
    {
        try { return StorageFileIdentity.Read(path); }
        catch (Win32Exception error) when (error.NativeErrorCode is 2 or 3) { return null; }
    }
    private static void ValidateFile(StorageFileIdentity identity, string path)
    {
        if (!identity.FinalPath.Equals(path, StringComparison.OrdinalIgnoreCase) || identity.LinkCount != 1
            || StoragePathPolicy.UnsafeAttributes(identity.Attributes) || (identity.Attributes & (FileAttributes.Directory | FileAttributes.ReadOnly | FileAttributes.System)) != 0)
            throw new InvalidOperationException("Cookie database or sidecar is linked, protected, readonly or resolves elsewhere.");
    }
    private static SafeFileHandle Open(string path, uint access, uint sharing, bool directory)
    {
        var handle = CreateFileW(StoragePathPolicy.ToNativePath(path), access, sharing, IntPtr.Zero, 3, directory ? 0x02200000U : 0x00200000U, IntPtr.Zero);
        if (handle.IsInvalid) { int error = Marshal.GetLastWin32Error(); handle.Dispose(); throw new Win32Exception(error); }
        return handle;
    }
    public void Dispose()
    {
        journal?.Dispose(); journal = null; database?.Dispose(); database = null;
        for (int index = parents.Count - 1; index >= 0; index--) parents[index].Dispose(); parents.Clear();
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
}
