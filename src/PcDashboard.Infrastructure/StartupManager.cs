using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using PcDashboard.Core;

namespace PcDashboard.Infrastructure;

public sealed record StartupRegistryValue(RegistryValueKind Kind, string RawBase64)
{
    public string Command => Encoding.Unicode.GetString(Convert.FromBase64String(RawBase64)).TrimEnd('\0');
    public static StartupRegistryValue FromString(string command, RegistryValueKind kind = RegistryValueKind.String)
        => new(kind, Convert.ToBase64String(Encoding.Unicode.GetBytes(command + "\0")));
}
public interface IStartupRegistry
{
    StartupRegistryValue? Read(RegistryView view, string name);
    /// <summary>Atomic conditional exchange. Null desired removes the value; null expected requires absence.</summary>
    bool CompareExchange(RegistryView view, string name, StartupRegistryValue? expected, StartupRegistryValue? desired);
}
public enum StartupChangeAction { Disable, Restore }
public sealed record StartupApproval(string PlanId, string Fingerprint);
public sealed class StartupChangePlan
{
    private int consumed;
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public StartupChangeAction Action { get; }
    public string EntryId { get; }
    public string Name { get; }
    public string Command => Original.Command;
    public RegistryValueKind ValueKind => Original.Kind;
    public RegistryView RegistryView { get; }
    public string BackupId { get; }
    public string Consequence => Action == StartupChangeAction.Disable
        ? "Remove this current-user login registration. The app will not start through this Run entry at your next sign-in. A running app stays open. The original value is backed up before the change."
        : "Restore the exact original current-user Run value and type only if it is still absent. This can start the app at your next sign-in; it does not launch the app now.";
    public string Fingerprint { get; }
    internal StartupRegistryValue Original { get; }
    internal string? ExpectedBackupHash { get; }
    internal StartupChangePlan(StartupChangeAction action, string entryId, string name, RegistryView view,
        StartupRegistryValue original, string backupId, string? expectedBackupHash = null)
    {
        Action = action; EntryId = entryId; Name = name; RegistryView = view; Original = original; BackupId = backupId; ExpectedBackupHash = expectedBackupHash;
        Fingerprint = Hash(JsonSerializer.Serialize(new { Id, Action, EntryId, Name, RegistryView, Original, BackupId, ExpectedBackupHash }));
    }
    public StartupApproval Approve() => new(Id, Fingerprint);
    internal bool Consume(StartupApproval approval) => approval.PlanId == Id && approval.Fingerprint == Fingerprint && Interlocked.CompareExchange(ref consumed, 1, 0) == 0;
    internal static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
public sealed record StartupActionResult(bool Succeeded, bool Changed, string Status, string Detail);
public sealed record StartupBackupInfo(string BackupId, StartupEntry Entry, DateTimeOffset DisabledUtc, bool CanRestore, string Status);

/// <summary>Only ordinary current-user Run values. No shell, elevation, service/task edits or bulk recommendations.</summary>
public sealed class StartupManager
{
    private readonly string backupDirectory;
    private readonly IStartupRegistry registry;
    private readonly object sync = new();
    public string? LastReadNotice { get; private set; }
    public const int MaximumBackups = 500;
    public StartupManager(string dataDirectory, IStartupRegistry? registry = null)
    {
        backupDirectory = Path.Combine(Path.GetFullPath(dataDirectory), "startup-backups");
        this.registry = registry ?? new WindowsStartupRegistry();
    }
    public bool CanDisable(StartupEntry entry, out string reason)
    {
        reason = "";
        if (!TryParse(entry.Id, out _, out var name) || entry.Scope != "Current user" || !entry.Kind.StartsWith("Login", StringComparison.Ordinal)
            || name != entry.Name)
        { reason = "Only ordinary current-user Registry Run entries can be edited. Machine entries, folders, services and tasks stay read-only."; return false; }
        if (Protected(entry.Name + " " + entry.Command + " " + entry.Publisher))
        { reason = "Security, driver or anti-cheat related entries are protected from this workflow."; return false; }
        if (string.IsNullOrWhiteSpace(entry.Command) || entry.Command.Contains('\0'))
        { reason = "The exact startup command is unavailable or unsupported."; return false; }
        return true;
    }
    public StartupChangePlan PrepareDisable(StartupEntry entry)
    {
        if (!CanDisable(entry, out var reason)) throw new InvalidOperationException(reason);
        TryParse(entry.Id, out var view, out var name);
        var original = registry.Read(view, name) ?? throw new InvalidOperationException("This startup entry is no longer registered. Refresh the list.");
        ValidateValue(original);
        if (original.Command != entry.Command) throw new InvalidOperationException("The startup command changed since inventory. Refresh and review the new command.");
        return new(StartupChangeAction.Disable, entry.Id, name, view, original, Guid.NewGuid().ToString("N"));
    }
    public StartupChangePlan PrepareRestore(string backupId)
    {
        var document = ReadBackup(backupId);
        var data = document.Data;
        if (Protected(data.Name + " " + data.Original.Command)) throw new InvalidOperationException("This backed-up entry is protected from startup editing.");
        if (registry.Read(data.View, data.Name) is not null) throw new InvalidOperationException("The startup value already exists. Restoration would overwrite a newer setting and is blocked.");
        return new(StartupChangeAction.Restore, data.EntryId, data.Name, data.View, data.Original, backupId, document.Hash);
    }
    public StartupActionResult Execute(StartupChangePlan plan, StartupApproval approval, CancellationToken cancellationToken = default)
    {
        lock (sync)
        {
            if (!plan.Consume(approval)) return new(false, false, "Rejected", "Approval does not match this exact plan, or was already used. Review a new plan.");
            bool changed = false;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryParse(plan.EntryId, out var view, out var name) || name != plan.Name || view != plan.RegistryView || Protected(name + " " + plan.Command))
                    return new(false, false, "Rejected", "The target is outside the allowed current-user Run scope.");
                ValidateValue(plan.Original);
                if (plan.Action == StartupChangeAction.Disable)
                {
                    if (registry.Read(view, name) != plan.Original) return new(false, false, "Changed", "The startup value changed after review. Nothing was changed.");
                    cancellationToken.ThrowIfCancellationRequested();
                    SaveBackup(plan); // Durable and read-verified before touching the registry. Failure is closed.
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!registry.CompareExchange(view, name, plan.Original, null)) return new(false, false, "Changed", "The startup value changed during review/execution. Nothing was changed.");
                    changed = true;
                    if (registry.Read(view, name) is not null) return new(false, true, "Unverified", "Removal committed, but the value now exists again. Another app may have re-registered it. Refresh before any further action.");
                    return new(true, true, "Disabled", "Run value removal verified. Original value and type are backed up. Running apps were not terminated.");
                }
                var backup = ReadBackup(plan.BackupId);
                if (backup.Hash != plan.ExpectedBackupHash || backup.Data.Original != plan.Original || backup.Data.EntryId != plan.EntryId)
                    return new(false, false, "Changed", "The backup changed after review. Restoration was blocked.");
                cancellationToken.ThrowIfCancellationRequested();
                if (!registry.CompareExchange(view, name, null, plan.Original)) return new(false, false, "Changed", "A newer startup value exists. It was not overwritten.");
                changed = true;
                if (registry.Read(view, name) != plan.Original) return new(false, true, "Unverified", "Restoration committed, but the value changed again before verification. Refresh the current state.");
                return new(true, true, "Restored", "The exact original Run value and registry type were restored and verified.");
            }
            catch (OperationCanceledException) when (!changed)
            { return new(false, false, "Cancelled", "Cancelled before the atomic registry change. A prepared original-state backup, if any, was retained."); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception or JsonException or System.Security.SecurityException or FormatException)
            { return new(false, changed, "Failed", $"Startup change could not complete ({e.GetType().Name}). {(changed ? "A change committed; verify the current startup state." : "No change was committed by this operation.")} Backup access or a concurrent Windows change may be responsible."); }
        }
    }
    public IReadOnlyList<StartupBackupInfo> ReadBackups()
    {
        var result = new List<StartupBackupInfo>(); LastReadNotice = null;
        try
        {
            if (!Directory.Exists(backupDirectory)) return result;
            CheckBackupDirectory(false);
            foreach (var file in Directory.EnumerateFiles(backupDirectory, "*.json").Take(MaximumBackups))
            {
                try
                {
                    var document = ReadBackup(Path.GetFileNameWithoutExtension(file)); var d = document.Data;
                    var current = registry.Read(d.View, d.Name);
                    bool absent = current is null;
                    string status = absent ? "Original Run value absent; conditional restore available" : current == d.Original ? "Original Run value present" : "Changed since backup; restore blocked";
                    var entry = new StartupEntry(d.EntryId, d.Name, d.Original.Command, "Not verified", "Current user", "Login · registry Run", status, "PC Dashboard local startup backup");
                    result.Add(new(d.BackupId, entry, d.CreatedUtc, absent && !Protected(d.Name + " " + d.Original.Command), status));
                }
                catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException or JsonException or FormatException or Win32Exception)
                { LastReadNotice = "Some startup backups could not be validated; they are not offered for restoration."; }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        { LastReadNotice = "Startup backups are unavailable. Restore actions are disabled until the local backup folder is accessible."; }
        return result.OrderByDescending(x => x.DisabledUtc).ToArray();
    }
    private void SaveBackup(StartupChangePlan plan)
    {
        CheckBackupDirectory(true);
        if (Directory.EnumerateFiles(backupDirectory, "*.json").Take(MaximumBackups).Count() >= MaximumBackups)
            throw new InvalidOperationException("The startup backup limit was reached. Existing backups were preserved.");
        var data = new BackupData(1, plan.BackupId, plan.EntryId, plan.Name, plan.RegistryView, plan.Original, DateTimeOffset.UtcNow);
        var document = new BackupDocument(data, StartupChangePlan.Hash(JsonSerializer.Serialize(data)));
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(document, new JsonSerializerOptions { WriteIndented = true }));
        using (var file = new FileStream(BackupPath(plan.BackupId), FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        { file.Write(bytes); file.Flush(true); }
        if (ReadBackup(plan.BackupId).Hash != document.Hash) throw new IOException("Backup verification failed.");
    }
    private BackupDocument ReadBackup(string id)
    {
        CheckBackupDirectory(false);
        string path = BackupPath(id); var info = new FileInfo(path);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length > 128 * 1024) throw new InvalidOperationException("Invalid backup file.");
        var document = JsonSerializer.Deserialize<BackupDocument>(File.ReadAllText(path)) ?? throw new InvalidOperationException("Empty backup.");
        var d = document.Data ?? throw new InvalidOperationException("Missing startup backup data.");
        if (d.Original is null || string.IsNullOrEmpty(document.Hash)) throw new InvalidOperationException("Incomplete startup backup data.");
        if (d.Schema != 1 || d.BackupId != id || !TryParse(d.EntryId, out var view, out var name) || view != d.View || name != d.Name
            || StartupChangePlan.Hash(JsonSerializer.Serialize(d)) != document.Hash)
            throw new InvalidOperationException("Backup integrity check failed.");
        ValidateValue(d.Original); return document;
    }
    private string BackupPath(string id)
    {
        if (id.Length != 32 || !Guid.TryParseExact(id, "N", out _)) throw new InvalidOperationException("Invalid startup backup identifier.");
        return Path.Combine(backupDirectory, id + ".json");
    }
    private void CheckBackupDirectory(bool create)
    {
        for (var directory = new DirectoryInfo(backupDirectory); directory is not null; directory = directory.Parent)
            if (directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Startup backups cannot use a linked directory.");
        if (create) Directory.CreateDirectory(backupDirectory);
    }
    private static bool TryParse(string? id, out RegistryView view, out string name)
    {
        view = RegistryView.Registry64; name = "";
        if (string.IsNullOrEmpty(id)) return false;
        var parts = id.Split('/', 4);
        if (parts.Length != 4 || parts[0] != "CurrentUser" || parts[2] != "Run" || parts[3].Length is 0 or > 16383 || parts[3].Contains('\0')) return false;
        if (parts[1] == "Registry32") view = RegistryView.Registry32;
        else if (parts[1] != "Registry64") return false;
        name = parts[3]; return true;
    }
    private static void ValidateValue(StartupRegistryValue value)
    {
        if (value is null || string.IsNullOrEmpty(value.RawBase64)) throw new InvalidOperationException("Startup command is missing.");
        if (value.Kind is not (RegistryValueKind.String or RegistryValueKind.ExpandString)) throw new InvalidOperationException("Only ordinary string Run values are supported.");
        var bytes = Convert.FromBase64String(value.RawBase64);
        if (bytes.Length == 0 || bytes.Length > 32768 || bytes.Length % 2 != 0 || string.IsNullOrWhiteSpace(value.Command) || value.Command.Contains('\0'))
            throw new InvalidOperationException("Unsupported startup command encoding.");
    }
    private static bool Protected(string value) => new[] { "defender", "malwarebytes", "security", "antivirus", "anti-cheat", "anticheat", "driver", "vanguard", "battleye", "easyanticheat", "nvidia", "realtek", "intel", "amd", "msmpeng", "system32", "syswow64", "crowdstrike", "sentinelone", "eset", "kaspersky", "bitdefender", "avast", "avg", "mcafee", "norton", "sophos", "webroot", "trendmicro", "fortinet", "zscaler" }
        .Any(word => value.Contains(word, StringComparison.OrdinalIgnoreCase));
    private sealed record BackupData(int Schema, string BackupId, string EntryId, string Name, RegistryView View, StartupRegistryValue Original, DateTimeOffset CreatedUtc);
    private sealed record BackupDocument(BackupData Data, string Hash);
}

/// <summary>Windows transactional registry prevents a concurrent external edit from being overwritten. No nontransactional fallback.</summary>
public sealed class WindowsStartupRegistry : IStartupRegistry
{
    private const string AllowedKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private static readonly IntPtr CurrentUser = new(unchecked((int)0x80000001));
    public StartupRegistryValue? Read(RegistryView view, string name)
    {
        Validate(view, name); int error = RegOpenKeyExW(CurrentUser, AllowedKey, 0, 1 | ViewFlag(view), out var key);
        using (key) { if (error == 2) return null; Throw(error); return ReadValue(key, name); }
    }
    public bool CompareExchange(RegistryView view, string name, StartupRegistryValue? expected, StartupRegistryValue? desired)
    {
        Validate(view, name);
        using var transaction = CreateTransaction(IntPtr.Zero, IntPtr.Zero, 1, 0, 0, 5000, "PC Dashboard reviewed startup change");
        if (transaction.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        int error = RegOpenKeyTransactedW(CurrentUser, AllowedKey, 0, 3 | ViewFlag(view), out var key, transaction, IntPtr.Zero);
        using (key)
        {
            Throw(error); if (ReadValue(key, name) != expected) return false;
            if (desired is null) Throw(RegDeleteValueW(key, name));
            else
            {
                if (desired.Kind is not (RegistryValueKind.String or RegistryValueKind.ExpandString)) throw new InvalidOperationException("Unsupported registry type.");
                var bytes = Convert.FromBase64String(desired.RawBase64);
                Throw(RegSetValueExW(key, name, 0, (uint)desired.Kind, bytes, (uint)bytes.Length));
            }
            if (!CommitTransaction(transaction)) throw new Win32Exception(Marshal.GetLastWin32Error());
            return true;
        }
    }
    private static StartupRegistryValue? ReadValue(SafeRegistryHandle key, string name)
    {
        uint size = 0; int error = RegQueryValueExW(key, name, IntPtr.Zero, out uint kind, null, ref size);
        if (error == 2) return null; Throw(error);
        if (size > 32768) throw new InvalidOperationException("Startup value is too large.");
        byte[] bytes = new byte[size]; Throw(RegQueryValueExW(key, name, IntPtr.Zero, out kind, bytes, ref size));
        return new((RegistryValueKind)kind, Convert.ToBase64String(bytes, 0, (int)size));
    }
    private static uint ViewFlag(RegistryView view) => view == RegistryView.Registry32 ? 0x200u : 0x100u;
    private static void Validate(RegistryView view, string name)
    { if (view is not (RegistryView.Registry32 or RegistryView.Registry64) || string.IsNullOrWhiteSpace(name) || name.Length > 16383 || name.Contains('\0')) throw new InvalidOperationException("Invalid current-user Run target."); }
    private static void Throw(int error) { if (error != 0) throw new Win32Exception(error); }
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern int RegOpenKeyExW(IntPtr key, string path, uint options, uint access, out SafeRegistryHandle result);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern int RegOpenKeyTransactedW(IntPtr key, string path, uint options, uint access, out SafeRegistryHandle result, SafeFileHandle transaction, IntPtr extended);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern int RegQueryValueExW(SafeRegistryHandle key, string name, IntPtr reserved, out uint type, byte[]? data, ref uint size);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern int RegDeleteValueW(SafeRegistryHandle key, string name);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern int RegSetValueExW(SafeRegistryHandle key, string name, uint reserved, uint type, byte[] data, uint size);
    [DllImport("ktmw32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateTransaction(IntPtr attributes, IntPtr uow, uint options, uint isolationLevel, uint isolationFlags, uint timeout, string description);
    [DllImport("ktmw32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CommitTransaction(SafeFileHandle transaction);
}
