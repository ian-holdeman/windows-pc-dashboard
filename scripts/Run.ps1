param([switch]$Isolated)
$originalAppData = $env:APPDATA
. "$PSScriptRoot\Environment.ps1"
$env:APPDATA = $originalAppData
$app = Join-Path $projectRoot 'src\PcDashboard.App\bin\Release\net10.0-windows\PC Dashboard.dll'
if (!(Test-Path -LiteralPath $app)) { throw 'Run scripts\Build.ps1 first.' }
$appArgs = @($app)
if ($Isolated) { $appArgs += @('--data-dir', (Join-Path $projectRoot 'artifacts\manual-test-data')) }
& $dotnetExe @appArgs
