using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using PcDashboard.Core;
using PcDashboard.Infrastructure;

string requested = Argument("--browser") ?? "Chrome";
string reportPath = Path.GetFullPath(Argument("--report") ?? "docs/browser-cookie-native-acceptance.json");
if (requested is not ("Chrome" or "Edge")) throw new ArgumentException("Choose Chrome or Edge; arbitrary executable paths are not accepted.");
string root = Path.Combine(Path.GetTempPath(), "PcDashboardNativeCookie-" + Guid.NewGuid().ToString("N"));
string data = Path.Combine(root, "User Data"), profile = Path.Combine(data, "Default"), cookiePath = Path.Combine(profile, "Network", "Cookies");
var checks = new List<CheckResult>(); var browsers = new List<OwnedBrowser>();
string stage = "Setup", browserVersion = "", executableHash = "", executable = "";
SchemaEvidence? generatedSchema = null;
string[] preservedProfileFiles = [];
bool allExited = false, rootRemoved = false; DateTimeOffset started = DateTimeOffset.UtcNow;
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
try
{
    EnsureGeneratedRoot(root); Directory.CreateDirectory(root);
    string[] candidates = requested == "Chrome" ? [@"C:\Program Files\Google\Chrome\Application\chrome.exe", @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Google\Chrome\Application\chrome.exe")]
        : [@"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe", @"C:\Program Files\Microsoft\Edge\Application\msedge.exe"];
    executable = candidates.FirstOrDefault(File.Exists) ?? throw new InvalidOperationException("The selected supported browser is not installed in a recognized location.");
    var signed = WindowsExecutableTrust.Read(executable);
    bool correct = requested == "Chrome" ? signed.ProductName == "Google Chrome" && signed.OriginalFilename.Equals("chrome.exe", StringComparison.OrdinalIgnoreCase) && WindowsExecutableTrust.PublisherMatches(signed, "Google LLC")
        : signed.ProductName == "Microsoft Edge" && signed.OriginalFilename.Equals("msedge.exe", StringComparison.OrdinalIgnoreCase) && WindowsExecutableTrust.PublisherMatches(signed, "Microsoft Corporation");
    Assert("Installed browser signature and exact product verified", correct); executableHash = signed.Sha256;
    await using var server = new FixtureServer();
    stage = "First isolated browser launch";
    var first = new OwnedBrowser(executable, data); browsers.Add(first); await first.ConnectAsync(data, deadline.Token); browserVersion = first.ProductVersion;
    Assert("Generated browser PID belongs to the suspended-assigned job and exact profile", first.BrowserPid > 0);
    string page = await first.CreatePageAsync(deadline.Token);
    foreach (string host in FixtureServer.Hosts)
    {
        await first.NavigateAsync(page, server.Url(host, "/bootstrap"), deadline.Token);
        Assert("Generated persistent session established: " + HostRole(host), await first.EvaluateAsync(page, "document.body.dataset.auth", deadline.Token) == "yes");
        await first.EvaluateAsync(page, "localStorage.setItem('pcdashboard_sentinel', 'generated_local_storage'); 'stored'", deadline.Token);
    }
    var category = new CleanupCategory("native-acceptance.cookies", "Browsers", "Generated acceptance cookies", "Generated profile only", "Generated session removal",
        CleanupCategoryKind.BrowsingData, Array.AsReadOnly(new[] { "-journal", "-wal", "-shm", "" }.Select(suffix => new CleanupTarget(cookiePath + suffix, false, true)).ToArray()), TimeSpan.Zero, true, requested == "Chrome" ? "chrome" : "edge");
    var source = new BrowserCookieSource("native-acceptance.cookies", "Generated acceptance browser", BrowserCookieFamily.Chromium, cookiePath, category);
    var fixtureGuard = new FixtureGuard(cookiePath, browsers); var manager = new BrowserPrivacyManager(fixtureGuard);
    var running = await manager.AnalyzeAsync(source, new(BrowserCookieRange.LastHour, ["keep.pcdashboard.test"]), deadline.Token);
    Assert("Active owned browser blocks analysis", !running.Supported);
    stage = "Graceful first browser close"; await first.CloseGracefullyAsync(deadline.Token);
    Assert("First browser and all owned children exited gracefully", first.GracefulExit && first.ActiveProcesses == 0);
    Assert("Browser created its own cookie database", File.Exists(cookiePath));
    generatedSchema = SchemaEvidence.Read(cookiePath);
    var retained = new[] { Path.Combine(profile, "History"), Path.Combine(profile, "Preferences"), Path.Combine(profile, "Login Data"), Path.Combine(data, "Local State") }
        .Where(File.Exists).ToDictionary(path => path, FileHash, StringComparer.OrdinalIgnoreCase);
    preservedProfileFiles = retained.Keys.Select(Path.GetFileName).Cast<string>().Order(StringComparer.Ordinal).ToArray();
    Assert("Native unrelated profile data exists for preservation checks", retained.ContainsKey(Path.Combine(profile, "History")) && retained.Count >= 3);
    stage = "Native cookie time range";
    var future = new BrowserPrivacyManager(fixtureGuard, new OffsetClock(TimeSpan.FromHours(2)));
    var outside = await future.AnalyzeAsync(source, new(BrowserCookieRange.LastHour, []), deadline.Token);
    Assert("Native cookies outside the injected future-clock range are preserved", outside.Supported && outside.Plan!.Summary.TotalCookies == 3 && outside.Plan.Summary.SelectedCookies == 0 && outside.Plan.Summary.OutsideTimeRange == 3,
        outside.Supported ? $"Generated record totals: {outside.Plan!.Summary.TotalCookies}; selected: {outside.Plan.Summary.SelectedCookies}; outside range: {outside.Plan.Summary.OutsideTimeRange}." : outside.Detail);
    string beforeNoOp = FileHash(cookiePath);
    var unchanged = await future.ExecuteAsync(outside.Plan!, future.Approve(outside.Plan!), deadline.Token);
    Assert("Reviewed zero-selection transaction preserves the native database", unchanged.Status == "NoChange" && FileHash(cookiePath) == beforeNoOp);
    stage = "Native selective cookie transaction";
    var analysis = await manager.AnalyzeAsync(source, new(BrowserCookieRange.LastHour, ["keep.pcdashboard.test"]), deadline.Token);
    if (!analysis.Supported || analysis.Plan == null) throw new InvalidOperationException("Production cookie analysis held the generated browser database: " + analysis.Detail);
    Assert("Browser-created rows match exact domain and time selection", analysis.Plan.Summary.TotalCookies == 3 && analysis.Plan.Summary.SelectedCookies == 1 && analysis.Plan.Summary.KeptByDomain == 2);
    var approval = manager.Approve(analysis.Plan);
    var outcome = await manager.ExecuteAsync(analysis.Plan, approval, deadline.Token);
    Assert("Production native transaction deletes one generated session and preserves two", outcome.Status == "Completed" && outcome.DeletedCookies == 1 && outcome.PreservedCookies == 2, outcome.Detail);
    Assert("Existing unrelated profile files remain byte-identical before relaunch", retained.All(pair => FileHash(pair.Key) == pair.Value));
    Assert("Old native approval cannot be replayed", (await manager.ExecuteAsync(analysis.Plan, approval, deadline.Token)).Status == "Held");
    stage = "Relaunch and browser-native verification";
    var second = new OwnedBrowser(executable, data); browsers.Add(second); await second.ConnectAsync(data, deadline.Token);
    string verifyPage = await second.CreatePageAsync(deadline.Token);
    foreach (string host in FixtureServer.Hosts)
    {
        await second.NavigateAsync(verifyPage, server.Url(host, "/verify"), deadline.Token);
        string expectedAuth = host == "remove.pcdashboard.test" ? "no" : "yes";
        Assert("Relaunched browser session state: " + HostRole(host), await second.EvaluateAsync(verifyPage, "document.body.dataset.auth", deadline.Token) == expectedAuth);
        Assert("Relaunched browser retains localStorage: " + HostRole(host), await second.EvaluateAsync(verifyPage, "localStorage.getItem('pcdashboard_sentinel')", deadline.Token) == "generated_local_storage");
    }
    await second.CloseGracefullyAsync(deadline.Token);
    Assert("Second browser and all owned children exited gracefully", second.GracefulExit && second.ActiveProcesses == 0);
    Assert("Generated pages were served by the loopback HTTP fixture", server.Requests >= 6);
}
catch (Exception error)
{
    string detail = error.Message.Replace(root, "<generated fixture>", StringComparison.OrdinalIgnoreCase);
    if (executable.Length > 0) detail = detail.Replace(executable, "<verified browser executable>", StringComparison.OrdinalIgnoreCase);
    detail = detail.Replace(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "<user profile>", StringComparison.OrdinalIgnoreCase);
    checks.Add(new(stage, false, error.GetType().Name + ": " + detail));
}
finally
{
    allExited = true;
    foreach (var browser in browsers) allExited &= await browser.StopFailedFixtureAsync();
    bool forced = OwnedBrowser.ForcedTerminationCount > 0;
    checks.Add(new("All generated processes exited; no forced termination needed", allExited && !forced, forced ? "Only the generated contained job required failure cleanup; native acceptance is failed." : "No existing browser was signaled or closed."));
    foreach (var browser in browsers) browser.Dispose();
    try
    {
        if (allExited && Directory.Exists(root)) { EnsureGeneratedRoot(root); VerifyNoReparseEntries(root); Directory.Delete(root, recursive: true); }
        rootRemoved = !Directory.Exists(root);
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
    { checks.Add(new("Generated profile cleanup", false, error.GetType().Name + ": generated test files were retained; no other path was touched.")); }
    checks.Add(new("Generated profile removed after every owned process exited", allExited && rootRemoved, "Only the harness-created temporary root can be removed."));
    Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
    var report = new
    {
        StartedUtc = started, CompletedUtc = DateTimeOffset.UtcNow, Browser = requested, BrowserVersion = browserVersion, BrowserExecutableSha256 = executableHash,
        InfrastructureSha256 = FileHash(typeof(BrowserPrivacyManager).Assembly.Location), GeneratedSchema = generatedSchema, PreservedProfileFiles = preservedProfileFiles, Passed = checks.Count(check => check.Passed), Total = checks.Count,
        Success = checks.All(check => check.Passed), PersonalProfilesAccessed = false, RealAccountsUsed = false,
        GuardBoundary = "Harness-only guard checks the generated job is empty plus native Restart Manager use of exact fixture DB files; production global process-name guards are unchanged. Existing user browsers may remain open.",
        TimeRangeBoundary = "A future-clock fixture checks the real browser-created records are excluded by LastHour; the removal plan uses the actual system clock.",
        Scope = "Installed signed headless browser, generated persistent HttpOnly local sessions, native closed-profile transaction, graceful relaunch and localStorage/unrelated-file preservation. No real account sign-in, sync, extension or crash/power-loss acceptance claim.",
        Checks = checks
    };
    File.WriteAllText(reportPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
    foreach (var check in checks) Console.WriteLine((check.Passed ? "PASS " : "FAIL ") + check.Name + (check.Passed ? "" : ": " + check.Detail));
    Console.WriteLine($"{checks.Count(check => check.Passed)}/{checks.Count} native browser acceptance checks passed.");
}
return checks.All(check => check.Passed) ? 0 : 1;

string? Argument(string name) { int index = Array.IndexOf(args, name); return index < 0 ? null : index + 1 < args.Length ? args[index + 1] : throw new ArgumentException("Missing " + name + " value."); }
void Assert(string name, bool condition, string detail = "Verified against the generated disposable profile.") { checks.Add(new(name, condition, detail)); if (!condition) throw new InvalidOperationException(name + ": " + detail); }
static string FileHash(string path) { using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); return Convert.ToHexString(SHA256.HashData(input)); }
static string HostRole(string host) => host.StartsWith("sub.", StringComparison.Ordinal) ? "kept subdomain" : host.StartsWith("keep.", StringComparison.Ordinal) ? "kept domain" : "removed domain";
static void EnsureGeneratedRoot(string path)
{
    string absolute = Path.GetFullPath(path), temporary = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) + Path.DirectorySeparatorChar;
    if (!absolute.StartsWith(temporary, StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(absolute).StartsWith("PcDashboardNativeCookie-", StringComparison.Ordinal)
        || !Guid.TryParseExact(Path.GetFileName(absolute)[24..], "N", out _)) throw new InvalidOperationException("Generated profile root validation failed.");
    for (string? current = absolute; current != null; current = Path.GetDirectoryName(current))
        if (Directory.Exists(current) && StoragePathPolicy.UnsafeAttributes(File.GetAttributes(current))) throw new InvalidOperationException("Generated profile ancestor is linked or cloud-only.");
}
static void VerifyNoReparseEntries(string root)
{
    var pending = new Stack<string>(); pending.Push(root); int visited = 0;
    while (pending.Count > 0)
        foreach (string item in Directory.EnumerateFileSystemEntries(pending.Pop()))
        {
            if (++visited > 50000) throw new InvalidOperationException("Generated profile cleanup reached its entry bound.");
            var attributes = File.GetAttributes(item);
            if (StoragePathPolicy.UnsafeAttributes(attributes)) throw new InvalidOperationException("A generated profile entry became linked or cloud-only.");
            if ((attributes & FileAttributes.Directory) != 0) pending.Push(item);
        }
}
internal sealed record CheckResult(string Name, bool Passed, string Detail);
internal sealed class FixtureGuard(string cookiePath, IReadOnlyList<OwnedBrowser> browsers) : ICleanupProcessGuard
{
    private readonly NativeCleanupUsageProbe resources = new();
    public Task<CleanupProcessCheck> CheckAsync(CleanupCategory category, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (category.Id != "native-acceptance.cookies" || !category.Targets.Any(target => target.Path.Equals(cookiePath, StringComparison.OrdinalIgnoreCase))) return Task.FromResult(new CleanupProcessCheck(false, "Fixture source identity mismatch."));
        if (browsers.Any(browser => browser.ActiveProcesses != 0)) return Task.FromResult(new CleanupProcessCheck(false, "The owned generated browser job still contains processes."));
        return Task.FromResult(resources.CheckResources(category.Targets.Select(target => target.Path).Where(File.Exists).ToArray()));
    }
}
internal sealed class OffsetClock(TimeSpan offset) : IClock
{
    private readonly SystemClock clock = new();
    public long Timestamp => clock.Timestamp;
    public DateTimeOffset UtcNow => clock.UtcNow + offset;
    public TimeSpan Elapsed(long earlier, long later) => clock.Elapsed(earlier, later);
}
