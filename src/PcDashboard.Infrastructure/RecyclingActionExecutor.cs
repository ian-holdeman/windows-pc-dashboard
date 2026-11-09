using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace PcDashboard.Infrastructure;

public sealed record CleanupActionResult(string Path, string Status, string Detail, long Bytes);
public sealed record RecyclingOutcome(bool Recycled, bool Cancelled, string Detail, bool Unverified = false);

/// <summary>Injection seam for fixture testing. The production adapter is WindowsRecycleBinAdapter.</summary>
public interface IRecyclingAdapter
{
    RecyclingOutcome Recycle(CleanupCandidate item, Func<bool> revalidate, CancellationToken cancellationToken);
}

public sealed class CleanupApproval
{
    private readonly CleanupReviewPlan plan;
    private readonly string fingerprint;
    private readonly long issued = System.Diagnostics.Stopwatch.GetTimestamp();
    private int consumed;
    internal CleanupApproval(CleanupReviewPlan plan) { this.plan = plan; fingerprint = plan.Fingerprint; }
    internal bool Consume(CleanupReviewPlan target) => ReferenceEquals(plan, target) && fingerprint == target.Fingerprint &&
        System.Diagnostics.Stopwatch.GetElapsedTime(issued) < TimeSpan.FromMinutes(10) && Interlocked.Exchange(ref consumed, 1) == 0;
}

/// <summary>Executes exactly a reviewed selection. Never permanently deletes, empties the bin, elevates or restarts.</summary>
public sealed class RecyclingActionExecutor
{
    private readonly IRecyclingAdapter adapter;
    public RecyclingActionExecutor(IRecyclingAdapter? adapter = null) => this.adapter = adapter ?? new WindowsRecycleBinAdapter();
    public CleanupApproval Approve(CleanupReviewPlan plan)
    {
        if (plan.Items.Count == 0) throw new InvalidOperationException("Select at least one exact file before reviewing recycling.");
        return new(plan);
    }

    public Task<IReadOnlyList<CleanupActionResult>> ExecuteAsync(CleanupReviewPlan plan, CleanupApproval approval,
        IEnumerable<string> protectedPaths, CancellationToken cancellationToken, Action<CleanupActionResult>? itemCompleted = null)
    {
        if (!approval.Consume(plan)) throw new InvalidOperationException("This approval is expired, already used, or belongs to a different plan. Review the exact selection again.");
        string[] protection = protectedPaths.Concat(StorageScanner.DefaultProtectedPaths()).ToArray();
        var completion = new TaskCompletionSource<IReadOnlyList<CleanupActionResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            var results = new List<CleanupActionResult>();
            bool callbackFailed = false;
            void Record(CleanupActionResult result)
            {
                results.Add(result);
                if (itemCompleted is null || callbackFailed) return;
                try { itemCompleted(result); }
                catch
                {
                    callbackFailed = true;
                    results[^1] = result with { Detail = result.Detail + " The outcome callback failed; remaining actions were stopped. This completed result remains recorded in the returned batch." };
                }
            }
            try
            {
                var policy = new StoragePathPolicy(plan.Root, protection);
                foreach (var item in plan.Items)
                {
                    if (callbackFailed)
                    { Record(new(item.Path, "Skipped", "Not started because the preceding outcome could not be delivered to the history callback.", item.Bytes)); continue; }
                    if (cancellationToken.IsCancellationRequested)
                    { Record(new(item.Path, "Cancelled", "Not started. Earlier completed recycling remains completed.", item.Bytes)); continue; }
                    try
                    {
                        if (!policy.Allows(item.Path, out var reason))
                        { Record(new(item.Path, "Skipped", reason, item.Bytes)); continue; }
                        using var lease = RecyclingLease.Acquire(item, policy);
                        var outcome = adapter.Recycle(item, () => !cancellationToken.IsCancellationRequested && lease.Revalidate(item, policy), cancellationToken);
                        Record(new(item.Path, outcome.Recycled ? "Recycled" : outcome.Cancelled ? "Cancelled" : outcome.Unverified ? "Unverified" : "Failed", outcome.Detail, item.Bytes));
                    }
                    catch (OperationCanceledException) { Record(new(item.Path, "Cancelled", "Cancelled before verified completion.", item.Bytes)); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException or COMException or NotSupportedException)
                    { Record(new(item.Path, "Skipped", SafeError(ex), item.Bytes)); }
                }
                completion.SetResult(results.AsReadOnly());
            }
            catch (Exception error) { completion.SetException(error); }
        }) { IsBackground = true, Name = "PC Dashboard recycling" };
        worker.SetApartmentState(ApartmentState.STA); worker.Start();
        return completion.Task;
    }

    private static string SafeError(Exception error) => error switch
    {
        UnauthorizedAccessException => "Access denied; no elevation or permanent-delete fallback attempted.",
        Win32Exception win32 => $"File is locked or metadata access failed (Windows {win32.NativeErrorCode}); skipped.",
        COMException com => $"Windows recycling failed (0x{com.HResult:X8}); no permanent-delete fallback attempted.",
        IOException => "File or ancestor is locked, missing, or changed; skipped.",
        _ => error.Message
    };
}

internal sealed class RecyclingLease : IDisposable
{
    private readonly List<SafeFileHandle> parents = [];
    private SafeFileHandle? file;
    internal static RecyclingLease Acquire(CleanupCandidate item, StoragePathPolicy policy)
    {
        var lease = new RecyclingLease();
        try
        {
            if (!Path.IsPathFullyQualified(item.Path) || item.Path.StartsWith("\\\\", StringComparison.Ordinal) || item.Path.AsSpan(2).Contains(':'))
                throw new NotSupportedException("Only ordinary, fully qualified local files are eligible; network paths and alternate streams are excluded.");
            string root = Path.GetPathRoot(item.Path) ?? throw new NotSupportedException("Drive identity unavailable.");
            var drive = new DriveInfo(root);
            if (drive.DriveType != DriveType.Fixed || !drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException("Recycling is limited to local fixed NTFS volumes in this build.");
            for (string? parent = Path.GetDirectoryName(item.Path); parent is not null; parent = Path.GetDirectoryName(parent))
            {
                // Deny write/delete opens to each ancestor while Shell performs this one file operation.
                // This prevents directory rename and reparse replacement through the approved path.
                var handle = Native.CreateFileW(parent, 0x81, 1, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
                if (handle.IsInvalid) { handle.Dispose(); throw new Win32Exception(Marshal.GetLastWin32Error()); }
                lease.parents.Add(handle);
                var meta = StorageFileIdentity.Read(handle);
                if (StoragePathPolicy.UnsafeAttributes(meta.Attributes)) throw new IOException("Unsafe ancestor.");
            }
            // Shell must be allowed DELETE sharing; deny content writers and retain identity through completion.
            // The final callback rechecks both this handle and the actual queued path immediately before Shell acts.
            lease.file = Native.CreateFileW(item.Path, 0x80000000, 1 | 4, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
            if (lease.file.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            if (!lease.Revalidate(item, policy)) throw new InvalidOperationException("File identity, size, timestamps, protection or type changed; rescan before recycling.");
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }
    internal bool Revalidate(CleanupCandidate expected, StoragePathPolicy policy)
    {
        try
        {
            if (file is null || !policy.Allows(expected.Path, out _)) return false;
            var held = StorageFileIdentity.Read(file);
            var current = StorageFileIdentity.Read(expected.Path);
            const FileAttributes excluded = FileAttributes.Directory | FileAttributes.System | FileAttributes.ReadOnly;
            return held.Identity == current.Identity && current.Identity == expected.Identity && current.Length == expected.Bytes &&
                current.CreationUtc == expected.CreationUtc && current.LastWriteUtc == expected.LastWriteUtc &&
                current.LinkCount == 1 && !StoragePathPolicy.UnsafeAttributes(current.Attributes) &&
                (current.Attributes & excluded) == 0 && policy.Allows(current.FinalPath, out _);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception) { return false; }
    }
    public void Dispose() { file?.Dispose(); for (int i = parents.Count - 1; i >= 0; i--) parents[i].Dispose(); parents.Clear(); }
    private static class Native
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern SafeFileHandle CreateFileW(string path, uint access, uint sharing, IntPtr security, uint creation, uint flags, IntPtr template);
    }
}

/// <summary>Native adapter. Only the explicitly confirmed application workflow may call this class.</summary>
public sealed class WindowsRecycleBinAdapter : IRecyclingAdapter
{
    public RecyclingOutcome Recycle(CleanupCandidate item, Func<bool> revalidate, CancellationToken cancellationToken)
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA) throw new InvalidOperationException("Windows recycling requires the dedicated STA worker.");
        cancellationToken.ThrowIfCancellationRequested();
        string root = Path.GetPathRoot(item.Path)!;
        var bin = new RecycleBinInfo { Size = (uint)Marshal.SizeOf<RecycleBinInfo>() };
        if (SHQueryRecycleBinW(root, ref bin) < 0) return new(false, false, "Recycle Bin is unavailable for this volume; file left in place.");
        if (RecycleDisabled()) return new(false, false, "Windows policy disables recycling; file left in place.");
        IFileOperation? operation = null;
        IShellItem? shellItem = null;
        var sink = new RecyclingSink(item, revalidate, cancellationToken);
        try
        {
            var type = Type.GetTypeFromCLSID(new("3AD05575-8857-4850-9277-11B85BDB8E09"), true)!;
            operation = (IFileOperation)Activator.CreateInstance(type)!;
            // RECYCLEONDELETE is the explicit Windows 8+ recycling contract. Never set NOCONFIRMATION.
            // NO_CONNECTED_ELEMENTS ensures only the approved file is operated on; no companion folders.
            const uint flags = 0x00080000 | 0x20000000 | 0x0040 | 0x0400 | 0x00100000 | 0x00800000 | 0x1000 | 0x2000 | 0x0004;
            Marshal.ThrowExceptionForHR(operation.SetOperationFlags(flags));
            var iid = typeof(IShellItem).GUID;
            Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(item.Path, IntPtr.Zero, ref iid, out shellItem));
            Marshal.ThrowExceptionForHR(operation.DeleteItem(shellItem, sink));
            int hr = operation.PerformOperations();
            operation.GetAnyOperationsAborted(out bool aborted);
            if (sink.Recycled) return new(true, false, "Verified by Windows: moved to Recycle Bin. Space remains occupied until the item leaves the bin; restore is available through Windows Recycle Bin.");
            if (sink.RejectedReason is not null) return new(false, cancellationToken.IsCancellationRequested, sink.RejectedReason);
            if (aborted || cancellationToken.IsCancellationRequested) return new(false, true, "Windows reports the operation was cancelled; no recycled item was verified.");
            return new(false, false, sink.PostReceived ? $"Windows did not verify this file's identity in the Recycle Bin (0x{sink.Result:X8}); inspect Recycle Bin and History before retrying." : $"Windows did not report per-file completion (0x{hr:X8}); outcome is unverified.", Unverified: true);
        }
        finally
        {
            if (shellItem is not null && Marshal.IsComObject(shellItem)) Marshal.FinalReleaseComObject(shellItem);
            if (operation is not null && Marshal.IsComObject(operation)) Marshal.FinalReleaseComObject(operation);
            GC.KeepAlive(sink);
        }
    }

    private static bool RecycleDisabled()
    {
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var policy = hive.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer");
            if (policy?.GetValue("NoRecycleFiles") is int value && value != 0) return true;
        }
        return false;
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public sealed class RecyclingSink(CleanupCandidate item, Func<bool> revalidate, CancellationToken token) : IFileOperationProgressSink
    {
        public bool Recycled { get; private set; }
        public bool PostReceived { get; private set; }
        public int Result { get; private set; }
        public string? RejectedReason { get; private set; }
        private const int Abort = unchecked((int)0x80004004);
        public int PreDeleteItem(uint flags, IShellItem target)
        {
            try
            {
                if ((flags & 0x80) == 0) { RejectedReason = "Windows proposed a non-recycling delete; the operation was refused."; return Abort; }
                if (token.IsCancellationRequested) { RejectedReason = "Cancelled before this file was recycled."; return Abort; }
                if (!Matches(target) || !revalidate()) { RejectedReason = "Queued file or protection changed immediately before recycling; operation refused."; return Abort; }
                return 0;
            }
            catch { RejectedReason = "Final file validation failed; recycling refused."; return Abort; }
        }
        public int PostDeleteItem(uint flags, IShellItem target, int hrDelete, IShellItem? recycled)
        {
            PostReceived = true; Result = hrDelete;
            Recycled = false;
            if (hrDelete >= 0 && recycled is not null && (flags & 0x80) != 0)
            {
                try
                {
                    recycled.GetDisplayName(0x80058000, out var name);
                    try
                    {
                        string path = Marshal.PtrToStringUni(name) ?? "";
                        var actual = StorageFileIdentity.Read(path);
                        Recycled = actual.Identity == item.Identity && actual.Length == item.Bytes && actual.LastWriteUtc == item.LastWriteUtc;
                    }
                    finally { Marshal.FreeCoTaskMem(name); }
                }
                catch { /* A missing post-operation identity is explicitly unverified, never success. */ }
            }
            return Recycled ? 0 : Abort;
        }
        private bool Matches(IShellItem target)
        {
            target.GetDisplayName(0x80058000, out var name);
            try { return StoragePathPolicy.Canonical(Marshal.PtrToStringUni(name) ?? "").Equals(StoragePathPolicy.Canonical(item.Path), StringComparison.OrdinalIgnoreCase); }
            finally { Marshal.FreeCoTaskMem(name); }
        }
        public int StartOperations() => 0;
        public int FinishOperations(int result) => 0;
        public int PreRenameItem(uint flags, IShellItem item, string name) => Abort;
        public int PostRenameItem(uint flags, IShellItem item, string name, int result, IShellItem newItem) => 0;
        public int PreMoveItem(uint flags, IShellItem item, IShellItem destination, string name) => Abort;
        public int PostMoveItem(uint flags, IShellItem item, IShellItem destination, string name, int result, IShellItem newItem) => 0;
        public int PreCopyItem(uint flags, IShellItem item, IShellItem destination, string name) => Abort;
        public int PostCopyItem(uint flags, IShellItem item, IShellItem destination, string name, int result, IShellItem newItem) => 0;
        public int PreNewItem(uint flags, IShellItem destination, string name) => Abort;
        public int PostNewItem(uint flags, IShellItem destination, string name, string template, uint attributes, int result, IShellItem newItem) => 0;
        public int UpdateProgress(uint total, uint completed) => token.IsCancellationRequested ? Abort : 0;
        public int ResetTimer() => 0;
        public int PauseTimer() => 0;
        public int ResumeTimer() => 0;
    }

    [StructLayout(LayoutKind.Sequential)] private struct RecycleBinInfo { public uint Size; public long Bytes, Items; }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHQueryRecycleBinW(string root, ref RecycleBinInfo info);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)] private static extern int SHCreateItemFromParsingName(string path, IntPtr binding, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IShellItem item);

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IShellItem
    {
        void BindToHandler(IntPtr context, ref Guid handler, ref Guid iid, out IntPtr result);
        void GetParent(out IShellItem parent);
        void GetDisplayName(uint name, out IntPtr result);
        void GetAttributes(uint mask, out uint attributes);
        void Compare(IShellItem other, uint hint, out int order);
    }
    [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        [PreserveSig] int Advise(IFileOperationProgressSink sink, out uint cookie);
        [PreserveSig] int Unadvise(uint cookie);
        [PreserveSig] int SetOperationFlags(uint flags);
        [PreserveSig] int SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);
        [PreserveSig] int SetProgressDialog(IntPtr dialog);
        [PreserveSig] int SetProperties(IntPtr properties);
        [PreserveSig] int SetOwnerWindow(IntPtr owner);
        [PreserveSig] int ApplyPropertiesToItem(IShellItem item);
        [PreserveSig] int ApplyPropertiesToItems(IntPtr items);
        [PreserveSig] int RenameItem(IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string name, IFileOperationProgressSink sink);
        [PreserveSig] int RenameItems(IntPtr items, [MarshalAs(UnmanagedType.LPWStr)] string name);
        [PreserveSig] int MoveItem(IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name, IFileOperationProgressSink sink);
        [PreserveSig] int MoveItems(IntPtr items, IShellItem destination);
        [PreserveSig] int CopyItem(IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name, IFileOperationProgressSink sink);
        [PreserveSig] int CopyItems(IntPtr items, IShellItem destination);
        [PreserveSig] int DeleteItem(IShellItem item, IFileOperationProgressSink sink);
        [PreserveSig] int DeleteItems(IntPtr items);
        [PreserveSig] int NewItem(IShellItem destination, uint attributes, [MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.LPWStr)] string template, IFileOperationProgressSink sink);
        [PreserveSig] int PerformOperations();
        [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }
    [ComVisible(true), Guid("04B0F1A7-9490-44BC-96E1-4296A31252E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IFileOperationProgressSink
    {
        [PreserveSig] int StartOperations();
        [PreserveSig] int FinishOperations(int result);
        [PreserveSig] int PreRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string name);
        [PreserveSig] int PostRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string name, int result, IShellItem newItem);
        [PreserveSig] int PreMoveItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name);
        [PreserveSig] int PostMoveItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name, int result, IShellItem newItem);
        [PreserveSig] int PreCopyItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name);
        [PreserveSig] int PostCopyItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name, int result, IShellItem newItem);
        [PreserveSig] int PreDeleteItem(uint flags, IShellItem item);
        [PreserveSig] int PostDeleteItem(uint flags, IShellItem item, int result, IShellItem? recycled);
        [PreserveSig] int PreNewItem(uint flags, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name);
        [PreserveSig] int PostNewItem(uint flags, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.LPWStr)] string template, uint attributes, int result, IShellItem newItem);
        [PreserveSig] int UpdateProgress(uint total, uint completed);
        [PreserveSig] int ResetTimer();
        [PreserveSig] int PauseTimer();
        [PreserveSig] int ResumeTimer();
    }
}
