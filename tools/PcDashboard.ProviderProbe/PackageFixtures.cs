using PcDashboard.Core;
using PcDashboard.Infrastructure;

internal static class PackageFixtures
{
    public static int Run()
    {
        int passed = 0;
        void Assert(bool value, string name) { if (!value) throw new InvalidOperationException(name); passed++; }
        void Reject(Action action, string name)
        { try { action(); } catch (InvalidOperationException) { passed++; return; } throw new InvalidOperationException(name); }
        var candidate = new UpdateCandidate("Vendor.Example", "Example", "1.2.0", "2.0.0", "WinGet / winget", "Unknown", DateTimeOffset.UtcNow, false, true);
        string source = """{"Arg":"https://cdn.winget.microsoft.com/cache","Data":"Microsoft.Winget.Source_8wekyb3d8bbwe","Identifier":"Microsoft.Winget.Source_8wekyb3d8bbwe","Name":"winget","Type":"Microsoft.PreIndexed.Package"}""";
        Assert(WindowsPackageUpdateBackend.ParseOfficialSource(source), "Official source");
        Assert(!WindowsPackageUpdateBackend.ParseOfficialSource(source.Replace("cdn.winget.microsoft.com", "example.invalid")), "Changed source");
        Assert(!WindowsPackageUpdateBackend.ParseOfficialSource(source.Replace("\"Name\":\"winget\"", "\"Name\":\"winget\",\"Name\":\"winget\"")), "Duplicate source fields");
        Assert(!WindowsPackageUpdateBackend.ParseOfficialSource("[]"), "Unknown source shape");
        string show = "Found Example [Vendor.Example]\nVersion: 2.0.0\nPublisher: Example Vendor\nDescription: Fixture\nInstaller:\n  Installer Type: msi\n  Installer Url: https://example.invalid/package.msi\n  Installer SHA256: " + new string('A', 64) + "\n";
        var metadata = WindowsPackageUpdateBackend.ParseShow(show, candidate);
        Assert(metadata.Name == "Example" && metadata.InstallerType == "msi" && metadata.Publisher == "Example Vendor", "English show");
        Assert(WindowsPackageUpdateBackend.ParseShow("\x1b[32m" + show + "\x1b[0m", candidate) == metadata, "ANSI output");
        Reject(() => WindowsPackageUpdateBackend.ParseShow(show.Replace("Found ", "Trouvé "), candidate), "Unknown language");
        Reject(() => WindowsPackageUpdateBackend.ParseShow(show.Replace("[Vendor.Example]", "[Vendor.Other]"), candidate), "Wrong id");
        Reject(() => WindowsPackageUpdateBackend.ParseShow(show.Replace("Version: 2.0.0", "Version: 3.0.0"), candidate), "Wrong version");
        Reject(() => WindowsPackageUpdateBackend.ParseShow(show.Replace("Publisher: Example Vendor", "Publisher: Example Vendor\nPublisher: Other"), candidate), "Duplicate publisher");
        Assert(WindowsPackageUpdateBackend.ParseShow(show.Replace("Type: msi", "Type: wix"), candidate).InstallerType == "wix", "WiX MSI classification");
        Reject(() => WindowsPackageUpdateBackend.ParseShow(show.Replace("Type: msi", "Type: burn"), candidate), "Burn bootstrapper");
        Reject(() => WindowsPackageUpdateBackend.ParseShow(show.Replace("https://", "http://"), candidate), "HTTP payload");
        Reject(() => WindowsPackageUpdateBackend.ParseShow(show.Replace("https://example", "https://user:pass@example"), candidate), "Credentials URL");
        Reject(() => WindowsPackageUpdateBackend.ParseShow(show.Replace(new string('A', 64), "unknown"), candidate), "Missing hash");
        Reject(() => WindowsPackageUpdateBackend.ParseShow(show + "  Dependencies:\n    - Package Dependencies:\n        Vendor.Dependency\n", candidate), "Dependencies");
        Reject(() => WindowsPackageUpdateBackend.ParseShow(show + "Installer:\n", candidate), "Multiple installers");
        var app = new InstalledApp("fixture", "Example", "1.2.0", "Example Vendor", "registry view", "fixture");
        const string oldProduct = "{11111111-1111-1111-1111-111111111111}", product = "{22222222-2222-2222-2222-222222222222}", family = "{33333333-3333-3333-3333-333333333333}";
        var installed = new InstalledMsiIdentity(app, oldProduct, family, "x64", "machine", "fixture", "1033");
        var rule = new MsiUpgradeRule(family, "1.0.0", "2.0.0", "1033", 256, null, true);
        var actual = new MsiPackageEvidence("Example", "2.0.0", "Example Vendor", product, family, "x64", "machine", true, [rule], true);
        WindowsPackageUpdateBackend.ValidatePayload(actual, metadata, installed); passed++;
        Reject(() => WindowsPackageUpdateBackend.ValidatePayload(actual with { Architecture = "x86" }, metadata, installed), "Changed architecture");
        Reject(() => WindowsPackageUpdateBackend.ValidatePayload(actual with { Scope = "user" }, metadata, installed), "Changed scope");
        Reject(() => WindowsPackageUpdateBackend.ValidatePayload(actual with { EmbeddedPayloadOnly = false }, metadata, installed), "External payload");
        Reject(() => WindowsPackageUpdateBackend.ValidatePayload(actual with { ProductCode = oldProduct }, metadata, installed), "Same-product maintenance");
        Reject(() => WindowsPackageUpdateBackend.ValidatePayload(actual with { UpgradeCode = product }, metadata, installed), "Changed family");
        Reject(() => WindowsPackageUpdateBackend.ValidatePayload(actual with { HasUpgradeActions = false }, metadata, installed), "Missing upgrade actions");
        Assert(!WindowsPackageUpdateBackend.UpgradeRuleMatches(rule with { Attributes = 258 }, installed), "OnlyDetect combined bit");
        Assert(!WindowsPackageUpdateBackend.UpgradeRuleMatches(rule with { Attributes = 260 }, installed), "Ignore removal failure");
        Assert(!WindowsPackageUpdateBackend.UpgradeRuleMatches(rule with { MinimumVersion = "1.2.0", Attributes = 0 }, installed), "Exclusive min");
        Assert(WindowsPackageUpdateBackend.UpgradeRuleMatches(rule with { MinimumVersion = "1.2.0" }, installed), "Inclusive min");
        Assert(!WindowsPackageUpdateBackend.UpgradeRuleMatches(rule with { MaximumVersion = "1.2.0" }, installed), "Exclusive max");
        Assert(WindowsPackageUpdateBackend.UpgradeRuleMatches(rule with { MaximumVersion = "1.2.0", Attributes = 768 }, installed), "Inclusive max");
        Assert(!WindowsPackageUpdateBackend.UpgradeRuleMatches(rule with { Language = "1031" }, installed), "Language mismatch");
        Assert(!WindowsPackageUpdateBackend.UpgradeRuleMatches(rule with { Attributes = 1280 }, installed), "Excluded language");
        Assert(WindowsPackageUpdateBackend.UpgradeRuleMatches(rule with { Language = "1031", Attributes = 1280 }, installed), "Other excluded language");
        Assert(!WindowsPackageUpdateBackend.UpgradeRuleMatches(rule, installed with { Language = "" }), "Unknown language");
        Assert(!WindowsPackageUpdateBackend.UpgradeRuleMatches(rule with { Remove = "[DYNAMIC]" }, installed), "Dynamic removal");
        Assert(!WindowsPackageUpdateBackend.UpgradeRuleMatches(rule with { SecureActionProperty = false }, installed), "Unsecured action");
        Assert(WindowsPackageUpdateBackend.UpgradeRuleMatches(rule, installed with { App = app with { Version = "1.2.0.4" } }), "Documented first-three-field range comparison");
        Reject(() => WindowsPackageUpdateBackend.ParseShow(show.Replace("Version: 2.0.0", "Version: 1.2.0.5"), candidate with { InstalledVersion = "1.2.0.4", AvailableVersion = "1.2.0.5" }), "Fourth-field-only upgrade deferred");
        var start = WindowsPackageUpdateBackend.CreateStartInfo(Path.Combine(Path.GetTempPath(), "fixture.msi"));
        Assert(!start.UseShellExecute && start.CreateNoWindow && start.FileName == Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "msiexec.exe"), "Fixed executable");
        Assert(start.ArgumentList.SequenceEqual(new[] { "/i", Path.Combine(Path.GetTempPath(), "fixture.msi"), "/passive", "/norestart", "REBOOT=ReallySuppress", "MSIRESTARTMANAGERCONTROL=Disable" }), "Exact passive progress/restart suppression without scope override");
        Console.WriteLine($"Package metadata/payload fixtures: {passed} passed; no network, download or installer execution.");
        ManifestFixtures.Run();
        return 0;
    }
}
