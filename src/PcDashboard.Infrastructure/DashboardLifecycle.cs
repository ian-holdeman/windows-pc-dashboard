using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using PcDashboard.Core;

namespace PcDashboard.Infrastructure;

public sealed record DashboardHandoff(int ParentId, long ParentStartUtcTicks, DateTimeOffset CreatedUtc,
    bool MonitorInTray, DateTimeOffset NotificationsSnoozedUntilUtc, IReadOnlyList<Finding> Findings, int VerificationStage = 0, IReadOnlyList<Finding>? PendingNotifications = null, UserPreferences? Preferences = null);

/// <summary>Only lifecycle state crosses the process boundary; current samples and maintenance permissions never do.</summary>
public static class DashboardLifecycle
{
    public static string InstanceName(string dataDirectory)
    {
        string user = WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
        string path = Path.GetFullPath(dataDirectory).TrimEnd(Path.DirectorySeparatorChar).ToUpperInvariant();
        return "Local\\PcDashboard-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(user + "|" + path)));
    }
    public static string? Argument(IReadOnlyList<string> args, string name)
    {
        for (int i = 0; i + 1 < args.Count; i++) if (args[i] == name) return args[i + 1];
        return null;
    }
    public static string DataDirectory(IReadOnlyList<string> args) => Path.GetFullPath(Argument(args, "--data-dir")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PcDashboard"));
    public static string? Token(IReadOnlyList<string> args)
    {
        string? token = Argument(args, "--handoff-token");
        if (token is not null && (!Guid.TryParseExact(token, "N", out _) || token.Length != 32)) throw new InvalidDataException("Invalid lifecycle handoff token.");
        return token;
    }
    public static string EventName(string token) => "Local\\PcDashboardHandoff-" + token;
    public static string HandoffPath(string directory, string token)
    {
        if (!Guid.TryParseExact(token, "N", out _)) throw new InvalidDataException("Invalid lifecycle handoff token.");
        return Path.Combine(Path.GetFullPath(directory), "handoff-" + token + ".json");
    }
    public static DashboardHandoff? ReadHandoff(string dataDirectory, IReadOnlyList<string> args)
    {
        string? token = Token(args); if (token is null) return null;
        string path = HandoffPath(dataDirectory, token);
        var file = new FileInfo(path);
        if (!file.Exists || file.Length > 262144 || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("Lifecycle handoff is missing or invalid.");
        DashboardHandoff state;
        try { state = JsonSerializer.Deserialize<DashboardHandoff>(File.ReadAllText(path)) ?? throw new InvalidDataException("Lifecycle handoff is invalid."); }
        catch (JsonException error) { throw new InvalidDataException("Lifecycle handoff is invalid.", error); }
        if (state.ParentId <= 0 || state.ParentStartUtcTicks <= 0 || state.Findings is null || state.Findings.Count > 256 || state.PendingNotifications?.Count > 128 || state.VerificationStage is < 0 or > 2
            || DateTimeOffset.UtcNow - state.CreatedUtc > TimeSpan.FromMinutes(1) || state.CreatedUtc > DateTimeOffset.UtcNow.AddSeconds(5))
            throw new InvalidDataException("Lifecycle handoff expired or contains unsupported state.");
        bool Valid(Finding? finding) => finding is not null && !string.IsNullOrWhiteSpace(finding.Id) && finding.Id.Length <= 512
            && finding.Title is not null && finding.Title.Length <= 512 && finding.Evidence is not null && finding.Evidence.Length <= 16000
            && finding.Destination is not null && finding.Destination.Length <= 256 && Enum.IsDefined(finding.Severity);
        if (state.Findings.Any(f => !Valid(f)) || (state.PendingNotifications ?? []).Any(f => !Valid(f))) throw new InvalidDataException("Lifecycle finding state is malformed.");
        if (state.Preferences is { } preferences) ValidatePreferences(preferences);
        return state with { Findings = state.Findings.Select(f => f with { CurrentUnknown = true }).ToArray() };
    }
    public static bool AcknowledgeAndWaitForPredecessor(string dataDirectory, IReadOnlyList<string> args, DashboardHandoff? state, TimeSpan? timeout = null)
    {
        if (state is null) return true;
        string token = Token(args)!;
        try
        {
            using var parent = Process.GetProcessById(state.ParentId);
            if (parent.StartTime.ToUniversalTime().Ticks != state.ParentStartUtcTicks) return false;
            using var ready = EventWaitHandle.OpenExisting(EventName(token));
            ready.Set();
            if (!parent.WaitForExit((int)(timeout ?? TimeSpan.FromSeconds(15)).TotalMilliseconds)) return false;
            return true;
        }
        catch (ArgumentException) { return false; }
        finally { try { File.Delete(HandoffPath(dataDirectory, token)); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    public static ProcessStartInfo StartInfo(bool trayHost, IReadOnlyList<string> arguments)
    {
        string assembly = Path.Combine(AppContext.BaseDirectory, trayHost ? "PcDashboard.TrayHost.dll" : "PC Dashboard.dll");
        if (!File.Exists(assembly)) throw new FileNotFoundException("The matching dashboard component is missing. Reinstall the complete application folder.", assembly);
        string runtime = Environment.ProcessPath ?? throw new InvalidOperationException("Current runtime path is unavailable.");
        bool usingDotnet = Path.GetFileNameWithoutExtension(runtime).Equals("dotnet", StringComparison.OrdinalIgnoreCase);
        var start = new ProcessStartInfo(usingDotnet ? runtime : Path.ChangeExtension(assembly, ".exe")) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppContext.BaseDirectory };
        if (usingDotnet) start.ArgumentList.Add(assembly);
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        return start;
    }
    /// <summary>A child signals readiness while its predecessor remains the exclusive collector. The caller exits only after success.</summary>
    public static async Task<bool> PrepareSuccessorAsync(bool trayHost, string dataDirectory, bool monitorInTray,
        DateTimeOffset notificationsSnoozedUntilUtc, IReadOnlyList<Finding> findings, CancellationToken cancellationToken, int verificationStage = 0, IReadOnlyList<Finding>? pendingNotifications = null, UserPreferences? preferences = null)
    {
        string token = Guid.NewGuid().ToString("N"), path = HandoffPath(dataDirectory, token);
        var startInfo = StartInfo(trayHost, ["--data-dir", dataDirectory, "--handoff-token", token]);
        using var current = Process.GetCurrentProcess();
        var state = new DashboardHandoff(current.Id, current.StartTime.ToUniversalTime().Ticks, DateTimeOffset.UtcNow, monitorInTray, notificationsSnoozedUntilUtc,
            findings.OrderByDescending(f => f.Severity).Take(256).Select(f => f with { CurrentUnknown = true }).ToArray(), verificationStage, pendingNotifications?.Take(128).ToArray(), preferences);
        if (preferences is not null) ValidatePreferences(preferences);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(state);
        if (payload.Length > 262144) throw new InvalidOperationException("Session state exceeds the supported tray transfer size. The current collector remains open.");
        Directory.CreateDirectory(dataDirectory);
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) file.Write(payload);
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, EventName(token));
        using var successor = new Process { StartInfo = startInfo };
        bool accepted = false;
        try
        {
            if (!successor.Start()) return false;
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(8))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ready.WaitOne(0)) { accepted = true; return true; }
                if (successor.HasExited) return false;
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
            return false;
        }
        finally
        {
            if (!accepted)
            {
                // An unacknowledged child has not acquired collection ownership. Stop only this exact newly started process.
                try { if (!successor.HasExited) successor.Kill(); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
                try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }
    private static void ValidatePreferences(UserPreferences value)
    {
        bool Texts(IReadOnlyCollection<string>? items, int limit) => items is not null && items.Count <= 5000 && items.All(text => text is not null && text.Length <= limit);
        if (value.Theme is not ("System" or "Light" or "Dark") || value.SizeUnits is not ("Binary" or "Decimal") || value.RetentionDays is < 1 or > 365
            || !double.IsFinite(value.CpuThreshold) || value.CpuThreshold is < 50 or > 100 || !double.IsFinite(value.AvailableMemoryThresholdPercent) || value.AvailableMemoryThresholdPercent is < 1 or > 30
            || value.SustainedSeconds is < 10 or > 1800 || !Texts(value.ProtectedPaths, 32767) || !Texts(value.HeldUpdates, 512)
            || value.SkippedVersions is null || value.SkippedVersions.Count > 5000 || value.SkippedVersions.Any(p => p.Key.Length > 512 || p.Value is null || p.Value.Length > 512))
            throw new InvalidDataException("Lifecycle preference state is malformed or exceeds supported bounds.");
    }
}
