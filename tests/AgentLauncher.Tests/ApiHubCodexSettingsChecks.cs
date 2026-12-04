using System.Text;
using System.Text.Json.Nodes;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class ApiHubCodexSettingsChecks
{
    private const string FixtureModel = "fixture-codex-model";

    public static void Run(Action<string, Action> test)
    {
        test("P1 Codex settings preview is zero-write and names only its isolated profile", () => InTemp((root, home) =>
        {
            var settings = new ApiHubCodexSettings(root, home);
            var candidate = Candidate();
            using var preview = settings.Preview("work", candidate);

            Equal(Path.Combine(home, "work.config.toml"), preview.ProfilePath);
            Assert(preview.Summary.Contains("work.config.toml", StringComparison.Ordinal), "preview summary omitted target filename");
            Assert(!Directory.Exists(root), "preview created managed evidence directory");
            Assert(!Directory.Exists(home), "preview created Codex home");
            Assert(candidate.SequenceEqual(Candidate()), "preview mutated candidate bytes");
        }));

        test("P1 Codex settings apply creates one new profile and stores hash evidence outside Codex home", () => InTemp((root, home) =>
        {
            Directory.CreateDirectory(home);
            File.WriteAllText(Path.Combine(home, "config.toml"), "keep-config");
            File.WriteAllText(Path.Combine(home, "auth.json"), "keep-auth");
            File.WriteAllText(Path.Combine(home, "sessions.db"), "keep-sessions");
            var settings = new ApiHubCodexSettings(root, home);
            using var preview = settings.Preview("work", Candidate());
            settings.Apply(preview);

            var target = Path.Combine(home, "work.config.toml");
            Assert(File.ReadAllBytes(target).SequenceEqual(Candidate()), "applied profile differs from candidate");
            Equal("keep-config", File.ReadAllText(Path.Combine(home, "config.toml")));
            Equal("keep-auth", File.ReadAllText(Path.Combine(home, "auth.json")));
            Equal("keep-sessions", File.ReadAllText(Path.Combine(home, "sessions.db")));
            var evidence = Directory.GetFiles(root, "*.json", SearchOption.TopDirectoryOnly);
            Equal(1, evidence.Length);
            var record = File.ReadAllText(evidence[0]);
            Assert(record.Contains("ProtectedPayload", StringComparison.Ordinal), "managed evidence did not protect its transaction record");
            Assert(!record.Contains(FixtureModel, StringComparison.Ordinal) && !record.Contains("CODEX_FIXTURE_KEY", StringComparison.Ordinal), "managed evidence exposed profile content");
            Assert(!Directory.GetFiles(home).Any(path => Path.GetFileName(path).Contains("agent-launcher", StringComparison.OrdinalIgnoreCase)), "temporary/evidence file leaked into Codex home");
        }));

        test("P1 Codex settings maintain independent evidence for multiple profiles in one home", () => InTemp((root, home) =>
        {
            var settings = new ApiHubCodexSettings(root, home);
            using var first = settings.Preview("first", Candidate());
            settings.Apply(first);
            using var second = settings.Preview("second", Candidate());
            settings.Apply(second);

            Equal("Applied", settings.Inspect("first").State);
            Equal("Applied", settings.Inspect("second").State);
            settings.Restore("first");
            Equal("Restored", settings.Inspect("first").State);
            Equal("Applied", settings.Inspect("second").State);
            Assert(File.Exists(Path.Combine(home, "second.config.toml")), "restoring first profile changed the second profile");
        }));

        test("P1 Codex settings refuses an existing profile without changing it", () => InTemp((root, home) =>
        {
            Directory.CreateDirectory(home);
            var target = Path.Combine(home, "work.config.toml");
            var original = Encoding.UTF8.GetBytes("unknown = \"preserve\"\n");
            File.WriteAllBytes(target, original);
            var settings = new ApiHubCodexSettings(root, home);

            Reject(() => settings.Preview("work", Candidate()));
            Assert(File.ReadAllBytes(target).SequenceEqual(original), "existing profile was changed");
            Assert(!Directory.Exists(root), "conflict created evidence");
        }));

        test("P1 Codex settings inspect blocks restore after external edit", () => InTemp((root, home) =>
        {
            var settings = new ApiHubCodexSettings(root, home);
            using var preview = settings.Preview("work", Candidate());
            settings.Apply(preview);
            var target = Path.Combine(home, "work.config.toml");
            File.WriteAllText(target, "external edit\n");

            var status = settings.Inspect("work");
            Assert(!status.CanRestore, "externally edited profile was marked restorable");
            Equal("Blocked", status.State);
            Reject(() => settings.Restore("work"));
            Equal("external edit\n", File.ReadAllText(target));
        }));

        test("P1 Codex settings restore removes only a byte-identical managed candidate", () => InTemp((root, home) =>
        {
            Directory.CreateDirectory(home);
            var unrelated = Path.Combine(home, "config.toml");
            File.WriteAllText(unrelated, "keep");
            var settings = new ApiHubCodexSettings(root, home);
            using var preview = settings.Preview("work", Candidate());
            settings.Apply(preview);

            var status = settings.Inspect("work");
            Equal("Applied", status.State);
            Assert(status.CanRestore, "unchanged managed profile was not restorable");
            settings.Restore("work");
            Assert(!File.Exists(Path.Combine(home, "work.config.toml")), "restore left the managed profile");
            Equal("keep", File.ReadAllText(unrelated));
            Equal("Restored", settings.Inspect("work").State);
        }));

        test("P1 Codex settings preview token becomes stale after another profile apply", () => InTemp((root, home) =>
        {
            var settings = new ApiHubCodexSettings(root, home);
            using var first = settings.Preview("work", Candidate());
            using var second = settings.Preview("work", Candidate());
            settings.Apply(first);
            Assert(File.Exists(Path.Combine(home, "work.config.toml")), "first application did not publish the managed profile");

            Reject(() => settings.Apply(second));
            Assert(File.Exists(Path.Combine(home, "work.config.toml")), "stale preview removed the managed profile");
        }));

        test("P1 Codex settings rejects unsafe names and overlapping evidence roots", () => InTemp((root, home) =>
        {
            var settings = new ApiHubCodexSettings(root, home);
            Reject(() => settings.Preview("../escape", Candidate()));
            Reject(() => new ApiHubCodexSettings(Path.Combine(home, "managed"), home));
            Assert(!Directory.Exists(home), "validation created Codex home");
        }));

        test("P1 Codex restore preserves a foreign replacement containing identical bytes", () => InTemp((root, home) =>
        {
            var settings = Apply(root, home);
            var target = Path.Combine(home, "work.config.toml");
            File.Move(target, Path.Combine(home, "original-owned-file"));
            File.WriteAllBytes(target, Candidate());

            Equal("Blocked", settings.Inspect("work").State);
            Reject(() => settings.Restore("work"));
            Assert(File.ReadAllBytes(target).SequenceEqual(Candidate()), "restore removed or changed a foreign same-bytes replacement");
        }));

        test("P1 Codex settings accepts trailing separators on explicit roots", () => InTemp((root, home) =>
        {
            var settings = Apply(root + Path.DirectorySeparatorChar, home + Path.DirectorySeparatorChar);
            Equal("Applied", settings.Inspect("work").State);
            settings.Restore("work");
            Assert(!File.Exists(Path.Combine(home, "work.config.toml")), "normalized target was not restored");
        }));

        test("P1 Codex restore refuses a file held by another reader without delete sharing", () => InTemp((root, home) =>
        {
            var settings = Apply(root, home);
            var target = Path.Combine(home, "work.config.toml");
            using (var held = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))
                Reject(() => settings.Restore("work"));
            Assert(File.ReadAllBytes(target).SequenceEqual(Candidate()), "failed restore changed a locked target");
            settings.Restore("work");
        }));

        foreach (var field in new[] { "ProfileName", "TargetPath", "State", "CandidateHash", "TempPath", "FileIdentity", "RestorePath" })
        {
            test("P1 Codex journal null field is controlled and preserves target: " + field, () => InTemp((root, home) =>
            {
                var settings = Apply(root, home);
                EditPayload(root, payload => payload[field] = null);
                Equal("Blocked", settings.Inspect("work").State);
                Reject(() => settings.Restore("work"));
                Assert(File.ReadAllBytes(Path.Combine(home, "work.config.toml")).SequenceEqual(Candidate()), "corrupt journal changed target");
            }));
        }

#if INTEGRATION_TESTS
        test("P1 Codex interrupted staged publish is recoverable only by staged file identity", () => InTemp((root, home) =>
        {
            var settings = new ApiHubCodexSettings(root, home) { FaultInjector = phase => { if (phase == "Prepared") throw new IOException("fixture interruption"); } };
            using var preview = settings.Preview("work", Candidate());
            Reject(() => settings.Apply(preview));
            settings.FaultInjector = null;

            Equal("Prepared", settings.Inspect("work").State);
            settings.Restore("work");
            Assert(!Directory.EnumerateFiles(home).Any(), "recovery left the staged transaction file");
            Equal("Restored", settings.Inspect("work").State);
        }));

        test("P1 Codex interrupted restore intent retries deletion through verified file handle", () => InTemp((root, home) =>
        {
            var settings = Apply(root, home);
            var injected = false;
            settings.FaultInjector = phase =>
            {
                if (!injected && phase == "RestoreIntentWritten") { injected = true; throw new IOException("fixture interruption"); }
            };
            Reject(() => settings.Restore("work"));
            settings.FaultInjector = null;

            Equal("Restoring", settings.Inspect("work").State);
            settings.Restore("work");
            Assert(!File.Exists(Path.Combine(home, "work.config.toml")), "restore retry did not delete the verified handle");
            Equal("Restored", settings.Inspect("work").State);
        }));

        test("P1 Codex interrupted after deletion completes journal without touching a replacement", () => InTemp((root, home) =>
        {
            var settings = Apply(root, home);
            settings.FaultInjector = phase => { if (phase == "RestoreDeleted") throw new IOException("fixture interruption"); };
            Reject(() => settings.Restore("work"));
            settings.FaultInjector = null;
            Equal("Restoring", settings.Inspect("work").State);

            File.WriteAllText(Path.Combine(home, "work.config.toml"), "external replacement");
            Equal("Blocked", settings.Inspect("work").State);
            Reject(() => settings.Restore("work"));
            Equal("external replacement", File.ReadAllText(Path.Combine(home, "work.config.toml")));
        }));

        test("P1 Codex restore handle blocks replacement after identity and hash validation", () => InTemp((root, home) =>
        {
            var settings = Apply(root, home);
            var target = Path.Combine(home, "work.config.toml");
            var moveBlocked = false;
            var writeBlocked = false;
            settings.FaultInjector = phase =>
            {
                if (phase != "RestoreValidated") return;
                try { File.Move(target, Path.Combine(home, "held-original")); }
                catch (IOException) { moveBlocked = true; }
                try { File.WriteAllBytes(target, Candidate()); }
                catch (IOException) { writeBlocked = true; }
                if (!moveBlocked || !writeBlocked) throw new InvalidOperationException("verified handle did not block replacement");
                throw new InvalidOperationException("fixture interruption after replacement attempts");
            };
            Reject(() => settings.Restore("work"));
            settings.FaultInjector = null;
            Assert(moveBlocked && writeBlocked, "replacement attempts were not both blocked");
            Assert(File.Exists(target), "verified file disappeared during attempted replacement");
            Assert(File.ReadAllBytes(target).SequenceEqual(Candidate()), "verified file changed during attempted replacement");
        }));
#endif

        foreach (var invalid in new[] { "null", "{}", "{broken", "{\"SchemaVersion\":999}", "{\"SchemaVersion\":2,\"TargetPath\":null,\"ProtectedPayload\":null}" })
        {
            test("P1 Codex malformed or future journal fails closed: " + invalid, () => InTemp((root, home) =>
            {
                var settings = Apply(root, home);
                File.WriteAllText(Directory.GetFiles(root, "*.json").Single(), invalid);
                Equal("Blocked", settings.Inspect("work").State);
                Reject(() => settings.Restore("work"));
                Assert(File.ReadAllBytes(Path.Combine(home, "work.config.toml")).SequenceEqual(Candidate()), "invalid envelope changed target");
            }));
        }
    }

    private static ApiHubCodexSettings Apply(string root, string home)
    {
        var settings = new ApiHubCodexSettings(root, home);
        using var preview = settings.Preview("work", Candidate());
        settings.Apply(preview);
        Assert(File.Exists(Path.Combine(home, "work.config.toml")), "apply did not publish a profile at the canonical path; entries: " + string.Join(" | ", Directory.Exists(home) ? Directory.GetFileSystemEntries(home).Select(Path.GetFileName) : []));
        return settings;
    }

    private static void EditPayload(string root, Action<JsonObject> edit)
    {
        var path = Directory.GetFiles(root, "*.json").Single();
        var envelope = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var protector = new ApiHubStore(root);
        var payload = JsonNode.Parse(protector.Unprotect(envelope["ProtectedPayload"]!.GetValue<string>()))!.AsObject();
        edit(payload);
        envelope["ProtectedPayload"] = protector.Protect(payload.ToJsonString());
        File.WriteAllText(path, envelope.ToJsonString());
    }

    private static byte[] Candidate() => ApiHubCodexProfile.CreateCandidate("work", "https://gateway.example.invalid/v1", FixtureModel, "CODEX_FIXTURE_KEY");

    private static void InTemp(Action<string, string> action)
    {
        var root = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-codex-settings-" + Guid.NewGuid().ToString("N"));
        var home = root + "-codex-home";
        try { action(root, home); }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
            if (Directory.Exists(home)) Directory.Delete(home, true);
        }
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("unsafe Codex settings operation was accepted");
    }

    private static void Equal<T>(T expected, T actual) => Assert(EqualityComparer<T>.Default.Equals(expected, actual), $"unexpected value: expected {expected}, got {actual}");
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
