using System.Diagnostics;
using System.Text.RegularExpressions;
using PcDashboard.Core;

namespace PcDashboard.Infrastructure;

public sealed record SoftwareGuidanceLink(string Label, Uri Uri);
public sealed record SoftwareGuidance(string Note, IReadOnlyList<SoftwareGuidanceLink> Links);

/// <summary>Read-only manual routes. Registry commands, manifest download URLs and arbitrary web addresses never execute.</summary>
public static class ManualSoftwareGuidance
{
    public const string InstalledApps = "ms-settings:appsfeatures";
    private const string SourcePrefix = "https://github.com/microsoft/winget-pkgs/tree/master/manifests/";
    private const string DockerUpdates = "https://docs.docker.com/desktop/troubleshoot-and-support/faqs/releases/";
    private const string DockerRemoval = "https://docs.docker.com/desktop/uninstall/";
    private const string Obs = "https://obsproject.com/kb/windows-installation";
    private const string Git = "https://gitforwindows.org/";
    private const string RetroArch = "https://docs.libretro.com/guides/install-windows/";
    private const string TeamSpeak = "https://www.teamspeak.com/en/downloads/";
    private const string DotNet = "https://dotnet.microsoft.com/en-us/download/dotnet/7.0";
    private const string VisualCpp = "https://learn.microsoft.com/en-us/cpp/windows/latest-supported-vc-redist/";
    private const string Zoom = "https://support.zoom.com/hc/en/article?id=zm_kb&sysparm_article=KB0065831";
    private static readonly HashSet<string> VendorPages = new(StringComparer.Ordinal)
        { DockerUpdates, DockerRemoval, Obs, Git, RetroArch, TeamSpeak, DotNet, VisualCpp, Zoom };

    public static SoftwareGuidance ForUpdate(UpdateCandidate candidate)
    {
        var links = new List<SoftwareGuidanceLink>();
        var source = PackageSource(candidate);
        if (source == null) return new("No official package route was verified for this source.", [new("Windows Installed Apps ↗", new(InstalledApps))]);
        (string? page, string note) = candidate.Id switch
        {
            "Docker.DockerDesktop" => (DockerUpdates, "Use Docker Desktop's Check for updates. Save running work first."),
            "OBSProject.OBSStudio" => (Obs, "Review the vendor's Windows installation guidance and plugin compatibility."),
            "Git.Git" => (Git, "Close Git-related work before following the vendor's update workflow."),
            "Libretro.RetroArch" => (RetroArch, "Review the vendor's update instructions; preserve saves and configuration."),
            "TeamSpeakSystems.TeamSpeakClient" => (TeamSpeak, "Match the listed TeamSpeak generation and architecture."),
            "Microsoft.DotNet.Runtime.7" or "Microsoft.DotNet.DesktopRuntime.7" or "Microsoft.DotNet.AspNetCore.7" => (DotNet, ".NET 7 is out of support. Check dependent apps before changing runtime families."),
            "Microsoft.VCRedist.2013.x64" or "Microsoft.VCRedist.2013.x86" or "Microsoft.VCRedist.2015+.x64" or "Microsoft.VCRedist.2015+.x86" => (VisualCpp, "Match the runtime family and architecture required by your apps."),
            "Zoom.Zoom" => (Zoom, "Check the vendor's installation and update guidance for your architecture."),
            _ => (null, "The package source lists publisher links and the exact available version.")
        };
        if (page != null) links.Add(new("Open vendor guide in browser ↗", new(page)));
        links.Add(new("Open package source in browser ↗", source));
        links.Add(new("Windows Installed Apps ↗", new(InstalledApps)));
        return new(note, links);
    }

    public static SoftwareGuidance ForUninstall(InstalledApp app)
    {
        var links = new List<SoftwareGuidanceLink>();
        string note = "Find this application in Windows to use its registered removal workflow.";
        if (app.Name == "Docker Desktop" && app.Publisher == "Docker Inc.")
        {
            links.Add(new("Open vendor removal guide in browser ↗", new(DockerRemoval)));
            note = "Docker removal can delete containers, images and volumes. Review the vendor's backup guidance first.";
        }
        links.Add(new("Windows Installed Apps ↗", new(InstalledApps)));
        return new(note, links);
    }

    public static Uri? PackageSource(UpdateCandidate candidate)
    {
        if (candidate.Source != "WinGet / winget" || candidate.Id.Length is < 3 or > 200 || candidate.AvailableVersion.Length is < 1 or > 100
            || candidate.Id.Split('.').Length < 2 || candidate.Id.Split('.').Any(x => !Regex.IsMatch(x, "^[A-Za-z0-9][A-Za-z0-9_+\\-]*$"))
            || !Regex.IsMatch(candidate.AvailableVersion, "^[A-Za-z0-9][A-Za-z0-9._+\\-]*$") || candidate.AvailableVersion.Equals("Unknown", StringComparison.OrdinalIgnoreCase)) return null;
        return new(SourcePrefix + char.ToLowerInvariant(candidate.Id[0]) + "/" + string.Join('/', candidate.Id.Split('.').Select(Uri.EscapeDataString)) + "/" + Uri.EscapeDataString(candidate.AvailableVersion));
    }

    public static ProcessStartInfo CreateStartInfo(Uri target)
    {
        if (!target.IsAbsoluteUri) throw new InvalidOperationException("A verified help destination is required.");
        string address = target.AbsoluteUri;
        bool allowed = address == InstalledApps || VendorPages.Contains(address);
        if (!allowed && address.StartsWith(SourcePrefix, StringComparison.Ordinal) && target.Query.Length == 0 && target.Fragment.Length == 0 && target.UserInfo.Length == 0 && target.IsDefaultPort)
        {
            string[] parts = target.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
            if (parts.Length >= 9)
            {
                string id = string.Join('.', parts.Skip(6).Take(parts.Length - 7));
                var expected = PackageSource(new(id, id, "1.0", parts[^1], "WinGet / winget", "Unknown", DateTimeOffset.UnixEpoch, false));
                allowed = expected?.AbsoluteUri == address;
            }
        }
        if (!allowed) throw new InvalidOperationException("This destination is outside the reviewed help routes.");
        return new ProcessStartInfo(address) { UseShellExecute = true };
    }
}
