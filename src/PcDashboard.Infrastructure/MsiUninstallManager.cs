using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using PcDashboard.Core;

namespace PcDashboard.Infrastructure;

public sealed record MsiUninstallApproval(string PlanId, string Fingerprint);
public sealed class MsiUninstallPlan
{
    private int consumed;
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public InstalledApp App { get; }
    public string ProductCode { get; }
    public string Consequence => "Windows Installer will remove this application. App settings, plugins or app-owned data may also be removed. Save your work and close the app first. There is no automatic undo. Windows Installer restart and automatic app shutdown are suppressed. Once started, this installer is not safely cancellable from the dashboard.";
    public string CommandPreview => $"msiexec.exe /x {ProductCode} /passive /norestart REBOOT=ReallySuppress MSIRESTARTMANAGERCONTROL=Disable";
    public string Fingerprint { get; }
    internal MsiUninstallPlan(InstalledApp app, string productCode)
    {
        App = app; ProductCode = productCode;
        Fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { Id, App, ProductCode }))));
    }
    public MsiUninstallApproval Approve() => new(Id, Fingerprint);
    internal bool Consume(MsiUninstallApproval approval) => approval.PlanId == Id && approval.Fingerprint == Fingerprint && Interlocked.CompareExchange(ref consumed, 1, 0) == 0;
}
public sealed record MsiUninstallResult(bool Succeeded, bool Changed, string Status, string Detail, bool RestartRequired, bool EffectsUnknown = false);
public interface IAppUninstallBackend
{
    InstalledApp? ReadInstalledEntry(string id);
    int QueryProductState(string productCode);
    bool MatchesProductIdentity(InstalledApp app, string productCode);
    Task<int> RunUninstallAsync(string productCode);
}

/// <summary>Exact registry-matched MSI products only. Arbitrary vendor uninstall strings are never executed.</summary>
public sealed class MsiUninstallManager
{
    private readonly IAppUninstallBackend backend;
    private static readonly SemaphoreSlim InstallerGate = new(1, 1);
    public MsiUninstallManager(IAppUninstallBackend? backend = null) => this.backend = backend ?? new WindowsMsiUninstallBackend();
    public bool CanPrepare(InstalledApp app, out string reason)
    {
        reason = "";
        if (Protected(app.Name + " " + app.Publisher))
        { reason = "Security, driver and anti-cheat software requires its own vendor workflow."; return false; }
        if (!TryProduct(app, out _))
        { reason = "This app does not have an exact registry-matched Windows Installer product command. Use Windows Installed Apps or the vendor's uninstaller; the dashboard will not execute an unknown command."; return false; }
        return true;
    }
    public MsiUninstallPlan Prepare(InstalledApp app)
    {
        if (!CanPrepare(app, out var reason)) throw new InvalidOperationException(reason);
        TryProduct(app, out var productCode);
        var current = backend.ReadInstalledEntry(app.Id);
        if (current != app) throw new InvalidOperationException("The installed app changed since inventory. Refresh before reviewing removal.");
        if (backend.QueryProductState(productCode) != 5) throw new InvalidOperationException("Windows Installer does not confirm this product as installed for the current context. Use Windows Installed Apps to review it.");
        if (!backend.MatchesProductIdentity(app, productCode)) throw new InvalidOperationException("The registered name, version, publisher or install scope does not match Windows Installer's product identity. Use Windows Installed Apps to review this app.");
        return new(app, productCode);
    }
    public async Task<MsiUninstallResult> ExecuteAsync(MsiUninstallPlan plan, MsiUninstallApproval approval, bool appsClosedConfirmed, CancellationToken cancellationToken)
    {
        if (!appsClosedConfirmed) return new(false, false, "Not confirmed", "Save work and close the selected app before approving removal.", false);
        if (!plan.Consume(approval)) return new(false, false, "Rejected", "Approval does not match this exact uninstall plan, or was already used.", false);
        bool acquired = false, started = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            acquired = await InstallerGate.WaitAsync(0, cancellationToken);
            if (!acquired) return new(false, false, "Busy", "A dashboard-managed uninstall is already running. Review a new plan after it finishes.", false);
            if (!CanPrepare(plan.App, out _) || !TryProduct(plan.App, out var product) || product != plan.ProductCode
                || backend.ReadInstalledEntry(plan.App.Id) != plan.App || backend.QueryProductState(plan.ProductCode) != 5 || !backend.MatchesProductIdentity(plan.App, plan.ProductCode))
                return new(false, false, "Changed", "The target no longer matches the reviewed installed app. Nothing was started.", false);
            cancellationToken.ThrowIfCancellationRequested();
            // Do not kill Windows Installer after it starts. Cancellation applies only before this boundary.
            started = true;
            int exitCode = await backend.RunUninstallAsync(plan.ProductCode);
            if (exitCode is 1602 or 1223) return new(false, false, "Cancelled", "Windows Installer or its approval prompt was cancelled. Verify the current app state before retrying.", false, true);
            if (exitCode is not (0 or 3010)) return new(false, false, "Failed", $"Windows Installer returned code {exitCode}. Removal was not verified. Administrator approval, an app still in use, or another installation may require attention; use Windows Installed Apps if needed.", false, true);
            // INSTALLSTATE_UNKNOWN(-1) means neither advertised nor installed. ABSENT(2) means installed for another user.
            int state = backend.QueryProductState(plan.ProductCode);
            bool registryGone = backend.ReadInstalledEntry(plan.App.Id) is null;
            if (state != -1 || !registryGone)
                return new(false, false, "Unverified", "Windows Installer reported completion, but both product removal and disappearance of the exact inventory entry could not be verified. Refresh the application list. No undo is implied.", exitCode == 3010, true);
            return new(true, true, "Removed", "Product removal and the exact uninstall entry's absence were verified." + (exitCode == 3010 ? " Windows reports a pending restart; the dashboard did not restart the PC." : "") + " No automatic undo is available.", exitCode == 3010);
        }
        catch (OperationCanceledException) when (!started) { return new(false, false, "Cancelled", "Cancelled before the installer started.", false); }
        catch (OperationCanceledException) { return new(false, false, "Unverified", "Installer tracking stopped after launch. The dashboard did not kill the installer; verify its final state before retrying.", false, true); }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223) { return new(false, false, "Cancelled", "Windows approval was dismissed. The dashboard did not bypass it.", false); }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException or System.Security.SecurityException)
        { return new(false, false, "Failed", $"The uninstall could not complete ({error.GetType().Name}). {(started ? "An installer may have run; refresh and verify the current app state." : "No installer was started.")} No administrator or restart restrictions were bypassed.", false, started); }
        finally { if (acquired) InstallerGate.Release(); }
    }
    internal static bool TryProduct(InstalledApp app, out string product)
    {
        product = "";
        if (!WindowsMsiUninstallBackend.TryEntryId(app.Id, out _, out _, out var keyProduct) || string.IsNullOrWhiteSpace(app.UninstallCommand) || app.UninstallCommand.Length > 4096) return false;
        var match = Regex.Match(app.UninstallCommand.Trim(), "^(?:\"(?<exe>[^\"]+)\"|(?<exe>\\S+))\\s+/(?<operation>[iIxX])\\s*(?<guid>\\{[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\\})\\s*$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        if (!match.Success) return false;
        string executable = match.Groups["exe"].Value;
        string expectedExecutable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "msiexec.exe");
        if (!executable.Equals("msiexec", StringComparison.OrdinalIgnoreCase) && !executable.Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase)
            && !executable.Equals(expectedExecutable, StringComparison.OrdinalIgnoreCase)) return false;
        if (!Guid.TryParseExact(match.Groups["guid"].Value, "B", out var commandGuid) || commandGuid != keyProduct) return false;
        product = commandGuid.ToString("B").ToUpperInvariant(); return true;
    }
    internal static bool Protected(string value) => new[] { "defender", "malwarebytes", "security", "antivirus", "anti-cheat", "anticheat", "driver", "vanguard", "battleye", "easyanticheat", "nvidia", "realtek", "intel", "amd", "crowdstrike", "sentinelone", "eset", "kaspersky", "bitdefender", "avast", "avg", "mcafee", "norton", "sophos", "webroot", "trendmicro", "fortinet", "zscaler", "windows update", "microsoft windows" }
        .Any(word => value.Contains(word, StringComparison.OrdinalIgnoreCase));
}

public sealed class WindowsMsiUninstallBackend : IAppUninstallBackend
{
    private const string UninstallRoot = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
    public InstalledApp? ReadInstalledEntry(string id)
    {
        if (!TryEntryId(id, out var hive, out var view, out _)) throw new InvalidOperationException("Unsupported uninstall registry target.");
        string keyName = id.Split('/')[2];
        using var root = RegistryKey.OpenBaseKey(hive, view); using var key = root.OpenSubKey(UninstallRoot + "\\" + keyName);
        if (key?.GetValue("DisplayName") is not string name) return null;
        if (key.GetValue("SystemComponent") is int hidden && hidden == 1) throw new InvalidOperationException("System components are protected.");
        return new(id, name, key.GetValue("DisplayVersion")?.ToString() ?? "Unknown", key.GetValue("Publisher")?.ToString() ?? "Unknown",
            view == RegistryView.Registry32 ? "32-bit registry" : "64-bit registry", $"{hive} uninstall registry", key.GetValue("UninstallString")?.ToString());
    }
    public int QueryProductState(string productCode)
    {
        ValidateProduct(productCode); return MsiQueryProductStateW(productCode);
    }
    public bool MatchesProductIdentity(InstalledApp app, string productCode)
    {
        ValidateProduct(productCode);
        if (!TryEntryId(app.Id, out var hive, out _, out _)) return false;
        string? name = ProductProperty(productCode, "InstalledProductName");
        string? version = ProductProperty(productCode, "VersionString");
        string? publisher = ProductProperty(productCode, "Publisher");
        string? scope = ProductProperty(productCode, "AssignmentType");
        return string.Equals(name?.Trim(), app.Name.Trim(), StringComparison.OrdinalIgnoreCase)
            && string.Equals(version?.Trim(), app.Version.Trim(), StringComparison.OrdinalIgnoreCase)
            && string.Equals(publisher?.Trim(), app.Publisher.Trim(), StringComparison.OrdinalIgnoreCase)
            && scope == (hive == RegistryHive.CurrentUser ? "0" : "1");
    }
    private static string? ProductProperty(string product, string property)
    {
        uint size = 0; uint result = MsiGetProductInfoW(product, property, null, ref size);
        if (result is not (0 or 234) || size > 4096) return null;
        var value = new StringBuilder((int)size + 1); size++;
        return MsiGetProductInfoW(product, property, value, ref size) == 0 ? value.ToString() : null;
    }
    public async Task<int> RunUninstallAsync(string productCode)
    {
        using var process = new Process { StartInfo = CreateStartInfo(productCode) };
        if (!process.Start()) throw new InvalidOperationException("Windows Installer could not start.");
        await process.WaitForExitAsync(CancellationToken.None); return process.ExitCode;
    }
    public static ProcessStartInfo CreateStartInfo(string productCode)
    {
        ValidateProduct(productCode);
        var info = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "msiexec.exe"))
        { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "/x", productCode, "/passive", "/norestart", "REBOOT=ReallySuppress", "MSIRESTARTMANAGERCONTROL=Disable" }) info.ArgumentList.Add(argument);
        return info;
    }
    internal static bool TryEntryId(string? id, out RegistryHive hive, out RegistryView view, out Guid product)
    {
        hive = RegistryHive.CurrentUser; view = RegistryView.Registry64; product = Guid.Empty;
        if (id is null) return false; var parts = id.Split('/');
        if (parts.Length != 3 || !Guid.TryParseExact(parts[2], "B", out product)) return false;
        if (parts[0] == "LocalMachine") hive = RegistryHive.LocalMachine; else if (parts[0] != "CurrentUser") return false;
        if (parts[1] == "Registry32") view = RegistryView.Registry32; else if (parts[1] != "Registry64") return false;
        return true;
    }
    private static void ValidateProduct(string value)
    { if (!Guid.TryParseExact(value, "B", out _)) throw new InvalidOperationException("An exact MSI product GUID is required."); }
    [DllImport("msi.dll", CharSet = CharSet.Unicode)] private static extern int MsiQueryProductStateW(string productCode);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)] private static extern uint MsiGetProductInfoW(string productCode, string property, StringBuilder? value, ref uint size);
}
