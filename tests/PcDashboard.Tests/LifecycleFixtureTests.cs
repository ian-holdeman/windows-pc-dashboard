using System.Diagnostics;
using System.Text.Json;
using PcDashboard.Core;
using PcDashboard.Infrastructure;

public static class LifecycleFixtureTests
{
    public static List<(string Name, bool Passed, string Detail)> Run()
    {
        var results = new List<(string Name, bool Passed, string Detail)>();
        void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        void Test(string name, Action action)
        {
            try { action(); results.Add(("lifecycle " + name, true, "Isolated metadata, named-mutex and Core fixtures; no host maintenance.")); }
            catch (Exception error) { results.Add(("lifecycle " + name, false, error.Message)); }
        }
        string root = Path.Combine(Path.GetTempPath(), "PcDashboard-lifecycle-fixture-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        using var process = Process.GetCurrentProcess();
        DashboardHandoff State() => new(process.Id, process.StartTime.ToUniversalTime().Ticks, DateTimeOffset.UtcNow, true, DateTimeOffset.MaxValue, []);
        string Write(DashboardHandoff state)
        {
            string token = Guid.NewGuid().ToString("N"); File.WriteAllText(DashboardLifecycle.HandoffPath(root, token), JsonSerializer.Serialize(state)); return token;
        }
        try
        {
            Test("one mutex identity per user and normalized data folder", () =>
            {
                string name = DashboardLifecycle.InstanceName(root);
                Check(name == DashboardLifecycle.InstanceName(root.ToUpperInvariant() + "\\") && name != DashboardLifecycle.InstanceName(root + "-other"), "Per-profile ownership identity was not stable or isolated.");
                using var first = new Mutex(true, name, out bool created);
                try { using var second = new Mutex(true, name, out bool duplicateCreated); Check(created && !duplicateCreated, "Second owner incorrectly appeared new."); }
                finally { first.ReleaseMutex(); }
            });
            Test("handoff token cannot escape its data directory", () =>
            {
                foreach (string token in new[] { "../elsewhere", "\\absolute", "bad", Guid.NewGuid().ToString("D") })
                { bool rejected = false; try { DashboardLifecycle.HandoffPath(root, token); } catch (InvalidDataException) { rejected = true; } Check(rejected, "Unsafe token accepted."); }
            });
            Test("expired or future handoff is rejected", () =>
            {
                foreach (var created in new[] { DateTimeOffset.UtcNow.AddMinutes(-2), DateTimeOffset.UtcNow.AddMinutes(2) })
                {
                    string token = Write(State() with { CreatedUtc = created }); bool rejected = false;
                    try { DashboardLifecycle.ReadHandoff(root, ["--handoff-token", token]); } catch (InvalidDataException) { rejected = true; }
                    Check(rejected, "Expired/future handoff became current.");
                }
            });
            Test("malformed or oversized handoff fails closed", () =>
            {
                foreach (string content in new[] { "{broken", new string('x', 262145), JsonSerializer.Serialize(State() with { Findings = [new("demo", null!, "Fixture", Severity.Warning, "Devices", DateTimeOffset.UtcNow)] }) })
                {
                    string token = Guid.NewGuid().ToString("N"); File.WriteAllText(DashboardLifecycle.HandoffPath(root, token), content); bool rejected = false;
                    try { DashboardLifecycle.ReadHandoff(root, ["--handoff-token", token]); } catch (InvalidDataException) { rejected = true; }
                    Check(rejected, "Invalid state did not fail closed.");
                }
            });
            Test("predecessor PID reuse cannot authorize successor", () =>
            {
                string token = Write(State() with { ParentStartUtcTicks = process.StartTime.ToUniversalTime().Ticks + 1 }); var state = DashboardLifecycle.ReadHandoff(root, ["--handoff-token", token]);
                using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, DashboardLifecycle.EventName(token));
                Check(!DashboardLifecycle.AcknowledgeAndWaitForPredecessor(root, ["--handoff-token", token], state, TimeSpan.FromMilliseconds(25)) && !ready.WaitOne(0), "Reused process identity was acknowledged.");
            });
            Test("session policy preferences survive without a persistent settings save", () =>
            {
                var preferences = new UserPreferences { HeldUpdates = ["Demo.Held"], SkippedVersions = new() { ["Demo.Skipped"] = "2.0.0" }, ProtectedPaths = ["C:\\Demo protected"], CpuThreshold = 95, SizeUnits = "Decimal", MonitorInTray = true };
                string token = Write(State() with { Preferences = preferences }); var state = DashboardLifecycle.ReadHandoff(root, ["--handoff-token", token]);
                Check(state?.Preferences is { } restored && restored.HeldUpdates.SequenceEqual(preferences.HeldUpdates) && restored.SkippedVersions["Demo.Skipped"] == "2.0.0"
                    && restored.ProtectedPaths.SequenceEqual(preferences.ProtectedPaths) && restored.CpuThreshold == 95 && restored.SizeUnits == "Decimal", "A policy decision was lost across transfer.");
            });
            Test("malformed preference snapshots cannot authorize transfer", () =>
            {
                foreach (var preferences in new[] { new UserPreferences { CpuThreshold = 1 }, new UserPreferences { ProtectedPaths = null! }, new UserPreferences { SizeUnits = "Unknown" } })
                {
                    string token = Write(State() with { Preferences = preferences }); bool rejected = false;
                    try { DashboardLifecycle.ReadHandoff(root, ["--handoff-token", token]); } catch (InvalidDataException) { rejected = true; }
                    Check(rejected, "Malformed policy snapshot accepted.");
                }
            });
            Test("readiness never grants collection while predecessor remains alive", () =>
            {
                string token = Write(State()); var state = DashboardLifecycle.ReadHandoff(root, ["--handoff-token", token]);
                using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, DashboardLifecycle.EventName(token));
                bool ownershipAllowed = DashboardLifecycle.AcknowledgeAndWaitForPredecessor(root, ["--handoff-token", token], state, TimeSpan.FromMilliseconds(25));
                Check(ready.WaitOne(0) && !ownershipAllowed && !File.Exists(DashboardLifecycle.HandoffPath(root, token)), "Readiness incorrectly allowed overlap or timeout left stale transfer state.");
            });
            Test("transferred findings and queued critical stay unknown until new recovery", () =>
            {
                var clock = new FakeClock(); var engine = new MetricEngine(clock, new());
                var critical = new Finding("critical:Demo GPU:thermal.critical", "Demo thermal condition", "Synthetic fixture", Severity.Critical, "Devices", clock.UtcNow);
                engine.RestoreUnknownFindings([critical], [critical]);
                Check(engine.Readings.Count == 0 && engine.Findings.Single().CurrentUnknown, "Handoff fabricated current readings or dropped a critical condition.");
                var notice = engine.DrainNotifications().Single(); Check(notice.Severity == Severity.Critical && notice.CurrentUnknown && notice.Title.Contains("before handoff"), "Undispatched critical condition was lost or labeled current.");
                engine.Accept(new([new("thermal.critical", "Demo GPU", 0, "flag", "Demo", ReadingQuality.Good, clock.UtcNow, clock.Timestamp, 1)], []));
                Check(engine.Findings.Count == 0, "New explicit recovery could not clear transferred condition.");
                engine.RestoreUnknownFindings([], Enumerable.Repeat(critical, 128)); engine.RestoreUnknownFindings([], Enumerable.Repeat(critical, 128));
                Check(engine.PendingNotifications.Count == 128 && engine.PendingNotifications.All(f => f.Title.Split("observed before handoff").Length == 2), "Repeated transfers grew the queue or duplicated the unknown-status label.");
            });
            Test("missing sibling executable leaves no transfer artifact", () =>
            {
                int before = Directory.GetFiles(root).Length; bool rejected = false;
                try { DashboardLifecycle.PrepareSuccessorAsync(true, root, true, DateTimeOffset.MaxValue, [], CancellationToken.None).GetAwaiter().GetResult(); }
                catch (FileNotFoundException) { rejected = true; }
                Check(rejected && Directory.GetFiles(root).Length == before, "Missing component left an orphan handoff or unexpectedly launched a process.");
            });
        }
        finally { foreach (string path in Directory.GetFiles(root)) File.Delete(path); Directory.Delete(root); }
        return results;
    }
}
