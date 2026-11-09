using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PcDashboard.Core;

namespace PcDashboard.Infrastructure;

public enum BrowserCookieFamily { Chromium, Firefox }
public enum BrowserCookieRange { AllTime, LastHour, Last24Hours, Last7Days, Last4Weeks }
public sealed record BrowserCookieSource(string Id, string Label, BrowserCookieFamily Family, string DatabasePath, CleanupCategory GuardCategory);
public sealed record BrowserCookieOptions(BrowserCookieRange Range, IReadOnlyList<string> KeepDomains);
public sealed record BrowserCookieAnalysisSummary(int TotalCookies, int SelectedCookies, int KeptByDomain, int OutsideTimeRange,
    int UnsupportedCookies, DateTimeOffset CheckedUtc, DateTimeOffset? CreatedSinceUtc, string Detail);
public sealed record BrowserCookieAnalysis(bool Supported, string Detail, BrowserCookiePlan? Plan);
public sealed record BrowserCookieOutcome(string Status, string Detail, int DeletedCookies, int PreservedCookies);

/// <summary>Contains hashes and row identifiers privately; cookie names, domains and values never leave the analysis adapter.</summary>
public sealed class BrowserCookiePlan
{
    public BrowserCookieSource Source { get; }
    public BrowserCookieOptions Options { get; }
    public BrowserCookieAnalysisSummary Summary { get; }
    public string Fingerprint { get; }
    internal object Owner { get; }
    internal long CreatedTicks { get; }
    internal BrowserPrivacyFileSnapshot Files { get; }
    internal BrowserPrivacySqlite.Schema Schema { get; }
    internal BrowserPrivacySqlite.Rows Rows { get; }
    internal IReadOnlyList<string> Protection { get; }
    internal BrowserCookiePlan(object owner, IClock clock, BrowserCookieSource source, BrowserCookieOptions options, BrowserCookieAnalysisSummary summary,
        BrowserPrivacyFileSnapshot files, BrowserPrivacySqlite.Schema schema, BrowserPrivacySqlite.Rows rows, IReadOnlyList<string> protection)
    {
        Owner = owner; CreatedTicks = clock.Timestamp; Source = source; Options = options; Summary = summary;
        Files = files; Schema = schema; Rows = rows; Protection = protection;
        Fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { source, options, summary,
            DatabaseIdentity = files.Database.Identity, schema.Fingerprint, Selected = rows.Selected.Order(), RowHashes = rows.All, Protection = protection }))));
    }
}
public sealed class BrowserCookieApproval
{
    private readonly BrowserCookiePlan plan; private int consumed;
    internal BrowserCookieApproval(BrowserCookiePlan plan) => this.plan = plan;
    internal bool Consume(BrowserCookiePlan proposed, IClock clock) => ReferenceEquals(plan, proposed)
        && clock.Elapsed(plan.CreatedTicks, clock.Timestamp) is var elapsed && elapsed >= TimeSpan.Zero && elapsed < TimeSpan.FromMinutes(10)
        && Interlocked.Exchange(ref consumed, 1) == 0;
}

/// <summary>Only exact supported cookie tables are changed, inside one SQLite transaction. No whole-file fallback, decryption or VACUUM.</summary>
public sealed class BrowserPrivacyManager(ICleanupProcessGuard guard, IClock? clock = null)
{
    public const int MaximumCookies = 50000;
    public const long MaximumDatabaseBytes = 128L * 1024 * 1024;
    private readonly object owner = new();
    private readonly IClock clock = clock ?? new SystemClock();
    private readonly SemaphoreSlim operation = new(1, 1);
    public async Task<BrowserCookieAnalysis> AnalyzeAsync(BrowserCookieSource source, BrowserCookieOptions options, CancellationToken cancellationToken,
        IEnumerable<string>? protectedPaths = null)
    {
        if (!await operation.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return new(false, "Another cookie operation is still running.", null);
        try
        {
            var exact = ValidateSource(source); var normalized = NormalizeOptions(options); var protection = FreezeProtection(protectedPaths);
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); bounded.CancelAfter(TimeSpan.FromSeconds(20));
            return await Task.Run(async () =>
            {
                await RequireClosed(exact, bounded.Token).ConfigureAwait(false);
                using var pinned = new BrowserPrivacyFiles(exact.DatabasePath, writable: false, protection);
                using var database = new BrowserPrivacySqlite(exact.DatabasePath, readOnly: true, bounded.Token);
                pinned.VerifySqliteHandle(database.NativeIdentity(), unchanged: true);
                var schema = database.ValidateSchema(exact.Family, exact.GuardCategory.ApplicationKey);
                DateTimeOffset now = this.clock.UtcNow.ToUniversalTime(), sinceValue = now - Duration(normalized.Range);
                DateTimeOffset? since = normalized.Range == BrowserCookieRange.AllTime ? null : sinceValue;
                var rows = database.ReadRows(schema, exact.Family, normalized, now, since);
                pinned.VerifyInitialSnapshot(pinned.Snapshot, protection);
                await RequireClosed(exact, bounded.Token).ConfigureAwait(false);
                string detail = $"Supported {exact.Family} cookie schema {schema.Version}{(schema.EdgeMetadataVariant ? " (exact Edge metadata variant)" : "")}. Exact selected records only; kept and other records are preserved. Cookie removal may sign you out. Creation time determines the range; browser sync or later visits can recreate cookies. Database size may not shrink.";
                var summary = new BrowserCookieAnalysisSummary(rows.All.Count, rows.Selected.Count, rows.Kept, rows.Outside, rows.Unsupported, now, since, detail);
                return new BrowserCookieAnalysis(true, detail, new(owner, this.clock, exact, normalized, summary, pinned.Snapshot, schema, rows, protection));
            }, bounded.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return new(false, cancellationToken.IsCancellationRequested ? "Cookie analysis cancelled; no records changed." : "Cookie analysis exceeded its 20-second bound; no records changed.", null); }
        catch (Exception error) when (ExpectedFailure(error)) { return new(false, SafeError(error), null); }
        finally { operation.Release(); }
    }
    public BrowserCookieApproval Approve(BrowserCookiePlan plan)
    {
        if (!ReferenceEquals(plan.Owner, owner) || this.clock.Elapsed(plan.CreatedTicks, this.clock.Timestamp) is var elapsed && (elapsed < TimeSpan.Zero || elapsed >= TimeSpan.FromMinutes(10)))
            throw new InvalidOperationException("This cookie analysis belongs to another session or has expired. Analyze again.");
        return new(plan);
    }
    public async Task<BrowserCookieOutcome> ExecuteAsync(BrowserCookiePlan plan, BrowserCookieApproval approval, CancellationToken cancellationToken,
        IEnumerable<string>? currentProtectedPaths = null)
    {
        if (!await operation.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return new("Held", "Another cookie operation is still running.", 0, plan.Summary.TotalCookies);
        try
        {
            if (!ReferenceEquals(plan.Owner, owner) || !approval.Consume(plan, this.clock)) return new("Held", "Cookie approval is expired, changed or already used; analyze and review again.", 0, plan.Summary.TotalCookies);
            var protection = FreezeProtection(plan.Protection.Concat(currentProtectedPaths ?? []));
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); bounded.CancelAfter(TimeSpan.FromSeconds(20));
            return await Task.Run(() => ExecuteCoreAsync(plan, protection, bounded.Token, cancellationToken), CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return new("Cancelled", "Cookie cleanup cancelled before a transaction started.", 0, plan.Summary.TotalCookies); }
        catch (Exception error) when (ExpectedFailure(error)) { return new("Held", SafeError(error), 0, plan.Summary.TotalCookies); }
        finally { operation.Release(); }
    }
    private async Task<BrowserCookieOutcome> ExecuteCoreAsync(BrowserCookiePlan plan, IReadOnlyList<string> protection, CancellationToken ct, CancellationToken userCancellation)
    {
        BrowserPrivacySqlite? database = null; BrowserPrivacyFiles? pinned = null;
        bool committed = false, began = false, commitAttempted = false;
        try
        {
            ct.ThrowIfCancellationRequested(); await RequireClosed(plan.Source, ct).ConfigureAwait(false);
            pinned = new BrowserPrivacyFiles(plan.Source.DatabasePath, writable: true, protection);
            if (!pinned.Snapshot.SameAs(plan.Files)) throw new InvalidOperationException("Cookie database or sidecar state changed after analysis; analyze again.");
            database = new BrowserPrivacySqlite(plan.Source.DatabasePath, readOnly: false, ct);
            pinned.VerifySqliteHandle(database.NativeIdentity(), unchanged: true);
            string journalMode = database.JournalMode();
            if (journalMode is not ("wal" or "delete" or "truncate" or "persist")) throw new InvalidOperationException("Cookie database journaling mode is unsupported.");
            if (plan.Files.EmptyJournal != null && journalMode == "wal") throw new InvalidOperationException("A WAL-mode cookie database has an unexpected rollback journal; let the browser resolve it before cleanup.");
            // This connection-local rollback mode reuses Chromium's preexisting empty TRUNCATE journal while its native identity stays pinned.
            // WAL databases stay WAL; the adapter never switches between WAL and rollback formats.
            if (plan.Files.EmptyJournal != null) database.Execute("PRAGMA journal_mode=TRUNCATE;");
            database.Execute("PRAGMA synchronous=FULL; BEGIN IMMEDIATE;"); began = true;
            pinned.VerifyTransactionPaths(protection); pinned.VerifySqliteHandle(database.NativeIdentity(), unchanged: true);
            var schema = database.ValidateSchema(plan.Source.Family, plan.Source.GuardCategory.ApplicationKey);
            if (schema.Fingerprint != plan.Schema.Fingerprint) throw new InvalidOperationException("Cookie schema changed after analysis; analyze again.");
            var current = database.ReadRows(schema, plan.Source.Family, plan.Options, plan.Summary.CheckedUtc, plan.Summary.CreatedSinceUtc);
            if (!SameRows(current.All, plan.Rows.All) || !current.Selected.SetEquals(plan.Rows.Selected)) throw new InvalidOperationException("Cookie records changed after analysis; the reviewed transaction was not applied.");
            await RequireClosed(plan.Source, ct).ConfigureAwait(false);
            if (plan.Rows.Selected.Count == 0)
            {
                database.Rollback(); began = false;
                return new("NoChange", "No cookie records match this reviewed selection. All records were preserved.", 0, plan.Summary.TotalCookies);
            }
            database.DeleteRows(schema, plan.Rows.Selected);
            var remaining = database.ReadRows(schema, plan.Source.Family, plan.Options, plan.Summary.CheckedUtc, plan.Summary.CreatedSinceUtc);
            var expected = plan.Rows.All.Where(x => !plan.Rows.Selected.Contains(x.Key)).ToArray();
            if (!remaining.All.SequenceEqual(expected)) throw new InvalidOperationException("Kept or unselected cookie records did not match after the tentative deletion; rolling back.");
            pinned.VerifyTransactionPaths(protection); pinned.VerifySqliteHandle(database.NativeIdentity(), unchanged: false);
            await RequireClosed(plan.Source, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            // Commit is the short noncancellable boundary. Cancellation after a durable commit must not falsely report that nothing changed.
            database.PrepareCommit(); commitAttempted = true; database.Execute("COMMIT;"); committed = true; began = false;
            database.Dispose(); database = null;
            using var verificationDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var verify = new BrowserPrivacySqlite(plan.Source.DatabasePath, readOnly: false, verificationDeadline.Token);
            pinned.VerifySqliteHandle(verify.NativeIdentity(), unchanged: false);
            var verifiedSchema = verify.ValidateSchema(plan.Source.Family, plan.Source.GuardCategory.ApplicationKey);
            var verified = verify.ReadRows(verifiedSchema, plan.Source.Family, plan.Options, plan.Summary.CheckedUtc, plan.Summary.CreatedSinceUtc);
            if (verifiedSchema.Fingerprint != plan.Schema.Fingerprint || !verified.All.SequenceEqual(expected))
                return new("Unverified", "The cookie transaction committed, but reopened verification differed. Do not retry the old plan; inspect the browser and analyze again.", plan.Rows.Selected.Count, verified.All.Count);
            return new("Completed", "The exact selected cookie records were removed transactionally and verified after reopening. Kept and unselected records are unchanged. No database compaction or freed-space claim is made.", plan.Rows.Selected.Count, verified.All.Count);
        }
        catch (Exception error) when (ExpectedFailure(error) || error is OperationCanceledException)
        {
            if (committed) return new("Unverified", "The cookie transaction committed, but reopened verification could not complete. Analyze again before further action.", plan.Rows.Selected.Count, plan.Summary.TotalCookies - plan.Rows.Selected.Count);
            bool rolledBack = true;
            if (database != null && began)
            {
                try { if (database.InTransaction) database.Rollback(); else if (commitAttempted) rolledBack = false; }
                catch { rolledBack = false; }
            }
            if (!rolledBack) return new("Unverified", "SQLite could not confirm rollback or commit state. Inspect this profile and analyze again; the old plan cannot be reused.", 0, 0);
            if (error is OperationCanceledException) return new("Cancelled", userCancellation.IsCancellationRequested ? "Cookie cleanup cancelled; the transaction rolled back and no selected records were removed." : "Cookie cleanup reached its time bound; the transaction rolled back.", 0, plan.Summary.TotalCookies);
            return new("Held", SafeError(error) + (began ? " The transaction rolled back; no selected records were removed." : " No cookie records were changed."), 0, plan.Summary.TotalCookies);
        }
        finally { database?.Dispose(); pinned?.Dispose(); }
    }
    public static BrowserCookieOptions NormalizeOptions(BrowserCookieOptions options)
    {
        if (options == null || !Enum.IsDefined(options.Range) || options.KeepDomains == null || options.KeepDomains.Count > 256)
            throw new ArgumentException("Choose a supported creation-time range and at most 256 domains to keep.");
        var domains = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string entry in options.KeepDomains)
        {
            if (!TryNormalizeHost(entry?.Trim() ?? "", out var normalized)) throw new ArgumentException("Keep entries must be host names or IP addresses, without URLs, paths, ports or wildcards.");
            domains.Add(normalized);
        }
        return new(options.Range, Array.AsReadOnly(domains.ToArray()));
    }
    internal static bool TryNormalizeHost(string value, out string host)
    {
        host = "";
        if (string.IsNullOrWhiteSpace(value) || value.Length > 253 || value.Any(char.IsControl) || value.Any(char.IsWhiteSpace)) return false;
        if (value.StartsWith('.')) value = value[1..];
        if (value.EndsWith('.')) value = value[..^1];
        if (IPAddress.TryParse(value, out var address)) { host = address.ToString().ToLowerInvariant(); return true; }
        if (value.Contains(':') || value.Contains('/') || value.Contains('\\') || value.Contains('*') || value.Contains('@')) return false;
        try { host = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(value).ToLowerInvariant(); }
        catch (ArgumentException) { return false; }
        return host.Length is > 0 and <= 253 && host.Split('.').All(label => label.Length is > 0 and <= 63 && label[0] != '-' && label[^1] != '-'
            && label.All(character => char.IsAsciiLetterOrDigit(character) || character == '-'));
    }
    private static BrowserCookieSource ValidateSource(BrowserCookieSource source)
    {
        if (source == null || !Enum.IsDefined(source.Family) || string.IsNullOrWhiteSpace(source.Id) || source.Id.Length > 200
            || string.IsNullOrWhiteSpace(source.Label) || source.Label.Length > 240 || source.Label.Any(char.IsControl)) throw new ArgumentException("A recognized exact browser cookie source is required.");
        string path = BrowserProfilePaths.LocalPath(source.DatabasePath);
        string expected = source.Family == BrowserCookieFamily.Chromium ? "Cookies" : "cookies.sqlite";
        var category = source.GuardCategory;
        string[] keys = source.Family == BrowserCookieFamily.Chromium ? ["chrome", "edge", "brave", "opera"] : ["firefox"];
        if (!Path.GetFileName(path).Equals(expected, StringComparison.Ordinal) || category == null || category.Kind != CleanupCategoryKind.BrowsingData
            || !category.RequiresClosedApplications || !keys.Contains(category.ApplicationKey, StringComparer.Ordinal) || category.Targets == null
            || category.Targets.Count is 0 or > 8 || category.Targets.Any(target => target == null || !target.ExactFile || target.Recursive || target.IncludePattern != "*"))
            throw new ArgumentException("Cookie cleanup requires an exact built-in browser cookie database and its closed-application guard.");
        var targets = category.Targets.Select(target => target with { Path = BrowserProfilePaths.LocalPath(target.Path) }).ToArray();
        if (!targets.Any(target => target.Path.Equals(path, StringComparison.OrdinalIgnoreCase))) throw new ArgumentException("The selected database is outside its reviewed cookie category.");
        string profile = Path.GetDirectoryName(path)!;
        if (source.Family == BrowserCookieFamily.Chromium && Path.GetFileName(profile).Equals("Network", StringComparison.OrdinalIgnoreCase)) profile = Path.GetDirectoryName(profile)!;
        string marker = Path.Combine(profile, source.Family == BrowserCookieFamily.Chromium ? "Preferences" : "prefs.js");
        if (!WindowsCleanupCategoryProvider.OrdinaryFile(marker)) throw new InvalidOperationException("The recognized browser profile marker is missing or unsafe.");
        return source with { DatabasePath = path, GuardCategory = category with { Targets = Array.AsReadOnly(targets) } };
    }
    private async Task RequireClosed(BrowserCookieSource source, CancellationToken ct)
    {
        var result = await guard.CheckAsync(source.GuardCategory, ct).WaitAsync(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        if (!result.Safe) throw new InvalidOperationException("Close the browser and its background processes before cookie analysis or cleanup. " + result.Detail);
    }
    private static IReadOnlyList<string> FreezeProtection(IEnumerable<string>? paths)
    {
        var supplied = (paths ?? []).Take(257).ToArray();
        if (supplied.Length > 256) throw new ArgumentException("Protected path list exceeds its 256-entry bound; no entries were discarded.");
        var result = supplied.Select(BrowserProfilePaths.LocalPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return Array.AsReadOnly(result);
    }
    private static TimeSpan Duration(BrowserCookieRange range) => range switch
    {
        BrowserCookieRange.AllTime => TimeSpan.Zero, BrowserCookieRange.LastHour => TimeSpan.FromHours(1), BrowserCookieRange.Last24Hours => TimeSpan.FromDays(1),
        BrowserCookieRange.Last7Days => TimeSpan.FromDays(7), BrowserCookieRange.Last4Weeks => TimeSpan.FromDays(28), _ => throw new ArgumentException("Unsupported cookie creation-time range.")
    };
    private static bool SameRows(SortedDictionary<long, string> first, SortedDictionary<long, string> second) => first.Count == second.Count && first.SequenceEqual(second);
    private static bool ExpectedFailure(Exception error) => error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException
        or Win32Exception or NotSupportedException or TimeoutException or System.Security.SecurityException;
    private static string SafeError(Exception error) => error is Win32Exception native ? "The exact cookie database/ancestor lease is unavailable (Windows error " + native.NativeErrorCode + ")."
        : error is IOException or UnauthorizedAccessException ? "Cookie database access failed; no cookie values or personal paths are included in this report."
        : error.Message.Length <= 900 ? error.Message : error.Message[..900];
}
