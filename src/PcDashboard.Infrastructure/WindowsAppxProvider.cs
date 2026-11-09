using System.Text.Json;
using PcDashboard.Core;

namespace PcDashboard.Infrastructure;

public sealed class WindowsAppxProvider
{
    private readonly SemaphoreSlim gate = new(1, 1);
    public string LastStatus { get; private set; } = "Not checked";
    public async Task<IReadOnlyList<InstalledApp>> ReadAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var result = await ReadOnlyWindowsCommands.RunAsync(WindowsQuery.CurrentUserAppx, TimeSpan.FromSeconds(8), cancellationToken).ConfigureAwait(false);
            var apps = Parse(result.RootElement);
            LastStatus = $"{apps.Count} current-user Main Appx/MSIX packages. Framework/resource packages and other users are excluded.";
            return apps;
        }
        catch (Exception e) when (e is TimeoutException or InvalidOperationException or JsonException) { LastStatus = e.Message; throw; }
        finally { gate.Release(); }
    }
    public static IReadOnlyList<InstalledApp> Parse(JsonElement root)
    {
        if (!root.TryGetProperty("Items", out var items) || items.ValueKind != JsonValueKind.Array) throw new InvalidOperationException("Appx response has no verified item list.");
        var apps = new List<InstalledApp>();
        foreach (var item in items.EnumerateArray())
        {
            var id = ReadOnlyWindowsCommands.String(item, "PackageFullName");
            var name = ReadOnlyWindowsCommands.String(item, "Name");
            if (string.IsNullOrWhiteSpace(id) || id == "Unknown" || string.IsNullOrWhiteSpace(name) || name == "Unknown") throw new InvalidOperationException("Appx inventory contains an unidentified package; refresh before any action.");
            apps.Add(new("appx:" + id, name, ReadOnlyWindowsCommands.String(item, "Version"), ReadOnlyWindowsCommands.String(item, "Publisher"),
                ReadOnlyWindowsCommands.String(item, "Architecture"), "Current-user Appx/MSIX package API", null));
            if (apps.Count > 2000) throw new InvalidOperationException("Appx inventory exceeds the safe item limit.");
        }
        return apps.DistinctBy(x => x.Id).OrderBy(x => x.Name).ToArray();
    }
}
