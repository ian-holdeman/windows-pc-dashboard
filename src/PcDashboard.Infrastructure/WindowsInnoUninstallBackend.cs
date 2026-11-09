using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using PcDashboard.Core;

namespace PcDashboard.Infrastructure;

public sealed record InnoRegistration(InstalledApp App, string AppPath, string SetupVersion, string InstallLocation, bool SystemComponent);
public sealed record InnoReviewedFile(string Path, string Identity, long Length, DateTimeOffset CreatedUtc, DateTimeOffset ModifiedUtc, string Sha256);
public sealed record InnoLogHeader(string AppId, string AppName, int Version, int Flags, bool Install64Bit);
public sealed record InnoUninstallSnapshot(InstalledApp App, string ExecutablePath, string InstallDirectory, string Architecture, string Scope,
    string ExecutableSha256, string SignerSubject, string SignerName, string SignerThumbprint,
    InnoRegistration Registration, InnoReviewedFile ExecutableFile, InnoReviewedFile DataFile, InnoReviewedFile? MessageFile, InnoLogHeader Header,
    SignedExecutableEvidence? PublisherAnchor = null);
public interface IInnoUninstallBackend
{
    bool CanPrepare(InstalledApp app, out string reason);
    Task<InnoUninstallSnapshot> PrepareAsync(InstalledApp app, CancellationToken cancellationToken);
    Task<bool> RevalidateAsync(InnoUninstallSnapshot snapshot, CancellationToken cancellationToken);
    Task<MsiUninstallResult> ExecuteAsync(InnoUninstallSnapshot snapshot);
}
// Injectable OS boundary: fixture implementations never start a process or change a host registry entry.
public interface IInnoUninstallPlatform
{
    InnoRegistration? ReadRegistration(string id);
    SignedExecutableEvidence ReadTrust(string path);
    SignedExecutableEvidence? ReadPublisherAnchor(InnoRegistration registration) => null;
    int CheckResourceUsers(string directory);
    Task<int> LaunchAsync(ProcessStartInfo startInfo);
}

/// <summary>Reviewed, signed, registered Inno uninstallers only. No command string evaluation or automatic elevation.</summary>
public sealed class WindowsInnoUninstallBackend : IInnoUninstallBackend
{
    private readonly IInnoUninstallPlatform platform;
    private readonly TimeSpan verificationWait;
    private static readonly SemaphoreSlim Gate = new(1, 1);
    public WindowsInnoUninstallBackend(IInnoUninstallPlatform? platform = null, TimeSpan? verificationWait = null)
    {
        this.platform = platform ?? new WindowsInnoPlatform();
        this.verificationWait = verificationWait ?? TimeSpan.FromSeconds(10);
        if (this.verificationWait < TimeSpan.Zero || this.verificationWait > TimeSpan.FromSeconds(10)) throw new ArgumentOutOfRangeException(nameof(verificationWait));
    }
    public bool CanPrepare(InstalledApp app, out string reason)
    {
        reason = "";
        if (MsiUninstallManager.Protected(app.Name + " " + app.Publisher))
        { reason = "Security, driver and anti-cheat software requires its vendor workflow."; return false; }
        if (!TryEntry(app.Id, out _, out _, out _) || !TryExecutable(app.UninstallCommand, out _))
        { reason = "This is not an exact registered Inno uninstaller path. Use Windows Installed Apps."; return false; }
        if (string.IsNullOrWhiteSpace(app.Name) || string.IsNullOrWhiteSpace(app.Publisher) || app.Publisher == "Unknown" || string.IsNullOrWhiteSpace(app.Version) || app.Version == "Unknown")
        { reason = "App name, publisher and version are required for an exact removal review."; return false; }
        return true;
    }
    public Task<InnoUninstallSnapshot> PrepareAsync(InstalledApp app, CancellationToken cancellationToken) => Task.Run(() => Prepare(app, cancellationToken), cancellationToken);
    private InnoUninstallSnapshot Prepare(InstalledApp app, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!CanPrepare(app, out var reason)) throw new InvalidOperationException(reason);
        var registration = platform.ReadRegistration(app.Id);
        if (registration == null || registration.App != app || registration.SystemComponent) throw new InvalidOperationException("App registration changed or identifies a protected system component.");
        if (!Regex.IsMatch(registration.SetupVersion, @"^(?:5\.6\.\d+ \(u\)|6\.\d+\.\d+(?:\.\d+)?(?: \(u\))?)$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)))
            throw new InvalidOperationException("The registered Inno framework version is unsupported.");
        TryExecutable(app.UninstallCommand, out string executable); executable = CanonicalLocal(executable);
        string directory = CanonicalLocal(registration.AppPath);
        if (!string.Equals(Path.GetDirectoryName(executable), directory, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(directory) || directory == Path.GetPathRoot(directory))
            throw new InvalidOperationException("The uninstaller must be directly inside its exact registered app directory.");
        if (!string.IsNullOrWhiteSpace(registration.InstallLocation) && !CanonicalLocal(registration.InstallLocation).Equals(directory, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The registered app locations disagree.");
        RejectSharedRoot(directory);
        var signed = platform.ReadTrust(executable);
        SignedExecutableEvidence? anchor = null;
        if (!signed.Path.Equals(executable, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Trusted executable path differs from review.");
        if (!WindowsExecutableTrust.PublisherMatches(signed, app.Publisher))
        {
            // A vendor may register a product-company name while its certificate names an individual developer.
            // Accept continuity only through the exact installed signed main executable, never fuzzy name aliases.
            anchor = platform.ReadPublisherAnchor(registration);
            if (anchor == null || !StoragePathPolicy.Contains(directory, CanonicalLocal(anchor.Path))
                || !anchor.CompanyName.Trim().Equals(app.Publisher.Trim(), StringComparison.OrdinalIgnoreCase)
                || !InnoUpdateEvidence.SameVersion(anchor.FileVersion, app.Version)
                || !anchor.SignerSubject.Equals(signed.SignerSubject, StringComparison.OrdinalIgnoreCase) || anchor.Thumbprint != signed.Thumbprint
                || anchor.FileIdentity.Length == 0 || !anchor.CreatedUtc.HasValue || !anchor.ModifiedUtc.HasValue)
                throw new InvalidOperationException("The trusted signer lacks an exact publisher match or unchanged signed installed-executable identity.");
        }
        if (signed.FileDescription != "Setup/Uninstall" || !Version.TryParse(signed.FileVersion, out var resourceVersion)
            || resourceVersion.Major != 51 || resourceVersion.Minor is < 1052 or > 1055 || signed.Architecture is not ("x86" or "x64" or "arm64"))
            throw new InvalidOperationException("The signed executable is not a supported Inno Setup/Uninstall engine.");
        var executableFile = ReadFile(executable, 1024L * 1024 * 1024, FileShare.Read);
        if (executableFile.Sha256 != signed.Sha256) throw new InvalidOperationException("Executable changed during signature review.");
        string dataPath = Path.ChangeExtension(executable, ".dat"), messagePath = Path.ChangeExtension(executable, ".msg");
        var dataFile = ReadFile(dataPath, 64L * 1024 * 1024, FileShare.Read);
        InnoLogHeader header;
        using (var data = new FileStream(dataPath, FileMode.Open, FileAccess.Read, FileShare.Read)) header = ReadLogHeader(data);
        if (ReadFile(dataPath, 64L * 1024 * 1024, FileShare.Read) != dataFile) throw new InvalidOperationException("Uninstall data changed during review.");
        TryEntry(app.Id, out var hive, out _, out string key);
        if (!header.AppId.Equals(key[..^4], StringComparison.OrdinalIgnoreCase) || header.Version > resourceVersion.Minor)
            throw new InvalidOperationException("Uninstall data does not match this exact registered app and signed framework version.");
        bool machine = hive == RegistryHive.LocalMachine;
        if (((header.Flags & 128) != 0) != machine) throw new InvalidOperationException("Uninstall data and registry installation scope disagree.");
        var messageFile = Absent(messagePath) ? null : ReadFile(messagePath, 16L * 1024 * 1024, FileShare.Read);
        cancellationToken.ThrowIfCancellationRequested();
        if (platform.ReadRegistration(app.Id) != registration) throw new InvalidOperationException("Registration changed during review.");
        return new(app, executable, directory, signed.Architecture, machine ? "Machine" : "Current user", signed.Sha256,
            signed.SignerSubject, signed.SignerName, signed.Thumbprint, registration, executableFile, dataFile, messageFile, header, anchor);
    }
    public async Task<bool> RevalidateAsync(InnoUninstallSnapshot snapshot, CancellationToken cancellationToken)
    {
        try { return await PrepareAsync(snapshot.App, cancellationToken).ConfigureAwait(false) == snapshot; }
        catch (Exception error) when (Expected(error)) { return false; }
    }
    public async Task<MsiUninstallResult> ExecuteAsync(InnoUninstallSnapshot snapshot)
    {
        bool acquired = await Gate.WaitAsync(0).ConfigureAwait(false), started = false;
        if (!acquired) return new(false, false, "Busy", "Another reviewed Inno removal is running.", false);
        try
        {
            if (!await RevalidateAsync(snapshot, CancellationToken.None).ConfigureAwait(false))
                return new(false, false, "Changed", "App registration, signature or uninstall files no longer match the exact review. Nothing was launched.", false);
            // No shutdown/restart API: an unknown or in-use resource check blocks execution.
            int users = platform.CheckResourceUsers(snapshot.InstallDirectory);
            if (users != 0) return new(false, false, "In use", users < 0 ? "App file usage could not be fully checked. Nothing was launched." : "An app file is in use. Save work and close the app before reviewing again.", false);
            // Inno opens its .dat exclusively, then modifies/deletes it. Exclusive final reads must be released for vendor access.
            // This is a deliberate short local-writer handoff race, not a claim of atomic path-bound execution.
            using (var exe = OpenReviewed(snapshot.ExecutableFile, 1024L * 1024 * 1024))
            using (var data = OpenReviewed(snapshot.DataFile, 64L * 1024 * 1024))
            using (var messages = snapshot.MessageFile == null ? null : OpenReviewed(snapshot.MessageFile, 16L * 1024 * 1024))
            {
                if (snapshot.MessageFile == null && !Absent(Path.ChangeExtension(snapshot.ExecutablePath, ".msg"))) throw new InvalidOperationException("An unreviewed message sidecar appeared.");
                if (platform.ReadRegistration(snapshot.App.Id) != snapshot.Registration) throw new InvalidOperationException("App registration changed before launch.");
            }
            var info = CreateStartInfo(snapshot.ExecutablePath, snapshot.InstallDirectory);
            started = true; int code = await platform.LaunchAsync(info).ConfigureAwait(false);
            if (code != 0) return new(false, false, "Failed", $"The vendor uninstaller returned {code}. Removal was not verified; refresh the app list before retrying.", false, true);
            // Inno's temporary clone may finish deleting the original just after the original process exits.
            var verification = Stopwatch.StartNew(); bool removed;
            do
            {
                removed = platform.ReadRegistration(snapshot.App.Id) == null && Absent(snapshot.ExecutablePath) && Absent(snapshot.DataFile.Path);
                if (removed || verification.Elapsed >= verificationWait) break;
                await Task.Delay(200).ConfigureAwait(false);
            } while (true);
            return removed
                ? new(true, true, "Removed", "The exact registry entry and reviewed uninstaller files are absent. The vendor may retain app data. No automatic undo is available; restart need is not reported by this interface.", false)
                : new(false, false, "Unverified", "The vendor returned success, but the exact registration or uninstaller files remain. Refresh to inspect possible partial effects.", false, true);
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223) { return new(false, false, "Cancelled", "Windows approval was dismissed. Consent was not bypassed.", false); }
        catch (Win32Exception error) when (error.NativeErrorCode == 740) { return new(false, false, "Needs consent", "This vendor uninstaller requires elevation. Use Windows Installed Apps for its Windows consent workflow; the dashboard did not elevate itself.", false); }
        catch (Exception error) when (Expected(error))
        { return new(false, false, started ? "Unverified" : "Changed", error.Message + (started ? " Check the current app state before retrying." : " Nothing was launched."), false, started); }
        finally { Gate.Release(); }
    }
    public static ProcessStartInfo CreateStartInfo(string executable, string directory)
    {
        executable = CanonicalLocal(executable); directory = CanonicalLocal(directory);
        if (!string.Equals(Path.GetDirectoryName(executable), directory, StringComparison.OrdinalIgnoreCase) || !Regex.IsMatch(Path.GetFileName(executable), @"^unins\d{3}\.exe$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            throw new InvalidOperationException("An exact local Inno uninstaller path is required.");
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = directory };
        info.ArgumentList.Add("/SILENT"); info.ArgumentList.Add("/NORESTART"); return info;
    }
    public static bool TryExecutable(string? command, out string executable)
    {
        executable = "";
        if (string.IsNullOrWhiteSpace(command) || command.Length > 4096) return false;
        string value = command.Trim();
        if (value.StartsWith('"') && value.EndsWith('"')) value = value[1..^1];
        if (value.Contains('"') || !Path.IsPathFullyQualified(value) || value.StartsWith(@"\\", StringComparison.Ordinal)
            || !Regex.IsMatch(Path.GetFileName(value), @"^unins\d{3}\.exe$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return false;
        executable = value; return true;
    }
    public static InnoLogHeader ReadLogHeader(Stream stream)
    {
        if (!stream.CanSeek || stream.Length is < 448 or > 64L * 1024 * 1024) throw new InvalidOperationException("Uninstall data size is unsupported.");
        stream.Position = 0; byte[] header = new byte[448]; stream.ReadExactly(header);
        if (BitConverter.ToUInt32(header, 444) == 0x11111111 || Crc32(header.AsSpan(0, 444)) != BitConverter.ToUInt32(header, 444)) throw new InvalidOperationException("Uninstall header checksum is invalid.");
        string id = HeaderString(header.AsSpan(0, 64)); bool bit64 = id == "Inno Setup Uninstall Log (b) 64-bit";
        if (!bit64 && id != "Inno Setup Uninstall Log (b)") throw new InvalidOperationException("Unsupported uninstall data format.");
        int version = BitConverter.ToInt32(header, 320), count = BitConverter.ToInt32(header, 324), flags = BitConverter.ToInt32(header, 332);
        uint end = BitConverter.ToUInt32(header, 328);
        // Inno 6.2.2's official Undo.pas uses 1048 even when the signed engine resource is 51.1052.
        // Engine patch versions and uninstall data versions are distinct; both use this documented packed layout.
        if (version is < 1048 or > 1055 || count is < 0 or > 1000000 || end != stream.Length || (flags & 2) != 0 || flags < 0 || (flags & ~0x3fff) != 0)
            throw new InvalidOperationException("Uninstall data version, bounds or checksum policy is unsupported.");
        // Validate every framed data block; CRC is corruption detection, not a signature on vendor-authored uninstall code.
        byte[] frame = new byte[12], block = new byte[4096];
        while (stream.Position < end)
        {
            if (end - stream.Position < 12) throw new InvalidOperationException("Truncated uninstall data frame.");
            stream.ReadExactly(frame); uint size = BitConverter.ToUInt32(frame, 0);
            if (size is 0 or > 4096 || BitConverter.ToUInt32(frame, 4) != ~size || size > end - stream.Position) throw new InvalidOperationException("Invalid uninstall data frame bounds.");
            stream.ReadExactly(block.AsSpan(0, (int)size));
            if (Crc32(block.AsSpan(0, (int)size)) != BitConverter.ToUInt32(frame, 8)) throw new InvalidOperationException("Uninstall data checksum is invalid.");
        }
        string appId = HeaderString(header.AsSpan(64, 128)), appName = HeaderString(header.AsSpan(192, 128));
        if (string.IsNullOrWhiteSpace(appId) || string.IsNullOrWhiteSpace(appName)) throw new InvalidOperationException("Uninstall data app identity is missing.");
        return new(appId, appName, version, flags, bit64);
    }
    private static string HeaderString(ReadOnlySpan<byte> data)
    {
        int end = data.IndexOf((byte)0); if (end < 0) throw new InvalidOperationException("Uninstall identity is not terminated.");
        data = data[..end];
        if (data.Length > 0 && data[0] == 1) return new UTF8Encoding(false, true).GetString(data[1..]);
        foreach (byte b in data) if (b is < 32 or > 126) throw new InvalidOperationException("Legacy non-ASCII uninstall identity is unsupported.");
        return Encoding.ASCII.GetString(data);
    }
    private static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        uint crc = uint.MaxValue;
        foreach (byte value in bytes) { crc ^= value; for (int bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ (0xedb88320U & (uint)-(int)(crc & 1)); }
        return ~crc;
    }
    private static FileStream OpenReviewed(InnoReviewedFile expected, long cap)
    {
        string path = CanonicalLocal(expected.Path); var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        try { if (ReadOpen(file, path, cap) != expected) throw new InvalidOperationException("A reviewed uninstall file changed before launch."); return file; }
        catch { file.Dispose(); throw; }
    }
    private static bool Absent(string path)
    {
        try { _ = File.GetAttributes(path); return false; }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
        // Access denial is unknown, not proof that a vendor removed the file.
    }
    private static InnoReviewedFile ReadFile(string path, long cap, FileShare share)
    { path = CanonicalLocal(path); using var file = new FileStream(path, FileMode.Open, FileAccess.Read, share); return ReadOpen(file, path, cap); }
    private static InnoReviewedFile ReadOpen(FileStream file, string path, long cap)
    {
        var identity = StorageFileIdentity.Read(file.SafeFileHandle);
        if (file.Length > cap || identity.LinkCount != 1 || StoragePathPolicy.UnsafeAttributes(identity.Attributes) || !identity.FinalPath.Equals(path, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("An uninstall file is linked, oversized or has an uncertain identity.");
        string hash = Convert.ToHexString(SHA256.HashData(file));
        return new(path, identity.Identity, identity.Length, identity.CreationUtc, identity.LastWriteUtc, hash);
    }
    private static string CanonicalLocal(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) || path.IndexOf(':', 2) >= 0)
            throw new InvalidOperationException("An ordinary local path is required.");
        string full = StoragePathPolicy.Canonical(path);
        for (string? current = full; current != null; current = Path.GetDirectoryName(current))
            if (StoragePathPolicy.UnsafeAttributes(File.GetAttributes(current))) throw new InvalidOperationException("App paths contain a link or cloud placeholder.");
        return full;
    }
    private static void RejectSharedRoot(string directory)
    {
        foreach (var folder in new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.CommonApplicationData })
        {
            string root = Environment.GetFolderPath(folder);
            if (!string.IsNullOrEmpty(root) && (directory.Equals(StoragePathPolicy.Canonical(root), StringComparison.OrdinalIgnoreCase)
                || (folder == Environment.SpecialFolder.Windows && StoragePathPolicy.Contains(root, directory))))
                throw new InvalidOperationException("A shared system or user root cannot be an app removal target.");
        }
    }
    internal static bool TryEntry(string id, out RegistryHive hive, out RegistryView view, out string key)
    {
        hive = RegistryHive.CurrentUser; view = RegistryView.Registry64; key = ""; var parts = id.Split('/');
        if (parts.Length != 3 || parts[2].Length is < 5 or > 200 || !parts[2].EndsWith("_is1", StringComparison.OrdinalIgnoreCase) || parts[2].Contains('\\')) return false;
        if (parts[0] == "LocalMachine") hive = RegistryHive.LocalMachine; else if (parts[0] != "CurrentUser") return false;
        if (parts[1] == "Registry32") view = RegistryView.Registry32; else if (parts[1] != "Registry64") return false;
        key = parts[2]; return true;
    }
    private static bool Expected(Exception error) => error is IOException or InvalidOperationException or UnauthorizedAccessException or Win32Exception or System.Security.SecurityException or CryptographicException or ArgumentException;

    private sealed class WindowsInnoPlatform : IInnoUninstallPlatform
    {
        public InnoRegistration? ReadRegistration(string id)
        {
            if (!TryEntry(id, out var hive, out var view, out string name)) throw new InvalidOperationException("Invalid Inno registration identity.");
            using var root = RegistryKey.OpenBaseKey(hive, view); using var key = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + name);
            if (key == null) return null;
            string Value(string field) => key.GetValue(field, null, RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString() ?? "";
            var app = new InstalledApp(id, Value("DisplayName"), Value("DisplayVersion"), Value("Publisher"), view == RegistryView.Registry32 ? "32-bit registry" : "64-bit registry", $"{hive} uninstall registry", Value("UninstallString"));
            return new(app, Value("Inno Setup: App Path"), Value("Inno Setup: Setup Version"), Value("InstallLocation"), key.GetValue("SystemComponent") is int hidden && hidden != 0);
        }
        public SignedExecutableEvidence ReadTrust(string path) => WindowsExecutableTrust.Read(path);
        public SignedExecutableEvidence? ReadPublisherAnchor(InnoRegistration registration)
        {
            var installed = InnoUpdateEvidence.ReadInstalled(registration.App);
            return installed == null ? null : JsonSerializer.Deserialize<InnoUpdateEvidence.InstalledExecutables>(installed.ExecutableEvidence)?.Main;
        }
        public int CheckResourceUsers(string directory) => DashboardPackageProcessProbe.CheckResources(directory);
        public async Task<int> LaunchAsync(ProcessStartInfo startInfo)
        {
            using var process = new Process { StartInfo = startInfo };
            if (!process.Start()) throw new InvalidOperationException("The vendor uninstaller could not start.");
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); return process.ExitCode;
        }
    }
}
