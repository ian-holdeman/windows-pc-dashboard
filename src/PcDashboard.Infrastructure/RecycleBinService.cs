using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using PcDashboard.Core;

namespace PcDashboard.Infrastructure;

public sealed record RecycleBinVolume(string VolumeId, string RootPath, long? ItemCount, long? Bytes,
    DateTimeOffset CheckedUtc, bool Available, string Detail, string SnapshotFingerprint);
public sealed record RecycleBinApproval(string PlanId, string Fingerprint);
public sealed record RecycleBinOutcome(string VolumeId, string RootPath, string Status, string Detail, bool Succeeded,
    bool EffectsUnknown, long? ReportedBytesBefore, long? ReportedBytesAfter);
public sealed record RecycleBinNativeOutcome(bool Attempted, int HResult, string Detail);
public interface IRecycleBinBackend
{
    IReadOnlyList<string> GetVolumeRoots();
    Task<RecycleBinVolume> InspectAsync(string root, CancellationToken cancellationToken);
    Task<RecycleBinNativeOutcome> EmptyAsync(RecycleBinVolume expected);
}
public sealed class RecycleBinPlan
{
    private int consumed;
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public IReadOnlyList<RecycleBinVolume> Volumes { get; }
    public string Fingerprint { get; }
    public string Consequence => "Permanently empty your Recycle Bin on these selected volumes. These items cannot be restored through the dashboard or Recycle Bin. Windows empties the whole selected bin: items arriving after the final check can also be permanently removed. Do not delete or restore other files while this runs. This does not wipe free space or promise an exact increase in available disk space. Cancellation stops later volumes; an empty operation already started is allowed to finish.";
    internal long CreatedTicks { get; }
    internal RecycleBinPlan(IEnumerable<RecycleBinVolume> values, long ticks)
    {
        Volumes = new ReadOnlyCollection<RecycleBinVolume>(values.ToArray()); CreatedTicks = ticks;
        Fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { Id, Volumes })));
    }
    public RecycleBinApproval Approve() => new(Id, Fingerprint);
    internal bool Consume(RecycleBinApproval approval) => approval.PlanId == Id && approval.Fingerprint == Fingerprint && Interlocked.CompareExchange(ref consumed, 1, 0) == 0;
}

/// <summary>Separate explicit permanent action. Cache cleanup never calls this service implicitly.</summary>
public sealed class RecycleBinService
{
    private readonly IRecycleBinBackend backend;
    private readonly IClock clock;
    private static readonly SemaphoreSlim ActionGate = new(1, 1);
    public RecycleBinService(IRecycleBinBackend? backend = null, IClock? clock = null)
    { this.backend = backend ?? new WindowsRecycleBinBackend(); this.clock = clock ?? new SystemClock(); }
    public async Task<IReadOnlyList<RecycleBinVolume>> InspectAsync(CancellationToken cancellationToken)
    {
        var values = new List<RecycleBinVolume>();
        var roots = await Task.Run(() => backend.GetVolumeRoots().Take(32).ToArray(), cancellationToken).ConfigureAwait(false);
        foreach (string root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            values.Add(await backend.InspectAsync(root, cancellationToken).ConfigureAwait(false));
        }
        return new ReadOnlyCollection<RecycleBinVolume>(values);
    }
    public async Task<RecycleBinPlan> PrepareAsync(IEnumerable<RecycleBinVolume> selected, CancellationToken cancellationToken)
    {
        var source = selected.Take(33).ToArray();
        if (source.Length is 0 or > 32 || source.Select(x => x.RootPath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != source.Length
            || source.Select(x => x.VolumeId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != source.Length)
            throw new InvalidOperationException("Select distinct nonempty Recycle Bins to review.");
        var current = new List<RecycleBinVolume>();
        foreach (var volume in source)
        {
            Validate(volume); cancellationToken.ThrowIfCancellationRequested();
            var latest = await backend.InspectAsync(volume.RootPath, cancellationToken).ConfigureAwait(false);
            if (!Matches(volume, latest)) throw new InvalidOperationException("A selected Recycle Bin changed. Inspect and review it again.");
            current.Add(latest);
        }
        return new(current, clock.Timestamp);
    }
    public async Task<IReadOnlyList<RecycleBinOutcome>> ExecuteAsync(RecycleBinPlan plan, RecycleBinApproval approval,
        bool permanentAndNewArrivalsAcknowledged, CancellationToken cancellationToken, Action<RecycleBinOutcome>? completed = null)
    {
        if (!permanentAndNewArrivalsAcknowledged) throw new InvalidOperationException("Acknowledge permanent removal and the whole-bin new-arrival consequence before continuing.");
        if (!plan.Consume(approval) || clock.Elapsed(plan.CreatedTicks, clock.Timestamp) is var age && (age < TimeSpan.Zero || age > TimeSpan.FromMinutes(15)))
            throw new InvalidOperationException("This review is expired, already used or does not match the exact selected bins.");
        bool acquired = await ActionGate.WaitAsync(0, cancellationToken).ConfigureAwait(false);
        if (!acquired) throw new InvalidOperationException("Another dashboard Recycle Bin empty operation is running.");
        var outcomes = new List<RecycleBinOutcome>(); bool callbackFailed = false;
        void Record(RecycleBinOutcome outcome)
        {
            outcomes.Add(outcome);
            if (completed == null || callbackFailed) return;
            try { completed(outcome); }
            catch { callbackFailed = true; outcomes[^1] = outcome with { Detail = outcome.Detail + " Outcome recording failed; later volumes were stopped. Retain this returned result." }; }
        }
        try
        {
            foreach (var item in plan.Volumes)
            {
                if (callbackFailed || cancellationToken.IsCancellationRequested)
                { Record(new(item.VolumeId, item.RootPath, "Cancelled", "Not started. Earlier completed operations remain completed.", false, false, item.Bytes, null)); continue; }
                bool attempted = false;
                try
                {
                    var current = await backend.InspectAsync(item.RootPath, cancellationToken).ConfigureAwait(false);
                    if (!Matches(item, current)) { Record(new(item.VolumeId, item.RootPath, "Changed", "Volume identity or bin contents changed; nothing was emptied on this volume.", false, false, item.Bytes, current.Bytes)); continue; }
                    cancellationToken.ThrowIfCancellationRequested();
                    attempted = true; // Once the adapter boundary is entered, a thrown result cannot prove that no effects occurred.
                    var native = await backend.EmptyAsync(item).ConfigureAwait(false); attempted = native.Attempted;
                    if (!native.Attempted) { Record(new(item.VolumeId, item.RootPath, "Changed", native.Detail, false, false, item.Bytes, null)); continue; }
                    var after = await backend.InspectAsync(item.RootPath, CancellationToken.None).ConfigureAwait(false);
                    bool verified = native.HResult == 0 && after.Available && after.VolumeId == item.VolumeId && after.ItemCount == 0 && after.Bytes == 0;
                    Record(new(item.VolumeId, item.RootPath, verified ? "Emptied" : "Unverified",
                        verified ? "Windows completed the permanent empty operation and this volume's bin now reports zero items and bytes. Actual free-space change is not measured."
                            : $"Windows returned 0x{unchecked((uint)native.HResult):X8}; an empty bin could not be verified. Some items may have been removed or new items may have arrived. " + native.Detail,
                        verified, !verified, item.Bytes, after.Available ? after.Bytes : null));
                }
                catch (OperationCanceledException) when (!attempted) { Record(new(item.VolumeId, item.RootPath, "Cancelled", "Stopped before emptying this volume.", false, false, item.Bytes, null)); }
                catch (Exception error) when (error is IOException or Win32Exception or InvalidOperationException or UnauthorizedAccessException or System.Security.SecurityException)
                { Record(new(item.VolumeId, item.RootPath, attempted ? "Unverified" : "Failed", "Recycle Bin operation could not be verified (" + error.GetType().Name + ").", false, attempted, item.Bytes, null)); }
            }
        }
        finally { ActionGate.Release(); }
        return new ReadOnlyCollection<RecycleBinOutcome>(outcomes);
    }
    internal static void Validate(RecycleBinVolume value)
    {
        if (!value.Available || value.ItemCount is null or <= 0 || value.Bytes is null or < 0
            || !Regex.IsMatch(value.RootPath, @"^[A-Za-z]:\\$") || !VolumeCapacityHistoryStore.TryVolumeId(value.VolumeId, out _)
            || !Regex.IsMatch(value.SnapshotFingerprint, "^[A-F0-9]{64}$")) throw new InvalidOperationException("Only an inspected nonempty fixed NTFS volume can be approved.");
    }
    internal static bool Matches(RecycleBinVolume a, RecycleBinVolume b) => b.Available && a.VolumeId.Equals(b.VolumeId, StringComparison.OrdinalIgnoreCase)
        && a.RootPath.Equals(b.RootPath, StringComparison.OrdinalIgnoreCase) && a.ItemCount == b.ItemCount && a.Bytes == b.Bytes && a.SnapshotFingerprint == b.SnapshotFingerprint;
}

public sealed class WindowsRecycleBinBackend : IRecycleBinBackend
{
    private const int MaximumMetadataEntries = 50_000;
    public IReadOnlyList<string> GetVolumeRoots() => DriveInfo.GetDrives().Where(x => x.DriveType == DriveType.Fixed).Take(32).Select(x => x.RootDirectory.FullName).ToArray();
    public Task<RecycleBinVolume> InspectAsync(string root, CancellationToken cancellationToken) => OnSta(() => Inspect(root, cancellationToken));
    public Task<RecycleBinNativeOutcome> EmptyAsync(RecycleBinVolume expected) => OnSta(() =>
    {
        RecycleBinService.Validate(expected);
        var immediatelyBefore = Inspect(expected.RootPath, CancellationToken.None);
        if (!RecycleBinService.Matches(expected, immediatelyBefore)) return new RecycleBinNativeOutcome(false, 0, "The final volume/content check changed. Nothing was emptied.");
        // Never null/empty root: that would empty every drive. The caller explicitly approved this whole-volume race.
        int status = SHEmptyRecycleBinW(IntPtr.Zero, expected.RootPath, 1 | 2 | 4);
        return new RecycleBinNativeOutcome(true, status, "Whole-volume Shell action; there is no per-item result or guaranteed undo.");
    });
    private static RecycleBinVolume Inspect(string root, CancellationToken cancellationToken)
    {
        string volume = ""; var now = DateTimeOffset.UtcNow;
        try
        {
            if (!Regex.IsMatch(root, @"^[A-Za-z]:\\$")) throw new InvalidOperationException("A single drive root is required.");
            root = char.ToUpperInvariant(root[0]) + @":\";
            var drive = new DriveInfo(root);
            if (!drive.IsReady || drive.DriveType != DriveType.Fixed || !drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Only ready fixed NTFS volumes are supported.");
            var name = new StringBuilder(64);
            if (!GetVolumeNameForVolumeMountPointW(root, name, (uint)name.Capacity) || !VolumeCapacityHistoryStore.TryVolumeId(name.ToString(), out volume)) throw new Win32Exception(Marshal.GetLastWin32Error());
            using var identity = WindowsIdentity.GetCurrent(); string sid = identity.User?.Value ?? throw new InvalidOperationException("Current-user identity is unavailable.");
            var before = Query(root); string fingerprint = Fingerprint(root, volume, sid, cancellationToken); var after = Query(root);
            if (before != after) throw new InvalidOperationException("The bin changed during inspection. Inspect again.");
            if (after.Count > 0 && !Directory.Exists(Path.Combine(root, "$Recycle.Bin", sid))) throw new InvalidOperationException("Shell totals could not be bound to current-user bin metadata.");
            return new(volume, root, after.Count, after.Bytes, now, true,
                "Current-user Shell totals; logical reported bytes, not guaranteed reclaimed space. No items are preselected.", fingerprint);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException or Win32Exception or System.Security.SecurityException)
        { return new(volume, root, null, null, now, false, "Unavailable: " + (error is InvalidOperationException ? error.Message : error is Win32Exception native ? "Windows error " + native.NativeErrorCode : error.GetType().Name) + " No permanent action can be prepared.", ""); }
    }
    private static (long Count, long Bytes) Query(string root)
    {
        var info = new QueryInfo { Size = (uint)Marshal.SizeOf<QueryInfo>() };
        int result = SHQueryRecycleBinW(root, ref info);
        if (result != 0 || info.Items < 0 || info.Bytes < 0) throw new InvalidOperationException($"Shell Recycle Bin totals are unavailable (0x{unchecked((uint)result):X8}).");
        return (info.Items, info.Bytes);
    }
    private static string Fingerprint(string root, string volume, string sid, CancellationToken cancellationToken)
    {
        string bin = Path.Combine(root, "$Recycle.Bin", sid);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string value) => hash.AppendData(Encoding.UTF8.GetBytes(value + "\0"));
        Add(volume); Add(sid);
        for (string? ancestor = bin; ancestor != null; ancestor = Path.GetDirectoryName(ancestor))
        {
            try { if (StoragePathPolicy.UnsafeAttributes(File.GetAttributes(ancestor))) throw new InvalidOperationException("Linked or cloud bin paths are unsupported."); }
            catch (FileNotFoundException) when (ancestor == bin) { Add("Absent"); return Convert.ToHexString(hash.GetHashAndReset()); }
            catch (DirectoryNotFoundException) when (ancestor == bin) { Add("Absent"); return Convert.ToHexString(hash.GetHashAndReset()); }
        }
        var budget = Stopwatch.StartNew(); int count = 0;
        var pending = new Stack<(string Path, int Depth)>(); pending.Push((bin, 0));
        while (pending.Count > 0)
        {
            var current = pending.Pop(); cancellationToken.ThrowIfCancellationRequested();
            if (current.Depth > 48 || budget.Elapsed > TimeSpan.FromSeconds(10)) throw new InvalidOperationException("Bin metadata inspection exceeded its bounded scope.");
            var entries = Directory.EnumerateFileSystemEntries(current.Path).Take(MaximumMetadataEntries + 1).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (string path in entries)
            {
                if (++count > MaximumMetadataEntries || budget.Elapsed > TimeSpan.FromSeconds(10)) throw new InvalidOperationException("Bin metadata inspection exceeded its bounded scope.");
                cancellationToken.ThrowIfCancellationRequested();
                using var handle = CreateFileW(StoragePathPolicy.ToNativePath(path), 0x80, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
                if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
                var item = StorageFileIdentity.Read(handle);
                if (StoragePathPolicy.UnsafeAttributes(item.Attributes)) throw new InvalidOperationException("Bin contains linked/cloud metadata that cannot be reviewed safely.");
                if (!item.FinalPath.Equals(StoragePathPolicy.Canonical(path), StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Bin metadata identity changed during inspection.");
                Add(Path.GetRelativePath(bin, path)); Add(item.Identity); Add(item.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
                Add(item.CreationUtc.UtcTicks.ToString()); Add(item.LastWriteUtc.UtcTicks.ToString()); Add(((int)item.Attributes).ToString());
                if ((item.Attributes & FileAttributes.Directory) != 0) pending.Push((path, current.Depth + 1));
            }
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
    private static Task<T> OnSta<T>(Func<T> action)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() => { try { completion.SetResult(action()); } catch (Exception error) { completion.SetException(error); } }) { IsBackground = true, Name = "Recycle Bin review" };
        worker.SetApartmentState(ApartmentState.STA); worker.Start(); return completion.Task;
    }
    [StructLayout(LayoutKind.Sequential, Pack = 8)] private struct QueryInfo { public uint Size; public long Bytes, Items; }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int SHQueryRecycleBinW(string root, ref QueryInfo info);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int SHEmptyRecycleBinW(IntPtr window, string root, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string root, StringBuilder volume, uint length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
}
