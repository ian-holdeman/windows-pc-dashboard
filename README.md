# PC Dashboard

A native Windows desktop utility for understanding PC activity and reviewing maintenance. Built with .NET 10 and WPF; no browser runtime, account, cloud backend or automatic uploads.

- **Overview:** actionable findings and honest gaps in observation coverage.
- **Activity:** CPU, memory usage, GPU, disk and network charts; process investigation and reviewed startup controls.
- **Updates:** WinGet availability, version holds/skips, supported installer reviews and official manual routes for other apps.
- **Storage & Apps:** compact cleanup checklists, cache and temporary-file analysis, custom rules, selective cookie controls, separate Recycle Bin review and supported application removal.

Light/dark/system themes, local history and optional lightweight tray monitoring are included. Cleanup and app changes require explicit review. Unsupported cases stay visible; the dashboard never runs upgrade-all, wipes free space or automatically restarts Windows. See [scope and safety](docs/SAFETY.md).

Action progress counts reviewed targets processed; it is not a success rate or time estimate. Scans without a known total stay indeterminate. Results group completed, skipped and blocked targets into compact expandable sections while retaining every path and detail.

## Run

Extract the complete portable ZIP (`PC-Dashboard-win-x64.zip`, or a versioned equivalent) and run **PC Dashboard.exe**. The default Windows x64 package includes its .NET runtime. It does not install a service, register startup or require administrator access to open. Some actions may require Windows approval; unavailable evidence remains labeled.

Settings and history use `%LOCALAPPDATA%\PcDashboard`. Closing the window exits unless tray monitoring was explicitly enabled; **Quit** always stops it. `--data-dir` selects a separate profile for testing. The build is currently unsigned.

Use a Windows version supported by the selected [.NET runtime](https://learn.microsoft.com/en-us/dotnet/core/install/windows). A successful launch on an older Windows edition does not establish Microsoft support or update entitlement.

## Build and verify

Requirements: Windows x64, PowerShell 7.4 or later and the .NET SDK selected by `global.json`. A project-local `.tools/dotnet/dotnet.exe` takes precedence over an installed SDK. Restore uses NuGet.org, checked-in dependency locks and process-local caches; scripts do not change persistent PATH or system .NET installation.

```powershell
./scripts/Build.ps1 -Test
./scripts/Run.ps1
./scripts/Package.ps1
./scripts/Test-Release.ps1 -Directory artifacts/PC-Dashboard-win-x64 -Archive artifacts/PC-Dashboard-win-x64.zip
```

Console/provider fixtures use generated files and fake maintenance backends. Windows CI builds, tests and packages; rendered UI, tray lifecycle and browser-native acceptance remain separate checks. [Release instructions](docs/RELEASE.md) cover those checks, clean source export, manifests and checksums.

## Source and dependencies

`src/` contains the WPF app, tray host, policies and Windows adapters; `tests/` contains the fixture harness; `tools/` contains provider probes. YamlDotNet is the only third-party NuGet dependency. Windows supplies SQLite; NVIDIA telemetry uses an existing supported driver. [Dependency policy and notices](docs/DEPENDENCIES.md) describe exact versions and redistribution.

This project currently has no distribution license. Third-party notices apply to their respective dependencies.
