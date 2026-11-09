using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace PcDashboard.Infrastructure;

internal enum WindowsQuery { CurrentUserAppx, AppxRemovalInventory, RecentHardwareEvents, StartupAuxiliary, StorageReliability }

/// <summary>Allowlisted fixed read-only Windows queries returning structured JSON; never executes user-supplied script text.</summary>
internal static class ReadOnlyWindowsCommands
{
    private const string AppxRemovalScript = """
        [Console]::OutputEncoding=[Text.UTF8Encoding]::new($false)
        $ErrorActionPreference='Stop'; $ProgressPreference='SilentlyContinue'
        $all=@(Get-AppxPackage); $dependencyCounts=@{}
        foreach($entry in $all){foreach($dependency in $entry.Dependencies){$family=$dependency.PackageFamilyName;if($dependencyCounts.ContainsKey($family)){$dependencyCounts[$family]++}else{$dependencyCounts[$family]=1}}}
        $selected=@(Get-AppxPackage -PackageTypeFilter Main)
        if($env:PCDASH_APPX_FILTER){$selected=@($selected | Where-Object {$_.PackageFullName -ceq $env:PCDASH_APPX_FILTER})}
        $items=@($selected | ForEach-Object {
          $package=$_
          $dependent=0; if($dependencyCounts.ContainsKey($package.PackageFamilyName)){$dependent=$dependencyCounts[$package.PackageFamilyName]}
          $verified=$false; $services=0
          if($env:PCDASH_APPX_FILTER){$manifest=Get-AppxPackageManifest -Package $package; $services=@($manifest.SelectNodes("//*[local-name()='Extension'][contains(@Category,'windows.service')]")).Count; $verified=$true}
          [pscustomobject]@{Name=$package.Name;PackageFullName=$package.PackageFullName;PackageFamilyName=$package.PackageFamilyName;
            Publisher=$package.Publisher;Version=[string]$package.Version;Architecture=[string]$package.Architecture;
            InstallLocation=$package.InstallLocation;NonRemovable=$package.NonRemovable;IsFramework=$package.IsFramework;
            IsResourcePackage=$package.IsResourcePackage;SignatureKind=[string]$package.SignatureKind;
            Status=[string]$package.Status;Dependents=$dependent;HasServices=($services -gt 0);ManifestVerified=$verified}
        })
        [pscustomobject]@{Items=$items;CheckedUtc=[DateTimeOffset]::UtcNow.ToString('o')} | ConvertTo-Json -Depth 5 -Compress
        """;
    private const string AppxScript = "[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false); $ErrorActionPreference='Stop'; $ProgressPreference='SilentlyContinue'; " +
        "$items=@(Get-AppxPackage -PackageTypeFilter Main | Where-Object { -not $_.IsFramework -and -not $_.IsResourcePackage } | " +
        "Select-Object Name,PackageFullName,Publisher,@{Name='Version';Expression={[string]$_.Version}},@{Name='Architecture';Expression={[string]$_.Architecture}}); " +
        "[pscustomobject]@{Items=$items;CheckedUtc=[DateTimeOffset]::UtcNow.ToString('o')} | ConvertTo-Json -Compress -Depth 4";
    private const string EventsScript = "[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false); $ErrorActionPreference='Stop'; $ProgressPreference='SilentlyContinue'; " +
        "$query=\"*[System[(Provider[@Name='Microsoft-Windows-WHEA-Logger'] or Provider[@Name='disk'] or Provider[@Name='Display'] or Provider[@Name='storahci'] or Provider[@Name='stornvme']) and TimeCreated[timediff(@SystemTime) <= 604800000] and (Level=1 or Level=2 or Level=3)]]\"; " +
        "$events=@(); try { $events=@(Get-WinEvent -LogName System -FilterXPath $query -MaxEvents 200 -ErrorAction Stop) } " +
        "catch { if($_.FullyQualifiedErrorId -notlike 'NoMatchingEventsFound*') { throw } }; " +
        "$items=@($events | Group-Object ProviderName,Id | ForEach-Object { $latest=$_.Group | Sort-Object TimeCreated -Descending | Select-Object -First 1; " +
        "[pscustomobject]@{Provider=$latest.ProviderName;EventId=$latest.Id;Count=$_.Count;LastUtc=$latest.TimeCreated.ToUniversalTime().ToString('o');Level=$latest.Level} }); " +
        "[pscustomobject]@{Items=$items;Truncated=($events.Count -ge 200);CheckedUtc=[DateTimeOffset]::UtcNow.ToString('o')} | ConvertTo-Json -Compress -Depth 4";

    private const string StartupAuxiliaryScript = """
        [Console]::OutputEncoding=[Text.UTF8Encoding]::new($false)
        $ErrorActionPreference='Stop'; $ProgressPreference='SilentlyContinue'
        function Read-Executable([string]$command) {
          if([string]::IsNullOrWhiteSpace($command)){ return $null }
          $match=[regex]::Match($command,'^\s*"(?<path>[^"]+)"(?:\s|$)|^\s*(?<path>.+?\.(?:exe|com|sys|dll|bat|cmd|ps1|vbs|js))(?:\s|$)',[Text.RegularExpressions.RegexOptions]::IgnoreCase)
          if($match.Success){ return $match.Groups['path'].Value }
          return $null
        }
        $items=@(); $servicesOk=$false; $tasksOk=$false; $truncated=$false
        try {
          $services=@(Get-CimInstance -ClassName Win32_Service -ErrorAction Stop | Select-Object -First 1001)
          $servicesOk=$true; if($services.Count -gt 1000){$truncated=$true}
          $items+=@($services | Select-Object -First 1000 | ForEach-Object {
            [pscustomobject]@{Kind='Service';Id=$_.Name;Name=$_.DisplayName;Executable=(Read-Executable $_.PathName);State=$_.State;StartMode=$_.StartMode}
          })
        } catch { $servicesOk=$false }
        try {
          $tasks=@(Get-ScheduledTask -ErrorAction Stop | Select-Object -First 1001)
          $tasksOk=$true; if($tasks.Count -gt 1000){$truncated=$true}
          $items+=@($tasks | Select-Object -First 1000 | ForEach-Object {
            $paths=@($_.Actions | Select-Object -First 8 | ForEach-Object { if($_.Execute){ Read-Executable ([string]$_.Execute) } })
            [pscustomobject]@{Kind='Task';Id=($_.TaskPath+$_.TaskName);Name=$_.TaskName;Executable=($paths -join ' | ');State=[string]$_.State;Enabled=$_.Settings.Enabled}
          })
        } catch { $tasksOk=$false }
        [pscustomobject]@{Items=@($items);ServicesSucceeded=$servicesOk;TasksSucceeded=$tasksOk;Truncated=$truncated;CheckedUtc=[DateTimeOffset]::UtcNow.ToString('o')} | ConvertTo-Json -Compress -Depth 4
        """;

    private const string StorageScript = "[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false); $ErrorActionPreference='Stop'; $ProgressPreference='SilentlyContinue'; " +
        "$fields=@('Temperature','TemperatureMax','Wear','ReadErrorsTotal','ReadErrorsCorrected','ReadErrorsUncorrected','WriteErrorsTotal','WriteErrorsCorrected','WriteErrorsUncorrected','PowerOnHours','StartStopCycleCount','LoadUnloadCycleCount','ReadLatencyMax','WriteLatencyMax','FlushLatencyMax'); " +
        "$items=@(foreach($disk in Get-PhysicalDisk) { try { foreach($counter in @($disk | Get-StorageReliabilityCounter -ErrorAction Stop)) { $values=@{}; foreach($field in $fields) { if($null -ne $counter.$field) { $values[$field]=[string]$counter.$field } }; " +
        "[pscustomobject]@{DeviceId=[string]$disk.DeviceId;Quality='Good';Values=$values} } } catch { [pscustomobject]@{DeviceId=[string]$disk.DeviceId;Quality=[string]$_.Exception.NativeErrorCode;Values=@{}} } }); " +
        "[pscustomobject]@{Items=$items;CheckedUtc=[DateTimeOffset]::UtcNow.ToString('o')} | ConvertTo-Json -Compress -Depth 5";

    public static async Task<JsonDocument> RunAsync(WindowsQuery query, TimeSpan timeout, CancellationToken cancellationToken, string? appxFilter = null)
    {
        string script = query switch { WindowsQuery.CurrentUserAppx => AppxScript, WindowsQuery.AppxRemovalInventory => AppxRemovalScript, WindowsQuery.RecentHardwareEvents => EventsScript, WindowsQuery.StartupAuxiliary => StartupAuxiliaryScript, WindowsQuery.StorageReliability => StorageScript, _ => throw new ArgumentOutOfRangeException(nameof(query)) };
        var path = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var info = new ProcessStartInfo(path) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, RedirectStandardInput = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) }) info.ArgumentList.Add(argument);
        info.Environment["PCDASH_APPX_FILTER"] = appxFilter ?? "";
        using var process = new Process { StartInfo = info };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); deadline.CancelAfter(timeout);
        try
        {
            if (!process.Start()) throw new InvalidOperationException("Windows could not start the read-only inventory query.");
            process.StandardInput.Close();
            var stdout = ReadBounded(process.StandardOutput, deadline.Token);
            var stderr = ReadBounded(process.StandardError, deadline.Token);
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            string output = await stdout.ConfigureAwait(false); await stderr.ConfigureAwait(false);
            if (process.ExitCode != 0) throw new InvalidOperationException("The Windows inventory query failed or access was denied. No empty-inventory conclusion was made.");
            var document = JsonDocument.Parse(output);
            if (!document.RootElement.TryGetProperty("Items", out var items) || items.ValueKind != JsonValueKind.Array)
            { document.Dispose(); throw new InvalidOperationException("Windows returned an unrecognized inventory response."); }
            return document;
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            if (cancellationToken.IsCancellationRequested) throw;
            throw new TimeoutException("The read-only Windows query timed out; refresh later.");
        }
        catch (Win32Exception) { throw new InvalidOperationException("The Windows query is unavailable or inaccessible to this user."); }
    }
    private static async Task<string> ReadBounded(StreamReader reader, CancellationToken token)
    {
        var builder = new StringBuilder(); var buffer = new char[4096];
        while (true)
        {
            int count = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (count == 0) return builder.ToString();
            if (builder.Length + count > 2 * 1024 * 1024) throw new InvalidOperationException("Windows inventory exceeded its bounded output limit.");
            builder.Append(buffer, 0, count);
        }
    }
    internal static string String(JsonElement element, string property) => element.TryGetProperty(property, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : "Unknown";
}
