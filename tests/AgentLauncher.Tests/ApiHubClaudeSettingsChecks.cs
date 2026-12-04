using System.Text;
using System.Text.Json.Nodes;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class ApiHubClaudeSettingsChecks
{
    private const string Secret = "fixture-secret-not-for-errors";

    public static void Run(Action<string, Action> test)
    {
        test("ACC-H06 Claude new settings create all gateway model fields", () =>
        {
            var result = Parse(ApiHubClaudeSettings.Apply(null, Connection()));
            var env = result["env"]!.AsObject();
            Equal("https://gateway.example.invalid/prefix", env["ANTHROPIC_BASE_URL"]!.GetValue<string>());
            Equal(Secret, env["ANTHROPIC_AUTH_TOKEN"]!.GetValue<string>());
            Equal("", env["ANTHROPIC_API_KEY"]!.GetValue<string>());
            Equal("fixture-model", result["model"]!.GetValue<string>());
            foreach (var key in new[] { "ANTHROPIC_MODEL", "ANTHROPIC_DEFAULT_HAIKU_MODEL", "ANTHROPIC_DEFAULT_SONNET_MODEL", "ANTHROPIC_DEFAULT_OPUS_MODEL" }) Equal("fixture-model", env[key]!.GetValue<string>());
        });
        test("ACC-H06 Claude merge preserves unknown configuration semantics and input bytes", () =>
        {
            const string source = """{"permissions":{"allow":["Read","Bash(npm test)"],"deny":["Read(.env)"]},"hooks":{"SessionStart":[{"hooks":[{"type":"command","command":"echo fixture"}]}]},"mcpServers":{"fixture":{"command":"fixture.exe"}},"apiKeyHelper":"existing-helper.exe","env":{"KEEP_ME":"保留中文"},"unknown":{"large":123456789012345678901234567890,"nested":[null,true,{"value":"untouched"}]}}""";
            var bytes = Encoding.UTF8.GetBytes(source); var original = bytes.ToArray();
            var result = Parse(ApiHubClaudeSettings.Apply(bytes, Connection())); var before = Parse(original);
            foreach (var key in new[] { "permissions", "hooks", "mcpServers", "apiKeyHelper", "unknown" }) Assert(JsonNode.DeepEquals(before[key], result[key]), key + " changed");
            Equal("保留中文", result["env"]!["KEEP_ME"]!.GetValue<string>()); Assert(bytes.SequenceEqual(original), "input bytes mutated");
        });
        test("ACC-H06 Claude api-key replaces bearer and suppresses conflicting auth routing", () =>
        {
            const string source = """{"env":{"ANTHROPIC_AUTH_TOKEN":"old-token","ANTHROPIC_API_KEY":"old-key","CLAUDE_CODE_OAUTH_TOKEN":"old-oauth","ANTHROPIC_CUSTOM_HEADERS":"Authorization: old-secret","CLAUDE_CODE_USE_BEDROCK":"1","CLAUDE_CODE_USE_VERTEX":"1","CLAUDE_CODE_USE_FOUNDRY":"1","CLAUDE_CODE_USE_ANTHROPIC_AWS":"1","CLAUDE_CODE_USE_ANTHROPIC_GOOGLE_CLOUD":"1"}}""";
            var connection = Connection(); connection.AuthMode = "api-key";
            var env = Parse(ApiHubClaudeSettings.Apply(Encoding.UTF8.GetBytes(source), connection))["env"]!.AsObject();
            Equal(Secret, env["ANTHROPIC_API_KEY"]!.GetValue<string>());
            foreach (var key in new[] { "ANTHROPIC_AUTH_TOKEN", "CLAUDE_CODE_OAUTH_TOKEN", "ANTHROPIC_CUSTOM_HEADERS" }) Equal("", env[key]!.GetValue<string>());
            foreach (var key in new[] { "CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_USE_VERTEX", "CLAUDE_CODE_USE_FOUNDRY", "CLAUDE_CODE_USE_ANTHROPIC_AWS", "CLAUDE_CODE_USE_ANTHROPIC_GOOGLE_CLOUD" }) Equal("0", env[key]!.GetValue<string>());
        });
        test("ACC-H06 Claude BOM accepted and produced UTF8 remains valid", () =>
        {
            var bytes = new byte[] { 0xef, 0xbb, 0xbf }.Concat(Encoding.UTF8.GetBytes("{\"unknown\":\"中文\"}\r\n")).ToArray();
            var result = ApiHubClaudeSettings.Apply(bytes, Connection());
            Equal("中文", Parse(result)["unknown"]!.GetValue<string>());
            Assert(!(result[0] == 0xef && result[1] == 0xbb && result[2] == 0xbf), "output contains unexpected BOM");
        });
        test("ACC-H06 Claude transformation idempotent", () =>
        {
            var first = ApiHubClaudeSettings.Apply(Encoding.UTF8.GetBytes("{\"unknown\":true}"), Connection());
            Assert(first.SequenceEqual(ApiHubClaudeSettings.Apply(first, Connection())), "reapply changes settings");
        });
        test("ACC-H06 Claude selected model replaces stale aliases without mutating connection", () =>
        {
            var connection = Connection();
            var source = Encoding.UTF8.GetBytes("{\"model\":\"old\",\"env\":{\"ANTHROPIC_MODEL\":\"old\",\"ANTHROPIC_DEFAULT_HAIKU_MODEL\":\"old\",\"ANTHROPIC_DEFAULT_SONNET_MODEL\":\"old\",\"ANTHROPIC_DEFAULT_OPUS_MODEL\":\"old\"}}");
            var result = Parse(ApiHubClaudeSettings.Apply(source, connection));
            Equal("fixture-model", result["model"]!.GetValue<string>());
            foreach (var key in new[] { "ANTHROPIC_MODEL", "ANTHROPIC_DEFAULT_HAIKU_MODEL", "ANTHROPIC_DEFAULT_SONNET_MODEL", "ANTHROPIC_DEFAULT_OPUS_MODEL" })
                Equal("fixture-model", result["env"]![key]!.GetValue<string>());
            Equal("https://gateway.example.invalid/prefix/", connection.BaseUrl);
            Equal(Secret, connection.ApiKey); Equal("fixture-model", connection.Model); Equal("bearer", connection.AuthMode);
        });
        test("ACC-H06 Claude null connection rejected", () => Reject(() => ApiHubClaudeSettings.Apply(null, null!)));
        var malformedIndex = 0;
        foreach (var source in new[] { "", "null", "[]", "1", "{}{}", "{broken", "{\"x\":1,}", "{/*comment*/\"x\":1}", "{\"env\":null}", "{\"env\":[]}", "{\"env\":\"invalid\"}", "{\"env\":{},\"env\":{}}", "{\"unknown\":{\"x\":1,\"x\":2}}", "{\"unknown\":[{\"x\":1,\"\\u0078\":2}]}" })
        {
            test("ACC-H06 Claude rejects malformed ambiguous JSON " + malformedIndex++, () => Reject(() => ApiHubClaudeSettings.Apply(Encoding.UTF8.GetBytes(source), Connection())));
        }
        test("ACC-H06 Claude invalid UTF8 rejected without echoing bytes", () => Reject(() => ApiHubClaudeSettings.Apply([0x7b, 0x22, 0x78, 0x22, 0x3a, 0x22, 0xc3, 0x28, 0x22, 0x7d], Connection())));
        test("ACC-H06 Claude oversized input rejected", () => Reject(() => ApiHubClaudeSettings.Apply(Encoding.UTF8.GetBytes("{\"x\":\"" + new string('a', 1024 * 1024) + "\"}"), Connection())));
        test("ACC-H06 Claude rejects merged output exceeding size limit", () =>
        {
            var source = Encoding.UTF8.GetBytes("{\"x\":\"" + new string('a', 1024 * 1024 - 100) + "\"}");
            Assert(source.Length < 1024 * 1024, "fixture must be within input limit");
            Reject(() => ApiHubClaudeSettings.Apply(source, Connection()));
        });
        test("ACC-H06 Claude overdeep input rejected", () => Reject(() => ApiHubClaudeSettings.Apply(Encoding.UTF8.GetBytes("{\"x\":" + new string('[', 33) + "0" + new string(']', 33) + "}"), Connection())));
        foreach (var policy in new[] { "forceLoginMethod", "forceLoginOrgUUID", "forceLoginGatewayUrl" })
        {
            test("ACC-H06 Claude refuses login policy " + policy, () =>
            {
                foreach (var value in new[] { "null", "\"\"", "\"policy-value\"" }) Reject(() => ApiHubClaudeSettings.Apply(Encoding.UTF8.GetBytes("{\"" + policy + "\":" + value + "}"), Connection()));
            });
        }
        test("ACC-H06 Claude config failures never include existing credentials", () =>
        {
            Reject(() => ApiHubClaudeSettings.Apply(Encoding.UTF8.GetBytes("{\"" + Secret + "\":"), Connection()));
            Reject(() => ApiHubClaudeSettings.Apply(Encoding.UTF8.GetBytes("{\"env\":\"" + Secret + "\"}"), Connection()));
        });
        test("ACC-H06 Client profiles copy independently and accept external or local sources", () =>
        {
            var profile = Profile(); profile.Validate(); var copy = profile.Copy(); copy.Name = "other"; Equal("fixture", profile.Name); Equal(profile.Id, copy.Id);
            profile.UseLocalGateway = true; profile.BaseUrl = ""; profile.EncryptedApiKey = ""; profile.Validate();
        });
        test("ACC-H06 Client profile local source rejects residual endpoint or encrypted key", () =>
        {
            var profile = Profile(); profile.UseLocalGateway = true; Reject(profile.Validate);
            profile.BaseUrl = ""; Reject(profile.Validate); profile.EncryptedApiKey = ""; profile.BaseUrl = " "; Reject(profile.Validate);
            profile.BaseUrl = null!; Reject(profile.Validate); profile.BaseUrl = ""; profile.EncryptedApiKey = null!; Reject(profile.Validate);
        });
        test("ACC-H06 Client profiles reject incomplete identities and settings", () =>
        {
            foreach (var edit in new Action<HubClientProfile>[] { p => p.Id = Guid.Empty, p => p.Name = "", p => p.Name = new string('n', 81), p => p.Name = "bad\nname", p => p.Name = null!, p => p.BaseUrl = null!, p => p.EncryptedApiKey = "", p => p.EncryptedApiKey = null!, p => p.EncryptedApiKey = new string('a', 32769), p => p.Model = "", p => p.Model = null!, p => p.Model = new string('m', 161), p => p.Model = "bad\rmodel", p => p.AuthMode = "oauth", p => p.AuthMode = null! })
            { var profile = Profile(); edit(profile); Reject(profile.Validate); }
        });
        foreach (var endpoint in new[] { "http://outside.example.invalid", "https://user:pass@example.invalid", "https://example.invalid?key=x", "https://example.invalid#fragment", "https://example.invalid/v1", "https://example.invalid/v1/", "https://example.invalid/v1/messages", "https://example.invalid/prefix/V1/Messages/", "https://example.invalid/%76%31", "https://example.invalid/v1%2fmessages", "" })
        {
            test("ACC-H06 Claude endpoint validation rejects endpoint path or unsafe URL", () =>
            {
                var connection = Connection(); connection.BaseUrl = endpoint; Reject(connection.Validate);
                var profile = Profile(); profile.BaseUrl = endpoint; Reject(profile.Validate);
            });
        }
        test("ACC-H06 Claude loopback root and custom prefixes remain supported", () =>
        {
            foreach (var endpoint in new[] { "http://127.0.0.1:18473", "http://localhost:18473", "https://example.invalid/prefix" })
            { var connection = Connection(); connection.BaseUrl = endpoint; connection.Validate(); }
        });
        test("ACC-H06 Client connection rejects unsafe secret and model input", () =>
        {
            foreach (var edit in new Action<HubClientConnection>[] { c => c.ApiKey = "", c => c.ApiKey = null!, c => c.ApiKey = " ", c => c.ApiKey = "bad\r\nkey", c => c.ApiKey = "非ASCII", c => c.ApiKey = new string('k', 8193), c => c.Model = "", c => c.Model = null!, c => c.Model = new string('m', 161), c => c.Model = "bad\nmodel", c => c.AuthMode = "oauth", c => c.AuthMode = null!, c => c.BaseUrl = null! })
            { var connection = Connection(); edit(connection); Reject(connection.Validate); Reject(() => ApiHubClaudeSettings.Apply(null, connection)); }
        });
        test("ACC-H06 Client connection ToString does not expose secret", () => Assert(!Connection().ToString()!.Contains(Secret, StringComparison.Ordinal), "secret leaked through ToString"));
    }

    private static HubClientConnection Connection() => new() { BaseUrl = "https://gateway.example.invalid/prefix/", ApiKey = Secret, Model = "fixture-model" };
    private static HubClientProfile Profile() => new() { Name = "fixture", BaseUrl = "https://gateway.example.invalid", EncryptedApiKey = "fixture-ciphertext", Model = "fixture-model" };
    private static JsonObject Parse(byte[] bytes) => JsonNode.Parse(bytes)!.AsObject();
    private static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException error) { Assert(!error.ToString().Contains(Secret, StringComparison.Ordinal), "secret exposed in exception"); return; }
        throw new InvalidOperationException("invalid input was accepted");
    }
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static void Equal<T>(T expected, T actual) => Assert(EqualityComparer<T>.Default.Equals(expected, actual), "expected field value was not preserved or replaced");
}
