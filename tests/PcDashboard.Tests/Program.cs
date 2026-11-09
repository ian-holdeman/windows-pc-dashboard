using PcDashboard.Core;
using System.Diagnostics;
using System.Text.Json;

if (args.Contains("--browser-privacy-only"))
{
    var privacyResults = await BrowserPrivacyFixtureTests.RunAsync();
    privacyResults.AddRange(await BrowserCookieControlsFixtureTests.RunAsync());
    foreach (var result in privacyResults) Console.WriteLine($"{(result.Passed ? "PASS" : "FAIL")} {result.Name}: {result.Detail}");
    Console.WriteLine($"{privacyResults.Count(r => r.Passed)}/{privacyResults.Count} cookie fixtures passed.");
    return privacyResults.All(r => r.Passed) ? 0 : 1;
}

if (args.Contains("--managed-cleanup-only") || args.Contains("--browser-cleanup-only") || args.Contains("--cleanup-management-only"))
{
    var cleanupResults = args.Contains("--browser-cleanup-only") ? await BrowserCleanupFixtureTests.RunAsync()
        : args.Contains("--cleanup-management-only") ? CleanupManagementFixtureTests.Run() : ManagedCleanupFixtureTests.Run();
    foreach (var result in cleanupResults) Console.WriteLine($"{(result.Passed ? "PASS" : "FAIL")} {result.Name}: {result.Detail}");
    Console.WriteLine($"{cleanupResults.Count(r => r.Passed)}/{cleanupResults.Count} cleanup fixtures passed.");
    return cleanupResults.All(r => r.Passed) ? 0 : 1;
}

if (args.Contains("--inno-only"))
{
    var entry = typeof(Program).Assembly.GetType("InnoUninstallFixtureTests")?.GetMethod("RunAsync");
    if (entry?.Invoke(null, null) is not Task<List<(string Name, bool Passed, string Detail)>> pendingInno)
        throw new InvalidOperationException("The Inno fixture module is not available in this build.");
    var innoResults = await pendingInno;
    foreach (var result in innoResults) Console.WriteLine($"{(result.Passed ? "PASS" : "FAIL")} {result.Name}: {result.Detail}");
    Console.WriteLine($"{innoResults.Count(r => r.Passed)}/{innoResults.Count} Inno fixtures passed.");
    return innoResults.All(r => r.Passed) ? 0 : 1;
}

if (args.Contains("--lifecycle-only"))
{
    var lifecycleResults = LifecycleFixtureTests.Run();
    foreach (var result in lifecycleResults) Console.WriteLine($"{(result.Passed ? "PASS" : "FAIL")} {result.Name}: {result.Detail}");
    Console.WriteLine($"{lifecycleResults.Count(r => r.Passed)}/{lifecycleResults.Count} lifecycle fixtures passed.");
    return lifecycleResults.All(r => r.Passed) ? 0 : 1;
}

var results = new List<(string Name, bool Passed, string Detail)>();
var clock = new FakeClock();
var preferences = new UserPreferences { SustainedSeconds = 10 };
MetricEngine Engine() { clock = new(); return new(clock, preferences); }
MetricSample S(string key, double? value, string device = "system", long seq = 1, ReadingQuality quality = ReadingQuality.Good,
    string? unit = null, long? ticks = null) => new(key, device, value, unit ?? Units(key), "Scripted fixture", quality,
        clock.UtcNow, ticks ?? clock.Timestamp, seq, key == "thermal.critical" ? "Synthetic device-reported thermal limit. No hardware was stressed." : null);
void Accept(MetricEngine engine, params MetricSample[] metrics) => engine.Accept(new(metrics, []));
void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
void Test(string name, Action action)
{
    try { action(); results.Add((name, true, "Passed")); }
    catch (Exception e) { results.Add((name, false, e.Message)); }
}
async Task TestAsync(string name, Func<Task> action)
{
    try { await action(); results.Add((name, true, "Passed")); }
    catch (Exception e) { results.Add((name, false, e.Message)); }
}
void Sustained(MetricEngine e, string key, double value, int count = 7)
{
    for (int i = 1; i <= count; i++) { Accept(e, S(key, value, seq: i)); clock.Advance(2); }
}

Test("changing samples remain mapped to correct physical device", () =>
{
    var e = Engine(); Accept(e, S("gpu.power", 20, "gpu-a"), S("gpu.power", 40, "gpu-b"));
    clock.Advance(2); Accept(e, S("gpu.power", 25, "gpu-a", 2), S("gpu.power", 45, "gpu-b", 2));
    Check(e.Readings.Single(x => x.Sample.DeviceId == "gpu-b").Sample.Value == 45, "Device values crossed.");
    Check(e.Timeline("gpu.power", "gpu-a").Select(x => x.Value).SequenceEqual(new double?[] { 20, 25 }), "Timeline mapping changed.");
});
Test("duplicates and acquisition/sequence regressions are rejected", () =>
{
    var e = Engine(); Accept(e, S("cpu.utilization", 20, seq: 2)); clock.Advance(2);
    Accept(e, S("cpu.utilization", 60, seq: 2), S("cpu.utilization", 70, seq: 1), S("cpu.utilization", 80, seq: 3, ticks: 0));
    Check(e.RejectedSamples == 3 && e.Readings.Single().Sample.Value == 20, "An out-of-order value became current.");
});
Test("stable values with advancing acquisition are current", () =>
{
    var e = Engine(); for (int i = 1; i <= 20; i++) { Accept(e, S("cpu.utilization", 10, seq: i)); clock.Advance(2); }
    Check(e.Readings.Single().IsCurrent, "Constant values were mistaken for a frozen sensor.");
});
Test("UI reads do not refresh acquisition and expiry yields gap", () =>
{
    var e = Engine(); Accept(e, S("cpu.utilization", 10));
    for (int i = 0; i < 9; i++) { clock.Advance(1); _ = e.Readings; }
    Check(e.Readings.Single().Quality == ReadingQuality.Stale, "Expired normal reading remained current.");
    Check(!e.Timeline("cpu.utilization", "system")[^1].Value.HasValue, "Missing interval displayed a value.");
    Check(e.CoverageStatus.Contains("gap"), "Watchdog missed stalled collector.");
});
Test("delayed receipt counts latency miss and stale cache never becomes fresh", () =>
{
    var e = Engine(); var sample = S("cpu.utilization", 30); clock.Advance(9); Accept(e, sample);
    Check(e.DeliveryBudgetMisses == 1 && e.WorstDelivery == TimeSpan.FromSeconds(9), "Latency miss unreported.");
    Check(!e.Readings.Single().IsCurrent, "Late cached value treated as fresh.");
});
Test("invalid units/ranges and future samples cannot become evidence", () =>
{
    var e = Engine(); Accept(e, S("cpu.utilization", 120)); Check(!e.Readings.Single().IsCurrent, "Invalid percent accepted.");
    clock.Advance(1); Accept(e, S("cpu.utilization", 1, seq: 2, unit: "MHz")); Check(!e.Readings.Single().IsCurrent, "Wrong unit accepted.");
    Accept(e, S("gpu.power", 10, ticks: clock.Timestamp + TimeSpan.TicksPerSecond)); Check(e.RejectedSamples == 1, "Future timestamp accepted.");
});
Test("brief CPU spikes do not alert; sustained load is informational", () =>
{
    var e = Engine(); Accept(e, S("cpu.utilization", 99)); clock.Advance(2); Accept(e, S("cpu.utilization", 10, seq: 2));
    Check(e.Findings.Count == 0, "Single spike alerted."); e = Engine(); Sustained(e, "cpu.utilization", 99);
    Check(e.Findings.Single().Severity == Severity.Information, "Ordinary render/game load became fault warning.");
    Check(e.DrainNotifications().Count == 1 && e.DrainNotifications().Count == 0, "Notification not deduplicated.");
});
Test("gaps interrupt sustained evidence even if no UI tick ran", () =>
{
    var e = Engine(); Accept(e, S("cpu.utilization", 99)); clock.Advance(100); Accept(e, S("cpu.utilization", 99, seq: 2));
    Check(e.Findings.Count == 0, "Unobserved time satisfied sustained duration.");
    Check(e.Timeline("cpu.utilization", "system").Any(x => !x.Value.HasValue), "Sleep gap not represented.");
});
Test("unchanged cadence configuration preserves sustained evidence", () =>
{
    var e = Engine(); for (int i = 1; i <= 7; i++)
    { e.SetCadence(TimeSpan.FromSeconds(2)); Accept(e, S("cpu.utilization", 99, seq: i)); clock.Advance(2); }
    Check(e.Findings.Single().Id == "cpu:system", "Repeated cadence assignment reset alert duration.");
});
Test("UI ticks cannot manufacture sustained duration from last reading", () =>
{
    var e = Engine(); e.SetCadence(TimeSpan.FromSeconds(10)); Accept(e, S("cpu.utilization", 99)); clock.Advance(15); e.Tick();
    Check(e.Findings.Count == 0, "A cached single reading manufactured a sustained interval.");
});
Test("low available memory alone does not establish memory pressure", () =>
{
    var e = Engine(); Sustained(e, "memory.availablePercent", 3);
    Check(e.Findings.Count == 0, "Memory usage alone was called a fault.");
});
Test("low memory plus paging produces sustained warning", () =>
{
    var e = Engine(); for (int i = 1; i <= 7; i++)
    { Accept(e, S("memory.availablePercent", 3, seq: i), S("memory.pagesPerSecond", 200, seq: i)); clock.Advance(2); }
    Check(e.Findings.Single().Id == "memory:system", "Memory pressure missed.");
});
Test("disk active alone is not pressure; latency corroborates", () =>
{
    var e = Engine(); for (int i = 1; i <= 7; i++)
    { Accept(e, S("disk.active", 99, "disk-1", i), S("disk.latency", 1, "disk-1", i)); clock.Advance(2); }
    Check(e.Findings.Count == 0, "Fast disk workload caused warning.");
    for (int i = 8; i <= 15; i++)
    { Accept(e, S("disk.active", 99, "disk-1", i), S("disk.latency", 80, "disk-1", i)); clock.Advance(2); }
    Check(e.Findings.Single().Id == "disk:disk-1", "Sustained disk pressure missed.");
});
Test("recovery hysteresis and stale warning retention", () =>
{
    var e = Engine(); Sustained(e, "cpu.utilization", 99); clock.Advance(9);
    Check(e.Findings.Single().CurrentUnknown, "Lost sensor cleared warning.");
    for (int i = 8; i <= 19; i++) { Accept(e, S("cpu.utilization", 10, seq: i)); clock.Advance(2); }
    Check(e.Findings.Count == 0, "Sustained recovery did not clear.");
});
Test("thermal critical bypasses load debounce cooldown and notification snooze", () =>
{
    var e = Engine(); Sustained(e, "cpu.utilization", 99); _ = e.DrainNotifications(); e.SnoozeNotifications(TimeSpan.FromHours(1));
    Accept(e, S("thermal.critical", 1, "gpu-a"));
    Check(e.Findings.Any(x => x.Severity == Severity.Critical), "Critical signal was delayed.");
    Check(e.DrainNotifications().Single().Severity == Severity.Critical, "Critical notification was suppressed.");
});
Test("critical remains unknown after sensor loss; stale normal cannot clear it", () =>
{
    var e = Engine(); Accept(e, S("thermal.critical", 1, "gpu-a")); clock.Advance(9);
    Check(e.Findings.Single().CurrentUnknown, "Missing thermal sensor cleared alert.");
    Accept(e, S("thermal.critical", 0, "gpu-a", 2, ticks: 0));
    Check(e.Findings.Single().Severity == Severity.Critical, "Older normal value cleared critical.");
    Accept(e, S("thermal.critical", 0, "gpu-a", 3)); Check(e.Findings.Count == 0, "Fresh explicit recovery did not clear.");
});
Test("partial provider failure does not stop healthy readings", () =>
{
    var e = Engine(); Accept(e, S("gpu.temperature", null, "gpu", quality: ReadingQuality.Unsupported), S("cpu.utilization", 20));
    Check(e.Readings.Single(x => x.Sample.Key == "cpu.utilization").IsCurrent, "Healthy provider blocked.");
    Check(e.Readings.Single(x => x.Sample.Key == "gpu.temperature").Quality == ReadingQuality.Unsupported, "Unsupported reported as zero.");
});
Test("zero is a current measurement while missing remains unknown", () =>
{
    var e = Engine(); Accept(e, S("cpu.utilization", 0), S("gpu.power", null, "gpu", quality: ReadingQuality.AccessDenied));
    Check(e.Readings.Single(x => x.Sample.Key == "cpu.utilization").IsCurrent && e.Readings.Single(x => x.Sample.Key == "cpu.utilization").DisplayValue == "0%", "True zero lost.");
    Check(e.Readings.Single(x => x.Sample.Key == "gpu.power").DisplayValue == "—", "Missing value fabricated as zero.");
});
Test("late process batch preserves acquisition age and duplicate cannot refresh it", () =>
{
    var e = Engine(); var sample = S("cpu.utilization", 10); clock.Advance(50);
    var process = new ProcessReading(1, 1, "Fixture app", 10, 100);
    e.Accept(new([sample], [process])); Check(!e.ProcessesCurrent, "Late process batch received a new age.");
    e.Accept(new([sample], [process])); Check(!e.ProcessesCurrent, "Duplicate process batch refreshed age.");
});
Test("monitor opt-out/resume and wall-clock changes preserve honest coverage", () =>
{
    var e = Engine(); Accept(e, S("cpu.utilization", 10)); e.SetMonitoring(false);
    Check(!e.Readings.Single().IsCurrent, "Stopped monitoring retained normal state."); e.SetMonitoring(true);
    Check(!e.Readings.Single().IsCurrent, "Resume claimed coverage before new sample.");
    clock.ShiftUtc(TimeSpan.FromDays(-1)); clock.Advance(2); Accept(e, S("cpu.utilization", 20, seq: 2));
    Check(e.Readings.Single().IsCurrent && e.Readings.Single().Age == TimeSpan.Zero, "Clock change broke monotonic age.");
});
Test("tray freshness reflects ten-second cadence", () =>
{
    var e = Engine(); e.SetCadence(TimeSpan.FromSeconds(10)); Accept(e, S("cpu.utilization", 10)); clock.Advance(20);
    Check(e.Readings.Single().IsCurrent, "Valid tray reading expired early."); clock.Advance(11); Check(!e.Readings.Single().IsCurrent, "Tray value never expired.");
});
Test("device replacement and counter reset cannot produce false trend", () =>
{
    var tracker = new DeviceCounterTracker(); tracker.Compare("serial-a", "reallocated", 3);
    Check(tracker.Compare("serial-b", "reallocated", 0).Previous is null, "Drive letter replacement inherited old identity.");
    Check(tracker.Compare("serial-a", "reallocated", 1).Status.Contains("reset"), "Counter decrease treated as recovery.");
});
Test("PID reuse cannot inherit CPU accounting", () =>
{
    var a = new ProcessReading(12, 100, "app", 5, 100); var b = a with { StartTimeTicks = 200 };
    Check(!ProcessIdentity.Same(a, b), "Reused PID matched.");
    Check(ProcessIdentity.CpuPercent(1, 100, TimeSpan.FromSeconds(1), 8, false) is null, "Reused PID received prior CPU.");
    Check(ProcessIdentity.CpuPercent(100, 50, TimeSpan.FromSeconds(1), 8, true) is null, "Counter reset created negative CPU.");
});
Test("bounded endurance retains finite samples and queues under faults", () =>
{
    var e = Engine(); for (int i = 1; i <= 20_000; i++)
    { Accept(e, S("cpu.utilization", i % 20 == 0 ? null : i % 100, seq: i, quality: i % 20 == 0 ? ReadingQuality.Unavailable : ReadingQuality.Good)); clock.Advance(1); }
    Check(e.Timeline("cpu.utilization", "system").Count <= MetricEngine.MaximumPointsPerSeries + 1, "Timeline grew without bounds.");
    Check(e.Readings.Single().IsCurrent == false, "Fault sample was displayed as current.");
    clock.Advance(1); Accept(e, S("cpu.utilization", 5, seq: 20_001)); Check(e.Readings.Single().IsCurrent, "Provider did not recover.");
});
await TestAsync("hung provider deadline and no overlapping task storm", async () =>
{
    var gate = new ProviderGate<int>(); var pending = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously); var calls = 0;
    var watch = Stopwatch.StartNew(); var first = await gate.RunAsync(_ => { Interlocked.Increment(ref calls); return pending.Task; }, TimeSpan.FromMilliseconds(40), CancellationToken.None);
    var second = await gate.RunAsync(_ => { Interlocked.Increment(ref calls); return Task.FromResult(2); }, TimeSpan.FromMilliseconds(40), CancellationToken.None);
    Check(first.Quality == ReadingQuality.Unavailable && second.Quality == ReadingQuality.Unavailable && calls == 1, "Hung provider spawned duplicate workers.");
    Check(watch.Elapsed < TimeSpan.FromSeconds(2), "Provider deadline did not bound caller.");
    pending.SetResult(1); await pending.Task; await Task.Delay(20);
    var recovered = await gate.RunAsync(_ => Task.FromResult(3), TimeSpan.FromMilliseconds(100), CancellationToken.None);
    Check(recovered.Value == 3, "Provider did not reconnect.");
});
await TestAsync("provider exception/access denied/cancellation are distinct from success", async () =>
{
    var gate = new ProviderGate<int>();
    var denied = await gate.RunAsync(_ => throw new UnauthorizedAccessException(), TimeSpan.FromSeconds(1), CancellationToken.None);
    Check(denied.Quality == ReadingQuality.AccessDenied, "Access denied lost.");
    var failed = await gate.RunAsync(_ => throw new InvalidOperationException(), TimeSpan.FromSeconds(1), CancellationToken.None);
    Check(failed.Quality == ReadingQuality.Unavailable, "Failure claimed success.");
    using var cts = new CancellationTokenSource(); cts.Cancel();
    var cancelled = await gate.RunAsync(async ct => { await Task.Delay(5000, ct); return 1; }, TimeSpan.FromSeconds(1), cts.Token);
    Check(cancelled.Quality == ReadingQuality.Unavailable, "Cancelled provider claimed success.");
});

UpdateCandidate U(string id, bool restart = true, bool major = false, bool inUse = false, string version = "1.0") =>
    new(id, id, version, "2.0", "fixture", "x64", DateTimeOffset.UnixEpoch, restart, major, inUse);
Test("update plans honor selection holds skips unknown versions and no restart", () =>
{
    var prefs = new UserPreferences { HeldUpdates = ["held"], SkippedVersions = new() { ["skip"] = "2.0" } };
    var all = new[] { U("ready"), U("held"), U("skip"), U("major", major: true), U("restart", false), U("busy", inUse: true), U("unknown", version: "unknown"), U("unselected") };
    var p = UpdatePolicy.Create(all, all.Where(x => x.Id != "unselected").Select(x => x.Id), prefs);
    Check(p.Items.Length == 7 && p.Items.Count(x => x.Disposition == PlanDisposition.Ready) == 1, "Policy or selected-only boundary failed.");
    Check(p.Items.Select(x => x.Disposition).Distinct().Count() == 7, "A policy case was misclassified.");
});
await TestAsync("approval binds immutable exact plan; tampered or replayed approval rejected", async () =>
{
    var a = UpdatePolicy.Create([U("a")], ["a"], new()); var b = UpdatePolicy.Create([U("a")], ["a"], new());
    var adapter = new FakeUpdates([U("a")]); bool rejected = false;
    try { await UpdatePolicy.ExecuteAsync(b, a.Approve(), adapter, CancellationToken.None); } catch (InvalidOperationException) { rejected = true; }
    Check(rejected && adapter.Executed.Count == 0, "Approval replayed against different plan.");
});
await TestAsync("sequential verified outcomes retain partial completion on cancellation", async () =>
{
    var candidates = new[] { U("a"), U("b") }; var p = UpdatePolicy.Create(candidates, ["a", "b"], new()); using var cts = new CancellationTokenSource();
    var adapter = new FakeUpdates(candidates) { AfterExecute = () => cts.Cancel() };
    var outcome = await UpdatePolicy.ExecuteAsync(p, p.Approve(), adapter, cts.Token);
    Check(outcome[0].Outcome == "Verified" && outcome[0].Changed && outcome[1].Outcome == "Cancelled" && adapter.Executed.Count == 1, "Cancellation hid completed action.");
});
await TestAsync("used approval cannot execute the same plan twice", async () =>
{
    var p = UpdatePolicy.Create([U("a")], ["a"], new()); var adapter = new FakeUpdates([U("a")]);
    await UpdatePolicy.ExecuteAsync(p, p.Approve(), adapter, CancellationToken.None); bool rejected = false;
    try { await UpdatePolicy.ExecuteAsync(p, p.Approve(), adapter, CancellationToken.None); } catch (InvalidOperationException) { rejected = true; }
    Check(rejected && adapter.Executed.Count == 1, "Used plan approval was replayed.");
});
await TestAsync("changed target and installer failures never report success", async () =>
{
    var p = UpdatePolicy.Create([U("a"), U("b")], ["a", "b"], new());
    var adapter = new FakeUpdates([U("a") with { AvailableVersion = "3.0" }, U("b")]) { ThrowOnExecute = true };
    var outcomes = await UpdatePolicy.ExecuteAsync(p, p.Approve(), adapter, CancellationToken.None);
    Check(outcomes[0].Outcome == "Changed" && outcomes[1].Outcome == "Failed", "Changed/failed target reported success.");
});
await TestAsync("changed installer proof and wrong package identity never execute", async () =>
{
    var original = U("a") with { InstallerEvidenceId = "reviewed-hash" };
    var plan = UpdatePolicy.Create([original], ["a"], new());
    var adapter = new FakeUpdates([original with { InstallerEvidenceId = "changed-hash" }]);
    var outcomes = await UpdatePolicy.ExecuteAsync(plan, plan.Approve(), adapter, CancellationToken.None);
    Check(outcomes.Single().Outcome == "Changed" && adapter.Executed.Count == 0, "Changed installer proof executed.");
    var second = UpdatePolicy.Create([U("a")], ["a"], new());
    adapter = new FakeUpdates([U("a")]) { RevalidateOverride = U("unselected") };
    outcomes = await UpdatePolicy.ExecuteAsync(second, second.Approve(), adapter, CancellationToken.None);
    Check(outcomes.Single().Outcome == "Changed" && adapter.Executed.Count == 0, "Revalidation substituted an unselected app.");
});
await TestAsync("per-item callback failure preserves completed outcome and stops new actions", async () =>
{
    var candidates = new[] { U("a"), U("b") }; var plan = UpdatePolicy.Create(candidates, ["a", "b"], new()); var adapter = new FakeUpdates(candidates); int called = 0;
    var outcomes = await UpdatePolicy.ExecuteAsync(plan, plan.Approve(), adapter, CancellationToken.None, outcome => { called++; throw new IOException("Fixture history unavailable"); });
    Check(outcomes[0].Outcome == "Verified" && outcomes[0].Changed && outcomes[0].Detail.Contains("callback failed"), "Completed mutation was erased by callback failure.");
    Check(outcomes[1].Outcome == "Skipped" && called == 1 && adapter.Executed.SequenceEqual(["a"]), "Unlogged later operation executed.");
});
await TestAsync("verification error retains installer-reported mutation", async () =>
{
    var plan = UpdatePolicy.Create([U("a")], ["a"], new()); var adapter = new FakeUpdates([U("a")]) { ThrowOnVerification = true };
    var outcomes = await UpdatePolicy.ExecuteAsync(plan, plan.Approve(), adapter, CancellationToken.None);
    Check(outcomes.Single().Outcome == "Unverified" && outcomes.Single().Changed, "Verification exception hid completed installer change.");
});
await TestAsync("pre-install refusal retains an actionable bounded reason", async () =>
{
    var plan = UpdatePolicy.Create([U("a")], ["a"], new()); var adapter = new FakeUpdates([U("a")]) { RevalidateError = new InvalidOperationException("SHA-256 differs from approved installer. " + new string('x', 1600)) };
    var outcome = (await UpdatePolicy.ExecuteAsync(plan, plan.Approve(), adapter, CancellationToken.None)).Single();
    Check(outcome.Outcome == "Failed" && outcome.Detail.Contains("before installation started") && outcome.Detail.Contains("SHA-256 differs") && outcome.Detail.Length < 1200 && adapter.Executed.Count == 0,
        "Specific payload refusal was hidden, unbounded or falsely described as launched.");
});
await TestAsync("dismissed Windows installer approval is reported as cancellation", async () =>
{
    var plan = UpdatePolicy.Create([U("a")], ["a"], new()); var adapter = new FakeUpdates([U("a")]) { ExecuteError = new System.ComponentModel.Win32Exception(1223) };
    var outcome = (await UpdatePolicy.ExecuteAsync(plan, plan.Approve(), adapter, CancellationToken.None)).Single();
    Check(outcome.Outcome == "Cancelled" && !outcome.Changed && outcome.Detail.Contains("approval was dismissed"), "Dismissed approval mislabeled as installer failure or success.");
});
Test("startup restoration cannot overwrite a newer change", () =>
{
    var snapshot = new StartupSnapshot("a", "enabled", "disabled", DateTimeOffset.UnixEpoch);
    var adapter = new FakeStartup { State = "modified-by-user" };
    Check(!StartupPolicy.Restore(snapshot, adapter) && adapter.State == "modified-by-user", "Restore overwrote newer state.");
    adapter.State = "disabled"; Check(StartupPolicy.Restore(snapshot, adapter) && adapter.State == "enabled", "Unchanged state failed restoration.");
    Check(StartupPolicy.ProtectedName("Malwarebytes") && StartupPolicy.ProtectedName("NVIDIA driver"), "Protected startup type eligible.");
});

// Storage/persistence test source is owned by the infrastructure contributor and uses isolated temporary fixtures.
var storageType = typeof(Program).Assembly.GetType("StorageFixtureTests") ?? typeof(Program).Assembly.GetTypes().FirstOrDefault(t => t.Name == "StorageFixtureTests");
if (storageType?.GetMethod("Run") is { } storageRun)
{
    try
    {
        if (storageRun.Invoke(null, null) is IEnumerable<(string Name, bool Passed, string Detail)> storageResults) results.AddRange(storageResults);
        else results.Add(("storage fixtures", false, "Storage test entry point returned unexpected type."));
    }
    catch (Exception ex) { results.Add(("storage fixtures", false, ex.InnerException?.Message ?? ex.Message)); }
}
results.AddRange(StartupFixtureTests.Run());
results.AddRange(await UninstallFixtureTests.RunAsync());
results.AddRange(StartupAuxiliaryFixtureTests.Run());
results.AddRange(await PackageUpdateFixtureTests.RunAsync());
results.AddRange(await AppxRemovalFixtureTests.RunAsync());
results.AddRange(LifecycleFixtureTests.Run());
results.AddRange(ManagedCleanupFixtureTests.Run());
results.AddRange(await BrowserCleanupFixtureTests.RunAsync());
results.AddRange(await NotepadUpdateFixtureTests.RunAsync());
results.AddRange(await RegisteredBrowserProfileFixtureTests.RunAsync());
results.AddRange(await SystemApplicationCleanupFixtureTests.RunAsync());
results.AddRange(await BrowserPrivacyFixtureTests.RunAsync());
results.AddRange(await BrowserCookieControlsFixtureTests.RunAsync());
results.AddRange(SoftwareGuidanceFixtureTests.Run());
results.AddRange(SecurityStatusFixtureTests.Run());
foreach (var result in results) Console.WriteLine($"{(result.Passed ? "PASS" : "FAIL")} {result.Name}{(result.Passed ? "" : ": " + result.Detail)}");
Console.WriteLine($"{results.Count(r => r.Passed)}/{results.Count} passed. Fixtures only; no host maintenance actions executed.");
var reportIndex = Array.IndexOf(args, "--report");
if (reportIndex >= 0 && reportIndex + 1 < args.Length)
    File.WriteAllText(args[reportIndex + 1], JsonSerializer.Serialize(new { timestampUtc = DateTimeOffset.UtcNow,
        tests = results.Select(x => new { name = x.Name, passed = x.Passed, detail = x.Detail }),
        limitations = "Console fixtures validate Core/provider gate/storage, not actual rendered WPF/notification OS dispatch, hardware sensor accuracy or ten-minute resource targets." }, new JsonSerializerOptions { WriteIndented = true }));
return results.All(r => r.Passed) ? 0 : 1;

static string Units(string key) => key switch
{
    "cpu.utilization" or "memory.availablePercent" or "disk.active" or "gpu.utilization" => "%",
    "memory.available" or "memory.total" or "memory.commit" or "memory.commitLimit" or "gpu.memory.used" => "bytes",
    "memory.pagesPerSecond" => "pages/s", "disk.latency" => "ms", "gpu.power" => "W", "gpu.temperature" => "°C",
    "gpu.clock" => "MHz", "thermal.critical" or "gpu.throttled" => "flag", _ => "B/s"
};
sealed class FakeClock : IClock
{
    public long Timestamp { get; private set; }
    public DateTimeOffset UtcNow { get; private set; } = DateTimeOffset.UnixEpoch;
    public TimeSpan Elapsed(long earlier, long later) => TimeSpan.FromTicks(later - earlier);
    public void Advance(double seconds) { Timestamp += TimeSpan.FromSeconds(seconds).Ticks; UtcNow += TimeSpan.FromSeconds(seconds); }
    public void ShiftUtc(TimeSpan offset) => UtcNow += offset;
}
sealed class FakeUpdates(IEnumerable<UpdateCandidate> candidates) : IUpdateActionAdapter
{
    private readonly Dictionary<string, UpdateCandidate> candidates = candidates.ToDictionary(x => x.Id);
    public List<string> Executed { get; } = [];
    public Action? AfterExecute { get; init; }
    public bool ThrowOnExecute { get; init; }
    public bool ThrowOnVerification { get; init; }
    public UpdateCandidate? RevalidateOverride { get; init; }
    public Exception? RevalidateError { get; init; }
    public Exception? ExecuteError { get; init; }
    public Task<UpdateCandidate?> RevalidateAsync(string id, CancellationToken cancellationToken) => RevalidateError is not null ? throw RevalidateError : Task.FromResult(RevalidateOverride ?? candidates.GetValueOrDefault(id));
    public Task<ActionOutcome> ExecuteAsync(UpdateCandidate candidate, CancellationToken cancellationToken)
    {
        if (ExecuteError is not null) throw ExecuteError;
        if (ThrowOnExecute) throw new InvalidOperationException("Synthetic installer failure");
        Executed.Add(candidate.Id); AfterExecute?.Invoke(); return Task.FromResult(new ActionOutcome(candidate.Id, "Installed", "fixture", true));
    }
    public Task<string?> ReadInstalledVersionAsync(string id, CancellationToken cancellationToken) => ThrowOnVerification ? throw new IOException("Fixture verification failed") : Task.FromResult<string?>(candidates[id].AvailableVersion);
}
sealed class FakeStartup : IStartupStateAdapter
{
    public string State { get; set; } = "enabled";
    public string? Read(string entryId) => State;
    public bool CompareExchange(string entryId, string expected, string desired, StartupSnapshot backup)
    { if (State != expected) return false; State = desired; return true; }
}
