param([ValidatePattern('^[A-Za-z0-9][A-Za-z0-9-]{0,70}$')][string]$Name = 'PC-Dashboard-source', [switch]$SkipArchive)
# PowerShell 7. Source-only allowlist; never a recursive copy of the working directory.
. "$PSScriptRoot/Release.Common.ps1"
$project = Split-Path $PSScriptRoot -Parent
$artifacts = Join-Path $project 'artifacts'; New-Item -ItemType Directory -Path $artifacts -Force | Out-Null
$stage = Assert-ReleasePath (Join-Path $artifacts ('.source-stage-' + [Guid]::NewGuid().ToString('N'))) $artifacts
New-Item -ItemType Directory -Path $stage | Out-Null
$files = [Collections.Generic.List[string]]::new()
foreach ($file in @('.gitignore','.gitattributes','README.md','Directory.Build.props','global.json','NuGet.Config','PcDashboard.slnx',
    '.github/workflows/windows.yml','.github/dependabot.yml','docs/RELEASE.md','docs/SAFETY.md','docs/DEPENDENCIES.md','docs/BROWSER-COOKIE-CONTROLS.md','docs/licenses/YamlDotNet.LICENSE.txt',
    'scripts/Build.ps1','scripts/Environment.ps1','scripts/Run.ps1','scripts/Package.ps1','scripts/Release.Common.ps1','scripts/Prepare-SourceRelease.ps1',
    'scripts/Test-Release.ps1','scripts/Test-ReleaseTooling.ps1','scripts/Verify-Ui.ps1','scripts/Verify-PortableUi.ps1','scripts/Verify-Settings.ps1','scripts/Verify-PackagedLifecycle.ps1',
    'scripts/Verify-BrowserCookies.ps1')) { $files.Add($file) }
foreach ($folder in @('src','tests','tools/PcDashboard.ProviderProbe','tools/PcDashboard.BrowserPrivacyAcceptance')) {
    # Walk only ordinary children, excluding generated trees before traversal.
    $pending = [Collections.Generic.Stack[string]]::new(); $pending.Push((Join-Path $project $folder))
    while ($pending.Count) {
        foreach ($item in Get-ChildItem -LiteralPath $pending.Pop() -Force) {
            if ($item.Name -in @('bin','obj','.git','.vs')) { continue }
            if (([uint32]$item.Attributes -band 0x441400) -ne 0) { throw 'Source contains a link or cloud placeholder.' }
            if ($item.PSIsContainer) { $pending.Push($item.FullName); continue }
            $relative = [IO.Path]::GetRelativePath($project, $item.FullName).Replace('\','/')
            if ($item.Extension -in @('.cs','.csproj','.xaml','.manifest') -or $item.Name -eq 'packages.lock.json' -or $relative -eq 'src/PcDashboard.App/Assets/dashboard.ico') { $files.Add($relative) }
        }
    }
}
foreach ($license in @('LICENSE','LICENSE.txt','LICENSE.md','NOTICE','NOTICE.txt')) { if (Test-Path -LiteralPath (Join-Path $project $license) -PathType Leaf) { $files.Add($license) } }
foreach ($relative in $files | Sort-Object -Unique) {
    $source = Assert-ReleasePath (Join-Path $project $relative) $project
    if (!(Test-Path -LiteralPath $source -PathType Leaf)) { throw ('Required release input is missing: ' + $relative) }
    $target = Join-Path $stage $relative; New-Item -ItemType Directory -Path (Split-Path $target -Parent) -Force | Out-Null
    Copy-Item -LiteralPath $source -Destination $target
    if ($relative -eq 'docs/BROWSER-COOKIE-CONTROLS.md') {
        # Keep technical schema/acceptance guidance, but never copy or link private workspace reports.
        $publicText = [IO.File]::ReadAllText($target)
        $publicText = [regex]::Replace($publicText, '\[([^\]]+)\]\((?!https?://)[^):]+\.json\)', '$1 (local validation report, excluded from this export)')
        [IO.File]::WriteAllText($target, $publicText, [Text.UTF8Encoding]::new($false))
    }
}
Assert-PublicReleaseContent $stage -Source
$version = ([xml](Get-Content -LiteralPath (Join-Path $project 'src/PcDashboard.App/PcDashboard.App.csproj') -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
Write-ReleaseManifest $stage 'source' $version; $manifest = Test-ReleaseManifest $stage
$archive = Join-Path $artifacts ($Name + '.zip'); $newArchive = Join-Path $artifacts ('.source-' + [Guid]::NewGuid().ToString('N') + '.zip')
if (!$SkipArchive) { $hash = New-ReleaseArchive $stage $newArchive }
$destination = Join-Path $artifacts $Name
$prior = Publish-ReleaseDirectory $stage $destination $artifacts
if (!$SkipArchive) {
    if (Test-Path -LiteralPath $archive) {
        if (!$prior) { $prior = Join-Path $artifacts ('prior-releases/' + [Guid]::NewGuid().ToString('N')); New-Item -ItemType Directory -Path $prior -Force | Out-Null }
        Move-Item -LiteralPath $archive -Destination (Join-Path $prior ($Name + '.zip'))
        if (Test-Path -LiteralPath ($archive + '.sha256')) { Move-Item -LiteralPath ($archive + '.sha256') -Destination (Join-Path $prior ($Name + '.zip.sha256')) }
    }
    Move-Item -LiteralPath $newArchive -Destination $archive
    ($hash + '  ' + $Name + '.zip') | Set-Content -LiteralPath ($archive + '.sha256') -Encoding ascii
}
[pscustomobject]@{ Name = $Name; Files = $manifest.files.Count; Version = $version; SourceDirectory = $destination; Archive = $(if (!$SkipArchive) { $archive }); LicenseSelected = @(Get-ChildItem -LiteralPath $destination -File | Where-Object { $_.Name -match '^LICENSE(?:\.|$)' }).Count -gt 0 }
