using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Security.AccessControl;
using System.Security.Principal;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class WorkbenchCompletionChecks
{
    private static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static void Reject(Action action)
    {
        try { action(); } catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException or JsonException) { return; }
        throw new Exception("Expected rejected invalid operation");
    }

    public static void Run(Action<string, Action> test, string temp)
    {
        test("WC01 learning empty deck persists, corruption/future schema never overwritten, stale saves refused", () =>
        {
            var path = Path.Combine(temp, "learning-completion", "deck.json");
            var fresh = LearningDeckStore.LoadOrCreateDefault(path);
            Require(!File.Exists(path), "Navigation must not initialize a disk file");
            fresh.Flashcards.Clear(); fresh.Tracks.Clear(); LearningDeckStore.Save(fresh, path);
            Require(LearningDeckStore.LoadOrCreateDefault(path).Flashcards.Count == 0, "Deleted sample cards resurrected");
            var first = LearningDeckStore.LoadOrCreateDefault(path); var stale = first.Copy();
            first.TotalReviews = 1; LearningDeckStore.Save(first, path);
            Reject(() => LearningDeckStore.Save(stale, path));
            foreach (var invalid in new[] { "{broken", "{\"SchemaVersion\":2}", "{\"SchemaVersion\":1,\"Flashcards\":null}" })
            {
                File.WriteAllText(path, invalid);
                Reject(() => LearningDeckStore.LoadOrCreateDefault(path)); Reject(() => LearningDeckStore.Save(first, path));
                Require(File.ReadAllText(path) == invalid, "Corrupted file was replaced");
            }
            Require(LearningDeckStore.DefaultStorePath() == Path.Combine(Store.Root, "learning-deck.json"), "Learning bypassed Store.Root");
        });
        test("WC02 learning import/export preserves review schedule, notes, chapters and empty state", () =>
        {
            var state = LearningDeckStore.CreateDefaultState();
            state.Flashcards[0] = LearningCenterManager.ScheduleNextReview(state.Flashcards[0], LearningReviewGrade.Easy, DateTimeOffset.Parse("2026-12-04T12:00:00Z"));
            state.TotalReviews = 19; state.Tracks[0].Chapters[0].Notes = "保留笔记\n第二行";
            var export = Path.Combine(temp, "learning-completion", "export.json"); LearningDeckStore.Export(state, export);
            var imported = LearningDeckStore.Import(export);
            Require(imported.TotalReviews == 19 && imported.Flashcards[0].NextReviewUtc == state.Flashcards[0].NextReviewUtc
                && imported.Tracks[0].Chapters[0].Notes == state.Tracks[0].Chapters[0].Notes, "Import lost review evidence");
            imported.Flashcards.Add(imported.Flashcards[0].Copy()); Reject(() => LearningDeckStore.Export(imported, export));
        });
        test("WC03 proxy restore matches full tuple, preserves absent values, port changes and external edits", () =>
        {
            var original = new SystemProxySnapshot(1, "127.0.0.1:7890", null, "https://example.invalid/proxy.pac", null);
            var applied = new SystemProxySnapshot(1, "127.0.0.1:7890", "localhost", null, 0);
            var lease = new ClashProxyLeaseRecord { Original = original, Applied = applied };
            var current = applied;
            Require(ClashProxyLease.Restore(lease, () => current, value => current = value) && current == original, "Same endpoint's original settings must survive");
            lease.RestoringFrom = null;
            foreach (var changed in new[] { applied with { Bypass = "external" }, applied with { Server = "127.0.0.1:8888" }, applied with { Enabled = 0 }, applied with { PacUrl = "external.pac" } })
            {
                current = changed;
                Require(!ClashProxyLease.Restore(lease, () => current, _ => throw new Exception("External values overwritten")), "External tuple acquired as own");
            }
            lease.Applying = true; lease.RestoringFrom = null;
            current = original with { Enabled = 1, Server = applied.Server, Bypass = applied.Bypass };
            Require(ClashProxyLease.Restore(lease, () => current, value => current = value) && current == original, "Partial apply was not restored");
            lease.Released = true; Require(!ClashProxyLease.Restore(lease, () => applied, _ => throw new Exception("Released lease restored")), "Released restore");
        });
        test("WC04 Controller request carries secret only in Authorization and rejects external endpoints", () =>
        {
            using var request = ClashControllerService.CreateControllerRequest(HttpMethod.Get, 9090, "http://127.0.0.1:9090/proxies", "private-secret");
            Require(request.Headers.Authorization?.ToString() == "Bearer private-secret" && !request.RequestUri!.AbsoluteUri.Contains("private-secret"), "Controller secret absent or leaked into URL");
            Reject(() => ClashControllerService.CreateControllerRequest(HttpMethod.Get, 9090, "https://outside.invalid/proxies", "secret"));
            Reject(() => ClashControllerService.CreateControllerRequest(HttpMethod.Get, 9090, "http://127.0.0.1:9091/proxies", "secret"));
        });
        test("WC05 flashing config saves per project and rejects incompatible tools and Tcl command injection", () =>
        {
            var profile = new EmbeddedFlashProfile { Name = "Test board", ChipModel = "STM32F407VET6", FirmwarePath = Path.Combine(temp, "app.bin") };
            var project = Directory.CreateDirectory(Path.Combine(temp, "embedded-project")).FullName;
            var settings = new EmbeddedProjectSettings { ProjectDirectory = project, ToolPath = Path.Combine(temp, "STM32_Programmer_CLI.exe"), SerialPort = "COM7", Profile = profile };
            EmbeddedProjectStore.Save(settings, temp);
            var loaded = EmbeddedProjectStore.Load(project, temp)!;
            Require(loaded.Profile.ChipModel == profile.ChipModel && loaded.SerialPort == "COM7", "Project profile lost fields");
            Require(EmbeddedProjectStore.Load(Path.Combine(temp, "other-project"), temp) is null, "Project profiles mixed");
            Reject(() => EmbeddedProbeAndFlasher.BuildFlashCommand(profile, "esptool.exe", "COM7"));
            profile.Interface = EmbeddedInterface.Uart; Reject(() => EmbeddedProbeAndFlasher.BuildFlashCommand(profile, "openocd.exe", "COM7"));
            profile.Interface = EmbeddedInterface.Swd; profile.FirmwarePath = Path.Combine(temp, "[exec evil].bin"); Reject(() => EmbeddedProbeAndFlasher.BuildFlashCommand(profile, "openocd.exe"));
        });
        test("WC06 managed tool drains output, bounds memory, stops parent and child before completion", () => CheckProcesses(temp).GetAwaiter().GetResult());
        test("WC07 learning model transport sends conversation and never treats rejected requests as answers", () => CheckModel().GetAwaiter().GetResult());
        test("WC08 native KiCad library pins follow multiple wires and rotation; netlist export roundtrips", () =>
        {
            var summary = SchematicParser.ParseContent(NativeSchematic, ".kicad_sch");
            Require(summary.ConnectivityReliable && summary.PinConnections.Count == 2, summary.ConnectivityNote);
            Require(summary.PinConnections.All(p => p.NetName == "SIG") && summary.PinConnections.Any(p => p.ComponentRef == "U2" && p.PinNumber == "1"), "Rotated library pin was disconnected");
            var roundTrip = SchematicParser.ParseContent(summary.ToKiCadNetlist(), ".net");
            Require(roundTrip.ConnectivityReliable && roundTrip.PinConnections.Count == 2, "Export lost pin connections");
            var unsupported = SchematicParser.ParseContent(NativeSchematic.Replace("(wire (pts (xy 10 10)", "(sheet (at 0 0)) (wire (pts (xy 10 10)", StringComparison.Ordinal), ".kicad_sch");
            Require(!unsupported.ConnectivityReliable, "Hierarchical sheet silently ignored"); Reject(unsupported.RequireReliableConnectivity);
            var inventory = SchematicParser.ParseContent("Reference,Value\nR1,10k", ".csv"); Reject(inventory.RequireReliableConnectivity);
        });
        test("WC09 native KiCad nearby labels and unmarked crossings never invent connections", () =>
        {
            var nearby = SchematicParser.ParseContent(NativeSchematic.Replace("(label \"SIG\" (at 15 10 0))", "(label \"SIG\" (at 15 10.1 0))", StringComparison.Ordinal), ".kicad_sch");
            Require(nearby.PinConnections.All(p => p.NetName != "SIG"), "A nearby label was snapped to a wire");
            var crossing = SchematicParser.ParseContent(NativeSchematic.Replace("(wire (pts (xy 15 10) (xy 20 10)))", "(wire (pts (xy 17 8) (xy 17 12)))", StringComparison.Ordinal), ".kicad_sch");
            Require(!crossing.PinConnections.Any(p => p.ComponentRef == "U2" && p.NetName == "SIG"), "A crossing was treated as a junction");
        });
        test("WC10 launcher process crash closes owned tool Job", () => CheckOwnerCrash(temp).GetAwaiter().GetResult());
        test("WC11 proxy secrets are DPAPI encrypted and legacy plaintext migration clears managed copies and backup", () =>
        {
            var root = Directory.CreateDirectory(Path.Combine(temp, "proxy-secrets-" + Guid.NewGuid().ToString("N"))).FullName;
            const string secret = "password: VeryPrivateNodeSecret123456";
            var source = Path.Combine(root, "user-source.yaml"); File.WriteAllText(source, "proxies:\n - {name: node, type: ss, server: example.invalid, port: 443, " + secret + "}\n");
            var imported = ClashControllerService.ImportLocalProfile("private", source, root);
            var statePath = Path.Combine(root, "clash-state.json");
            Require(imported.LocalConfigPath.Length == 0 && imported.SubscriptionUrl.Length == 0 && imported.EncryptedConfig.Length > 0, "New profile retained plaintext path");
            Require(ClashProfileSecrets.Unprotect(imported.EncryptedConfig).Contains(secret) && !File.ReadAllText(statePath).Contains(secret), "Encrypted profile failed roundtrip or leaked plaintext");
            var legacy = new ClashProfileEntry { Name = "legacy", SubscriptionUrl = "https://example.invalid/sub?token=LegacyPrivateSubscription123" };
            legacy.LocalConfigPath = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "clash-profiles")).FullName, legacy.Id.ToString("N") + ".yaml");
            File.WriteAllText(legacy.LocalConfigPath, "proxies: []\n# " + secret);
            var legacyPath = legacy.LocalConfigPath;
            Store.Save(statePath, new ClashStoreState { Profiles = [legacy], ActiveProfileId = legacy.Id });
            Reject(() => ClashControllerService.SaveState(ClashControllerService.LoadState(root), root));
            var migrated = ClashControllerService.MigrateLegacyProfiles(root);
            Require(!File.Exists(legacyPath) && File.Exists(source), "Migration removed an external user source or retained managed plaintext");
            Require(ClashProfileSecrets.Unprotect(migrated.Profiles[0].EncryptedSubscriptionUrl).Contains("LegacyPrivateSubscription123"), "Subscription URL was lost");
            foreach (var file in new[] { statePath, statePath + ".bak" })
                Require(!File.ReadAllText(file).Contains("LegacyPrivateSubscription123") && !File.ReadAllText(file).Contains(secret), "Plaintext persisted in state or backup");
        });
        test("WC12 capsule accepts selected redacted log and preserves reviewer handoff data", () =>
        {
            var log = Path.Combine(temp, "capsule-selected.log"); File.WriteAllText(log, "HardFault at PC=0x08001234\nAuthorization: Bearer sk-private-example-123456789");
            var text = ContextCapsuleService.ReadLogFile(log);
            var capsule = ContextCapsuleService.BuildCapsule(new ContextCapsuleRequest(temp, IncludeGitSummary: false, SerialOrBuildLog: text));
            Require(capsule.IncludedSections.Contains("SerialOrBuildLog") && capsule.Markdown.Contains("HardFault") && !capsule.Markdown.Contains("sk-private-example-123456789"), "Selected log missing or not redacted");
            var handoff = ContextCapsuleService.BuildReviewerHandoffPrompt(new("builder", "reviewer", temp, "feature/test", "implemented", "one file", text));
            Require(handoff.Contains("reviewer") && handoff.Contains("feature/test") && handoff.Contains("HardFault"), "Relay lost selected work or evidence");
        });
#if INTEGRATION_TESTS
        test("WC13 runtime config inherits current-user-only ACL and is deleted after owner crash", () => CheckRuntimeCrash(temp).GetAwaiter().GetResult());
#endif
    }

    public static async Task<int> RunOwnedToolFixtureAsync(string marker)
    {
        if (!Path.IsPathFullyQualified(marker) || !marker.Contains("AgentLauncher-tests-", StringComparison.OrdinalIgnoreCase)) return 4;
#if INTEGRATION_TESTS
        if (marker.EndsWith(".profile", StringComparison.Ordinal))
        {
            using var profile = ClashRuntimeProfile.CreateForTesting(new ClashProfileEntry { EncryptedConfig = ClashProfileSecrets.Protect("proxies: []\n# fake-only") }, Path.GetDirectoryName(marker)!);
            await File.WriteAllTextAsync(marker + ".tmp", profile.DirectoryPath);
            File.Move(marker + ".tmp", marker); // Publish readiness only after the writer has closed its handle.
            await Task.Delay(TimeSpan.FromSeconds(30)); return 0;
        }
#endif
        var start = new ProcessStartInfo(Environment.ProcessPath!); start.ArgumentList.Add("--hold"); start.ArgumentList.Add("30000");
        await using var tool = new ManagedToolProcess(start);
        await File.WriteAllTextAsync(marker + ".tmp", tool.Process.Id.ToString());
        File.Move(marker + ".tmp", marker);
        return await tool.Completion;
    }

#if INTEGRATION_TESTS
    private static async Task CheckRuntimeCrash(string temp)
    {
        var root = Directory.CreateDirectory(Path.Combine(temp, "profile-crash-" + Guid.NewGuid().ToString("N"))).FullName;
        using (var runtime = ClashRuntimeProfile.CreateForTesting(new ClashProfileEntry { EncryptedConfig = ClashProfileSecrets.Protect("proxies: []") }, root))
        {
            var rules = new DirectoryInfo(runtime.DirectoryPath).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
            var user = WindowsIdentity.GetCurrent().User!;
            Require(rules.All(rule => rule.IdentityReference.Equals(user)) && rules.Any(rule => rule.AccessControlType == AccessControlType.Allow), "Runtime configuration ACL grants another identity access");
            Require(File.Exists(runtime.ConfigPath), "Runtime config not materialized");
        }
        Require(Directory.GetDirectories(Path.Combine(root, "clash-runtime")).Length == 0, "Normal runtime cleanup failed");
        var marker = Path.Combine(root, "owner.profile");
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("--workbench-owned-tool-fixture"); start.ArgumentList.Add(marker);
        using var owner = Process.Start(start) ?? throw new IOException("Fake runtime owner did not start");
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15)); string directory = "";
            while (directory.Length == 0) { if (owner.HasExited) throw new IOException("Fake runtime owner exited early"); if (File.Exists(marker)) directory = await File.ReadAllTextAsync(marker, deadline.Token); if (directory.Length == 0) await Task.Delay(20, deadline.Token); }
            var watch = ClashRuntimeProfile.WatchOwnerForTestingAsync(Path.GetFileName(directory), root);
            owner.Kill(); await owner.WaitForExitAsync(deadline.Token); await watch.WaitAsync(deadline.Token);
            Require(!Directory.Exists(directory), "Plain runtime config survived owner crash");
        }
        finally { if (!owner.HasExited) owner.Kill(entireProcessTree: true); }
    }
#endif

    private static async Task CheckOwnerCrash(string temp)
    {
        var marker = Path.Combine(temp, "crash-owned-tool-" + Guid.NewGuid().ToString("N") + ".pid");
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("--workbench-owned-tool-fixture"); start.ArgumentList.Add(marker);
        using var owner = Process.Start(start) ?? throw new IOException("Fake tool owner did not start");
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (!File.Exists(marker)) { if (owner.HasExited) throw new Exception("Owned tool fixture exited before ready"); await Task.Delay(20, deadline.Token); }
            using var child = Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(marker, deadline.Token)));
            owner.Kill(); await owner.WaitForExitAsync(deadline.Token); await child.WaitForExitAsync(deadline.Token);
            Require(child.HasExited, "Tool survived owner crash");
        }
        finally { if (!owner.HasExited) owner.Kill(entireProcessTree: true); }
    }

    private static async Task CheckProcesses(string temp)
    {
        var spam = new ProcessStartInfo(Environment.ProcessPath!); spam.ArgumentList.Add("--spam");
        var chars = 0;
        await using (var tool = new ManagedToolProcess(spam, text => chars += text.Length))
        {
            Require(await tool.Completion.WaitAsync(TimeSpan.FromSeconds(20)) == 0, "Fake output tool failed");
            Require(chars > 100000 && tool.Output.Length <= ManagedToolProcess.MaxLogCharacters, "Streams not drained or logs unbounded");
        }
        var marker = Path.Combine(temp, "managed-child.pid");
        var childStart = new ProcessStartInfo(Environment.ProcessPath!);
        foreach (var arg in new[] { "--spawn-child", "30000", "30000", marker }) childStart.ArgumentList.Add(arg);
        await using var parent = new ManagedToolProcess(childStart);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!File.Exists(marker)) await Task.Delay(20, deadline.Token);
        var pid = int.Parse(await File.ReadAllTextAsync(marker, deadline.Token));
        using var child = Process.GetProcessById(pid);
        await parent.StopAsync();
        await child.WaitForExitAsync(deadline.Token);
        Require(parent.Process.HasExited && child.HasExited, "Cancel returned while tool still running");
    }

    private sealed class FakeModelHandler : HttpMessageHandler
    {
        public bool Fail { get; set; }
        public string Body { get; private set; } = "";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Require(request.Headers.Authorization?.Parameter == "test-only" && request.RequestUri!.AbsolutePath == "/v1/chat/completions", "Wrong model authorization or endpoint");
            return new HttpResponseMessage(Fail ? HttpStatusCode.Unauthorized : HttpStatusCode.OK)
            { Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"Explain the next step\"}}]}", Encoding.UTF8, "application/json") };
        }
    }

    private static async Task CheckModel()
    {
        var handler = new FakeModelHandler(); using var client = new HttpClient(handler);
        var answer = await LearningModelClient.SendAsync(client, "http://127.0.0.1:8317/v1", "test-only", "fake-model", [new("user", "question"), new("assistant", "prior answer"), new("user", "follow up")]);
        Require(answer == "Explain the next step" && handler.Body.Contains("prior answer"), "Conversation context lost");
        handler.Fail = true;
        try { await LearningModelClient.SendAsync(client, "http://127.0.0.1:8317/v1", "test-only", "fake-model", [new("user", "question")]); }
        catch (HttpRequestException ex) { Require(!ex.Message.Contains("test-only"), "Secret in error"); return; }
        throw new Exception("Unauthorized response accepted");
    }

    private const string NativeSchematic = """
        (kicad_sch (version 20231120)
          (lib_symbols (symbol "Test:Pin" (symbol "Pin_1_1"
            (pin passive line (at 2 0 0) (length 2.54) (name "IO") (number "1")))))
          (symbol (lib_id "Test:Pin") (at 8 10 0) (unit 1) (property "Reference" "U1") (property "Value" "Pin"))
          (symbol (lib_id "Test:Pin") (at 20 12 90) (unit 1) (property "Reference" "U2") (property "Value" "Pin"))
          (wire (pts (xy 10 10) (xy 15 10)))
          (wire (pts (xy 15 10) (xy 20 10)))
          (label "SIG" (at 15 10 0)))
        """;
}
