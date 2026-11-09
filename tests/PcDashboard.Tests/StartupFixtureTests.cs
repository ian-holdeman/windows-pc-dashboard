using System.ComponentModel;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using PcDashboard.Core;
using PcDashboard.Infrastructure;

public static class StartupFixtureTests
{
    public static List<(string Name, bool Passed, string Detail)> Run()
    {
        var results = new List<(string Name, bool Passed, string Detail)>();
        string root = Path.Combine(Path.GetTempPath(), "PcDashboard-startup-fixtures-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        void Test(string name, Action<string, FakeRegistry> body)
        {
            string folder = Path.Combine(root, Guid.NewGuid().ToString("N")); Directory.CreateDirectory(folder);
            var backend = new FakeRegistry(); backend.Values["Fixture editor"] = StartupRegistryValue.FromString("\"C:\\Fixture\\Editor.exe\" --quiet");
            try { body(folder, backend); results.Add(("startup " + name, true, "In-memory registry; isolated temporary backup files only.")); }
            catch (Exception error) { results.Add(("startup " + name, false, error.Message)); }
        }
        void Assert(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        StartupEntry Entry(FakeRegistry registry) => new("CurrentUser/Registry64/Run/Fixture editor", "Fixture editor", registry.Values["Fixture editor"].Command,
            "Fixture vendor", "Current user", "Login · registry Run", "Registered", "CurrentUser/Registry64 Run + StartupApproved");
        try
        {
            Test("backup durably precedes single selected removal", (folder, backend) =>
            {
                backend.Values["Other app"] = StartupRegistryValue.FromString("C:\\Fixture\\Other.exe");
                var manager = new StartupManager(folder, backend); var plan = manager.PrepareDisable(Entry(backend));
                backend.BeforeExchange = () => Assert(File.Exists(Path.Combine(folder, "startup-backups", plan.BackupId + ".json")), "Mutation happened before backup.");
                var result = manager.Execute(plan, plan.Approve());
                Assert(result.Succeeded && result.Changed && !backend.Values.ContainsKey("Fixture editor") && backend.Values.ContainsKey("Other app"), "Selected-only disable failed.");
                Assert(manager.ReadBackups().Single().CanRestore, "Verified absent entry not offered for conditional restore.");
            });
            Test("exact original type and Unicode bytes survive disable restore", (folder, backend) =>
            {
                var original = StartupRegistryValue.FromString("\"%LOCALAPPDATA%\\Fixture 雪\\Editor.exe\" --quiet", RegistryValueKind.ExpandString); backend.Values["Fixture editor"] = original;
                var manager = new StartupManager(folder, backend); var disable = manager.PrepareDisable(Entry(backend));
                Assert(manager.Execute(disable, disable.Approve()).Succeeded, "Disable failed.");
                var restore = manager.PrepareRestore(disable.BackupId); Assert(manager.Execute(restore, restore.Approve()).Succeeded, "Restore failed.");
                Assert(backend.Values["Fixture editor"] == original, "Raw bytes or ExpandString type changed.");
                Assert(!manager.ReadBackups().Single().CanRestore, "Existing restored value offered for overwrite.");
            });
            Test("newer change before disable survives", (folder, backend) =>
            {
                var manager = new StartupManager(folder, backend); var plan = manager.PrepareDisable(Entry(backend));
                var changed = StartupRegistryValue.FromString("C:\\Fixture\\New.exe"); backend.Values["Fixture editor"] = changed;
                var result = manager.Execute(plan, plan.Approve());
                Assert(!result.Changed && backend.Values["Fixture editor"] == changed, "Newer change removed.");
            });
            Test("atomic compare exchange rejects concurrent change", (folder, backend) =>
            {
                var manager = new StartupManager(folder, backend); var plan = manager.PrepareDisable(Entry(backend));
                backend.BeforeExchange = () => backend.Values["Fixture editor"] = StartupRegistryValue.FromString("C:\\Fixture\\Concurrent.exe");
                var result = manager.Execute(plan, plan.Approve());
                Assert(!result.Succeeded && !result.Changed && backend.Values["Fixture editor"].Command.Contains("Concurrent"), "Concurrent value lost.");
            });
            Test("restore never overwrites a newer registration", (folder, backend) =>
            {
                var manager = new StartupManager(folder, backend); var plan = manager.PrepareDisable(Entry(backend)); manager.Execute(plan, plan.Approve());
                var restore = manager.PrepareRestore(plan.BackupId); backend.Values["Fixture editor"] = StartupRegistryValue.FromString("C:\\Fixture\\New.exe");
                var result = manager.Execute(restore, restore.Approve()); Assert(!result.Changed && backend.Values["Fixture editor"].Command.Contains("New.exe"), "Restore overwrote newer state.");
            });
            Test("unwritable backup destination fails before mutation", (folder, backend) =>
            {
                File.WriteAllText(Path.Combine(folder, "startup-backups"), "file blocking directory");
                var manager = new StartupManager(folder, backend); var plan = manager.PrepareDisable(Entry(backend)); var result = manager.Execute(plan, plan.Approve());
                Assert(!result.Succeeded && !result.Changed && backend.ExchangeCalls == 0, "Backup failure did not fail closed.");
            });
            Test("tampered backup is never restored", (folder, backend) =>
            {
                var manager = new StartupManager(folder, backend); var plan = manager.PrepareDisable(Entry(backend)); manager.Execute(plan, plan.Approve());
                var restore = manager.PrepareRestore(plan.BackupId); string path = Path.Combine(folder, "startup-backups", plan.BackupId + ".json");
                var json = JsonNode.Parse(File.ReadAllText(path))!; json["Hash"] = "tampered"; File.WriteAllText(path, json.ToJsonString());
                var result = manager.Execute(restore, restore.Approve()); Assert(!result.Changed && !backend.Values.ContainsKey("Fixture editor"), "Tampered backup executed.");
                Assert(manager.ReadBackups().Count == 0 && manager.LastReadNotice is not null, "Corrupt backup exposed as valid.");
            });
            Test("malformed backup fails safely", (folder, backend) =>
            {
                string backup = Path.Combine(folder, "startup-backups"); Directory.CreateDirectory(backup);
                File.WriteAllText(Path.Combine(backup, Guid.NewGuid().ToString("N") + ".json"), "{\"Data\":null,\"Hash\":\"x\"}");
                var manager = new StartupManager(folder, backend); Assert(manager.ReadBackups().Count == 0 && manager.LastReadNotice is not null, "Malformed backup was trusted.");
            });
            Test("approval exactness and replay blocked", (folder, backend) =>
            {
                var manager = new StartupManager(folder, backend); var a = manager.PrepareDisable(Entry(backend)); var b = manager.PrepareDisable(Entry(backend));
                Assert(!manager.Execute(a, b.Approve()).Changed, "Different plan approval accepted.");
                Assert(manager.Execute(a, a.Approve()).Succeeded, "Correct approval rejected after invalid attempt.");
                Assert(!manager.Execute(a, a.Approve()).Changed && backend.ExchangeCalls == 1, "Used approval replayed.");
            });
            Test("security drivers machine and folder entries remain read only", (folder, backend) =>
            {
                var manager = new StartupManager(folder, backend); var entry = Entry(backend);
                Assert(!manager.CanDisable(entry with { Name = "Malwarebytes", Id = "CurrentUser/Registry64/Run/Malwarebytes" }, out _), "Security entry allowed.");
                Assert(!manager.CanDisable(entry with { Command = "C:\\NVIDIA\\driver.exe" }, out _), "Driver entry allowed.");
                Assert(!manager.CanDisable(entry with { Scope = "All users", Id = "LocalMachine/Registry64/Run/Fixture editor" }, out _), "Machine entry allowed.");
                Assert(!manager.CanDisable(entry with { Id = "C:\\Fixture\\Startup.lnk", Kind = "Login · Startup folder" }, out _), "Folder entry allowed.");
                bool rejected = false; try { manager.PrepareRestore("../../outside"); } catch (InvalidOperationException) { rejected = true; }
                Assert(rejected, "Arbitrary backup path accepted.");
            });
            Test("unsupported transaction is failure with no fallback", (folder, backend) =>
            {
                backend.FailTransaction = true; var manager = new StartupManager(folder, backend); var plan = manager.PrepareDisable(Entry(backend));
                var result = manager.Execute(plan, plan.Approve()); Assert(!result.Succeeded && !result.Changed && backend.Values.ContainsKey("Fixture editor"), "Transaction failure claimed success or fell back.");
            });
            Test("unsupported registry type is excluded", (folder, backend) =>
            {
                backend.Values["Fixture editor"] = StartupRegistryValue.FromString("C:\\Fixture\\Editor.exe", RegistryValueKind.Binary);
                bool rejected = false; try { new StartupManager(folder, backend).PrepareDisable(Entry(backend)); } catch (InvalidOperationException) { rejected = true; }
                Assert(rejected, "Non-string Run value allowed.");
            });
            Test("cancellation before atomic change does not mutate registry", (folder, backend) =>
            {
                var manager = new StartupManager(folder, backend); var plan = manager.PrepareDisable(Entry(backend)); using var cancellation = new CancellationTokenSource();
                backend.BeforeRead = cancellation.Cancel;
                var outcome = manager.Execute(plan, plan.Approve(), cancellation.Token);
                Assert(outcome.Status == "Cancelled" && !outcome.Changed && backend.ExchangeCalls == 0 && backend.Values.ContainsKey("Fixture editor"), "Cancellation ignored before new mutation.");
            });
        }
        finally
        {
            string canonical = Path.GetFullPath(root), temp = Path.GetFullPath(Path.GetTempPath());
            if (canonical.StartsWith(temp, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(canonical).StartsWith("PcDashboard-startup-fixtures-", StringComparison.Ordinal)) Directory.Delete(canonical, true);
        }
        return results;
    }
    private sealed class FakeRegistry : IStartupRegistry
    {
        public Dictionary<string, StartupRegistryValue> Values { get; } = [];
        public Action? BeforeExchange { get; set; }
        public Action? BeforeRead { get; set; }
        public bool FailTransaction { get; set; }
        public int ExchangeCalls { get; private set; }
        public StartupRegistryValue? Read(RegistryView view, string name) { BeforeRead?.Invoke(); return Values.GetValueOrDefault(name); }
        public bool CompareExchange(RegistryView view, string name, StartupRegistryValue? expected, StartupRegistryValue? desired)
        {
            ExchangeCalls++; BeforeExchange?.Invoke(); if (FailTransaction) throw new Win32Exception(6704);
            if (Read(view, name) != expected) return false;
            if (desired is null) Values.Remove(name); else Values[name] = desired; return true;
        }
    }
}
