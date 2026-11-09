using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using PcDashboard.Core;
using PcDashboard.Infrastructure;

if (args.Contains("--seconds")) return await Benchmark.Run(args);
if (args.Contains("--update-fixtures")) return UpdateFixtures.Run();
if (args.Contains("--extended-fixtures")) return ExtendedFixtures.Run();
if (args.Contains("--drive-fixtures")) return DriveFixtures.Run();
if (args.Contains("--package-fixtures")) return PackageFixtures.Run();
if (args.Contains("--cleanup-coverage") || args.Contains("--cleanup-guard-timing"))
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(75));
    var timing = Stopwatch.StartNew();
    var discovery = new WindowsCleanupCategoryProvider(); var categories = await discovery.ReadAsync(deadline.Token);
    double discoveryMilliseconds = timing.Elapsed.TotalMilliseconds;
    var guard = new WindowsCleanupProcessGuard();
    var checks = new Dictionary<string, bool>(); var checkMilliseconds = new Dictionary<string, double>();
    foreach (var category in categories.Where(x => x.RequiresClosedApplications).DistinctBy(x => x.ApplicationKey))
    {
        timing.Restart();
        checks[category.ApplicationKey!] = (await guard.CheckAsync(category, deadline.Token)).Safe;
        checkMilliseconds[category.ApplicationKey!] = timing.Elapsed.TotalMilliseconds;
    }
    if (args.Contains("--cleanup-guard-timing"))
    {
        Console.WriteLine(JsonSerializer.Serialize(new { discoveryMilliseconds, checks, checkMilliseconds, removed = 0, contentReads = 0 }, new JsonSerializerOptions { WriteIndented = true })); return 0;
    }
    var engine = new ManagedCleanupEngine(categories, guard);
    timing.Restart();
    var scan = await engine.ScanAsync(categories.Select(x => x.Id), [], deadline.Token);
    Console.WriteLine(JsonSerializer.Serialize(new { capturedUtc = DateTimeOffset.UtcNow,
        infrastructureSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(WindowsCleanupCategoryProvider).Assembly.Location))),
        discoveredCategories = categories.Count,
        groups = categories.GroupBy(x => x.Group).ToDictionary(x => x.Key, x => x.Count()),
        kinds = categories.GroupBy(x => x.Kind.ToString()).ToDictionary(x => x.Key, x => x.Count()),
        discoveryMilliseconds, applicationClosureChecks = checks, closureCheckMilliseconds = checkMilliseconds, scanMilliseconds = timing.Elapsed.TotalMilliseconds,
        scan.VisitedEntries, candidateFiles = scan.Candidates.Count, candidateBytes = scan.Candidates.Sum(x => x.Bytes),
        statusCounts = scan.Categories.GroupBy(x => x.Status).ToDictionary(x => x.Key, x => x.Count()),
        categories = scan.Categories.Select(x => new { name = categories.Single(c => c.Id == x.CategoryId).Name, x.Status, x.CandidateCount, x.Bytes, x.SkippedCount }),
        scan.Cancelled, scan.LimitReached, issueCount = scan.Issues.Count, removed = 0, contentReads = 0,
        note = "Read-only current-user discovery and file metadata scan. No browsing content, history rows, cookie values or app files were read or removed. No approval or cleanup plan was executed." }, new JsonSerializerOptions { WriteIndented = true }));
    return 0;
}
if (args.Contains("--inno-identities"))
{
    var installed = await new WindowsInventoryProvider().ReadAsync(CancellationToken.None);
    var innoIdentities = new List<object>();
    foreach (var app in installed.Apps.Where(x => x.Id.EndsWith("_is1", StringComparison.OrdinalIgnoreCase)))
    {
        try { var evidence = InnoUpdateEvidence.ReadInstalled(app); innoIdentities.Add(new { app.Name, Verified = evidence != null, Architecture = evidence?.Architecture, Scope = evidence?.Scope }); }
        catch (Exception e) { innoIdentities.Add(new { app.Name, Failure = e.Message }); }
    }
    Console.WriteLine(JsonSerializer.Serialize(innoIdentities, new JsonSerializerOptions { WriteIndented = true })); return 0;
}
if (args.Contains("--package-process-coverage"))
{
    Console.WriteLine(JsonSerializer.Serialize(AppxProcessGuard.Check("PcDashboard.Nonexistent_aabbccddeeffg")));
    return 0;
}
if (args.Contains("--package-review") || args.Contains("--update-coverage"))
{
    var currentInventory = await new WindowsInventoryProvider().ReadAsync(CancellationToken.None);
    var updateProvider = new WindowsUpdateProvider();
    var candidates = await updateProvider.CheckAsync(CancellationToken.None);
    var readonlyBackend = new WindowsPackageUpdateBackend(Path.Combine(Path.GetTempPath(), "PcDashboard-unused-probe-staging"));
    var known = currentInventory.Apps.Where(app => readonlyBackend.ReadInstalledIdentity(app) != null).Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
    var selected = candidates.OrderByDescending(candidate => known.Contains(candidate.Name)).Take(args.Contains("--update-coverage") ? 50 : 3).ToArray();
    using var manager = new WindowsPackageUpdateManager(backend: readonlyBackend);
    var review = await manager.PrepareAsync(selected, currentInventory.Apps, CancellationToken.None);
    if (args.Contains("--update-details")) Console.WriteLine(JsonSerializer.Serialize(review.Reviews.Select(x => new { x.Candidate.Id, x.Reason, x.Eligible, x.InstallerType }), new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine(JsonSerializer.Serialize(new { capturedUtc = DateTimeOffset.UtcNow,
        infrastructureSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(WindowsPackageUpdateManager).Assembly.Location))),
        available = candidates.Count, reviewed = review.Reviews.Count, eligible = review.Reviews.Count(x => x.Eligible),
        reasons = review.Reviews.GroupBy(x => x.Reason).ToDictionary(x => x.Key, x => x.Count()), downloaded = 0, installed = 0,
        note = "Manual metadata review only; no approval, staging, or installer execution." }, new JsonSerializerOptions { WriteIndented = true }));
    return 0;
}
if (args.Contains("--uninstall-coverage"))
{
    var inventoryRows = await new WindowsInventoryProvider().ReadAsync(CancellationToken.None);
    var msi = new MsiUninstallManager(); int oldSupported = 0;
    foreach (var app in inventoryRows.Apps) { try { if (msi.CanPrepare(app, out _)) { msi.Prepare(app); oldSupported++; } } catch (InvalidOperationException) { } }
    var appxBackend = new WindowsAppxRemovalBackend();
    var packages = await appxBackend.ReadAllAsync(CancellationToken.None);
    var manager = new AppUninstallManager(appxBackend: appxBackend);
    int appxSupported = 0, currentlyInUse = 0; var deferred = new Dictionary<string, int>();
    foreach (var package in packages)
    {
        if (!WindowsAppxRemovalBackend.CanRemove(package with { ManifestVerified = true }, out var reason)) { deferred[reason] = deferred.GetValueOrDefault(reason) + 1; continue; }
        try { var plan = await manager.PrepareAsync(package.App, CancellationToken.None); appxSupported++; if (plan.Usage?.MatchingProcesses > 0) currentlyInUse++; }
        catch (Exception error) { deferred[error.GetType().Name + ": " + error.Message] = deferred.GetValueOrDefault(error.GetType().Name + ": " + error.Message) + 1; }
    }
    Console.WriteLine(JsonSerializer.Serialize(new { inventory = inventoryRows.Apps.Count, previousMsiPrepared = oldSupported, packageInventory = packages.Count,
        additionalAppxPrepared = appxSupported, currentlyInUse, totalPrepared = oldSupported + appxSupported, deferred, removed = 0,
        note = "Read-only preparation only; in-use packages require closure and another immediate usage check before any future confirmed action." }, new JsonSerializerOptions { WriteIndented = true }));
    return 0;
}
if (args.Contains("--package-identities"))
{
    var packageInventory = await new WindowsInventoryProvider().ReadAsync(CancellationToken.None);
    var packageBackend = new WindowsPackageUpdateBackend(Path.Combine(Path.GetTempPath(), "PcDashboard-unused-probe-staging"));
    var identities = packageInventory.Apps.Select(packageBackend.ReadInstalledIdentity).Where(x => x != null).ToArray();
    Console.WriteLine(JsonSerializer.Serialize(new { registeredApps = packageInventory.Apps.Count, verifiedCachedMsiIdentities = identities.Length,
        architectures = identities.GroupBy(x => x!.Architecture).ToDictionary(x => x.Key, x => x.Count()), scopes = identities.GroupBy(x => x!.Scope).ToDictionary(x => x.Key, x => x.Count()),
        knownLanguage = identities.Count(x => x!.Language.Length > 0), familyGuids = identities.Count(x => Guid.TryParse(x!.UpgradeCode, out _)), downloaded = 0, installed = 0 }, new JsonSerializerOptions { WriteIndented = true }));
    return 0;
}
if (args.Contains("--startup-aux"))
{
    var report = await new WindowsStartupAuxiliaryProvider().ReadAsync(CancellationToken.None);
    Console.WriteLine(JsonSerializer.Serialize(new { services = report.Services.Count, tasks = report.Tasks.Count, report.Partial, report.Status }, new JsonSerializerOptions { WriteIndented = true }));
    return 0;
}
if (args.Contains("--drive-health"))
{
    var provider = new WindowsDriveReliabilityProvider();
    var report = await provider.ReadAsync(CancellationToken.None);
    var cached = await provider.ReadAsync(CancellationToken.None);
    Console.WriteLine(JsonSerializer.Serialize(new { devices = report.Drives.Count, quality = report.Quality.ToString(), report.Status,
        rawValues = report.Drives.Sum(x => x.RawValues.Count), stableIdentities = report.Drives.Count(x => x.StableId.Length > 0),
        temperatureValues = report.Drives.Count(x => x.RawValues.ContainsKey("Temperature")), cachedSecondRead = cached.FromCache,
        acquisitionPreserved = report.CheckedUtc == cached.CheckedUtc }, new JsonSerializerOptions { WriteIndented = true }));
    return 0;
}
if (args.Contains("--msi-match"))
{
    var msiInventory = await new WindowsInventoryProvider().ReadAsync(CancellationToken.None);
    var manager = new MsiUninstallManager();
    int eligible = 0, verified = 0; var rejected = new Dictionary<string, int>();
    foreach (var app in msiInventory.Apps)
    {
        if (!manager.CanPrepare(app, out _)) continue;
        eligible++;
        try { manager.Prepare(app); verified++; }
        catch (Exception error) { rejected[error.GetType().Name] = rejected.GetValueOrDefault(error.GetType().Name) + 1; }
    }
    Console.WriteLine(JsonSerializer.Serialize(new { inventoryCount = msiInventory.Apps.Count, syntacticallyEligible = eligible, verifiedReadOnlyPlans = verified, rejected,
        executed = 0, note = "Read-only registry/native MSI identity preparation only; no uninstall or approval consumed." }, new JsonSerializerOptions { WriteIndented = true }));
    return 0;
}
if (args.Contains("--extended"))
{
    var appx = new WindowsAppxProvider(); var drivers = new WindowsDriverInventoryProvider(); var events = new WindowsEventSummaryProvider();
    var appsTask = appx.ReadAsync(CancellationToken.None); var driversTask = drivers.ReadAsync(CancellationToken.None); var eventsTask = events.ReadAsync(CancellationToken.None);
    var apps = await appsTask; var driverRows = await driversTask; var eventReport = await eventsTask;
    Console.WriteLine(JsonSerializer.Serialize(new { currentUserPackages = apps.Count, executableUninstallCommands = apps.Count(x => x.UninstallCommand != null),
        primaryDriverRecords = driverRows.Count, eventGroups = eventReport.Events.Count, eventReport.Partial,
        eventCount = eventReport.Events.Sum(x => x.Count), eventReport.Coverage, appxStatus = appx.LastStatus, driverStatus = drivers.LastStatus }, new JsonSerializerOptions { WriteIndented = true }));
    return 0;
}
if (args.Contains("--updates"))
{
    var provider = new WindowsUpdateProvider();
    try
    {
        var updates = await provider.CheckAsync(CancellationToken.None);
        Console.WriteLine(JsonSerializer.Serialize(new { count = updates.Count, version = provider.WingetVersion, status = provider.LastStatus,
            checkedUtc = provider.LastCheckedUtc, controlledRestarts = updates.Count(x => x.RestartControlled), majorReviews = updates.Count(x => x.MajorChange) }, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }
    catch (UpdateInventoryException e) { Console.WriteLine(JsonSerializer.Serialize(new { status = e.Message, version = provider.WingetVersion })); return 2; }
}

var results = new Dictionary<string, object?>();
using var metrics = new WindowsMetricsProvider();
var timings = new List<double>();
var batches = new List<SampleBatch>();
var inventoryTask = new WindowsInventoryProvider().ReadAsync(CancellationToken.None);
using var reference = new ReferenceCpu();
for (var i = 0; i < 4; i++)
{
    var stopwatch = Stopwatch.StartNew();
    var sample = await metrics.SampleAsync(i == 0 || i == 3, CancellationToken.None);
    timings.Add(stopwatch.Elapsed.TotalMilliseconds);
    batches.Add(sample);
    if (i < 3) await Task.Delay(1000);
}
var inventory = await inventoryTask;
var final = batches[^1];
results["metricSamples"] = final.Metrics.Count;
results["validNumericSamples"] = final.Metrics.Count(x => x.Value.HasValue);
results["badNumericSamples"] = final.Metrics.Count(x => x.Value.HasValue && !double.IsFinite(x.Value.Value));
results["processesReadable"] = final.Processes.Count;
results["processCpuBaselineThenDelta"] = batches[0].Processes.All(x => x.CpuPercent == null) && final.Processes.Any(x => x.CpuPercent.HasValue);
results["allSequencesIncrease"] = batches.Zip(batches.Skip(1)).All(pair => pair.First.Metrics.Max(x => x.Sequence) < pair.Second.Metrics.Min(x => x.Sequence));
results["sampleMaxMilliseconds"] = timings.Max();
results["sampleAverageMilliseconds"] = timings.Average();
results["cpuAveragePercent"] = batches.Skip(1).Average(x => x.Metrics.First(m => m.Key == "cpu.utilization").Value);
results["cpuPdhReferencePercent"] = reference.Read();
results["cpuReferenceCaveat"] = "PDH and GetSystemTimes share Windows scheduling counters; aligned ~3-second interval with minor query overhead. This checks normalization, not independent sensor accuracy. Tolerance 15 percentage points due to interval edges.";
var osMemory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
Native.GlobalMemoryStatusEx(ref osMemory);
var available = final.Metrics.First(x => x.Key == "memory.available").Value;
results["availableMemoryReferenceDifferenceMiB"] = available.HasValue ? Math.Abs(available.Value - osMemory.AvailablePhysical) / 1048576 : null;
results["memoryReferenceCaveat"] = "Separate immediate GlobalMemoryStatusEx call, same underlying source; verifies marshaling/units with 256 MiB workload tolerance.";
results["deviceInventoryCount"] = inventory.Devices.Count;
results["volumeInventoryCount"] = inventory.Volumes.Count;
results["installedAppCount"] = inventory.Apps.Count;
results["startupEntryCount"] = inventory.Startup.Count;
results["inventoryLimitationsCount"] = inventory.Limitations.Count;
results["wmiLimitations"] = inventory.Limitations.Where(x => x.StartsWith("root\\")).ToArray();
results["physicalDiskMetricCount"] = final.Metrics.Count(x => x.Key.StartsWith("disk.") && x.Value.HasValue);
results["gpuMetricCount"] = final.Metrics.Count(x => x.Key.StartsWith("gpu.") && x.Value.HasValue);
var cpuDelta = results["cpuAveragePercent"] is double actual && results["cpuPdhReferencePercent"] is double expected ? Math.Abs(actual - expected) : double.NaN;
results["cpuReferenceWithinTolerance"] = double.IsFinite(cpuDelta) && cpuDelta <= 15;
var memoryDelta = results["availableMemoryReferenceDifferenceMiB"] as double?;
results["memoryReferenceWithinTolerance"] = memoryDelta is <= 256;
Console.WriteLine(JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
return (int)results["badNumericSamples"]! == 0 && (bool)results["allSequencesIncrease"]! && (bool)results["cpuReferenceWithinTolerance"]! && (bool)results["memoryReferenceWithinTolerance"]! ? 0 : 1;

[StructLayout(LayoutKind.Sequential)] internal struct MemoryStatus
{ public uint Length, Load; public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual; }
internal static class Native
{ [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static extern bool GlobalMemoryStatusEx(ref MemoryStatus memory); }
internal sealed class ReferenceCpu : IDisposable
{
    private IntPtr query, counter;
    public ReferenceCpu()
    {
        if (PdhOpenQuery(null, IntPtr.Zero, out query) == 0 && PdhAddEnglishCounter(query, @"\Processor(_Total)\% Processor Time", IntPtr.Zero, out counter) == 0)
            PdhCollectQueryData(query);
    }
    public double? Read()
    {
        if (counter == IntPtr.Zero || PdhCollectQueryData(query) != 0 || PdhGetFormattedCounterValue(counter, 0x200, out _, out var value) != 0 || value.Status > 1) return null;
        return value.Value;
    }
    public void Dispose() { if (query != IntPtr.Zero) PdhCloseQuery(query); }
    [StructLayout(LayoutKind.Sequential)] private struct CounterValue { public uint Status; public double Value; }
    [DllImport("pdh.dll", CharSet = CharSet.Unicode, EntryPoint = "PdhOpenQueryW")] private static extern uint PdhOpenQuery(string? source, IntPtr user, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode, EntryPoint = "PdhAddEnglishCounterW")] private static extern uint PdhAddEnglishCounter(IntPtr query, string path, IntPtr user, out IntPtr counter);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(IntPtr query);
    [DllImport("pdh.dll")] private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, out uint type, out CounterValue value);
}

internal static class Benchmark
{
    public static async Task<int> Run(string[] args)
    {
        string? Get(string key) { var i = Array.IndexOf(args, key); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        int seconds = Math.Clamp(int.TryParse(Get("--seconds"), out var n) ? n : 600, 10, 3600);
        int cadence = Math.Clamp(int.TryParse(Get("--cadence"), out n) ? n : 10, 1, 30);
        var output = Get("--output");
        using var metrics = new WindowsMetricsProvider();
        using var self = Process.GetCurrentProcess();
        var watch = Stopwatch.StartNew();
        var cpuStart = self.TotalProcessorTime.TotalSeconds;
        GetProcessIoCounters(self.Handle, out var ioStart);
        var privateBytes = new List<long>(); var workingBytes = new List<long>(); var collectionMs = new List<double>();
        var power = new List<double>(); var ambientCpu = new List<double>();
        int totalSamples = 0, numericSamples = 0, lastProcess = -20;
        while (watch.Elapsed.TotalSeconds < seconds)
        {
            var tick = Stopwatch.StartNew();
            bool process = (int)watch.Elapsed.TotalSeconds - lastProcess >= 20;
            var sample = await metrics.SampleAsync(process, CancellationToken.None);
            if (process) lastProcess = (int)watch.Elapsed.TotalSeconds;
            collectionMs.Add(tick.Elapsed.TotalMilliseconds);
            totalSamples += sample.Metrics.Count; numericSamples += sample.Metrics.Count(x => x.Value.HasValue);
            self.Refresh(); privateBytes.Add(self.PrivateMemorySize64); workingBytes.Add(self.WorkingSet64);
            power.AddRange(sample.Metrics.Where(x => x.Key == "gpu.power" && x.Value.HasValue).Select(x => x.Value!.Value));
            ambientCpu.AddRange(sample.Metrics.Where(x => x.Key == "cpu.utilization" && x.Value.HasValue).Select(x => x.Value!.Value));
            var remaining = Math.Min(cadence - tick.Elapsed.TotalSeconds, seconds - watch.Elapsed.TotalSeconds);
            if (remaining > 0) await Task.Delay(TimeSpan.FromSeconds(remaining));
        }
        self.Refresh(); GetProcessIoCounters(self.Handle, out var ioEnd);
        var report = new
        {
            scenario = "Read-only collector console; no WPF window or storage/database scanning",
            ambientWorkload = "Codex development, compiler and application validation may be running; workload not controlled; GPU power observations are not an app effect measurement",
            utcCompleted = DateTimeOffset.UtcNow,
            durationSeconds = watch.Elapsed.TotalSeconds, cadenceSeconds = cadence, processCadenceSeconds = 20,
            normalizedAverageCpuPercent = (self.TotalProcessorTime.TotalSeconds - cpuStart) / watch.Elapsed.TotalSeconds / Environment.ProcessorCount * 100,
            averagePrivateMiB = privateBytes.Average() / 1048576, peakPrivateMiB = privateBytes.Max() / 1048576d,
            averageWorkingSetMiB = workingBytes.Average() / 1048576, peakWorkingSetMiB = workingBytes.Max() / 1048576d,
            readBytes = ioEnd.ReadBytes - ioStart.ReadBytes, writeBytes = ioEnd.WriteBytes - ioStart.WriteBytes,
            averageSampleMilliseconds = collectionMs.Average(), worstSampleMilliseconds = collectionMs.Max(),
            totalSamples, numericSamples,
            ambientCpuAveragePercent = ambientCpu.Count > 0 ? ambientCpu.Average() : (double?)null,
            gpuPowerAverageWatts = power.Count > 0 ? power.Average() : (double?)null,
            gpuPowerMinimumWatts = power.Count > 0 ? power.Min() : (double?)null,
            gpuPowerMaximumWatts = power.Count > 0 ? power.Max() : (double?)null,
            limitations = "Measures this process only. Includes startup/warm-up. Not app-off baseline, minimized WPF, tray WPF, idle-power causality, or whole-system attribution. No database growth measurement."
        };
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        if (output != null) { var path = Path.GetFullPath(output); Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, json); }
        Console.WriteLine(json);
        return 0;
    }
    [StructLayout(LayoutKind.Sequential)] private struct IoCounters { public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes; }
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetProcessIoCounters(IntPtr process, out IoCounters counters);
}

internal static class UpdateFixtures
{
    public static int Run()
    {
        int passed = 0;
        void Check(bool value, string name) { if (!value) throw new InvalidOperationException("FAIL: " + name); passed++; }
        static string Row(string name, string id, string installed, string available, string source) => name.PadRight(30) + id.PadRight(30) + installed.PadRight(16) + available.PadRight(16) + source;
        string header = Row("Name", "Id", "Version", "Available", "Source") + "\n" + new string('-', 100) + "\n";
        var now = DateTimeOffset.UtcNow;
        var table = header + Row("Demo editor with spaces", "Example.Editor", "1.2.0", "2.0.0", "winget") + "\n" + Row("Demo utility", "Example.Utility", "Unknown", "4.0", "winget") + "\n2 upgrades available.\n";
        foreach (var version in new[] { "v1.6.2771", "v1.12.350", "v1.29.380" })
        {
            var candidates = WindowsUpdateProvider.ParseWingetUpgradeTable(table, version, now);
            Check(candidates.Count == 2, "Version table " + version);
            Check(candidates[0].MajorChange && !candidates[0].RestartControlled && candidates[0].Architecture == "Unknown", "Review constraints " + version);
            Check(candidates[1].InstalledVersion == "Unknown", "Unknown retained " + version);
        }
        Check(WindowsUpdateProvider.ParseWingetUpgradeTable("\u001b[32m" + table + "\u001b[0m", "v1.29.380", now).Count == 2, "ANSI stripping");
        Check(WindowsUpdateProvider.ParseWingetUpgradeTable("No available upgrade found.\n", "v1.29.380", now).Count == 0, "Explicit empty");
        Check(WindowsUpdateProvider.ParseDetailed(table + header + Row("Demo truncated", "Example.Oth…", "1", "2", "winget"), "v1.29.380", now).RejectedRows == 1, "Truncation partial");
        void Reject(string text, string version, string name)
        {
            try { WindowsUpdateProvider.ParseWingetUpgradeTable(text, version, now); throw new InvalidOperationException("FAIL: " + name); }
            catch (UpdateInventoryException) { passed++; }
        }
        Reject("Nombre Id Version Disponible Origen\nEjemplo A.B 1 2 winget", "v1.29.380", "Localized output unknown");
        Reject("No results found.", "v1.29.380", "Unknown empty is not zero");
        Reject(header, "v1.29.380", "Header only is not zero");
        Reject(table, "v2.0.1", "Future major unsupported");
        Reject(table, "v1.5.100", "Old version unsupported");
        Reject(header + Row("Demo", "Example.App", "1.0", "2.0…", "winget"), "v1.29.380", "Truncated available version");
        Reject(header + Row("Demo", "Example.App;bad", "1.0", "2.0", "winget"), "v1.29.380", "Invalid ID characters");
        Console.WriteLine($"PASS: {passed} WinGet parser/version/locale fixtures (Demo data)");
        return 0;
    }
}

internal static class ExtendedFixtures
{
    public static int Run()
    {
        int passed = 0;
        void Check(bool value, string name) { if (!value) throw new InvalidOperationException("FAIL: " + name); passed++; }
        using var apps = JsonDocument.Parse("{\"Items\":[{\"Name\":\"Demo.App\",\"PackageFullName\":\"Demo.App_1.0_x64_publisher\",\"Version\":\"1.0\",\"Publisher\":\"Demo publisher\",\"Architecture\":\"X64\"}]}");
        var parsed = WindowsAppxProvider.Parse(apps.RootElement);
        Check(parsed.Count == 1 && parsed[0].Id == "appx:Demo.App_1.0_x64_publisher", "Appx exact identity");
        Check(parsed[0].UninstallCommand == null, "Appx cannot become shell uninstall command");
        using var empty = JsonDocument.Parse("{\"Items\":[]}");
        Check(WindowsAppxProvider.Parse(empty.RootElement).Count == 0, "Appx explicit empty");
        using var bad = JsonDocument.Parse("{\"Items\":[{\"Name\":\"Demo\"}]}");
        try { WindowsAppxProvider.Parse(bad.RootElement); throw new Exception("Missing identity accepted"); } catch (InvalidOperationException) { passed++; }
        using var events = JsonDocument.Parse("{\"Items\":[{\"Provider\":\"Demo source\",\"EventId\":17,\"Count\":2,\"LastUtc\":\"2026-11-07T12:00:00Z\",\"Level\":3}],\"Truncated\":true,\"CheckedUtc\":\"2026-11-07T13:00:00Z\"}");
        var report = WindowsEventSummaryProvider.Parse(events.RootElement);
        Check(report.Partial && report.Events[0].Level == "Warning event" && report.Events[0].Count == 2, "Event count/partial/severity");
        Check(report.Events[0].Interpretation.Contains("not proof"), "Event is historical not current diagnosis");
        using var noEvents = JsonDocument.Parse("{\"Items\":[],\"Truncated\":false,\"CheckedUtc\":\"2026-11-07T13:00:00Z\"}");
        Check(WindowsEventSummaryProvider.Parse(noEvents.RootElement).Events.Count == 0, "Event explicit empty");
        Check(OfficialDriverRoutes.ForProvider("NVIDIA") == "https://www.nvidia.com/en-us/drivers/", "NVIDIA official route");
        Check(OfficialDriverRoutes.ForProvider("Intel Corporation") == "https://www.intel.com/content/www/us/en/download-center/home.html", "Intel official route");
        Check(OfficialDriverRoutes.ForProvider("AMD") == "https://www.amd.com/en/support/download/drivers.html", "AMD official route");
        Check(OfficialDriverRoutes.ForProvider("NVIDIA https://example.invalid") == "ms-settings:windowsupdate", "Unrecognized vendor safe route");
        Console.WriteLine($"PASS: {passed} Appx/event/vendor-route fixtures (Demo data)");
        return 0;
    }
}

internal static class DriveFixtures
{
    public static int Run()
    {
        int passed = 0;
        void Check(bool value, string name) { if (!value) throw new InvalidOperationException("FAIL: " + name); passed++; }
        Check(WindowsDriveReliabilityProvider.StableIdentity("unique", "serial", "model") == "storage-unique:unique", "Unique identity priority");
        Check(WindowsDriveReliabilityProvider.StableIdentity("Unknown", "serial", "model") == "storage-serial:serial:model", "Serial fallback");
        Check(WindowsDriveReliabilityProvider.StableIdentity("0000", "Unknown", "model") == "", "Unknown identity no comparison");
        Check(WindowsDriveReliabilityProvider.StableIdentity("unknown", "UNKNOWN", "model") == "", "Unknown identity casing");
        var before = new DriveReliabilityReading("demo:drive", "Demo data drive", "0", "Demo", 100, "Fixture", DateTimeOffset.UtcNow.AddHours(-1), ReadingQuality.Good,
            new Dictionary<string, string> { ["ReadErrorsTotal"] = "3", ["WriteErrorsUncorrected"] = "0" }, "");
        var unchanged = WindowsDriveReliabilityProvider.Compare(before, before with { AcquiredUtc = DateTimeOffset.UtcNow });
        Check(unchanged.Contains("unchanged at 3") && unchanged.Contains("not establish complete"), "Stable raw count no clean bill");
        var reset = before with { RawValues = new Dictionary<string, string> { ["ReadErrorsTotal"] = "1" } };
        Check(WindowsDriveReliabilityProvider.Compare(before, reset).Contains("reset/rollover"), "Counter reset explicit");
        Check(WindowsDriveReliabilityProvider.Compare(before, before with { StableId = "replacement" }).Contains("Different"), "Replacement not compared");
        Check(WindowsDriveReliabilityProvider.Compare(before, before with { RawValues = new Dictionary<string, string>() }).Contains("No comparable"), "Missing not zero");
        Check(WindowsDriveReliabilityProvider.UnitFor("Temperature") == "°C" && WindowsDriveReliabilityProvider.UnitFor("ReadLatencyMax") == "ms", "Device counter units");
        var fixtureRoot = Path.Combine(Path.GetTempPath(), "PcDashboard-Drive-Fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixtureRoot);
        var fixtureCache = Path.Combine(fixtureRoot, "drive-reliability-history.json");
        try
        {
            File.WriteAllText(fixtureCache, "{\"Schema\":1,\"Devices\":null}");
            _ = new WindowsDriveReliabilityProvider(fixtureRoot); passed++;
            File.WriteAllText(fixtureCache, "damaged fixture cache");
            _ = new WindowsDriveReliabilityProvider(fixtureRoot); passed++;
        }
        finally { File.Delete(fixtureCache); Directory.Delete(fixtureRoot); }
        Console.WriteLine($"PASS: {passed} storage-reliability identity/reset/coverage fixtures (Demo data)"); return 0;
    }
}
