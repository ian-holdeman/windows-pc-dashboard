using System.Text.Json;
using PcDashboard.Infrastructure;

public static class StartupAuxiliaryFixtureTests
{
    public static List<(string Name, bool Passed, string Detail)> Run()
    {
        var result = new List<(string Name, bool Passed, string Detail)>();
        void Test(string name, Action action)
        {
            try { action(); result.Add(("startup auxiliary " + name, true, "Structured service/task fixture; no Windows state changed.")); }
            catch (Exception error) { result.Add(("startup auxiliary " + name, false, error.Message)); }
        }
        void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
        StartupAuxiliaryReport Parse(object[] items, bool services = true, bool tasks = true, bool truncated = false)
        {
            using var document = JsonDocument.Parse(JsonSerializer.Serialize(new { Items = items, ServicesSucceeded = services, TasksSucceeded = tasks, Truncated = truncated, CheckedUtc = "2026-01-01T12:00:00Z" }));
            return WindowsStartupAuxiliaryProvider.Parse(document.RootElement);
        }
        Test("services and tasks remain separately typed read-only", () =>
        {
            var report = Parse([
                new { Kind = "Service", Id = "fixture-service", Name = "Fixture service", Executable = "C:\\Fixture\\service.exe", State = "Running", StartMode = "Auto" },
                new { Kind = "Task", Id = "\\Fixture\\task", Name = "Fixture task", Executable = "C:\\Fixture\\task.exe", State = "Ready", Enabled = false }
            ]);
            Assert(report.Services.Single().Kind == "Service" && report.Tasks.Single().Kind == "Task" && report.Tasks.Single().State.StartsWith("Disabled"), "Types or enablement merged.");
            Assert(report.Services.Single().Id.StartsWith("service:") && report.Tasks.Single().Id.StartsWith("task:") && !report.Partial, "Readonly identities malformed.");
        });
        Test("arguments and task principals are never retained", () =>
        {
            var report = Parse([
                new { Kind = "Service", Id = "s", Name = "S", Executable = "\"C:\\Fixture Apps\\svc.exe\" --password secret-value", State = "Running", StartMode = "Auto", Arguments = "secret-value" },
                new { Kind = "Task", Id = "t", Name = "T", Executable = "C:\\Fixture\\task.exe --token private-token", State = "Ready", Enabled = true, UserId = "private-user", Arguments = "private-token" }
            ]);
            var serialized = JsonSerializer.Serialize(report);
            Assert(!serialized.Contains("secret-value") && !serialized.Contains("private-token") && !serialized.Contains("private-user"), "Unnecessary sensitive task/service data retained.");
            Assert(report.Services.Single().Command == "C:\\Fixture Apps\\svc.exe", "Executable path extraction failed.");
        });
        Test("partial denied source cannot imply empty healthy inventory", () =>
        {
            var report = Parse([], services: false);
            Assert(report.Partial && report.Status.Contains("Services unavailable or access denied") && report.Status.Contains("no empty-inventory conclusion"), "Denied source treated as empty success.");
        });
        Test("unknown state stays unknown", () =>
        {
            var report = Parse([new { Kind = "Task", Id = "t", Name = "T", Executable = "COM-handler", State = (string?)null, Enabled = (bool?)null }]);
            Assert(report.Tasks.Single().State.Contains("Enablement unknown") && report.Tasks.Single().State.Contains("Unknown") && report.Tasks.Single().Command.Contains("unavailable"), "Unknown task state or path invented.");
        });
        Test("malformed records preserve healthy subset as partial", () =>
        {
            var report = Parse([new { Kind = "Service", Id = "s", Name = "S", Executable = "C:\\Fixture\\svc.exe", State = "Stopped", StartMode = "Manual" }, new { Kind = "Task", Id = "", Name = "" }, "malformed"]);
            Assert(report.Partial && report.Services.Count == 1 && report.Tasks.Count == 0, "Malformed records destroyed valid subset or hid partial status.");
        });
        Test("missing acquisition or source-success schema rejected", () =>
        {
            foreach (string json in new[] { "{}", "{\"Items\":[]}", "{\"Items\":[],\"ServicesSucceeded\":true,\"TasksSucceeded\":true,\"CheckedUtc\":\"bad\"}" })
            {
                bool rejected = false; using var doc = JsonDocument.Parse(json);
                try { WindowsStartupAuxiliaryProvider.Parse(doc.RootElement); } catch (InvalidOperationException) { rejected = true; }
                Assert(rejected, "Unverified acquisition was accepted.");
            }
        });
        Test("record caps are bounded and visibly partial", () =>
        {
            var rows = Enumerable.Range(0, 1005).Select(i => (object)new { Kind = "Service", Id = "s" + i, Name = "S" + i, Executable = "C:\\Fixture\\s.exe", State = "Running", StartMode = "Auto" }).ToArray();
            var report = Parse(rows); Assert(report.Services.Count == 1000 && report.Partial, "Service cap not enforced.");
        });
        return result;
    }
}
