using PcDashboard.Core;
using PcDashboard.Infrastructure;

internal static class VolumeCapacityFixtureTests
{
    public static List<(string Name, bool Passed, string Detail)> Run()
    {
        var results = new List<(string, bool, string)>();
        string root = Path.Combine(Path.GetTempPath(), "PcDashboard-capacity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        void Check(string name, Action action)
        {
            try { action(); results.Add((name, true, "")); }
            catch (Exception e) { results.Add((name, false, e.Message)); }
        }
        static void Assert(bool value, string reason) { if (!value) throw new InvalidOperationException(reason); }
        static string Id() => @"\\?\Volume{" + Guid.NewGuid().ToString("D") + @"}\";
        static VolumeInfo Volume(string id, CapacityClock clock, long free = 600, long total = 1000, string name = @"C:\") => new(id, name, "NTFS", total, free, "Fixture", clock.UtcNow);
        try
        {
            Check("capacity construction and read perform no disk write", () =>
            {
                string directory = Path.Combine(root, "lazy"); var clock = new CapacityClock();
                var store = new VolumeCapacityHistoryStore(directory, clock);
                Assert(store.Read(Volume(Id(), clock)).Observations.Count == 0 && !Directory.Exists(directory), "Construction/read created persistent state.");
            });
            Check("capacity requires a real volume GUID and valid measurements", () =>
            {
                var clock = new CapacityClock(); var store = new VolumeCapacityHistoryStore(Path.Combine(root, "validation"), clock);
                var inputs = new[] { Volume(@"mount:C:\", clock), Volume(@"C:\", clock), Volume(@"\\?\Volume{00000000-0000-0000-0000-000000000000}\", clock), Volume(Id(), clock, -1), Volume(Id(), clock, 1001), Volume(Id(), clock, 0, 0), Volume(Id(), clock) with { CheckedUtc = clock.UtcNow.AddSeconds(1) }, Volume(Id(), clock) with { CheckedUtc = clock.UtcNow.AddHours(-2) } };
                Assert(store.Record(inputs) == 0 && inputs.All(v => store.Read(v).Observations.Count == 0), "An invalid identity, size or stale/future observation entered history.");
                Assert(!store.Read(inputs[0]).SupportedIdentity, "Drive letter claimed stable identity.");
                var good = Volume(Id().ToUpperInvariant(), clock);
                Assert(store.Record([good]) == 1 && store.Read(good).Observations.Count == 1, "Case-insensitive volume GUID rejected.");
            });
            Check("capacity round trip preserves absolute observations and deltas", () =>
            {
                var clock = new CapacityClock(); string directory = Path.Combine(root, "roundtrip"), id = Id();
                var store = new VolumeCapacityHistoryStore(directory, clock);
                var before = Volume(id, clock); store.Record([before]);
                clock.Advance(TimeSpan.FromHours(1)); var after = Volume(id, clock, 500, 1200, @"D:\"); store.Record([after]);
                var reopened = new VolumeCapacityHistoryStore(directory, clock); reopened.Record([]);
                var history = reopened.Read(after);
                Assert(reopened.IsPersistent && history.Observations.Count == 2 && history.Previous?.FreeBytes == 600 && history.Previous.TotalBytes == 1000,
                    "Previous absolute capacity was not restored.");
                Assert(history.Latest?.CheckedUtc == after.CheckedUtc && history.Latest.TotalBytes == 1200 && history.FreeBytesChange == -100 && history.TotalBytesChange == 200,
                    "Observed timestamp or signed capacity delta changed.");
                Assert(history.Observations is not VolumeCapacityObservation[], "History exposes a mutable array.");
            });
            Check("capacity cadence requires monotonic and UTC advance", () =>
            {
                var clock = new CapacityClock(); string id = Id(); var store = new VolumeCapacityHistoryStore(Path.Combine(root, "cadence"), clock);
                store.Record([Volume(id, clock)]);
                clock.UtcNow = clock.UtcNow.AddHours(2);
                Assert(store.Record([Volume(id, clock, 500)]) == 0, "Wall-clock jump bypassed monotonic cadence.");
                clock.Advance(TimeSpan.FromHours(1)); Assert(store.Record([Volume(id, clock, 400)]) == 1, "An elapsed hourly observation was rejected.");
                var latest = store.Read(Volume(id, clock)).Latest!;
                clock.Advance(TimeSpan.FromHours(1)); clock.UtcNow = clock.UtcNow.AddHours(-5);
                Assert(store.Record([Volume(id, clock, 100)]) == 0, "UTC rollback replaced later data.");
                var rolled = store.Read(Volume(id, clock));
                Assert(rolled.Observations.All(x => x.CheckedUtc <= clock.UtcNow) && rolled.Notice?.Contains("wall clock") == true, "Future points silently became current.");
                clock.UtcNow = latest.CheckedUtc;
                Assert(store.Read(Volume(id, clock)).Latest == latest, "Rollback destroyed the previous observation.");
            });
            Check("capacity identities survive mount moves but not replacements", () =>
            {
                var clock = new CapacityClock(); var store = new VolumeCapacityHistoryStore(Path.Combine(root, "identity"), clock); string original = Id();
                store.Record([Volume(original, clock)]);
                Assert(store.Read(Volume(original, clock, name: @"Z:\")).Observations.Count == 1, "Drive-letter move lost GUID history.");
                Assert(store.Read(Volume(Id(), clock)).Observations.Count == 0, "Replacement volume inherited prior drive-letter history.");
            });
            Check("capacity history bounds samples retention volume count and bytes", () =>
            {
                var clock = new CapacityClock(); var store = new VolumeCapacityHistoryStore(Path.Combine(root, "bounds"), clock);
                var ids = Enumerable.Range(0, 32).Select(_ => Id()).ToArray();
                var sampleStore = new VolumeCapacityHistoryStore(Path.Combine(root, "sample-cap"), clock);
                for (int hour = 0; hour < 185; hour++)
                {
                    store.Record(ids.Select(id => Volume(id, clock, 600 + hour, 1000000000000, new string('x', 128))));
                    sampleStore.Record([Volume(ids[0], clock)]);
                    clock.Advance(TimeSpan.FromHours(1));
                }
                Assert(sampleStore.Read(Volume(ids[0], clock)).Observations.Count == 180, "Single-volume sample retention did not keep exactly its bounded newest observations.");
                ids = ids.Append(Id()).ToArray(); store.Record([Volume(ids[^1], clock)]);
                var histories = ids.Select(id => store.Read(Volume(id, clock))).ToArray();
                Assert(histories.Count(x => x.Observations.Count > 0) <= VolumeCapacityHistoryStore.MaximumVolumes && histories.All(x => x.Observations.Count <= 180), "Volume/sample bound exceeded.");
                Assert(histories.Any(x => x.Observations.Count > 1), "All bounded evidence was discarded.");
                Assert(new FileInfo(store.CachePath).Length <= VolumeCapacityHistoryStore.MaximumFileBytes, "Serialized capacity history exceeded byte limit.");
                clock.Advance(TimeSpan.FromDays(31)); store.Record([]);
                Assert(ids.All(id => store.Read(Volume(id, clock)).Observations.Count == 0), "Expired observations remained visible.");
            });
            Check("capacity corrupt cache preserves original and continues in memory", () =>
            {
                var clock = new CapacityClock(); string directory = Path.Combine(root, "corrupt"); Directory.CreateDirectory(directory);
                string file = Path.Combine(directory, "volume-capacity.json"); File.WriteAllText(file, "invalid fixture");
                var store = new VolumeCapacityHistoryStore(directory, clock); var volume = Volume(Id(), clock); store.Record([volume]);
                Assert(!store.IsPersistent && store.LastNotice?.Contains("memory only") == true && store.Read(volume).Observations.Count == 1, "Cache failure stopped observations or claimed persistence.");
                Assert(File.ReadAllText(file) == "invalid fixture", "Damaged cache was overwritten.");
            });
            Check("capacity unknown schema and oversized cache are never overwritten", () =>
            {
                var clock = new CapacityClock();
                foreach (var (name, content) in new[] { ("new-schema", "{\"Version\":2,\"Volumes\":[]}"), ("oversized", new string('x', VolumeCapacityHistoryStore.MaximumFileBytes + 1)) })
                {
                    string directory = Path.Combine(root, name); Directory.CreateDirectory(directory); string file = Path.Combine(directory, "volume-capacity.json"); File.WriteAllText(file, content);
                    var store = new VolumeCapacityHistoryStore(directory, clock); store.Record([Volume(Id(), clock)]);
                    Assert(!store.IsPersistent && File.ReadAllText(file) == content, "Unsupported cache was overwritten.");
                }
            });
            Check("capacity unwritable cache does not lose current observation", () =>
            {
                var clock = new CapacityClock(); string directory = Path.Combine(root, "not-directory"); File.WriteAllText(directory, "preserve");
                var store = new VolumeCapacityHistoryStore(directory, clock); var volume = Volume(Id(), clock); store.Record([volume]);
                Assert(!store.IsPersistent && store.Read(volume).Latest?.FreeBytes == volume.FreeBytes && File.ReadAllText(directory) == "preserve", "Save failure erased the observation or existing file.");
            });
        }
        finally
        {
            string canonical = Path.GetFullPath(root), temporary = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) + Path.DirectorySeparatorChar;
            if (canonical.StartsWith(temporary, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(canonical).StartsWith("PcDashboard-capacity-", StringComparison.Ordinal)) Directory.Delete(canonical, true);
        }
        return results;
    }
    private sealed class CapacityClock : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 11, 8, 0, 0, 0, TimeSpan.Zero);
        public long Timestamp { get; private set; }
        public TimeSpan Elapsed(long earlier, long later) => TimeSpan.FromTicks(later - earlier);
        public void Advance(TimeSpan interval) { UtcNow += interval; Timestamp += interval.Ticks; }
    }
}
