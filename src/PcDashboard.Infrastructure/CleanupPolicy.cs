using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;

namespace PcDashboard.Infrastructure;

/// <summary>An immutable selected-target review artifact. Execution requires a separately issued, single-use approval.</summary>
public sealed class CleanupReviewPlan
{
    public string Root { get; }
    public IReadOnlyList<CleanupCandidate> Items { get; }
    public DateTimeOffset CreatedUtc { get; }
    public string Fingerprint { get; }
    private CleanupReviewPlan(string root, CleanupCandidate[] items)
    {
        Root = root;
        Items = new ReadOnlyCollection<CleanupCandidate>(items);
        CreatedUtc = DateTimeOffset.UtcNow;
        Fingerprint = ComputeFingerprint();
    }

    public static CleanupReviewPlan Create(StorageScanReport scan, IEnumerable<string> selectedPaths)
    {
        var selected = selectedPaths.Select(StoragePathPolicy.Canonical).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var items = scan.Candidates.Where(c => selected.Contains(StoragePathPolicy.Canonical(c.Path)))
            .Select(c => c with { Selected = true }).OrderBy(c => c.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        if (items.Length != selected.Count) throw new ArgumentException("Every selected target must belong to this scan. Rescan changed targets.");
        return new(scan.Root, items);
    }

    public IReadOnlyList<CleanupRevalidation> Revalidate(IEnumerable<string> protectedPaths)
    {
        if (ComputeFingerprint() != Fingerprint) throw new InvalidOperationException("The review plan has changed.");
        var policy = new StoragePathPolicy(Root, protectedPaths.Concat(StorageScanner.DefaultProtectedPaths()));
        var results = new List<CleanupRevalidation>();
        foreach (var candidate in Items)
        {
            try
            {
                if (!policy.Allows(candidate.Path, out var reason)) { results.Add(new(candidate.Path, false, reason)); continue; }
                var actual = StorageFileIdentity.Read(candidate.Path);
                if (!policy.Allows(actual.FinalPath, out reason)) { results.Add(new(candidate.Path, false, reason)); continue; }
                bool same = actual.Identity == candidate.Identity && actual.Length == candidate.Bytes &&
                    actual.CreationUtc == candidate.CreationUtc && actual.LastWriteUtc == candidate.LastWriteUtc &&
                    !StoragePathPolicy.UnsafeAttributes(actual.Attributes) && !actual.Attributes.HasFlag(FileAttributes.Directory);
                results.Add(new(candidate.Path, same, same ? "Unchanged metadata; a separate exact-plan approval is required before recycling." : "File identity, size, timestamps or type changed; skip target."));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            { results.Add(new(candidate.Path, false, "Target is inaccessible, locked or no longer exists; skip target.")); }
        }
        return results.AsReadOnly();
    }

    private string ComputeFingerprint()
    {
        string material = System.Text.Json.JsonSerializer.Serialize(new { Root, CreatedUtc, Items });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
    }
}

public sealed record CleanupRevalidation(string Path, bool Unchanged, string Result);
