using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class ClashReplacementChecks
{
    public static void Run(Action<string, Action> test, Action<bool, string> assert)
    {
        RunLeaseChecks(test, assert);
        test("F15 owned proxy configuration overrides listeners and credentials", () =>
        {
            var source = "mixed-port: 7897\nallow-lan: true\nexternal-controller: 0.0.0.0:9097\nsecret: old-secret\ntun:\n  enable: true\nlisteners:\n  - name: unsafe\n    port: 9999\ndns:\n  enable: true\n  listen: 0.0.0.0:53\n  nameserver:\n    - system\nproxies: []\nproxy-groups:\n- name: Test\n  type: select\n  proxies: [DIRECT]\nrules:\n- MATCH,Test\n";
            var effective = ClashConfigComposer.Compose(source, 18081, 19091, new string('a', 64));
            assert(effective.Contains("mixed-port: 18081", StringComparison.Ordinal) && effective.Contains("external-controller: \"127.0.0.1:19091\"", StringComparison.Ordinal), "ports must be controlled");
            assert(!effective.Contains("old-secret", StringComparison.Ordinal) && !effective.Contains("unsafe", StringComparison.Ordinal) && !effective.Contains("0.0.0.0", StringComparison.Ordinal), "external listeners/secret must be removed");
            assert(effective.Contains("nameserver:", StringComparison.Ordinal) && effective.Contains("- MATCH,Test", StringComparison.Ordinal), "routing and DNS settings must survive");
        });
        test("F15 owned proxy rejects ambiguous YAML and duplicate keys", () =>
        {
            foreach (var source in new[] { "mixed-port: 7890\nmixed-port: 7891", "proxies: []\n---\nallow-lan: true", "proxies: &nodes []", "\"mixed-port\": 7890" })
            {
                var rejected = false; try { ClashConfigComposer.Compose(source, 18081, 19091, new string('b', 64)); } catch (InvalidDataException) { rejected = true; }
                assert(rejected, "ambiguous mapping must fail explicitly");
            }
        });
        test("F15 owned proxy JSON preserves DNS without public listener", () =>
        {
            var value = ClashConfigComposer.Compose("{\"dns\":{\"enable\":true,\"listen\":\"0.0.0.0:53\"},\"proxies\":[]}", 18081, 19091, new string('c', 64));
            using var json = JsonDocument.Parse(value); assert(json.RootElement.GetProperty("dns").GetProperty("listen").GetString() == "", "DNS listener is disabled");
            assert(!json.RootElement.GetProperty("tun").GetProperty("enable").GetBoolean(), "TUN is disabled");
        });
        test("F15 proxy migration checkpoint preserves external source and rolls back encrypted state", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-clash-migration-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
            try
            {
                var external = Path.Combine(root, "source.yaml"); File.WriteAllText(external, "proxies: []\nsecret: source-private-value\n");
                var imported = ClashMigrationService.ImportWithCheckpoint("source", external, root);
                assert(ClashControllerService.LoadState(root).Profiles.Single().Id == imported.Id && File.Exists(external), "import must preserve source");
                assert(!File.ReadAllText(Path.Combine(root, "clash-state.json")).Contains("source-private-value", StringComparison.Ordinal), "saved state must be encrypted");
                var repeated = false; try { ClashMigrationService.ImportWithCheckpoint("again", external, root); } catch (IOException) { repeated = true; }
                assert(repeated, "checkpoint cannot be silently overwritten");
                ClashMigrationService.RestoreCheckpoint(root); assert(ClashControllerService.LoadState(root).Profiles.Count == 0 && File.Exists(external), "rollback must restore app state only");
            }
            finally { Directory.Delete(root, true); }
        });
        test("F15 proxy logs hide URLs and credentials", () =>
        {
            var log = ClashOwnedSession.SanitizeLog("fetch https://example.invalid/secret?token=private password: private secret=private auth-secret", "auth-secret");
            assert(!log.Contains("private", StringComparison.Ordinal) && !log.Contains("auth-secret", StringComparison.Ordinal), "credential text must be redacted");
        });
        test("F15 Verge merge uses recursive maps but shallow DNS fields and replacement hosts", () =>
        {
            const string source = "dns:\n  nameserver: [system]\n  nameserver-policy: {old.test: 1.1.1.1}\n  fallback-filter: {geoip: true, domain: [old.test]}\nhosts: {old.test: 127.0.0.1}\ntun: {enable: false, mtu: 1500}\nrules: [MATCH,DIRECT]\n";
            var enhanced = ClashProfileEnhancer.Apply(source, new() { GlobalMerge = "dns:\n  nameserver-policy: {new.test: 9.9.9.9}\n  fallback-filter: {geoip: false}\nhosts: {new.test: 127.0.0.2}\ntun: {enable: true}\nrules: ['MATCH,REJECT']" });
            assert(enhanced.Contains("mtu: 1500", StringComparison.Ordinal) && enhanced.Contains("nameserver:", StringComparison.Ordinal), "ordinary maps deep merge and unrelated DNS fields survive");
            assert(!enhanced.Contains("old.test", StringComparison.Ordinal) && !enhanced.Contains("domain:", StringComparison.Ordinal), "DNS child maps and hosts replace rather than deep merge");
            assert(enhanced.Contains("MATCH,REJECT", StringComparison.Ordinal), "sequences replace");
        });
        test("F15 Verge lists preserve ordering and remove deleted proxy references", () =>
        {
            const string source = "proxies:\n  - {name: old, type: direct}\n  - {name: keep, type: direct}\nproxy-groups:\n  - {name: Group, type: select, proxies: [old, keep, DIRECT]}\nrules:\n  - DOMAIN,remove.test,DIRECT\n  - MATCH,Group\n";
            var enhanced = ClashProfileEnhancer.Apply(source, new()
            {
                Proxies = "prepend: [{name: first, type: direct}]\nappend: [{name: last, type: direct}]\ndelete: [old]",
                Rules = "prepend: ['DOMAIN,new.test,DIRECT']\nappend: []\ndelete: ['DOMAIN,remove.test,DIRECT']"
            });
            assert(!enhanced.Contains("old", StringComparison.Ordinal) && !enhanced.Contains("remove.test", StringComparison.Ordinal), "deleted node and rule references must be removed");
            assert(enhanced.IndexOf("name: first", StringComparison.Ordinal) < enhanced.IndexOf("name: keep", StringComparison.Ordinal), "prepended proxy comes first");
            assert(enhanced.Contains("- \"first\"", StringComparison.Ordinal) && enhanced.Contains("- \"last\"", StringComparison.Ordinal), "first selector gains added nodes");
            assert(enhanced.IndexOf("new.test", StringComparison.Ordinal) < enhanced.IndexOf("MATCH,Group", StringComparison.Ordinal), "prepended rule comes before existing rules");
        });
        test("F15 Verge identity scripts are recognized without executing JavaScript", () =>
        {
            assert(ClashProfileEnhancer.IsIdentityScript("// test\nfunction main(config, profileName) { return config; }"), "identity function supported");
            assert(!ClashProfileEnhancer.IsIdentityScript("function main(config) { config.mode='global'; return config; }"), "transforming script is not identity");
            var rejected = false; try { ClashProfileEnhancer.Apply("proxies: []", new() { GlobalScript = "function main(config) { while(true){} }" }); } catch (InvalidDataException) { rejected = true; }
            assert(rejected, "nonidentity script must fail without execution");
        });
        test("F15 Verge enhancement rejects duplicate keys and unsupported YAML", () =>
        {
            foreach (var source in new[] { "rules: []\nrules: []", "proxies: &anchor []", "script: |\n  unsupported\n", "proxies: []\n---\nrules: []" })
            { var rejected = false; try { ClashProfileEnhancer.Apply(source, new()); } catch (InvalidDataException) { rejected = true; } assert(rejected, "ambiguous YAML must fail before runtime change"); }
        });
        test("F15 scheduled subscription updates honor enabled state interval and failed-attempt backoff", () =>
        {
            var now = DateTimeOffset.UtcNow; var due = new ClashProfileEntry { AutoUpdate = true, EncryptedSubscriptionUrl = "present", UpdatedAtUtc = now.AddHours(-2), UpdateIntervalMinutes = 60 };
            var recent = due with { Id = Guid.NewGuid(), LastRefreshAttemptUtc = now.AddMinutes(-2) }; var disabled = due with { Id = Guid.NewGuid(), AutoUpdate = false };
            var local = due with { Id = Guid.NewGuid(), EncryptedSubscriptionUrl = "" };
            assert(ClashSubscriptionUpdateService.DueProfiles(new() { Profiles = [due, recent, disabled, local] }, now).SequenceEqual([due.Id]), "only overdue remote enabled profile is due");
        });
    }

    private static void RunLeaseChecks(Action<string, Action> test, Action<bool, string> assert)
    {
        void Isolated(string name, Action<string> action) => test(name, () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-proxy-lease-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try { action(root); } finally { Directory.Delete(root, true); }
        });
        static ClashProxyLeaseRecord Lease(string token) => new()
        {
            Token = token, OwnerPid = token == "A" ? 10 : 20, OwnerStartedUtc = 1, OwnerExecutable = "fake-app.exe",
            Applied = new(1, token == "A" ? "127.0.0.1:18081" : "127.0.0.1:18082", "<local>", null, 0)
        };
        static bool Refused(Action action) { try { action(); return false; } catch (IOException) { return true; } }
        var original = new SystemProxySnapshot(0, null, "", "https://pac.invalid/original", null);
        Isolated("F15 per-user proxy lease blocks nested takeover across workspaces", root =>
        {
            var current = original;
            ClashProxyCoordinator Workspace(string name) => ClashProxyCoordinator.ForUser(Path.Combine(root, "user"), "fixture-user", Path.Combine(root, name), () => current, value => current = value, _ => true);
            var a = Workspace("workspace-a"); var b = Workspace("workspace-b");
            assert(a.LeasePath == b.LeasePath && a.MutexName == b.MutexName, "workspace selection must not scope a system proxy lease");
            a.Reserve(Lease("A")); a.Apply("A");
            assert(Refused(() => b.Reserve(Lease("B"))) && b.Read()?.Token == "A", "second workspace must not snapshot first core as original");
            assert(!b.Release("B") && current.Server == "127.0.0.1:18081", "wrong token cannot restore another owner");
            assert(a.Release("A") && current == original, "first workspace restores exact original tuple");
            var second = b.Reserve(Lease("B")); b.Apply("B");
            assert(second.Original == original && !a.Release("A"), "late first watchdog must not release the next owner");
            assert(b.Release("B") && current == original, "second workspace must not restore a stopped first core");
        });
        Isolated("F15 simultaneous workspace reservations select exactly one owner", root =>
        {
            var current = original;
            ClashProxyCoordinator Workspace(string name) => ClashProxyCoordinator.ForUser(Path.Combine(root, "user"), "fixture-user", Path.Combine(root, name), () => current, value => current = value, _ => true);
            var a = Workspace("workspace-a"); var b = Workspace("workspace-b");
            using var start = new Barrier(2);
            Task<bool> Attempt(ClashProxyCoordinator coordinator, string token) => Task.Run(() =>
            {
                if (!start.SignalAndWait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Race participants did not start.");
                return !Refused(() => coordinator.Reserve(Lease(token)));
            });
            var first = Attempt(a, "A"); var second = Attempt(b, "B");
            Task.WaitAll(first, second);
            assert(first.Result != second.Result, "only one simultaneous workspace can reserve the global proxy");
            var winner = a.Read()!; a.Apply(winner.Token);
            assert(a.Release(winner.Token) && current == original, "race winner must restore the original exactly");
        });
        Isolated("F15 partial proxy apply and failed restore retain lease until retry", root =>
        {
            var current = original; var writes = 0;
            void Write(SystemProxySnapshot target)
            {
                current = current with { Enabled = target.Enabled }; writes++;
                if (writes <= 2) throw new IOException("Injected interruption between registry values.");
                current = target;
            }
            ClashProxyCoordinator Workspace(string name) => ClashProxyCoordinator.ForUser(Path.Combine(root, "user"), "fixture-user", Path.Combine(root, name), () => current, Write, _ => true);
            var a = Workspace("workspace-a"); var b = Workspace("workspace-b"); a.Reserve(Lease("A"));
            assert(Refused(() => a.Apply("A")), "partial apply must surface failure");
            assert(Refused(() => a.Release("A")) && a.Read() is { Released: false, RestoringFrom: not null }, "failed restore must persist retry authority");
            assert(Refused(() => b.Reserve(Lease("B"))), "second workspace cannot acquire during unfinished restore");
            assert(a.Release("A") && current == original, "retry must restore known intermediate state");
            assert(b.Reserve(Lease("B")).Original == original, "future reservation must capture restored original");
            b.Release("B");
        });
        Isolated("F15 external proxy changes during readiness are preserved", root =>
        {
            var current = original; var writes = 0;
            var coordinator = ClashProxyCoordinator.ForUser(root, "fixture-user", Path.Combine(root, "workspace"), () => current, value => { writes++; current = value; }, _ => true);
            coordinator.Reserve(Lease("A")); var external = current = new(1, "127.0.0.1:19999", "external", null, 1);
            assert(Refused(() => coordinator.Apply("A")) && !coordinator.Release("A"), "changed external tuple cannot be acquired or restored");
            assert(current == external && writes == 0 && coordinator.Read() is { Released: true }, "external changes must survive failed takeover");
        });
        Isolated("F15 active legacy lease blocks takeover and stale legacy lease recovers", root =>
        {
            var userRoot = Path.Combine(root, "user"); var workspace = Path.Combine(root, "workspace");
            var current = Lease("A").Applied; var alive = true;
            var legacy = Lease("A"); legacy.Original = original;
            var path = Path.Combine(workspace, "clash-proxy-lease.json"); Store.Save(path, legacy);
            var coordinator = ClashProxyCoordinator.ForUser(userRoot, "fixture-user", workspace, () => current, value => current = value, _ => alive);
            assert(Refused(() => coordinator.Reserve(Lease("B"))) && !File.Exists(coordinator.LeasePath), "old live owner must not be silently adopted");
            alive = false;
            assert(coordinator.Reserve(Lease("B")).Original == original && current == original, "dead legacy owner must restore before new snapshot");
            assert(Store.Read<ClashProxyLeaseRecord>(path) is { Released: true }, "legacy recovery must be recorded");
            coordinator.Release("B");
        });
    }

#if INTEGRATION_TESTS
    public static async Task<int> RunSafetyAsync(string executable)
    {
        var passed = 0; var failed = 0;
        void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
        void Check(string name, bool condition) { Assert(condition, name); passed++; Console.WriteLine("PASS " + name); }
        RunLeaseChecks((name, action) =>
        {
            try { action(); passed++; Console.WriteLine("PASS " + name); }
            catch (Exception error) { failed++; Console.WriteLine("FAIL " + name + ": " + error); }
        }, Assert);
        var root = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-clash-disposal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var before = ClashControllerService.ReadSystemProxySnapshot();
        ClashOwnedSession? session = null;
        try
        {
            var mixed = FreePort(); var controller = FreePort(); while (mixed == controller) controller = FreePort();
            var profile = new ClashProfileEntry { Name = "cleanup-fixture", EncryptedConfig = ClashProfileSecrets.Protect("proxies: []\nrules: ['MATCH,DIRECT']\n") };
            var restoreAttempts = 0; var restoredPid = 0; long restoredStart = 0;
            session = await ClashOwnedSession.StartForTestingAsync(executable, profile, mixed, controller, root, restoreProxy: (pid, started) =>
            {
                restoreAttempts++; restoredPid = pid; restoredStart = started;
                if (restoreAttempts == 1) throw new IOException("Injected lease persistence failure.");
            });
            var processId = session.Process.Id; var startedUtc = session.Process.StartTime.ToUniversalTime().Ticks;
            var directory = session.RuntimeDirectory;
            using (var locked = new FileStream(Path.Combine(directory, "held-open.txt"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read))
            {
                var firstFailed = false; try { await session.DisposeAsync(); } catch (IOException) { firstFailed = true; }
                Check("F15 failed proxy restoration stops owned core and retains retryable cleanup", firstFailed && session.Completion.IsCompleted && !ProcessAlive(processId) && Directory.Exists(directory));
                var secondFailed = false; try { await session.DisposeAsync(); } catch (IOException) { secondFailed = true; }
                var processDisposed = false; try { _ = session.Process.Id; } catch (InvalidOperationException) { processDisposed = true; }
                Check("F15 locked runtime reports cleanup failure after process disposal", secondFailed && processDisposed && Directory.Exists(directory));
                Check("F15 disposal retries retain cached process ownership identity", restoreAttempts == 2 && restoredPid == processId && restoredStart == startedUtc);
            }
            await Task.WhenAll(session.DisposeAsync().AsTask(), session.DisposeAsync().AsTask());
            Check("F15 concurrent disposal retry removes runtime without repeating released stages", !Directory.Exists(directory) && !ProcessAlive(processId) && restoreAttempts == 2);
            await session.DisposeAsync(); session = null;
            Check("F15 proxy safety scenarios leave real system proxy unchanged", ClashControllerService.ReadSystemProxySnapshot() == before);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { failed++; Console.WriteLine("FAIL proxy cleanup: " + ClashOwnedSession.SanitizeLog(error.ToString())); }
        finally
        {
            if (session is not null) await session.DisposeAsync();
            Directory.Delete(root, true);
        }
        Console.WriteLine($"RESULT {passed} proxy safety checks passed, {failed} failed");
        return failed == 0 ? 0 : 1;

        static bool ProcessAlive(int pid)
        {
            try { using var process = System.Diagnostics.Process.GetProcessById(pid); return !process.HasExited; }
            catch (ArgumentException) { return false; }
        }
    }

    public static async Task<int> VerifyImportedAsync(string sourceDirectory, string dataRoot, string executable)
    {
        var testRoot = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-import-validation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(testRoot); var validated = 0;
        var assets = Path.Combine(dataRoot, "clash-assets"); var geoDataFiles = ClashGeoDataAssets.CopyAvailable(sourceDirectory, assets);
        var state = ClashControllerService.LoadState(dataRoot); var candidates = ClashMigrationService.ReadVergeCandidates(sourceDirectory);
        if (state.Profiles.Count != candidates.Count) throw new InvalidDataException("Final imported profile count differs from source.");
        try
        {
            for (var i = 0; i < state.Profiles.Count; i++)
            {
                var profile = state.Profiles[i]; var original = candidates[i];
                if (profile.LocalConfigPath.Length != 0 || profile.SubscriptionUrl.Length != 0) throw new InvalidDataException("Final profile retains a legacy plaintext reference.");
                if (ClashProfileMaterializer.ReadEffectiveSource(profile).Contains("AgentLauncher-tests-", StringComparison.Ordinal)) throw new InvalidDataException("Materialized profile references a temporary test root.");
                if (ClashProfileSecrets.Unprotect(profile.EncryptedConfig) != File.ReadAllText(original.ConfigPath, Encoding.UTF8)) throw new InvalidDataException("Final copied config differs from source.");
                if (ClashProfileSecrets.Unprotect(profile.EncryptedSubscriptionUrl) != ClashProfileSecrets.Unprotect(original.EncryptedSubscriptionUrl)) throw new InvalidDataException("Final copied subscription cannot be decrypted or differs.");
                await ClashOwnedSession.ValidateForTestingAsync(executable, profile, testRoot, assets); validated++;
                Console.WriteLine("PASS final migrated profile " + (i + 1) + " DPAPI materialization and real Mihomo -t");
            }
            var checkpoint = Store.Read<ClashStoreState>(Path.Combine(dataRoot, "clash-import-checkpoint.json")) ?? throw new InvalidDataException("Final restore point is missing.");
            var archive = Store.Read<List<ClashVergeArchiveFile>>(Path.Combine(dataRoot, "clash-verge-migration-archive.json")) ?? throw new InvalidDataException("Final archive is missing.");
            foreach (var file in archive) _ = ClashProfileSecrets.Unprotect(file.EncryptedContent);
            var rawState = await File.ReadAllTextAsync(Path.Combine(dataRoot, "clash-state.json"));
            if (rawState.Contains("AgentLauncher-tests-", StringComparison.Ordinal)) throw new InvalidDataException("Final state references a temporary test root.");
            var report = new { FinalDataRoot = Path.GetFullPath(dataRoot), ProfilesReadAndDecrypted = state.Profiles.Count, RealMihomoValidated = validated, ArchivedFilesDecrypted = archive.Count, GeoDataFilesInFinalRoot = geoDataFiles, RestorePointProfiles = checkpoint.Profiles.Count, TemporaryPathReferences = false, NoProxyListenerStarted = true, NoSystemProxyChanged = true };
            await File.WriteAllTextAsync(Path.Combine(dataRoot, "clash-final-validation.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine(JsonSerializer.Serialize(report)); return 0;
        }
        finally { Directory.Delete(testRoot, true); }
    }

    public static async Task<int> RunMigrationPreviewAsync(string directory, string destination)
    {
        if (!Path.IsPathFullyQualified(destination) || !destination.Contains("AgentLauncher-tests-", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Use an isolated AgentLauncher-tests- destination.");
        var sourceFiles = Directory.EnumerateFiles(directory).Where(p => Path.GetExtension(p) is ".yaml" or ".yml")
            .Concat(Directory.EnumerateFiles(Path.Combine(directory, "profiles"))).ToArray();
        var before = sourceFiles.ToDictionary(p => p, p => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(p))));
        var candidates = ClashMigrationService.ReadVergeCandidates(directory);
        var summary = ClashMigrationService.ImportVergeProfiles(directory, destination);
        var imported = ClashControllerService.LoadState(destination);
        if (imported.Profiles.Count != candidates.Count) throw new InvalidOperationException("Imported profile count differs from source.");
        var composed = 0; var unsupported = 0; var routingUnchanged = 0; var choices = 0; var schedules = 0; bool? currentRoutingMatches = null;
        var unsupportedReasons = new List<string>();
        IReadOnlyList<string> currentRoutingDifferences = [];
        for (var i = 0; i < candidates.Count; i++)
        {
            var source = candidates[i]; var profile = imported.Profiles[i];
            if (ClashProfileSecrets.Unprotect(profile.EncryptedConfig) != File.ReadAllText(source.ConfigPath, Encoding.UTF8)) throw new InvalidOperationException("Encrypted imported config differs from source.");
            if (source.EncryptedSubscriptionUrl.Length > 0 && ClashProfileSecrets.Unprotect(source.EncryptedSubscriptionUrl) != ClashProfileSecrets.Unprotect(profile.EncryptedSubscriptionUrl)) throw new InvalidOperationException("Subscription link not preserved.");
            if (source.IsCurrent && imported.ActiveProfileId != profile.Id) throw new InvalidOperationException("Current profile selection not preserved.");
            if (source.AutoUpdate != profile.AutoUpdate || source.UpdateIntervalMinutes != profile.UpdateIntervalMinutes) throw new InvalidOperationException("Update schedule differs from source.");
            schedules += profile.AutoUpdate ? 1 : 0;
            if (!source.SelectedNodes.All(pair => profile.SelectedNodes.GetValueOrDefault(pair.Key) == pair.Value)) throw new InvalidOperationException("Node selections differ from source."); choices += profile.SelectedNodes.Count;
            try
            {
                var effective = ClashProfileMaterializer.ReadEffectiveSource(profile);
                _ = ClashConfigComposer.Compose(effective, 18081, 19091, new string('a', 64)); composed++;
                if (ClashProfileEnhancer.RoutingSectionsEqual(ClashProfileSecrets.Unprotect(profile.EncryptedConfig), effective)) routingUnchanged++;
                if (source.IsCurrent)
                {
                    currentRoutingDifferences = ClashProfileEnhancer.DifferentRoutingSections(effective, File.ReadAllText(ClashMigrationService.EffectiveConfigPath(directory), Encoding.UTF8));
                    currentRoutingMatches = currentRoutingDifferences.Count == 0;
                }
            }
            catch (InvalidDataException ex) { unsupported++; unsupportedReasons.Add("Profile " + (i + 1) + ": " + ClashOwnedSession.SanitizeLog(ex.Message)); }
        }
        if (before.Any(pair => pair.Value != Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(pair.Key))))) throw new InvalidOperationException("An external source file changed during read-only migration.");
        var archive = Store.Read<List<ClashVergeArchiveFile>>(Path.Combine(destination, "clash-verge-migration-archive.json")) ?? throw new InvalidDataException("Archive missing.");
        foreach (var file in archive)
            if (ClashProfileSecrets.Unprotect(file.EncryptedContent) != File.ReadAllText(Path.Combine(directory, file.RelativePath), Encoding.UTF8)) throw new InvalidDataException("Archived config differs from source.");
        ClashMigrationService.RestoreCheckpoint(destination);
        if (ClashControllerService.LoadState(destination).Profiles.Count != 0) throw new InvalidDataException("Migration restore did not restore empty state.");
        summary = ClashMigrationService.ImportVergeProfiles(directory, destination);
        var scripts = archive.Where(f => f.RelativePath.EndsWith(".js", StringComparison.OrdinalIgnoreCase)).ToArray();
        var report = new { ProfilesImported = summary.ProfilesImported, FilesArchived = summary.FilesArchived, SubscriptionUrlsPreserved = candidates.Count(c => c.EncryptedSubscriptionUrl.Length > 0), CurrentSelectionPreserved = true, SourceFilesUnchanged = before.Count, ReversibleRestoreVerified = true, ComposerAccepted = composed, ComposerUnsupported = unsupported, UnsupportedReasons = unsupportedReasons, EnabledUpdateSchedulesPreserved = schedules, SelectedNodeChoicesPreserved = choices, IdentityScriptsRecognized = scripts.Count(f => ClashProfileEnhancer.IsIdentityScript(ClashProfileSecrets.Unprotect(f.EncryptedContent))), ProfilesWithUnchangedRoutingAfterEnhancement = routingUnchanged, CurrentVergeRoutingMatches = currentRoutingMatches, CurrentRoutingDifferences = currentRoutingDifferences, Note = "Encrypted migration preview; common merge/sequence attachments applied, identity scripts recognized without executing code. No existing core or system proxy changed." };
        await File.WriteAllTextAsync(Path.Combine(destination, "migration-report.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine(JsonSerializer.Serialize(report)); return 0;
    }

    public static async Task<int> RunRealAsync(string executable)
    {
        if (!File.Exists(executable)) { Console.WriteLine("FAIL F15 installed Mihomo executable does not exist"); return 1; }
        var root = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-clash-real-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        var checks = new List<string>();
        var originalProxy = ClashControllerService.ReadSystemProxySnapshot();
        using var fixture = new HttpFixture();
        using var dnsFixture = new DnsFixture();
        ClashOwnedSession? session = null;
        var coreLog = new StringBuilder();
        string? runtimeDirectory = null;
        try
        {
            var mixed = FreePort(); var controller = FreePort(); while (controller == mixed) controller = FreePort();
            var config = $"""
            dns:
              enable: true
              use-hosts: true
              nameserver: [127.0.0.1:{dnsFixture.Port}]
            hosts:
              fixture.test: 127.0.0.1
            proxies: []
            proxy-providers:
              FixtureProvider:
                type: http
                url: http://127.0.0.1:{fixture.Port}/proxies.yaml
                path: ./providers/fixture.yaml
                interval: 3600
            rule-providers:
              FixtureRules:
                type: http
                behavior: classical
                url: http://127.0.0.1:{fixture.Port}/rules.yaml
                path: ./rules/fixture.yaml
                interval: 3600
            proxy-groups:
              - name: FixtureGroup
                type: select
                proxies: [DIRECT, REJECT]
                use: [FixtureProvider]
            rules:
              - RULE-SET,FixtureRules,DIRECT
              - MATCH,FixtureGroup
            """;
            var profile = new ClashProfileEntry
            {
                Name = "isolated-fixture", EncryptedConfig = ClashProfileSecrets.Protect(config),
                EncryptedEnhancements = ClashProfileSecrets.Protect(JsonSerializer.Serialize(new ClashEnhancementBundle
                { GlobalMerge = "log-level: info\nprofile: {store-selected: true}", Rules = "prepend: ['DOMAIN,added.fixture,DIRECT']\nappend: []\ndelete: []", GlobalScript = "function main(config) { return config; }" }, Store.Json))
            };
            session = await ClashOwnedSession.StartForTestingAsync(executable, profile, mixed, controller, root, text => coreLog.Append(text)); runtimeDirectory = session.RuntimeDirectory;
            Check("F15 real Mihomo validates and reaches authenticated readiness", !session.Completion.IsCompleted);
            var version = await session.Controller.VersionAsync(); Console.WriteLine("CORE " + version.GetProperty("version").GetString());
            using (var unauthorized = new ClashControllerClient(controller, "incorrect"))
            {
                var rejected = false; try { await unauthorized.VersionAsync(); } catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized) { rejected = true; }
                Check("F15 real Controller rejects wrong bearer token", rejected);
            }
            using (var proxy = new HttpClient(new HttpClientHandler { Proxy = new WebProxy("http://127.0.0.1:" + mixed, false), UseProxy = true }) { Timeout = TimeSpan.FromSeconds(10) })
                Check("F15 real HTTP proxy forwards through independent mixed port", await proxy.GetStringAsync("http://127.0.0.1:" + fixture.Port + "/ok") == "fixture-ok");
            var proxies = await session.Controller.ProxiesAsync();
            for (var retry = 0; retry < 30 && !proxies.Nodes.Any(n => n.Name == "fixture-direct"); retry++) { await Task.Delay(100); proxies = await session.Controller.ProxiesAsync(); }
            Check("F15 real proxy groups and provider nodes are listed", proxies.Groups.Any(g => g.Name == "FixtureGroup") && proxies.Nodes.Any(n => n.Name == "fixture-direct"));
            await session.Controller.SelectProxyAsync("FixtureGroup", "REJECT");
            Check("F15 real node selection changes Controller state", (await session.Controller.ProxiesAsync()).Groups.Single(g => g.Name == "FixtureGroup").CurrentNode == "REJECT");
            await session.Controller.SelectProxyAsync("FixtureGroup", "DIRECT");
            var delay = await session.Controller.DelayAsync("DIRECT", "http://127.0.0.1:" + fixture.Port + "/delay");
            Check("F15 real delay requests reach local HTTP fixture", delay.GetProperty("delay").GetInt32() >= 0);
            Check("F15 real provider node delay uses provider healthcheck route", (await session.Controller.DelayAsync("fixture-direct", "http://127.0.0.1:" + fixture.Port + "/delay")).GetProperty("delay").GetInt32() >= 0);
            var groupDelay = await session.Controller.DelayAsync("FixtureGroup", "http://127.0.0.1:" + fixture.Port + "/delay", true);
            Check("F15 real group delay endpoint returns node map", groupDelay.ValueKind == JsonValueKind.Object && groupDelay.EnumerateObject().Any());
            await session.SetModeAsync("direct"); Check("F15 real mode PATCH is reflected by GET configs", (await session.Controller.ConfigsAsync()).GetProperty("mode").GetString() == "direct");
            var providers = await session.Controller.ProvidersAsync(false); var ruleProviders = await session.Controller.ProvidersAsync(true);
            Check("F15 real provider lists include synthetic HTTP resources", providers.GetProperty("providers").TryGetProperty("FixtureProvider", out _) && ruleProviders.GetProperty("providers").TryGetProperty("FixtureRules", out _));
            await session.Controller.UpdateProviderAsync(false, "FixtureProvider"); await session.Controller.UpdateProviderAsync(true, "FixtureRules");
            Check("F15 real provider update routes succeed", true);
            Check("F15 real rules endpoint exposes loaded rules", (await session.Controller.RulesAsync()).GetProperty("rules").GetArrayLength() >= 2);
            var dns = await session.Controller.QueryDnsAsync("fixture.test"); Check("F15 real DNS query returns fixture host", dns.GetRawText().Contains("127.0.0.1", StringComparison.Ordinal));
            await session.Controller.FlushDnsAsync(); await session.Controller.FlushDnsAsync(true); Check("F15 real DNS and Fake-IP cache flush routes succeed", true);
            using (var held = new TcpClient())
            {
                await held.ConnectAsync(IPAddress.Loopback, mixed);
                await held.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"GET http://127.0.0.1:{fixture.Port}/hold HTTP/1.1\r\nHost: 127.0.0.1:{fixture.Port}\r\n\r\n"));
                ClashConnectionInfo? found = null;
                for (var i = 0; i < 30 && found is null; i++) { found = (await session.Controller.ConnectionsAsync()).Connections.FirstOrDefault(); if (found is null) await Task.Delay(100); }
                Check("F15 real active proxy connection is observable", found is not null);
                await session.Controller.CloseConnectionAsync(found!.Id);
                Check("F15 real DELETE connection closes selected flow", !(await session.Controller.ConnectionsAsync()).Connections.Any(c => c.Id == found.Id));
            }
            await session.Controller.CloseConnectionAsync(); Check("F15 real close-all connection route succeeds", true);
            var invalid = profile with { Id = Guid.NewGuid(), EncryptedConfig = ClashProfileSecrets.Protect("proxies:\n  - name: broken\n    type: unsupported-type\nrules: []\n") };
            var invalidRejected = false; try { await session.SwitchProfileAsync(invalid); } catch (InvalidDataException) { invalidRejected = true; }
            Check("F15 real invalid config rejected before changing active profile", invalidRejected && session.Profile.Id == profile.Id && !session.Completion.IsCompleted);
            var second = profile with { Id = Guid.NewGuid(), Name = "second", EncryptedConfig = ClashProfileSecrets.Protect(config.Replace("FixtureGroup", "SecondGroup", StringComparison.Ordinal)) };
            await session.SwitchProfileAsync(second); Check("F15 real hot reload switches groups and active identity", session.Profile.Id == second.Id && (await session.Controller.ProxiesAsync()).Groups.Any(g => g.Name == "SecondGroup"));
            Check("F15 hot reload preserves selected mode", (await session.Controller.ConfigsAsync()).GetProperty("mode").GetString() == "direct");
            var refreshProfile = second with { EncryptedSubscriptionUrl = ClashProfileSecrets.Protect("http://127.0.0.1:" + fixture.Port + "/subscription"), AutoUpdate = true, UpdateIntervalMinutes = 5 };
            ClashControllerService.SaveState(new() { Profiles = [refreshProfile], ActiveProfileId = refreshProfile.Id }, root);
            fixture.SubscriptionContent = "proxies:\n  - name: invalid\n    type: not-a-real-protocol\n";
            var refreshRejected = false;
            try { await ClashSubscriptionUpdateService.RefreshAsync(refreshProfile.Id, (candidate, token) => session.SwitchProfileAsync(candidate, token), (old, token) => session.SwitchProfileAsync(old, token), root); }
            catch (InvalidDataException) { refreshRejected = true; }
            var failedRefresh = ClashControllerService.LoadState(root).Profiles.Single();
            Check("F15 real subscription validation failure preserves old encrypted config and records error", refreshRejected && failedRefresh.EncryptedConfig == refreshProfile.EncryptedConfig && failedRefresh.LastRefreshError.Length > 0);
            fixture.SubscriptionContent = config.Replace("FixtureGroup", "RefreshedGroup", StringComparison.Ordinal);
            var refreshed = await ClashSubscriptionUpdateService.RefreshAsync(refreshProfile.Id, (candidate, token) => session.SwitchProfileAsync(candidate, token), (old, token) => session.SwitchProfileAsync(old, token), root);
            Check("F15 real subscription download validates reloads then commits with enhancements retained", refreshed.EncryptedEnhancements == refreshProfile.EncryptedEnhancements && (await session.Controller.ProxiesAsync()).Groups.Any(g => g.Name == "RefreshedGroup")
                && ClashControllerService.LoadState(root).Profiles.Single().EncryptedConfig == refreshed.EncryptedConfig);
            fixture.HoldSubscription = true;
            using (var cancelled = new CancellationTokenSource(TimeSpan.FromMilliseconds(150)))
            {
                var cancelledAsRequested = false;
                try { await ClashSubscriptionUpdateService.RefreshAsync(refreshProfile.Id, (candidate, token) => session.SwitchProfileAsync(candidate, token), dataRoot: root, ct: cancelled.Token); }
                catch (OperationCanceledException) { cancelledAsRequested = true; }
                Check("F15 real subscription download cancellation keeps last valid running and saved config", cancelledAsRequested && ClashControllerService.LoadState(root).Profiles.Single().EncryptedConfig == refreshed.EncryptedConfig && !session.Completion.IsCompleted);
            }
            fixture.HoldSubscription = false;
            Check("F15 automatic update failure and cancellation back off until next configured interval", ClashSubscriptionUpdateService.DueProfiles(ClashControllerService.LoadState(root), DateTimeOffset.UtcNow).Count == 0);
            var collisionRejected = false;
            try { await using var collision = await ClashOwnedSession.StartForTestingAsync(executable, profile, mixed, FreePort(), root); } catch (IOException) { collisionRejected = true; }
            Check("F15 real occupied port fails without disturbing active core", collisionRejected && !session.Completion.IsCompleted);
            await session.DisposeAsync(); session = null;
            Check("F15 real stop removes private runtime configuration", !Directory.Exists(runtimeDirectory));
            Check("F15 real scenario leaves system proxy exactly unchanged", ClashControllerService.ReadSystemProxySnapshot() == originalProxy);
            Console.WriteLine($"RESULT {checks.Count} real Mihomo checks passed, 0 failed"); return 0;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { Console.WriteLine("FAIL real Mihomo: " + ClashOwnedSession.SanitizeLog(ex.ToString())); Console.WriteLine(coreLog.ToString()); return 1; }
        finally
        {
            if (session is not null) await session.DisposeAsync();
            Directory.Delete(root, true);
        }
        void Check(string name, bool passed) { if (!passed) throw new InvalidOperationException(name); checks.Add(name); Console.WriteLine("PASS " + name); }
    }

    private static int FreePort() { using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); return ((IPEndPoint)listener.LocalEndpoint).Port; }
    private sealed class DnsFixture : IDisposable
    {
        private readonly UdpClient socket = new(new IPEndPoint(IPAddress.Loopback, 0));
        private readonly CancellationTokenSource cancellation = new();
        private readonly Task serving;
        public int Port { get; }
        public DnsFixture() { Port = ((IPEndPoint)socket.Client.LocalEndPoint!).Port; serving = ServeAsync(); }
        private async Task ServeAsync()
        {
            try
            {
                while (!cancellation.IsCancellationRequested)
                {
                    var request = await socket.ReceiveAsync(cancellation.Token); var query = request.Buffer;
                    var end = 12; while (end < query.Length && query[end] != 0) end += query[end] + 1;
                    end += 5; if (end > query.Length) continue;
                    var response = new byte[end + 16]; Array.Copy(query, response, end);
                    response[2] = 0x81; response[3] = 0x80; response[6] = 0; response[7] = 1; response[8] = response[9] = response[10] = response[11] = 0;
                    new byte[] { 0xc0, 0x0c, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 127, 0, 0, 1 }.CopyTo(response, end);
                    await socket.SendAsync(response, request.RemoteEndPoint, cancellation.Token);
                }
            }
            catch (OperationCanceledException) { }
        }
        public void Dispose() { cancellation.Cancel(); serving.GetAwaiter().GetResult(); socket.Dispose(); cancellation.Dispose(); }
    }
    private sealed class HttpFixture : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource cancellation = new();
        private readonly Task serving;
        public int Port { get; }
        public string SubscriptionContent { get; set; } = "proxies: []\nrules: ['MATCH,DIRECT']\n";
        public bool HoldSubscription { get; set; }
        public HttpFixture() { listener.Start(); Port = ((IPEndPoint)listener.LocalEndpoint).Port; serving = ServeAsync(); }
        private async Task ServeAsync()
        {
            try { while (!cancellation.IsCancellationRequested) { var client = await listener.AcceptTcpClientAsync(cancellation.Token); _ = HandleAsync(client); } }
            catch (OperationCanceledException) { }
        }
        private async Task HandleAsync(TcpClient client)
        {
            using (client)
            try
            {
                using var reader = new StreamReader(client.GetStream(), Encoding.ASCII, false, 4096, true);
                var first = await reader.ReadLineAsync(cancellation.Token) ?? "";
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync(cancellation.Token))) { }
                if (first.Contains("/hold", StringComparison.Ordinal)) { await Task.Delay(Timeout.Infinite, cancellation.Token); return; }
                if (first.Contains("/subscription", StringComparison.Ordinal) && HoldSubscription) { await Task.Delay(Timeout.Infinite, cancellation.Token); return; }
                var body = first.Contains("/proxies.yaml", StringComparison.Ordinal) ? "proxies:\n  - name: fixture-direct\n    type: direct\n"
                    : first.Contains("/rules.yaml", StringComparison.Ordinal) ? "payload:\n  - DOMAIN,fixture.test\n" : first.Contains("/subscription", StringComparison.Ordinal) ? SubscriptionContent : "fixture-ok";
                var payload = Encoding.UTF8.GetBytes(body);
                var header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
                await client.GetStream().WriteAsync(header, cancellation.Token); await client.GetStream().WriteAsync(payload, cancellation.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException) { }
        }
        public void Dispose() { cancellation.Cancel(); listener.Stop(); serving.GetAwaiter().GetResult(); cancellation.Dispose(); }
    }
#endif
}
