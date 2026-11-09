using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using PcDashboard.Core;
using PcDashboard.Infrastructure;

internal static class InnoUninstallFixtureTests
{
    public static async Task<List<(string Name, bool Passed, string Detail)>> RunAsync()
    {
        var results = new List<(string, bool, string)>();
        async Task Test(string name, Func<Fixture, Task> action)
        {
            using var fixture = new Fixture();
            try { await action(fixture); results.Add(("Inno " + name, true, "Generated files and fake launcher only")); }
            catch (Exception error) { results.Add(("Inno " + name, false, error.Message)); }
        }
        await Test("exact registration, signer, sidecars and scope review", async f =>
        {
            var p = await f.Review(); Check(p.App == f.App && p.Scope == "Current user" && p.Architecture == "x86" && p.Header.AppId == "fixture-app", "Identity mismatch.");
            Check(p.ExecutableSha256 == p.ExecutableFile.Sha256 && p.MessageFile != null && p.DataFile.Length == 448, "Missing immutable file evidence.");
            Check(await f.Backend.RevalidateAsync(p, default), "Unchanged exact snapshot failed revalidation.");
        });
        await Test("unknown commands and protected identities are held", f =>
        {
            foreach (string command in new[] { "cmd.exe /c anything", "\"" + f.Executable + "\" /arbitrary", "unins000.exe", @"\\server\share\unins000.exe", f.Executable + "& other" })
                Check(!f.Backend.CanPrepare(f.App with { UninstallCommand = command }, out _), "Unsafe command accepted.");
            Check(!f.Backend.CanPrepare(f.App with { Name = "Fixture Antivirus" }, out _) && !f.Backend.CanPrepare(f.App with { Id = "CurrentUser/Registry64/other" }, out _), "Protected identity accepted.");
            return Task.CompletedTask;
        });
        await Test("signature publisher uses exact CN or organization only", f =>
        {
            var signed = f.ReadTrust(f.Executable);
            Check(WindowsExecutableTrust.PublisherMatches(signed, "Fixture Vendor"), "Exact organization rejected.");
            Check(!WindowsExecutableTrust.PublisherMatches(signed, "Fixture") && !WindowsExecutableTrust.PublisherMatches(signed, "Vendor")
                && !WindowsExecutableTrust.PublisherMatches(signed, "Unknown") && !WindowsExecutableTrust.PublisherMatches(signed with { SignerSubject = "CN=Other Publisher" }, "Fixture Vendor"), "Fuzzy/company metadata publisher accepted.");
            return Task.CompletedTask;
        });
        await Test("unsigned or wrong publisher and renamed engine rejected", async f =>
        {
            f.TrustError = true; await Reject(f.Review); f.TrustError = false;
            f.Signer = "CN=Different Vendor"; await Reject(f.Review); f.Signer = "CN=Fixture Vendor";
            f.Description = "Vendor Installer"; await Reject(f.Review); f.Description = "Setup/Uninstall";
            f.FileVersion = "52.1052.0.0"; await Reject(f.Review);
        });
        await Test("changed registration and system component held", async f =>
        {
            var p = await f.Review(); f.Registration = f.Registration! with { App = f.App with { Version = "2.0" } };
            Check(!await f.Backend.RevalidateAsync(p, default), "Changed app accepted.");
            f.Registration = f.Registration with { App = f.App, SystemComponent = true }; await Reject(f.Review);
        });
        await Test("uninstall log exact app and scope match", async f =>
        {
            File.WriteAllBytes(f.Data, Log("other-app")); await Reject(f.Review);
            File.WriteAllBytes(f.Data, Log(flags: 128)); await Reject(f.Review);
        });
        await Test("header corruption, debug bypass and future version held", async f =>
        {
            var bytes = Log(); bytes[80] ^= 1; File.WriteAllBytes(f.Data, bytes); await Reject(f.Review);
            bytes = Log(); BitConverter.GetBytes(0x11111111U).CopyTo(bytes, 444); File.WriteAllBytes(f.Data, bytes); await Reject(f.Review);
            File.WriteAllBytes(f.Data, Log(version: 1056)); await Reject(f.Review);
            File.WriteAllBytes(f.Data, Log(flags: 2)); await Reject(f.Review);
        });
        await Test("official legacy Unicode1048 log remains distinct from engine patch version", async f =>
        {
            File.WriteAllBytes(f.Data, Log(version: 1048)); var p = await f.Review(); Check(p.Header.Version == 1048, "Documented Inno6.2.2 log rejected by51.1052 engine bound.");
            File.WriteAllBytes(f.Data, Log(version: 1047)); await Reject(f.Review);
        });
        await Test("exact signed main executable can anchor developer-name publisher continuity", async f =>
        {
            f.UseMainAnchor(); var p = await f.Review(); Check(p.PublisherAnchor == f.Anchor, "Main executable evidence missing from immutable review.");
            Check(await f.Backend.RevalidateAsync(p, default), "Unchanged signed anchor rejected.");
            f.Anchor = f.Anchor! with { Sha256 = new string('A', 64) }; Check(!await f.Backend.RevalidateAsync(p, default), "Changed signed main bytes accepted.");
        });
        await Test("main executable anchor rejects different signer company version or identity", async f =>
        {
            f.UseMainAnchor(); var good = f.Anchor!;
            foreach (var bad in new[] { good with { CompanyName = "Different Vendor" }, good with { FileVersion = "2.0" }, good with { Thumbprint = "Different certificate" },
                good with { SignerSubject = "CN=Different Developer" }, good with { FileIdentity = "" } })
            { f.Anchor = bad; await Reject(f.Review); }
        });
        await Test("data framing checksum rejects hidden corruption", f =>
        {
            var bytes = Log(payload: [1, 2, 3]); using var good = new MemoryStream(bytes); Check(WindowsInnoUninstallBackend.ReadLogHeader(good).Version == 1052, "Valid frame rejected.");
            bytes[^1] ^= 1; using var bad = new MemoryStream(bytes);
            try { WindowsInnoUninstallBackend.ReadLogHeader(bad); throw new Exception("Invalid block accepted."); } catch (InvalidOperationException) { }
            return Task.CompletedTask;
        });
        await Test("UTF8 marked app identity is decoded exactly", f =>
        {
            using var data = new MemoryStream(Log("測定-app")); Check(WindowsInnoUninstallBackend.ReadLogHeader(data).AppId == "測定-app", "UTF8 identity lost."); return Task.CompletedTask;
        });
        await Test("registered directory disagreement held", async f =>
        {
            f.Registration = f.Registration! with { InstallLocation = Path.GetTempPath() }; await Reject(f.Review);
            f.Registration = f.Registration with { InstallLocation = "", AppPath = Path.GetTempPath() }; await Reject(f.Review);
        });
        await Test("exe and sidecar changes invalidate review", async f =>
        {
            var p = await f.Review(); File.AppendAllText(f.Message, "changed"); Check(!await f.Backend.RevalidateAsync(p, default), "Message change accepted.");
            File.WriteAllText(f.Message, "fixture message"); p = await f.Review(); File.AppendAllText(f.Executable, "changed"); Check(!await f.Backend.RevalidateAsync(p, default), "Exe change accepted.");
        });
        await Test("new message sidecar invalidates absent-sidecar review", async f =>
        {
            File.Delete(f.Message); var p = await f.Review(); Check(p.MessageFile == null, "Absent sidecar was invented."); File.WriteAllText(f.Message, "appeared");
            Check(!await f.Backend.RevalidateAsync(p, default), "New sidecar accepted.");
        });
        await Test("resource users and unknown usage block launch", async f =>
        {
            var p = await f.Review(); foreach (int users in new[] { 1, -1 }) { f.Users = users; var r = await f.Backend.ExecuteAsync(p); Check(!r.Succeeded && f.Launches == 0 && r.Status == "In use", "Unverified usage launched."); }
        });
        await Test("final exclusive rehash catches check-to-launch change", async f =>
        {
            var p = await f.Review(); f.OnUsage = () => File.AppendAllText(f.Data, "changed after revalidation");
            var r = await f.Backend.ExecuteAsync(p); Check(!r.Succeeded && f.Launches == 0, "Late sidecar change launched.");
        });
        await Test("locked sidecar blocks without vendor launch", async f =>
        {
            var p = await f.Review(); using var locked = new FileStream(f.Message, FileMode.Open, FileAccess.Read, FileShare.None);
            var r = await f.Backend.ExecuteAsync(p); Check(!r.Succeeded && f.Launches == 0, "Locked sidecar launched.");
        });
        await Test("fixed arguments and verified fake removal", async f =>
        {
            var p = await f.Review(); f.RemoveOnLaunch = true;
            var r = await f.Backend.ExecuteAsync(p); Check(r.Succeeded && r.Changed && f.Launches == 1 && !r.EffectsUnknown, "Fake removal not verified.");
            Check(f.StartInfo is { UseShellExecute: false } && f.StartInfo.FileName == f.Executable && f.StartInfo.ArgumentList.SequenceEqual(new[] { "/SILENT", "/NORESTART" }), "Unexpected shell or vendor arguments.");
        });
        await Test("zero exit without target disappearance remains unverified", async f =>
        {
            var r = await f.Backend.ExecuteAsync(await f.Review()); Check(!r.Succeeded && r.Status == "Unverified" && r.EffectsUnknown, "Vendor exit alone claimed removal.");
        });
        await Test("vendor failure retains truthful partial effects", async f =>
        {
            f.ExitCode = 5; var r = await f.Backend.ExecuteAsync(await f.Review()); Check(!r.Succeeded && r.EffectsUnknown && r.Detail.Contains('5'), "Failure falsely claimed no effects.");
        });
        await Test("cancellation before review never launches", async f =>
        {
            using var source = new CancellationTokenSource(); source.Cancel();
            try { await f.Backend.PrepareAsync(f.App, source.Token); throw new Exception("Cancelled review continued."); } catch (OperationCanceledException) { }
            Check(f.Launches == 0, "Cancellation launched.");
        });
        await Test("PE architecture comes from bounded actual header", f =>
        {
            foreach (var pair in new[] { (0x014c, "x86"), (0x8664, "x64"), (0xaa64, "arm64") })
            { using var pe = new MemoryStream(Pe((ushort)pair.Item1)); Check(WindowsExecutableTrust.ReadArchitecture(pe) == pair.Item2, "PE machine mismatch."); }
            using var invalid = new MemoryStream(new byte[128]); try { WindowsExecutableTrust.ReadArchitecture(invalid); throw new Exception("Invalid PE accepted."); } catch (InvalidOperationException) { }
            return Task.CompletedTask;
        });
        await Test("facade binds review evidence and requires closed-app acknowledgment", async f =>
        {
            var manager = new AppUninstallManager(innoBackend: f.Backend); var p = await manager.PrepareAsync(f.App, default);
            Check(p.Kind == "Signed Inno Setup" && p.ReviewEvidence.Contains("Data SHA-256") && p.Consequence.Contains("race"), "Review omitted material vendor evidence.");
            var blocked = await manager.ExecuteAsync(p, p.Approve(), false, default); Check(blocked.Status == "Not confirmed" && f.Launches == 0, "Missing acknowledgment launched.");
            f.RemoveOnLaunch = true; var done = await manager.ExecuteAsync(p, p.Approve(), true, default); Check(done.Succeeded && f.Launches == 1, "Confirmed exact facade plan did not execute.");
        });
        await Test("facade rejects altered approval and replay", async f =>
        {
            var manager = new AppUninstallManager(innoBackend: f.Backend); var p = await manager.PrepareAsync(f.App, default);
            var bad = await manager.ExecuteAsync(p, new(p.Id, "wrong"), true, default); Check(bad.Status == "Rejected" && f.Launches == 0, "Wrong approval launched.");
            await manager.ExecuteAsync(p, p.Approve(), true, default); var replay = await manager.ExecuteAsync(p, p.Approve(), true, default);
            Check(replay.Status == "Rejected" && f.Launches == 1, "Plan replay launched.");
        });
        await Test("facade expires reviews by monotonic age", async f =>
        {
            var clock = new FakeClock(); var manager = new AppUninstallManager(clock: clock, innoBackend: f.Backend); var p = await manager.PrepareAsync(f.App, default);
            clock.Advance(901); var r = await manager.ExecuteAsync(p, p.Approve(), true, default); Check(r.Status == "Expired" && f.Launches == 0, "Expired plan launched.");
        });
        await Test("facade cancellation and changed evidence launch nothing", async f =>
        {
            var manager = new AppUninstallManager(innoBackend: f.Backend); var p = await manager.PrepareAsync(f.App, default);
            using var cancel = new CancellationTokenSource(); cancel.Cancel(); var r = await manager.ExecuteAsync(p, p.Approve(), true, cancel.Token);
            Check(r.Status == "Cancelled" && f.Launches == 0, "Cancelled plan launched.");
            p = await manager.PrepareAsync(f.App, default); File.AppendAllText(f.Data, "changed"); r = await manager.ExecuteAsync(p, p.Approve(), true, default);
            Check(r.Status == "Changed" && f.Launches == 0, "Changed plan launched.");
        });
        return results;
    }
    private static void Check(bool condition, string detail) { if (!condition) throw new InvalidOperationException(detail); }
    private static async Task Reject(Func<Task<InnoUninstallSnapshot>> action)
    { try { await action(); } catch (Exception error) when (error is InvalidOperationException or IOException) { return; } throw new Exception("Unsupported review was accepted."); }
    private static byte[] Pe(ushort machine = 0x014c)
    { byte[] bytes = new byte[128]; bytes[0] = 0x4d; bytes[1] = 0x5a; BitConverter.GetBytes(64).CopyTo(bytes, 0x3c); BitConverter.GetBytes(0x00004550).CopyTo(bytes, 64); BitConverter.GetBytes(machine).CopyTo(bytes, 68); return bytes; }
    private static byte[] Log(string appId = "fixture-app", int version = 1052, int flags = 0, byte[]? payload = null)
    {
        byte[] bytes = new byte[448 + (payload == null ? 0 : payload.Length + 12)];
        Encoding.ASCII.GetBytes("Inno Setup Uninstall Log (b)").CopyTo(bytes, 0);
        if (appId.Any(c => c > 126)) { bytes[64] = 1; Encoding.UTF8.GetBytes(appId).CopyTo(bytes, 65); } else Encoding.ASCII.GetBytes(appId).CopyTo(bytes, 64);
        Encoding.ASCII.GetBytes("Fixture App").CopyTo(bytes, 192); BitConverter.GetBytes(version).CopyTo(bytes, 320);
        BitConverter.GetBytes((uint)bytes.Length).CopyTo(bytes, 328); BitConverter.GetBytes(flags).CopyTo(bytes, 332);
        BitConverter.GetBytes(Crc(bytes.AsSpan(0, 444))).CopyTo(bytes, 444);
        if (payload != null) { BitConverter.GetBytes((uint)payload.Length).CopyTo(bytes, 448); BitConverter.GetBytes(~(uint)payload.Length).CopyTo(bytes, 452); BitConverter.GetBytes(Crc(payload)).CopyTo(bytes, 456); payload.CopyTo(bytes, 460); }
        return bytes;
    }
    private static uint Crc(ReadOnlySpan<byte> bytes)
    { uint crc = uint.MaxValue; foreach (byte b in bytes) { crc ^= b; for (int i = 0; i < 8; i++) crc = (crc >> 1) ^ (0xedb88320U & (uint)-(int)(crc & 1)); } return ~crc; }
    private sealed class Fixture : IInnoUninstallPlatform, IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "PcDashboardInnoFixture-" + Guid.NewGuid().ToString("N"));
        public string Executable => Path.Combine(Root, "unins000.exe"); public string Data => Path.ChangeExtension(Executable, ".dat"); public string Message => Path.ChangeExtension(Executable, ".msg");
        public InstalledApp App { get; } public InnoRegistration? Registration;
        public WindowsInnoUninstallBackend Backend { get; }
        public bool TrustError, RemoveOnLaunch; public string Signer = "CN=Fixture Vendor, O=Fixture Vendor", Description = "Setup/Uninstall", FileVersion = "51.1052.0.0";
        public SignedExecutableEvidence? Anchor;
        public int Users, Launches, ExitCode; public Action? OnUsage; public ProcessStartInfo? StartInfo;
        public Fixture()
        {
            Directory.CreateDirectory(Root); File.WriteAllBytes(Executable, Pe()); File.WriteAllBytes(Data, Log()); File.WriteAllText(Message, "fixture message");
            App = new("CurrentUser/Registry64/fixture-app_is1", "Fixture App", "1.0", "Fixture Vendor", "64-bit registry", "CurrentUser uninstall registry", "\"" + Executable + "\"");
            Registration = new(App, Root, "6.2.2", Root, false); Backend = new(this, TimeSpan.Zero);
        }
        public Task<InnoUninstallSnapshot> Review() => Backend.PrepareAsync(App, default);
        public InnoRegistration? ReadRegistration(string id) => id == App.Id ? Registration : null;
        public SignedExecutableEvidence? ReadPublisherAnchor(InnoRegistration registration) => Anchor;
        public void UseMainAnchor()
        {
            Signer = "CN=Individual Fixture Developer"; string main = Path.Combine(Root, "fixture-main.exe"); File.WriteAllBytes(main, Pe());
            Anchor = ReadTrust(main) with { FileVersion = App.Version, CompanyName = App.Publisher, FileIdentity = "fixture-main-native-id", CreatedUtc = DateTimeOffset.UnixEpoch, ModifiedUtc = DateTimeOffset.UnixEpoch };
        }
        public SignedExecutableEvidence ReadTrust(string path)
        {
            if (TrustError) throw new InvalidOperationException("Fixture signature not trusted.");
            return new(Path.GetFullPath(path), Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))), Signer, "Fixture Vendor", "FIXTURE-ONLY", "Fixture Vendor", "", "", FileVersion, "x86", "", Description);
        }
        public int CheckResourceUsers(string directory) { OnUsage?.Invoke(); return Users; }
        public Task<int> LaunchAsync(ProcessStartInfo info)
        {
            // No Process.Start anywhere in this fixture boundary; only generated paths under this unique root can be removed.
            Check(info.FileName == Executable && Path.GetDirectoryName(info.FileName) == Root, "Fixture escaped its generated directory.");
            Launches++; StartInfo = info;
            if (RemoveOnLaunch) { File.Delete(Executable); File.Delete(Data); File.Delete(Message); Registration = null; }
            return Task.FromResult(ExitCode);
        }
        public void Dispose()
        {
            string canonical = Path.GetFullPath(Root);
            if (Path.GetDirectoryName(canonical) == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) && Path.GetFileName(canonical).StartsWith("PcDashboardInnoFixture-", StringComparison.Ordinal)) Directory.Delete(canonical, true);
        }
    }
}
