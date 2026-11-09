using PcDashboard.Core;
using PcDashboard.Infrastructure;

internal static class SecurityStatusFixtureTests
{
    public static List<(string Name, bool Passed, string Detail)> Run()
    {
        var results = new List<(string, bool, string)>();
        void Test(string name, Func<bool> test) { try { results.Add(("security status " + name, test(), "Synthetic documented Windows Security Center responses; no host settings or security scans changed.")); }
            catch (Exception error) { results.Add(("security status " + name, false, error.Message)); } }
        var now = DateTimeOffset.UtcNow;
        Test("stopped service is unknown rather than poor protection", () => WindowsSecurityStatus.Interpret("Antivirus", 1, 2, now) is { NeedsAttention: false, Quality: ReadingQuality.Unavailable });
        Test("access denial and unknown HRESULT cannot claim protection", () => WindowsSecurityStatus.Interpret("Firewall", unchecked((int)0x80070005), 0, now) is { Quality: ReadingQuality.AccessDenied, NeedsAttention: false }
            && WindowsSecurityStatus.Interpret("Firewall", 2, 0, now).Quality == ReadingQuality.Unavailable);
        Test("documented poor and snoozed states need review", () => new[] { 2, 3 }.All(state => WindowsSecurityStatus.Interpret("Antivirus", 0, state, now) is { Quality: ReadingQuality.Good, NeedsAttention: true }));
        Test("unmonitored and unrecognized states remain unknown", () => new[] { 1, -1, 4, int.MaxValue }.All(state => WindowsSecurityStatus.Interpret("Antivirus", 0, state, now) is { Quality: ReadingQuality.Unavailable, NeedsAttention: false }));
        Test("good category status is not a malware verdict", () => WindowsSecurityStatus.Interpret("Antivirus", 0, 0, now) is { Status: "Reported OK", NeedsAttention: false } reading
            && reading.Detail.Contains("no malware scan") && reading.CheckedUtc == now);
        Test("categories are queried separately without deprecated antispyware", () => {
            var calls = new List<uint>(); var rows = WindowsSecurityStatus.Read(flag => { calls.Add(flag); return flag == 1 ? (0, 2) : (0, 0); });
            return calls.SequenceEqual(new uint[] { 4, 1, 32 }) && rows.Count == 3 && rows.Single(r => r.NeedsAttention).Category == "Firewall";
        });
        Test("missing native API does not break inventory", () => WindowsSecurityStatus.Read(_ => throw new EntryPointNotFoundException()).All(r => r.Quality == ReadingQuality.Unsupported && !r.NeedsAttention));
        return results;
    }
}
