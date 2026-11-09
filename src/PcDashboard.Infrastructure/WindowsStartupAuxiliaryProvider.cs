using System.Text.Json;
using System.Text.RegularExpressions;
using PcDashboard.Core;

namespace PcDashboard.Infrastructure;

public sealed record StartupAuxiliaryReport(IReadOnlyList<StartupEntry> Services, IReadOnlyList<StartupEntry> Tasks,
    DateTimeOffset CheckedUtc, bool Partial, string Status);

/// <summary>Manual bounded service/task inventory. These records never enter an editable registry plan.</summary>
public sealed class WindowsStartupAuxiliaryProvider
{
    private readonly SemaphoreSlim gate = new(1, 1);
    public async Task<StartupAuxiliaryReport> ReadAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var document = await ReadOnlyWindowsCommands.RunAsync(WindowsQuery.StartupAuxiliary, TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
            return Parse(document.RootElement);
        }
        finally { gate.Release(); }
    }
    public static StartupAuxiliaryReport Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("Items", out var items) || items.ValueKind != JsonValueKind.Array
            || !root.TryGetProperty("ServicesSucceeded", out var serviceResult) || serviceResult.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !root.TryGetProperty("TasksSucceeded", out var taskResult) || taskResult.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !DateTimeOffset.TryParse(ReadOnlyWindowsCommands.String(root, "CheckedUtc"), out var checkedUtc))
            throw new InvalidOperationException("Startup service/task inventory did not return verified scope and acquisition information.");
        bool servicesSucceeded = serviceResult.GetBoolean(), tasksSucceeded = taskResult.GetBoolean();
        bool partial = !servicesSucceeded || !tasksSucceeded || root.TryGetProperty("Truncated", out var truncated) && truncated.ValueKind == JsonValueKind.True;
        var services = new List<StartupEntry>(); var tasks = new List<StartupEntry>(); var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int invalid = 0, inspected = 0;
        foreach (var item in items.EnumerateArray())
        {
            if (++inspected > 2000) { partial = true; break; }
            if (item.ValueKind != JsonValueKind.Object) { invalid++; continue; }
            string kind = Text(item, "Kind"), id = Text(item, "Id"), name = Text(item, "Name");
            if (kind is not ("Service" or "Task") || id == "Unknown" || name == "Unknown" || id.Length > 4096 || name.Length > 4096)
            { invalid++; continue; }
            if (kind == "Service" && !servicesSucceeded || kind == "Task" && !tasksSucceeded) { invalid++; continue; }
            string stableId = (kind == "Service" ? "service:" : "task:") + id;
            if (!identities.Add(stableId)) { invalid++; continue; }
            string path = SafePaths(Text(item, "Executable"));
            string state = Text(item, "State");
            if (kind == "Service")
            {
                if (services.Count >= 1000) { partial = true; continue; }
                string start = Text(item, "StartMode");
                services.Add(new(stableId, name, path, "Not verified", "Machine service", "Service", state + " · start mode: " + start, "WMI Win32_Service · manual, read-only"));
            }
            else
            {
                if (tasks.Count >= 1000) { partial = true; continue; }
                string enabled = item.TryGetProperty("Enabled", out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? value.GetBoolean() ? "Enabled" : "Disabled" : "Enablement unknown";
                tasks.Add(new(stableId, name, path, "Not verified", "Scheduled task", "Task", enabled + " · " + state, "Task Scheduler Get-ScheduledTask · manual, read-only"));
            }
        }
        partial |= invalid > 0;
        string serviceStatus = servicesSucceeded ? $"{services.Count} service records observed" : "Services unavailable or access denied; no empty-inventory conclusion";
        string taskStatus = tasksSucceeded ? $"{tasks.Count} task records observed" : "Scheduled tasks unavailable or access denied; no empty-inventory conclusion";
        return new(services.OrderBy(x => x.Name).ToArray(), tasks.OrderBy(x => x.Name).ToArray(), checkedUtc, partial,
            serviceStatus + ". " + taskStatus + ". " + (partial ? "Partial coverage; some records were unavailable, invalid or beyond the cap. " : "Within the queried scope. ")
            + "These are read-only inventories, not recommendations. Not every service or scheduled task runs at sign-in. Arguments and task principals are not collected.");
    }
    private static string Text(JsonElement item, string property)
        => item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString()! : "Unknown";
    private static string SafePaths(string value)
    {
        if (value == "Unknown" || value.Length > 32768) return "Executable path unavailable";
        var result = new List<string>();
        foreach (string path in value.Split(" | ", StringSplitOptions.RemoveEmptyEntries).Take(8))
        {
            var match = Regex.Match(path, "^\\s*\"(?<path>[^\"]+)\"(?:\\s|$)|^\\s*(?<path>.+?\\.(?:exe|com|sys|dll|bat|cmd|ps1|vbs|js))(?:\\s|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
            if (match.Success && match.Groups["path"].Value.Length <= 4096) result.Add(match.Groups["path"].Value);
        }
        return result.Count == 0 ? "Executable path unavailable (non-executable action or unsupported path)" : string.Join(" | ", result.Distinct(StringComparer.OrdinalIgnoreCase));
    }
}
