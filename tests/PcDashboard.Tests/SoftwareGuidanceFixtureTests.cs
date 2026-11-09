using PcDashboard.Core;
using PcDashboard.Infrastructure;

public static class SoftwareGuidanceFixtureTests
{
    public static List<(string Name, bool Passed, string Detail)> Run()
    {
        var results = new List<(string Name, bool Passed, string Detail)>();
        void Test(string name, Action action)
        {
            try { action(); results.Add(("software guidance " + name, true, "Pure destination validation only; no browser, settings, download or installer launched.")); }
            catch (Exception e) { results.Add(("software guidance " + name, false, e.Message)); }
        }
        void Assert(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        void Reject(string address)
        {
            try { ManualSoftwareGuidance.CreateStartInfo(new(address, UriKind.RelativeOrAbsolute)); }
            catch (InvalidOperationException) { return; }
            throw new InvalidOperationException("Unreviewed destination was executable: " + address);
        }
        UpdateCandidate Candidate(string id) => new(id, "Fixture app", "1.0", "2.0", "WinGet / winget", "Unknown", DateTimeOffset.UnixEpoch, false);
        Test("all observed package families have exact source routes without metadata fetches", () =>
        {
            string[] ids = ["Apple.AppleApplicationSupport.x86", "Apple.Bonjour", "Elgato.4KCaptureUtility", "Git.Git", "TheDocumentFoundation.LibreOffice", "Mojang.MinecraftLauncher", "OpenJS.NodeJS.LTS", "Microsoft.WindowsPCHealthCheck", "Zoom.Zoom", "Audacity.Audacity", "Docker.DockerDesktop", "ElectronicArts.EADesktop", "Logitech.GHUB", "Microsoft.DotNet.Runtime.7", "Microsoft.DotNet.AspNetCore.7", "Microsoft.OneDrive", "Microsoft.Teams.Classic", "Microsoft.VCRedist.2013.x64", "Microsoft.VCRedist.2013.x86", "Microsoft.VCRedist.2015+.x64", "Microsoft.VCRedist.2015+.x86", "Microsoft.DotNet.DesktopRuntime.7", "Nvidia.PhysX", "OBSProject.OBSStudio", "ThePokemonCompany.PokemonTCGLive", "Libretro.RetroArch", "Surfshark.Surfshark", "TeamSpeakSystems.TeamSpeakClient"];
            foreach (string id in ids)
            {
                var link = ManualSoftwareGuidance.ForUpdate(Candidate(id)).Links.Single(x => x.Label.Contains("package source"));
                var launch = ManualSoftwareGuidance.CreateStartInfo(link.Uri);
                Assert(link.Uri.Host == "github.com" && link.Uri.AbsolutePath.StartsWith("/microsoft/winget-pkgs/tree/master/manifests/")
                    && launch.UseShellExecute && launch.ArgumentList.Count == 0 && launch.Arguments.Length == 0, "Source route had commands or escaped its trusted repository.");
            }
        });
        Test("encoded package names and version are bound to the exact source folder", () =>
        {
            var source = ManualSoftwareGuidance.PackageSource(Candidate("Notepad++.Notepad++") with { AvailableVersion = "8.9.9+fixture" })!;
            Assert(source.AbsoluteUri.EndsWith("/n/Notepad%2B%2B/Notepad%2B%2B/8.9.9%2Bfixture"), "Package or version was not segment-encoded.");
            Assert(ManualSoftwareGuidance.CreateStartInfo(source).FileName == source.AbsoluteUri, "Validated source changed before launch.");
        });
        Test("unknown sources malformed identities and versions never acquire a vendor route", () =>
        {
            foreach (var candidate in new[] { Candidate("Docker.DockerDesktop") with { Source = "WinGet / untrusted" }, Candidate("Vendor..App"), Candidate("Vendor/../../App"),
                Candidate("Vendor.App") with { AvailableVersion = "../other" }, Candidate("Vendor.App") with { AvailableVersion = "Unknown" }, Candidate("Vendor.App") with { AvailableVersion = "1.0?redirect=elsewhere" } })
            {
                var help = ManualSoftwareGuidance.ForUpdate(candidate);
                Assert(ManualSoftwareGuidance.PackageSource(candidate) == null && help.Links.All(x => x.Uri.AbsoluteUri == ManualSoftwareGuidance.InstalledApps), "Untrusted identity gained a browser destination.");
            }
        });
        Test("arbitrary URI payload command and repository substitutions are rejected", () =>
        {
            foreach (string address in new[] { "https://example.invalid/", "file:///C:/Windows/System32/cmd.exe", "cmd.exe", "ms-settings:windowsupdate", "ms-settings:appsfeatures?command=remove",
                "https://github.com/other/winget-pkgs/tree/master/manifests/v/Vendor/App/2.0", "https://github.com/microsoft/winget-pkgs/releases/download/2.0/setup.exe",
                "https://github.com/microsoft/winget-pkgs/tree/master/manifests/x/Vendor/App/2.0", "https://github.com/microsoft/winget-pkgs/tree/master/manifests/v/Vendor/App/2.0?download=1",
                "https://github.com/microsoft/winget-pkgs/tree/master/manifests/v/Vendor/App/2.0#execute", "https://github.com.evil.invalid/microsoft/winget-pkgs/tree/master/manifests/v/Vendor/App/2.0",
                "https://github.com:8443/microsoft/winget-pkgs/tree/master/manifests/v/Vendor/App/2.0", "https://user@github.com/microsoft/winget-pkgs/tree/master/manifests/v/Vendor/App/2.0" }) Reject(address);
        });
        Test("curated vendor destinations are page-only and cannot become download commands", () =>
        {
            foreach (string id in new[] { "Docker.DockerDesktop", "OBSProject.OBSStudio", "Git.Git", "Libretro.RetroArch", "TeamSpeakSystems.TeamSpeakClient", "Microsoft.DotNet.Runtime.7", "Microsoft.VCRedist.2015+.x64", "Zoom.Zoom" })
            {
                var page = ManualSoftwareGuidance.ForUpdate(Candidate(id)).Links.Single(x => x.Label.Contains("vendor guide"));
                Assert(page.Uri.Scheme == "https" && !page.Uri.AbsolutePath.EndsWith(".exe") && !page.Uri.AbsolutePath.EndsWith(".msi") && ManualSoftwareGuidance.CreateStartInfo(page.Uri).Arguments == "", "Vendor route executed a payload.");
                Reject(page.Uri.AbsoluteUri + "&unreviewed=1");
            }
        });
        Test("uninstall routes never execute registered commands", () =>
        {
            var app = new InstalledApp("unknown", "Unknown app", "1.0", "Unknown", "Unknown", "registry", "cmd.exe /c destructive-command");
            var help = ManualSoftwareGuidance.ForUninstall(app);
            Assert(help.Links.Count == 1 && ManualSoftwareGuidance.CreateStartInfo(help.Links[0].Uri).FileName == ManualSoftwareGuidance.InstalledApps, "Registry command entered manual routing.");
            var docker = ManualSoftwareGuidance.ForUninstall(app with { Name = "Docker Desktop", Publisher = "Docker Inc." });
            Assert(docker.Note.Contains("containers") && docker.Links.Count == 2 && docker.Links.Any(x => x.Uri.AbsoluteUri == "https://docs.docker.com/desktop/uninstall/"), "Known data-removal consequence or vendor guide was missing.");
            Assert(ManualSoftwareGuidance.ForUninstall(app with { Name = "Docker Desktop" }).Links.Count == 1, "Name-only match borrowed vendor guidance.");
        });
        return results;
    }
}
