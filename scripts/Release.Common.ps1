#requires -Version 7.4
# Shared by local source export, packaging and CI. No publishing or host maintenance.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Assert-ReleasePath {
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][string]$Root)
    $full = [IO.Path]::GetFullPath($Path)
    $base = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($Root))
    if (!$full.StartsWith($base + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw 'Release target must be a child of its intended root.' }
    for ($parent = $full; $parent; $parent = [IO.Path]::GetDirectoryName($parent)) {
        if (Test-Path -LiteralPath $parent) {
            if (([uint32][IO.File]::GetAttributes($parent) -band 0x441400) -ne 0) { throw 'Release paths cannot contain links or cloud placeholders.' }
        }
    }
    return $full
}

function Get-ReleaseFiles {
    param([Parameter(Mandatory)][string]$Root)
    $rootPath = [IO.Path]::GetFullPath($Root)
    $pending = [Collections.Generic.Stack[string]]::new(); $pending.Push($rootPath)
    $files = [Collections.Generic.List[string]]::new()
    while ($pending.Count) {
        $directory = $pending.Pop()
        foreach ($item in Get-ChildItem -LiteralPath $directory -Force) {
            if (([uint32]$item.Attributes -band 0x441400) -ne 0) { throw 'Release tree contains a link or cloud placeholder.' }
            if ($item.PSIsContainer) { $pending.Push($item.FullName) }
            else { $files.Add([IO.Path]::GetRelativePath($rootPath, $item.FullName).Replace('\', '/')) }
        }
    }
    $array = $files.ToArray(); [Array]::Sort($array, [StringComparer]::Ordinal); return $array
}

function Assert-PublicReleaseContent {
    param([Parameter(Mandatory)][string]$Root, [switch]$Source)
    $failures = [Collections.Generic.List[string]]::new()
    foreach ($relative in Get-ReleaseFiles $Root) {
        $leaf = [IO.Path]::GetFileName($relative)
        if ($relative -match '(^|/)(\.git|\.tools|bin|obj|artifacts|local-data|internal)(/|$)' -or
            $leaf -match '(?i)^(HANDOFF\.txt|\.env(?:\..*)?)$|\.(pfx|p12|key|pdb|sqlite\d*|db|log)(-|$|\.)' -or
            $relative -match '(?i)^docs/.*\.(json|png|jpg|txt)$' -and $relative -notmatch '^docs/licenses/') {
            $failures.Add($relative + ': private/generated file'); continue
        }
        $file = Join-Path $Root $relative
        if ($relative.EndsWith('.json', [StringComparison]::OrdinalIgnoreCase)) {
            $allowedJson = $leaf -eq 'release-manifest.json' -or $(if ($Source) { $relative -eq 'global.json' -or $leaf -eq 'packages.lock.json' } else { $leaf.EndsWith('.deps.json') -or $leaf.EndsWith('.runtimeconfig.json') })
            if (!$allowedJson) { $failures.Add($relative + ': unapproved JSON data'); continue }
        }
        $projectAssembly = $leaf -in @('PC Dashboard.dll','PcDashboard.Core.dll','PcDashboard.Infrastructure.dll','PcDashboard.TrayHost.dll')
        if ($projectAssembly) {
            $bytes = [IO.File]::ReadAllBytes($file)
            $body = [Text.Encoding]::UTF8.GetString($bytes) + [Text.Encoding]::Unicode.GetString($bytes)
        } else {
            if ([IO.Path]::GetExtension($file) -notin @('.cs','.csproj','.props','.xaml','.manifest','.ps1','.json','.yml','.md','.txt','.Config') -and $leaf -notin @('.gitignore','.gitattributes')) { continue }
            $body = [IO.File]::ReadAllText($file)
        }
        if ($relative -eq 'src/PcDashboard.Infrastructure/StorageScanner.cs' -and $body -match '\bretainedDownloads\b') { $failures.Add($relative + ': per-user retained-download defaults must remain local') }
        # Report names only, never matched values. Heuristic screening complements the explicit export allowlist.
        if ($body -match '-----BEGIN (?:RSA |EC |OPENSSH )?PRIVATE KEY-----|\bgh[pousr]_[A-Za-z0-9]{30,}\b|\bgithub_pat_[A-Za-z0-9_]{30,}\b|\bAKIA[A-Z0-9]{16}\b') { $failures.Add($relative + ': credential-like text') }
        foreach ($privatePath in @([Environment]::GetFolderPath('UserProfile'), [IO.Path]::GetFullPath((Split-Path $PSScriptRoot -Parent)))) {
            if ($privatePath.Length -gt 5 -and ($body.Contains($privatePath, [StringComparison]::OrdinalIgnoreCase) -or $body.Contains($privatePath.Replace('\','\\'), [StringComparison]::OrdinalIgnoreCase) -or $body.Contains($privatePath.Replace('\','/'), [StringComparison]::OrdinalIgnoreCase))) { $failures.Add($relative + ': local path') }
        }
        if ($Source -and $relative.EndsWith('.csproj') -and $body -match '<(?:Reference|Content|None)[^>]+(?:Include|Update)="[A-Za-z]:') { $failures.Add($relative + ': absolute build input') }
    }
    if ($failures.Count) { throw ('Public-content review failed: ' + ($failures -join '; ')) }
}

function Write-ReleaseManifest {
    param([Parameter(Mandatory)][string]$Root, [Parameter(Mandatory)][string]$Kind, [Parameter(Mandatory)][string]$Version)
    $entries = @(foreach ($relative in Get-ReleaseFiles $Root) {
        if ($relative -eq 'release-manifest.json') { continue }
        $file = Join-Path $Root $relative
        [ordered]@{ path = $relative; bytes = (Get-Item -LiteralPath $file).Length; sha256 = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant() }
    })
    [ordered]@{ format = 1; kind = $Kind; version = $Version; files = $entries } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $Root 'release-manifest.json') -Encoding utf8NoBOM
}

function Test-ReleaseManifest {
    param([Parameter(Mandatory)][string]$Root)
    $manifest = Get-Content -LiteralPath (Join-Path $Root 'release-manifest.json') -Raw | ConvertFrom-Json
    if ($manifest.format -ne 1 -or $manifest.files.Count -eq 0) { throw 'Invalid release manifest.' }
    $actual = @(Get-ReleaseFiles $Root | Where-Object { $_ -ne 'release-manifest.json' })
    $expected = @($manifest.files.path)
    if (@(Compare-Object $actual $expected).Count) { throw 'Release contains missing or unlisted files.' }
    foreach ($entry in $manifest.files) {
        $file = Assert-ReleasePath (Join-Path $Root $entry.path) $Root
        if ((Get-Item -LiteralPath $file).Length -ne $entry.bytes -or (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $entry.sha256) { throw ('Release checksum differs: ' + $entry.path) }
    }
    return $manifest
}

function New-ReleaseArchive {
    param([Parameter(Mandatory)][string]$Root, [Parameter(Mandatory)][string]$Archive)
    $stream = [IO.File]::Open($Archive, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
    try {
        $zip = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create, $true)
        try {
            foreach ($relative in Get-ReleaseFiles $Root) {
                $entry = $zip.CreateEntry($relative, [IO.Compression.CompressionLevel]::Optimal)
                $entry.LastWriteTime = [DateTimeOffset]::new(2000,1,1,0,0,0,[TimeSpan]::Zero); $entry.ExternalAttributes = 0
                $inputFile = [IO.File]::OpenRead((Join-Path $Root $relative)); $outputFile = $entry.Open()
                try { $inputFile.CopyTo($outputFile) } finally { $outputFile.Dispose(); $inputFile.Dispose() }
            }
        } finally { $zip.Dispose() }
    } finally { $stream.Dispose() }
    $hash = (Get-FileHash -LiteralPath $Archive -Algorithm SHA256).Hash.ToLowerInvariant()
    return $hash
}

function Assert-NewReleaseOutput {
    param([Parameter(Mandatory)][string]$Directory, [Parameter(Mandatory)][string]$Archive)
    foreach ($path in @($Directory, $Archive, ($Archive + '.sha256'))) {
        if (Test-Path -LiteralPath $path) { throw 'Versioned output already exists. Keep it intact; choose a new version or review and move the old output manually.' }
    }
}

function Assert-ReleaseDirectoryUnused {
    param([Parameter(Mandatory)][string]$Directory)
    if (!(Test-Path -LiteralPath $Directory)) { return }
    if (!(Test-Path -LiteralPath $Directory -PathType Container)) { throw 'The package destination is not a directory.' }
    $resources = @(Get-ReleaseFiles $Directory | Where-Object { [IO.Path]::GetExtension($_) -in @('.exe', '.dll') } | ForEach-Object { Join-Path $Directory $_ })
    if (!$resources.Count) { return }
    if (!$IsWindows -or $resources.Count -gt 512) { throw 'Package-use coverage is unavailable. Use a fresh -VersionedOutput directory.' }
    if (!('PcDashboard.ReleaseResourceUse' -as [type])) {
        # Read-only Restart Manager query. Deliberately no shutdown/restart entry points.
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
namespace PcDashboard {
    public static class ReleaseResourceUse {
        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern int RmStartSession(out uint session, uint flags, StringBuilder key);
        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern int RmRegisterResources(uint session, uint count, string[] files, uint appCount, IntPtr apps, uint serviceCount, IntPtr services);
        [DllImport("rstrtmgr.dll")]
        private static extern int RmGetList(uint session, out uint required, ref uint count, IntPtr processes, out uint reasons);
        [DllImport("rstrtmgr.dll")]
        private static extern int RmEndSession(uint session);
        public static string Check(string[] files) {
            uint session;
            int start = RmStartSession(out session, 0, new StringBuilder(33));
            if (start != 0) return "Windows resource-use query could not start (error " + start + ").";
            try {
                int register = RmRegisterResources(session, (uint)files.Length, files, 0, IntPtr.Zero, 0, IntPtr.Zero);
                if (register != 0) return "Windows resource-use registration failed (error " + register + ").";
                uint required, count = 0, reasons;
                int status = RmGetList(session, out required, ref count, IntPtr.Zero, out reasons);
                if (status == 0 && required == 0 && count == 0 && reasons == 0) return null;
                if (required != 0 || count != 0 || status == 234) return "Windows reports package resources in use.";
                return "Windows resource-use coverage is unresolved (error " + status + ", reasons " + reasons + ").";
            } finally { RmEndSession(session); }
        }
    }
}
'@
    }
    $resourceState = [PcDashboard.ReleaseResourceUse]::Check([string[]]$resources)
    if ($resourceState) {
        throw ($resourceState + ' Quit that app and tray host, or use -VersionedOutput to leave them undisturbed.')
    }
}

function Publish-ReleaseDirectory {
    param([Parameter(Mandatory)][string]$Stage, [Parameter(Mandatory)][string]$Destination, [Parameter(Mandatory)][string]$ArtifactsRoot, [switch]$CreateNew)
    $stagePath = Assert-ReleasePath $Stage $ArtifactsRoot; $targetPath = Assert-ReleasePath $Destination $ArtifactsRoot
    $prior = $null
    if (Test-Path -LiteralPath $targetPath) {
        if ($CreateNew) { throw 'The new release destination already exists; it was left intact.' }
        $prior = Assert-ReleasePath (Join-Path $ArtifactsRoot ('prior-releases/' + [Guid]::NewGuid().ToString('N'))) $ArtifactsRoot
        New-Item -ItemType Directory -Path $prior | Out-Null
        [IO.Directory]::Move($targetPath, (Join-Path $prior ([IO.Path]::GetFileName($targetPath))))
    }
    # Directory.Move refuses a destination appearing concurrently; it never nests/merges stages.
    try { [IO.Directory]::Move($stagePath, $targetPath) }
    catch {
        if ($prior -and !(Test-Path -LiteralPath $targetPath)) { [IO.Directory]::Move((Join-Path $prior ([IO.Path]::GetFileName($targetPath))), $targetPath) }
        throw
    }
    return $prior
}
