using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace PcDashboard.Infrastructure;

public interface ICleanupUsageProbe
{
    CleanupProcessCheck CheckProcesses(IReadOnlyList<string> processNames);
    CleanupProcessCheck CheckResources(IReadOnlyList<string> filePaths);
}

/// <summary>Read-only application/process and Restart Manager checks. No shutdown or restart API is imported.</summary>
public sealed class WindowsCleanupProcessGuard(ICleanupUsageProbe? probe = null) : ICleanupProcessGuard
{
    private readonly ICleanupUsageProbe probe = probe ?? new NativeCleanupUsageProbe();
    private readonly object sync = new();
    private Task<CleanupProcessCheck>? active;
    private static readonly IReadOnlyDictionary<string, string[]> KnownNames = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["chrome"] = ["chrome"], ["edge"] = ["msedge"], ["brave"] = ["brave"], ["opera"] = ["opera", "opera_gx"], ["firefox"] = ["firefox"],
        ["discord"] = ["Discord", "DiscordPTB", "DiscordCanary"], ["slack"] = ["slack"], ["teams"] = ["Teams", "ms-teams"],
        ["vscode"] = ["Code", "Code - Insiders"],
        ["steam"] = ["steam", "steamwebhelper"],
        ["epic"] = ["EpicGamesLauncher", "EpicWebHelper", "EpicGamesLauncher-Win64-Shipping", "EpicGamesLauncher-Win32-Shipping"],
        ["windows-wer"] = ["WerFault", "WerFaultSecure", "wermgr"]
    };
    public async Task<CleanupProcessCheck> CheckAsync(CleanupCategory category, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!category.RequiresClosedApplications) return new(true, "No application-close requirement for this category.");
        if (category.ApplicationKey == null || !KnownNames.TryGetValue(category.ApplicationKey, out var names)) return new(false, "Unknown application identity; cleanup is blocked.");
        Task<CleanupProcessCheck> operation;
        lock (sync)
        {
            if (active is { IsCompleted: false }) return new(false, "The previous application-use query has not finished; try again later.");
            operation = active = Task.Run(() => Check(category, names));
        }
        try { return await operation.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false); }
        catch (TimeoutException) { return new(false, "Application-use query exceeded two seconds; no cleanup was started."); }
    }
    private CleanupProcessCheck Check(CleanupCategory category, string[] names)
    {
        try
        {
            var state = probe.CheckProcesses(names);
            if (!state.Safe) return state;
            var files = ResourceAnchors(category);
            if (files.Count > 128) return new(false, "Too many application-use anchors; no cleanup was started.");
            return probe.CheckResources(files);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception)
        { return new(false, "Application use could not be verified (" + e.GetType().Name + ")."); }
    }
    public static IReadOnlyList<string> ResourceAnchors(CleanupCategory category)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in category.Targets)
        {
            if (target.ExactFile) { if (File.Exists(target.Path)) result.Add(target.Path); continue; }
            if (category.ApplicationKey == "windows-wer")
            {
                string report = Path.Combine(target.Path, "Report.wer");
                if (File.Exists(report)) result.Add(report);
            }
            // Known cache indexes supplement process identities. The cleanup engine separately leases every exact file at action time.
            foreach (string relative in new[] { "index", "index.log", "data_0", "data_1", "data_2", "data_3", @"index-dir\the-real-index", @"Cache_Data\index", @"Cache_Data\data_0", @"Cache_Data\index-dir\the-real-index" })
            {
                string file = Path.Combine(target.Path, relative);
                if (File.Exists(file)) result.Add(file);
            }
        }
        return result.ToArray();
    }
}

public sealed class NativeCleanupUsageProbe : ICleanupUsageProbe
{
    public CleanupProcessCheck CheckProcesses(IReadOnlyList<string> processNames)
    {
        foreach (string name in processNames)
        {
            Process[] processes;
            try { processes = Process.GetProcessesByName(name); }
            catch (Exception e) when (e is InvalidOperationException or Win32Exception) { return new(false, "Application process enumeration is unavailable."); }
            foreach (var process in processes)
            {
                using (process)
                {
                    try
                    {
                        if (process.HasExited) continue;
                        // Read immutable PID/start identity. Inaccessible matching processes are not assumed stopped.
                        _ = process.Id; _ = process.StartTime.ToUniversalTime();
                        return new(false, "Close the application and its background processes before scanning or cleaning this category.");
                    }
                    catch (InvalidOperationException) { }
                    catch (Win32Exception) { return new(false, "A matching application's process state is unavailable; cleanup is blocked."); }
                }
            }
        }
        return new(true, "No matching application process detected.");
    }
    public CleanupProcessCheck CheckResources(IReadOnlyList<string> filePaths)
    {
        if (filePaths.Count == 0) return new(true, "No matching application process or existing cache index detected; exact files are checked again at execution.");
        if (filePaths.Count > 128 || filePaths.Any(path => !WindowsCleanupCategoryProvider.OrdinaryFile(path))) return new(false, "Application-use anchors changed or are unsupported.");
        uint session; var key = new StringBuilder(33);
        if (RmStartSession(out session, 0, key) != 0) return new(false, "Windows resource-use query is unavailable.");
        try
        {
            if (RmRegisterResources(session, (uint)filePaths.Count, filePaths.ToArray(), 0, IntPtr.Zero, 0, IntPtr.Zero) != 0)
                return new(false, "Windows could not register the exact application-use query.");
            uint required, count = 0, reasons;
            int status = RmGetList(session, out required, ref count, null, out reasons);
            if (status == 0 && required == 0 && reasons == 0) return new(true, "Application and cache-file use checks passed.");
            for (int attempt = 0; attempt < 3 && status == 234; attempt++)
            {
                if (required is 0 or > 256) return new(false, "Application resource-use coverage is incomplete.");
                var users = new RestartProcessInfo[required]; count = required;
                status = RmGetList(session, out required, ref count, users, out reasons);
                if (status == 0)
                {
                    if (count == 0 && reasons != 0) return new(false, "Windows returned an unresolved resource-use reason.");
                    // The generic engine can hold its own exclusive file lease during this final check.
                    // RM_REBOOT_REASON describes ability to shut down users, not enumeration completeness; DetectedSelf is expected here.
                    bool others = users.Take((int)count).Any(item => item.Process.ProcessId != (uint)Environment.ProcessId);
                    return others ? new(false, "Another process is using application data; close it before cleaning.") : new(true, "Only the dashboard's own reviewed file lease is present.");
                }
            }
            return new(false, "Application resource-use coverage changed or is unavailable.");
        }
        finally { RmEndSession(session); }
    }
    [StructLayout(LayoutKind.Sequential)] private struct RestartProcess { public uint ProcessId; public System.Runtime.InteropServices.ComTypes.FILETIME Started; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct RestartProcessInfo
    {
        public RestartProcess Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Application;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Service;
        public int ApplicationType; public uint Status, SessionId;
        [MarshalAs(UnmanagedType.Bool)] public bool Restartable;
    }
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] private static extern int RmStartSession(out uint session, uint flags, StringBuilder key);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] private static extern int RmRegisterResources(uint session, uint count, string[] files, uint applicationCount, IntPtr applications, uint serviceCount, IntPtr services);
    [DllImport("rstrtmgr.dll")] private static extern int RmGetList(uint session, out uint required, ref uint count, [In, Out] RestartProcessInfo[]? processes, out uint reasons);
    [DllImport("rstrtmgr.dll")] private static extern int RmEndSession(uint session);
}
