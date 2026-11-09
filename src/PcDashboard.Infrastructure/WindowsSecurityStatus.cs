using System.Runtime.InteropServices;
using PcDashboard.Core;

namespace PcDashboard.Infrastructure;

/// <summary>Read-only Windows Security Center category state. No scans, settings changes or protection verdict.</summary>
public static class WindowsSecurityStatus
{
    private static readonly (uint Flag, string Name)[] Categories = [(4, "Antivirus"), (1, "Firewall"), (32, "User Account Control")];
    public static IReadOnlyList<SecurityStatusReading> Read(Func<uint, (int Result, int Health)>? query = null)
    {
        query ??= NativeQuery;
        var now = DateTimeOffset.UtcNow;
        return Array.AsReadOnly(Categories.Select(category => {
            try { var result = query(category.Flag); return Interpret(category.Name, result.Result, result.Health, now); }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or UnauthorizedAccessException)
            { return new SecurityStatusReading(category.Name, "Unavailable", error is UnauthorizedAccessException ? ReadingQuality.AccessDenied : ReadingQuality.Unsupported,
                false, "Windows Security Center could not report this category. Open Windows Security to review it.", now); }
        }).ToArray());
    }

    public static SecurityStatusReading Interpret(string category, int result, int health, DateTimeOffset checkedUtc)
    {
        // S_FALSE means the service is stopped, even though Windows sets the output health to POOR.
        // https://learn.microsoft.com/en-us/windows/win32/api/wscapi/nf-wscapi-wscgetsecurityproviderhealth
        if (result != 0) return new(category, "Unavailable", result == unchecked((int)0x80070005) ? ReadingQuality.AccessDenied : ReadingQuality.Unavailable,
            false, result == 1 ? "Windows Security Center is not running; protection state is unknown. This does not mean security software is disabled."
            : $"Windows Security Center returned 0x{result:X8}; protection state is unknown.", checkedUtc);
        const string source = "Windows Security Center category state; no malware scan or scan-result verification was performed.";
        return health switch {
            0 => new(category, "Reported OK", ReadingQuality.Good, false, source, checkedUtc),
            1 => new(category, "Not monitored", ReadingQuality.Unavailable, false, "Windows Security Center does not monitor this category. Review Windows Security or your security provider.", checkedUtc),
            2 => new(category, "Needs attention", ReadingQuality.Good, true, source + " Open Windows Security to inspect the reported problem.", checkedUtc),
            3 => new(category, "Snoozed", ReadingQuality.Good, true, source + " The category is reported as snoozed; review protection in Windows Security.", checkedUtc),
            _ => new(category, "Unavailable", ReadingQuality.Unavailable, false, "Windows reported an unrecognized security category state. No protection conclusion is available.", checkedUtc)
        };
    }
    private static (int Result, int Health) NativeQuery(uint category)
    { int result = WscGetSecurityProviderHealth(category, out int health); return (result, health); }
    [DllImport("wscapi.dll", ExactSpelling = true)] private static extern int WscGetSecurityProviderHealth(uint providers, out int health);
}
