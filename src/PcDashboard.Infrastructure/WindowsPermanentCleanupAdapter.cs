using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PcDashboard.Infrastructure;

/// <summary>Deletes one reviewed file through its exclusive native handle. No pathname deletion or directory recursion.</summary>
public sealed class WindowsPermanentCleanupAdapter : IPermanentCleanupBatchAdapter
{
    public IReadOnlyList<PermanentCleanupOutcome> DeleteBatch(IReadOnlyList<ManagedCleanupItem> items, Func<bool> revalidate, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (items.Count is 0 or > 128 || items.Select(i => i.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != items.Count)
            throw new InvalidOperationException("A bounded exact file group is required.");
        var parents = new List<SafeFileHandle>(); var files = new List<SafeFileHandle>();
        var pinnedParents = new HashSet<string>(StringComparer.OrdinalIgnoreCase); int marked = 0; bool committed = false;
        IReadOnlyList<PermanentCleanupOutcome> All(string detail, bool uncertain = false) => Array.AsReadOnly(items.Select(_ => new PermanentCleanupOutcome(false, false, detail, uncertain)).ToArray());
        try
        {
            foreach (var item in items)
            {
                if (item.Action != "Permanently delete" || !Path.IsPathFullyQualified(item.Path) || item.Path.StartsWith(@"\\", StringComparison.Ordinal) || item.Path.AsSpan(2).Contains(':'))
                    throw new InvalidOperationException("Exact reviewed managed-cleanup files are required.");
                var drive = new DriveInfo(Path.GetPathRoot(item.Path)!);
                if (drive.DriveType != DriveType.Fixed || !drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
                    throw new NotSupportedException("Permanent cleanup is limited to local fixed NTFS files.");
                for (string? parent = Path.GetDirectoryName(item.Path); parent != null; parent = Path.GetDirectoryName(parent))
                {
                    if (!pinnedParents.Add(parent)) continue;
                    var handle = Native.CreateFileW(StoragePathPolicy.ToNativePath(parent), 0x80, 1, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
                    if (handle.IsInvalid) { handle.Dispose(); throw new Win32Exception(Marshal.GetLastWin32Error()); }
                    parents.Add(handle);
                    if (StoragePathPolicy.UnsafeAttributes(StorageFileIdentity.Read(handle).Attributes)) throw new InvalidOperationException("Unsafe cleanup ancestor.");
                }
                var file = Native.CreateFileW(StoragePathPolicy.ToNativePath(item.Path), 0x10000 | 0x80, 0, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
                if (file.IsInvalid) { file.Dispose(); throw new Win32Exception(Marshal.GetLastWin32Error()); }
                files.Add(file);
                var actual = StorageFileIdentity.Read(file);
                if (actual.Identity != item.Identity || actual.Length != item.Bytes || actual.CreationUtc != item.CreationUtc || actual.LastWriteUtc != item.LastWriteUtc
                    || !actual.FinalPath.Equals(item.Path, StringComparison.OrdinalIgnoreCase) || actual.LinkCount != 1 || StoragePathPolicy.UnsafeAttributes(actual.Attributes)
                    || (actual.Attributes & (FileAttributes.Directory | FileAttributes.System | FileAttributes.ReadOnly)) != 0)
                    return All("At least one exact file changed; the entire group was left untouched.");
            }
            // Every main/sidecar file and its ancestors are held before the final group and app-state check.
            if (!revalidate()) return All("File identity, protection, application state or selected group changed; nothing was deleted.");
            cancellationToken.ThrowIfCancellationRequested();
            for (int index = 0; index < files.Count; index++)
            {
                var disposition = new Disposition { DeleteFile = 1 };
                if (!Native.SetFileInformationByHandle(files[index], 4, ref disposition, 1))
                {
                    int error = Marshal.GetLastWin32Error(); bool rolledBack = true;
                    for (int prior = 0; prior < marked; prior++) { var keep = new Disposition(); if (!Native.SetFileInformationByHandle(files[prior], 4, ref keep, 1)) rolledBack = false; }
                    marked = 0;
                    return All(rolledBack ? $"Windows refused preparation (error {error}); all deletion marks were removed before any file handle closed. The group was left intact."
                        : $"Windows refused group preparation (error {error}) and could not remove every deletion mark. Partial removal is possible; inspect the profile before retrying.", !rolledBack);
                }
                marked++;
            }
            // Commit is deliberately short and noncancellable after all files are prepared. Sidecars close first.
            foreach (int index in Enumerable.Range(0, items.Count).OrderBy(index => Sidecar(items[index].Path) ? 0 : 1)) files[index].Dispose();
            committed = true; marked = 0;
            var outcomes = new List<PermanentCleanupOutcome>();
            foreach (var item in items)
            {
                try
                {
                    var after = StorageFileIdentity.Read(item.Path);
                    outcomes.Add(after.Identity == item.Identity ? new(false, false, "Windows accepted removal but the original identity remains visible; outcome is unverified.", true)
                        : new(true, false, "The reviewed file was permanently removed; a replacement now occupies the path and was left untouched. Logical removed bytes are an estimate of space reclaimed."));
                }
                catch (Win32Exception error) when (error.NativeErrorCode is 2 or 3)
                { outcomes.Add(new(true, false, "The exact file was permanently removed and its path is absent. No Recycle Bin restore is available. Reported bytes are logical size; actual volume free-space change can differ.")); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
                { outcomes.Add(new(false, false, "Windows accepted removal, but absence could not be verified. Inspect this location before retrying.", true)); }
            }
            return outcomes.AsReadOnly();
        }
        catch (Exception error) when (marked == 0 && !committed && error is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException or NotSupportedException)
        { return All("No file in this group was deleted because every file could not be exclusively prepared: " + error.Message); }
        finally
        {
            if (!committed && marked > 0)
                foreach (var file in files.Take(marked)) { var keep = new Disposition(); _ = Native.SetFileInformationByHandle(file, 4, ref keep, 1); }
            foreach (var file in files) file.Dispose();
            for (int index = parents.Count - 1; index >= 0; index--) parents[index].Dispose();
        }
    }
    private static bool Sidecar(string path) => path.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) || path.EndsWith("-shm", StringComparison.OrdinalIgnoreCase) || path.EndsWith("-journal", StringComparison.OrdinalIgnoreCase);

    public PermanentCleanupOutcome Delete(ManagedCleanupItem item, Func<bool> revalidate, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (item.Action != "Permanently delete" || !Path.IsPathFullyQualified(item.Path) || item.Path.StartsWith(@"\\", StringComparison.Ordinal) || item.Path.AsSpan(2).Contains(':'))
            throw new InvalidOperationException("An exact reviewed managed-cleanup file is required.");
        string root = Path.GetPathRoot(item.Path)!; var drive = new DriveInfo(root);
        if (drive.DriveType != DriveType.Fixed || !drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("Permanent cleanup is limited to local fixed NTFS files.");
        var parents = new List<SafeFileHandle>(); SafeFileHandle? file = null;
        try
        {
            for (string? parent = Path.GetDirectoryName(item.Path); parent != null; parent = Path.GetDirectoryName(parent))
            {
                // Ancestors cannot be renamed or changed into reparse points while this exact file is acted on.
                var handle = Native.CreateFileW(StoragePathPolicy.ToNativePath(parent), 0x80, 1, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
                if (handle.IsInvalid) { handle.Dispose(); throw new Win32Exception(Marshal.GetLastWin32Error()); }
                parents.Add(handle);
                if (StoragePathPolicy.UnsafeAttributes(StorageFileIdentity.Read(handle).Attributes)) throw new InvalidOperationException("Unsafe cleanup ancestor.");
            }
            // DELETE + READ_ATTRIBUTES; share zero refuses existing or new content readers/writers/deleters.
            file = Native.CreateFileW(StoragePathPolicy.ToNativePath(item.Path), 0x10000 | 0x80, 0, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
            if (file.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            var actual = StorageFileIdentity.Read(file);
            if (actual.Identity != item.Identity || actual.Length != item.Bytes || actual.CreationUtc != item.CreationUtc || actual.LastWriteUtc != item.LastWriteUtc
                || !actual.FinalPath.Equals(item.Path, StringComparison.OrdinalIgnoreCase) || actual.LinkCount != 1
                || StoragePathPolicy.UnsafeAttributes(actual.Attributes) || (actual.Attributes & (FileAttributes.Directory | FileAttributes.System | FileAttributes.ReadOnly)) != 0
                || !revalidate()) return new(false, false, "File identity, protection, application state or selected rule changed; nothing was deleted.");
            cancellationToken.ThrowIfCancellationRequested();
            // FILE_DISPOSITION_INFO uses a one-byte BOOLEAN. Delete occurs when this exclusive handle closes.
            var disposition = new Disposition { DeleteFile = 1 };
            if (!Native.SetFileInformationByHandle(file, 4, ref disposition, 1)) throw new Win32Exception(Marshal.GetLastWin32Error());
            file.Dispose(); file = null;
            try
            {
                var after = StorageFileIdentity.Read(item.Path);
                if (after.Identity == item.Identity) return new(false, false, "Windows accepted deletion but the original identity remains visible; outcome is unverified.", true);
                return new(true, false, "The reviewed file was permanently deleted. A new file now occupies its former path and was left untouched. Reported bytes are logical size, not a measured volume-space increase.");
            }
            catch (Win32Exception error) when (error.NativeErrorCode is 2 or 3)
            { return new(true, false, "The exact file was permanently deleted and its path is absent. No Recycle Bin restore is available. Reported bytes are logical size; actual free-space change can differ."); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
            { return new(false, false, "Windows accepted deletion, but absence could not be verified. Inspect this location before retrying.", true); }
        }
        finally { file?.Dispose(); for (int index = parents.Count - 1; index >= 0; index--) parents[index].Dispose(); }
    }
    [StructLayout(LayoutKind.Sequential)] private struct Disposition { public byte DeleteFile; }
    private static class Native
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] internal static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass, ref Disposition info, uint bytes);
    }
}
