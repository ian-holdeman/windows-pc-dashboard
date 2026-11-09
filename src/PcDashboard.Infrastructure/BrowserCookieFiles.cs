namespace PcDashboard.Infrastructure;

/// <summary>Cookie databases always use the record-aware workflow, including when reached through a custom rule.</summary>
public static class BrowserCookieFiles
{
    public static bool IsDatabase(string path) => Path.GetFileName(path).Equals("Cookies", StringComparison.OrdinalIgnoreCase)
        || Path.GetFileName(path).Equals("cookies.sqlite", StringComparison.OrdinalIgnoreCase);
    public static bool IsDatabaseOrSidecar(string path)
    {
        string name = Path.GetFileName(path);
        foreach (string suffix in new[] { "-wal", "-shm", "-journal" })
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return IsDatabase(name[..^suffix.Length]);
        return IsDatabase(name);
    }
    public static bool IsCookieCategory(CleanupCategory category) => category.Kind == CleanupCategoryKind.BrowsingData
        && category.Targets.Any(t => t.ExactFile && IsDatabase(t.Path));
}
