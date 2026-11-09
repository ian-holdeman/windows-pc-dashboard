param([string]$PackageDirectory = '', [string]$ReportPath = '')
$ErrorActionPreference = 'Stop'
$projectPath = Split-Path $PSScriptRoot -Parent
if (!$PackageDirectory) { $PackageDirectory = Join-Path $projectPath 'artifacts\PC-Dashboard-win-x64' }
if (!$ReportPath) { $ReportPath = Join-Path $projectPath 'docs\packaged-lifecycle-results.json' }
$PackageDirectory = [IO.Path]::GetFullPath($PackageDirectory)
$fixturePath = Join-Path $projectPath ('artifacts\packaged-lifecycle-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixturePath | Out-Null
$start = [Diagnostics.ProcessStartInfo]::new()
$start.FileName = Join-Path $PackageDirectory 'PC Dashboard.exe'
$start.WorkingDirectory = $PackageDirectory
$start.UseShellExecute = $false
$start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
$start.ArgumentList.Add('--verify-lifecycle')
$start.ArgumentList.Add('--data-dir')
$start.ArgumentList.Add($fixturePath)
foreach ($key in @($start.Environment.Keys)) {
    if ($key.StartsWith('DOTNET_', [StringComparison]::OrdinalIgnoreCase)) { [void]$start.Environment.Remove($key) }
}
$start.Environment['PATH'] = [Environment]::GetFolderPath('System') + ';' + $env:SystemRoot
$beganUtc = [DateTimeOffset]::UtcNow
$process = [Diagnostics.Process]::Start($start)
$packageCoreClr = $null
$runtimeInspectionError = $null
$appReportPath = Join-Path $fixturePath 'lifecycle-verification.json'
$watch = [Diagnostics.Stopwatch]::StartNew()
while (!(Test-Path -LiteralPath $appReportPath) -and $watch.Elapsed.TotalSeconds -lt 60) {
    if (!$packageCoreClr) {
        try {
            # Modules is cached per Process object; refresh after the apphost has loaded its CLR.
            $process.Refresh()
            $runtime = $process.Modules | Where-Object { $_.ModuleName -eq 'coreclr.dll' } | Select-Object -First 1
            if ($runtime) { $packageCoreClr = $runtime.FileName }
        } catch { $runtimeInspectionError = $_.Exception.Message }
    }
    Start-Sleep -Milliseconds 100
}
if (!(Test-Path -LiteralPath $appReportPath)) {
    throw ('Packaged lifecycle did not produce its report; fixture=' + $fixturePath + '; initialPid=' + $process.Id)
}
$report = Get-Content -LiteralPath $appReportPath -Raw | ConvertFrom-Json
$ids = @([int]$report.firstWindowProcessId, [int]$report.tray.processId, [int]$report.finalWindowProcessId)
$exitWatch = [Diagnostics.Stopwatch]::StartNew()
do {
    $remaining = @($ids | Where-Object {
        $item = Get-Process -Id $_ -ErrorAction SilentlyContinue
        $item -and !$item.HasExited
    })
    if ($remaining.Count) { Start-Sleep -Milliseconds 100 }
} while ($remaining.Count -and $exitWatch.Elapsed.TotalSeconds -lt 15)
$normalUser = !([Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator))
$packageRuntime = $packageCoreClr -and $packageCoreClr.StartsWith($PackageDirectory + '\', [StringComparison]::OrdinalIgnoreCase)
$handoffFiles = @(Get-ChildItem -LiteralPath $fixturePath -Filter 'handoff-*.json' -File | ForEach-Object { $_.Name })
$report | Add-Member -NotePropertyName packagedExeLaunch -NotePropertyValue $true
$report | Add-Member -NotePropertyName dotnetEnvironmentRemoved -NotePropertyValue $true
$report | Add-Member -NotePropertyName pathRestrictedToWindows -NotePropertyValue $true
$report | Add-Member -NotePropertyName normalUserToken -NotePropertyValue $normalUser
$report | Add-Member -NotePropertyName runtimeLoadedFromPackage -NotePropertyValue ([bool]$packageRuntime)
$report | Add-Member -NotePropertyName runtimeModule -NotePropertyValue $packageCoreClr
if (!$packageRuntime -and $runtimeInspectionError) { $report | Add-Member -NotePropertyName runtimeInspectionError -NotePropertyValue $runtimeInspectionError }
$report | Add-Member -NotePropertyName remainingFixtureProcessesAfterQuit -NotePropertyValue @($remaining)
$report | Add-Member -NotePropertyName handoffFilesRemaining -NotePropertyValue $handoffFiles
$report | Add-Member -NotePropertyName fixtureDataDirectory -NotePropertyValue $fixturePath
$report | Add-Member -NotePropertyName packagedAppSha256 -NotePropertyValue (Get-FileHash -LiteralPath (Join-Path $PackageDirectory 'PC Dashboard.dll') -Algorithm SHA256).Hash
$report | Add-Member -NotePropertyName packagedTraySha256 -NotePropertyValue (Get-FileHash -LiteralPath (Join-Path $PackageDirectory 'PcDashboard.TrayHost.dll') -Algorithm SHA256).Hash
$report | Add-Member -NotePropertyName beganUtc -NotePropertyValue $beganUtc
$report | Add-Member -NotePropertyName completedUtc -NotePropertyValue ([DateTimeOffset]::UtcNow)
$report.passed = $report.passed -and !$remaining.Count -and $normalUser -and $packageRuntime -and !$handoffFiles.Count
$report | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $ReportPath -Encoding utf8
$report | ConvertTo-Json -Depth 10
if (!$report.passed) { throw 'Packaged lifecycle verification failed; inspect the saved report.' }
