param([Parameter(Mandatory)][string]$Directory, [string]$Archive = '', [switch]$Source)
. "$PSScriptRoot/Release.Common.ps1"
$directoryPath = [IO.Path]::GetFullPath($Directory)
Assert-PublicReleaseContent $directoryPath -Source:$Source
$manifest = Test-ReleaseManifest $directoryPath
if ($Source -and $manifest.kind -ne 'source') { throw 'Expected a source manifest.' }
if (!$Source) {
    if ($manifest.kind -notin @('windows-x64-self-contained','windows-x64-framework-dependent')) { throw 'Expected a Windows package manifest.' }
    foreach ($required in @('PC Dashboard.exe','PcDashboard.TrayHost.exe','dotnet-LICENSE.txt','dotnet-ThirdPartyNotices.txt','docs/licenses/YamlDotNet.LICENSE.txt')) {
        if (!(Test-Path -LiteralPath (Join-Path $directoryPath $required) -PathType Leaf)) { throw ('Required distribution file missing: ' + $required) }
    }
    if ($manifest.kind -eq 'windows-x64-self-contained') {
        foreach ($runtime in @('coreclr.dll','hostfxr.dll','System.Private.CoreLib.dll','PresentationFramework.dll','System.Windows.Forms.dll')) {
            if (!(Test-Path -LiteralPath (Join-Path $directoryPath $runtime) -PathType Leaf)) { throw ('Self-contained runtime file missing: ' + $runtime) }
        }
    }
}
if ($Archive) {
    $archivePath = [IO.Path]::GetFullPath($Archive)
    $checksum = Get-Content -LiteralPath ($archivePath + '.sha256') -Raw
    if ($checksum.Trim() -ne ((Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash.ToLowerInvariant() + '  ' + [IO.Path]::GetFileName($archivePath))) { throw 'ZIP checksum differs.' }
    $zip = [IO.Compression.ZipFile]::OpenRead($archivePath)
    try {
        $expected = @(Get-ReleaseFiles $directoryPath); $actual = @($zip.Entries.FullName)
        if ($actual.Count -ne $expected.Count -or @($actual | Sort-Object -Unique).Count -ne $actual.Count -or @(Compare-Object $expected $actual).Count) { throw 'ZIP entries differ from the verified package.' }
        foreach ($entry in $zip.Entries) {
            $stream = $entry.Open()
            try { $zipHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) } finally { $stream.Dispose() }
            if ($zipHash -ne (Get-FileHash -LiteralPath (Join-Path $directoryPath $entry.FullName) -Algorithm SHA256).Hash) { throw ('ZIP file differs: ' + $entry.FullName) }
        }
    } finally { $zip.Dispose() }
}
[pscustomobject]@{ Valid = $true; Kind = $manifest.kind; Version = $manifest.version; Files = $manifest.files.Count; ArchiveChecked = [bool]$Archive }
