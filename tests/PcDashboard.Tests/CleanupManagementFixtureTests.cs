using System.Text.Json;
using PcDashboard.Core;
using PcDashboard.Infrastructure;

internal static class CleanupManagementFixtureTests
{
    public static List<(string Name, bool Passed, string Detail)> Run()
    {
        var results = new List<(string, bool, string)>();
        void Test(string name, Action test) { try { test(); results.Add((name, true, "Fake Recycle Bin adapter or generated rule cache only")); } catch (Exception error) { results.Add((name, false, error.Message)); } }
        void Async(string name, Func<Task> test) => Test(name, () => test().GetAwaiter().GetResult());
        void Check(bool value, string detail) { if (!value) throw new InvalidOperationException(detail); }
        Async("bin inspect is read-only and preserves per-volume totals", async () =>
        {
            var fake = new FakeBins(); var service = new RecycleBinService(fake); var rows = await service.InspectAsync(default);
            Check(rows.Count == 2 && rows[0].Bytes == 300 && fake.EmptyCalls == 0, "Inspection lost totals or invoked empty.");
        });
        Async("bin review requires nonempty explicit distinct supported volumes", async () =>
        {
            var fake = new FakeBins(); var service = new RecycleBinService(fake); var a = fake.Rows[0];
            foreach (var selection in new[] { Array.Empty<RecycleBinVolume>(), new[] { a, a }, new[] { a with { RootPath = "" } }, new[] { a with { ItemCount = 0 } }, new[] { a with { VolumeId = "C:" } } })
            { bool rejected = false; try { await service.PrepareAsync(selection, default); } catch (InvalidOperationException) { rejected = true; } Check(rejected, "Invalid review accepted."); }
            Check(fake.EmptyCalls == 0, "Preparation invoked empty.");
        });
        Async("bin exact immutable review and explicit irreversible acknowledgment", async () =>
        {
            var fake = new FakeBins(); var service = new RecycleBinService(fake); var selection = new[] { fake.Rows[0] }; var plan = await service.PrepareAsync(selection, default); selection[0] = fake.Rows[1];
            Check(plan.Volumes[0].RootPath == @"C:\" && plan.Consequence.Contains("items arriving") && plan.Consequence.Contains("Permanently"), "Selection or consequence lost.");
            bool rejected = false; try { await service.ExecuteAsync(plan, plan.Approve(), false, default); } catch (InvalidOperationException) { rejected = true; }
            Check(rejected && fake.EmptyCalls == 0, "Missing acknowledgment emptied.");
            var done = await service.ExecuteAsync(plan, plan.Approve(), true, default); Check(done.Single().Succeeded && fake.EmptyCalls == 1, "Approved empty not verified.");
        });
        Async("bin approval rejects fingerprint mismatch replay and expiry", async () =>
        {
            var fake = new FakeBins(); var clock = new FakeClock(); var service = new RecycleBinService(fake, clock); var plan = await service.PrepareAsync([fake.Rows[0]], default);
            async Task Rejected(RecycleBinApproval approval) { bool rejected = false; try { await service.ExecuteAsync(plan, approval, true, default); } catch (InvalidOperationException) { rejected = true; } Check(rejected, "Invalid approval accepted."); }
            await Rejected(new(plan.Id, "changed")); clock.Advance(901); await Rejected(plan.Approve()); await Rejected(plan.Approve()); Check(fake.EmptyCalls == 0, "Expired approval emptied.");
        });
        Async("bin same-count replacement and volume remount invalidate review", async () =>
        {
            foreach (bool remount in new[] { false, true })
            {
                var fake = new FakeBins(); var service = new RecycleBinService(fake); var plan = await service.PrepareAsync([fake.Rows[0]], default);
                fake.Rows[0] = remount ? fake.Rows[0] with { VolumeId = fake.Rows[1].VolumeId } : fake.Rows[0] with { SnapshotFingerprint = new string('E', 64) };
                var result = await service.ExecuteAsync(plan, plan.Approve(), true, default); Check(result.Single().Status == "Changed" && fake.EmptyCalls == 0, "Changed bin emptied.");
            }
        });
        Async("bin cancellation after completion preserves earlier result", async () =>
        {
            var fake = new FakeBins(); var service = new RecycleBinService(fake); using var cancel = new CancellationTokenSource(); fake.AfterEmpty = cancel.Cancel;
            var p = await service.PrepareAsync(fake.Rows, default); var result = await service.ExecuteAsync(p, p.Approve(), true, cancel.Token);
            Check(result[0].Succeeded && result[1].Status == "Cancelled" && fake.EmptyCalls == 1, "Cancellation rewrote completion or started next volume.");
        });
        Async("bin native failure and new arrivals never claim reclaimed bytes", async () =>
        {
            var fake = new FakeBins { LeaveContents = true, Result = unchecked((int)0x80004005) }; var service = new RecycleBinService(fake); var p = await service.PrepareAsync([fake.Rows[0]], default);
            var result = (await service.ExecuteAsync(p, p.Approve(), true, default)).Single(); Check(!result.Succeeded && result.EffectsUnknown && result.ReportedBytesAfter == 300, "Failure looked successful.");
            fake.Result = 0; p = await service.PrepareAsync([fake.Rows[0]], default); result = (await service.ExecuteAsync(p, p.Approve(), true, default)).Single();
            Check(!result.Succeeded && result.Status == "Unverified", "Nonempty post-state looked verified.");
        });
        Async("bin thrown post-launch result retains uncertain effects", async () =>
        {
            var fake = new FakeBins { ThrowOnEmpty = true }; var service = new RecycleBinService(fake); var p = await service.PrepareAsync([fake.Rows[0]], default);
            var result = (await service.ExecuteAsync(p, p.Approve(), true, default)).Single(); Check(result.EffectsUnknown && result.Status == "Unverified", "Adapter failure claimed no effects.");
        });
        Async("bin failed outcome callback stops subsequent volumes", async () =>
        {
            var fake = new FakeBins(); var service = new RecycleBinService(fake); var p = await service.PrepareAsync(fake.Rows, default);
            var result = await service.ExecuteAsync(p, p.Approve(), true, default, _ => throw new IOException("fixture"));
            Check(result[0].Succeeded && result[0].Detail.Contains("recording failed") && fake.EmptyCalls == 1 && result[1].Status == "Cancelled", "History failure hid result or continued destructive work.");
        });
        string root = Path.Combine(Path.GetTempPath(), "PcDashboardRuleFixture-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            CustomCleanupRule Rule(string id = "rule") => new(id, "Fixture logs", Path.Combine(root, "source"), "*.log", 14, true);
            Test("custom rule cache roundtrips only definitions and immutable copies", () =>
            {
                var store = new CustomCleanupRuleStore(Path.Combine(root, "roundtrip")); var rule = Rule(); Check(store.Save([rule]), "Rule save failed.");
                var saved = new CustomCleanupRuleStore(Path.Combine(root, "roundtrip")).Load(); Check(saved.Single() == rule, "Rule roundtrip changed fields.");
                string json = File.ReadAllText(store.CachePath); Check(!json.Contains("Approved") && !json.Contains("Selected"), "Saved approval or selection.");
            });
            Test("custom rules reject traversal patterns ages roots duplicates and excess", () =>
            {
                var store = new CustomCleanupRuleStore(Path.Combine(root, "invalid"));
                foreach (var bad in new[] { Rule() with { IncludePattern = @"..\*.log" }, Rule() with { IncludePattern = " . " }, Rule() with { IncludePattern = " .. " }, Rule() with { Path = "relative" }, Rule() with { Path = @"C:\" }, Rule() with { MinimumAgeDays = -1 }, Rule() with { MinimumAgeDays = 3651 } })
                { bool rejected = false; try { store.Save([bad]); } catch (ArgumentException) { rejected = true; } Check(rejected, "Invalid rule accepted."); }
                foreach (var rules in new[] { new[] { Rule(), Rule() }, Enumerable.Range(0, 129).Select(i => Rule("r" + i)).ToArray() })
                { bool rejected = false; try { store.Save(rules); } catch (ArgumentException) { rejected = true; } Check(rejected, "Duplicate/excess rules accepted."); }
                foreach (var folder in new[] { Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ApplicationData })
                {
                    string broad = Environment.GetFolderPath(folder); if (string.IsNullOrWhiteSpace(broad)) continue;
                    foreach (string variant in new[] { broad, broad.ToUpperInvariant() + Path.DirectorySeparatorChar, Path.Combine(broad, ".") })
                    {
                        bool rejected = false; try { store.Save([Rule() with { Path = variant }]); } catch (ArgumentException) { rejected = true; }
                        Check(rejected, "Entire profile/application-data rule accepted.");
                    }
                    Check(CustomCleanupRuleStore.Validate(Rule() with { Path = Path.Combine(broad, "SpecificFixtureFolder") }).Path.EndsWith("SpecificFixtureFolder"), "Specific child folder was rejected.");
                }
            });
            Test("custom rules preserve unknown schema corrupt and oversized files", () =>
            {
                int i = 0;
                foreach (string content in new[] { "{\"Version\":99,\"Rules\":[]}", "{broken", new string('x', CustomCleanupRuleStore.MaximumFileBytes + 1) })
                {
                    string directory = Path.Combine(root, "bad" + i++); Directory.CreateDirectory(directory); string file = Path.Combine(directory, "custom-cleanup-rules.json"); File.WriteAllText(file, content);
                    var store = new CustomCleanupRuleStore(directory); Check(store.Load().Count == 0 && !store.Save([Rule()]) && store.Load().Count == 1 && store.LastNotice != null, "Fallback did not retain session definition.");
                    Check(File.ReadAllText(file) == content, "Unrecognized file overwritten.");
                }
            });
            Test("custom rules detect external replacement and keep session changes", () =>
            {
                var store = new CustomCleanupRuleStore(Path.Combine(root, "changed")); Check(store.Save([Rule()]), "Initial save failed.");
                File.WriteAllText(store.CachePath, "{\"Version\":99,\"Rules\":[]}"); Check(!store.Save([Rule() with { Name = "Session only" }]), "External file overwritten.");
                Check(File.ReadAllText(store.CachePath).Contains("99") && store.Load().Single().Name == "Session only", "External preservation/session change failed.");
            });
        }
        finally
        {
            string canonical = Path.GetFullPath(root);
            if (Path.GetDirectoryName(canonical) == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) && Path.GetFileName(canonical).StartsWith("PcDashboardRuleFixture-", StringComparison.Ordinal)) Directory.Delete(canonical, true);
        }
        return results;
    }
    private sealed class FakeBins : IRecycleBinBackend
    {
        public List<RecycleBinVolume> Rows = [new(@"\\?\Volume{11111111-1111-1111-1111-111111111111}\", @"C:\", 3, 300, DateTimeOffset.UtcNow, true, "fixture", new string('A', 64)),
            new(@"\\?\Volume{22222222-2222-2222-2222-222222222222}\", @"D:\", 2, 200, DateTimeOffset.UtcNow, true, "fixture", new string('B', 64))];
        public int EmptyCalls, Result; public bool LeaveContents, ThrowOnEmpty; public Action? AfterEmpty;
        public IReadOnlyList<string> GetVolumeRoots() => Rows.Select(x => x.RootPath).ToArray();
        public Task<RecycleBinVolume> InspectAsync(string root, CancellationToken cancellationToken) { cancellationToken.ThrowIfCancellationRequested(); return Task.FromResult(Rows.Single(x => x.RootPath == root)); }
        public Task<RecycleBinNativeOutcome> EmptyAsync(RecycleBinVolume expected)
        {
            EmptyCalls++; if (ThrowOnEmpty) throw new IOException("Injected adapter result loss.");
            int index = Rows.FindIndex(x => x.RootPath == expected.RootPath);
            if (!LeaveContents) Rows[index] = Rows[index] with { ItemCount = 0, Bytes = 0, SnapshotFingerprint = new string('C', 64) };
            AfterEmpty?.Invoke(); return Task.FromResult(new RecycleBinNativeOutcome(true, Result, "Fake only; native empty never called."));
        }
    }
}
