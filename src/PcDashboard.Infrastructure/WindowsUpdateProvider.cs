using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using PcDashboard.Core;

namespace PcDashboard.Infrastructure;

public sealed class UpdateInventoryException(string message) : Exception(message);
public sealed record WingetInventoryParseResult(IReadOnlyList<UpdateCandidate> Candidates, int RejectedRows, bool ExplicitlyEmpty);

/// <summary>Manual-only WinGet inventory. These are the only commands this adapter can launch: --version and upgrade with no targets.</summary>
public sealed partial class WindowsUpdateProvider : IUpdateProvider
{
    private readonly SemaphoreSlim gate = new(1, 1);
    public string LastStatus { get; private set; } = "Not checked. Available versions require a manual check.";
    public DateTimeOffset? LastCheckedUtc { get; private set; }
    public string? WingetVersion { get; private set; }

    public async Task<IReadOnlyList<UpdateCandidate>> CheckAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            LastStatus = "Checking WinGet version…";
            var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "winget.exe");
            if (!File.Exists(executable)) throw new UpdateInventoryException("WinGet was not found. Install or repair Microsoft's App Installer yourself, then check again. No application mappings were inferred.");
            var version = await RunReadOnly(executable, ["--version"], TimeSpan.FromSeconds(8), cancellationToken).ConfigureAwait(false);
            if (version.ExitCode != 0) throw new UpdateInventoryException("WinGet could not report its version. Open App Installer to check its availability.");
            WingetVersion = Clean(version.Stdout).Trim();
            ValidateVersion(WingetVersion);
            LastStatus = "Checking available versions with WinGet…";
            var listing = await RunReadOnly(executable, ["upgrade", "--disable-interactivity"], TimeSpan.FromSeconds(60), cancellationToken).ConfigureAwait(false);
            var checkedAt = DateTimeOffset.UtcNow;
            var output = Clean(listing.Stdout + "\n" + listing.Stderr);
            if (output.Contains("source agreements", StringComparison.OrdinalIgnoreCase) || output.Contains("terms of agreement", StringComparison.OrdinalIgnoreCase))
                throw new UpdateInventoryException("A WinGet source requires your review of its agreements. Open WinGet manually to review them, then retry. This app did not accept them.");
            bool knownEmptyExit = unchecked((uint)listing.ExitCode) is 0x8A150014 or 0x8A15002B;
            if (listing.ExitCode != 0 && !(knownEmptyExit && IsExplicitEmpty(output) && !HasSourceProblem(output)))
                throw new UpdateInventoryException($"WinGet could not complete its check (exit 0x{unchecked((uint)listing.ExitCode):X8}). Check connectivity and package sources in WinGet, then retry. Prior results are not a new check.");
            var parsed = ParseDetailed(output, WingetVersion, checkedAt);
            LastCheckedUtc = checkedAt;
            LastStatus = parsed.RejectedRows > 0 || HasSourceProblem(output)
                ? $"Partial check: {parsed.Candidates.Count} confidently identified updates; {parsed.RejectedRows} truncated or unrecognized rows excluded. {(HasSourceProblem(output) ? "One or more sources reported a problem. " : "")}Architecture and restart behavior remain unknown."
                : parsed.Candidates.Count == 0
                    ? "WinGet reported no applicable upgrades in the checked sources. Unmapped, pinned, unavailable-source, and unknown-version applications may not be covered."
                    : $"{parsed.Candidates.Count} WinGet-matched updates. Architecture, app-in-use and restart behavior are not established; installation requires a separate reviewed adapter.";
            return parsed.Candidates;
        }
        catch (OperationCanceledException) { LastStatus = "Update check cancelled. No installer was started."; throw; }
        catch (UpdateInventoryException e) { LastStatus = e.Message; throw; }
        finally { gate.Release(); }
    }

    public static IReadOnlyList<UpdateCandidate> ParseWingetUpgradeTable(string output, string wingetVersion, DateTimeOffset checkedUtc) => ParseDetailed(output, wingetVersion, checkedUtc).Candidates;

    public static WingetInventoryParseResult ParseDetailed(string output, string wingetVersion, DateTimeOffset checkedUtc)
    {
        ValidateVersion(wingetVersion);
        output = Clean(output);
        var lines = output.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
        var candidates = new List<UpdateCandidate>();
        int rejected = 0;
        int[]? columns = null;
        bool foundHeader = false;
        foreach (var line in lines)
        {
            var header = HeaderRegex().Match(line);
            if (header.Success)
            {
                columns = new[] { header.Groups["name"].Index, header.Groups["id"].Index, header.Groups["version"].Index,
                    header.Groups["available"].Index, header.Groups["source"].Index };
                foundHeader = true; continue;
            }
            if (columns == null || string.IsNullOrWhiteSpace(line) || line.Trim().All(ch => ch == '-')) continue;
            if (FooterRegex().IsMatch(line.Trim()) || line.StartsWith("The following packages", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("The following upgrades", StringComparison.OrdinalIgnoreCase)) { columns = null; continue; }
            if (line.Length <= columns[4]) { rejected++; continue; }
            string Field(int index) => (index == 4 ? line[columns[index]..] : line[columns[index]..Math.Min(columns[index + 1], line.Length)]).Trim();
            var name = Field(0); var id = Field(1); var installed = Field(2); var available = Field(3); var source = Field(4);
            if (name.Length == 0 || !IdentifierRegex().IsMatch(id) || !VersionTokenRegex().IsMatch(installed) || !VersionTokenRegex().IsMatch(available)
                || !IdentifierRegex().IsMatch(source) || IsTruncated(id) || IsTruncated(installed) || IsTruncated(available) || IsTruncated(source)
                || string.Equals(available, "Unknown", StringComparison.OrdinalIgnoreCase)) { rejected++; continue; }
            // A name may be truncated visually; package ID and versions must be exact. No registry name matching is guessed.
            candidates.Add(new(id, name, installed, available, "WinGet / " + source, "Unknown", checkedUtc,
                RestartControlled: false, MajorChange: MajorChanged(installed, available), AppInUse: false));
        }
        if (!foundHeader)
        {
            if (IsExplicitEmpty(output)) return new([], 0, true);
            throw new UpdateInventoryException("This WinGet output format or display language is not supported. No zero-update conclusion was made. Use WinGet directly for this check.");
        }
        if (candidates.Count == 0 && rejected > 0)
            throw new UpdateInventoryException("WinGet returned rows whose exact package IDs or versions could not be verified. No executable update plan was created.");
        if (candidates.Count == 0 && !IsExplicitEmpty(output))
            throw new UpdateInventoryException("WinGet returned a table without verifiable rows or an explicit no-updates result. The check is incomplete; no zero-update conclusion was made.");
        return new(candidates.DistinctBy(x => (x.Source, x.Id)).ToArray(), rejected, false);
    }

    internal static void ValidateVersion(string version)
    {
        var match = Regex.Match(version.Trim(), @"^v?(\d+)\.(\d+)\.(\d+)(?:\.\d+)?$");
        if (!match.Success || match.Groups[1].Value != "1" || !int.TryParse(match.Groups[2].Value, out var minor) || minor is < 6 or > 29)
            throw new UpdateInventoryException("This WinGet version is outside the validated 1.6–1.29 CLI range. Use WinGet directly until this adapter is updated.");
    }
    private static bool MajorChanged(string installed, string available)
    {
        static int? Major(string text) => int.TryParse(Regex.Match(text, @"^[vV]?(\d+)").Groups[1].Value, out var value) ? value : null;
        return Major(installed) is int before && Major(available) is int after && before != after;
    }
    private static bool IsExplicitEmpty(string output) => output.Split('\n').Any(line =>
        line.Trim().Equals("No installed package found matching input criteria.", StringComparison.Ordinal)
        || line.Trim().Equals("No available upgrade found.", StringComparison.Ordinal));
    private static bool IsTruncated(string text) => text.Contains('…') || text.Contains("...", StringComparison.Ordinal);
    private static bool HasSourceProblem(string text) => text.Contains("Failed when searching source", StringComparison.OrdinalIgnoreCase)
        || text.Contains("Failed in attempting to update the source", StringComparison.OrdinalIgnoreCase)
        || text.Contains("Failed to open the source", StringComparison.OrdinalIgnoreCase);
    internal static string Clean(string text)
    {
        text = Regex.Replace(text, @"\x1B\][^\x07]*(?:\x07|\x1B\\)", "");
        text = Regex.Replace(text, @"\x1B\[[0-?]*[ -/]*[@-~]", "");
        return Regex.Replace(text, @"[\x00-\x08\x0B\x0C\x0E-\x1F]", "").Replace("\r\n", "\n").Replace('\r', '\n');
    }

    internal sealed record CliResult(int ExitCode, string Stdout, string Stderr);
    internal static async Task<CliResult> RunReadOnly(string executable, string[] arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = start };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); deadline.CancelAfter(timeout);
        try
        {
            if (!process.Start()) throw new UpdateInventoryException("WinGet could not start. Check that App Installer is available.");
            process.StandardInput.Close();
            var stdout = ReadBounded(process.StandardOutput, deadline.Token);
            var stderr = ReadBounded(process.StandardError, deadline.Token);
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            return new(process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            if (cancellationToken.IsCancellationRequested) throw;
            throw new UpdateInventoryException("WinGet's read-only check timed out. Check connectivity and retry; no installer was started.");
        }
        catch (Win32Exception e) when (e.NativeErrorCode is 2 or 3 or 5 or 1920)
        { throw new UpdateInventoryException("WinGet is missing or inaccessible to this user. Open App Installer or run the dashboard from your normal desktop, then retry."); }
    }
    private static async Task<string> ReadBounded(StreamReader reader, CancellationToken token)
    {
        var output = new StringBuilder(); var buffer = new char[4096];
        while (true)
        {
            int count = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (count == 0) return output.ToString();
            if (output.Length + count > 1024 * 1024) throw new UpdateInventoryException("WinGet output exceeded the safe inventory limit. Use WinGet directly to inspect this source.");
            output.Append(buffer, 0, count);
        }
    }
    [GeneratedRegex(@"^\s*(?<name>Name)\s+(?<id>Id)\s+(?<version>Version)\s+(?<available>Available)\s+(?<source>Source)\s*$", RegexOptions.CultureInvariant)] private static partial Regex HeaderRegex();
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._+\-]{0,199}$", RegexOptions.CultureInvariant)] private static partial Regex IdentifierRegex();
    [GeneratedRegex(@"^[A-Za-z0-9<>=][A-Za-z0-9._+\-<>=]{0,99}$", RegexOptions.CultureInvariant)] private static partial Regex VersionTokenRegex();
    [GeneratedRegex(@"^(?:\d+\s+upgrades?\s+available\.?|\d+\s+package\(s\).*)$", RegexOptions.CultureInvariant)] private static partial Regex FooterRegex();
}
