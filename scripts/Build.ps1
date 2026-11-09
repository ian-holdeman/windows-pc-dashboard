param([switch]$Test)
. "$PSScriptRoot\Environment.ps1"
& $dotnetExe restore PcDashboard.slnx --configfile NuGet.Config --locked-mode -p:RestorePackagesWithLockFile=true -p:RuntimeIdentifiers=win-x64 --disable-parallel
if ($LASTEXITCODE) { throw 'Locked dependency restore failed; review dependency changes before updating lockfiles.' }
& $dotnetExe build 'src\PcDashboard.App\PcDashboard.App.csproj' --no-restore -p:RuntimeIdentifiers=win-x64 -c Release --disable-build-servers -m:1
if ($LASTEXITCODE) { throw 'Application build failed' }
if ($Test) {
  & $dotnetExe run --project 'tests\PcDashboard.Tests\PcDashboard.Tests.csproj' --no-restore -p:RuntimeIdentifiers=win-x64 -c Release -- --report 'docs\test-results.json'
  if ($LASTEXITCODE) { throw 'Fixture tests failed' }
  & $dotnetExe build 'tools\PcDashboard.ProviderProbe\PcDashboard.ProviderProbe.csproj' --no-restore -p:RuntimeIdentifiers=win-x64 -c Release --disable-build-servers -m:1
  if ($LASTEXITCODE) { throw 'Provider fixture build failed' }
  foreach ($suite in @('--update-fixtures', '--extended-fixtures', '--drive-fixtures', '--package-fixtures')) {
    & $dotnetExe 'tools\PcDashboard.ProviderProbe\bin\Release\net10.0-windows\PcDashboard.ProviderProbe.dll' $suite
    if ($LASTEXITCODE) { throw "Provider fixture suite failed: $suite" }
  }
}
