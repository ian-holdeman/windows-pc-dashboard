using PcDashboard.Core;
using PcDashboard.Infrastructure;

public static class AppxRemovalFixtureTests
{
    private const string FullName = "Fixture.Editor_1.0.0.0_x64__abcdefghijklm";
    private static readonly InstalledApp App = new("appx:" + FullName, "Fixture.Editor", "1.0.0.0", "CN=Fixture", "X64", "Current-user Appx/MSIX package API");
    private static readonly AppxRemovalSnapshot Snapshot = new(App, FullName, "Fixture.Editor_abcdefghijklm", Path.GetFullPath("fixture-package"), false, false, false, "Store", "Ok", 0, false);
    public static async Task<List<(string Name, bool Passed, string Detail)>> RunAsync()
    {
        var results = new List<(string Name, bool Passed, string Detail)>();
        async Task Test(string name, Func<Task> test)
        { try { await test(); results.Add(("Appx removal " + name, true, "Fake package backend only; no host package removed.")); } catch (Exception e) { results.Add(("Appx removal " + name, false, e.Message)); } }
        static void Check(bool value) { if (!value) throw new InvalidOperationException("Fixture assertion failed."); }
        await Test("preparation is read-only and exact approval verifies removal", async () =>
        {
            var backend = new Backend(); var manager = new AppUninstallManager(appxBackend: backend);
            var plan = await manager.PrepareAsync(App, default); Check(backend.Removes == 0 && plan.Kind == "Current-user Appx/MSIX");
            var result = await manager.ExecuteAsync(plan, plan.Approve(), true, default);
            Check(result.Succeeded && result.Changed && !result.RestartRequired && backend.Removes == 1);
            Check(!(await manager.ExecuteAsync(plan, plan.Approve(), true, default)).Succeeded && backend.Removes == 1);
        });
        await Test("closed-app acknowledgement is mandatory", async () =>
        {
            var backend = new Backend(); var manager = new AppUninstallManager(appxBackend: backend); var plan = await manager.PrepareAsync(App, default);
            Check(!(await manager.ExecuteAsync(plan, plan.Approve(), false, default)).Changed && backend.Removes == 0);
        });
        await Test("changed snapshot and wrong approval never remove", async () =>
        {
            var backend = new Backend(); var manager = new AppUninstallManager(appxBackend: backend); var plan = await manager.PrepareAsync(App, default);
            Check(!(await manager.ExecuteAsync(plan, new("other", plan.Fingerprint), true, default)).Changed);
            backend.Current = Snapshot with { App = App with { Version = "2.0.0.0" } };
            Check(!(await manager.ExecuteAsync(plan, plan.Approve(), true, default)).Changed && backend.Removes == 0);
        });
        await Test("in-use and newly unresolved usage never remove", async () =>
        {
            var backend = new Backend(); var manager = new AppUninstallManager(appxBackend: backend); var plan = await manager.PrepareAsync(App, default);
            backend.Usage = new(1, 0); Check(!(await manager.ExecuteAsync(plan, plan.Approve(), true, default)).Changed && backend.Removes == 0);
            backend.Usage = new(0, 0); plan = await manager.PrepareAsync(App, default); backend.Usage = new(0, 1);
            Check(!(await manager.ExecuteAsync(plan, plan.Approve(), true, default)).Changed && backend.Removes == 0);
        });
        await Test("protected/system/framework/dependent packages are blocked", () =>
        {
            foreach (var package in new[] { Snapshot with { NonRemovable = true }, Snapshot with { IsFramework = true }, Snapshot with { IsResourcePackage = true },
                Snapshot with { SignatureKind = "System" }, Snapshot with { HasServices = true }, Snapshot with { Dependents = 1 }, Snapshot with { Status = "Modified" }, Snapshot with { App = App with { Name = "Microsoft.DesktopAppInstaller" } } })
                Check(!WindowsAppxRemovalBackend.CanRemove(package, out _));
            return Task.CompletedTask;
        });
        await Test("unknown usage prevents preparation", async () =>
        {
            var manager = new AppUninstallManager(appxBackend: new Backend { Usage = new(0, 1) }); bool rejected = false;
            try { await manager.PrepareAsync(App, default); } catch (InvalidOperationException) { rejected = true; }
            Check(rejected);
        });
        await Test("cancellation before action preserves host", async () =>
        {
            var backend = new Backend(); var manager = new AppUninstallManager(appxBackend: backend); var plan = await manager.PrepareAsync(App, default);
            var result = await manager.ExecuteAsync(plan, plan.Approve(), true, new CancellationToken(true)); Check(result.Status == "Cancelled" && backend.Removes == 0);
        });
        await Test("postverification failure retains completed mutation", async () =>
        {
            var backend = new Backend { ThrowAfterRemoval = true }; var manager = new AppUninstallManager(appxBackend: backend); var plan = await manager.PrepareAsync(App, default);
            var result = await manager.ExecuteAsync(plan, plan.Approve(), true, default); Check(!result.Succeeded && result.Changed && result.EffectsUnknown);
        });
        await Test("boundary recheck blocked outcome is honest", async () =>
        {
            var backend = new Backend { BlockAtBoundary = true }; var manager = new AppUninstallManager(appxBackend: backend); var plan = await manager.PrepareAsync(App, default);
            var result = await manager.ExecuteAsync(plan, plan.Approve(), true, default); Check(!result.Changed && result.Status == "Blocked" && !result.EffectsUnknown);
        });
        await Test("exact native action arguments contain no imported shell code", () =>
        {
            var info = WindowsAppxRemovalBackend.CreateStartInfo(Snapshot, true);
            Check(!info.UseShellExecute && info.CreateNoWindow && info.ArgumentList.Count == 4 && info.ArgumentList[2] == "-EncodedCommand");
            var script = System.Text.Encoding.Unicode.GetString(Convert.FromBase64String(info.ArgumentList[3]));
            Check(script.Contains("Remove-AppxPackage -Package $expected.PackageFullName -Confirm:$false") && !script.Contains("-AllUsers") && !script.Contains("Stop-Process") && !script.Contains("Restart-Computer"));
            Check(info.Environment["PCDASH_APPX_REMOVE"] == "1" && info.Environment["PCDASH_APPX_EXPECTED"]!.Contains(FullName));
            bool rejected = false; try { WindowsAppxRemovalBackend.ValidateFullName(FullName + "; bad-command"); } catch (InvalidOperationException) { rejected = true; }
            Check(rejected); return Task.CompletedTask;
        });
        return results;
    }
    private sealed class Backend : IAppxRemovalBackend
    {
        public AppxRemovalSnapshot? Current = Snapshot;
        public PackageProcessCheck Usage = new(0, 0);
        public int Removes;
        public bool ThrowAfterRemoval, BlockAtBoundary;
        public Task<AppxRemovalSnapshot?> ReadAsync(string name, CancellationToken ct) { ct.ThrowIfCancellationRequested(); if (Removes > 0 && ThrowAfterRemoval) throw new IOException("Fixture verify failure"); return Task.FromResult(Current); }
        public Task<PackageProcessCheck> CheckUsageAsync(AppxRemovalSnapshot package, CancellationToken ct) { ct.ThrowIfCancellationRequested(); return Task.FromResult(Usage); }
        public Task<AppxRemovalOutcome> RemoveAsync(AppxRemovalSnapshot package)
        {
            if (BlockAtBoundary) return Task.FromResult(new AppxRemovalOutcome("Blocked", false, false, "Fixture boundary recheck"));
            Removes++; Current = null; return Task.FromResult(new AppxRemovalOutcome("Removed", true, false, "Fixture removal"));
        }
    }
}
