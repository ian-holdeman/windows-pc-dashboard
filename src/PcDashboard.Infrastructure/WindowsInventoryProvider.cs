using System.Collections;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using PcDashboard.Core;

namespace PcDashboard.Infrastructure;

/// <summary>Manual/startup inventories only. WMI is isolated to one bounded worker; partial results remain useful.</summary>
public sealed class WindowsInventoryProvider : IInventoryProvider
{
    private readonly object sync = new();
    private Task<InventorySnapshot>? fastPending;
    private Task<WmiSnapshot>? wmiPending;
    private readonly WindowsAppxProvider appx = new();
    private sealed record WmiSnapshot(List<DeviceInfo> Devices, string Security, List<string> Limitations);

    public async Task<InventorySnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var appxTask = ReadAppxSafe(cancellationToken);
        Task<InventorySnapshot> fastTask;
        lock (sync)
        {
            if (fastPending == null || fastPending.IsCompleted) fastPending = Task.Run(ReadFast);
            fastTask = fastPending;
        }
        InventorySnapshot fast;
        try { fast = await fastTask.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            fast = new([], [], [], [], "Windows details pending", "Restart state unknown", "Security coverage unknown", "Update status unknown",
                DateTimeOffset.UtcNow, ["Registry/volume inventory exceeded five seconds. It remains isolated to one worker; refresh later. No health or capacity conclusion is available."]);
        }
        Task<WmiSnapshot> task;
        lock (sync)
        {
            if (wmiPending == null || wmiPending.IsCompleted) wmiPending = Task.Run(ReadWmi);
            task = wmiPending;
        }
        try
        {
            var extra = await task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
            fast = fast with { Devices = fast.Devices.Concat(extra.Devices).ToArray(), SecurityStatus = fast.SecurityStatus + "\n" + extra.Security,
                Limitations = fast.Limitations.Concat(extra.Limitations).ToArray() };
        }
        catch (TimeoutException)
        {
            fast = fast with { Limitations = fast.Limitations.Concat(["Hardware/security inventory exceeded 10 seconds. Existing registry and volume results are partial; refresh later. No extra WMI worker will be started while it remains busy."]).ToArray() };
        }
        var packages = await appxTask.ConfigureAwait(false);
        return fast with { Apps = fast.Apps.Concat(packages.Apps).OrderBy(x => x.Name).ToArray(), Limitations = fast.Limitations.Concat([packages.Note]).ToArray() };
    }

    private async Task<(IReadOnlyList<InstalledApp> Apps, string Note)> ReadAppxSafe(CancellationToken token)
    {
        try { var apps = await appx.ReadAsync(token).ConfigureAwait(false); return (apps, appx.LastStatus); }
        catch (Exception e) when (e is TimeoutException or InvalidOperationException or System.Text.Json.JsonException)
        { return ([], "Appx inventory unavailable: " + e.Message); }
    }

    private static InventorySnapshot ReadFast()
    {
        var now = DateTimeOffset.UtcNow;
        var limitations = new List<string>();
        var devices = new List<DeviceInfo>();
        var volumes = new List<VolumeInfo>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            // Network and removable media can block or wake external devices. This first slice inventories fixed volumes only.
            if (drive.DriveType != DriveType.Fixed) continue;
            try
            {
                if (!drive.IsReady) { limitations.Add(drive.Name + " is not ready."); continue; }
                var name = new StringBuilder(1024);
                var id = GetVolumeNameForVolumeMountPoint(drive.Name, name, (uint)name.Capacity) ? name.ToString() : "mount:" + drive.Name;
                volumes.Add(new(id, drive.Name, drive.DriveFormat, drive.TotalSize, drive.TotalFreeSpace, "DriveInfo / Windows volume API", now));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            { limitations.Add(drive.Name + ": volume capacity unavailable or access denied."); }
        }
        var apps = ReadApps(limitations);
        var startup = ReadStartup(limitations);
        string os;
        using (var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
        {
            var build = key?.GetValue("CurrentBuildNumber")?.ToString() ?? Environment.OSVersion.Version.Build.ToString();
            var product = key?.GetValue("ProductName")?.ToString() ?? "Windows";
            // ProductName can retain Windows 10 text after an upgrade; the actual build disambiguates.
            if (int.TryParse(build, out var buildNumber) && buildNumber >= 22000) product = product.Replace("Windows 10", "Windows 11");
            os = $"{product} {key?.GetValue("DisplayVersion")} · build {build}.{key?.GetValue("UBR")} · {RuntimeInformation.OSArchitecture}";
        }
        string restart;
        try
        {
            using var cbs = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending");
            using var wu = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired");
            using var session = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager");
            restart = cbs != null || wu != null || session?.GetValue("PendingFileRenameOperations") is string[] { Length: > 0 }
                ? "A Windows restart indicator is present; no restart will be initiated."
                : "No restart indicator in the checked Windows registry locations; installer-specific state may differ.";
        }
        catch (UnauthorizedAccessException) { restart = "Restart state access denied; unknown."; }
        string updates = "Windows Update check time unavailable. Support/ESU entitlement and successful patch coverage are unverified.";
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\Results\Detect");
            if (key?.GetValue("LastSuccessTime") is string stamp && !string.IsNullOrWhiteSpace(stamp))
                updates = $"Windows Update registry last successful detection: {stamp} (provider-reported time). This does not verify patch installation or ESU coverage.";
        }
        catch (UnauthorizedAccessException) { }
        devices.Add(new("system:os", "Operating system", os, restart + " " + updates, "Windows version / update registry (read-only)", ReadingQuality.Partial, now));
        devices.Add(new("coverage:thermal", "Coverage", "CPU temperature unavailable", "No supported safe CPU temperature provider is installed by this app. Utilization does not establish thermal safety.", "Provider coverage", ReadingQuality.Unsupported, now));
        limitations.Add("Application inventory combines registry and current-user Main Appx/MSIX packages. Portable apps and other users' packages may be absent; absence is not evidence of disuse.");
        limitations.Add("Startup inventory includes Run entries and Startup-folder links. Services and scheduled tasks have a separate read-only view under Startup.");
        limitations.Add("Fixed mounted volumes only. SMART/NVMe reliability and device wear are not inferred from free space or filesystem format.");
        var security = WindowsSecurityStatus.Read();
        return new(devices, volumes, startup, apps, os, restart, string.Join(" · ", security.Select(s => s.Category + ": " + s.Status)), updates, now, limitations)
            { SecurityChecks = security };
    }

    internal static List<InstalledApp> ReadApps(List<string> limitations)
    {
        var apps = new List<InstalledApp>();
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var uninstall = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (uninstall == null) continue;
                foreach (var name in uninstall.GetSubKeyNames())
                {
                    using var item = uninstall.OpenSubKey(name);
                    if (item?.GetValue("DisplayName") is not string display || string.IsNullOrWhiteSpace(display)) continue;
                    if (item.GetValue("SystemComponent") is int hidden && hidden == 1) continue;
                    apps.Add(new($"{hive}/{view}/{name}", display, item.GetValue("DisplayVersion")?.ToString() ?? "Unknown",
                        item.GetValue("Publisher")?.ToString() ?? "Unknown", view == RegistryView.Registry32 ? "32-bit registry" : "64-bit registry",
                        $"{hive} uninstall registry", item.GetValue("UninstallString")?.ToString()));
                }
            }
            catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            { limitations.Add($"Some {hive}/{view} installed-app entries could not be read."); }
        }
        // Registry view is provenance, not a claim about executable architecture.
        return apps.DistinctBy(a => (a.Name, a.Version, a.Publisher, a.Source)).OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static List<StartupEntry> ReadStartup(List<string> limitations)
    {
        var entries = new List<StartupEntry>();
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run");
                if (key == null) continue;
                using var approvedRoot = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                using var approved = approvedRoot.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\" + (view == RegistryView.Registry32 ? "Run32" : "Run"));
                foreach (var name in key.GetValueNames())
                {
                    var command = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString() ?? "";
                    entries.Add(new($"{hive}/{view}/Run/{name}", name, command, "Not verified",
                        hive == RegistryHive.CurrentUser ? "Current user" : "All users", "Login · registry Run",
                        StartupState(approved?.GetValue(name)), $"{hive}/{view} Run + StartupApproved"));
                }
            }
            catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            { limitations.Add($"Some {hive}/{view} login entries could not be read."); }
        }
        foreach (var folder in new[] { Environment.SpecialFolder.Startup, Environment.SpecialFolder.CommonStartup })
        {
            var path = Environment.GetFolderPath(folder);
            if (!Directory.Exists(path)) continue;
            try
            {
                var hive = folder == Environment.SpecialFolder.Startup ? RegistryHive.CurrentUser : RegistryHive.LocalMachine;
                using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                using var approved = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder");
                foreach (var file in Directory.EnumerateFiles(path))
                {
                    if (string.Equals(Path.GetFileName(file), "desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                    entries.Add(new(file, Path.GetFileNameWithoutExtension(file), file, "Not verified", hive == RegistryHive.CurrentUser ? "Current user" : "All users",
                        "Login · Startup folder", StartupState(approved?.GetValue(Path.GetFileName(file))), "Startup folder + StartupApproved; link target not resolved"));
                }
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException) { limitations.Add("A Startup folder could not be read."); }
        }
        return entries.DistinctBy(x => (x.Name, x.Command, x.Scope, x.Kind)).OrderBy(x => x.Name).ToList();
    }

    internal static string StartupState(object? value) => value is byte[] { Length: >= 1 } bytes ? bytes[0] switch
    { 2 or 6 => "Enabled (Windows approval)", 3 or 7 => "Disabled (Windows approval)", _ => "Unknown Windows approval state" }
        : "Registered; enablement not confirmed";

    private static WmiSnapshot ReadWmi()
    {
        var devices = new List<DeviceInfo>(); var limitations = new List<string>();
        var security = "Antivirus status unavailable; no scan result is inferred.";
        void Query(string scope, string query, string[] fields, Action<Dictionary<string, string>> accept)
        {
            try { foreach (var row in WmiQuery(scope, query, fields)) accept(row); }
            catch (Exception e) when (e is COMException or UnauthorizedAccessException or InvalidOperationException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
            { limitations.Add($"{scope}: inventory unavailable or access denied ({(e is COMException ce ? $"0x{ce.HResult:X8}" : e.GetType().Name)}). Refresh later; no health conclusion is drawn."); }
        }
        Query(@"root\cimv2", "SELECT ProcessorId,Name,NumberOfCores,NumberOfLogicalProcessors,MaxClockSpeed FROM Win32_Processor",
            ["ProcessorId", "Name", "NumberOfCores", "NumberOfLogicalProcessors", "MaxClockSpeed"], row =>
            devices.Add(new("cpu:" + row["ProcessorId"], "Processor", row["Name"], $"{row["NumberOfCores"]} cores · {row["NumberOfLogicalProcessors"]} logical processors · nominal maximum clock {row["MaxClockSpeed"]} MHz (not effective clock)", "WMI Win32_Processor", ReadingQuality.Good, DateTimeOffset.UtcNow)));
        Query(@"root\cimv2", "SELECT PNPDeviceID,Name,DriverVersion,VideoProcessor FROM Win32_VideoController", ["PNPDeviceID", "Name", "DriverVersion", "VideoProcessor"], row =>
            devices.Add(new("adapter:" + row["PNPDeviceID"], "Graphics adapter", row["Name"], "Driver " + row["DriverVersion"] + " · " + row["VideoProcessor"], "WMI Win32_VideoController", ReadingQuality.Good, DateTimeOffset.UtcNow)));
        Query(@"root\cimv2", "SELECT DeviceID,PNPDeviceID,SerialNumber,Model,Size,MediaType,FirmwareRevision FROM Win32_DiskDrive", ["DeviceID", "PNPDeviceID", "SerialNumber", "Model", "Size", "MediaType", "FirmwareRevision"], row =>
        {
            var serial = row["SerialNumber"].Trim();
            var id = !string.IsNullOrEmpty(serial) && serial != "Unknown" ? "drive:" + serial + ":" + row["Model"] : "drive-pnp:" + row["PNPDeviceID"];
            var size = double.TryParse(row["Size"], out var bytes) ? $"{bytes / (1024 * 1024 * 1024):N1} GiB" : "Capacity unavailable";
            devices.Add(new(id, "Physical drive", row["Model"], $"{size} · {row["MediaType"]} · {row["DeviceID"]} · firmware {row["FirmwareRevision"]}. Reliability/temperature/wear not supplied by this provider; health unknown.", "WMI Win32_DiskDrive; identity from serial/model or PNP ID", ReadingQuality.Partial, DateTimeOffset.UtcNow));
        });
        var antivirus = new List<string>();
        Query(@"root\SecurityCenter2", "SELECT displayName,productState FROM AntiVirusProduct", ["displayName", "productState"], row => antivirus.Add(row["displayName"] + " (raw productState " + row["productState"] + ")"));
        if (antivirus.Count > 0) security = "Registered security providers: " + string.Join(", ", antivirus) + ". Registration is not verification of protection or a clean scan.";
        Query(@"root\Microsoft\Windows\Defender", "SELECT AntivirusEnabled,RealTimeProtectionEnabled,QuickScanEndTime,FullScanEndTime,AntivirusSignatureLastUpdated FROM MSFT_MpComputerStatus",
            ["AntivirusEnabled", "RealTimeProtectionEnabled", "QuickScanEndTime", "FullScanEndTime", "AntivirusSignatureLastUpdated"], row =>
        {
            devices.Add(new("security:defender", "Security", "Microsoft Defender", $"Antivirus enabled: {row["AntivirusEnabled"]} · real-time protection: {row["RealTimeProtectionEnabled"]}. Provider quick-scan end: {ReadableWmiTime(row["QuickScanEndTime"])}; full-scan end: {ReadableWmiTime(row["FullScanEndTime"])}; signature update: {ReadableWmiTime(row["AntivirusSignatureLastUpdated"])}. Scan findings/scope and third-party scan results are not verified.", "WMI MSFT_MpComputerStatus", ReadingQuality.Partial, DateTimeOffset.UtcNow));
        });
        return new(devices, security, limitations);
    }

    internal static string ReadableWmiTime(string value)
    {
        if (value == "Unknown" || value.StartsWith("1601") || value.StartsWith("0000")) return "Unknown";
        if (value.Length >= 25 && DateTime.TryParseExact(value[..14], "yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var date) && int.TryParse(value.Substring(22, 3), out var minutes) && minutes <= 840)
        {
            var offset = TimeSpan.FromMinutes(value[21] == '-' ? -minutes : minutes);
            return new DateTimeOffset(date, offset).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz");
        }
        return value;
    }

    internal static IReadOnlyList<Dictionary<string, string>> WmiQuery(string scope, string query, string[] fields)
    {
        object? locator = null, services = null, results = null;
        string stage = "locator";
        var rows = new List<Dictionary<string, string>>();
        try
        {
            var type = Type.GetTypeFromProgID("WbemScripting.SWbemLocator") ?? throw new InvalidOperationException("WMI scripting is unavailable");
            locator = Activator.CreateInstance(type)!;
            stage = "connect";
            services = ((dynamic)locator).ConnectServer(".", scope);
            stage = "query";
            // .NET's COM IEnumerable adapter resets the enumerator; ForwardOnly (32) rejects that.
            results = ((dynamic)services).ExecQuery(query, "WQL", 16);
            stage = "enumerate";
            foreach (var item in (IEnumerable)results)
            {
                try
                {
                    var values = new Dictionary<string, string>();
                    foreach (var field in fields)
                    {
                        object? property = null, properties = null;
                        try
                        {
                            stage = "properties";
                            properties = ((dynamic)item).Properties_;
                            stage = "field " + field;
                            property = ((dynamic)properties).Item(field);
                            stage = "value " + field;
                            var value = ((dynamic)property).Value;
                            values[field] = value?.ToString() ?? "Unknown";
                        }
                        finally { Release(property); Release(properties); }
                    }
                    rows.Add(values);
                }
                finally { Release(item); }
                if (rows.Count >= 1000) break;
            }
            return rows;
        }
        catch (COMException e) { throw new COMException("WMI " + stage + ": " + e.Message, e.HResult); }
        finally { Release(results); Release(services); Release(locator); }
    }
    private static void Release(object? value) { if (value != null && Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value); }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string mountPoint, StringBuilder name, uint size);
}
