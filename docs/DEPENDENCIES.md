# Dependencies and update policy

| Component | Role | Distribution |
| --- | --- | --- |
| .NET SDK selected by `global.json` | Build tool | Install from Microsoft; not part of the app ZIP |
| .NET 10 runtime, WPF and Windows Forms | Self-contained app and tray host | Published Microsoft runtime assemblies; accompanying Microsoft license and third-party notices are included |
| YamlDotNet 18.1.0 | Bounded typed WinGet manifest parsing | Exact NuGet reference `[18.1.0]`; MIT notice in [licenses/YamlDotNet.LICENSE.txt](licenses/YamlDotNet.LICENSE.txt) |
| Windows APIs and `winsqlite3.dll` | Metrics, local storage, reviewed Windows actions | Supplied and serviced by Windows; no system DLL is copied into the release |
| Existing WinGet / App Installer | Optional package inventory and metadata | Not installed or redistributed by the dashboard |
| Existing NVIDIA NVML | Optional GPU evidence | Loaded from supported installed-driver paths; no driver/NVML redistribution |

NuGet.org is the only configured feed. Dependency lockfiles record resolved versions and content hashes; builds and packaging use locked restore. Changes require deliberate review: keep versions exact, review upstream changes/advisories, regenerate affected locks, then run fixtures and exact-package acceptance. Use `dotnet restore PcDashboard.slnx --use-lock-file -p:RuntimeIdentifiers=win-x64 --configfile NuGet.Config` only when intentionally updating locks. Self-contained runtime fixes require a rebuilt package; they are not acquired merely by updating system .NET. Do not ship local package caches or SDK files.

GitHub workflow actions are pinned to full commits and Dependabot can propose reviewed updates for actions/NuGet. The workflow has read-only repository permission, does not persist checkout credentials and does not create a release or publish to a repository. Do not use `pull_request_target` to execute untrusted pull-request code, add maintenance credentials, or automatically merge dependency changes.

Current action provenance: [checkout v7.0.1](https://github.com/actions/checkout/releases/tag/v7.0.1), [setup-dotnet v6.1.0](https://github.com/actions/setup-dotnet/releases/tag/v6.1.0), [upload-artifact v7.0.2](https://github.com/actions/upload-artifact/releases/tag/v7.0.2). YamlDotNet's reviewed source is [commit 748334a8fa7c227740018b284b71ad95cc6b7fc7](https://github.com/aaubry/YamlDotNet/tree/748334a8fa7c227740018b284b71ad95cc6b7fc7). Platform references: [.NET](https://github.com/dotnet/core/tree/main/release-notes/10.0), [WPF license](https://github.com/dotnet/wpf/blob/main/LICENSE.TXT), [SQLite copyright](https://sqlite.org/copyright.html) and [NVML](https://docs.nvidia.com/deploy/nvml-api/latest/index.html).

No distribution license for the original PC Dashboard code has been selected. These dependency notices do not assign one. The build is unsigned; signing and public release are separate owner decisions.
