using System.ComponentModel;
using PcDashboard.Core;
using PcDashboard.Infrastructure;

public static class UninstallFixtureTests
{
    private const string Product = "{12345678-1234-1234-1234-123456789ABC}";
    private static InstalledApp App() => new("CurrentUser/Registry64/" + Product, "Fixture editor", "1.0", "Fixture vendor", "64-bit registry", "CurrentUser uninstall registry", "MsiExec.exe /I" + Product);
    public static async Task<List<(string Name, bool Passed, string Detail)>> RunAsync()
    {
        var results = new List<(string Name, bool Passed, string Detail)>();
        async Task Test(string name, Func<Task> test)
        {
            try { await test(); results.Add(("uninstall " + name, true, "Fixture backend only; no installed app was changed.")); }
            catch (Exception error) { results.Add(("uninstall " + name, false, error.Message)); }
        }
        void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
        await Test("only exact registry-matched MSI commands qualify", () =>
        {
            var manager = new MsiUninstallManager(new FakeBackend()); var app = App();
            Assert(manager.CanPrepare(app, out _), "Ordinary exact MSI command rejected.");
            foreach (var command in new[] { "cmd /c evil", "vendor.exe /uninstall", "MsiExec.exe /X" + Product + " /forcerestart", "MsiExec.exe /X{99999999-1234-1234-1234-123456789ABC}", "C:\\Fixture\\msiexec.exe /X" + Product })
                Assert(!manager.CanPrepare(app with { UninstallCommand = command }, out _), "Untrusted command qualified: " + command);
            Assert(!manager.CanPrepare(app with { Id = "CurrentUser/Registry64/not-a-guid" }, out _), "Non-GUID registry product accepted.");
            Assert(!manager.CanPrepare(app with { Name = "Malwarebytes" }, out _), "Security app qualified.");
            Assert(!manager.CanPrepare(app with { Name = "Graphics driver" }, out _), "Driver qualified."); return Task.CompletedTask;
        });
        await Test("typed arguments enforce no restart and no shell", () =>
        {
            var info = WindowsMsiUninstallBackend.CreateStartInfo(Product);
            Assert(!info.UseShellExecute && info.FileName.Equals(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "msiexec.exe"), StringComparison.OrdinalIgnoreCase), "Untrusted executable route.");
            Assert(info.ArgumentList.SequenceEqual(new[] { "/x", Product, "/passive", "/norestart", "REBOOT=ReallySuppress", "MSIRESTARTMANAGERCONTROL=Disable" }), "No-restart or no-shutdown argument missing.");
            bool rejected = false; try { WindowsMsiUninstallBackend.CreateStartInfo(Product + " /forcerestart"); } catch (InvalidOperationException) { rejected = true; }
            Assert(rejected, "Argument injection accepted."); return Task.CompletedTask;
        });
        await Test("closed-app confirmation required before starting", async () =>
        {
            var backend = new FakeBackend(); var manager = new MsiUninstallManager(backend); var plan = manager.Prepare(App());
            var result = await manager.ExecuteAsync(plan, plan.Approve(), false, CancellationToken.None);
            Assert(result.Status == "Not confirmed" && backend.Calls == 0, "Uninstall began without closed-app confirmation.");
        });
        await Test("MSI product identity mismatch blocks removal plan", () =>
        {
            var backend = new FakeBackend { IdentityMatches = false }; bool rejected = false;
            try { new MsiUninstallManager(backend).Prepare(App()); } catch (InvalidOperationException) { rejected = true; }
            Assert(rejected && backend.Calls == 0, "Registry label spoofed an unrelated MSI product."); return Task.CompletedTask;
        });
        await Test("success requires both product and exact registry absence", async () =>
        {
            var backend = new FakeBackend(); var manager = new MsiUninstallManager(backend); var plan = manager.Prepare(App());
            var result = await manager.ExecuteAsync(plan, plan.Approve(), true, CancellationToken.None);
            Assert(result.Succeeded && result.Changed && result.Status == "Removed" && !result.RestartRequired, "Verified removal not reported.");
        });
        await Test("pending reboot is reported without executing a reboot", async () =>
        {
            var backend = new FakeBackend { ExitCode = 3010 }; var manager = new MsiUninstallManager(backend); var plan = manager.Prepare(App());
            var result = await manager.ExecuteAsync(plan, plan.Approve(), true, CancellationToken.None);
            Assert(result.Succeeded && result.RestartRequired && backend.Calls == 1, "Pending restart outcome incorrect.");
        });
        await Test("MSI ABSENT state is not mislabeled removed", async () =>
        {
            var backend = new FakeBackend { StateAfter = 2 }; var manager = new MsiUninstallManager(backend); var plan = manager.Prepare(App());
            var result = await manager.ExecuteAsync(plan, plan.Approve(), true, CancellationToken.None);
            Assert(!result.Succeeded && result.Status == "Unverified" && result.EffectsUnknown, "Other-user install incorrectly called removed.");
        });
        await Test("remaining registry or installed product makes success unverified", async () =>
        {
            foreach (var backend in new[] { new FakeBackend { RemoveEntry = false }, new FakeBackend { StateAfter = 5 } })
            {
                var manager = new MsiUninstallManager(backend); var plan = manager.Prepare(App()); var result = await manager.ExecuteAsync(plan, plan.Approve(), true, CancellationToken.None);
                Assert(!result.Succeeded && result.Status == "Unverified", "Incomplete removal verified.");
            }
        });
        await Test("changed reviewed target never starts", async () =>
        {
            var backend = new FakeBackend(); var manager = new MsiUninstallManager(backend); var plan = manager.Prepare(App()); backend.Entry = App() with { Version = "2.0" };
            var result = await manager.ExecuteAsync(plan, plan.Approve(), true, CancellationToken.None);
            Assert(result.Status == "Changed" && backend.Calls == 0, "Changed target executed.");
        });
        await Test("exact single-use approval blocks tampering and replay", async () =>
        {
            var backend = new FakeBackend(); var manager = new MsiUninstallManager(backend); var a = manager.Prepare(App()); var b = manager.Prepare(App());
            Assert((await manager.ExecuteAsync(a, b.Approve(), true, CancellationToken.None)).Status == "Rejected", "Different plan approval accepted.");
            Assert((await manager.ExecuteAsync(a, a.Approve(), true, CancellationToken.None)).Succeeded, "Correct plan failed.");
            Assert((await manager.ExecuteAsync(a, a.Approve(), true, CancellationToken.None)).Status == "Rejected" && backend.Calls == 1, "Used approval executed twice.");
        });
        await Test("cancellation before start is side-effect free", async () =>
        {
            var backend = new FakeBackend(); var manager = new MsiUninstallManager(backend); var plan = manager.Prepare(App());
            using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
            var result = await manager.ExecuteAsync(plan, plan.Approve(), true, cancellation.Token);
            Assert(result.Status == "Cancelled" && !result.EffectsUnknown && backend.Calls == 0, "Cancelled-before-start operation ran.");
        });
        await Test("cancellation after launch does not hide completed removal", async () =>
        {
            using var cancellation = new CancellationTokenSource(); var backend = new FakeBackend { Started = cancellation.Cancel };
            var manager = new MsiUninstallManager(backend); var plan = manager.Prepare(App());
            var result = await manager.ExecuteAsync(plan, plan.Approve(), true, cancellation.Token);
            Assert(result.Succeeded && result.Changed && backend.Calls == 1, "Completed uninstall hidden by cancellation.");
        });
        await Test("installer errors and UAC cancellation remain distinct from success", async () =>
        {
            foreach (int code in new[] { 1602, 1223, 1603, 1618 })
            {
                var backend = new FakeBackend { ExitCode = code }; var manager = new MsiUninstallManager(backend); var plan = manager.Prepare(App());
                var result = await manager.ExecuteAsync(plan, plan.Approve(), true, CancellationToken.None);
                Assert(!result.Succeeded && result.Status == (code is 1602 or 1223 ? "Cancelled" : "Failed"), "Exit code misclassified.");
            }
            var denied = new FakeBackend { ThrowUac = true }; var deniedManager = new MsiUninstallManager(denied); var deniedPlan = deniedManager.Prepare(App());
            Assert((await deniedManager.ExecuteAsync(deniedPlan, deniedPlan.Approve(), true, CancellationToken.None)).Status == "Cancelled", "UAC dismissal not cancellation.");
        });
        return results;
    }
    private sealed class FakeBackend : IAppUninstallBackend
    {
        public InstalledApp? Entry { get; set; } = App();
        public int ExitCode { get; init; }
        public int StateAfter { get; init; } = -1;
        public bool RemoveEntry { get; init; } = true;
        public bool ThrowUac { get; init; }
        public bool IdentityMatches { get; init; } = true;
        public Action? Started { get; init; }
        public int Calls { get; private set; }
        public InstalledApp? ReadInstalledEntry(string id) => Entry;
        public int QueryProductState(string productCode) => Calls == 0 ? 5 : StateAfter;
        public bool MatchesProductIdentity(InstalledApp app, string productCode) => IdentityMatches;
        public Task<int> RunUninstallAsync(string productCode)
        {
            Calls++; Started?.Invoke(); if (ThrowUac) throw new Win32Exception(1223);
            if (RemoveEntry && ExitCode is 0 or 3010) Entry = null;
            return Task.FromResult(ExitCode);
        }
    }
}
