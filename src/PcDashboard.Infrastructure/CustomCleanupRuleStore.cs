using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PcDashboard.Infrastructure;

public sealed record CustomCleanupRule(string Id, string Name, string Path, string IncludePattern, int MinimumAgeDays, bool Recursive);

/// <summary>Stores rule definitions only, never selected files, action approval, or exemptions from path protections.</summary>
public sealed class CustomCleanupRuleStore
{
    public const int MaximumRules = 128, MaximumFileBytes = 256 * 1024;
    private sealed record Envelope(int Version, List<CustomCleanupRule> Rules);
    private readonly object gate = new();
    private List<CustomCleanupRule> rules = [];
    private bool loaded, persistent;
    private string? expectedHash, notice;
    public string CachePath { get; }
    public bool IsPersistent { get { lock (gate) return persistent; } }
    public string? LastNotice { get { lock (gate) return notice; } }
    public CustomCleanupRuleStore(string dataDirectory) => CachePath = System.IO.Path.Combine(System.IO.Path.GetFullPath(dataDirectory), "custom-cleanup-rules.json");
    public IReadOnlyList<CustomCleanupRule> Load()
    {
        lock (gate) { LoadOnce(); return new ReadOnlyCollection<CustomCleanupRule>(rules.ToArray()); }
    }
    public bool Save(IEnumerable<CustomCleanupRule> values)
    {
        var next = values.Take(MaximumRules + 1).Select(Validate).ToList();
        if (next.Count > MaximumRules || next.Select(x => x.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != next.Count)
            throw new ArgumentException("At most 128 rules with distinct IDs can be saved.");
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new Envelope(1, next));
        if (bytes.Length > MaximumFileBytes) throw new ArgumentException("Cleanup rules exceed the 256 KiB storage limit.");
        lock (gate)
        {
            LoadOnce(); rules = next;
            if (!persistent) return false;
            string temporary = CachePath + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                CheckPath();
                if (ExistingHash() != expectedHash) throw new IOException("The rules file changed outside this session.");
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(CachePath)!); CheckPath();
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { output.Write(bytes); output.Flush(true); }
                File.Move(temporary, CachePath, true);
                expectedHash = Convert.ToHexString(SHA256.HashData(bytes)); notice = null; return true;
            }
            catch (Exception error) when (StorageFailure(error)) { Fallback(error); return false; }
            finally { try { if (File.Exists(temporary)) File.Delete(temporary); } catch (Exception error) when (StorageFailure(error)) { } }
        }
    }
    public static CustomCleanupRule Validate(CustomCleanupRule value)
    {
        if (value == null || string.IsNullOrWhiteSpace(value.Id) || !Regex.IsMatch(value.Id, @"^[A-Za-z0-9_-]{1,64}$")
            || string.IsNullOrWhiteSpace(value.Name) || value.Name.Length > 100 || value.Name.Any(char.IsControl))
            throw new ArgumentException("A rule needs a stable ID and a name of at most 100 characters.");
        if (string.IsNullOrWhiteSpace(value.Path) || value.Path.Length > 32700 || !System.IO.Path.IsPathFullyQualified(value.Path)
            || value.Path.StartsWith(@"\\", StringComparison.Ordinal) || value.Path.IndexOf(':', 2) >= 0 || value.Path.Any(char.IsControl))
            throw new ArgumentException("A rule needs an absolute local folder path.");
        string path = StoragePathPolicy.Canonical(value.Path);
        if (path == System.IO.Path.GetPathRoot(path)) throw new ArgumentException("Choose a specific folder, not an entire drive.");
        foreach (var folder in new[] { Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ApplicationData })
        {
            string broad = Environment.GetFolderPath(folder);
            if (!string.IsNullOrWhiteSpace(broad) && path.Equals(StoragePathPolicy.Canonical(broad), StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Choose a specific folder, not an entire profile or application-data folder.");
        }
        string pattern = value.IncludePattern?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(pattern) || pattern.Length > 128 || pattern is "." or ".."
            || pattern.IndexOfAny(['/', '\\', ':', '\0', '"', '<', '>', '|']) >= 0 || value.IncludePattern!.Any(char.IsControl))
            throw new ArgumentException("Use a file-name pattern such as *.log; paths are not allowed in the pattern.");
        if (value.MinimumAgeDays is < 0 or > 3650) throw new ArgumentException("Minimum age must be from 0 to 3650 days.");
        return value with { Name = value.Name.Trim(), Path = path, IncludePattern = pattern };
    }
    private void LoadOnce()
    {
        if (loaded) return; loaded = true;
        try
        {
            CheckPath();
            if (File.Exists(CachePath))
            {
                using var input = new FileStream(CachePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (input.Length > MaximumFileBytes) throw new InvalidDataException("Rules file exceeds 256 KiB.");
                byte[] bytes = new byte[input.Length]; input.ReadExactly(bytes);
                var data = JsonSerializer.Deserialize<Envelope>(bytes);
                if (data?.Version != 1 || data.Rules == null || data.Rules.Count > MaximumRules) throw new InvalidDataException("Rules schema or count is unsupported.");
                var valid = data.Rules.Select(Validate).ToList();
                if (valid.Select(x => x.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != valid.Count) throw new InvalidDataException("Rule IDs are duplicated.");
                rules = valid; expectedHash = Convert.ToHexString(SHA256.HashData(bytes));
            }
            persistent = true;
        }
        catch (Exception error) when (StorageFailure(error)) { Fallback(error); }
    }
    private string? ExistingHash()
    {
        try
        {
            using var file = new FileStream(CachePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length > MaximumFileBytes) throw new InvalidDataException("Changed rules file exceeds the storage limit.");
            return Convert.ToHexString(SHA256.HashData(file));
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
    private void CheckPath()
    {
        if (Directory.Exists(CachePath)) throw new IOException("Rules path is a directory.");
        for (string? path = CachePath; path != null; path = System.IO.Path.GetDirectoryName(path))
            if ((File.Exists(path) || Directory.Exists(path)) && StoragePathPolicy.UnsafeAttributes(File.GetAttributes(path)))
                throw new IOException("Rules storage cannot use linked or cloud-placeholder paths.");
    }
    private void Fallback(Exception error)
    { persistent = false; notice = "Custom rules are session-only; the existing file was preserved (" + error.GetType().Name + ")."; }
    private static bool StorageFailure(Exception error) => error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidDataException or System.Security.SecurityException;
}
