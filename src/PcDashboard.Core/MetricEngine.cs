using System.Globalization;

namespace PcDashboard.Core;

public sealed record TimelinePoint(DateTimeOffset TimestampUtc, long AcquiredTicks, double? Value);
public sealed record MetricReading(MetricSample Sample, MetricDefinition Definition, ReadingQuality Quality,
    TimeSpan Age, bool IsCurrent, string DisplayValue, string Status);

/// <summary>One source of truth for acquisition order, freshness, charts and findings. Thread safe.</summary>
public sealed class MetricEngine
{
    private readonly object sync = new();
    private readonly IClock clock;
    private readonly UserPreferences preferences;
    private readonly Dictionary<(string, string), MetricSample> samples = [];
    private readonly Dictionary<(string, string), Queue<TimelinePoint>> timelines = [];
    private readonly Dictionary<string, Finding> active = [];
    private readonly Dictionary<string, long> pending = [];
    private readonly Dictionary<string, long> recovery = [];
    private readonly Dictionary<string, long> lastNotifications = [];
    private readonly Queue<Finding> notifications = [];
    private ProcessReading[] processes = [];
    private long? processesAt;
    private TimeSpan cadence = TimeSpan.FromSeconds(2);
    private bool monitoring = true;
    private string monitoringReason = "Monitoring active";
    private long? lastReceipt;
    private long snoozeUntil;
    public const int MaximumSeries = 128;
    public const int MaximumPointsPerSeries = 300;
    public int RejectedSamples { get; private set; }
    public int DeliveryBudgetMisses { get; private set; }
    public TimeSpan WorstDelivery { get; private set; }

    public MetricEngine(IClock clock, UserPreferences preferences)
    { this.clock = clock; this.preferences = preferences; }
    public void RestoreUnknownFindings(IEnumerable<Finding> findings, IEnumerable<Finding>? pendingNotifications = null)
    {
        lock (sync)
        {
            foreach (var finding in findings.Take(256))
                if (!string.IsNullOrWhiteSpace(finding.Id) && !active.ContainsKey(finding.Id)) active[finding.Id] = finding with { CurrentUnknown = true };
            foreach (var finding in (pendingNotifications ?? []).Take(128))
            {
                while (notifications.Count >= 128) notifications.Dequeue();
                const string suffix = " · observed before handoff; current status unknown";
                notifications.Enqueue(finding with { CurrentUnknown = true, Title = finding.Title.EndsWith(suffix, StringComparison.Ordinal) ? finding.Title : finding.Title + suffix });
            }
        }
    }
    public IReadOnlyList<Finding> PendingNotifications { get { lock (sync) return notifications.ToArray(); } }

    public IReadOnlyList<MetricReading> Readings
    { get { lock (sync) { Evaluate(); return samples.Values.Select(Read).OrderBy(x => x.Sample.Key).ThenBy(x => x.Sample.DeviceId).ToArray(); } } }
    public IReadOnlyList<Finding> Findings
    { get { lock (sync) { Evaluate(); return active.Values.OrderByDescending(x => x.Severity).ThenBy(x => x.Id).ToArray(); } } }
    public IReadOnlyList<ProcessReading> Processes { get { lock (sync) return processes.ToArray(); } }
    public bool ProcessesCurrent { get { lock (sync) return monitoring && processesAt.HasValue && clock.Elapsed(processesAt.Value, clock.Timestamp) <= TimeSpan.FromSeconds(45); } }
    public string CoverageStatus
    {
        get
        {
            lock (sync)
            {
                if (!monitoring) return monitoringReason;
                if (!lastReceipt.HasValue) return "Waiting for first acquisition";
                return clock.Elapsed(lastReceipt.Value, clock.Timestamp) > Freshness
                    ? "Collection gap — last readings may be stale" : "Collection active; see individual coverage";
            }
        }
    }
    public TimeSpan Freshness => TimeSpan.FromSeconds(Math.Max(8, cadence.TotalSeconds * 3));
    public void SetCadence(TimeSpan value)
    {
        if (value < TimeSpan.FromSeconds(1) || value > TimeSpan.FromMinutes(1)) throw new ArgumentOutOfRangeException(nameof(value));
        lock (sync) { if (cadence == value) return; cadence = value; pending.Clear(); recovery.Clear(); }
    }
    public void Tick() { lock (sync) Evaluate(); }
    public void SnoozeNotifications(TimeSpan duration)
    {
        lock (sync)
        {
            // Store a monotonic deadline without assuming the timestamp's frequency.
            snoozeStart = clock.Timestamp;
            snoozeDuration = duration < TimeSpan.Zero ? TimeSpan.Zero : duration;
            snoozeUntil = 1;
        }
    }
    private long snoozeStart;
    private TimeSpan snoozeDuration;
    public IReadOnlyList<Finding> DrainNotifications()
    { lock (sync) { var result = notifications.ToArray(); notifications.Clear(); return result; } }

    public void SetMonitoring(bool enabled, string reason = "Monitoring stopped — coverage gap")
    {
        lock (sync)
        {
            if (monitoring == enabled) return;
            monitoring = enabled;
            monitoringReason = reason;
            pending.Clear(); recovery.Clear();
            foreach (var timeline in timelines.Values) Enqueue(timeline, new(clock.UtcNow, clock.Timestamp, null));
            // A resumed collector must acquire new samples; prior normal values stay stale.
            foreach (var key in samples.Keys.ToArray()) samples[key] = samples[key] with { Quality = ReadingQuality.Stale };
            processesAt = null;
            lastReceipt = null;
            MarkUnknown();
        }
    }

    public int Accept(SampleBatch batch)
    {
        lock (sync)
        {
            if (!monitoring) return 0;
            var count = 0;
            long? newestAcquisition = null;
            foreach (var original in batch.Metrics)
            {
                var sample = original;
                var id = (sample.Key, sample.DeviceId);
                var def = Definition(sample.Key);
                var age = clock.Elapsed(sample.AcquiredTicks, clock.Timestamp);
                samples.TryGetValue(id, out var prior);
                if (string.IsNullOrWhiteSpace(sample.Key) || string.IsNullOrWhiteSpace(sample.DeviceId)
                    || age < TimeSpan.Zero || (prior is not null
                    && (sample.Sequence <= prior.Sequence || sample.AcquiredTicks <= prior.AcquiredTicks)))
                { RejectedSamples++; continue; }
                if (sample.Unit != def.Unit || (sample.Value.HasValue && (!double.IsFinite(sample.Value.Value)
                    || (def.Minimum.HasValue && sample.Value < def.Minimum)
                    || (def.Maximum.HasValue && sample.Value > def.Maximum))))
                    sample = sample with { Value = null, Quality = ReadingQuality.Unavailable, Detail = "Provider returned an invalid value or unit; excluded from evidence." };
                if ((sample.Quality is ReadingQuality.Good or ReadingQuality.Partial) && !sample.Value.HasValue)
                    sample = sample with { Quality = ReadingQuality.Unavailable };
                if (age > WorstDelivery) WorstDelivery = age;
                if (age > def.DeliveryBudget) DeliveryBudgetMisses++;
                if (age > def.Freshness && sample.Quality is ReadingQuality.Good or ReadingQuality.Partial)
                    sample = sample with { Quality = ReadingQuality.Stale };
                if (!samples.ContainsKey(id) && samples.Count >= MaximumSeries)
                {
                    var oldest = samples.MinBy(x => x.Value.AcquiredTicks).Key;
                    samples.Remove(oldest); timelines.Remove(oldest);
                }
                if (!timelines.TryGetValue(id, out var timeline)) timelines[id] = timeline = new();
                if (prior is not null && clock.Elapsed(prior.AcquiredTicks, sample.AcquiredTicks) > TimeSpan.FromSeconds(cadence.TotalSeconds * 2.5))
                {
                    Enqueue(timeline, new(sample.AcquiredUtc, sample.AcquiredTicks, null));
                    foreach (var findingId in pending.Keys.Where(k => k.EndsWith(":" + sample.DeviceId, StringComparison.Ordinal)).ToArray()) pending.Remove(findingId);
                    foreach (var findingId in recovery.Keys.Where(k => k.EndsWith(":" + sample.DeviceId, StringComparison.Ordinal)).ToArray()) recovery.Remove(findingId);
                }
                samples[id] = sample;
                newestAcquisition = newestAcquisition.HasValue ? Math.Max(newestAcquisition.Value, sample.AcquiredTicks) : sample.AcquiredTicks;
                Enqueue(timeline, new(sample.AcquiredUtc, sample.AcquiredTicks,
                    sample.Quality is ReadingQuality.Good or ReadingQuality.Partial ? sample.Value : null));
                count++;
            }
            if (count > 0) lastReceipt = clock.Timestamp;
            if (batch.Processes.Count > 0 && count > 0)
            {
                processes = batch.Processes.Take(512).ToArray(); processesAt = newestAcquisition;
            }
            Evaluate();
            return count;
        }
    }

    public IReadOnlyList<TimelinePoint> Timeline(string key, string deviceId)
    {
        lock (sync)
        {
            if (!timelines.TryGetValue((key, deviceId), out var timeline)) return [];
            var result = timeline.ToList();
            if (samples.TryGetValue((key, deviceId), out var sample) && !Read(sample).IsCurrent
                && result.Count > 0 && result[^1].Value.HasValue)
                result.Add(new(clock.UtcNow, clock.Timestamp, null));
            return result;
        }
    }

    public MetricDefinition Definition(string key)
    {
        (string label, string unit, double? min, double? max) = key switch
        {
            "cpu.utilization" => ("CPU", "%", (double?)0, (double?)100),
            "memory.available" => ("Available memory", "bytes", 0d, null),
            "memory.total" => ("Physical memory", "bytes", 0d, null),
            "memory.availablePercent" => ("Available memory", "%", 0d, 100d),
            "memory.commit" => ("Committed memory", "bytes", 0d, null),
            "memory.commitLimit" => ("Commit limit", "bytes", 0d, null),
            "memory.pagesPerSecond" => ("Paging", "pages/s", 0d, null),
            "disk.read" => ("Disk read", "B/s", 0d, null),
            "disk.write" => ("Disk write", "B/s", 0d, null),
            "disk.latency" => ("Disk response", "ms", 0d, null),
            "disk.active" => ("Disk activity", "%", 0d, 100d),
            "network.receive" => ("Network receive", "B/s", 0d, null),
            "network.send" => ("Network send", "B/s", 0d, null),
            "gpu.utilization" => ("GPU utilization", "%", 0d, 100d),
            "gpu.memory.used" => ("GPU dedicated memory", "bytes", 0d, null),
            "gpu.temperature" => ("GPU temperature", "°C", -50d, 250d),
            "gpu.power" => ("GPU power", "W", 0d, null),
            "gpu.clock" => ("GPU graphics clock", "MHz", 0d, null),
            "thermal.critical" => ("Device thermal limit", "flag", 0d, 1d),
            "gpu.throttled" => ("Device thermal throttling", "flag", 0d, 1d),
            _ => (key, "unknown", (double?)null, (double?)null)
        };
        return new(key, label, unit, min, max, Freshness, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(4));
    }
    private MetricReading Read(MetricSample sample)
    {
        var definition = Definition(sample.Key);
        var age = clock.Elapsed(sample.AcquiredTicks, clock.Timestamp);
        var quality = sample.Quality;
        if ((!monitoring || age > definition.Freshness) && quality is ReadingQuality.Good or ReadingQuality.Partial)
            quality = ReadingQuality.Stale;
        var current = quality is ReadingQuality.Good or ReadingQuality.Partial && sample.Value.HasValue;
        var status = quality switch
        {
            ReadingQuality.Good => "Current",
            ReadingQuality.Partial => "Partial coverage",
            ReadingQuality.Stale => $"Stale · {Math.Max(0, (int)age.TotalSeconds)}s old",
            ReadingQuality.AccessDenied => "Access denied",
            ReadingQuality.Unsupported => "Unsupported",
            _ => "Unavailable"
        };
        return new(sample, definition, quality, age, current, Format(sample.Value, sample.Unit), status);
    }
    public static string Format(double? value, string unit)
    {
        if (!value.HasValue) return "—";
        if (unit is "bytes" or "B/s")
        {
            var suffix = unit == "B/s" ? "/s" : "";
            var n = value.Value;
            var units = new[] { "B", "KiB", "MiB", "GiB", "TiB" };
            var i = 0;
            while (n >= 1024 && i < units.Length - 1) { n /= 1024; i++; }
            return $"{n.ToString("0.#", CultureInfo.CurrentCulture)} {units[i]}{suffix}";
        }
        return $"{value.Value.ToString("0.#", CultureInfo.CurrentCulture)}{(unit == "%" ? "" : " ")}{unit}";
    }
    private void Evaluate()
    {
        if (!monitoring) { MarkUnknown(); return; }
        var fresh = samples.Values.Select(Read).Where(x => x.IsCurrent).ToArray();
        var currentKeys = new HashSet<string>();
        foreach (var reading in samples.Values.Where(x => x.Key is "thermal.critical" or "gpu.throttled"))
        {
            var id = $"critical:{reading.DeviceId}:{reading.Key}";
            currentKeys.Add(id);
            var r = Read(reading);
            if (!r.IsCurrent) { Unknown(id); continue; }
            if (reading.Value >= 1)
                Activate(id, "Device reports a thermal limit", reading.Detail ?? $"{reading.DeviceId}: {reading.Key} is asserted by {reading.Source}.", Severity.Critical, "Devices", true);
            else { active.Remove(id); pending.Remove(id); recovery.Remove(id); }
        }
        foreach (var device in samples.Values.Select(x => x.DeviceId).Distinct())
        {
            MetricReading? R(string key) => fresh.FirstOrDefault(x => x.Sample.DeviceId == device && x.Sample.Key == key);
            var cpu = R("cpu.utilization");
            EvaluateSustained($"cpu:{device}", cpu is null ? null : cpu.Sample.Value >= Math.Clamp(preferences.CpuThreshold, 50, 100),
                cpu?.Sample.Value < Math.Clamp(preferences.CpuThreshold, 50, 100) - 10,
                "Sustained CPU load", "CPU utilization stayed elevated. This may be expected during gaming or rendering; investigate contributors before taking action.", Severity.Information, currentKeys, cpu?.Sample.AcquiredTicks);
            var available = R("memory.availablePercent"); var commit = R("memory.commit"); var limit = R("memory.commitLimit"); var paging = R("memory.pagesPerSecond");
            bool? pressure = available is null || (commit is null || limit is null || limit.Sample.Value <= 0) && paging is null ? null :
                available.Sample.Value < Math.Clamp(preferences.AvailableMemoryThresholdPercent, 1, 30)
                && (paging?.Sample.Value > 100 || (commit?.Sample.Value / limit?.Sample.Value) > .9);
            EvaluateSustained($"memory:{device}", pressure,
                available?.Sample.Value >= Math.Clamp(preferences.AvailableMemoryThresholdPercent, 1, 30) + 5,
                "Sustained memory pressure", "Low available physical memory coincided with paging or high commit. Process working sets are approximate contributors, not uniquely reclaimable RAM.", Severity.Warning, currentKeys,
                available is null ? null : Math.Min(available.Sample.AcquiredTicks, paging?.Sample.AcquiredTicks ?? commit?.Sample.AcquiredTicks ?? available.Sample.AcquiredTicks));
            var disk = R("disk.active"); var latency = R("disk.latency");
            EvaluateSustained($"disk:{device}", disk is null || latency is null ? null : disk.Sample.Value >= 95 && latency.Sample.Value >= 50,
                disk?.Sample.Value < 80 && latency?.Sample.Value < 25,
                "Sustained disk pressure", $"{device}: high activity coincided with response latency of at least 50 ms. Workload correlation does not establish a failing drive.", Severity.Warning, currentKeys,
                disk is null || latency is null ? null : Math.Min(disk.Sample.AcquiredTicks, latency.Sample.AcquiredTicks));
        }
        foreach (var id in active.Keys.Where(x => !currentKeys.Contains(x)).ToArray()) Unknown(id);
    }
    private void EvaluateSustained(string id, bool? condition, bool? recovered, string title, string evidence, Severity severity, HashSet<string> currentKeys, long? evidenceTicks)
    {
        currentKeys.Add(id);
        if (!condition.HasValue || !evidenceTicks.HasValue) { pending.Remove(id); recovery.Remove(id); Unknown(id); return; }
        if (condition.Value)
        {
            recovery.Remove(id);
            if (!pending.ContainsKey(id)) pending[id] = evidenceTicks.Value;
            if (clock.Elapsed(pending[id], evidenceTicks.Value).TotalSeconds >= Math.Clamp(preferences.SustainedSeconds, 10, 1800))
                Activate(id, title, evidence, severity, "Activity", false);
            if (active.TryGetValue(id, out var existing)) active[id] = existing with { CurrentUnknown = false };
        }
        else
        {
            pending.Remove(id);
            if (recovered == true && active.ContainsKey(id))
            {
                if (!recovery.ContainsKey(id)) recovery[id] = evidenceTicks.Value;
                if (clock.Elapsed(recovery[id], evidenceTicks.Value) >= TimeSpan.FromSeconds(20)) { active.Remove(id); recovery.Remove(id); }
            }
            else recovery.Remove(id);
        }
    }
    private void Activate(string id, string title, string evidence, Severity severity, string destination, bool critical)
    {
        if (active.ContainsKey(id)) { active[id] = active[id] with { CurrentUnknown = false }; return; }
        var finding = new Finding(id, title, evidence, severity, destination, clock.UtcNow);
        active[id] = finding;
        var snoozed = snoozeUntil != 0 && clock.Elapsed(snoozeStart, clock.Timestamp) < snoozeDuration;
        if (critical || (!snoozed && (!lastNotifications.TryGetValue(id, out var previous)
            || clock.Elapsed(previous, clock.Timestamp) >= TimeSpan.FromMinutes(5))))
        {
            if (notifications.Count == 128) notifications.Dequeue();
            notifications.Enqueue(finding); lastNotifications[id] = clock.Timestamp;
        }
    }
    private void Unknown(string id)
    { if (active.TryGetValue(id, out var finding)) active[id] = finding with { CurrentUnknown = true }; }
    private void MarkUnknown() { foreach (var id in active.Keys.ToArray()) Unknown(id); }
    private static void Enqueue(Queue<TimelinePoint> queue, TimelinePoint point)
    { while (queue.Count >= MaximumPointsPerSeries) queue.Dequeue(); queue.Enqueue(point); }
}

/// <summary>Bounded provider execution: one in-flight invocation, independent deadline, no replacement task storm.</summary>
public sealed class ProviderGate<T>
{
    private readonly object sync = new();
    private Task<T>? active;
    public async Task<ProviderResult<T>> RunAsync(Func<CancellationToken, Task<T>> provider, TimeSpan timeout, CancellationToken cancellationToken)
    {
        Task<T> task;
        CancellationTokenSource linked;
        lock (sync)
        {
            if (active is { IsCompleted: false }) return new(default, ReadingQuality.Unavailable, "Previous provider call is still running; no overlapping call was started.");
            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linked.CancelAfter(timeout);
            task = active = Task.Run(() => provider(linked.Token), CancellationToken.None);
        }
        try { return new(await task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false), ReadingQuality.Good, "Acquired"); }
        catch (TimeoutException) { linked.Cancel(); return new(default, ReadingQuality.Unavailable, "Provider timed out; other providers can continue."); }
        catch (OperationCanceledException) { return new(default, ReadingQuality.Unavailable, "Collection cancelled or timed out."); }
        catch (UnauthorizedAccessException) { return new(default, ReadingQuality.AccessDenied, "Windows denied access to this provider."); }
        catch (Exception e) { return new(default, ReadingQuality.Unavailable, $"Provider unavailable ({e.GetType().Name}). Retry when available."); }
        finally
        {
            // Observe late faults and dispose only when code that uses the token has actually returned.
            _ = task.ContinueWith(t => { _ = t.Exception; linked.Dispose(); }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }
}
public sealed record ProviderResult<T>(T? Value, ReadingQuality Quality, string Detail);
