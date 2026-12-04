using System.Text;
using System.Text.Json.Nodes;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class AgentPolicyChecks
{
    public static void Run(Action<string, Action> test)
    {
        test("P01 builtin Claude presets include readonly, dev guardrails, and pre-commit hook", () =>
        {
            var presets = AgentPolicyManager.GetBuiltinClaudePresets();
            Assert(presets.Count >= 3, "expected at least 3 built-in presets");

            var readonlyPreset = presets.FirstOrDefault(p => p.Name == "只读安全审计")
                ?? throw new InvalidOperationException("missing 只读安全审计 preset");
            Assert(readonlyPreset.AllowRules.SequenceEqual(["Read", "Grep", "Glob"]), "unexpected readonly allow rules");
            Assert(readonlyPreset.DenyRules.SequenceEqual(["Bash(rm:*)", "Bash(del:*)", "Write"]), "unexpected readonly deny rules");

            var devPreset = presets.FirstOrDefault(p => p.Name == "研发标准护栏")
                ?? throw new InvalidOperationException("missing 研发标准护栏 preset");
            Assert(devPreset.AllowRules.Contains("Read") && devPreset.AllowRules.Contains("Edit")
                && devPreset.AllowRules.Contains("Bash(dotnet test:*)") && devPreset.AllowRules.Contains("Bash(git status:*)"),
                "unexpected dev allow rules");
            Assert(devPreset.DenyRules.Any(r => r.Contains("rm -rf", StringComparison.Ordinal))
                && devPreset.DenyRules.Any(r => r.Contains("format", StringComparison.Ordinal))
                && devPreset.DenyRules.Any(r => r.Contains("reg delete", StringComparison.Ordinal)),
                "unexpected dev deny rules");

            var hookPreset = presets.FirstOrDefault(p => p.Name == "提交前测试 Hook")
                ?? throw new InvalidOperationException("missing 提交前测试 Hook preset");
            Assert(!string.IsNullOrWhiteSpace(hookPreset.HooksJsonFragment), "missing HooksJsonFragment");
            var hooksNode = JsonNode.Parse(hookPreset.HooksJsonFragment!)!.AsObject();
            Assert(hooksNode.ContainsKey("PreToolUse") && hooksNode.ContainsKey("Stop"), "expected PreToolUse and Stop hooks");
        });

        test("P02 PreviewApplyClaudePolicy masks secrets and preserves env/model/unknown fields", () =>
        {
            WithTempDir(dir =>
            {
                var settingsPath = Path.Combine(dir, "settings.json");
                const string initial = """
                {
                  "model": "claude-sonnet-4-20250514",
                  "env": {
                    "ANTHROPIC_API_KEY": "sk-secret-fixture-123",
                    "CUSTOM_FLAG": "keep-value"
                  },
                  "unknownObj": { "nested": [1, true, "保留中文"] }
                }
                """;
                File.WriteAllText(settingsPath, initial, new UTF8Encoding(false));

                var preset = AgentPolicyManager.GetBuiltinClaudePresets().First(p => p.Name == "只读安全审计");
                var preview = AgentPolicyManager.PreviewApplyClaudePolicy(settingsPath, preset);

                Assert(preview.TargetPath == Path.GetFullPath(settingsPath), "TargetPath mismatch");
                Assert(!string.IsNullOrWhiteSpace(preview.Summary), "Summary should not be empty");
                Assert(!preview.MaskedJsonOrToml.Contains("sk-secret-fixture-123", StringComparison.Ordinal), "secret should be masked in preview");
                Assert(preview.MaskedJsonOrToml.Contains("\"CUSTOM_FLAG\": \"keep-value\"", StringComparison.Ordinal), "non-secret env should remain");
                Assert(preview.MaskedJsonOrToml.Contains("保留中文", StringComparison.Ordinal), "unknown field should remain");
                Assert(File.ReadAllText(settingsPath, Encoding.UTF8) == initial, "Preview should not modify target file");
            });
        });

        test("P03 ApplyClaudePolicy merges without duplicates and preserves existing keys across repeated runs", () =>
        {
            WithTempDir(dir =>
            {
                var settingsPath = Path.Combine(dir, "settings.json");
                const string initial = """
                {
                  "model": "fixture-model",
                  "env": {
                    "ANTHROPIC_AUTH_TOKEN": "token-fixture",
                    "KEEP_ENV": "1"
                  },
                  "permissions": {
                    "allow": ["Read"],
                    "deny": ["Write"]
                  },
                  "customExtra": { "flag": true }
                }
                """;
                File.WriteAllText(settingsPath, initial, new UTF8Encoding(false));

                var readonlyPreset = AgentPolicyManager.GetBuiltinClaudePresets().First(p => p.Name == "只读安全审计");
                var hookPreset = AgentPolicyManager.GetBuiltinClaudePresets().First(p => p.Name == "提交前测试 Hook");

                AgentPolicyManager.ApplyClaudePolicy(settingsPath, readonlyPreset);
                AgentPolicyManager.ApplyClaudePolicy(settingsPath, readonlyPreset);
                AgentPolicyManager.ApplyClaudePolicy(settingsPath, hookPreset);
                AgentPolicyManager.ApplyClaudePolicy(settingsPath, hookPreset);

                var doc = JsonNode.Parse(File.ReadAllText(settingsPath, Encoding.UTF8))!.AsObject();
                Assert(doc["model"]!.GetValue<string>() == "fixture-model", "model lost");
                Assert(doc["env"]!["ANTHROPIC_AUTH_TOKEN"]!.GetValue<string>() == "token-fixture", "secret env lost");
                Assert(doc["env"]!["KEEP_ENV"]!.GetValue<string>() == "1", "KEEP_ENV lost");
                Assert(doc["customExtra"]!["flag"]!.GetValue<bool>(), "customExtra lost");

                var allow = doc["permissions"]!["allow"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
                var deny = doc["permissions"]!["deny"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
                Assert(allow.SequenceEqual(["Read", "Grep", "Glob"]), "allow rules duplicated or missing");
                Assert(deny.SequenceEqual(["Write", "Bash(rm:*)", "Bash(del:*)"]), "deny rules duplicated or missing");

                var hooks = doc["hooks"]!.AsObject();
                Assert(hooks["PreToolUse"]!.AsArray().Count == 1, "PreToolUse hook duplicated");
                Assert(hooks["Stop"]!.AsArray().Count == 1, "Stop hook duplicated");
            });
        });

        test("P04 ApplyClaudePolicy and Preview reject malformed JSON without overwriting", () =>
        {
            WithTempDir(dir =>
            {
                var settingsPath = Path.Combine(dir, "settings.json");
                const string broken = "{ \"env\": { \"A\": 1, ";
                File.WriteAllText(settingsPath, broken, new UTF8Encoding(false));

                var preset = AgentPolicyManager.GetBuiltinClaudePresets()[0];
                Reject(() => AgentPolicyManager.PreviewApplyClaudePolicy(settingsPath, preset));
                Reject(() => AgentPolicyManager.ApplyClaudePolicy(settingsPath, preset));
                Assert(File.ReadAllText(settingsPath, Encoding.UTF8) == broken, "malformed file was overwritten");
            });
        });

        test("P05 BuildCodexPolicyTomlSection formats approval_policy and sandbox_mode", () =>
        {
            var toml1 = AgentPolicyManager.BuildCodexPolicyTomlSection(CodexApprovalPolicy.OnRequest, CodexSandboxPolicy.WorkspaceWrite);
            Assert(toml1.Contains("approval_policy = \"on-request\"", StringComparison.Ordinal), "missing approval_policy on-request");
            Assert(toml1.Contains("sandbox_mode = \"workspace-write\"", StringComparison.Ordinal), "missing sandbox_mode workspace-write");

            var toml2 = AgentPolicyManager.BuildCodexPolicyTomlSection(CodexApprovalPolicy.Untrusted, CodexSandboxPolicy.ReadOnly);
            Assert(toml2.Contains("approval_policy = \"untrusted\"", StringComparison.Ordinal), "missing untrusted");
            Assert(toml2.Contains("sandbox_mode = \"read-only\"", StringComparison.Ordinal), "missing read-only");

            var toml3 = AgentPolicyManager.BuildCodexPolicyTomlSection(CodexApprovalPolicy.Never, CodexSandboxPolicy.DangerFullAccess);
            Assert(toml3.Contains("approval_policy = \"never\"", StringComparison.Ordinal), "missing never");
            Assert(toml3.Contains("sandbox_mode = \"danger-full-access\"", StringComparison.Ordinal), "missing danger-full-access");
        });
    }

    private static void WithTempDir(Action<string> action)
    {
        var dir = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-policy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try { action(dir); }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (Exception error) when (error is not OutOfMemoryException) { return; }
        throw new InvalidOperationException("Expected operation to fail.");
    }
}
