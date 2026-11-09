# Isolated release-file fixtures only; no app launch or maintenance.
. "$PSScriptRoot/Release.Common.ps1"
$project = Split-Path $PSScriptRoot -Parent
$artifacts = Join-Path $project 'artifacts'; New-Item -ItemType Directory -Path $artifacts -Force | Out-Null
$fixture = Assert-ReleasePath (Join-Path $artifacts ('release-tooling-' + [Guid]::NewGuid().ToString('N'))) $artifacts
New-Item -ItemType Directory -Path $fixture | Out-Null
$checks = [Collections.Generic.List[string]]::new()
function Require([bool]$Condition, [string]$Name) { if (!$Condition) { throw ('Release fixture failed: ' + $Name) }; $checks.Add($Name) }
function MustReject([scriptblock]$Operation, [string]$Name) { $failed = $false; try { & $Operation | Out-Null } catch { $failed = $true }; Require $failed $Name }
$source = Join-Path $fixture 'source'; New-Item -ItemType Directory -Path $source | Out-Null
Set-Content -LiteralPath (Join-Path $source 'README.md') -Value 'Generated public fixture' -Encoding utf8NoBOM
Write-ReleaseManifest $source 'source' '0.0.0'; $manifest = Test-ReleaseManifest $source
Require ($manifest.files.Count -eq 1 -and $manifest.files[0].path -eq 'README.md') 'manifest uses relative exact file set'
$zip1 = Join-Path $fixture 'one.zip'; $zip2 = Join-Path $fixture 'two.zip'
$one = New-ReleaseArchive $source $zip1
[IO.File]::SetLastWriteTimeUtc((Join-Path $source 'README.md'), [DateTime]::UtcNow.AddDays(-100))
$two = New-ReleaseArchive $source $zip2
Require ($one -eq $two) 'archive ignores source timestamps and has stable ordering'
($one + '  one.zip') | Set-Content -LiteralPath ($zip1 + '.sha256') -Encoding ascii
$null = & "$PSScriptRoot/Test-Release.ps1" -Directory $source -Archive $zip1 -Source
$checks.Add('ZIP entries and content match manifest')
Add-Content -LiteralPath (Join-Path $source 'README.md') -Value 'changed'
MustReject { Test-ReleaseManifest $source } 'changed file rejected'
MustReject { & "$PSScriptRoot/Test-Release.ps1" -Directory $source -Archive $zip1 -Source } 'changed folder cannot validate old ZIP'
Write-ReleaseManifest $source 'source' '0.0.0'
Set-Content -LiteralPath (Join-Path $source 'extra.md') -Value 'extra'
MustReject { Test-ReleaseManifest $source } 'unexpected file rejected'
Set-Content -LiteralPath (Join-Path $source 'HANDOFF.txt') -Value 'generated private fixture'
MustReject { Assert-PublicReleaseContent $source -Source } 'internal handoff rejected'
$pathSource = Join-Path $fixture 'path-fixture'; New-Item -ItemType Directory -Path $pathSource | Out-Null
Set-Content -LiteralPath (Join-Path $pathSource 'README.md') -Value $project
MustReject { Assert-PublicReleaseContent $pathSource -Source } 'local workspace path rejected without printing value'
$secretSource = Join-Path $fixture 'secret-fixture'; New-Item -ItemType Directory -Path $secretSource | Out-Null
Set-Content -LiteralPath (Join-Path $secretSource 'README.md') -Value ('ghp_' + ('a' * 36))
MustReject { Assert-PublicReleaseContent $secretSource -Source } 'credential-like fixture rejected without printing value'
$settingsSource = Join-Path $fixture 'settings-fixture'; New-Item -ItemType Directory -Path $settingsSource | Out-Null
Set-Content -LiteralPath (Join-Path $settingsSource 'settings.json') -Value '{"keepDomains":["generated.invalid"]}'
MustReject { Assert-PublicReleaseContent $settingsSource } 'unapproved settings JSON rejected in binary package'
MustReject { Assert-ReleasePath $project $artifacts } 'output cannot escape artifacts root'
$existing = Join-Path $fixture 'existing'; New-Item -ItemType Directory -Path $existing | Out-Null
Set-Content -LiteralPath (Join-Path $existing 'original.txt') -Value 'preserve'
MustReject { Publish-ReleaseDirectory (Join-Path $fixture 'missing-stage') $existing $fixture } 'failed publication reports failure'
Require (Test-Path -LiteralPath (Join-Path $existing 'original.txt')) 'failed publication restores previous directory'
$replacement = Join-Path $fixture 'new-stage'; New-Item -ItemType Directory -Path $replacement | Out-Null
Set-Content -LiteralPath (Join-Path $replacement 'replacement.txt') -Value 'new'
$prior = Publish-ReleaseDirectory $replacement $existing $fixture
Require ((Test-Path -LiteralPath (Join-Path $existing 'replacement.txt')) -and (Test-Path -LiteralPath (Join-Path $prior 'existing/original.txt'))) 'successful publication retains previous directory'
$fresh = Join-Path $fixture 'fresh'; $freshArchive = Join-Path $fixture 'fresh.zip'
Assert-NewReleaseOutput $fresh $freshArchive
$checks.Add('new version accepts entirely fresh output paths')
Set-Content -LiteralPath ($freshArchive + '.sha256') -Value 'historical checksum'
MustReject { Assert-NewReleaseOutput $fresh $freshArchive } 'new version refuses orphaned checksum without overwriting it'
$newStage = Join-Path $fixture 'create-new-stage'; New-Item -ItemType Directory -Path $newStage | Out-Null
Set-Content -LiteralPath (Join-Path $newStage 'new.txt') -Value 'new'
MustReject { Publish-ReleaseDirectory $newStage $existing $fixture -CreateNew } 'new version refuses an existing destination'
Require ((Test-Path -LiteralPath (Join-Path $existing 'replacement.txt')) -and (Test-Path -LiteralPath (Join-Path $newStage 'new.txt'))) 'refused new version leaves existing release and stage intact'
$null = Publish-ReleaseDirectory $newStage $fresh $fixture -CreateNew
Require (Test-Path -LiteralPath (Join-Path $fresh 'new.txt')) 'new version publishes a fresh directory'
Assert-ReleaseDirectoryUnused $fresh
$checks.Add('release without binaries needs no native resource query')
if ($IsWindows) {
    $heldDirectory = Join-Path $fixture 'held-binary'; New-Item -ItemType Directory -Path $heldDirectory | Out-Null
    $heldPath = Join-Path $heldDirectory 'generated.dll'
    Set-Content -LiteralPath $heldPath -Value 'generated resource; not a real assembly'
    Assert-ReleaseDirectoryUnused $heldDirectory
    $checks.Add('native resource query accepts an unused generated resource')
    $lease = [IO.File]::Open($heldPath, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    try { MustReject { Assert-ReleaseDirectoryUnused $heldDirectory } 'native resource query holds an in-use generated resource' }
    finally { $lease.Dispose() }
    Assert-ReleaseDirectoryUnused $heldDirectory
    $checks.Add('native resource query accepts the released generated resource')
    Require ([bool][PcDashboard.ReleaseResourceUse]::Check([string[]]@([Environment]::ProcessPath))) 'native resource query detects its own running executable without stopping it'
}
# No removal needed: the generated fixture stays under ignored artifacts for diagnosis.
[pscustomobject]@{ Passed = $checks.Count; Failed = 0; Checks = $checks }
