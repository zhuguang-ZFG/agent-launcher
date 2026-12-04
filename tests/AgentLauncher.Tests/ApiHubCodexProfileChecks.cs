using System.Text;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class ApiHubCodexProfileChecks
{
    private const string FixtureModel = "fixture-model-Responses";

    public static void Run(Action<string, Action> test)
    {
        test("P1 Codex named profile emits an independent Responses provider candidate", () =>
        {
            var candidate = ApiHubCodexProfile.CreateCandidate("work_api", "https://gateway.example.invalid/v1/", FixtureModel, "CODEX_FIXTURE_KEY");
            var toml = new UTF8Encoding(false, true).GetString(candidate);
            Equal("work_api.config.toml", ApiHubCodexProfile.GetFileName("work_api"));
            Contains("model = \"fixture-model-Responses\"", toml);
            Contains("model_provider = \"agent_launcher\"", toml);
            Contains("[model_providers.agent_launcher]", toml);
            Contains("name = \"Agent Launcher\"", toml);
            Contains("base_url = \"https://gateway.example.invalid/v1\"", toml);
            Contains("wire_api = \"responses\"", toml);
            Contains("requires_openai_auth = false", toml);
            Contains("env_key = \"CODEX_FIXTURE_KEY\"", toml);
            Assert(!toml.Contains("fixture-secret", StringComparison.Ordinal), "candidate contains secret fixture");
            Assert(candidate.Length <= 64 * 1024 && !(candidate.Length >= 3 && candidate.AsSpan(0, 3).SequenceEqual(new byte[] { 0xef, 0xbb, 0xbf })), "candidate is oversized or has a BOM");
        });

        test("P1 Codex named profile omits optional environment variable mapping", () =>
        {
            var toml = Encoding.UTF8.GetString(ApiHubCodexProfile.CreateCandidate("local", "http://127.0.0.1:18473/v1", FixtureModel));
            Assert(!toml.Contains("env_key", StringComparison.Ordinal), "absent variable mapping should be omitted");
            Contains("requires_openai_auth = false", toml);
        });

        test("P1 Codex TOML strings escape quotes and backslashes", () =>
        {
            var model = "model\"\\雪";
            var toml = Encoding.UTF8.GetString(ApiHubCodexProfile.CreateCandidate("fixture", "https://example.invalid/v1", model));
            Contains("model = \"model\\\"\\\\雪\"", toml);
            Assert(!toml.Contains("model\"\\雪", StringComparison.Ordinal), "input was copied into TOML without quoting/escaping");
        });

        foreach (var profileName in new[] { "", "../escape", "two words", ".hidden", "a/b", "a\\b", "name.config.toml", "a\r", new string('x', 65) })
            test("P1 Codex rejects unsafe profile name", () => Reject(() => ApiHubCodexProfile.CreateCandidate(profileName, "https://example.invalid/v1", FixtureModel)));

        foreach (var url in new[] { "", "http://outside.example.invalid/v1", "https://user:pass@example.invalid/v1", "https://example.invalid/v1?key=x", "https://example.invalid/v1#fragment", "https://example.invalid/\n", new string('a', 2049) })
            test("P1 Codex rejects unsafe or invalid endpoint", () => Reject(() => ApiHubCodexProfile.CreateCandidate("safe", url, FixtureModel)));

        foreach (var model in new[] { "", "  ", "bad\nmodel", new string('x', 161), "bad\u0001model" })
            test("P1 Codex rejects invalid model name", () => Reject(() => ApiHubCodexProfile.CreateCandidate("safe", "https://example.invalid/v1", model)));

        foreach (var variable in new[] { "", "9KEY", "KEY-NAME", "KEY NAME", "KEY\nNAME", new string('A', 129) })
            test("P1 Codex rejects invalid environment variable name", () => Reject(() => ApiHubCodexProfile.CreateCandidate("safe", "https://example.invalid/v1", FixtureModel, variable)));

        test("P1 HubCodexProfile validates external, local-gateway, and Copy() independence", () =>
        {
            var external = new HubCodexProfile
            {
                Name = "Work Codex",
                ProfileName = "work_api",
                UseLocalGateway = false,
                BaseUrl = "https://gateway.example.invalid/v1/",
                Model = FixtureModel,
                ApiKeyEnvironmentVariable = "CODEX_FIXTURE_KEY"
            };
            external.Validate();

            var local = new HubCodexProfile
            {
                Name = "Local Gateway",
                ProfileName = "local-gw",
                UseLocalGateway = true,
                BaseUrl = "",
                Model = FixtureModel,
                ApiKeyEnvironmentVariable = ""
            };
            local.Validate();

            var copy = external.Copy();
            copy.Name = "Mutated";
            copy.ProfileName = "other_profile";
            Equal("Work Codex", external.Name);
            Equal("work_api", external.ProfileName);
            Equal("Mutated", copy.Name);
            Equal("other_profile", copy.ProfileName);
        });

        test("P1 HubCodexProfile rejects invalid fields", () =>
        {
            var badId = new HubCodexProfile { Id = Guid.Empty, Name = "ok", ProfileName = "safe", UseLocalGateway = true, Model = FixtureModel };
            Reject(badId.Validate);

            var badReserved = new HubCodexProfile { Name = "ok", ProfileName = "CON", UseLocalGateway = true, Model = FixtureModel };
            Reject(badReserved.Validate);

            var badLocalWithUrl = new HubCodexProfile { Name = "ok", ProfileName = "safe", UseLocalGateway = true, BaseUrl = "https://example.invalid/v1", Model = FixtureModel };
            Reject(badLocalWithUrl.Validate);

            var badExternalNoUrl = new HubCodexProfile { Name = "ok", ProfileName = "safe", UseLocalGateway = false, BaseUrl = "", Model = FixtureModel };
            Reject(badExternalNoUrl.Validate);

            var badExternalHttp = new HubCodexProfile { Name = "ok", ProfileName = "safe", UseLocalGateway = false, BaseUrl = "http://outside.example.invalid/v1", Model = FixtureModel };
            Reject(badExternalHttp.Validate);

            var badModel = new HubCodexProfile { Name = "ok", ProfileName = "safe", UseLocalGateway = true, Model = "bad\nmodel" };
            Reject(badModel.Validate);

            var badEnv = new HubCodexProfile { Name = "ok", ProfileName = "safe", UseLocalGateway = true, Model = FixtureModel, ApiKeyEnvironmentVariable = "9BAD" };
            Reject(badEnv.Validate);
        });
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("invalid fixture was accepted");
    }
    private static void Contains(string expected, string actual) => Assert(actual.Contains(expected, StringComparison.Ordinal), "expected TOML field is missing");
    private static void Equal<T>(T expected, T actual) => Assert(EqualityComparer<T>.Default.Equals(expected, actual), "unexpected value");
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
