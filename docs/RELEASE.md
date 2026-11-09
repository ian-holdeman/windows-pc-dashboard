# Build and release

Use Windows x64, PowerShell 7.4 or later and the SDK in `global.json`. Run commands from the source root. The public source export is a deliberately small allowlist, not a copy of the development workspace.

```powershell
./scripts/Build.ps1 -Test
./scripts/Test-ReleaseTooling.ps1
./scripts/Package.ps1
./scripts/Test-Release.ps1 -Directory artifacts/PC-Dashboard-win-x64 -Archive artifacts/PC-Dashboard-win-x64.zip
./scripts/Prepare-SourceRelease.ps1
./scripts/Test-Release.ps1 -Directory artifacts/PC-Dashboard-source -Archive artifacts/PC-Dashboard-source.zip -Source
```

`Package.ps1` publishes app and tray components into a fresh stage and validates required files, public content and hashes before replacing the normal artifact directory. Prior directories/ZIPs remain in `artifacts/prior-releases`; failed stages are kept for diagnosis. Windows resource-use checks block replacement when existing binaries are in use or their state is unknown. The script never stops or restarts an app. Quit the packaged app and tray host, and keep them closed during replacement.

To prepare v0.6.1 while an older copy remains open, use a fresh versioned destination:

```powershell
./scripts/Package.ps1 -VersionedOutput
./scripts/Test-Release.ps1 -Directory artifacts/PC-Dashboard-0.6.1-win-x64 -Archive artifacts/PC-Dashboard-0.6.1-win-x64.zip
```

The name follows the app project version. Versioned output refuses an existing folder, ZIP or checksum instead of replacing it. It leaves older packages intact; quit an older running copy before launching the new version with the same normal profile. `-FrameworkDependent` explicitly omits the bundled runtime; `-SkipArchive` updates only the package directory. A previous ZIP then remains historical until packaging with an archive completes.

Each folder includes `release-manifest.json`: relative paths, sizes, SHA-256 hashes, version and artifact kind. The adjacent ZIP `.sha256` identifies the whole archive. `Test-Release.ps1` verifies the complete file set, every hash and ZIP contents. Sorted entries and fixed ZIP timestamps make archive generation repeatable for identical bytes with the same tooling; this is not a claim that different SDK/runtime versions produce identical binaries. Checksums detect corruption; they do not establish a publisher's identity or replace signing.

## Source and privacy

The export contains source, fixtures, provider tools, configs/lockfiles, the original icon, selected build/verification scripts, public documentation and dependency notices. It excludes local SDK/caches, build output, settings/databases, internal handoffs, host inventories/audits, fixture results, performance logs and screenshots. Internal records remain in the developer workspace. Export does not initialize Git, select a repository, upload files or choose a project license.

The explicit allowlist and content checks reject common credential-like material and current local paths. This is a useful automated gate, not a universal secret detector. Review the exported file list and diff before publication; adding a file to Git or `.gitignore` is not equivalent to approving it for release. Publish the prepared source tree, not the entire private workspace. If a license is later supplied by the owner, reviewed root LICENSE/NOTICE files are included automatically.

## Acceptance outside headless CI

GitHub's Windows workflow runs builds, isolated console/provider fixtures and package/source checks. It uploads only the two reviewed archives and their checksums as CI artifacts; it never creates a GitHub release. Its first hosted run remains to be observed after repository setup.

Before an end-user release, run these on an interactive Windows desktop with an isolated profile:

```powershell
./scripts/Verify-PortableUi.ps1
./scripts/Verify-Settings.ps1 -PackageDirectory artifacts/PC-Dashboard-win-x64
./scripts/Verify-PackagedLifecycle.ps1
```

Review actual light/dark rendering, compact layout, keyboard access, durable Save/cold-start and window/tray/window behavior. Keep raw reports local; record only aggregate results and exact assembly hashes in a separately reviewed public release note. No real cleanup, bin emptying, host startup change, installed-app update/removal or personal browser-data access is needed to validate the fixtures. Real browser/installer acceptance requires a suitable disposable profile or VM and remains distinct from mocked/native fixture results.

For progress and results, verify that known totals show reviewed targets processed, including targets held or skipped; the percentage never implies successful deletions or time remaining. Unknown-total scans remain indeterminate. Expand each outcome group and compact history entry to check that all paths, failures and per-target details remain available.

The optional `scripts/Verify-BrowserCookies.ps1 -Browser Chrome` (or `Edge`) uses the included `tools/PcDashboard.BrowserPrivacyAcceptance` harness to create disposable browser data. Run it only after reading the script/tool scope on an appropriate interactive Windows test machine with that browser installed. An unsupported generated schema remains held; this is not permission to relax production schema checks. This opt-in browser acceptance is separate from CI and never targets the user's existing browser profiles. Its raw report remains local.

Repository destination/visibility, original-project license, signing and publication require owner decisions. A clean export and a passing build prepare those decisions; they do not make them automatically.
