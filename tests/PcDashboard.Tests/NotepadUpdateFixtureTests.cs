using System.Text.Json;
using PcDashboard.Core;
using PcDashboard.Infrastructure;

public static class NotepadUpdateFixtureTests
{
    public static async Task<List<(string Name, bool Passed, string Detail)>> RunAsync()
    {
        var results = new List<(string Name, bool Passed, string Detail)>();
        async Task Test(string name, Func<Task> test)
        {
            try { await test(); results.Add(("Notepad++ update " + name, true, "Synthetic identity/metadata and fake installer only; no host installation.")); }
            catch (Exception e) { results.Add(("Notepad++ update " + name, false, e.Message)); }
        }
        void Assert(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        void Reject(Action action) { try { action(); } catch (InvalidOperationException) { return; } throw new InvalidOperationException("Unsupported evidence was accepted."); }
        var (identity, metadata, payload) = Fixture("x86");
        var candidate = new UpdateCandidate(metadata.Id, identity.App.Name, identity.App.Version, metadata.Version, "WinGet / winget", "Unknown", DateTimeOffset.UnixEpoch, false);

        await Test("exact x86 and x64 products retain fixed no-close commands", () =>
        {
            foreach (string architecture in new[] { "x86", "x64" })
            {
                var (installed, selected, signed) = Fixture(architecture);
                NotepadPlusPlusUpdateEvidence.ValidateSignedPayload(signed, selected, installed);
                var start = NotepadPlusPlusUpdateEvidence.CreateStartInfo(Path.Combine(Path.GetTempPath(), "fixture-only-setup.exe"), selected, installed);
                Assert(start.UseShellExecute && start.Arguments == "/S /D=" + installed.InstallDirectory && start.ArgumentList.Count == 0,
                    "NSIS requires exactly /S and final unquoted /D; no app-closure, relaunch, updater-setting or CRC override is allowed.");
            }
            return Task.CompletedTask;
        });
        await Test("future releases and mutable URL/hash remain held", () =>
        {
            foreach (var changed in new[] { metadata with { Version = "8.9.10" }, metadata with { InstallerSha256 = new string('F', 64) },
                metadata with { InstallerUrl = metadata.InstallerUrl + "?mirror=1" }, metadata with { Id = "Other.Nsis" }, metadata with { InstallerType = "exe" } })
                Reject(() => NotepadPlusPlusUpdateEvidence.ValidateMetadata(changed));
            return Task.CompletedTask;
        });
        await Test("scope identity dependencies switches and uninstall migrations remain held", () =>
        {
            foreach (var changed in new[] { metadata.Manifest! with { Architecture = "arm64" }, metadata.Manifest! with { Scope = "user" },
                metadata.Manifest! with { TargetProductCode = "Other" }, metadata.Manifest! with { TargetVersion = "9.0.0" },
                metadata.Manifest! with { UpgradeBehavior = "uninstallPrevious" }, metadata.Manifest! with { AdditionalArguments = "/closeRunningNpp" },
                metadata.Manifest! with { DependencyProof = "Already installed: Vendor.Dependency=1.0" }, metadata.Manifest! with { TargetPublisher = "Other" } })
                Reject(() => NotepadPlusPlusUpdateEvidence.ValidateMetadata(metadata with { Manifest = changed }));
            Reject(() => NotepadPlusPlusUpdateEvidence.ValidateMetadata(metadata with { Manifest = null }));
            Reject(() => NotepadPlusPlusUpdateEvidence.ValidateMetadata(metadata with { HasDependencies = true }));
            return Task.CompletedTask;
        });
        await Test("metadata selection preserves a proven installed NSIS framework", () =>
        {
            Assert(NotepadPlusPlusUpdateEvidence.PreferredInstallerType(candidate, [identity]) == "nullsoft", "WinGet's default WiX variant was not constrained for installed NSIS.");
            foreach (var identities in new IReadOnlyList<InstalledMsiIdentity>[] { [], [identity, identity], [identity with { App = identity.App with { Version = "8.9.7" } }] })
                Assert(NotepadPlusPlusUpdateEvidence.PreferredInstallerType(candidate, identities) == null, "Missing/ambiguous/stale installed evidence selected a framework.");
            Assert(NotepadPlusPlusUpdateEvidence.PreferredInstallerType(candidate with { Id = "Other.App" }, [identity]) == null
                && NotepadPlusPlusUpdateEvidence.PreferredInstallerType(candidate with { Source = "WinGet / other" }, [identity]) == null, "Other package/source selected a vendor framework.");
            Reject(() => NotepadPlusPlusUpdateEvidence.PreferredInstallerType(candidate, [identity with { ExecutableEvidence = JsonSerializer.Serialize(JsonSerializer.Deserialize<NotepadPlusPlusUpdateEvidence.Executables>(identity.ExecutableEvidence)! with { Main = payload with { ProductName = "Other" } }) }]));
            return Task.CompletedTask;
        });
        await Test("signed payload substitution cannot inherit trust", () =>
        {
            foreach (var changed in new[] { payload with { SignerSubject = "CN=Another Vendor" }, payload with { Sha256 = new string('F', 64) },
                payload with { ProductName = "Another product" }, payload with { FileVersion = "8.9.8.0" }, payload with { Architecture = "arm64" } })
                Reject(() => NotepadPlusPlusUpdateEvidence.ValidateSignedPayload(changed, metadata, identity));
            return Task.CompletedTask;
        });
        await Test("registry view custom paths and executable versions bind the existing installation", () =>
        {
            foreach (var changed in new[] { identity with { App = identity.App with { Id = "CurrentUser/Registry32/Notepad++" } },
                identity with { App = identity.App with { Id = "LocalMachine/Registry64/Notepad++" } }, identity with { Scope = "user" },
                identity with { InstallDirectory = Path.Combine(Path.GetTempPath(), "Notepad++") }, identity with { App = identity.App with { Version = "8.9.7" } },
                identity with { App = identity.App with { UninstallCommand = identity.App.UninstallCommand + " /S" } } })
                Reject(() => NotepadPlusPlusUpdateEvidence.ValidateInstalled(changed));
            var signed = JsonSerializer.Deserialize<NotepadPlusPlusUpdateEvidence.Executables>(identity.ExecutableEvidence)!;
            Reject(() => NotepadPlusPlusUpdateEvidence.ValidateInstalled(identity with { ExecutableEvidence = JsonSerializer.Serialize(signed with { Uninstaller = signed.Uninstaller with { SignerSubject = "CN=Other" } }) }));
            return Task.CompletedTask;
        });
        await Test("manifest binding uses exact old registration and same architecture", () =>
        {
            string Document(string version, string hash) => $"PackageIdentifier: Notepad++.Notepad++\nPackageVersion: {version}\nManifestType: installer\nManifestVersion: 1.28.0\nInstallers:\n- Architecture: x86\n  InstallerType: nullsoft\n  Scope: machine\n  ProductCode: Notepad++\n  UpgradeBehavior: install\n  InstallerUrl: {metadata.InstallerUrl}\n  InstallerSha256: {hash}\n";
            var available = WinGetInstallerManifestProvider.Parse(Document(metadata.Version, metadata.InstallerSha256), metadata.Id, metadata.Version);
            var old = WinGetInstallerManifestProvider.Parse(Document(identity.App.Version, new string('A', 64)), metadata.Id, identity.App.Version);
            var bound = WinGetInstallerManifestProvider.Bind(metadata with { Manifest = null }, candidate, available, old, [identity.App], "x86", "machine");
            NotepadPlusPlusUpdateEvidence.ValidateProfile(metadata with { Manifest = bound }, identity);
            Reject(() => WinGetInstallerManifestProvider.Bind(metadata, candidate, available, old, [identity.App], "x64", "machine"));
            return Task.CompletedTask;
        });
        await Test("manager requires closed-app approval and verifies requested version", async () =>
        {
            var backend = new Backend(identity, metadata); using var manager = new WindowsPackageUpdateManager(backend: backend);
            var prepared = await manager.PrepareAsync([candidate], [identity.App], CancellationToken.None);
            var review = prepared.Reviews.Single(); var ready = prepared.Candidates.Single();
            Assert(review.Eligible && review.Consequences.Contains("plugins") && ready.RestartControlled, review.Reason);
            Assert(await manager.RevalidateAsync(ready.Id, CancellationToken.None) == null && backend.Stages == 0, "Unacknowledged update staged.");
            manager.ConfirmApplicationsClosed([ready]);
            var plan = UpdatePolicy.Create([ready], [ready.Id], new());
            var outcome = (await UpdatePolicy.ExecuteAsync(plan, plan.Approve(), manager, CancellationToken.None)).Single();
            Assert(outcome.Outcome == "Verified" && backend.Stages == 1 && backend.Installs == 1 && backend.Payload.Disposed, "Reviewed update did not verify and release payload.");
        });
        await Test("installed identity and manifest changes stop before staging", async () =>
        {
            foreach (bool changeIdentity in new[] { true, false })
            {
                var backend = new Backend(identity, metadata); using var manager = new WindowsPackageUpdateManager(backend: backend);
                var ready = (await manager.PrepareAsync([candidate], [identity.App], CancellationToken.None)).Candidates.Single();
                manager.ConfirmApplicationsClosed([ready]);
                if (changeIdentity) backend.Identity = identity with { ExecutableEvidence = identity.ExecutableEvidence + " " };
                else backend.Metadata = metadata with { InstallerSha256 = new string('F', 64) };
                Assert(await manager.RevalidateAsync(ready.Id, CancellationToken.None) == null && backend.Stages == 0 && backend.Installs == 0, "Changed review staged or executed.");
            }
        });
        await Test("vendor running-instance exit stays unverified without closure", async () =>
        {
            var backend = new Backend(identity, metadata) { ExitCode = 5 }; using var manager = new WindowsPackageUpdateManager(backend: backend);
            var ready = (await manager.PrepareAsync([candidate], [identity.App], CancellationToken.None)).Candidates.Single();
            manager.ConfirmApplicationsClosed([ready]); await manager.RevalidateAsync(ready.Id, CancellationToken.None);
            var outcome = await manager.ExecuteAsync(ready, CancellationToken.None);
            Assert(outcome.Outcome == "In use" && !outcome.Changed && backend.Payload.Disposed, "Running-instance exit was mistaken for successful installation.");
        });
        await Test("non-vendor NSIS and framework migration cannot prepare", async () =>
        {
            var backend = new Backend(identity with { InstallerKind = "msi" }, metadata); using var manager = new WindowsPackageUpdateManager(backend: backend);
            Assert(!(await manager.PrepareAsync([candidate], [identity.App], CancellationToken.None)).Reviews.Single().Eligible, "Framework change was accepted.");
            backend.Identity = identity; backend.Metadata = metadata with { Id = "Other.Nsis" };
            Assert(!(await manager.PrepareAsync([candidate with { Id = "Other.Nsis" }], [identity.App], CancellationToken.None)).Reviews.Single().Eligible, "Generic NSIS was accepted.");
        });
        await Test("no-applicable-installer output has a truthful distinct hold", () =>
        {
            string output = $"Found Notepad++ [{metadata.Id}]\nVersion: {metadata.Version}\nPublisher: Notepad++ Team\nInstaller:\n  No applicable installer found; see logs for more details.\n";
            try { WindowsPackageUpdateBackend.ParseShow(output, candidate); throw new Exception("Missing installer was accepted."); }
            catch (InvalidOperationException e) { Assert(e.Message.Contains("no applicable installer"), "Architecture/scope mismatch was mislabeled as unsupported schema."); }
            Reject(() => WindowsPackageUpdateBackend.ParseShow(output + "  Installer Type: nullsoft\n", candidate));
            return Task.CompletedTask;
        });
        return results;
    }

    private static (InstalledMsiIdentity, PackageInstallerMetadata, SignedExecutableEvidence) Fixture(string architecture)
    {
        string folder = Path.Combine(Environment.GetFolderPath(architecture == "x86" ? Environment.SpecialFolder.ProgramFilesX86 : Environment.SpecialFolder.ProgramFiles), "Notepad++");
        var app = new InstalledApp("LocalMachine/" + (architecture == "x86" ? "Registry32" : "Registry64") + "/Notepad++",
            architecture == "x86" ? "Notepad++ (32-bit x86)" : "Notepad++ (64-bit x64)", "8.9.8", "Notepad++ Team", "fixture", "fixture", "\"" + Path.Combine(folder, "uninstall.exe") + "\"");
        var main = new SignedExecutableEvidence(Path.Combine(folder, "notepad++.exe"), new string('A', 64), "CN=\"NOTEPAD++\"", "NOTEPAD++", "fixture", "Don HO don.h@free.fr", "Notepad++", "8.9.8.0", "8.9.8.0", architecture);
        var uninstall = main with { Path = Path.Combine(folder, "uninstall.exe"), ProductVersion = "8.98", Architecture = "x86" };
        var identity = new InstalledMsiIdentity(app, "Notepad++", "Notepad++", architecture, "machine", main.Path, "", "nullsoft", folder, JsonSerializer.Serialize(new NotepadPlusPlusUpdateEvidence.Executables(main, uninstall)));
        string hash = architecture == "x86" ? "747B73C3C92D63EAAEE8160FE58AE84620D14820169498741A7C40E0651E5300" : "A18CFB33D616C8EECDA0059604D40BDB9D607FBC4EDE857C8BE6E41986464367";
        var proof = new PackageManifestEvidence(architecture, "machine", "Notepad++", app.Name, app.Version, app.Publisher, "Notepad++", "", "8.9.9", "", "install", new string('B', 64), new string('C', 64), "", "No declared dependencies");
        var metadata = new PackageInstallerMetadata(NotepadPlusPlusUpdateEvidence.PackageId, "Notepad++", "8.9.9", app.Publisher, "nullsoft",
            "https://github.com/notepad-plus-plus/notepad-plus-plus/releases/download/v8.9.9/npp.8.9.9.Installer" + (architecture == "x64" ? ".x64" : "") + ".exe", hash, false, proof);
        return (identity, metadata, main with { Path = "fixture-only-setup.exe", Sha256 = hash, FileVersion = "8.9.9.0", ProductVersion = "8.99", Architecture = "x86" });
    }
    private sealed class Payload : IPinnedMsiPayload { public string Path => "fixture-only-no-file.exe"; public bool Disposed; public void Dispose() => Disposed = true; }
    private sealed class Backend(InstalledMsiIdentity identity, PackageInstallerMetadata metadata) : IWindowsPackageUpdateBackend
    {
        public InstalledMsiIdentity Identity = identity;
        public PackageInstallerMetadata Metadata = metadata;
        public int Stages, Installs, ExitCode;
        public Payload Payload = new();
        public Task<bool> IsOfficialSourceAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<PackageInstallerMetadata> ReadMetadataAsync(UpdateCandidate candidate, string? architecture, string? scope, CancellationToken cancellationToken) => Task.FromResult(Metadata);
        public InstalledMsiIdentity? ReadInstalledIdentity(InstalledApp app) => Identity;
        public Task<IPinnedMsiPayload> StageAsync(PackageInstallerMetadata selected, InstalledMsiIdentity installed, CancellationToken cancellationToken) { Stages++; return Task.FromResult<IPinnedMsiPayload>(Payload); }
        public Task<int> InstallAsync(IPinnedMsiPayload payload) { Installs++; return Task.FromResult(ExitCode); }
        public Task<string?> ReadInstalledVersionAsync(InstalledMsiIdentity before, string expectedVersion, CancellationToken cancellationToken) => Task.FromResult<string?>(Metadata.Version);
    }
}
