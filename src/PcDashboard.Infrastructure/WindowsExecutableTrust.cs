using System.Diagnostics;
using System.Formats.Asn1;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace PcDashboard.Infrastructure;

public sealed record SignedExecutableEvidence(string Path, string Sha256, string SignerSubject, string SignerName,
    string Thumbprint, string CompanyName, string ProductName, string ProductVersion, string FileVersion, string Architecture,
    string OriginalFilename = "", string FileDescription = "", string FileIdentity = "", DateTimeOffset? CreatedUtc = null, DateTimeOffset? ModifiedUtc = null);

/// <summary>Windows Authenticode policy, using cached URL evidence only. Never executes the file or claims fresh online revocation coverage.</summary>
public static class WindowsExecutableTrust
{
    public static SignedExecutableEvidence Read(string path, bool allowHardLinks = false)
    {
        string full = StoragePathPolicy.Canonical(path);
        if (!Path.IsPathFullyQualified(full) || full.StartsWith(@"\\", StringComparison.Ordinal)
            || !Path.GetExtension(full).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("A local executable path is required for signature review.");
        for (string? component = full; component != null; component = Path.GetDirectoryName(component))
            if (StoragePathPolicy.UnsafeAttributes(File.GetAttributes(component))) throw new InvalidOperationException("Executable path contains a link or cloud placeholder.");
        using var file = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is < 64 or > 1024L * 1024 * 1024) throw new InvalidOperationException("Executable exceeds supported verification bounds.");
        var identity = StorageFileIdentity.Read(file.SafeFileHandle);
        // Installed executables may legitimately have aliases (for example Git). This opt-in is read-only evidence;
        // the open file's deny-write/delete sharing applies to its file object through every alias during verification.
        // Staged action payloads and uninstallers retain the single-link default.
        if (identity.LinkCount == 0 || (!allowHardLinks && identity.LinkCount != 1) || !identity.FinalPath.Equals(full, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Executable identity is not an ordinary local file under the selected hard-link policy.");
        string architecture = ReadArchitecture(file);
        file.Position = 0; string hash = Convert.ToHexString(SHA256.HashData(file));
        var signer = Verify(full, file.SafeFileHandle.DangerousGetHandle());
        var version = FileVersionInfo.GetVersionInfo(full);
        var current = StorageFileIdentity.Read(full);
        if (current != identity) throw new InvalidOperationException("Executable changed during signature review.");
        return new(full, hash, signer.Subject, signer.Name, signer.Thumbprint, version.CompanyName ?? "", version.ProductName ?? "",
            version.ProductVersion ?? "", version.FileVersion ?? "", architecture, version.OriginalFilename ?? "", version.FileDescription ?? "",
            identity.Identity, identity.CreationUtc, identity.LastWriteUtc);
    }

    public static bool PublisherMatches(SignedExecutableEvidence evidence, string publisher)
    {
        if (string.IsNullOrWhiteSpace(publisher) || publisher.Equals("Unknown", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            var names = DistinguishedNames(new X500DistinguishedName(evidence.SignerSubject).RawData);
            return names.Any(x => x.Trim().Equals(publisher.Trim(), StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception error) when (error is CryptographicException or AsnContentException or ArgumentException) { return false; }
    }

    public static string ReadArchitecture(Stream stream)
    {
        if (!stream.CanSeek || stream.Length < 64) throw new InvalidOperationException("Executable PE header is missing.");
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        stream.Position = 0;
        if (reader.ReadUInt16() != 0x5A4D) throw new InvalidOperationException("The reviewed file is not a Windows PE executable.");
        stream.Position = 0x3c; int offset = reader.ReadInt32();
        if (offset < 64 || offset > stream.Length - 6) throw new InvalidOperationException("Executable PE header is invalid.");
        stream.Position = offset;
        if (reader.ReadUInt32() != 0x00004550) throw new InvalidOperationException("Executable PE signature is invalid.");
        return reader.ReadUInt16() switch { 0x014c => "x86", 0x8664 => "x64", 0xaa64 => "arm64", _ => throw new InvalidOperationException("Executable architecture is unsupported.") };
    }

    private static IEnumerable<string> DistinguishedNames(byte[] raw)
    {
        var reader = new AsnReader(raw, AsnEncodingRules.DER); var sequence = reader.ReadSequence();
        var values = new List<string>();
        while (sequence.HasData)
        {
            var set = sequence.ReadSetOf(skipSortOrderValidation: true);
            while (set.HasData)
            {
                var item = set.ReadSequence(); string oid = item.ReadObjectIdentifier(); var tag = item.PeekTag();
                if (oid is "2.5.4.3" or "2.5.4.10" && tag.TagClass == TagClass.Universal
                    && tag.TagValue is 12 or 19 or 20 or 22 or 28 or 30)
                    values.Add(item.ReadCharacterString((UniversalTagNumber)tag.TagValue));
                else item.ReadEncodedValue();
                item.ThrowIfNotEmpty();
            }
        }
        reader.ThrowIfNotEmpty(); return values;
    }

    private static (string Subject, string Name, string Thumbprint) Verify(string path, IntPtr file)
    {
        IntPtr name = Marshal.StringToCoTaskMemUni(path), information = IntPtr.Zero;
        var action = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
        var data = new TrustData { Size = (uint)Marshal.SizeOf<TrustData>(), UiChoice = 2, RevocationChecks = 1, UnionChoice = 1,
            StateAction = 1, ProviderFlags = 0x1000 | 0x80 | 0x2000 };
        try
        {
            var detail = new TrustFile { Size = (uint)Marshal.SizeOf<TrustFile>(), Path = name, File = file };
            information = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFile>()); Marshal.StructureToPtr(detail, information, false); data.File = information;
            int status = WinVerifyTrust(new IntPtr(-1), ref action, ref data);
            if (status != 0) throw new InvalidOperationException($"Windows could not verify the executable's Authenticode signature using cached trust evidence (0x{unchecked((uint)status):X8}).");
            IntPtr provider = WTHelperProvDataFromStateData(data.StateData);
            IntPtr signerAddress = provider == IntPtr.Zero ? IntPtr.Zero : WTHelperGetProvSignerFromChain(provider, 0, false, 0);
            if (signerAddress == IntPtr.Zero) throw new InvalidOperationException("Verified signer evidence is unavailable.");
            var signer = Marshal.PtrToStructure<ProviderSigner>(signerAddress);
            if (signer.CertificateCount == 0 || signer.Certificates == IntPtr.Zero) throw new InvalidOperationException("Verified signer certificate is unavailable.");
            var providerCertificate = Marshal.PtrToStructure<ProviderCertificateHead>(signer.Certificates);
            if (providerCertificate.Certificate == IntPtr.Zero) throw new InvalidOperationException("Verified certificate context is unavailable.");
            var certificate = Marshal.PtrToStructure<CertificateContext>(providerCertificate.Certificate);
            if (certificate.Encoded == IntPtr.Zero || certificate.Length is 0 or > 1024 * 1024) throw new InvalidOperationException("Verified certificate has invalid bounds.");
            byte[] encoded = new byte[certificate.Length]; Marshal.Copy(certificate.Encoded, encoded, 0, encoded.Length);
            using var parsed = X509CertificateLoader.LoadCertificate(encoded);
            return (parsed.SubjectName.Name ?? parsed.Subject, parsed.GetNameInfo(X509NameType.SimpleName, false), parsed.GetCertHashString(HashAlgorithmName.SHA256));
        }
        finally
        {
            if (data.StateData != IntPtr.Zero) { data.StateAction = 2; WinVerifyTrust(new IntPtr(-1), ref action, ref data); }
            if (information != IntPtr.Zero) Marshal.FreeHGlobal(information);
            Marshal.FreeCoTaskMem(name);
        }
    }
    [StructLayout(LayoutKind.Sequential)] private struct TrustFile { public uint Size; public IntPtr Path, File, KnownSubject; }
    [StructLayout(LayoutKind.Sequential)] private struct TrustData
    {
        public uint Size; public IntPtr PolicyData, SipData; public uint UiChoice, RevocationChecks, UnionChoice; public IntPtr File;
        public uint StateAction; public IntPtr StateData, UrlReference; public uint ProviderFlags, UiContext; public IntPtr SignatureSettings;
    }
    [StructLayout(LayoutKind.Sequential)] private struct ProviderSigner
    {
        public uint Size; public System.Runtime.InteropServices.ComTypes.FILETIME VerifyAsOf; public uint CertificateCount; public IntPtr Certificates;
        public uint SignerType; public IntPtr Signer; public uint Error, CounterSignerCount; public IntPtr CounterSigners, ChainContext;
    }
    [StructLayout(LayoutKind.Sequential)] private struct ProviderCertificateHead { public uint Size; public IntPtr Certificate; }
    [StructLayout(LayoutKind.Sequential)] private struct CertificateContext { public uint Encoding; public IntPtr Encoded; public uint Length; public IntPtr Info, Store; }
    [DllImport("wintrust.dll", ExactSpelling = true)] private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);
    [DllImport("wintrust.dll", ExactSpelling = true)] private static extern IntPtr WTHelperProvDataFromStateData(IntPtr state);
    [DllImport("wintrust.dll", ExactSpelling = true)] private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr provider, uint signer, [MarshalAs(UnmanagedType.Bool)] bool counterSigner, uint counterIndex);
}
