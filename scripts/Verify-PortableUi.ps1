param([string]$PackageDirectory = '', [string]$ReportPath = '')
$ErrorActionPreference = 'Stop'
$projectPath = Split-Path $PSScriptRoot -Parent
if (!$PackageDirectory) { $PackageDirectory = Join-Path $projectPath 'artifacts\PC-Dashboard-win-x64' }
if (!$ReportPath) { $ReportPath = Join-Path $projectPath 'docs\portable-ui-verification-results.json' }
$PackageDirectory = [IO.Path]::GetFullPath($PackageDirectory)
$fixturePath = Join-Path $projectPath ('artifacts\portable-ui-data-' + [Guid]::NewGuid().ToString('N'))
$outputPath = Join-Path $projectPath 'artifacts\portable-ui-v061'
$start = [Diagnostics.ProcessStartInfo]::new()
$start.FileName = Join-Path $PackageDirectory 'PC Dashboard.exe'
$start.WorkingDirectory = $PackageDirectory
$start.UseShellExecute = $false
$start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
foreach ($argument in @('--verify-ui', '--data-dir', $fixturePath, '--verification-output', $outputPath)) { $start.ArgumentList.Add($argument) }
foreach ($key in @($start.Environment.Keys)) {
    if ($key.StartsWith('DOTNET_', [StringComparison]::OrdinalIgnoreCase)) { [void]$start.Environment.Remove($key) }
}
$start.Environment['PATH'] = [Environment]::GetFolderPath('System') + ';' + $env:SystemRoot
$beganUtc = [DateTimeOffset]::UtcNow
$process = [Diagnostics.Process]::Start($start)
$process.WaitForExit()
if ($process.ExitCode) { throw 'Portable UI verification failed. See artifacts\portable-ui-v061.' }
$report = Get-Content -LiteralPath (Join-Path $outputPath 'ui-verification.json') -Raw | ConvertFrom-Json
if ([DateTimeOffset]$report.completedUtc -lt $beganUtc -or @($report.tests | Where-Object { -not $_.passed }).Count -gt 0) { throw 'Portable UI report is stale or contains failed checks.' }
$report | Add-Member -NotePropertyName appAssemblySha256 -NotePropertyValue (Get-FileHash -LiteralPath (Join-Path $PackageDirectory 'PC Dashboard.dll') -Algorithm SHA256).Hash -Force
$report | Add-Member -NotePropertyName infrastructureSha256 -NotePropertyValue (Get-FileHash -LiteralPath (Join-Path $PackageDirectory 'PcDashboard.Infrastructure.dll') -Algorithm SHA256).Hash -Force
$report | Add-Member -NotePropertyName packagedExeLaunch -NotePropertyValue $true -Force
$report | Add-Member -NotePropertyName dotnetEnvironmentRemoved -NotePropertyValue $true -Force
$report | Add-Member -NotePropertyName pathRestrictedToWindows -NotePropertyValue $true -Force
$report | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $ReportPath -Encoding utf8
[pscustomobject]@{ Version = $report.applicationVersion; Passed = $report.tests.Count; Failed = 0; AppSha256 = $report.appAssemblySha256 }
