using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PcDashboard.Core;

namespace PcDashboard.Infrastructure;

public sealed record AppxRemovalSnapshot(InstalledApp App, string PackageFullName, string PackageFamilyName, string InstallLocation,
    bool NonRemovable, bool IsFramework, bool IsResourcePackage, string SignatureKind, string Status, int Dependents, bool HasServices, bool ManifestVerified = true);
public sealed record AppxRemovalOutcome(string Status, bool Removed, bool EffectsUnknown, string Detail);
public interface IAppxRemovalBackend
{
    Task<AppxRemovalSnapshot?> ReadAsync(string packageFullName, CancellationToken cancellationToken);
    Task<PackageProcessCheck> CheckUsageAsync(AppxRemovalSnapshot package, CancellationToken cancellationToken);
    Task<AppxRemovalOutcome> RemoveAsync(AppxRemovalSnapshot package);
}

public sealed class WindowsAppxRemovalBackend : IAppxRemovalBackend
{
    public async Task<IReadOnlyList<AppxRemovalSnapshot>> ReadAllAsync(CancellationToken cancellationToken)
    {
        using var json = await ReadOnlyWindowsCommands.RunAsync(WindowsQuery.AppxRemovalInventory, TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
        return Parse(json.RootElement);
    }
    public async Task<AppxRemovalSnapshot?> ReadAsync(string packageFullName, CancellationToken cancellationToken)
    {
        ValidateFullName(packageFullName);
        using var json = await ReadOnlyWindowsCommands.RunAsync(WindowsQuery.AppxRemovalInventory, TimeSpan.FromSeconds(15), cancellationToken, packageFullName).ConfigureAwait(false);
        return Parse(json.RootElement).SingleOrDefault(x => x.PackageFullName == packageFullName);
    }
    public static IReadOnlyList<AppxRemovalSnapshot> Parse(JsonElement root)
    {
        var items = root.GetProperty("Items");
        if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() > 2000) throw new InvalidOperationException("Unrecognized package action inventory.");
        var rows = new List<AppxRemovalSnapshot>();
        foreach (var item in items.EnumerateArray())
        {
            string Text(string key) => item.GetProperty(key).GetString() ?? throw new InvalidOperationException("Missing package identity field.");
            var fullName = Text("PackageFullName"); ValidateFullName(fullName);
            var app = new InstalledApp("appx:" + fullName, Text("Name"), Text("Version"), Text("Publisher"), Text("Architecture"), "Current-user Appx/MSIX package API");
            rows.Add(new(app, fullName, Text("PackageFamilyName"), Text("InstallLocation"), item.GetProperty("NonRemovable").GetBoolean(),
                item.GetProperty("IsFramework").GetBoolean(), item.GetProperty("IsResourcePackage").GetBoolean(), Text("SignatureKind"), Text("Status"),
                item.GetProperty("Dependents").GetInt32(), item.GetProperty("HasServices").GetBoolean(), item.GetProperty("ManifestVerified").GetBoolean()));
        }
        if (rows.DistinctBy(x => x.PackageFullName).Count() != rows.Count) throw new InvalidOperationException("Duplicate package identities.");
        return rows;
    }
    public static void ValidateFullName(string value)
    {
        if (!Regex.IsMatch(value, @"^[A-Za-z0-9][A-Za-z0-9.\-]{1,199}_[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+_(?:x86|x64|arm64|arm|neutral)_[A-Za-z0-9.\-]*_[a-z0-9]{13}$", RegexOptions.CultureInvariant))
            throw new InvalidOperationException("An exact Windows package full name is required.");
    }
    public static bool CanRemove(AppxRemovalSnapshot package, out string reason)
    {
        reason = "";
        try { ValidateFullName(package.PackageFullName); } catch (InvalidOperationException e) { reason = e.Message; return false; }
        if (package.App.Id != "appx:" + package.PackageFullName || !Path.IsPathFullyQualified(package.InstallLocation) || package.Dependents < 0)
        { reason = "Package identity or installation location is incomplete."; return false; }
        if (package.NonRemovable || package.IsFramework || package.IsResourcePackage || package.SignatureKind == "System" || package.HasServices)
        { reason = "Windows components, frameworks, resource packages and packages with system services are protected."; return false; }
        if (package.Dependents > 0) { reason = "Another installed package depends on this package; remove it through Windows Settings."; return false; }
        if (!package.ManifestVerified) { reason = "Inspect the selected package manifest before reviewing removal."; return false; }
        if (package.Status != "Ok") { reason = "Windows reports an unresolved package state; repair or review it in Windows Settings."; return false; }
        if (new[] { "Microsoft.DesktopAppInstaller", "Microsoft.WindowsStore", "Microsoft.StorePurchaseApp" }.Contains(package.App.Name, StringComparer.OrdinalIgnoreCase)
            || new[] { "security", "antivirus", "defender", "anti-cheat", "anticheat" }.Any(word => package.App.Name.Contains(word, StringComparison.OrdinalIgnoreCase)))
        { reason = "Windows package-management and protection components require their own Windows workflow."; return false; }
        return true;
    }

    public async Task<PackageProcessCheck> CheckUsageAsync(AppxRemovalSnapshot package, CancellationToken cancellationToken)
    {
        using var json = await RunAsync(package, remove: false, cancellationToken).ConfigureAwait(false);
        return new(json.RootElement.GetProperty("Matching").GetInt32(), json.RootElement.GetProperty("Unknown").GetInt32(), "Exact package identity and package-file usage checked.");
    }
    public async Task<AppxRemovalOutcome> RemoveAsync(AppxRemovalSnapshot package)
    {
        using var json = await RunAsync(package, remove: true, CancellationToken.None).ConfigureAwait(false);
        var root = json.RootElement; string status = root.GetProperty("Status").GetString() ?? "Unverified";
        return new(status, status == "Removed", status is "Failed" or "Unverified",
            status switch { "Removed" => "The exact package is no longer registered for the current user. App data may have been removed; there is no automatic undo.",
                "Blocked" => "A package process or package-file user is active, or usage could not be resolved. Nothing was removed; save work and close the app before retrying.",
                "Changed" => "Package identity or protection state changed since review. Nothing was removed.",
                _ => "Windows did not verify package removal. No process was killed by the dashboard; refresh the application list before retrying." });
    }
    public static ProcessStartInfo CreateStartInfo(AppxRemovalSnapshot package, bool remove)
    {
        if (!CanRemove(package, out var reason)) throw new InvalidOperationException(reason);
        using var resource = typeof(WindowsAppxRemovalBackend).Assembly.GetManifestResourceStream("PcDashboard.Infrastructure.AppxProcessProbe.cs")
            ?? throw new InvalidOperationException("Package usage helper is missing.");
        using var reader = new StreamReader(resource);
        var helper = Convert.ToBase64String(Encoding.UTF8.GetBytes(reader.ReadToEnd()));
        var script = "$ErrorActionPreference='Stop'; $ProgressPreference='SilentlyContinue'; [Console]::OutputEncoding=[Text.UTF8Encoding]::new($false); "
            + "Add-Type -TypeDefinition ([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($env:PCDASH_APPX_GUARD))); " + ActionScript;
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var value in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) }) info.ArgumentList.Add(value);
        info.Environment["PCDASH_APPX_EXPECTED"] = JsonSerializer.Serialize(package);
        info.Environment["PCDASH_APPX_GUARD"] = helper;
        info.Environment["PCDASH_APPX_REMOVE"] = remove ? "1" : "0";
        return info;
    }
    private static async Task<JsonDocument> RunAsync(AppxRemovalSnapshot package, bool remove, CancellationToken cancellationToken)
    {
        using var process = new Process { StartInfo = CreateStartInfo(package, remove) };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (!remove) deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            if (!process.Start()) throw new InvalidOperationException("Package action host could not start.");
            process.StandardInput.Close();
            var output = ReadBounded(process.StandardOutput, deadline.Token); var error = ReadBounded(process.StandardError, deadline.Token);
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            string result = await output.ConfigureAwait(false); await error.ConfigureAwait(false);
            if (process.ExitCode != 0) throw new InvalidOperationException("Windows package action host failed; current package state must be refreshed.");
            return JsonDocument.Parse(result);
        }
        catch (OperationCanceledException) when (!remove)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            if (cancellationToken.IsCancellationRequested) throw;
            throw new TimeoutException("Package usage query timed out; no removal was started.");
        }
    }
    private static async Task<string> ReadBounded(StreamReader reader, CancellationToken token)
    {
        var output = new StringBuilder(); var buffer = new char[4096];
        while (true)
        {
            int count = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (count == 0) return output.ToString();
            if (output.Length + count > 1024 * 1024) throw new InvalidOperationException("Package action output exceeded its limit.");
            output.Append(buffer, 0, count);
        }
    }
    private const string ActionScript = """
        $expected=$env:PCDASH_APPX_EXPECTED | ConvertFrom-Json
        $all=@(Get-AppxPackage)
        $package=@($all | Where-Object {$_.PackageFullName -ceq $expected.PackageFullName})
        $same=$package.Count -eq 1
        if($same){
          $p=$package[0]
          $same=($p.Name -ceq $expected.App.Name -and [string]$p.Version -ceq $expected.App.Version -and $p.Publisher -ceq $expected.App.Publisher -and
            [string]$p.Architecture -ceq $expected.App.Architecture -and $p.PackageFamilyName -ceq $expected.PackageFamilyName -and
            $p.InstallLocation -ceq $expected.InstallLocation -and -not $p.NonRemovable -and -not $p.IsFramework -and -not $p.IsResourcePackage -and
            [string]$p.SignatureKind -ceq $expected.SignatureKind -and [string]$p.SignatureKind -cne 'System' -and [string]$p.Status -ceq 'Ok')
          $same=$same -and @($all | Where-Object { @($_.Dependencies | ForEach-Object {$_.PackageFamilyName}) -contains $p.PackageFamilyName }).Count -eq 0
          $manifest=Get-AppxPackageManifest -Package $p
          $same=$same -and @($manifest.SelectNodes("//*[local-name()='Extension'][contains(@Category,'windows.service')]")).Count -eq 0
        }
        if(-not $same){[pscustomobject]@{Status='Changed';Matching=0;Unknown=1}|ConvertTo-Json -Compress;exit 0}
        $usage=[DashboardPackageProcessProbe]::Check($expected.PackageFamilyName,$expected.InstallLocation)
        if($env:PCDASH_APPX_REMOVE -cne '1'){[pscustomobject]@{Status='Checked';Matching=$usage[0];Unknown=$usage[1]}|ConvertTo-Json -Compress;exit 0}
        if($usage[0] -ne 0 -or $usage[1] -ne 0){[pscustomobject]@{Status='Blocked'}|ConvertTo-Json -Compress;exit 0}
        try {
          # Exact current-user removal only. No AllUsers, User, provisioning, force-shutdown or restart command is used.
          Remove-AppxPackage -Package $expected.PackageFullName -Confirm:$false -ErrorAction Stop
          $remaining=@(Get-AppxPackage | Where-Object {$_.PackageFullName -ceq $expected.PackageFullName})
          $status=if($remaining.Count -eq 0){'Removed'}else{'Unverified'}
          [pscustomobject]@{Status=$status}|ConvertTo-Json -Compress
        } catch {[pscustomobject]@{Status='Failed'}|ConvertTo-Json -Compress}
        """;
}
