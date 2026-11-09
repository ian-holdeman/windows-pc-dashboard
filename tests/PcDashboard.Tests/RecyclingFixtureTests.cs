using PcDashboard.Infrastructure;

internal static class RecyclingFixtureTests
{
    public static List<(string Name, bool Passed, string Detail)> Run()
    {
        var results = new List<(string, bool, string)>();
        string root = Path.Combine(Path.GetTempPath(), "PcDashboard-recycling-fixtures-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
        void Test(string name, Action action)
        { try { action(); results.Add((name, true, "Fake recycling adapter only; no file deletion.")); } catch (Exception error) { results.Add((name, false, error.Message)); } }
        string a = Path.Combine(root, "a.log"), b = Path.Combine(root, "b.log");
        File.WriteAllText(a, "fixture-a"); File.WriteAllText(b, "fixture-b");
        var scanner = new StorageScanner();
        StorageScanReport Scan() => scanner.ScanAsync(root, [], default).GetAwaiter().GetResult();
        IReadOnlyList<CleanupActionResult> Execute(RecyclingActionExecutor executor, CleanupReviewPlan plan, IEnumerable<string>? paths = null, CancellationToken token = default)
            => executor.ExecuteAsync(plan, executor.Approve(plan), paths ?? [], token).GetAwaiter().GetResult();
        try
        {
            Test("recycling only exact selected items reach adapter", () =>
            {
                var fake = new FakeRecycler(); var executor = new RecyclingActionExecutor(fake);
                var plan = CleanupReviewPlan.Create(Scan(), [a]); var outcomes = Execute(executor, plan);
                Assert(fake.Paths.SequenceEqual([a]) && outcomes.Single().Status == "Recycled", "Selection or outcome diverged.");
                Assert(File.Exists(a) && File.Exists(b), "Fixture adapter must never delete files.");
            });
            Test("recycling approval is exact-plan and single-use", () =>
            {
                var executor = new RecyclingActionExecutor(new FakeRecycler());
                var plan = CleanupReviewPlan.Create(Scan(), [a]); var other = CleanupReviewPlan.Create(Scan(), [a]);
                var approval = executor.Approve(plan); bool wrong = false, replay = false;
                try { executor.ExecuteAsync(other, approval, [], default).GetAwaiter().GetResult(); } catch (InvalidOperationException) { wrong = true; }
                executor.ExecuteAsync(plan, approval, [], default).GetAwaiter().GetResult();
                try { executor.ExecuteAsync(plan, approval, [], default).GetAwaiter().GetResult(); } catch (InvalidOperationException) { replay = true; }
                Assert(wrong && replay, "Approval accepted another plan or replay.");
            });
            Test("recycling new protection skips without adapter", () =>
            {
                var fake = new FakeRecycler(); var plan = CleanupReviewPlan.Create(Scan(), [a]);
                var result = Execute(new(fake), plan, [a]); Assert(result.Single().Status == "Skipped" && fake.Paths.Count == 0, "Protected target reached recycler.");
            });
            Test("recycling changed candidate skips without adapter", () =>
            {
                var fake = new FakeRecycler(); var plan = CleanupReviewPlan.Create(Scan(), [a]); File.AppendAllText(a, "changed");
                var result = Execute(new(fake), plan); Assert(result.Single().Status == "Skipped" && fake.Paths.Count == 0, "Changed target reached recycler.");
            });
            Test("recycling cancellation preserves preceding completion", () =>
            {
                using var cancellation = new CancellationTokenSource(); var fake = new FakeRecycler { AfterItem = cancellation.Cancel };
                var result = Execute(new(fake), CleanupReviewPlan.Create(Scan(), [a, b]), token: cancellation.Token);
                Assert(result[0].Status == "Recycled" && result[1].Status == "Cancelled" && fake.Paths.Count == 1, "Cancellation hid completion or ran new work.");
            });
            Test("recycling adapter failure and uncertainty are not success", () =>
            {
                var failed = Execute(new(new FakeRecycler { Outcome = new(false, false, "Simulated shell refusal") }), CleanupReviewPlan.Create(Scan(), [a]));
                var unknown = Execute(new(new FakeRecycler { Outcome = new(false, false, "Simulated missing confirmation", true) }), CleanupReviewPlan.Create(Scan(), [a]));
                Assert(failed[0].Status == "Failed" && unknown[0].Status == "Unverified", "Shell failure/uncertainty treated as success.");
            });
            Test("recycling outcome callback failure preserves completion and stops new work", () =>
            {
                var fake = new FakeRecycler(); var executor = new RecyclingActionExecutor(fake);
                var plan = CleanupReviewPlan.Create(Scan(), [a, b]); int callbackCount = 0;
                var result = executor.ExecuteAsync(plan, executor.Approve(plan), [], default, _ => { callbackCount++; throw new IOException("Fixture history failure"); }).GetAwaiter().GetResult();
                Assert(result[0].Status == "Recycled" && result[0].Detail.Contains("callback failed") && result[1].Status == "Skipped", "Callback failure lost completion or allowed another action.");
                Assert(callbackCount == 1 && fake.Paths.Count == 1, "Execution continued after outcome persistence failure.");
            });
            Test("recycling read-only file is skipped", () =>
            {
                var plan = CleanupReviewPlan.Create(Scan(), [a]); File.SetAttributes(a, File.GetAttributes(a) | FileAttributes.ReadOnly);
                try
                { var fake = new FakeRecycler(); Assert(Execute(new(fake), plan)[0].Status == "Skipped" && fake.Paths.Count == 0, "Read-only file reached adapter."); }
                finally { File.SetAttributes(a, FileAttributes.Normal); }
            });
            Test("recycling held lease prevents content writers", () =>
            {
                bool rejected = false; var fake = new FakeRecycler { BeforeItem = () => { try { File.AppendAllText(a, "must fail"); } catch (IOException) { rejected = true; } } };
                var result = Execute(new(fake), CleanupReviewPlan.Create(Scan(), [a]));
                Assert(rejected && result[0].Status == "Recycled", "Content writer was not excluded by validated lease.");
            });
            Test("retained downloads are explicit private preferences", () =>
            {
                string retained = Path.Combine(root, "saved-installer.msi");
                File.WriteAllText(retained, "Generated protection fixture; not an installer.");
                var policy = new StoragePathPolicy(root, [retained]);
                Assert(!policy.Allows(retained, out var reason) && reason.Contains("protect", StringComparison.OrdinalIgnoreCase) && !StorageScanner.DefaultProtectedPaths().Any(p => p.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)),
                    "Explicit private protection was ignored, or public defaults embed personal filenames.");
            });
            Test("non-Git development projects are protected", () =>
            {
                string project = Path.Combine(root, "non-git-project"); Directory.CreateDirectory(project);
                File.WriteAllText(Path.Combine(project, "package.json"), "{}"); File.WriteAllText(Path.Combine(project, "build.log"), "do not touch");
                var report = scanner.ScanAsync(project, [], default).GetAwaiter().GetResult();
                Assert(report.ScannedFiles == 0 && report.Skipped.Count > 0, "Non-Git project files were classified for cleanup.");
            });
            Test("personal media documents and model files are protected in unusual locations", () =>
            {
                string unusual = Path.Combine(root, "unusual-location"); Directory.CreateDirectory(unusual);
                string[] names = ["photo.JPG", "recording.mKv", "camera.CR2", "notes.pdf", "sheet.XLSX", "weights.GGUF", "model.safetensors", "graph.onnx", "checkpoint.PT", "edit.veg"];
                foreach (string name in names) File.WriteAllText(Path.Combine(unusual, name), "disposable format-protection fixture");
                var report = scanner.ScanAsync(unusual, [], default).GetAwaiter().GetResult();
                Assert(report.Candidates.Count == 0 && report.ScannedFiles == 0 && report.Skipped.Count == names.Length, "Protected file types entered scan totals/candidates outside known folders.");
                Assert(report.Skipped.All(item => item.Reason.Contains("file type")), "File type exclusion was not explained.");
            });
            Test("protected file type is rechecked at review and action boundaries", () =>
            {
                string candidatePath = Path.Combine(root, "legacy-candidate.log"); File.WriteAllText(candidatePath, "fixture model bytes");
                var report = Scan(); var observed = report.Candidates.Single(candidate => candidate.Path == candidatePath);
                string modelPath = Path.Combine(root, "downloaded-weights.gguf"); File.Move(candidatePath, modelPath);
                // Represents exact metadata from an older/imported review that did not apply current type policy.
                var legacy = report with { Candidates = [observed with { Path = modelPath }] };
                var plan = CleanupReviewPlan.Create(legacy, [modelPath]);
                Assert(!plan.Revalidate([]).Single().Unchanged, "Review revalidation bypassed protected model type.");
                var fake = new FakeRecycler(); var result = Execute(new(fake), plan);
                Assert(result.Single().Status == "Skipped" && fake.Paths.Count == 0 && File.Exists(modelPath), "Protected model reached the recycling adapter.");
            });
        }
        finally
        {
            string canonical = Path.GetFullPath(root);
            if (canonical.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileName(canonical).StartsWith("PcDashboard-recycling-fixtures-", StringComparison.Ordinal)) Directory.Delete(canonical, true);
        }
        return results;
    }
    private sealed class FakeRecycler : IRecyclingAdapter
    {
        public List<string> Paths { get; } = [];
        public Action? BeforeItem { get; init; }
        public Action? AfterItem { get; init; }
        public RecyclingOutcome Outcome { get; init; } = new(true, false, "Fixture-only simulated Recycle Bin confirmation.");
        public RecyclingOutcome Recycle(CleanupCandidate item, Func<bool> revalidate, CancellationToken cancellationToken)
        {
            BeforeItem?.Invoke();
            if (!revalidate()) return new(false, false, "Fixture final validation refused.");
            Paths.Add(item.Path); AfterItem?.Invoke(); return Outcome;
        }
    }
}
