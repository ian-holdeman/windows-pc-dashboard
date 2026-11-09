using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PcDashboard.Infrastructure;

public sealed record CleanupCandidate(string Path, long Bytes, string Category, string Reason,
    string Identity, DateTimeOffset CreationUtc, DateTimeOffset LastWriteUtc,
    bool Selected = false, string IntendedAction = "Review only");
public sealed record FolderSize(string Path, long Bytes, int FileCount);
public sealed record ScanIssue(string Path, string Reason);
public sealed record StorageScanReport(string Root, IReadOnlyList<CleanupCandidate> Candidates,
    IReadOnlyList<FolderSize> Folders, IReadOnlyList<ScanIssue> Skipped, IReadOnlyList<ScanIssue> Errors,
    bool Cancelled, bool LimitReached, int ScannedFiles, long ScannedBytes, DateTimeOffset CheckedUtc);

/// <summary>Metadata-only, user-triggered, single-worker scanner. No content reads, hashing, or removal.</summary>
public sealed class StorageScanner
{
    public const int MaximumEntries = 100_000;
    public const int MaximumCandidates = 5000;
    private static readonly HashSet<string> ProtectedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".hg", ".svn", ".codex", ".ollama", ".lmstudio", ".docker", "node_modules",
        "steamapps", "userdata", "Saved Games", "Game Saves", "ms-playwright", "DXCache", "GLCache",
        "D3DSCache", "ShaderCache", "huggingface", "recordings", "mods"
    };

    public static IReadOnlyList<string> DefaultProtectedPaths()
    {
        var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
            Path.Combine(user, "Saved Games"), Path.Combine(user, "source"), Path.Combine(user, "repos"),
            Path.Combine(user, ".codex"), Path.Combine(user, ".ollama"), Path.Combine(user, ".lmstudio"),
            Path.Combine(user, ".cache", "huggingface"), Path.Combine(local, "Docker"),
            Path.Combine(local, "ms-playwright"), Path.Combine(local, "NVIDIA"),
            Path.Combine(local, "D3DSCache"), Path.Combine(local, "Programs"),
            Path.Combine(local, "Microsoft", "WindowsApps"), Path.Combine(local, "Packages"),
            Path.Combine(local, "PcDashboard"), AppContext.BaseDirectory
        }
            .Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public Task<StorageScanReport> ScanAsync(string root, IEnumerable<string> protectedPaths, CancellationToken cancellationToken)
    {
        var supplied = protectedPaths.ToArray();
        // No token is passed to Task.Run: an already-cancelled request still returns an honest partial report.
        return Task.Run(() => Scan(root, supplied, cancellationToken));
    }

    private static StorageScanReport Scan(string root, IEnumerable<string> protectedPaths, CancellationToken cancellationToken)
    {
        string canonical = StoragePathPolicy.Canonical(root);
        if (canonical.StartsWith("\\\\", StringComparison.Ordinal)) throw new NotSupportedException("Network locations are not scanned in this release. Select a local folder.");
        var policy = new StoragePathPolicy(canonical, protectedPaths.Concat(DefaultProtectedPaths()), cacheProjectMarkers: true);
        var candidates = new List<CleanupCandidate>();
        var skipped = new List<ScanIssue>();
        var errors = new List<ScanIssue>();
        var folders = new Dictionary<string, (long Bytes, int Files)>(StringComparer.OrdinalIgnoreCase);
        var identities = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        pending.Push(canonical);
        int visited = 0, files = 0;
        long bytes = 0;
        bool limit = false;
        void Issue(List<ScanIssue> list, string path, string reason) { if (list.Count < 200) list.Add(new(path, reason)); }

        while (pending.Count > 0 && !cancellationToken.IsCancellationRequested)
        {
            string directory = pending.Pop();
            if (!policy.Allows(directory, out string reason)) { Issue(skipped, directory, reason); continue; }
            try
            {
                if (IsProtectedDirectory(directory)) { Issue(skipped, directory, "Protected app content or development repository"); continue; }
                foreach (string path in Directory.EnumerateFileSystemEntries(directory))
                {
                    if (cancellationToken.IsCancellationRequested) break;
                    if (++visited > MaximumEntries) { limit = true; break; }
                    if (!policy.Allows(path, out reason)) { Issue(skipped, path, reason); continue; }
                    try
                    {
                        FileAttributes attributes = File.GetAttributes(path);
                        if (StoragePathPolicy.UnsafeAttributes(attributes)) { Issue(skipped, path, "Link, reparse point or offline/cloud placeholder; not followed or hydrated"); continue; }
                        if ((attributes & FileAttributes.Directory) != 0)
                        {
                            if (pending.Count >= 10_000) { limit = true; break; }
                            pending.Push(path); continue;
                        }
                        var metadata = StorageFileIdentity.Read(path);
                        if (!policy.Allows(metadata.FinalPath, out reason)) { Issue(skipped, path, reason); continue; }
                        if (StoragePathPolicy.UnsafeAttributes(metadata.Attributes)) { Issue(skipped, path, "File became a link or cloud placeholder"); continue; }
                        if (!identities.Add(metadata.Identity)) { Issue(skipped, path, "Hard-linked file already counted at another path"); continue; }
                        files++; bytes += metadata.Length;
                        string? ancestor = Path.GetDirectoryName(path);
                        int depth = 0;
                        while (ancestor is not null && StoragePathPolicy.Contains(canonical, ancestor) && depth++ < 128)
                        {
                            if (folders.Count >= 10_000 && !folders.ContainsKey(ancestor)) { limit = true; break; }
                            folders.TryGetValue(ancestor, out var current);
                            folders[ancestor] = (current.Bytes + metadata.Length, current.Files + 1);
                            ancestor = Path.GetDirectoryName(ancestor);
                        }
                        var category = Classify(path, metadata.Length);
                        if (category is not null && candidates.Count < MaximumCandidates)
                            candidates.Add(new(path, metadata.Length, category.Value.Category, category.Value.Reason,
                                metadata.Identity, metadata.CreationUtc, metadata.LastWriteUtc));
                        else if (category is not null) limit = true;
                    }
                    catch (UnauthorizedAccessException) { Issue(errors, path, "Access denied; not inspected"); }
                    catch (IOException) { Issue(errors, path, "Unavailable, locked or changed during scan; not inspected"); }
                    catch (Win32Exception ex) { Issue(errors, path, ex.NativeErrorCode == 5 ? "Access denied; file identity unavailable" : "File identity unavailable; not counted"); }
                }
            }
            catch (UnauthorizedAccessException) { Issue(errors, directory, "Access denied; folder not inspected"); }
            catch (IOException) { Issue(errors, directory, "Folder unavailable or changed during scan"); }
            if (visited > MaximumEntries) break;
        }
        return new(canonical, candidates.OrderByDescending(c => c.Bytes).ToArray(),
            folders.Select(f => new FolderSize(f.Key, f.Value.Bytes, f.Value.Files)).OrderByDescending(f => f.Bytes).Take(500).ToArray(),
            skipped.AsReadOnly(), errors.AsReadOnly(), cancellationToken.IsCancellationRequested, limit, files, bytes, DateTimeOffset.UtcNow);
    }

    internal static bool IsProtectedDirectory(string directory)
    {
        if (ProtectedNames.Contains(Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar)))) return true;
        // Repositories are protected as a whole, including untracked files and generated content.
        if (Directory.Exists(Path.Combine(directory, ".git")) || File.Exists(Path.Combine(directory, ".git")) ||
            Directory.Exists(Path.Combine(directory, ".hg")) || Directory.Exists(Path.Combine(directory, ".svn"))) return true;
        if (new[] { "package.json", "pyproject.toml", "Cargo.toml", "go.mod", "CMakeLists.txt" }.Any(name => File.Exists(Path.Combine(directory, name)))) return true;
        try
        {
            return new[] { "*.sln", "*.slnx", "*.csproj", "*.fsproj", "*.vbproj" }
                .Any(pattern => Directory.EnumerateFiles(directory, pattern, SearchOption.TopDirectoryOnly).Any());
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            // An accessible selected child need not grant permission to enumerate every ancestor.
            // Explicit protected paths still apply; exact repository/manifests above are checked independently.
            return false;
        }
    }

    private static (string Category, string Reason)? Classify(string path, long bytes)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        var parts = path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        bool downloads = parts.Any(p => p.Equals("Downloads", StringComparison.OrdinalIgnoreCase));
        if (downloads && extension is ".exe" or ".msi" or ".msix" or ".msixbundle" or ".appx" or ".appxbundle")
            return ("Downloaded package", "Review only: extension suggests an installer or executable; installed state and last use are unknown.");
        if (StoragePathPolicy.Contains(Path.GetTempPath(), path) && extension is ".tmp" or ".temp")
            return ("Temporary file", "Current-user temporary folder and temporary extension. Review ownership and close the owning app first; files are never selected automatically.");
        if (extension == ".log") return ("Log file", "Review only: log extension; app ownership and whether the log is still needed are unknown.");
        if (bytes >= 100L * 1024 * 1024) return ("Large file", "Review only: at least 100 MiB. Size and file age do not establish disuse.");
        return null;
    }
}

public sealed class StoragePathPolicy
{
    private static readonly HashSet<string> ProtectedFileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        // Personal media, recording/editing projects and documents stay protected outside standard folders too.
        ".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp", ".tif", ".tiff", ".heic", ".heif", ".avif", ".svg", ".ico",
        ".raw", ".dng", ".cr2", ".cr3", ".nef", ".nrw", ".arw", ".raf", ".orf", ".rw2", ".pef", ".srw",
        ".psd", ".psb", ".xcf", ".afphoto", ".ai",
        ".mp4", ".mkv", ".mov", ".avi", ".webm", ".m4v", ".mts", ".m2ts", ".mpeg", ".mpg", ".wmv", ".flv", ".ts",
        ".wav", ".mp3", ".flac", ".aac", ".ogg", ".m4a", ".wma", ".aiff", ".aif", ".opus", ".mid", ".midi",
        ".veg", ".vf", ".prproj", ".aep", ".drp", ".blend", ".fcpxml", ".otio", ".mlt", ".kdenlive", ".rpp", ".als", ".flp",
        ".doc", ".docx", ".docm", ".dot", ".dotx", ".pdf", ".odt", ".rtf", ".txt", ".md", ".markdown", ".tex",
        ".xls", ".xlsx", ".xlsm", ".xlsb", ".xlt", ".xltx", ".ods", ".csv", ".tsv",
        ".ppt", ".pptx", ".pptm", ".pps", ".ppsx", ".odp", ".pages", ".numbers", ".key", ".epub", ".mobi", ".azw", ".azw3",
        ".one", ".onepkg", ".vsd", ".vsdx", ".drawio",
        // Recognizable model weights/data. Generic .bin/.zip files are not guessed to be models.
        ".gguf", ".ggml", ".safetensors", ".ckpt", ".onnx", ".pt", ".pth", ".tflite", ".h5", ".hdf5", ".pb", ".pkl", ".pickle", ".npz", ".npy"
    };
    private readonly string root;
    private readonly string[] protectedPaths;
    private readonly bool cacheProjectMarkers;
    private readonly Dictionary<string, bool> projectMarkers = new(StringComparer.OrdinalIgnoreCase);
    public StoragePathPolicy(string root, IEnumerable<string> protectedPaths, bool cacheProjectMarkers = false)
    {
        this.root = Canonical(root);
        this.cacheProjectMarkers = cacheProjectMarkers;
        // Invalid protection settings fail closed; they must never silently disappear.
        this.protectedPaths = protectedPaths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(Canonical).ToArray();
    }
    public static string Canonical(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Select a folder to scan.");
        string full = Path.GetFullPath(path);
        var expanded = new StringBuilder(512);
        uint length = GetLongPathNameW(ToNativePath(full), expanded, (uint)expanded.Capacity);
        if (length >= expanded.Capacity && length <= 32768)
        {
            expanded = new StringBuilder((int)length + 1);
            length = GetLongPathNameW(ToNativePath(full), expanded, (uint)expanded.Capacity);
        }
        if (length > 0 && length < expanded.Capacity) full = expanded.ToString();
        if (full.StartsWith("\\\\?\\UNC\\", StringComparison.OrdinalIgnoreCase)) full = "\\\\" + full[8..];
        else if (full.StartsWith("\\\\?\\", StringComparison.OrdinalIgnoreCase)) full = full[4..];
        return Path.TrimEndingDirectorySeparator(full);
    }
    internal static string ToNativePath(string path)
    {
        string full = Path.GetFullPath(path);
        if (full.Length < 260 || full.StartsWith(@"\\?\", StringComparison.Ordinal)) return full;
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }
    public static bool Contains(string root, string path)
    {
        root = Canonical(root); path = Canonical(path);
        return ContainsCanonical(root, path);
    }
    internal static bool ContainsCanonical(string root, string path)
    {
        return path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
    public bool Allows(string path, out string reason) => AllowsCore(path, out reason, allowCookieRecords: false);
    // Only the record-aware browser adapter may inspect/update these databases; all ordinary scanners and recyclers reject them.
    internal bool AllowsCookieRecords(string path, out string reason) => AllowsCore(path, out reason, allowCookieRecords: true);
    private bool AllowsCore(string path, out string reason, bool allowCookieRecords)
    {
        string canonical = Canonical(path);
        if (!allowCookieRecords && BrowserCookieFiles.IsDatabaseOrSidecar(canonical))
        { reason = "Cookie databases require selective cookie controls; whole-file cleanup is excluded"; return false; }
        if (!ContainsCanonical(root, canonical)) { reason = "Outside the selected scan root"; return false; }
        if (protectedPaths.Any(p => ContainsCanonical(p, canonical))) { reason = "Protected location"; return false; }
        for (string? parent = canonical; parent is not null; parent = Path.GetDirectoryName(parent))
        {
            try
            {
                var attributes = File.GetAttributes(parent);
                if (UnsafeAttributes(attributes)) { reason = "Link, reparse point or cloud placeholder in path"; return false; }
                if (parent.Equals(canonical, StringComparison.OrdinalIgnoreCase) && !attributes.HasFlag(FileAttributes.Directory) &&
                    ProtectedFileExtensions.Contains(Path.GetExtension(canonical)))
                { reason = "Protected picture, recording, document or model file type"; return false; }
                if (attributes.HasFlag(FileAttributes.Directory))
                {
                    if (!cacheProjectMarkers || !projectMarkers.TryGetValue(parent, out bool isProject))
                    {
                        isProject = StorageScanner.IsProtectedDirectory(parent);
                        if (cacheProjectMarkers) projectMarkers[parent] = isProject;
                    }
                    if (isProject) { reason = "Protected app content or development repository in path"; return false; }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { reason = "Path inaccessible or changed"; return false; }
        }
        reason = ""; return true;
    }
    public static bool UnsafeAttributes(FileAttributes attributes) =>
        ((uint)attributes & (0x400U | 0x1000U | 0x40000U | 0x400000U)) != 0;
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetLongPathNameW(string shortPath, StringBuilder longPath, uint length);
}

internal sealed record StorageFileIdentity(string FinalPath, string Identity, long Length,
    DateTimeOffset CreationUtc, DateTimeOffset LastWriteUtc, FileAttributes Attributes, uint LinkCount)
{
    internal static StorageFileIdentity Read(string path)
    {
        // Metadata access only; OPEN_REPARSE_POINT prevents following the final component.
        using var handle = Native.CreateFileW(StoragePathPolicy.ToNativePath(path), 0x80, 1 | 2 | 4, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        return Read(handle);
    }
    internal static StorageFileIdentity Read(SafeFileHandle handle)
    {
        if (!Native.GetFileInformationByHandle(handle, out var info) ||
            !Native.GetFileInformationByHandleEx(handle, 18, out var identity, (uint)Marshal.SizeOf<FileIdInfo>()))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        var finalPath = new StringBuilder(512);
        uint length = Native.GetFinalPathNameByHandleW(handle, finalPath, (uint)finalPath.Capacity, 0);
        if (length >= finalPath.Capacity && length <= 32768)
        {
            finalPath = new StringBuilder((int)length + 1);
            length = Native.GetFinalPathNameByHandleW(handle, finalPath, (uint)finalPath.Capacity, 0);
        }
        if (length == 0 || length >= finalPath.Capacity) throw new IOException("Canonical file path unavailable.");
        return new(StoragePathPolicy.Canonical(finalPath.ToString()), $"{identity.Volume:X16}:{identity.FileId:N}",
            ((long)info.SizeHigh << 32) | info.SizeLow,
            DateTimeOffset.FromFileTime(((long)info.Creation.High << 32) | info.Creation.Low),
            DateTimeOffset.FromFileTime(((long)info.LastWrite.High << 32) | info.LastWrite.Low), (FileAttributes)info.Attributes, info.Links);
    }
    [StructLayout(LayoutKind.Sequential)] private struct NativeTime { public uint Low, High; }
    [StructLayout(LayoutKind.Sequential)] private struct FileInfo
    {
        public uint Attributes; public NativeTime Creation, LastAccess, LastWrite;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [StructLayout(LayoutKind.Sequential)] private struct FileIdInfo { public ulong Volume; public Guid FileId; }
    private static class Native
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] internal static extern SafeFileHandle CreateFileW(string path, uint access, uint sharing, IntPtr security, uint creation, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfo info);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass, out FileIdInfo info, uint size);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] internal static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint length, uint flags);
    }
}
