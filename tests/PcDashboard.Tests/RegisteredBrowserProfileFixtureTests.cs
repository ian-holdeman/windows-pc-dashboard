using System.Security.Cryptography;
using System.Text;
using PcDashboard.Infrastructure;

public static class RegisteredBrowserProfileFixtureTests
{
    public static async Task<List<(string Name, bool Passed, string Detail)>> RunAsync()
    {
        var results = new List<(string, bool, string)>();
        async Task Test(string name, Func<Task> action)
        {
            try { await action(); results.Add(("Registered browser " + name, true, "Generated profile files and injected signature/process evidence only; no personal data actions.")); }
            catch (Exception e) { results.Add(("Registered browser " + name, false, e.Message)); }
        }
        static void Check(bool condition, string detail) { if (!condition) throw new InvalidOperationException(detail); }
        static void Refuses(Action action) { try { action(); } catch (ArgumentException) { return; } throw new InvalidOperationException("An unvalidated or invalid definition was accepted."); }
        await Test("all four supported products require exact signed executable identity", async () =>
        {
            using var f = new Fixture();
            foreach (var family in Enum.GetValues<RegisteredBrowserFamily>())
            {
                var request = f.Request(family); var result = await f.Store.ValidateAsync(request, default);
                Check(result.Valid && result.Profile != null, result.Detail);
                Check(f.Store.Save(f.Store.Load().Append(result.Profile!)), "Valid profile did not persist.");
            }
            var report = await new RegisteredBrowserCleanupProvider(f.Store).ReadAsync(default);
            Check(report.Categories.Count == 4 && report.Profiles.All(x => x.Valid), "Supported profile categories were missing.");
            Check(report.Categories.All(x => x.Kind == CleanupCategoryKind.Cache && x.RequiresClosedApplications && x.ApplicationKey!.StartsWith("registered-browser:", StringComparison.Ordinal)), "A category lost its guard/cache-only contract.");
        });
        await Test("publisher, product, original filename and executable name each bind family", async () =>
        {
            using var f = new Fixture(); var request = f.Request(); var correct = f.Inspector.Create(request.ExecutablePath);
            foreach (var wrong in new[] { correct with { SignerSubject = "CN=Different Company" }, correct with { ProductName = "Chromium" }, correct with { OriginalFilename = "launcher.exe" }, correct with { CompanyName = "Wrong company" }, correct with { Path = request.ExecutablePath + ".other" }, correct with { Sha256 = "not-a-hash" } })
            {
                f.Inspector.Override = wrong;
                Check(!(await f.Store.ValidateAsync(request, default)).Valid, "Mismatched signed identity was accepted.");
            }
            f.Inspector.Override = correct with { Path = Path.Combine(Path.GetDirectoryName(request.ExecutablePath)!, "ChromePortable.exe") };
            Check(!(await f.Store.ValidateAsync(request with { ExecutablePath = f.Inspector.Override.Path }, default)).Valid, "Portable launcher was accepted as the browser.");
        });
        await Test("profile-format marker required and browser contents never persisted", async () =>
        {
            using var f = new Fixture(); var request = f.Request(); string marker = Path.Combine(request.ProfilePath, "Preferences");
            foreach (string bad in new[] { "", "{}", "[]", "{\"profile\":null}", "not JSON" })
            {
                File.WriteAllText(marker, bad); Check(!(await f.Store.ValidateAsync(request, default)).Valid, "Unrecognized marker accepted.");
            }
            File.WriteAllText(marker, "{\"profile\":{},\"fixture_personal_string\":\"NEVER_EXPORT_THIS\"}");
            var valid = await f.Store.ValidateAsync(request, default); Check(valid.Valid, valid.Detail); f.Store.Save([valid.Profile!]);
            Check(!File.ReadAllText(f.Store.CachePath).Contains("NEVER_EXPORT_THIS", StringComparison.Ordinal), "Personal marker content was persisted.");
            var firefox = f.Request(RegisteredBrowserFamily.Firefox); File.WriteAllText(Path.Combine(firefox.ProfilePath, "prefs.js"), "user_pref(\"any\", true);");
            Check(!(await f.Store.ValidateAsync(firefox, default)).Valid, "Unknown Firefox marker accepted.");
        });
        await Test("cache targets exclude every personal database, session and shader folder", async () =>
        {
            using var f = new Fixture(); var request = f.Request();
            foreach (var path in new[] { "GPUCache\\shader", "History", "Network\\Cookies", "Bookmarks", "Login Data", "Sessions\\Session_1", "Extensions\\state", "IndexedDB\\offline", "Local Storage\\leveldb\\data", "Downloads\\retained" }) f.Write(request.ProfilePath, path, "keep");
            var profile = await f.Add(request); var category = (await new RegisteredBrowserCleanupProvider(f.Store).ReadAsync(default)).Categories.Single();
            Check(category.Targets.Count == 2 && category.Targets.All(x => Path.GetFileName(x.Path) is "Cache" or "Code Cache"), "Cache allowlist widened.");
            Check(category.Targets.All(x => x.Recursive && !x.ExactFile && x.IncludePattern == "*"), "Unexpected target semantics.");
            var firefox = await f.Add(f.Request(RegisteredBrowserFamily.Firefox));
            f.Write(firefox.ProfilePath, "places.sqlite", "bookmarks and history"); f.Write(firefox.ProfilePath, "startupCache\\preserved", "keep");
            var firefoxCategory = (await new RegisteredBrowserCleanupProvider(f.Store).ReadAsync(default)).Categories.Single(x => x.Id.EndsWith(firefox.Id, StringComparison.Ordinal));
            Check(firefoxCategory.Targets.Count == 1 && Path.GetFileName(firefoxCategory.Targets[0].Path) == "cache2", "Firefox registration guessed other cache/database paths.");
        });
        await Test("missing caches have explicit status and never guess a Firefox local pair", async () =>
        {
            using var f = new Fixture(); var request = f.Request(RegisteredBrowserFamily.Firefox, caches: false); var result = await f.Store.ValidateAsync(request, default);
            Check(result.Valid && result.Detail.Contains("No supported cache", StringComparison.Ordinal), result.Detail); f.Store.Save([result.Profile!]);
            var report = await new RegisteredBrowserCleanupProvider(f.Store).ReadAsync(default);
            Check(report.Categories.Count == 0 && report.Profiles.Count == 1 && !report.Profiles[0].Valid && report.Profiles[0].Detail.Contains("never guessed", StringComparison.Ordinal), "Unavailable cache looks ready.");
        });
        await Test("canonical round trip stores definitions only and remains initially unselected", async () =>
        {
            using var f = new Fixture(); var profile = await f.Add(f.Request());
            var cold = new RegisteredBrowserProfileStore(f.Data, f.Inspector); Check(cold.Load().Single() == profile && cold.IsPersistent, "Cold load changed definition.");
            string json = File.ReadAllText(cold.CachePath);
            Check(!json.Contains("Selected", StringComparison.OrdinalIgnoreCase) && !json.Contains("Approval", StringComparison.OrdinalIgnoreCase), "Action state persisted with definition.");
            var first = await new RegisteredBrowserCleanupProvider(cold).ReadAsync(default); var second = await new RegisteredBrowserCleanupProvider(cold).ReadAsync(default);
            Check(first.Categories.Single().Id == second.Categories.Single().Id, "Stable definition generated unstable category ID.");
        });
        await Test("save rejects fabricated, mutated and duplicate definitions", async () =>
        {
            using var f = new Fixture(); var valid = await f.Store.ValidateAsync(f.Request(), default); var profile = valid.Profile!;
            Refuses(() => f.Store.Save([profile with { Label = "Changed after validation" }]));
            Refuses(() => f.Store.Save([profile with { ExecutableSha256 = new string('F', 64) }]));
            Refuses(() => f.Store.Save([profile, profile]));
            var duplicate = await f.Store.ValidateAsync(new(profile.Label + " duplicate", profile.Family, profile.ExecutablePath, profile.ProfilePath), default);
            Refuses(() => f.Store.Save([profile, duplicate.Profile!]));
            Check(f.Store.Save([profile]), "Valid concrete result rejected after invalid save attempts.");
        });
        await Test("corrupt and newer-schema storage are preserved with visible session fallback", async () =>
        {
            foreach (string contents in new[] { "{broken", "{\"Version\":999,\"Profiles\":[]}", new string('x', RegisteredBrowserProfileStore.MaximumFileBytes + 1) })
            {
                using var f = new Fixture(); Directory.CreateDirectory(f.Data); File.WriteAllText(f.Store.CachePath, contents);
                Check(f.Store.Load().Count == 0 && !f.Store.IsPersistent && f.Store.LastNotice != null, "Invalid storage falsely reported durable.");
                var result = await f.Store.ValidateAsync(f.Request(), default);
                Check(result.Valid && !f.Store.Save([result.Profile!]) && f.Store.Load().Count == 1, "Session fallback did not retain validated definition.");
                Check(File.ReadAllText(f.Store.CachePath) == contents, "Unknown original storage overwritten.");
            }
        });
        await Test("external store changes fail closed without overwriting the changed file", async () =>
        {
            using var f = new Fixture(); var profile = await f.Add(f.Request()); const string changed = "external change";
            File.WriteAllText(f.Store.CachePath, changed);
            Check(!f.Store.Save([]) && !f.Store.IsPersistent && f.Store.Load().Count == 0, "External edit did not trigger session fallback.");
            Check(File.ReadAllText(f.Store.CachePath) == changed, "External edit was overwritten.");
        });
        await Test("explicit null identity fields and oversized definition counts fail visibly", async () =>
        {
            using var f = new Fixture(); var profile = await f.Add(f.Request());
            string original = File.ReadAllText(f.Store.CachePath);
            foreach (string property in new[] { "ExecutableFileIdentity", "ProfileDirectoryIdentity", "ExecutablePath", "ProfilePath", "SignerSubject", "ProductName", "OriginalFilename" })
            {
                var document = System.Text.Json.Nodes.JsonNode.Parse(original)!;
                document["Profiles"]![0]![property] = null;
                string corrupt = document.ToJsonString(); File.WriteAllText(f.Store.CachePath, corrupt);
                var cold = new RegisteredBrowserProfileStore(f.Data, f.Inspector);
                Check(cold.Load().Count == 0 && !cold.IsPersistent && cold.LastNotice != null && File.ReadAllText(cold.CachePath) == corrupt, "Null " + property + " escaped preservation/fallback.");
            }
            var many = new List<RegisteredBrowserProfile>();
            using var other = new Fixture();
            for (int index = 0; index <= RegisteredBrowserProfileStore.MaximumProfiles; index++)
            {
                var validation = await other.Store.ValidateAsync(other.Request(), default); Check(validation.Valid, validation.Detail); many.Add(validation.Profile!);
            }
            Refuses(() => other.Store.Save(many));
        });
        await Test("normal marker rewrites preserve directory association but browser update invalidates it", async () =>
        {
            using var f = new Fixture(); var profile = await f.Add(f.Request());
            File.WriteAllText(Path.Combine(profile.ProfilePath, "Preferences"), "{\"profile\":{\"normal_setting_change\":true}}");
            Check((await new RegisteredBrowserCleanupProvider(f.Store).ReadAsync(default)).Profiles.Single().Valid, "Normal browser preference write forced re-registration.");
            f.Inspector.Hash = new string('F', 64);
            var changed = await new RegisteredBrowserCleanupProvider(f.Store).ReadAsync(default);
            Check(changed.Categories.Count == 0 && changed.Profiles.Single().Detail.Contains("changed", StringComparison.Ordinal), "Updated executable retained old approval identity.");
        });
        await Test("malformed changed marker is rejected in the current session and after cold load", async () =>
        {
            using var f = new Fixture(); var profile = await f.Add(f.Request());
            var category = (await new RegisteredBrowserCleanupProvider(f.Store).ReadAsync(default)).Categories.Single();
            File.WriteAllText(Path.Combine(profile.ProfilePath, "Preferences"), "malformed rewritten marker");
            var guard = new RegisteredBrowserCleanupGuard(f.Store, usageProbe: new Usage());
            Check(!(await guard.CheckAsync(category, default)).Safe, "Warm marker cache hid malformed replacement.");
            var cold = new RegisteredBrowserProfileStore(f.Data, f.Inspector);
            Check((await new RegisteredBrowserCleanupProvider(cold).ReadAsync(default)).Categories.Count == 0, "Cold discovery skipped marker format validation.");
            File.WriteAllText(Path.Combine(profile.ProfilePath, "Preferences"), "{\"profile\":{\"restored\":true}}");
            Check((await new RegisteredBrowserCleanupProvider(cold).ReadAsync(default)).Categories.Count == 1, "Valid preference rewrite did not recover.");
        });
        await Test("replaced same-path profile directory invalidates registration", async () =>
        {
            using var f = new Fixture(); var profile = await f.Add(f.Request());
            Directory.Move(profile.ProfilePath, profile.ProfilePath + "-original"); f.Write(profile.ProfilePath, "Preferences", "{\"profile\":{}}"); f.Write(profile.ProfilePath, "Cache\\fixture.bin", "new");
            var report = await new RegisteredBrowserCleanupProvider(f.Store).ReadAsync(default);
            Check(report.Categories.Count == 0 && !report.Profiles.Single().Valid, "Replaced folder inherited registration.");
        });
        await Test("all supported browser processes and exact resources block registered cleanup", async () =>
        {
            using var f = new Fixture(); await f.Add(f.Request()); var category = (await new RegisteredBrowserCleanupProvider(f.Store).ReadAsync(default)).Categories.Single(); var usage = new Usage();
            var guard = new RegisteredBrowserCleanupGuard(f.Store, usageProbe: usage);
            Check((await guard.CheckAsync(category, default)).Safe, "Closed fixture browser rejected.");
            Check(new[] { "chrome", "msedge", "brave", "firefox", "opera", "opera_gx" }.All(usage.Names.Contains), "Guard assumed selected Chromium family owned the profile exclusively.");
            Check(usage.Anchors.Any(x => Path.GetFileName(x) == "Preferences") && usage.Anchors.Any(x => Path.GetFileName(x) == "index"), "Exact profile/cache usage anchors missing.");
            usage.Running = true; Check(!(await guard.CheckAsync(category, default)).Safe, "Newly running browser missed.");
            usage.Running = false; usage.Locked = true; Check(!(await guard.CheckAsync(category, default)).Safe, "Active cache resource missed.");
        });
        await Test("altered category cannot widen registered allowlist or lose close guard", async () =>
        {
            using var f = new Fixture(); var profile = await f.Add(f.Request()); var category = (await new RegisteredBrowserCleanupProvider(f.Store).ReadAsync(default)).Categories.Single();
            var guard = new RegisteredBrowserCleanupGuard(f.Store, usageProbe: new Usage());
            foreach (var changed in new[] { category with { Targets = [new(profile.ProfilePath)] }, category with { RequiresClosedApplications = false }, category with { Kind = CleanupCategoryKind.BrowsingData }, category with { Targets = [new(category.Targets[0].Path, Recursive: false)] }, category with { Id = "different" } })
                Check(!(await guard.CheckAsync(changed, default)).Safe, "Altered category passed exact allowlist.");
        });
        await Test("removed profile invalidates an existing engine plan before adapter execution", async () =>
        {
            using var f = new Fixture(); await f.Add(f.Request()); var report = await new RegisteredBrowserCleanupProvider(f.Store).ReadAsync(default); var adapter = new NoDelete();
            var engine = new ManagedCleanupEngine(report.Categories, new RegisteredBrowserCleanupGuard(f.Store, usageProbe: new Usage()), deletionAdapter: adapter);
            var scan = await engine.ScanAsync(report.Categories.Select(x => x.Id), [], default); Check(scan.Candidates.Count > 0, "Fixture scan found no files.");
            var plan = engine.CreatePlan(scan, report.Categories.Select(x => x.Id)); var approval = engine.Approve(plan); f.Store.Save([]);
            var outcomes = await engine.ExecuteAsync(plan, approval, [], default);
            Check(adapter.Calls == 0 && outcomes.All(x => x.Status != "Deleted"), "Removed definition executed old plan.");
        });
        await Test("process restart and executable change block a reviewed engine plan", async () =>
        {
            foreach (bool executableChanged in new[] { false, true })
            {
                using var f = new Fixture(); await f.Add(f.Request()); var report = await new RegisteredBrowserCleanupProvider(f.Store).ReadAsync(default); var usage = new Usage(); var adapter = new NoDelete();
                var engine = new ManagedCleanupEngine(report.Categories, new RegisteredBrowserCleanupGuard(f.Store, usageProbe: usage), deletionAdapter: adapter);
                var scan = await engine.ScanAsync(report.Categories.Select(x => x.Id), [], default); var plan = engine.CreatePlan(scan, report.Categories.Select(x => x.Id)); var approval = engine.Approve(plan);
                if (executableChanged) f.Inspector.Hash = new string('E', 64); else usage.Running = true;
                var outcomes = await engine.ExecuteAsync(plan, approval, [], default);
                Check(scan.Candidates.Count > 0 && adapter.Calls == 0 && outcomes.All(x => x.Status != "Deleted"), "Changed identity/use executed reviewed plan.");
            }
        });
        await Test("explicit protected paths still exclude registered cache files", async () =>
        {
            using var f = new Fixture(); var profile = await f.Add(f.Request()); var report = await new RegisteredBrowserCleanupProvider(f.Store).ReadAsync(default);
            string retained = f.Write(profile.ProfilePath, "Cache\\retained-picture.jpg", "user protection");
            var engine = new ManagedCleanupEngine(report.Categories, new RegisteredBrowserCleanupGuard(f.Store, usageProbe: new Usage()), deletionAdapter: new NoDelete());
            var scan = await engine.ScanAsync(report.Categories.Select(x => x.Id), [retained], default);
            Check(scan.Candidates.Count > 0 && scan.Candidates.All(x => !x.Path.Equals(retained, StringComparison.OrdinalIgnoreCase)) && File.Exists(retained), "Registered cache bypassed explicit protection.");
        });
        await Test("broad paths, unsupported family and cancelled validation are rejected", async () =>
        {
            using var f = new Fixture(); var request = f.Request();
            foreach (string path in new[] { Path.GetPathRoot(request.ProfilePath)!, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"\\server\share\profile", request.ProfilePath + ":stream" })
                Check(!(await f.Store.ValidateAsync(request with { ProfilePath = path }, default)).Valid, "Broad or nonlocal path accepted.");
            Check(!(await f.Store.ValidateAsync(request with { Family = (RegisteredBrowserFamily)999 }, default)).Valid, "Unknown family accepted.");
            using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
            try { await f.Store.ValidateAsync(request, cancellation.Token); throw new InvalidOperationException("Cancelled validation continued."); } catch (OperationCanceledException) { }
        });
        await Test("ordinary catalog rows delegate to the existing guard", async () =>
        {
            using var f = new Fixture(); var fallback = new Fallback(); var wrapper = new RegisteredBrowserCleanupGuard(f.Store, fallback, new Usage());
            var category = new CleanupCategory("ordinary", "Windows", "Fixture", "", "", CleanupCategoryKind.Cache, [], TimeSpan.Zero);
            Check(!(await wrapper.CheckAsync(category, default)).Safe && fallback.Calls == 1, "Automatic catalog protection was bypassed.");
        });
        await Test("native verifier never trusts an unsigned fixture by browser filename", async () =>
        {
            using var f = new Fixture(); var request = f.Request(); var native = new RegisteredBrowserProfileStore(Path.Combine(f.Root, "native-data"));
            Check(!(await native.ValidateAsync(request, default)).Valid, "Unsigned generated chrome.exe was trusted by name.");
        });
        await Test("explicit Firefox local association exposes only its cache2 and survives cold load", async () =>
        {
            using var f = new Fixture(); var request = f.Request(RegisteredBrowserFamily.Firefox);
            string local = f.LocalCache(); request = request with { FirefoxLocalCachePath = local };
            foreach (string retained in new[] { "startupCache/compiled", "shader-cache/shader", "places.sqlite", "cookies.sqlite", "sessionstore-backups/recovery", "backups/saved" })
                f.Write(local, retained, "keep local data");
            var profile = await f.Add(request); var cold = new RegisteredBrowserProfileStore(f.Data, f.Inspector);
            Check(cold.Load().Single() == profile && profile.FirefoxLocalCachePath == local
                && !string.IsNullOrWhiteSpace(profile.FirefoxLocalCacheDirectoryIdentity) && !string.IsNullOrWhiteSpace(profile.FirefoxCacheDirectoryIdentity), "Separate folder identities were not persisted.");
            var report = await new RegisteredBrowserCleanupProvider(cold).ReadAsync(default); var category = report.Categories.Single();
            Check(category.Targets.Count == 1 && category.Targets[0].Path == Path.Combine(local, "cache2"), "Local association widened targets or kept scanning the root-profile cache instead.");
            var scan = await new ManagedCleanupEngine(report.Categories, new RegisteredBrowserCleanupGuard(cold, usageProbe: new Usage()), deletionAdapter: new NoDelete())
                .ScanAsync([category.Id], [], default);
            Check(scan.Candidates.Count == 1 && scan.Candidates[0].Path == Path.Combine(local, "cache2", "entries", "generated.bin"), "Associated cache scan reached personal or unrelated cache files.");
        });
        await Test("Firefox association is explicit and rejects other browsers broad roots overlaps and unknown layouts", async () =>
        {
            using var f = new Fixture(); var firefox = f.Request(RegisteredBrowserFamily.Firefox, caches: false); string local = f.LocalCache();
            var unpaired = await f.Add(firefox);
            Check((await new RegisteredBrowserCleanupProvider(f.Store).ReadAsync(default)).Categories.Count == 0, "A separate local cache was inferred without user selection.");
            Check(!(await f.Store.ValidateAsync(f.Request() with { FirefoxLocalCachePath = local }, default)).Valid, "A Chromium registration accepted Firefox-only local association.");
            foreach (string invalid in new[] { firefox.ProfilePath, Path.GetDirectoryName(firefox.ProfilePath)!, Path.GetPathRoot(local)!,
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Path.Combine(f.Root, "missing-local"), Path.Combine(local, "cache2") })
                Check(!(await f.Store.ValidateAsync(firefox with { FirefoxLocalCachePath = invalid }, default)).Valid, "Broad, overlapping, missing or wrongly leveled local folder was accepted.");
            string unknown = Path.Combine(f.Root, "unknown-local"); Directory.CreateDirectory(Path.Combine(unknown, "cache2"));
            Check(!(await f.Store.ValidateAsync(firefox with { FirefoxLocalCachePath = unknown }, default)).Valid, "A cache2 name without the expected entries directory was accepted.");
            Check(unpaired.FirefoxLocalCachePath is null, "Unpaired registration silently acquired a local path.");
        });
        await Test("replacing either Firefox local or cache2 directory blocks an existing plan", async () =>
        {
            foreach (bool replaceRoot in new[] { true, false })
            {
                using var f = new Fixture(); string local = f.LocalCache();
                await f.Add(f.Request(RegisteredBrowserFamily.Firefox, caches: false) with { FirefoxLocalCachePath = local });
                var report = await new RegisteredBrowserCleanupProvider(f.Store).ReadAsync(default); var adapter = new NoDelete();
                var engine = new ManagedCleanupEngine(report.Categories, new RegisteredBrowserCleanupGuard(f.Store, usageProbe: new Usage()), deletionAdapter: adapter);
                var ids = report.Categories.Select(category => category.Id).ToArray(); var scan = await engine.ScanAsync(ids, [], default);
                var plan = engine.CreatePlan(scan, ids); var approval = engine.Approve(plan);
                string old = replaceRoot ? local : Path.Combine(local, "cache2"); Directory.Move(old, old + "-previous");
                f.Write(local, "cache2/entries/generated.bin", "replacement data");
                var changed = await new RegisteredBrowserCleanupProvider(f.Store).ReadAsync(default);
                Check(changed.Categories.Count == 0 && changed.Profiles.Single().Detail.Contains("identity changed", StringComparison.Ordinal), "Replaced local/cache2 identity was silently adopted.");
                var outcomes = await engine.ExecuteAsync(plan, approval, [], default);
                Check(adapter.Calls == 0 && outcomes.All(outcome => outcome.Status != "Deleted"), "Stale local association reached cleanup adapter.");
            }
        });
        await Test("local association cannot be edited after validation or cold-loaded with incomplete identities", async () =>
        {
            using var f = new Fixture(); string local = f.LocalCache();
            var validation = await f.Store.ValidateAsync(f.Request(RegisteredBrowserFamily.Firefox, caches: false) with { FirefoxLocalCachePath = local }, default);
            Check(validation.Valid, validation.Detail); var profile = validation.Profile!;
            Refuses(() => f.Store.Save([profile with { FirefoxLocalCachePath = f.LocalCache() }]));
            Refuses(() => f.Store.Save([profile with { FirefoxCacheDirectoryIdentity = "forged" }]));
            Check(f.Store.Save([profile]), "Unchanged validated association was rejected.");
            string original = File.ReadAllText(f.Store.CachePath);
            foreach (string property in new[] { "FirefoxLocalCachePath", "FirefoxLocalCacheDirectoryIdentity", "FirefoxCacheDirectoryIdentity" })
            {
                var document = System.Text.Json.Nodes.JsonNode.Parse(original)!; document["Profiles"]![0]![property] = null;
                string corrupt = document.ToJsonString(); File.WriteAllText(f.Store.CachePath, corrupt);
                var cold = new RegisteredBrowserProfileStore(f.Data, f.Inspector);
                Check(cold.Load().Count == 0 && !cold.IsPersistent && cold.LastNotice != null && File.ReadAllText(cold.CachePath) == corrupt, "Incomplete local association escaped schema validation or overwrote evidence.");
            }
        });
        await Test("schema1 profiles load without guessing and upgrade only on explicit save", async () =>
        {
            using var f = new Fixture(); var profile = await f.Add(f.Request(RegisteredBrowserFamily.Firefox));
            var document = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(f.Store.CachePath))!; document["Version"] = 1;
            foreach (string property in new[] { "FirefoxLocalCachePath", "FirefoxLocalCacheDirectoryIdentity", "FirefoxCacheDirectoryIdentity" })
                document["Profiles"]![0]!.AsObject().Remove(property);
            string legacy = document.ToJsonString(); File.WriteAllText(f.Store.CachePath, legacy);
            var cold = new RegisteredBrowserProfileStore(f.Data, f.Inspector);
            Check(cold.Load().Single() == profile && cold.IsPersistent && File.ReadAllText(cold.CachePath) == legacy, "Legacy load rewrote data or changed an existing registration.");
            Check(cold.Save(cold.Load()), "Explicit schema upgrade failed.");
            var saved = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(cold.CachePath))!;
            Check(saved["Version"]!.GetValue<int>() == 2 && new RegisteredBrowserProfileStore(f.Data, f.Inspector).Load().Single().FirefoxLocalCachePath is null, "Explicit save guessed a cache association or omitted schema version2.");
        });
        await Test("future schema and unversioned local association preserve the original file", async () =>
        {
            using var f = new Fixture(); var profile = await f.Add(f.Request(RegisteredBrowserFamily.Firefox) with { FirefoxLocalCachePath = f.LocalCache() });
            string original = File.ReadAllText(f.Store.CachePath);
            foreach (int version in new[] { 1, 3 })
            {
                var document = System.Text.Json.Nodes.JsonNode.Parse(original)!; document["Version"] = version;
                string unsupported = document.ToJsonString(); File.WriteAllText(f.Store.CachePath, unsupported);
                var cold = new RegisteredBrowserProfileStore(f.Data, f.Inspector);
                Check(cold.Load().Count == 0 && !cold.IsPersistent && cold.LastNotice != null && File.ReadAllText(cold.CachePath) == unsupported,
                    "An unsupported schema was accepted or rewritten.");
            }
            Check(profile.FirefoxLocalCachePath is not null, "Fixture association was missing.");
        });
        await Test("explicit protection covers the separately registered local cache", async () =>
        {
            using var f = new Fixture(); string local = f.LocalCache();
            await f.Add(f.Request(RegisteredBrowserFamily.Firefox, caches: false) with { FirefoxLocalCachePath = local });
            var report = await new RegisteredBrowserCleanupProvider(f.Store).ReadAsync(default);
            var scan = await new ManagedCleanupEngine(report.Categories, new RegisteredBrowserCleanupGuard(f.Store, usageProbe: new Usage()), deletionAdapter: new NoDelete())
                .ScanAsync(report.Categories.Select(category => category.Id), [local], default);
            Check(scan.Candidates.Count == 0 && scan.Issues.Any(issue => issue.Reason.Contains("Protected", StringComparison.OrdinalIgnoreCase)), "Local association bypassed explicit protected paths.");
        });
        return results;
    }
    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "PcDashboardRegisteredBrowser-" + Guid.NewGuid().ToString("N"));
        public string Data => Path.Combine(Root, "settings");
        public Identity Inspector { get; } = new();
        public RegisteredBrowserProfileStore Store { get; }
        public Fixture() { Directory.CreateDirectory(Root); Store = new(Data, Inspector); }
        public BrowserProfileRequest Request(RegisteredBrowserFamily family = RegisteredBrowserFamily.Chrome, bool caches = true)
        {
            string profile = Path.Combine(Root, "profiles", family + "-" + Guid.NewGuid().ToString("N"));
            string exe = Path.Combine(Root, "browsers", family.ToString(), Identity.Filename(family)); Write(Path.GetDirectoryName(exe)!, Path.GetFileName(exe), "fake never executed executable");
            Write(profile, family == RegisteredBrowserFamily.Firefox ? "prefs.js" : "Preferences", family == RegisteredBrowserFamily.Firefox ? "// Mozilla User Preferences\nuser_pref(\"fixture\", true);" : "{\"profile\":{}}");
            if (caches)
            {
                if (family == RegisteredBrowserFamily.Firefox) Write(profile, "cache2\\entries\\generated.bin", "generated cache");
                else { Write(profile, "Cache\\index", "generated cache"); Write(profile, "Code Cache\\js\\generated.bin", "generated code cache"); }
            }
            return new("Fixture " + family, family, exe, profile);
        }
        public string Write(string root, string relative, string content) { string path = Path.Combine(root, relative); Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, content); return path; }
        public string LocalCache()
        {
            string path = Path.Combine(Root, "local-caches", Guid.NewGuid().ToString("N"));
            Write(path, "cache2/entries/generated.bin", "generated HTTP cache"); return path;
        }
        public async Task<RegisteredBrowserProfile> Add(BrowserProfileRequest request)
        {
            var validation = await Store.ValidateAsync(request, default);
            if (!validation.Valid) throw new InvalidOperationException(validation.Detail);
            if (!Store.Save(Store.Load().Append(validation.Profile!))) throw new InvalidOperationException(Store.LastNotice);
            return validation.Profile!;
        }
        public void Dispose()
        {
            string path = Path.GetFullPath(Root), temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) + Path.DirectorySeparatorChar;
            if (!path.StartsWith(temp, StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(path).StartsWith("PcDashboardRegisteredBrowser-", StringComparison.Ordinal)) throw new InvalidOperationException("Fixture cleanup escaped its generated root.");
            try { Directory.Delete(path, true); } catch (IOException) { }
        }
    }
    private sealed class Identity : IBrowserProfileIdentityInspector
    {
        public string Hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("fixture signed browser evidence")));
        public SignedExecutableEvidence? Override;
        public static string Filename(RegisteredBrowserFamily family) => family switch { RegisteredBrowserFamily.Chrome => "chrome.exe", RegisteredBrowserFamily.Edge => "msedge.exe", RegisteredBrowserFamily.Brave => "brave.exe", _ => "firefox.exe" };
        public SignedExecutableEvidence Create(string path)
        {
            var family = Enum.Parse<RegisteredBrowserFamily>(Path.GetFileName(Path.GetDirectoryName(path)!));
            var (company, product) = family switch { RegisteredBrowserFamily.Chrome => ("Google LLC", "Google Chrome"), RegisteredBrowserFamily.Edge => ("Microsoft Corporation", "Microsoft Edge"), RegisteredBrowserFamily.Brave => ("Brave Software, Inc.", "Brave Browser"), _ => ("Mozilla Corporation", "Firefox") };
            return new(path, Hash, "CN=\"" + company + "\"", company, "fixture", company, product, "1.0", "1.0", "x64", Filename(family));
        }
        public Task<SignedExecutableEvidence> InspectAsync(string executablePath, CancellationToken cancellationToken) { cancellationToken.ThrowIfCancellationRequested(); return Task.FromResult(Override ?? Create(executablePath)); }
    }
    private sealed class Usage : ICleanupUsageProbe
    {
        public bool Running, Locked;
        public IReadOnlyList<string> Names = [], Anchors = [];
        public CleanupProcessCheck CheckProcesses(IReadOnlyList<string> names) { Names = names; return new(!Running, Running ? "Fixture running process." : "Fixture closed."); }
        public CleanupProcessCheck CheckResources(IReadOnlyList<string> paths) { Anchors = paths; return new(!Locked, Locked ? "Fixture resource in use." : "Fixture resources free."); }
    }
    private sealed class NoDelete : IPermanentCleanupAdapter
    {
        public int Calls;
        public PermanentCleanupOutcome Delete(ManagedCleanupItem item, Func<bool> revalidate, CancellationToken cancellationToken) { Calls++; return new(false, false, "Fixture adapter never deletes."); }
    }
    private sealed class Fallback : ICleanupProcessGuard
    {
        public int Calls;
        public Task<CleanupProcessCheck> CheckAsync(CleanupCategory category, CancellationToken cancellationToken) { Calls++; return Task.FromResult(new CleanupProcessCheck(false, "Fixture fallback.")); }
    }
}
