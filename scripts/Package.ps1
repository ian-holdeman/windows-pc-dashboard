param([switch]$FrameworkDependent, [switch]$SkipArchive, [switch]$VersionedOutput)
. "$PSScriptRoot/Environment.ps1"
. "$PSScriptRoot/Release.Common.ps1"
if ([IO.File]::ReadAllText((Join-Path $projectRoot 'src/PcDashboard.Infrastructure/StorageScanner.cs')) -match '\bretainedDownloads\b') { throw 'Move per-user retained-download defaults into local preferences before preparing a public binary.' }
$artifacts = Join-Path $projectRoot 'artifacts'; New-Item -ItemType Directory -Path $artifacts -Force | Out-Null
$projectVersion = ([xml](Get-Content -LiteralPath (Join-Path $projectRoot 'src/PcDashboard.App/PcDashboard.App.csproj') -Raw)).Project.PropertyGroup.Version | Where-Object { $_ }
if ($projectVersion -notmatch '^\d+\.\d+\.\d+$') { throw 'Package version must be a three-part numeric version.' }
$packageName = if ($VersionedOutput) { 'PC-Dashboard-' + $projectVersion + '-win-x64' } else { 'PC-Dashboard-win-x64' }
$destination = Assert-ReleasePath (Join-Path $artifacts $packageName) $artifacts
$archive = Assert-ReleasePath (Join-Path $artifacts ($packageName + '.zip')) $artifacts
if ($VersionedOutput) { Assert-NewReleaseOutput $destination $archive }
else { Assert-ReleaseDirectoryUnused $destination }
$stage = Assert-ReleasePath (Join-Path $artifacts ('.package-stage-' + [Guid]::NewGuid().ToString('N'))) $artifacts
New-Item -ItemType Directory -Path $stage | Out-Null
$contained = if ($FrameworkDependent) { 'false' } else { 'true' }
# Publish into a new stage; preserve the usable package on publish/validation failure.
foreach ($project in @('src/PcDashboard.App/PcDashboard.App.csproj','src/PcDashboard.TrayHost/PcDashboard.TrayHost.csproj')) {
    & $dotnetExe publish $project -c Release -r win-x64 --self-contained $contained --configfile NuGet.Config -o $stage --disable-build-servers -m:1 -p:DebugType=None -p:DebugSymbols=false -p:RestoreLockedMode=true -p:RestorePackagesWithLockFile=true -p:RuntimeIdentifiers=win-x64
    if ($LASTEXITCODE) { throw ('Publish failed; prior package retained. Project: ' + $project) }
}
foreach ($relative in @('README.md','docs/SAFETY.md','docs/RELEASE.md','docs/DEPENDENCIES.md','docs/licenses/YamlDotNet.LICENSE.txt')) {
    $target = Join-Path $stage $relative; New-Item -ItemType Directory -Path (Split-Path $target -Parent) -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $projectRoot $relative) -Destination $target
}
foreach ($license in @('LICENSE','LICENSE.txt','LICENSE.md','NOTICE','NOTICE.txt')) {
    if (Test-Path -LiteralPath (Join-Path $projectRoot $license) -PathType Leaf) { Copy-Item -LiteralPath (Join-Path $projectRoot $license) -Destination $stage }
}
foreach ($notice in @('LICENSE.txt','ThirdPartyNotices.txt')) {
    $noticePath = Join-Path (Split-Path $dotnetExe -Parent) $notice
    if (!(Test-Path -LiteralPath $noticePath -PathType Leaf)) { throw ('Required Microsoft notice is missing: ' + $notice) }
    Copy-Item -LiteralPath $noticePath -Destination (Join-Path $stage ('dotnet-' + $notice))
}
foreach ($required in @('PC Dashboard.exe','PC Dashboard.dll','PC Dashboard.runtimeconfig.json','PcDashboard.TrayHost.exe','PcDashboard.TrayHost.dll','PcDashboard.Infrastructure.dll','YamlDotNet.dll')) {
    if (!(Test-Path -LiteralPath (Join-Path $stage $required) -PathType Leaf)) { throw ('Published package incomplete: ' + $required) }
}
Assert-PublicReleaseContent $stage
$version = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $stage 'PC Dashboard.dll')).ProductVersion.Split('+')[0]
if ($version -ne $projectVersion) { throw 'Published app version differs from the selected package version; prior package retained.' }
$trayVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $stage 'PcDashboard.TrayHost.dll')).ProductVersion.Split('+')[0]
if ($trayVersion -ne $version) { throw 'Published app and tray versions differ; prior package retained.' }
Write-ReleaseManifest $stage $(if ($FrameworkDependent) { 'windows-x64-framework-dependent' } else { 'windows-x64-self-contained' }) $version
$null = Test-ReleaseManifest $stage
$newArchive = Join-Path $artifacts ('.package-' + [Guid]::NewGuid().ToString('N') + '.zip')
if (!$SkipArchive) { $hash = New-ReleaseArchive $stage $newArchive }
# Recheck after publishing, before any old package is moved. Never stop a process.
if ($VersionedOutput) { Assert-NewReleaseOutput $destination $archive }
else { Assert-ReleaseDirectoryUnused $destination }
$prior = Publish-ReleaseDirectory $stage $destination $artifacts -CreateNew:$VersionedOutput
if (!$SkipArchive) {
    if (Test-Path -LiteralPath $archive) {
        if (!$prior) { $prior = Join-Path $artifacts ('prior-releases/' + [Guid]::NewGuid().ToString('N')); New-Item -ItemType Directory -Path $prior -Force | Out-Null }
        Move-Item -LiteralPath $archive -Destination (Join-Path $prior ($packageName + '.zip'))
        if (Test-Path -LiteralPath ($archive + '.sha256')) { Move-Item -LiteralPath ($archive + '.sha256') -Destination (Join-Path $prior ($packageName + '.zip.sha256')) }
    }
    Move-Item -LiteralPath $newArchive -Destination $archive
    ($hash + '  ' + $packageName + '.zip') | Set-Content -LiteralPath ($archive + '.sha256') -Encoding ascii
}
[pscustomobject]@{ Package = $destination; Version = $version; SelfContained = !$FrameworkDependent; Archive = $(if (!$SkipArchive) { $archive }); SHA256 = $(if (!$SkipArchive) { $hash }) }
