namespace PcDashboard.Infrastructure;

public sealed record PackageProcessCheck(int MatchingProcesses, int UnresolvedProcesses, string Detail = "")
{ public bool Clear => MatchingProcesses == 0 && UnresolvedProcesses == 0; }

/// <summary>Current interactive session only; other sessions' registrations are not removed.</summary>
public static class AppxProcessGuard
{
    public static PackageProcessCheck Check(string packageFamilyName, string? packageRoot = null)
    {
        var result = DashboardPackageProcessProbe.Check(packageFamilyName, packageRoot ?? "");
        return new(result[0], result[1], "Current-user process owners from WTS; exact package family identity from Windows.");
    }
}
