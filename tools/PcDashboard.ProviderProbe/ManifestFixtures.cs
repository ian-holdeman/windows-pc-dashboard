using PcDashboard.Core;
using PcDashboard.Infrastructure;

internal static class ManifestFixtures
{
    public static int Run()
    {
        int passed = 0;
        void Assert(bool value, string name) { if (!value) throw new InvalidOperationException("Manifest fixture: " + name); passed++; }
        void Reject(Action action, string name)
        {
            try { action(); }
            catch (InvalidOperationException) { passed++; return; }
            throw new InvalidOperationException("Manifest fixture accepted: " + name);
        }
        const string oldCode = "{11111111-1111-1111-1111-111111111111}", newCode = "{22222222-2222-2222-2222-222222222222}", family = "{33333333-3333-3333-3333-333333333333}";
        string hash = new('A', 64);
        string Yaml(string version, string code, string extra = "") => $"""
            PackageIdentifier: Vendor.Example
            PackageVersion: {version}
            InstallerType: wix
            Scope: machine
            Installers:
            - Architecture: x64
              InstallerUrl: https://example.invalid/exact.msi
              InstallerSha256: {hash}
              ProductCode: '{code}'
            ManifestType: installer
            ManifestVersion: 1.9.0
            {extra}
            """;
        var targetYaml = Yaml("2.0.0", newCode);
        WinGetInstallerManifestProvider.ManifestFile Parse(string text) => WinGetInstallerManifestProvider.Parse(text, "Vendor.Example", "2.0.0");
        var target = Parse(targetYaml);
        var prior = WinGetInstallerManifestProvider.Parse(Yaml("1.2.0", oldCode), "Vendor.Example", "1.2.0");
        Assert(target.Sha256.Length == 64 && target.Document.Installers.Single().Architecture == "x64", "typed bounded document");
        Reject(() => Parse(targetYaml.Replace("PackageIdentifier: Vendor.Example", "PackageIdentifier: Vendor.Other")), "wrong package");
        Reject(() => Parse(targetYaml.Replace("PackageVersion: 2.0.0", "PackageVersion: 2.0.1")), "wrong version");
        Reject(() => Parse(targetYaml.Replace("ManifestVersion: 1.9.0", "ManifestVersion: 2.0.0")), "unknown schema family");
        Reject(() => Parse(targetYaml + "\nPackageIdentifier: Vendor.Example"), "duplicate security key");
        Reject(() => Parse(targetYaml + "\nExtra: &payload value\nOther: *payload"), "aliases and anchors");
        Reject(() => Parse(targetYaml + "\nExtra: !!str value"), "explicit YAML tags");
        Reject(() => Parse(targetYaml + "\n---\nOther: document"), "multiple documents");
        Reject(() => Parse(targetYaml + "\nExtra: " + new string('[', 18) + "0" + new string(']', 18)), "deep graph");
        Reject(() => Parse(targetYaml + "\nExtra: " + new string('x', 16385)), "oversized scalar");
        Reject(() => Parse(targetYaml + "\n#" + new string('x', 512 * 1024)), "oversized input");
        Reject(() => Parse(targetYaml + "\nExtra: [" + string.Join(',', Enumerable.Repeat("0", 25001)) + "]"), "excessive event count");
        Reject(() => Parse(targetYaml.Replace("- Architecture: x64\n  InstallerUrl: https://example.invalid/exact.msi\n  InstallerSha256: " + hash + "\n  ProductCode: '" + newCode + "'", "- null")), "null installer row");
        Reject(() => Parse(targetYaml.Replace("  ProductCode: '" + newCode + "'", "  AppsAndFeaturesEntries:\n  - null")), "null ARP row");
        Assert(WinGetInstallerManifestProvider.Url("Vendor.Example", "2.0.0").EndsWith("/v/Vendor/Example/2.0.0/Vendor.Example.installer.yaml", StringComparison.Ordinal), "fixed official path");
        Reject(() => WinGetInstallerManifestProvider.Url("../../Other", "2.0.0"), "path traversal id");

        var candidate = new UpdateCandidate("Vendor.Example", "Package display name", "1.2.0", "2.0.0", "WinGet / winget", "Unknown", DateTimeOffset.UtcNow, false);
        var app = new InstalledApp("LocalMachine/Registry64/" + oldCode, "Registered product", "1.2.0", "Vendor", "registry", "fixture");
        var metadata = new PackageInstallerMetadata(candidate.Id, "Package display name", "2.0.0", "Vendor", "wix", "https://example.invalid/exact.msi", hash, false);
        var native = new InstalledMsiIdentity(app, oldCode, family, "x64", "machine", "fixture.msi", "1033");
        PackageManifestEvidence Bind(WinGetInstallerManifestProvider.ManifestFile available, WinGetInstallerManifestProvider.ManifestFile? old = null, IReadOnlyList<InstalledApp>? apps = null, string? arch = "x64", string? scope = "machine", Func<InstalledApp, InstalledMsiIdentity?>? resolve = null) =>
            WinGetInstallerManifestProvider.Bind(metadata, candidate, available, old, apps ?? [app], arch, scope, resolve);
        var bound = Bind(target, prior);
        Assert(bound.InstalledProductCode == oldCode && bound.InstalledName == app.Name && bound.TargetProductCode == newCode && bound.Architecture == "x64" && bound.Scope == "machine", "old manifest product code binds exact native registration despite display-name differences");
        Reject(() => Bind(target, prior, [app, app with { Id = "CurrentUser/Registry64/" + oldCode }]), "two registry identities");
        Reject(() => Bind(target, prior, [app with { Version = "1.1.0" }]), "registered version changed");
        Reject(() => Bind(target, prior, arch: "x86"), "wrong architecture");
        Reject(() => Bind(target, prior, scope: "user"), "wrong scope");
        var wrongHash = Parse(targetYaml.Replace(hash, new string('B', 64)));
        Reject(() => Bind(wrongHash, prior), "CLI and manifest hash disagree");
        var wrongUrl = Parse(targetYaml.Replace("exact.msi", "other.msi"));
        Reject(() => Bind(wrongUrl, prior), "CLI and manifest URL disagree");
        var uninstall = Parse(targetYaml + "\nUpgradeBehavior: uninstallPrevious");
        Reject(() => Bind(uninstall, prior), "uninstall-before-update workflow");
        var custom = Parse(targetYaml + "\nInstallerSwitches:\n  Custom: /FORCECLOSEAPPLICATIONS");
        Reject(() => Bind(custom, prior), "arbitrary custom switch");
        var upgrade = Parse(targetYaml + "\nInstallerSwitches:\n  Upgrade: /vendor-upgrade");
        Reject(() => Bind(upgrade, prior), "vendor upgrade switch");
        var familyTarget = Parse(targetYaml.Replace("  ProductCode: '" + newCode + "'", "  AppsAndFeaturesEntries:\n  - ProductCode: '" + newCode + "'\n    UpgradeCode: '" + family + "'"));
        var familyBound = Bind(familyTarget, resolve: _ => native);
        Assert(familyBound.InstalledProductCode == oldCode && familyBound.TargetProductCode == newCode, "native family resolver binds absent prior manifest");
        Reject(() => Bind(familyTarget, resolve: _ => native with { UpgradeCode = newCode }), "native family changed");
        Reject(() => Bind(familyTarget, resolve: _ => native with { Architecture = "x86" }), "family match cannot switch architecture");
        Reject(() => Bind(familyTarget, resolve: _ => native with { Scope = "user" }), "family match cannot switch scope");
        var dependencies = Parse(targetYaml + "\nDependencies:\n  PackageDependencies:\n  - PackageIdentifier: Vendor.Dependency\n    MinimumVersion: 1.0.0");
        var dependencyBound = Bind(dependencies, prior);
        Assert(dependencyBound.DependencyProof == "Unverified dependencies", "typed manifest retains dependency requirement");
        using (var manager = new WindowsPackageUpdateManager(backend: new PreparationBackend(metadata with { Manifest = dependencyBound }, native)))
            Assert(!manager.PrepareAsync([candidate], [app], CancellationToken.None).GetAwaiter().GetResult().Reviews.Single().Eligible, "manifest-only dependencies cannot become ready");
        var unknownInnoScope = Parse(targetYaml.Replace("InstallerType: wix", "InstallerType: inno").Replace("Scope: machine\n", ""));
        Reject(() => WinGetInstallerManifestProvider.Bind(metadata with { InstallerType = "inno" }, candidate, unknownInnoScope, prior, [app], "x64", "machine"), "Inno scope cannot be inferred from requested scope");

        string dependencyTable = "Name  Id  Version  Available  Source\n--------------------------------------------\nRuntime  Vendor.Dependency  2.3.4  2.4.0  winget\n";
        Assert(WindowsPackageUpdateBackend.ParseInstalledDependency(dependencyTable, "Vendor.Dependency") == "2.3.4", "dependency reads installed rather than available version");
        Assert(WindowsPackageUpdateBackend.ParseInstalledDependency(dependencyTable.Replace("  Available", "").Replace("  2.4.0", ""), "Vendor.Dependency") == "2.3.4", "dependency without available version");
        Assert(WindowsPackageUpdateBackend.ParseInstalledDependency(dependencyTable.Replace("Vendor.Dependency", "Vendor.Other"), "Vendor.Dependency") == null, "wrong dependency id");
        Assert(WindowsPackageUpdateBackend.ParseInstalledDependency(dependencyTable.Replace("2.3.4", "Unknown"), "Vendor.Dependency") == null, "unknown dependency version");
        Assert(WindowsPackageUpdateBackend.ParseInstalledDependency(dependencyTable + "Runtime  Vendor.Dependency  2.3.4  winget\n", "Vendor.Dependency") == null, "duplicate dependency rows");
        Assert(WindowsPackageUpdateBackend.ParseInstalledDependency(dependencyTable.Replace("Name", "Nom"), "Vendor.Dependency") == null, "unsupported dependency locale");

        passed += InnoFixtures();
        Console.WriteLine($"Bounded manifest/dependency/Inno fixtures: {passed} passed; synthetic evidence only, no network or executable launches.");
        return passed;
    }

    private static int InnoFixtures()
    {
        int passed = 0;
        void Assert(bool value, string name) { if (!value) throw new InvalidOperationException("Inno update fixture: " + name); passed++; }
        void Reject(Action action, string name) { try { action(); } catch (InvalidOperationException) { passed++; return; } throw new InvalidOperationException("Inno update fixture accepted: " + name); }
        const string code = "Example_is1", publisher = "Example Vendor";
        string directory = Path.Combine(Path.GetTempPath(), "PC Dashboard Inno fixture"), path = Path.Combine(Path.GetTempPath(), "fixture-setup.exe");
        string hash = new('B', 64);
        var app = new InstalledApp("LocalMachine/Registry64/" + code, "Example", "2.45.0", publisher, "registry", "fixture");
        var installed = new InstalledMsiIdentity(app, code, code, "x64", "machine", Path.Combine(directory, "example.exe"), "", "inno", directory);
        var proof = new PackageManifestEvidence("x64", "machine", code, "Example", "2.45.0", publisher, code, "Example", "2.46.0", publisher, "install", new string('C', 64), new string('D', 64), "", "No declared dependencies");
        var metadata = new PackageInstallerMetadata("Vendor.Example", "Example", "2.46.0", publisher, "inno", "https://example.invalid/example-setup.exe", hash, false, proof);
        var previous = new SignedExecutableEvidence("fixture-uninstaller.exe", new string('A', 64), "CN=Fixture Vendor, O=Fixture Vendor", "Fixture Vendor", "fixture-thumbprint", publisher, "Example", "2.45.0", "2.45.0", "x86");
        var signed = previous with { Path = path, Sha256 = hash, ProductVersion = "2.46.0", FileVersion = "2.46.0" };
        InnoUpdateEvidence.ValidateSignedPayload(signed, previous, metadata, installed); passed++;
        Assert(InnoUpdateEvidence.SameVersion("2.46", "2.46.0.0") && InnoUpdateEvidence.VersionIncrease("2.45.0", "2.46.0"), "numeric normalization and increase");
        Assert(!InnoUpdateEvidence.VersionIncrease("2.46.0", "2.46.0") && !InnoUpdateEvidence.VersionIncrease("2.46.0-beta", "2.46.0"), "equal and unknown versions are not upgrades");
        Reject(() => InnoUpdateEvidence.ValidateSignedPayload(signed with { Sha256 = new string('0', 64) }, previous, metadata, installed), "different bytes");
        Reject(() => InnoUpdateEvidence.ValidateSignedPayload(signed with { SignerSubject = "CN=Other" }, previous, metadata, installed), "changed signer");
        Reject(() => InnoUpdateEvidence.ValidateSignedPayload(signed with { CompanyName = "Other" }, previous, metadata, installed), "unrelated registered publisher");
        Reject(() => InnoUpdateEvidence.ValidateSignedPayload(signed with { FileVersion = "9.0.0", ProductVersion = "9.0.0" }, previous, metadata, installed), "wrong signed target version");
        Reject(() => InnoUpdateEvidence.ValidateSignedPayload(signed, previous, metadata with { Manifest = proof with { Architecture = "x86" } }, installed), "manifest architecture migration");
        Reject(() => InnoUpdateEvidence.ValidateSignedPayload(signed, previous, metadata with { Manifest = proof with { Scope = "user" } }, installed), "manifest scope migration");
        Reject(() => InnoUpdateEvidence.ValidateSignedPayload(signed, previous, metadata with { Manifest = proof with { InstalledProductCode = "Other_is1" } }, installed), "wrong installed AppId");
        Reject(() => InnoUpdateEvidence.ValidateSignedPayload(signed, previous, metadata with { Manifest = proof with { TargetProductCode = "Other_is1" } }, installed), "parallel target AppId");
        Reject(() => InnoUpdateEvidence.ValidateSignedPayload(signed, previous, metadata with { Manifest = proof with { AdditionalArguments = "/FORCECLOSEAPPLICATIONS" } }, installed), "custom command injection");
        Reject(() => InnoUpdateEvidence.ValidateSignedPayload(signed, previous, metadata with { Id = "Git.Git" }, installed), "known custom process-shutdown installer");
        Reject(() => InnoUpdateEvidence.ValidateSignedPayload(signed, previous, metadata with { Manifest = proof with { Scope = "Unknown" } }, installed), "unknown scope");
        var start = InnoUpdateEvidence.CreateStartInfo(path, metadata, directory);
        Assert(start.FileName == path && start.UseShellExecute && string.IsNullOrEmpty(start.Verb), "exact signed payload permits its own UAC without generic shell command");
        Assert(new[] { "/SILENT", "/SP-", "/NORESTART", "/NOCLOSEAPPLICATIONS", "/NOFORCECLOSEAPPLICATIONS", "/NORESTARTAPPLICATIONS", "/RESTARTEXITCODE=3010", "/ALLUSERS" }.All(start.ArgumentList.Contains), "fixed restart, app-closure and reviewed scope controls");
        Assert(start.ArgumentList.Single(argument => argument.StartsWith("/DIR=", StringComparison.Ordinal)).Contains(directory, StringComparison.Ordinal) && !start.ArgumentList.Contains("/CLOSEAPPLICATIONS") && !start.ArgumentList.Contains("/RESTARTAPPLICATIONS"), "exact reviewed install path and no competing closure switches");
        var userStart = InnoUpdateEvidence.CreateStartInfo(path, metadata with { Manifest = proof with { Scope = "user" } }, directory);
        Assert(userStart.ArgumentList.Contains("/CURRENTUSER") && !userStart.ArgumentList.Contains("/ALLUSERS"), "reviewed current-user scope");
        Reject(() => InnoUpdateEvidence.CreateStartInfo(path, metadata), "missing installed directory");
        Reject(() => InnoUpdateEvidence.CreateStartInfo(path, metadata, "relative-directory"), "relative install directory");
        Reject(() => InnoUpdateEvidence.CreateStartInfo("relative.exe", metadata, directory), "relative payload path");
        foreach (int exit in new[] { 2, 5 })
        {
            var backend = new CancellationBackend(metadata, installed, exit);
            using var manager = new WindowsPackageUpdateManager(backend: backend);
            var candidate = new UpdateCandidate(metadata.Id, app.Name, app.Version, metadata.Version, "WinGet / winget", "Unknown", DateTimeOffset.UtcNow, false);
            var ready = manager.PrepareAsync([candidate], [app], CancellationToken.None).GetAwaiter().GetResult().Candidates.Single();
            manager.ConfirmApplicationsClosed([ready]);
            var fresh = manager.RevalidateAsync(ready.Id, CancellationToken.None).GetAwaiter().GetResult();
            var outcome = manager.ExecuteAsync(ready, CancellationToken.None).GetAwaiter().GetResult();
            Assert(fresh == ready && backend.InstallCalls == 1 && outcome.Outcome == "Cancelled" && !outcome.Changed, "Inno cancellation exit " + exit);
        }
        return passed;
    }

    private sealed class PreparationBackend(PackageInstallerMetadata metadata, InstalledMsiIdentity installed) : IWindowsPackageUpdateBackend
    {
        public Task<bool> IsOfficialSourceAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<PackageInstallerMetadata> ReadMetadataAsync(UpdateCandidate candidate, string? architecture, string? scope, CancellationToken cancellationToken) => Task.FromResult(metadata);
        public InstalledMsiIdentity? ReadInstalledIdentity(InstalledApp app) => app == installed.App ? installed : null;
        public Task<IPinnedMsiPayload> StageAsync(PackageInstallerMetadata metadata, InstalledMsiIdentity installed, CancellationToken cancellationToken) => throw new InvalidOperationException("Fixture never stages installers.");
        public Task<int> InstallAsync(IPinnedMsiPayload payload) => throw new InvalidOperationException("Fixture never launches installers.");
        public Task<string?> ReadInstalledVersionAsync(InstalledMsiIdentity before, string expectedVersion, CancellationToken cancellationToken) => throw new InvalidOperationException("Fixture never modifies installed state.");
    }

    private sealed class CancellationBackend(PackageInstallerMetadata metadata, InstalledMsiIdentity installed, int exitCode) : IWindowsPackageUpdateBackend
    {
        public int InstallCalls { get; private set; }
        public Task<bool> IsOfficialSourceAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<PackageInstallerMetadata> ReadMetadataAsync(UpdateCandidate candidate, string? architecture, string? scope, CancellationToken cancellationToken) => Task.FromResult(metadata);
        public InstalledMsiIdentity? ReadInstalledIdentity(InstalledApp app) => app == installed.App ? installed : null;
        public Task<IPinnedMsiPayload> StageAsync(PackageInstallerMetadata metadata, InstalledMsiIdentity installed, CancellationToken cancellationToken) => Task.FromResult<IPinnedMsiPayload>(new Payload());
        public Task<int> InstallAsync(IPinnedMsiPayload payload) { InstallCalls++; return Task.FromResult(exitCode); }
        public Task<string?> ReadInstalledVersionAsync(InstalledMsiIdentity before, string expectedVersion, CancellationToken cancellationToken) => throw new InvalidOperationException("Cancelled fake installers must not be claimed verified.");
        private sealed class Payload : IPinnedMsiPayload { public string Path => "synthetic-never-created.exe"; public void Dispose() { } }
    }
}
