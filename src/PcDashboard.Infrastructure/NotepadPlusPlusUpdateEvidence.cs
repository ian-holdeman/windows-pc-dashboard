using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32;
using PcDashboard.Core;

namespace PcDashboard.Infrastructure;

/// <summary>A version-reviewed Notepad++ adapter, not a generic NSIS command runner.</summary>
public static class NotepadPlusPlusUpdateEvidence
{
    public const string PackageId = "Notepad++.Notepad++";
    public const string ReviewedVersion = "8.9.9";
    public const string Consequences = "Updates the existing Notepad++ installation using its reviewed signed installer. It can update bundled plugins and Explorer integration and remove plugins the vendor considers incompatible. Save work and close Notepad++ first. The dashboard does not request process closure, app relaunch or restart. The installer runs silently after any Windows administrator consent. Settings preservation and rollback are not guaranteed.";
    private const string Product = "Notepad++";
    private const string Publisher = "Notepad++ Team";
    public sealed record Executables(SignedExecutableEvidence Main, SignedExecutableEvidence Uninstaller);

    public static bool IsRegistration(string id) => id is "LocalMachine/Registry32/Notepad++" or "LocalMachine/Registry64/Notepad++";

    public static string? PreferredInstallerType(UpdateCandidate candidate, IReadOnlyList<InstalledMsiIdentity> identities)
    {
        if (candidate.Id != PackageId || candidate.Source != "WinGet / winget") return null;
        var matches = identities.Where(x => IsRegistration(x.App.Id) && x.App.Version == candidate.InstalledVersion).ToArray();
        if (matches.Length != 1) return null;
        ValidateInstalled(matches[0]);
        return "nullsoft";
    }

    public static InstalledMsiIdentity? ReadInstalled(InstalledApp app)
    {
        if (!IsRegistration(app.Id) || !Environment.Is64BitOperatingSystem) return null;
        var view = app.Id.Contains("/Registry32/", StringComparison.Ordinal) ? RegistryView.Registry32 : RegistryView.Registry64;
        string architecture = view == RegistryView.Registry32 ? "x86" : "x64";
        using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
        using var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Notepad++");
        using var installation = root.OpenSubKey(@"SOFTWARE\Notepad++");
        if (key == null || installation == null || key.GetValue("DisplayName")?.ToString() != app.Name
            || key.GetValue("DisplayVersion")?.ToString() != app.Version || key.GetValue("Publisher")?.ToString() != app.Publisher
            || key.GetValue("UninstallString")?.ToString() != app.UninstallCommand
            || key.GetValue("WindowsInstaller") is int msi && msi != 0
            || key.GetValue("SystemComponent") is int component && component != 0) return null;
        string directory = StandardDirectory(architecture);
        if (!string.Equals(installation.GetValue("")?.ToString()?.TrimEnd('\\'), directory, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(key.GetValue("DisplayIcon")?.ToString(), Path.Combine(directory, "notepad++.exe"), StringComparison.OrdinalIgnoreCase)
            || !string.Equals(app.UninstallCommand, "\"" + Path.Combine(directory, "uninstall.exe") + "\"", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Notepad++ requires its exact standard registered folder and uninstaller; custom/portable locations remain held.");
        // This vendor's silent installer may remove the opposite architecture without a prompt.
        // A coexisting registration OR standard directory therefore makes this adapter ineligible.
        using var otherRoot = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view == RegistryView.Registry32 ? RegistryView.Registry64 : RegistryView.Registry32);
        using var other = otherRoot.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Notepad++");
        if (other != null || Exists(StandardDirectory(architecture == "x86" ? "x64" : "x86")))
            throw new InvalidOperationException("Another Notepad++ architecture is present; use the vendor workflow to avoid silent removal of that installation.");
        var main = WindowsExecutableTrust.Read(Path.Combine(directory, "notepad++.exe"));
        var uninstaller = WindowsExecutableTrust.Read(Path.Combine(directory, "uninstall.exe"));
        var identity = new InstalledMsiIdentity(app, Product, Product, architecture, "machine", main.Path, "", "nullsoft", directory,
            JsonSerializer.Serialize(new Executables(main, uninstaller)));
        ValidateInstalled(identity);
        return identity;
    }

    private static bool Exists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static string StandardDirectory(string architecture) => Path.Combine(Environment.GetFolderPath(
        architecture == "x86" ? Environment.SpecialFolder.ProgramFilesX86 : Environment.SpecialFolder.ProgramFiles), Product);

    public static void ValidateInstalled(InstalledMsiIdentity installed)
    {
        var evidence = JsonSerializer.Deserialize<Executables>(installed.ExecutableEvidence) ?? throw new InvalidOperationException("Missing signed Notepad++ identity.");
        string expectedName = installed.Architecture == "x86" ? "Notepad++ (32-bit x86)" : "Notepad++ (64-bit x64)";
        string expectedId = "LocalMachine/" + (installed.Architecture == "x86" ? "Registry32" : "Registry64") + "/Notepad++";
        if (installed.App.Id != expectedId || installed.InstallerKind != "nullsoft" || installed.Architecture is not ("x86" or "x64")
            || installed.Scope != "machine" || installed.ProductCode != Product || installed.App.Name != expectedName || installed.App.Publisher != Publisher
            || !string.Equals(installed.InstallDirectory, StandardDirectory(installed.Architecture), StringComparison.OrdinalIgnoreCase)
            || !string.Equals(evidence.Main.Path, Path.Combine(installed.InstallDirectory, "notepad++.exe"), StringComparison.OrdinalIgnoreCase)
            || !string.Equals(evidence.Uninstaller.Path, Path.Combine(installed.InstallDirectory, "uninstall.exe"), StringComparison.OrdinalIgnoreCase)
            || installed.LocalPackage != evidence.Main.Path || installed.App.UninstallCommand != "\"" + evidence.Uninstaller.Path + "\""
            || evidence.Main.Architecture != installed.Architecture || evidence.Main.ProductName != Product || evidence.Uninstaller.ProductName != Product
            || !WindowsExecutableTrust.PublisherMatches(evidence.Main, Product) || evidence.Main.SignerSubject != evidence.Uninstaller.SignerSubject
            || !InnoUpdateEvidence.SameVersion(evidence.Main.FileVersion, installed.App.Version)
            || !InnoUpdateEvidence.SameVersion(evidence.Uninstaller.FileVersion, installed.App.Version))
            throw new InvalidOperationException("Notepad++ registered product, signed executables, version, architecture or scope could not be bound exactly.");
    }

    public static void ValidateMetadata(PackageInstallerMetadata metadata)
    {
        var proof = metadata.Manifest ?? throw new InvalidOperationException("Notepad++ requires a bound official installer manifest.");
        string expectedHash = proof.Architecture switch
        {
            "x86" => "747B73C3C92D63EAAEE8160FE58AE84620D14820169498741A7C40E0651E5300",
            "x64" => "A18CFB33D616C8EECDA0059604D40BDB9D607FBC4EDE857C8BE6E41986464367",
            _ => ""
        };
        string suffix = proof.Architecture == "x64" ? ".x64" : "";
        string expectedUrl = $"https://github.com/notepad-plus-plus/notepad-plus-plus/releases/download/v{ReviewedVersion}/npp.{ReviewedVersion}.Installer{suffix}.exe";
        if (metadata.Id != PackageId || metadata.InstallerType != "nullsoft" || metadata.Version != ReviewedVersion
            || metadata.Name != Product || metadata.Publisher != Publisher || expectedHash.Length == 0
            || !metadata.InstallerSha256.Equals(expectedHash, StringComparison.OrdinalIgnoreCase) || metadata.InstallerUrl != expectedUrl
            || proof.Scope != "machine" || proof.InstalledProductCode != Product || proof.TargetProductCode != Product
            || proof.InstalledPublisher != Publisher || proof.TargetVersion != ReviewedVersion || proof.UpgradeBehavior != "install"
            || proof.TargetPublisher.Length > 0 && proof.TargetPublisher != Publisher
            || proof.TargetName.Length > 0 && proof.TargetName != proof.InstalledName
            || proof.AdditionalArguments.Length != 0 || metadata.HasDependencies || proof.DependencyProof != "No declared dependencies")
            throw new InvalidOperationException("This Notepad++ installer is outside the reviewed 8.9.9 x86/x64 profile. Other versions, locations, arguments and architectures remain held for source review.");
    }

    public static void ValidateProfile(PackageInstallerMetadata metadata, InstalledMsiIdentity installed)
    {
        ValidateMetadata(metadata);
        ValidateInstalled(installed);
        var proof = metadata.Manifest!;
        if (proof.Architecture != installed.Architecture || proof.Scope != installed.Scope || proof.InstalledName != installed.App.Name
            || proof.InstalledVersion != installed.App.Version || !InnoUpdateEvidence.VersionIncrease(installed.App.Version, metadata.Version))
            throw new InvalidOperationException("Notepad++ must update the same installed architecture and exact registered version.");
    }

    public static void ValidateSignedPayload(SignedExecutableEvidence signed, PackageInstallerMetadata metadata, InstalledMsiIdentity installed)
    {
        ValidateProfile(metadata, installed);
        var previous = JsonSerializer.Deserialize<Executables>(installed.ExecutableEvidence)!;
        // NSIS's setup stub is x86 even for the x64 app. App architecture is bound by the exact reviewed URL/hash.
        if (signed.Architecture != "x86" || signed.ProductName != Product || !WindowsExecutableTrust.PublisherMatches(signed, Product)
            || signed.SignerSubject != previous.Main.SignerSubject || !signed.Sha256.Equals(metadata.InstallerSha256, StringComparison.OrdinalIgnoreCase)
            || !InnoUpdateEvidence.SameVersion(signed.FileVersion, metadata.Version))
            throw new InvalidOperationException("Notepad++ payload signature, product, file version or hash differs from the reviewed installer.");
    }

    public static ProcessStartInfo CreateStartInfo(string path, PackageInstallerMetadata metadata, InstalledMsiIdentity installed)
    {
        ValidateProfile(metadata, installed);
        if (!Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("An exact staged Notepad++ executable is required.");
        // NSIS requires /D to be the final, unquoted argument, including when its path contains spaces.
        // The only variable is a verified standard Windows Program Files folder; no shell interpreter is used.
        if (installed.InstallDirectory.IndexOfAny(['"', '\r', '\n']) >= 0) throw new InvalidOperationException("Unsupported installation directory.");
        return new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(path)!,
            Arguments = "/S /D=" + installed.InstallDirectory };
    }

    public static string? ReadUpdatedVersion(InstalledMsiIdentity before, string expected)
    {
        var app = WindowsInventoryProvider.ReadApps([]).SingleOrDefault(x => x.Id == before.App.Id);
        if (app == null || app.Version != expected || app.Name != before.App.Name || app.Publisher != before.App.Publisher) return null;
        var after = ReadInstalled(app);
        if (after == null || after.Architecture != before.Architecture || after.Scope != before.Scope || after.InstallDirectory != before.InstallDirectory) return null;
        var old = JsonSerializer.Deserialize<Executables>(before.ExecutableEvidence)!;
        var current = JsonSerializer.Deserialize<Executables>(after.ExecutableEvidence)!;
        return current.Main.SignerSubject == old.Main.SignerSubject ? expected : null;
    }
}
