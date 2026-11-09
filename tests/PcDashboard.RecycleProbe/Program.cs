using System.Text.Json;
using PcDashboard.Infrastructure;

if (args.Length == 0 || args[0] != "--run-native-fixture")
{
    Console.WriteLine("No action. Pass --run-native-fixture to create and recycle one new disposable test log. No existing user files or Recycle Bin contents are selected.");
    return 0;
}

string fixtureRoot = args.Length > 1 ? Path.GetFullPath(args[1]) : Path.Combine(Path.GetTempPath(), "PcDashboardFixture-" + Guid.NewGuid().ToString("N"));
string fixtureFile = Path.Combine(fixtureRoot, "disposable-recycle-fixture.log");
string canonical = Path.GetFullPath(fixtureRoot);
if (!canonical.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase) ||
    !Path.GetFileName(canonical).StartsWith("PcDashboardFixture-", StringComparison.Ordinal) ||
    !Guid.TryParseExact(Path.GetFileName(canonical)["PcDashboardFixture-".Length..], "N", out _))
    throw new InvalidOperationException("Fixture containment check failed; no action attempted.");
const string content = "PC Dashboard disposable recycling integration fixture.\n";
if (args.Length <= 1) { Directory.CreateDirectory(fixtureRoot); File.WriteAllText(fixtureFile, content); }
if (Directory.EnumerateFileSystemEntries(canonical).Count() != 1 || File.ReadAllText(fixtureFile) != content)
    throw new InvalidOperationException("Fixture content or containment changed; no action attempted.");

var report = await new StorageScanner().ScanAsync(canonical, [], default);
if (!report.Candidates.Any(c => c.Path == fixtureFile))
{
    Console.WriteLine(JsonSerializer.Serialize(new { report.ScannedFiles, report.Skipped, report.Errors }));
    Console.WriteLine("Fixture retained without action: " + fixtureRoot); return 1;
}
var candidate = report.Candidates.Single(c => c.Path == fixtureFile);
if (candidate.Bytes != new FileInfo(fixtureFile).Length || candidate.Identity.Length == 0)
    throw new InvalidOperationException("Fixture identity check failed; no action attempted.");
var plan = CleanupReviewPlan.Create(report, [fixtureFile]);
var executor = new RecyclingActionExecutor();
var results = await executor.ExecuteAsync(plan, executor.Approve(plan), [], default);
var result = results.Single();
Console.WriteLine(JsonSerializer.Serialize(new { fixtureOnly = true, file = Path.GetFileName(fixtureFile), result.Status, result.Detail, result.Bytes, originalPathStillExists = File.Exists(fixtureFile) }, new JsonSerializerOptions { WriteIndented = true }));
bool succeeded = result.Status == "Recycled" && !File.Exists(fixtureFile);
if (succeeded) Directory.Delete(fixtureRoot); // Empty generated directory only; never touches bin contents.
else Console.WriteLine("Unchanged/unverified disposable fixture retained for inspection: " + fixtureRoot);
return succeeded ? 0 : 1;
