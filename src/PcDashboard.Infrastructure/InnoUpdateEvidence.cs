using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32;
using PcDashboard.Core;

namespace PcDashboard.Infrastructure;

/// <summary>Signed installed Inno identity and fixed no-restart update commands. No arbitrary registry command execution.</summary>
public static class InnoUpdateEvidence
{
    public sealed record InstalledExecutables(SignedExecutableEvidence Main, SignedExecutableEvidence Uninstaller);
    public static InstalledMsiIdentity? ReadInstalled(InstalledApp app)
    {
        if (!WindowsInnoUninstallBackend.TryEntry(app.Id, out var hive, out var view, out string name)
            || MsiUninstallManager.Protected(app.Name + " " + app.Publisher)) return null;
        using var root = RegistryKey.OpenBaseKey(hive, view);
        using var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\" + name);
        if (key == null || key.GetValue("DisplayName")?.ToString() != app.Name || key.GetValue("DisplayVersion")?.ToString() != app.Version
            || key.GetValue("Publisher")?.ToString() != app.Publisher || key.GetValue("UninstallString")?.ToString() != app.UninstallCommand
            || key.GetValue("SystemComponent") is int component && component != 0) return null;
        string? path = key.GetValue("Inno Setup: App Path")?.ToString();
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path)) return null;
        path = StoragePathPolicy.Canonical(path);
        if (path == Path.GetPathRoot(path) || path.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        if (!WindowsInnoUninstallBackend.TryExecutable(app.UninstallCommand, out var uninstaller)
            || !Path.GetDirectoryName(uninstaller)!.Equals(path, StringComparison.OrdinalIgnoreCase)) return null;
        string main;
        // Git's registered icon is not an executable; its documented installed launcher provides the real architecture.
        if (name == "Git_is1" && app.Name == "Git" && app.Publisher == "The Git Development Community") main = Path.Combine(path, "cmd", "git.exe");
        else
        {
            main = (key.GetValue("DisplayIcon")?.ToString() ?? "").Trim();
            if (main.EndsWith(",0", StringComparison.Ordinal)) main = main[..^2];
            main = main.Trim('"');
            if (!Path.IsPathFullyQualified(main) || !main.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return null;
        }
        var signed = WindowsExecutableTrust.Read(main, allowHardLinks: true);
        var signedUninstaller = WindowsExecutableTrust.Read(uninstaller);
        if (signed.SignerSubject != signedUninstaller.SignerSubject || !PublisherEvidence(signedUninstaller, app.Publisher)) throw new InvalidOperationException("Installed executable publisher evidence differs from its registered publisher.");
        if (signed.Architecture is not ("x86" or "x64" or "arm64")) throw new InvalidOperationException("Installed executable architecture is unsupported.");
        if (!SameVersion(signedUninstaller.ProductVersion, app.Version)) throw new InvalidOperationException("Signed installed product and registered versions differ.");
        // Registered framework identity is read independently; the setup stub's PE architecture is not the installed app architecture.
        using var data = new FileStream(Path.ChangeExtension(uninstaller, ".dat"), FileMode.Open, FileAccess.Read, FileShare.Read);
        var header = WindowsInnoUninstallBackend.ReadLogHeader(data);
        if (!header.AppId.Equals(name[..^4], StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Installed Inno data app identity differs from registration.");
        if (((header.Flags & 128) != 0) != (hive == RegistryHive.LocalMachine)) throw new InvalidOperationException("Installed Inno data scope differs from registration.");
        return new(app, name, name, signed.Architecture, hive == RegistryHive.LocalMachine ? "machine" : "user", main, "", "inno", path, JsonSerializer.Serialize(new InstalledExecutables(signed, signedUninstaller)));
    }

    public static bool PublisherEvidence(SignedExecutableEvidence signed, string publisher) => WindowsExecutableTrust.PublisherMatches(signed, publisher)
        || !string.IsNullOrWhiteSpace(publisher) && signed.CompanyName.Trim().Equals(publisher.Trim(), StringComparison.OrdinalIgnoreCase);
    public static bool VersionIncrease(string installed, string target) => TryVersion(installed, out var before) && TryVersion(target, out var after) && after > before;
    public static bool SameVersion(string left, string right) => TryVersion(left, out var a) && TryVersion(right, out var b) && a == b;
    private static bool TryVersion(string value, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        var parts = value.Trim().Split('.');
        if (parts.Length is < 2 or > 4 || parts.Any(x => !int.TryParse(x, out int n) || n < 0)) return false;
        var numbers = parts.Select(int.Parse).Concat(Enumerable.Repeat(0, 4)).Take(4).ToArray();
        version = new(numbers[0], numbers[1], numbers[2], numbers[3]); return true;
    }
    public static void ValidatePayload(string path, PackageInstallerMetadata metadata, InstalledMsiIdentity installed)
    {
        var signed = WindowsExecutableTrust.Read(path);
        var previous = JsonSerializer.Deserialize<InstalledExecutables>(installed.ExecutableEvidence) ?? throw new InvalidOperationException("Missing installed executable evidence.");
        ValidateSignedPayload(signed, previous.Uninstaller, metadata, installed);
    }
    public static void ValidateSignedPayload(SignedExecutableEvidence signed, SignedExecutableEvidence previous, PackageInstallerMetadata metadata, InstalledMsiIdentity installed)
    {
        ValidateProfile(metadata, installed);
        var manifest = metadata.Manifest ?? throw new InvalidOperationException("Inno installer manifest is required.");
        if (installed.InstallerKind != "inno" || metadata.InstallerType != "inno" || manifest.Architecture != installed.Architecture
            || manifest.Scope != installed.Scope || !manifest.InstalledProductCode.Equals(installed.ProductCode, StringComparison.OrdinalIgnoreCase)
            || !signed.Sha256.Equals(metadata.InstallerSha256, StringComparison.OrdinalIgnoreCase)
            || !signed.SignerSubject.Equals(previous.SignerSubject, StringComparison.OrdinalIgnoreCase)
            || !PublisherEvidence(signed, installed.App.Publisher) || !(SameVersion(signed.FileVersion, metadata.Version) || SameVersion(signed.ProductVersion, metadata.Version)))
            throw new InvalidOperationException("The signed Inno publisher, exact version, manifest, architecture or scope differs from review.");
        // WinGet's hash-pinned Inno type and signed publisher/version are both required. Arbitrary executable types never enter this path.
        if (manifest.AdditionalArguments.Length > 0 && !(metadata.Id == "Microsoft.VisualStudioCode" && manifest.AdditionalArguments == "/mergetasks=!runcode"))
            throw new InvalidOperationException("Unsupported custom Inno arguments.");
    }
    public static void ValidateProfile(PackageInstallerMetadata metadata, InstalledMsiIdentity installed)
    {
        var manifest = metadata.Manifest ?? throw new InvalidOperationException("A bound Inno manifest is required.");
        if (metadata.Id == "Git.Git") throw new InvalidOperationException("Git's custom process shutdown requires its vendor workflow.");
        if (metadata.InstallerType != "inno" || installed.InstallerKind != "inno" || manifest.Scope is not ("user" or "machine")
            || manifest.Scope != installed.Scope || manifest.Architecture != installed.Architecture
            || !manifest.InstalledProductCode.Equals(installed.ProductCode, StringComparison.OrdinalIgnoreCase)
            || !manifest.TargetProductCode.Equals(installed.ProductCode, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Inno execution requires an explicit same AppId, default scope and architecture in the official target manifest.");
    }
    public static ProcessStartInfo CreateStartInfo(string path, PackageInstallerMetadata metadata, string? installedDirectory = null)
    {
        if (!Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase) || metadata.InstallerType != "inno" || metadata.Manifest == null)
            throw new InvalidOperationException("An exact staged and verified Inno executable is required.");
        if (metadata.Id == "Git.Git" || metadata.Manifest.Scope is not ("user" or "machine") || metadata.Manifest.TargetProductCode.Length == 0
            || !metadata.Manifest.TargetProductCode.Equals(metadata.Manifest.InstalledProductCode, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Unsupported Inno target identity or scope.");
        if (string.IsNullOrEmpty(installedDirectory) || !Path.IsPathFullyQualified(installedDirectory) || installedDirectory.StartsWith(@"\\", StringComparison.Ordinal)
            || installedDirectory.Contains('"') || installedDirectory.Contains('{') || installedDirectory == Path.GetPathRoot(installedDirectory)) throw new InvalidOperationException("The exact local installed directory is required.");
        // ShellExecute on this exact signed executable permits its own UAC manifest; no command interpreter is used.
        var info = new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(path)! };
        foreach (string argument in new[] { "/SILENT", "/SP-", "/NORESTART", "/NOCLOSEAPPLICATIONS", "/NOFORCECLOSEAPPLICATIONS", "/NORESTARTAPPLICATIONS", "/RESTARTEXITCODE=3010" }) info.ArgumentList.Add(argument);
        // The manifest explicitly binds the default scope. These fixed switches reinforce it when supported; they are never used to infer an unknown default.
        info.ArgumentList.Add(metadata.Manifest.Scope == "user" ? "/CURRENTUSER" : "/ALLUSERS");
        info.ArgumentList.Add("/DIR=" + installedDirectory);
        if (metadata.Manifest.AdditionalArguments.Length > 0)
        {
            if (metadata.Id != "Microsoft.VisualStudioCode" || metadata.Manifest.AdditionalArguments != "/mergetasks=!runcode") throw new InvalidOperationException("Unsupported custom Inno arguments.");
            info.ArgumentList.Add("/mergetasks=!runcode");
        }
        return info;
    }
    public static string? ReadUpdatedVersion(InstalledMsiIdentity before, string expected)
    {
        var app = WindowsInventoryProvider.ReadApps([]).SingleOrDefault(x => x.Id == before.App.Id);
        if (app == null || app.Version != expected || app.Name != before.App.Name || app.Publisher != before.App.Publisher) return null;
        var after = ReadInstalled(app);
        if (after == null || after.Architecture != before.Architecture || after.Scope != before.Scope || after.InstallDirectory != before.InstallDirectory) return null;
        var previous = JsonSerializer.Deserialize<InstalledExecutables>(before.ExecutableEvidence);
        var current = JsonSerializer.Deserialize<InstalledExecutables>(after.ExecutableEvidence);
        return previous != null && current != null && current.Uninstaller.SignerSubject == previous.Uninstaller.SignerSubject ? expected : null;
    }
}
