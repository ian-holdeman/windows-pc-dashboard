using PcDashboard.Core;
using PcDashboard.Infrastructure;

public static class PackageUpdateFixtureTests
{
    private static readonly InstalledApp App = new("CurrentUser/Registry64/{11111111-2222-3333-4444-555555555555}", "Fixture editor", "1.0.0", "Fixture vendor", "64-bit registry", "CurrentUser uninstall registry", "MsiExec.exe /I{11111111-2222-3333-4444-555555555555}");
    private static UpdateCandidate Candidate => new("Fixture.Editor", App.Name, App.Version, "1.1.0", "WinGet / winget", "Unknown", DateTimeOffset.UnixEpoch, false);
    private static readonly PackageInstallerMetadata Metadata = new(Candidate.Id, App.Name, Candidate.AvailableVersion, App.Publisher, "msi", "https://fixture.invalid/editor.msi", new string('A', 64), false);
    private static readonly InstalledMsiIdentity Identity = new(App, "{11111111-2222-3333-4444-555555555555}", "{66666666-7777-8888-9999-AAAAAAAAAAAA}", "x64", "user", "fixture-only.msi");

    public static async Task<List<(string Name, bool Passed, string Detail)>> RunAsync()
    {
        var results = new List<(string Name, bool Passed, string Detail)>();
        async Task Test(string name, Func<Task> test)
        {
            try { await test(); results.Add(("package update " + name, true, "Fake source, metadata, payload and installer only; no network or host installation.")); }
            catch (Exception error) { results.Add(("package update " + name, false, error.Message)); }
        }
        void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
        async Task<(WindowsPackageUpdateManager Manager, UpdateCandidate Ready)> Prepare(FakeBackend backend, FakeClock? clock = null)
        {
            var manager = new WindowsPackageUpdateManager(backend: backend, clock: clock);
            var result = await manager.PrepareAsync([Candidate], [App], CancellationToken.None);
            Assert(result.Reviews.Single().Eligible, "Valid fixture metadata was deferred: " + result.Reviews.Single().Reason);
            return (manager, result.Candidates.Single());
        }
        async Task<ActionOutcome> Execute(WindowsPackageUpdateManager manager, UpdateCandidate ready, CancellationToken cancellation = default)
        {
            var plan = UpdatePolicy.Create([ready], [ready.Id], new());
            return (await UpdatePolicy.ExecuteAsync(plan, plan.Approve(), manager, cancellation)).Single();
        }

        await Test("exact metadata and explicit closed-app acknowledgement verify installed version", async () =>
        {
            var backend = new FakeBackend(); var (manager, ready) = await Prepare(backend); using (manager)
            {
                Assert(ready.RestartControlled && ready.Architecture == "x64" && ready.InstallerEvidenceId?.Length == 64, "Approval did not bind installer proof.");
                manager.ConfirmApplicationsClosed([ready]); var result = await Execute(manager, ready);
                Assert(result.Outcome == "Verified" && result.Changed && backend.StageCalls == 1 && backend.InstallCalls == 1 && backend.Payloads.Single().Disposed, "Exact reviewed update did not complete and release its lease.");
            }
        });
        await Test("pending restart remains visible after version verification", async () =>
        {
            var backend = new FakeBackend { ExitCode = 3010 }; var (manager, ready) = await Prepare(backend); using (manager)
            {
                manager.ConfirmApplicationsClosed([ready]); var result = await Execute(manager, ready);
                Assert(result.Outcome == "Verified" && result.Detail.Contains("restart required", StringComparison.OrdinalIgnoreCase) && backend.InstallCalls == 1, "Version verification erased restart-required outcome.");
            }
        });
        await Test("unacknowledged app and tampered acknowledgement cannot stage or install", async () =>
        {
            var backend = new FakeBackend(); var (manager, ready) = await Prepare(backend); using (manager)
            {
                manager.ConfirmApplicationsClosed([ready with { InstallerEvidenceId = "different" }]); var result = await Execute(manager, ready);
                Assert(result.Outcome == "Changed" && backend.StageCalls == 0 && backend.InstallCalls == 0, "Unacknowledged target staged or executed.");
            }
        });
        await Test("same-version changed payload hash or URL cannot execute", async () =>
        {
            foreach (var changed in new[] { Metadata with { InstallerSha256 = new string('B', 64) }, Metadata with { InstallerUrl = "https://fixture.invalid/replaced.msi" } })
            {
                var backend = new FakeBackend(); var (manager, ready) = await Prepare(backend); using (manager)
                {
                    manager.ConfirmApplicationsClosed([ready]); backend.CurrentMetadata = changed; var result = await Execute(manager, ready);
                    Assert(result.Outcome == "Changed" && backend.StageCalls == 0 && backend.InstallCalls == 0, "Mutable package metadata bypassed review.");
                }
            }
        });
        await Test("source or installed identity change defers before download", async () =>
        {
            foreach (bool sourceChange in new[] { true, false })
            {
                var backend = new FakeBackend(); var (manager, ready) = await Prepare(backend); using (manager)
                {
                    manager.ConfirmApplicationsClosed([ready]); if (sourceChange) backend.OfficialSource = false; else backend.CurrentIdentity = Identity with { Architecture = "arm64" };
                    var result = await Execute(manager, ready); Assert(result.Outcome == "Changed" && backend.StageCalls == 0 && backend.InstallCalls == 0, "Changed source/identity executed.");
                }
            }
        });
        await Test("installed target changing during staging releases payload and never installs", async () =>
        {
            var backend = new FakeBackend(); var (manager, ready) = await Prepare(backend); using (manager)
            {
                manager.ConfirmApplicationsClosed([ready]); backend.AfterStage = () => backend.CurrentIdentity = null; var result = await Execute(manager, ready);
                Assert(result.Outcome == "Changed" && backend.InstallCalls == 0 && backend.Payloads.Single().Disposed, "Target changed while downloading but install still ran.");
            }
        });
        await Test("review expires and cannot replay a consumed payload", async () =>
        {
            var clock = new FakeClock(); var backend = new FakeBackend(); var (manager, ready) = await Prepare(backend, clock); using (manager)
            {
                manager.ConfirmApplicationsClosed([ready]); clock.Advance(901); var result = await Execute(manager, ready);
                Assert(result.Outcome == "Changed" && backend.StageCalls == 0, "Expired review staged data.");
            }
            backend = new FakeBackend(); (manager, ready) = await Prepare(backend); using (manager)
            {
                manager.ConfirmApplicationsClosed([ready]); await Execute(manager, ready); var replay = await Execute(manager, ready);
                Assert(replay.Outcome == "Changed" && backend.InstallCalls == 1, "Consumed metadata plan installed twice.");
            }
        });
        await Test("dependencies non-MSI and untrusted metadata remain deferred", async () =>
        {
            foreach (var invalid in new[] { Metadata with { HasDependencies = true }, Metadata with { InstallerType = "exe" }, Metadata with { InstallerUrl = "http://fixture.invalid/installer.msi" }, Metadata with { InstallerSha256 = "unknown" }, Metadata with { Id = "Another.App" }, Metadata with { Version = "2.0" } })
            {
                var backend = new FakeBackend { CurrentMetadata = invalid }; using var manager = new WindowsPackageUpdateManager(backend: backend);
                var result = await manager.PrepareAsync([Candidate], [App], CancellationToken.None);
                Assert(!result.Reviews.Single().Eligible && !result.Candidates.Single().RestartControlled && backend.StageCalls == 0 && backend.InstallCalls == 0, "Unsupported/untrusted package became executable.");
            }
        });
        await Test("ambiguous or wrong installed mapping cannot become ready", async () =>
        {
            foreach (var apps in new IReadOnlyList<InstalledApp>[] { [], [App, App with { Id = "another-entry" }], [App with { Publisher = "Different vendor" }], [App with { Version = "0.9.0" }] })
            {
                var backend = new FakeBackend(); using var manager = new WindowsPackageUpdateManager(backend: backend);
                var result = await manager.PrepareAsync([Candidate], apps, CancellationToken.None);
                Assert(!result.Reviews.Single().Eligible && backend.StageCalls == 0, "Unverified inventory mapping accepted.");
            }
        });
        await Test("cancelled payload staging never starts an installer", async () =>
        {
            using var cancellation = new CancellationTokenSource(); var backend = new FakeBackend { StageCancellation = cancellation };
            var (manager, ready) = await Prepare(backend); using (manager)
            {
                manager.ConfirmApplicationsClosed([ready]); var result = await Execute(manager, ready, cancellation.Token);
                Assert(result.Outcome == "Cancelled" && !result.Changed && backend.InstallCalls == 0, "Cancelled download still launched installer.");
            }
        });
        await Test("version mismatch and installer failure remain truthful", async () =>
        {
            var backend = new FakeBackend { VerifiedVersion = "1.0.0" }; var (manager, ready) = await Prepare(backend); using (manager)
            {
                manager.ConfirmApplicationsClosed([ready]); var result = await Execute(manager, ready);
                Assert(result.Outcome == "Unverified" && result.Changed, "Requested version mismatch reported successful verification.");
            }
            foreach (var code in new[] { 1603, 1602, 1223 })
            {
                backend = new FakeBackend { ExitCode = code }; (manager, ready) = await Prepare(backend); using (manager)
                {
                    manager.ConfirmApplicationsClosed([ready]); var result = await Execute(manager, ready);
                    Assert(result.Outcome == (code == 1603 ? "Failed" : "Cancelled") && result.Detail.Contains("partial effects"), "Failed installer effects were misrepresented.");
                }
            }
        });
        await Test("hold and skipped version block even a fully prepared installer", async () =>
        {
            foreach (bool hold in new[] { true, false })
            {
                var backend = new FakeBackend(); var (manager, ready) = await Prepare(backend); using (manager)
                {
                    manager.ConfirmApplicationsClosed([ready]); var prefs = new UserPreferences(); if (hold) prefs.HeldUpdates.Add(ready.Id); else prefs.SkippedVersions[ready.Id] = ready.AvailableVersion;
                    var plan = UpdatePolicy.Create([ready], [ready.Id], prefs); var result = (await UpdatePolicy.ExecuteAsync(plan, plan.Approve(), manager, CancellationToken.None)).Single();
                    Assert(result.Outcome == "Deferred" && backend.StageCalls == 0 && backend.InstallCalls == 0, "User hold/skip was bypassed after metadata preparation.");
                }
            }
        });
        await Test("disposing a running manager preserves its pinned installer lease until completion", async () =>
        {
            var completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var backend = new FakeBackend { InstallCompletion = completion.Task }; var (manager, ready) = await Prepare(backend);
            manager.ConfirmApplicationsClosed([ready]); Assert(await manager.RevalidateAsync(ready.Id, CancellationToken.None) == ready, "Valid payload failed staging.");
            var execution = manager.ExecuteAsync(ready, CancellationToken.None);
            Assert(backend.InstallCalls == 1 && !execution.IsCompleted, "Fixture installer was not pending.");
            manager.Dispose(); bool remainedPinned = !backend.Payloads.Single().Disposed;
            completion.SetResult(0); var outcome = await execution;
            Assert(remainedPinned && outcome.Changed && backend.Payloads.Single().Disposed && await manager.RevalidateAsync(ready.Id, CancellationToken.None) is null,
                "Dispose broke a running installer lease or left disposed manager executable.");
        });
        await Test("failed revalidation invalidates an earlier staged payload", async () =>
        {
            var backend = new FakeBackend(); var (manager, ready) = await Prepare(backend); using (manager)
            {
                manager.ConfirmApplicationsClosed([ready]); await manager.RevalidateAsync(ready.Id, CancellationToken.None);
                backend.CurrentMetadata = Metadata with { InstallerSha256 = new string('B', 64) };
                Assert(await manager.RevalidateAsync(ready.Id, CancellationToken.None) is null, "Changed metadata unexpectedly revalidated.");
                var result = await manager.ExecuteAsync(ready, CancellationToken.None);
                Assert(result.Outcome == "Rejected" && backend.InstallCalls == 0 && backend.Payloads.Single().Disposed, "Earlier payload survived failed fresh validation.");
            }
        });
        await Test("security driver and anti-cheat inventory stays outside updates", async () =>
        {
            foreach (var name in new[] { "Fixture security", "Fixture graphics driver", "Fixture anti-cheat" })
            {
                var backend = new FakeBackend { CurrentMetadata = Metadata with { Name = name } }; using var manager = new WindowsPackageUpdateManager(backend: backend);
                var result = await manager.PrepareAsync([Candidate with { Name = name }], [App with { Name = name }], CancellationToken.None);
                Assert(!result.Reviews.Single().Eligible && backend.StageCalls == 0 && backend.InstallCalls == 0, "Protected software qualified for the ordinary package workflow.");
            }
        });
        return results;
    }

    private sealed class Payload : IPinnedMsiPayload
    {
        public string Path => "fixture-only-no-file.msi";
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }
    private sealed class FakeBackend : IWindowsPackageUpdateBackend
    {
        public bool OfficialSource = true;
        public PackageInstallerMetadata CurrentMetadata = Metadata;
        public InstalledMsiIdentity? CurrentIdentity = Identity;
        public int StageCalls, InstallCalls, ExitCode;
        public string? VerifiedVersion = Candidate.AvailableVersion;
        public Action? AfterStage;
        public CancellationTokenSource? StageCancellation;
        public Task<int>? InstallCompletion;
        public List<Payload> Payloads { get; } = [];
        public Task<bool> IsOfficialSourceAsync(CancellationToken cancellationToken) => Task.FromResult(OfficialSource);
        public Task<PackageInstallerMetadata> ReadMetadataAsync(UpdateCandidate candidate, string? architecture, string? scope, CancellationToken cancellationToken) => Task.FromResult(CurrentMetadata);
        public InstalledMsiIdentity? ReadInstalledIdentity(InstalledApp app) => CurrentIdentity;
        public Task<IPinnedMsiPayload> StageAsync(PackageInstallerMetadata metadata, InstalledMsiIdentity installed, CancellationToken cancellationToken)
        {
            StageCalls++; StageCancellation?.Cancel(); cancellationToken.ThrowIfCancellationRequested();
            var payload = new Payload(); Payloads.Add(payload); AfterStage?.Invoke(); return Task.FromResult<IPinnedMsiPayload>(payload);
        }
        public Task<int> InstallAsync(IPinnedMsiPayload payload) { if (((Payload)payload).Disposed) throw new IOException("Fixture payload lease already disposed"); InstallCalls++; return InstallCompletion ?? Task.FromResult(ExitCode); }
        public Task<string?> ReadInstalledVersionAsync(InstalledMsiIdentity before, string expectedVersion, CancellationToken cancellationToken) => Task.FromResult(VerifiedVersion);
    }
}
