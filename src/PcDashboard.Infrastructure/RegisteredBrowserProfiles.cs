using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace PcDashboard.Infrastructure;

public enum RegisteredBrowserFamily { Chrome, Edge, Brave, Firefox }
public sealed record BrowserProfileRequest(string Label, RegisteredBrowserFamily Family, string ExecutablePath, string ProfilePath)
{
    public string? FirefoxLocalCachePath { get; init; }
}
public sealed record RegisteredBrowserProfile(string Id, string Label, RegisteredBrowserFamily Family, string ExecutablePath,
    string ProfilePath, string ExecutableSha256, string SignerSubject, string ProductName, string OriginalFilename,
    string ProfileDirectoryIdentity = "", string ExecutableFileIdentity = "", DateTimeOffset? ExecutableCreatedUtc = null,
    DateTimeOffset? ExecutableModifiedUtc = null)
{
    public string? FirefoxLocalCachePath { get; init; }
    public string? FirefoxLocalCacheDirectoryIdentity { get; init; }
    public string? FirefoxCacheDirectoryIdentity { get; init; }
}
public sealed record BrowserProfileValidation(bool Valid, string Detail, RegisteredBrowserProfile? Profile);
public sealed record RegisteredBrowserProfileStatus(RegisteredBrowserProfile Profile, bool Valid, string Detail);
public sealed record RegisteredBrowserCleanupReport(IReadOnlyList<CleanupCategory> Categories, IReadOnlyList<RegisteredBrowserProfileStatus> Profiles);
public interface IBrowserProfileIdentityInspector
{
    Task<SignedExecutableEvidence> InspectAsync(string executablePath, CancellationToken cancellationToken);
}

/// <summary>Definitions only: no cleanup selection or approval is persisted. Unknown/corrupt files are preserved.</summary>
public sealed class RegisteredBrowserProfileStore
{
    public const int MaximumProfiles = 16, MaximumFileBytes = 256 * 1024;
    private sealed record Envelope(int Version, List<RegisteredBrowserProfile> Profiles);
    private readonly object gate = new();
    private readonly IBrowserProfileIdentityInspector inspector;
    private readonly HashSet<RegisteredBrowserProfile> validated = [];
    private List<RegisteredBrowserProfile> profiles = [];
    private bool loaded, persistent;
    private string? expectedHash, notice;
    public string CachePath { get; }
    public bool IsPersistent { get { lock (gate) return persistent; } }
    public string? LastNotice { get { lock (gate) return notice; } }
    public RegisteredBrowserProfileStore(string dataDirectory, IBrowserProfileIdentityInspector? inspector = null)
    {
        CachePath = Path.Combine(Path.GetFullPath(dataDirectory), "browser-profiles.json");
        this.inspector = inspector ?? new WindowsBrowserProfileIdentityInspector();
    }
    public IReadOnlyList<RegisteredBrowserProfile> Load()
    {
        lock (gate) { LoadOnce(); return Array.AsReadOnly(profiles.ToArray()); }
    }
    public async Task<BrowserProfileValidation> ValidateAsync(BrowserProfileRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var normalized = Normalize(request);
            return await Task.Run(async () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                string directoryIdentity = BrowserProfilePaths.ValidateProfile(normalized.ProfilePath, normalized.Family, readMarker: true);
                var localCache = normalized.FirefoxLocalCachePath is null ? ((string Root, string Cache)?)null
                    : BrowserProfilePaths.ValidateFirefoxLocalCache(normalized.FirefoxLocalCachePath);
                var evidence = await inspector.InspectAsync(normalized.ExecutablePath, cancellationToken).ConfigureAwait(false);
                ValidateBrowser(evidence, normalized);
                // Pairing is explicitly chosen by the user. Matching directory names/Chromium ancestry are not ownership evidence.
                if (directoryIdentity != BrowserProfilePaths.ValidateProfile(normalized.ProfilePath, normalized.Family, readMarker: false))
                    throw new InvalidOperationException("The selected profile folder changed during validation.");
                if (localCache.HasValue && localCache.Value != BrowserProfilePaths.ValidateFirefoxLocalCache(normalized.FirefoxLocalCachePath!))
                    throw new InvalidOperationException("The selected Firefox local cache folder changed during validation.");
                var profile = new RegisteredBrowserProfile(Guid.NewGuid().ToString("N"), normalized.Label, normalized.Family,
                    normalized.ExecutablePath, normalized.ProfilePath, evidence.Sha256, evidence.SignerSubject,
                    evidence.ProductName, evidence.OriginalFilename, directoryIdentity, evidence.FileIdentity, evidence.CreatedUtc, evidence.ModifiedUtc)
                {
                    FirefoxLocalCachePath = normalized.FirefoxLocalCachePath,
                    FirefoxLocalCacheDirectoryIdentity = localCache?.Root,
                    FirefoxCacheDirectoryIdentity = localCache?.Cache
                };
                lock (gate)
                {
                    // Bound unsaved validation results too. The UI saves the concrete returned definition.
                    if (validated.Count >= MaximumProfiles * 2) validated.Clear();
                    validated.Add(profile);
                }
                string detail = BrowserProfilePaths.Targets(profile).Count == 0
                    ? "Browser and profile verified. No supported cache folders currently exist; cleanup stays unavailable until they appear."
                    : "Browser and profile verified. Only the listed regenerated cache folders can be analyzed; close all supported browsers first.";
                return new BrowserProfileValidation(true, detail, profile);
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (ExpectedFailure(error)) { return new(false, Bounded(error.Message), null); }
    }
    public bool Save(IEnumerable<RegisteredBrowserProfile> values)
    {
        var next = values.Take(MaximumProfiles + 1).Select(ValidateDefinition).ToList();
        if (next.Count > MaximumProfiles || next.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() != next.Count
            || next.Select(x => x.ProfilePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != next.Count)
            throw new ArgumentException("Save at most 16 distinct browser profile folders.");
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new Envelope(2, next));
        if (bytes.Length > MaximumFileBytes) throw new ArgumentException("Browser profile definitions exceed 256 KiB.");
        lock (gate)
        {
            LoadOnce();
            if (next.Any(x => !profiles.Contains(x) && !validated.Contains(x)))
                throw new ArgumentException("A new or changed profile must first pass browser/profile validation.");
            profiles = next; validated.Clear();
            if (!persistent) return false;
            string temporary = CachePath + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                CheckPath();
                if (ExistingHash() != expectedHash) throw new IOException("The browser profile definitions changed outside this session.");
                Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!); CheckPath();
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { output.Write(bytes); output.Flush(true); }
                File.Move(temporary, CachePath, true);
                expectedHash = Convert.ToHexString(SHA256.HashData(bytes)); notice = null; return true;
            }
            catch (Exception error) when (ExpectedFailure(error)) { Fallback(error); return false; }
            finally { try { if (File.Exists(temporary)) File.Delete(temporary); } catch (Exception error) when (ExpectedFailure(error)) { } }
        }
    }
    internal async Task<BrowserProfileValidation> RevalidateAsync(RegisteredBrowserProfile profile, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!Load().Contains(profile)) return new(false, "The registered profile was removed or replaced; analyze again.", null);
            if (BrowserProfilePaths.ValidateProfile(profile.ProfilePath, profile.Family, readMarker: false) != profile.ProfileDirectoryIdentity)
                return new(false, "The profile directory identity changed. Remove and register the current profile again.", null);
            if (profile.FirefoxLocalCachePath is not null)
            {
                var localCache = BrowserProfilePaths.ValidateFirefoxLocalCache(profile.FirefoxLocalCachePath);
                if (localCache.Root != profile.FirefoxLocalCacheDirectoryIdentity || localCache.Cache != profile.FirefoxCacheDirectoryIdentity)
                    return new(false, "The registered Firefox local/cache2 directory identity changed. Remove and register the current folders again.", null);
            }
            var request = new BrowserProfileRequest(profile.Label, profile.Family, profile.ExecutablePath, profile.ProfilePath)
                { FirefoxLocalCachePath = profile.FirefoxLocalCachePath };
            var evidence = await inspector.InspectAsync(profile.ExecutablePath, ct).ConfigureAwait(false);
            ValidateBrowser(evidence, request);
            if (!evidence.Sha256.Equals(profile.ExecutableSha256, StringComparison.OrdinalIgnoreCase)
                || evidence.SignerSubject != profile.SignerSubject || evidence.ProductName != profile.ProductName
                || evidence.OriginalFilename != profile.OriginalFilename || evidence.FileIdentity != profile.ExecutableFileIdentity
                || evidence.CreatedUtc != profile.ExecutableCreatedUtc || evidence.ModifiedUtc != profile.ExecutableModifiedUtc)
                return new(false, "The registered browser executable changed, possibly after an update. Remove and register it again before cleanup.", null);
            return new(true, "Registered browser and profile identities are current.", profile);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (ExpectedFailure(error)) { return new(false, Bounded(error.Message), null); }
    }
    private static BrowserProfileRequest Normalize(BrowserProfileRequest request)
    {
        if (request == null || !Enum.IsDefined(request.Family) || string.IsNullOrWhiteSpace(request.Label)
            || request.Label.Length > 80 || request.Label.Any(char.IsControl)) throw new ArgumentException("Choose a supported browser and a label of 1–80 characters.");
        string executable = BrowserProfilePaths.LocalPath(request.ExecutablePath), profile = BrowserProfilePaths.LocalPath(request.ProfilePath);
        string? localCache = string.IsNullOrWhiteSpace(request.FirefoxLocalCachePath) ? null : BrowserProfilePaths.LocalPath(request.FirefoxLocalCachePath);
        if (localCache is not null)
        {
            if (request.Family != RegisteredBrowserFamily.Firefox) throw new ArgumentException("A separate local cache folder is supported only for Firefox.");
            if (StoragePathPolicy.Contains(profile, localCache) || StoragePathPolicy.Contains(localCache, profile))
                throw new ArgumentException("Choose a separate Firefox local directory; leave this field empty when cache2 is inside the profile folder.");
            if (StoragePathPolicy.Contains(localCache, executable)) throw new ArgumentException("The browser executable cannot be inside the selected local cache folder.");
        }
        if (!Path.GetExtension(executable).Equals(".exe", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Choose the actual browser .exe, not its portable launcher or a shortcut.");
        if (StoragePathPolicy.Contains(profile, executable)) throw new ArgumentException("The browser executable cannot be inside the selected data profile.");
        return request with { Label = request.Label.Trim(), ExecutablePath = executable, ProfilePath = profile, FirefoxLocalCachePath = localCache };
    }
    private static RegisteredBrowserProfile ValidateDefinition(RegisteredBrowserProfile profile)
    {
        if (profile == null || !Guid.TryParseExact(profile.Id, "N", out _) || profile.ExecutableSha256 == null
            || profile.ExecutableSha256.Length != 64 || !profile.ExecutableSha256.All(Uri.IsHexDigit)
            || string.IsNullOrWhiteSpace(profile.SignerSubject) || profile.SignerSubject.Length > 2048
            || string.IsNullOrWhiteSpace(profile.ProductName) || profile.ProductName.Length > 256
            || string.IsNullOrWhiteSpace(profile.OriginalFilename) || profile.OriginalFilename.Length > 128
            || string.IsNullOrWhiteSpace(profile.ProfileDirectoryIdentity) || profile.ProfileDirectoryIdentity.Length > 128
            || profile.ExecutableFileIdentity == null || profile.ExecutableFileIdentity.Length > 128)
            throw new ArgumentException("Browser profile identity fields are missing or invalid.");
        bool hasLocal = profile.FirefoxLocalCachePath is not null;
        if (hasLocal && (string.IsNullOrWhiteSpace(profile.FirefoxLocalCachePath)
            || string.IsNullOrWhiteSpace(profile.FirefoxLocalCacheDirectoryIdentity) || profile.FirefoxLocalCacheDirectoryIdentity.Length > 128
            || string.IsNullOrWhiteSpace(profile.FirefoxCacheDirectoryIdentity) || profile.FirefoxCacheDirectoryIdentity.Length > 128)
            || !hasLocal && (profile.FirefoxLocalCacheDirectoryIdentity is not null || profile.FirefoxCacheDirectoryIdentity is not null))
            throw new ArgumentException("Firefox local-cache association identity fields are missing or inconsistent.");
        var normalized = Normalize(new(profile.Label, profile.Family, profile.ExecutablePath, profile.ProfilePath) { FirefoxLocalCachePath = profile.FirefoxLocalCachePath });
        return profile with { Label = normalized.Label, ExecutablePath = normalized.ExecutablePath, ProfilePath = normalized.ProfilePath, FirefoxLocalCachePath = normalized.FirefoxLocalCachePath };
    }
    internal static void ValidateBrowser(SignedExecutableEvidence evidence, BrowserProfileRequest request)
    {
        var expected = request.Family switch
        {
            RegisteredBrowserFamily.Chrome => ("chrome.exe", "Google Chrome", "Google LLC"),
            RegisteredBrowserFamily.Edge => ("msedge.exe", "Microsoft Edge", "Microsoft Corporation"),
            RegisteredBrowserFamily.Brave => ("brave.exe", "Brave Browser", "Brave Software, Inc."),
            RegisteredBrowserFamily.Firefox => ("firefox.exe", "Firefox", "Mozilla Corporation"),
            _ => throw new InvalidOperationException("Unsupported browser family.")
        };
        if (!evidence.Path.Equals(request.ExecutablePath, StringComparison.OrdinalIgnoreCase)
            || !Path.GetFileName(request.ExecutablePath).Equals(expected.Item1, StringComparison.OrdinalIgnoreCase)
            || !evidence.OriginalFilename.Equals(expected.Item1, StringComparison.OrdinalIgnoreCase)
            || !evidence.ProductName.Equals(expected.Item2, StringComparison.Ordinal)
            || !WindowsExecutableTrust.PublisherMatches(evidence, expected.Item3)
            || !evidence.CompanyName.Equals(expected.Item3, StringComparison.OrdinalIgnoreCase)
            || evidence.Sha256.Length != 64 || !evidence.Sha256.All(Uri.IsHexDigit))
            throw new InvalidOperationException("The verified signature and executable product identity do not match the selected browser. Choose its actual, unmodified browser executable; launchers and other Chromium/Firefox derivatives are unsupported.");
    }
    private void LoadOnce()
    {
        if (loaded) return; loaded = true;
        try
        {
            CheckPath();
            if (File.Exists(CachePath))
            {
                using var input = new FileStream(CachePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (input.Length > MaximumFileBytes) throw new InvalidDataException("Browser profile definitions exceed 256 KiB.");
                byte[] bytes = new byte[input.Length]; input.ReadExactly(bytes);
                var data = JsonSerializer.Deserialize<Envelope>(bytes, new JsonSerializerOptions { MaxDepth = 12 });
                if (data?.Version is not (1 or 2) || data.Profiles == null || data.Profiles.Count > MaximumProfiles) throw new InvalidDataException("Browser profile schema or count is unsupported.");
                if (data.Version == 1 && data.Profiles.Any(profile => profile is not null && (profile.FirefoxLocalCachePath is not null
                    || profile.FirefoxLocalCacheDirectoryIdentity is not null || profile.FirefoxCacheDirectoryIdentity is not null)))
                    throw new InvalidDataException("Legacy browser profile definitions cannot contain an unversioned local-cache association.");
                var valid = data.Profiles.Select(ValidateDefinition).ToList();
                if (valid.Select(x => x.Id).Distinct().Count() != valid.Count || valid.Select(x => x.ProfilePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != valid.Count)
                    throw new InvalidDataException("Browser profile definitions are duplicated.");
                profiles = valid; expectedHash = Convert.ToHexString(SHA256.HashData(bytes));
            }
            persistent = true;
        }
        catch (Exception error) when (ExpectedFailure(error)) { Fallback(error); }
    }
    private string? ExistingHash()
    {
        try
        {
            using var input = new FileStream(CachePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length > MaximumFileBytes) throw new InvalidDataException("Changed profile definitions exceed 256 KiB.");
            return Convert.ToHexString(SHA256.HashData(input));
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
    private void CheckPath()
    {
        if (Directory.Exists(CachePath)) throw new IOException("Browser profile storage path is a directory.");
        for (string? path = CachePath; path != null; path = Path.GetDirectoryName(path))
            if ((File.Exists(path) || Directory.Exists(path)) && StoragePathPolicy.UnsafeAttributes(File.GetAttributes(path)))
                throw new IOException("Browser profile storage cannot use linked or cloud-placeholder paths.");
    }
    private void Fallback(Exception error) { persistent = false; notice = "Browser profiles are session-only; the existing file was preserved (" + error.GetType().Name + ")."; }
    internal static string Bounded(string message) => message.Length <= 800 ? message : message[..800];
    internal static bool ExpectedFailure(Exception error) => error is IOException or UnauthorizedAccessException or InvalidOperationException
        or ArgumentException or JsonException or InvalidDataException or Win32Exception or System.Security.SecurityException or CryptographicException;
}

/// <summary>Explicit profiles add only cache roots. No recursive profile, database, session, credential or shader-cache targets.</summary>
public sealed class RegisteredBrowserCleanupProvider(RegisteredBrowserProfileStore store)
{
    public Task<RegisteredBrowserCleanupReport> ReadAsync(CancellationToken ct) => Task.Run(() => ReadCoreAsync(ct), ct);
    private async Task<RegisteredBrowserCleanupReport> ReadCoreAsync(CancellationToken ct)
    {
        var categories = new List<CleanupCategory>(); var statuses = new List<RegisteredBrowserProfileStatus>();
        foreach (var profile in store.Load())
        {
            ct.ThrowIfCancellationRequested();
            var validation = await store.RevalidateAsync(profile, ct).ConfigureAwait(false);
            if (!validation.Valid) { statuses.Add(new(profile, false, validation.Detail)); continue; }
            try
            {
                var targets = BrowserProfilePaths.Targets(profile);
                if (targets.Count == 0) { statuses.Add(new(profile, false, "No supported cache folders exist at this profile. A separate Firefox local folder can be registered explicitly; its path is never guessed.")); continue; }
                categories.Add(Category(profile, targets));
                statuses.Add(new(profile, true, "Cache only · close all supported browsers before analysis or cleanup."));
            }
            catch (Exception error) when (RegisteredBrowserProfileStore.ExpectedFailure(error)) { statuses.Add(new(profile, false, RegisteredBrowserProfileStore.Bounded(error.Message))); }
        }
        return new(Array.AsReadOnly(categories.ToArray()), Array.AsReadOnly(statuses.ToArray()));
    }
    internal static CleanupCategory Category(RegisteredBrowserProfile profile, IReadOnlyList<CleanupTarget> targets) => new(
        "registered-browser." + profile.Id, "Browsers", profile.Label + " · " + profile.Family + " cache",
        "Explicitly registered profile; regenerated cache only. All supported browser processes must be closed.",
        "Permanently removes regenerated cache files; pages may load more slowly next time. History, cookies, passwords, bookmarks, sessions, extensions, offline site data and GPU/shader caches are not selected.",
        CleanupCategoryKind.Cache, targets, TimeSpan.Zero, true, "registered-browser:" + profile.Id);
}

/// <summary>Rechecks the saved exact identity on every engine guard call. Other catalog rows use the existing guard.</summary>
public sealed class RegisteredBrowserCleanupGuard(RegisteredBrowserProfileStore store, ICleanupProcessGuard? fallback = null,
    ICleanupUsageProbe? usageProbe = null) : ICleanupProcessGuard
{
    private readonly ICleanupProcessGuard fallback = fallback ?? new WindowsCleanupProcessGuard();
    private readonly ICleanupUsageProbe usage = usageProbe ?? new NativeCleanupUsageProbe();
    private readonly object gate = new();
    private Task<CleanupProcessCheck>? active;
    public async Task<CleanupProcessCheck> CheckAsync(CleanupCategory category, CancellationToken ct)
    {
        if (category.ApplicationKey?.StartsWith("registered-browser:", StringComparison.Ordinal) != true)
            return await fallback.CheckAsync(category, ct).ConfigureAwait(false);
        Task<CleanupProcessCheck> operation;
        lock (gate)
        {
            if (active is { IsCompleted: false }) return new(false, "The prior registered-browser identity/use check is still pending.");
            operation = active = Task.Run(async () =>
            {
                try
                {
                    var profile = store.Load().SingleOrDefault(x => category.ApplicationKey == "registered-browser:" + x.Id);
                    if (profile == null) return new CleanupProcessCheck(false, "The browser profile was removed; analyze again.");
                    var validation = await store.RevalidateAsync(profile, ct).ConfigureAwait(false);
                    if (!validation.Valid) return new(false, validation.Detail);
                    var allowed = BrowserProfilePaths.Targets(profile);
                    if (category.Id != "registered-browser." + profile.Id || category.Kind != CleanupCategoryKind.Cache
                        || !category.RequiresClosedApplications || category.MinimumAge != TimeSpan.Zero || category.Targets.Count == 0
                        || category.Targets.Count > allowed.Count || category.Targets.Any(target => !allowed.Contains(target)))
                        return new(false, "Registered-browser target definition changed or exceeds its exact cache allowlist.");
                    // Same-engine profiles cannot establish which browser currently owns a user-selected path.
                    // Conservatively block all supported browser names, including other installed channels and Opera.
                    var running = usage.CheckProcesses(["chrome", "msedge", "brave", "firefox", "opera", "opera_gx"]);
                    if (!running.Safe) return new(false, "Close all supported browsers and their background processes. " + running.Detail);
                    var anchors = WindowsCleanupProcessGuard.ResourceAnchors(category).ToList();
                    string marker = Path.Combine(profile.ProfilePath, profile.Family == RegisteredBrowserFamily.Firefox ? "prefs.js" : "Preferences");
                    anchors.Add(marker);
                    string profileLock = Path.Combine(profile.ProfilePath, profile.Family == RegisteredBrowserFamily.Firefox ? "parent.lock" : "LOCK");
                    if (File.Exists(profileLock)) anchors.Add(profileLock);
                    return usage.CheckResources(anchors.Distinct(StringComparer.OrdinalIgnoreCase).Take(129).ToArray());
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception error) when (RegisteredBrowserProfileStore.ExpectedFailure(error)) { return new(false, RegisteredBrowserProfileStore.Bounded(error.Message)); }
            }, ct);
        }
        try { return await operation.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false); }
        catch (TimeoutException) { return new(false, "Registered-browser identity/use verification exceeded two seconds; cleanup is blocked."); }
    }
}

internal static class BrowserProfilePaths
{
    private sealed record MarkerProof(StorageFileIdentity Identity, long Changed, long Checked);
    private static readonly Dictionary<string, MarkerProof> markers = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object markerGate = new();
    internal static string LocalPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 32000 || path.Any(char.IsControl) || !Path.IsPathFullyQualified(path)
            || path.StartsWith(@"\\", StringComparison.Ordinal) || path.IndexOf(':', 2) >= 0)
            throw new ArgumentException("Choose an absolute local path without links, placeholders or alternate data streams.");
        string full = StoragePathPolicy.Canonical(path);
        if (full == Path.GetPathRoot(full)) throw new ArgumentException("Choose one browser profile, not an entire drive.");
        foreach (var folder in new[] { Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ApplicationData })
        {
            string broad = Environment.GetFolderPath(folder);
            if (!string.IsNullOrWhiteSpace(broad) && full.Equals(StoragePathPolicy.Canonical(broad), StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Choose one browser profile, not the entire user or application-data folder.");
        }
        return full;
    }
    internal static string ValidateProfile(string path, RegisteredBrowserFamily family, bool readMarker)
    {
        if (!WindowsCleanupCategoryProvider.OrdinaryLocalDirectory(path)) throw new InvalidOperationException("The exact profile folder is missing, linked, cloud-only or inaccessible.");
        if (!new StoragePathPolicy(path, StorageScanner.DefaultProtectedPaths()).Allows(path, out var reason))
            throw new InvalidOperationException("This profile is in a protected location: " + reason + ".");
        string marker = Path.Combine(path, family == RegisteredBrowserFamily.Firefox ? "prefs.js" : "Preferences");
        if (!WindowsCleanupCategoryProvider.OrdinaryFile(marker)) throw new InvalidOperationException("The selected folder lacks an ordinary " + Path.GetFileName(marker) + " profile marker.");
        ValidateMarker(marker, family, force: readMarker);
        return DirectoryIdentity(path);
    }
    internal static (string Root, string Cache) ValidateFirefoxLocalCache(string path)
    {
        // Firefox distinguishes the persistent profile (ProfD) and local cache directory (ProfLD).
        // The user supplies this association, never a guessed same-name sibling. Structure is a
        // conservative sanity check, not ownership proof; all supported browsers must still close.
        // https://firefox-source-docs.mozilla.org/toolkit/profile/index.html
        // https://github.com/mozilla-firefox/firefox/blob/main/netwerk/docs/cache2/doc.md
        string root = LocalPath(path), cache = Path.Combine(root, "cache2"), entries = Path.Combine(cache, "entries");
        if (!new StoragePathPolicy(root, StorageScanner.DefaultProtectedPaths()).Allows(root, out var reason))
            throw new InvalidOperationException("The Firefox local cache folder is protected or inaccessible: " + reason + ".");
        if (!WindowsCleanupCategoryProvider.OrdinaryLocalDirectory(root) || !WindowsCleanupCategoryProvider.OrdinaryLocalDirectory(cache)
            || !WindowsCleanupCategoryProvider.OrdinaryLocalDirectory(entries))
            throw new InvalidOperationException("Choose Firefox's Local Directory containing ordinary cache2 and cache2/entries folders; linked, missing and cloud-only cache folders are unsupported.");
        return (DirectoryIdentity(root), DirectoryIdentity(cache));
    }
    private static string DirectoryIdentity(string path)
    {
        using var directory = CreateFileW(StoragePathPolicy.ToNativePath(path), 0x80, 1 | 2 | 4, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (directory.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        var identity = StorageFileIdentity.Read(directory);
        if (!identity.FinalPath.Equals(path, StringComparison.OrdinalIgnoreCase) || StoragePathPolicy.UnsafeAttributes(identity.Attributes))
            throw new InvalidOperationException("The profile folder identity changed or resolves elsewhere.");
        return identity.Identity;
    }
    private static void ValidateMarker(string marker, RegisteredBrowserFamily family, bool force)
    {
        lock (markerGate)
        {
            using var input = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length is <= 0 or > 16 * 1024 * 1024) throw new InvalidOperationException("The profile marker is empty or exceeds the supported 16 MiB validation limit.");
            var identity = StorageFileIdentity.Read(input.SafeFileHandle);
            if (identity.LinkCount != 1 || !identity.FinalPath.Equals(marker, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Profile marker identity is linked or resolves elsewhere.");
            if (!GetFileInformationByHandleEx(input.SafeFileHandle, 0, out var basic, (uint)Marshal.SizeOf<BasicInfo>())) throw new Win32Exception(Marshal.GetLastWin32Error());
            long now = Stopwatch.GetTimestamp();
            if (!force && markers.TryGetValue(marker, out var old) && old.Identity == identity && old.Changed == basic.Changed
                && Stopwatch.GetElapsedTime(old.Checked, now) < TimeSpan.FromSeconds(5)) return;
            if (family == RegisteredBrowserFamily.Firefox)
            {
                byte[] header = new byte[(int)Math.Min(input.Length, 1024)]; input.ReadExactly(header);
                if (!Encoding.UTF8.GetString(header).Contains("// Mozilla User Preferences", StringComparison.Ordinal))
                    throw new InvalidOperationException("The Firefox profile marker has an unrecognized format.");
            }
            else
            {
                using var document = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 64 });
                if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("profile", out var profile)
                    || profile.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("The Chromium profile Preferences format is unrecognized.");
            }
            if (markers.Count >= RegisteredBrowserProfileStore.MaximumProfiles * 4) markers.Clear();
            markers[marker] = new(identity, basic.Changed, now);
        }
    }
    internal static IReadOnlyList<CleanupTarget> Targets(RegisteredBrowserProfile profile)
    {
        var result = new List<CleanupTarget>();
        string root = profile.Family == RegisteredBrowserFamily.Firefox && profile.FirefoxLocalCachePath is not null ? profile.FirefoxLocalCachePath : profile.ProfilePath;
        foreach (string leaf in profile.Family == RegisteredBrowserFamily.Firefox ? new[] { "cache2" } : new[] { "Cache", "Code Cache" })
        {
            string path = Path.Combine(root, leaf);
            if (!Directory.Exists(path) && !File.Exists(path)) continue;
            if (!WindowsCleanupCategoryProvider.OrdinaryLocalDirectory(path)) throw new InvalidOperationException("A registered cache folder is linked, unsupported or inaccessible; no cache category was added.");
            result.Add(new(path));
        }
        return Array.AsReadOnly(result.ToArray());
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint sharing, IntPtr security, uint creation, uint flags, IntPtr template);
    [StructLayout(LayoutKind.Sequential)] private struct BasicInfo { public long Created, Accessed, Modified, Changed; public uint Attributes; }
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass, out BasicInfo info, uint size);
}

/// <summary>Short bounded cache: every lookup opens the exact executable without write/delete sharing and checks native identity/change time.</summary>
public sealed class WindowsBrowserProfileIdentityInspector : IBrowserProfileIdentityInspector
{
    private sealed record Cached(StorageFileIdentity Identity, long Changed, long Checked, SignedExecutableEvidence Evidence);
    private readonly Dictionary<string, Cached> cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object gate = new();
    public Task<SignedExecutableEvidence> InspectAsync(string executablePath, CancellationToken cancellationToken) => Task.Run(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        string path = BrowserProfilePaths.LocalPath(executablePath);
        lock (gate)
        {
            if (!WindowsCleanupCategoryProvider.OrdinaryFile(path)) throw new InvalidOperationException("The browser executable is missing, linked or inaccessible.");
            using var lease = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var identity = StorageFileIdentity.Read(lease.SafeFileHandle);
            if (!GetFileInformationByHandleEx(lease.SafeFileHandle, 0, out var basic, (uint)Marshal.SizeOf<BasicInfo>())) throw new Win32Exception(Marshal.GetLastWin32Error());
            long now = Stopwatch.GetTimestamp();
            if (cache.TryGetValue(path, out var old) && old.Identity == identity && old.Changed == basic.Changed
                && Stopwatch.GetElapsedTime(old.Checked, now) < TimeSpan.FromSeconds(5)) return old.Evidence;
            var evidence = WindowsExecutableTrust.Read(path);
            if (cache.Count >= RegisteredBrowserProfileStore.MaximumProfiles) cache.Clear();
            cache[path] = new(identity, basic.Changed, now, evidence);
            return evidence;
        }
    }, cancellationToken);
    [StructLayout(LayoutKind.Sequential)] private struct BasicInfo { public long Created, Accessed, Modified, Changed; public uint Attributes; }
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass, out BasicInfo info, uint size);
}
