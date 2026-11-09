param([string]$PackageDirectory = '')
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\Environment.ps1"
$fixturePath = Join-Path $projectRoot ('artifacts\settings-restart-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixturePath | Out-Null
if ($PackageDirectory) { $PackageDirectory = [IO.Path]::GetFullPath($PackageDirectory) }
foreach ($stage in @('save', 'load')) {
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = if ($PackageDirectory) { Join-Path $PackageDirectory 'PC Dashboard.exe' } else { $dotnetExe }
    if (!$PackageDirectory) { $start.ArgumentList.Add((Join-Path $projectRoot 'src\PcDashboard.App\bin\Release\net10.0-windows\PC Dashboard.dll')) }
    $start.WorkingDirectory = if ($stage -eq 'save') { $projectRoot } else { $fixturePath }
    $start.UseShellExecute = $false
    $start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    $start.ArgumentList.Add('--verify-settings-' + $stage)
    $start.ArgumentList.Add('--data-dir')
    $start.ArgumentList.Add($fixturePath)
    if ($PackageDirectory) {
        foreach ($key in @($start.Environment.Keys)) { if ($key.StartsWith('DOTNET_', [StringComparison]::OrdinalIgnoreCase)) { [void]$start.Environment.Remove($key) } }
        $start.Environment['PATH'] = [Environment]::GetFolderPath('System') + ';' + $env:SystemRoot
    }
    $process = [Diagnostics.Process]::Start($start)
    if (!$process.WaitForExit(30000)) { throw ('Settings verification did not finish: ' + $stage + '; fixture=' + $fixturePath) }
    if ($process.ExitCode) { throw ('Settings verification failed: ' + $stage + '; fixture=' + $fixturePath) }
}
$save = Get-Content -LiteralPath (Join-Path $fixturePath 'settings-save-verification.json') -Raw | ConvertFrom-Json
$load = Get-Content -LiteralPath (Join-Path $fixturePath 'settings-load-verification.json') -Raw | ConvertFrom-Json
$report = [ordered]@{ completedUtc = [DateTimeOffset]::UtcNow; passed = ($save.passed -and $load.passed -and $save.processId -ne $load.processId -and $save.workingDirectory -ne $load.workingDirectory); save = $save; load = $load; packaged = [bool]$PackageDirectory }
if ($PackageDirectory) { $report['packagedAppSha256'] = (Get-FileHash -LiteralPath (Join-Path $PackageDirectory 'PC Dashboard.dll') -Algorithm SHA256).Hash }
$reportFile = if ($PackageDirectory) { 'packaged-settings-restart-results.json' } else { 'settings-restart-results.json' }
$report | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $projectRoot ('docs\' + $reportFile)) -Encoding utf8
$report | ConvertTo-Json -Depth 10
if (!$report.passed) { throw 'Settings restart checks failed.' }
