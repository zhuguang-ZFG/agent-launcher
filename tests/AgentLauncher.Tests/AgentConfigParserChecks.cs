using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class AgentConfigParserChecks
{
    public static void Run(Action<string, Action> test)
    {
        static void Assert(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        static void AssertNoSecretLeak(AgentConfigSummary summary, string rawSecret)
        {
            Assert(!summary.ActiveEndpoint.Contains(rawSecret, StringComparison.Ordinal), $"{summary.AgentId} leaked secret in ActiveEndpoint");
            Assert(!summary.AuthStatus.Contains(rawSecret, StringComparison.Ordinal), $"{summary.AgentId} leaked secret in AuthStatus");
            Assert(!summary.ParseError.Contains(rawSecret, StringComparison.Ordinal), $"{summary.AgentId} leaked secret in ParseError");
            foreach (var kv in summary.ParsedFields)
            {
                Assert(!kv.Value.Contains(rawSecret, StringComparison.Ordinal), $"{summary.AgentId} leaked secret in ParsedFields[{kv.Key}]");
            }
        }

        test("AgentConfigParser parses Claude, Codex, Gemini, OpenCode, Antigravity fixtures and masks API keys", () =>
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-cfg-" + Guid.NewGuid().ToString("N"));
            try
            {
                const string claudeSecret = "sk-ant-fixture-secret-9988776655441234";
                const string codexSecret = "sk-proj-codex-fixture-secret-55667788";
                const string geminiSecret = "AIzaSyFixtureGeminiSecretKeyValue4321";
                const string opencodeSecret = "sk-opencode-fixture-secret-value-6789";

                // 1. Claude Code
                Directory.CreateDirectory(Path.Combine(tempRoot, ".claude"));
                File.WriteAllText(
                    Path.Combine(tempRoot, ".claude", "settings.json"),
                    $$"""
                    {
                      "model": "claude-sonnet-4-20250514",
                      "env": {
                        "ANTHROPIC_BASE_URL": "https://user:pass@claude.gateway.invalid/v1?token=abc",
                        "ANTHROPIC_AUTH_TOKEN": "{{claudeSecret}}"
                      },
                      "mcpServers": {
                        "filesystem": { "command": "npx" }
                      }
                    }
                    """);
                File.WriteAllText(
                    Path.Combine(tempRoot, ".claude.json"),
                    """
                    {
                      "mcpServers": {
                        "filesystem": { "command": "npx" },
                        "github": { "command": "npx" }
                      }
                    }
                    """);

                // 2. Codex
                Directory.CreateDirectory(Path.Combine(tempRoot, ".codex"));
                File.WriteAllText(
                    Path.Combine(tempRoot, ".codex", "config.toml"),
                    """
                    model = "gpt-5.4"
                    model_provider = "custom"

                    [model_providers.custom]
                    base_url = "https://codex.gateway.invalid/v1"
                    wire_api = "responses"

                    [mcp_servers.context7]
                    command = "npx"
                    """);
                File.WriteAllText(
                    Path.Combine(tempRoot, ".codex", "auth.json"),
                    $$"""
                    {
                      "OPENAI_API_KEY": "{{codexSecret}}"
                    }
                    """);

                // 3. Gemini CLI
                Directory.CreateDirectory(Path.Combine(tempRoot, ".gemini"));
                File.WriteAllText(
                    Path.Combine(tempRoot, ".gemini", ".env"),
                    $"""
                    # comment
                    GEMINI_API_KEY="{geminiSecret}"
                    GOOGLE_GEMINI_BASE_URL="https://gemini.gateway.invalid"
                    GEMINI_MODEL=gemini-2.5-pro
                    """);
                File.WriteAllText(
                    Path.Combine(tempRoot, ".gemini", "settings.json"),
                    """
                    {
                      "mcpServers": {
                        "memory": { "command": "node" }
                      }
                    }
                    """);

                // 4. OpenCode
                Directory.CreateDirectory(Path.Combine(tempRoot, ".config", "opencode"));
                File.WriteAllText(
                    Path.Combine(tempRoot, ".config", "opencode", "opencode.json"),
                    $$"""
                    {
                      "model": "anthropic/claude-sonnet-4",
                      "provider": {
                        "hub": {
                          "options": {
                            "baseURL": "https://opencode.gateway.invalid/v1",
                            "apiKey": "{{opencodeSecret}}"
                          }
                        }
                      },
                      "mcp": {
                        "fetch": { "type": "local" },
                        "sqlite": { "type": "local" }
                      }
                    }
                    """);

                // 5. Antigravity
                Directory.CreateDirectory(Path.Combine(tempRoot, ".gemini", "antigravity"));
                File.WriteAllText(
                    Path.Combine(tempRoot, ".gemini", "antigravity", "mcp_config.json"),
                    """
                    {
                      "mcpServers": {
                        "agy-tools": { "command": "agy" },
                        "browser": { "command": "agy" },
                        "fetch": { "command": "uvx" }
                      }
                    }
                    """);

                // 6. OMP
                Directory.CreateDirectory(Path.Combine(tempRoot, ".omp", "agent", "skills", "omp-skill"));
                Directory.CreateDirectory(Path.Combine(tempRoot, ".omp", "plugins"));
                File.WriteAllText(
                    Path.Combine(tempRoot, ".omp", "agent", "config.yml"),
                    """
                    modelRoles:
                      default: zg-newapi/deepseek-v4.1-flash:max
                      plan: zg-newapi/gpt-6.1-sol:max
                    """);
                File.WriteAllText(
                    Path.Combine(tempRoot, ".omp", "agent", "models.yml"),
                    """
                    providers:
                      zg-newapi:
                        baseUrl: https://omp.gateway.invalid/v1
                        apiKey: sk-omp-fixture-secret-value-1122
                    """);
                File.WriteAllText(
                    Path.Combine(tempRoot, ".omp", "plugins", "package.json"),
                    """
                    { "dependencies": { "omp-cache-optimizer": "^1.2.3" } }
                    """);

                // 7. Pi
                Directory.CreateDirectory(Path.Combine(tempRoot, ".pi", "agent", "skills", "pi-skill"));
                File.WriteAllText(
                    Path.Combine(tempRoot, ".pi", "agent", "settings.json"),
                    """
                    {
                      "defaultProvider": "newapi",
                      "defaultModel": "deepseek-v4.1-flash",
                      "packages": [ "npm:pi-web-access" ]
                    }
                    """);
                File.WriteAllText(
                    Path.Combine(tempRoot, ".pi", "agent", "mcp.json"),
                    """
                    {
                      "mcpServers": {
                        "memory": { "command": "npx", "args": ["-y", "mem"] }
                      }
                    }
                    """);

                var results = AgentConfigParserService.InspectAndParseAll(tempRoot);
                Assert(results.Count == 7, $"expected 7 agents, got {results.Count}");

                var claude = results.Single(r => r.AgentId == "claude");
                Assert(claude.Exists, "claude should exist");
                Assert(claude.ActiveModel == "claude-sonnet-4-20250514", "claude model mismatch");
                Assert(claude.ActiveEndpoint == "https://claude.gateway.invalid/v1", $"claude endpoint mismatch: {claude.ActiveEndpoint}");
                Assert(claude.McpServerCount == 2, $"claude mcp count expected 2, got {claude.McpServerCount}");
                Assert(claude.ParsedFields["ANTHROPIC_AUTH_TOKEN"] == "sk-ant-••••1234", $"claude masked token mismatch: {claude.ParsedFields["ANTHROPIC_AUTH_TOKEN"]}");
                AssertNoSecretLeak(claude, claudeSecret);

                var codex = results.Single(r => r.AgentId == "codex");
                Assert(codex.Exists, "codex should exist");
                Assert(codex.ActiveModel == "gpt-5.4", "codex model mismatch");
                Assert(codex.ActiveEndpoint == "https://codex.gateway.invalid/v1", "codex endpoint mismatch");
                Assert(codex.McpServerCount == 1, $"codex mcp count expected 1, got {codex.McpServerCount}");
                Assert(codex.ParsedFields["OPENAI_API_KEY"] == "sk-proj-••••7788", $"codex masked key mismatch: {codex.ParsedFields["OPENAI_API_KEY"]}");
                AssertNoSecretLeak(codex, codexSecret);

                var gemini = results.Single(r => r.AgentId == "gemini");
                Assert(gemini.Exists, "gemini should exist");
                Assert(gemini.ActiveModel == "gemini-2.5-pro", "gemini model mismatch");
                Assert(gemini.ActiveEndpoint == "https://gemini.gateway.invalid", "gemini endpoint mismatch");
                Assert(gemini.McpServerCount == 1, $"gemini mcp count expected 1, got {gemini.McpServerCount}");
                Assert(gemini.ParsedFields["GEMINI_API_KEY"] == "AIza••••4321", $"gemini masked key mismatch: {gemini.ParsedFields["GEMINI_API_KEY"]}");
                AssertNoSecretLeak(gemini, geminiSecret);

                var opencode = results.Single(r => r.AgentId == "opencode");
                Assert(opencode.Exists, "opencode should exist");
                Assert(opencode.ActiveModel == "anthropic/claude-sonnet-4", "opencode model mismatch");
                Assert(opencode.ActiveEndpoint == "https://opencode.gateway.invalid/v1", "opencode endpoint mismatch");
                Assert(opencode.McpServerCount == 2, $"opencode mcp count expected 2, got {opencode.McpServerCount}");
                Assert(opencode.ParsedFields["provider.hub.apiKey"] == "sk-••••6789", $"opencode masked key mismatch: {opencode.ParsedFields["provider.hub.apiKey"]}");
                AssertNoSecretLeak(opencode, opencodeSecret);

                var antigravity = results.Single(r => r.AgentId == "antigravity");
                Assert(antigravity.Exists, "antigravity should exist");
                Assert(antigravity.McpServerCount == 4, $"antigravity mcp count expected 4, got {antigravity.McpServerCount}");

                var omp = results.Single(r => r.AgentId == "omp");
                Assert(omp.Exists, "omp should exist");
                Assert(omp.ActiveModel == "zg-newapi/deepseek-v4.1-flash:max", $"omp model mismatch: {omp.ActiveModel}");
                Assert(omp.ActiveEndpoint == "https://omp.gateway.invalid/v1", $"omp endpoint mismatch: {omp.ActiveEndpoint}");
                Assert(omp.ParsedFields["plugins"] == "1" && omp.ParsedFields["skills"] == "1", "omp plugins/skills count mismatch");
                AssertNoSecretLeak(omp, "sk-omp-fixture-secret-value-1122");

                var pi = results.Single(r => r.AgentId == "pi");
                Assert(pi.Exists, "pi should exist");
                Assert(pi.ActiveModel == "newapi/deepseek-v4.1-flash", $"pi model mismatch: {pi.ActiveModel}");
                Assert(pi.McpServerCount == 1, $"pi mcp count expected 1, got {pi.McpServerCount}");
                Assert(pi.ParsedFields["packageCount"] == "1" && pi.ParsedFields["skills"] == "1", "pi package/skills count mismatch");

                // Extended ecosystem checks (OMP modelRoles, Pi MCP import/export, plugins scan)
                AgentEcosystemExtendedService.UpdateOmpModelRole("commit", "zg-newapi/fast-model", tempRoot);
                var updatedRoles = AgentEcosystemExtendedService.ReadOmpModelRoles(tempRoot);
                Assert(updatedRoles["commit"] == "zg-newapi/fast-model", "OMP modelRole update failed");

                var importedMcp = AgentEcosystemExtendedService.ImportPiMcpServers(Path.Combine(tempRoot, ".pi", "agent", "mcp.json"));
                Assert(importedMcp.Count == 1 && importedMcp[0].Name == "memory", "Pi MCP import failed");
                var exportedCount = AgentEcosystemExtendedService.ExportToPiMcpJson(Path.Combine(tempRoot, ".pi", "agent", "mcp-out.json"), importedMcp);
                Assert(exportedCount == 1 && File.Exists(Path.Combine(tempRoot, ".pi", "agent", "mcp-out.json")), "Pi MCP export failed");

                var plugins = AgentEcosystemExtendedService.ListPluginsAndExtensions(Path.Combine(tempRoot, ".claude"), tempRoot);
                Assert(plugins.Any(p => p.Client == "omp" && p.Name == "omp-cache-optimizer") && plugins.Any(p => p.Client == "pi" && p.Name == "npm:pi-web-access"), "Plugins scan for OMP/Pi failed");
            }
            finally
            {
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
            }
        });

        test("AgentConfigParser handles missing profile and malformed files gracefully", () =>
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-cfg-err-" + Guid.NewGuid().ToString("N"));
            try
            {
                var missing = AgentConfigParserService.InspectAndParseAll(tempRoot);
                Assert(missing.Count == 7 && missing.All(m => !m.Exists && string.IsNullOrEmpty(m.ParseError)), "missing profile should return 7 non-existent summaries without errors");

                Directory.CreateDirectory(Path.Combine(tempRoot, ".claude"));
                File.WriteAllText(Path.Combine(tempRoot, ".claude", "settings.json"), "{ invalid json sk-1234567890abcdef");
                var broken = AgentConfigParserService.InspectAndParseAll(tempRoot).Single(r => r.AgentId == "claude");
                Assert(broken.Exists && !string.IsNullOrEmpty(broken.ParseError), "malformed JSON should set ParseError");
                Assert(!broken.ParseError.Contains("sk-1234567890abcdef", StringComparison.Ordinal), "ParseError must redact secrets");
            }
            finally
            {
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
            }
        });
    }
}
