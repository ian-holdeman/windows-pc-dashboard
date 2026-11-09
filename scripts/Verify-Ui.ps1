. "$PSScriptRoot\Environment.ps1"
$fixtureDirectory = Join-Path $projectRoot ('artifacts\ui-verification-data\' + [Guid]::NewGuid().ToString('N'))
& $dotnetExe 'src\PcDashboard.App\bin\Release\net10.0-windows\PC Dashboard.dll' --verify-ui --data-dir $fixtureDirectory --verification-output "$projectRoot\artifacts\ui-verification"
if ($LASTEXITCODE) { throw 'Rendered UI verification failed. See artifacts\ui-verification.' }
