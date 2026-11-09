param(
  [ValidateSet('Chrome', 'Edge')][string]$Browser = 'Chrome',
  [string]$Report = 'docs\browser-cookie-native-acceptance.json',
  [switch]$NoBuild
)
$originalAppData = $env:APPDATA
. "$PSScriptRoot\Environment.ps1"
try {
  if (-not $NoBuild) {
    & $dotnetExe build 'tools\PcDashboard.BrowserPrivacyAcceptance\PcDashboard.BrowserPrivacyAcceptance.csproj' --configfile NuGet.Config -c Release --disable-build-servers -m:1 -p:RestorePackagesWithLockFile=true -p:RestoreLockedMode=true -p:RuntimeIdentifiers=win-x64
    if ($LASTEXITCODE) { throw 'Browser acceptance harness build failed' }
  }
  $env:APPDATA = $originalAppData
  & $dotnetExe 'tools\PcDashboard.BrowserPrivacyAcceptance\bin\Release\net10.0-windows\PcDashboard.BrowserPrivacyAcceptance.dll' --browser $Browser --report $Report
  if ($LASTEXITCODE) { throw 'Disposable browser cookie acceptance failed; inspect the redacted report.' }
}
finally { $env:APPDATA = $originalAppData }
