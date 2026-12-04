using System.Text;
using System.Text.Json.Nodes;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class ApiHubMultiClientChecks
{
    private const string Secret = "sk-multiclient-fixture-secret-987654";

    public static void Run(Action<string, Action> test)
    {
        var suite = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-multiclient-" + Guid.NewGuid().ToString("N"));

        test("F15 MultiClient default paths honor isolated home and XDG configuration without writes", () =>
        {
            var root = Path.Combine(suite, "defaults");
            var home = Path.Combine(root, "home");
            var config = Path.Combine(root, "xdg");
            var manager = new ApiHubMultiClientSettings(Path.Combine(root, "evidence"), userHome: home, xdgConfigHome: config);
            Assert(manager.ResolveTargetPath(CreateExternalProfile(HubMultiClientKind.GeminiCli)) == Path.Combine(home, ".gemini", ".env"), "Gemini default path wrong");
            Assert(manager.ResolveTargetPath(CreateExternalProfile(HubMultiClientKind.OpenCode)) == Path.Combine(config, "opencode", "opencode.json"), "OpenCode XDG path wrong");
            Assert(manager.ResolveTargetPath(CreateExternalProfile(HubMultiClientKind.CustomCli)) == Path.Combine(home, ".agent-cli", "agent-env.json"), "Custom default path wrong");
            foreach (var kind in Enum.GetValues<HubMultiClientKind>()) _ = manager.PreviewApply(CreateExternalProfile(kind), Secret);
            Assert(!Directory.Exists(root), "Default-path previews wrote to disk");
        });

        test("F15 MultiClient launch environment supplies consumed OpenCode config and Kimi variables", () =>
        {
            var openCode = ApiHubMultiClientSettings.BuildLaunchEnvironment(CreateExternalProfile(HubMultiClientKind.OpenCode), Secret, 18473);
            var config = JsonNode.Parse(openCode["OPENCODE_CONFIG_CONTENT"])!;
            Assert(config["provider"]!["custom"]!["npm"]!.GetValue<string>() == "@ai-sdk/openai-compatible", "OpenCode SDK package missing");
            Assert(config["provider"]!["custom"]!["models"]!["fixture-model"] is JsonObject, "OpenCode model not registered");
            Assert(config["model"]!.GetValue<string>() == "custom/fixture-model", "OpenCode model not qualified");
            Assert(config["provider"]!["custom"]!["options"]!["apiKey"]!.GetValue<string>() == "{env:OPENAI_API_KEY}", "OpenCode config should consume environment credential");
            Assert(!openCode["OPENCODE_CONFIG_CONTENT"].Contains(Secret, StringComparison.Ordinal), "OpenCode embedded config unnecessarily includes secret");
            var kimi = CreateExternalProfile(HubMultiClientKind.CustomCli);
            kimi.EnvironmentPreset = "kimi";
            var environment = ApiHubMultiClientSettings.BuildLaunchEnvironment(kimi, Secret, 18473);
            Assert(environment["KIMI_API_KEY"] == Secret && environment["KIMI_MODEL_NAME"] == "fixture-model", "Kimi variables incorrect");
            Assert(environment["KIMI_BASE_URL"] == "https://gateway.example.invalid/v1" && !environment.ContainsKey("OPENAI_API_KEY"), "Kimi endpoint mapping incorrect");
            var root = Path.Combine(suite, "kimi");
            var settings = new ApiHubMultiClientSettings(Path.Combine(root, "evidence"), userHome: Path.Combine(root, "home"));
            var preview = settings.PreviewApply(kimi, Secret);
            settings.Apply(preview);
            var applied = JsonNode.Parse(File.ReadAllBytes(preview.TargetPath))!;
            Assert(applied["KIMI_API_KEY"]!.GetValue<string>() == Secret, "Kimi persisted handoff differs from launch environment");
            settings.Restore(HubMultiClientKind.CustomCli);
        });

        test("F15 MultiClient rejects unsupported Gemini JSON instead of writing unread settings", () =>
        {
            var root = Path.Combine(suite, "gemini-json");
            var settings = new ApiHubMultiClientSettings(Path.Combine(root, "evidence"), userHome: Path.Combine(root, "home"));
            var profile = CreateExternalProfile(HubMultiClientKind.GeminiCli);
            profile.CustomConfigPath = Path.Combine(root, "settings.json");
            Reject(() => settings.PreviewApply(profile, Secret));
            Assert(!Directory.Exists(root), "Unsupported format wrote files");
        });

        test("F15 Gemini duplicate env assignments cannot override the selected credential", () =>
        {
            var root = Path.Combine(suite, "duplicate-env");
            var home = Path.Combine(root, "home");
            var directory = Path.Combine(home, ".gemini");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, ".env");
            const string original = "# preserve\nGEMINI_API_KEY=old-first\nUNRELATED=keep\nexport GEMINI_API_KEY=old-last\nGEMINI_MODEL=old-model\nGEMINI_MODEL=old-again\n";
            File.WriteAllText(path, original, new UTF8Encoding(false));
            var settings = new ApiHubMultiClientSettings(Path.Combine(root, "evidence"), userHome: home);
            settings.Apply(settings.PreviewApply(CreateExternalProfile(HubMultiClientKind.GeminiCli), Secret));
            var lines = File.ReadAllLines(path);
            Assert(lines.Count(line => line.Contains("GEMINI_API_KEY=", StringComparison.Ordinal)) == 1, "Stale duplicate credential can override applied value");
            Assert(lines.Count(line => line.StartsWith("GEMINI_MODEL=", StringComparison.Ordinal)) == 1, "Stale duplicate model can override applied value");
            Assert(lines.Contains("UNRELATED=keep") && lines.Contains("# preserve"), "Unrelated environment lost");
            settings.Restore(HubMultiClientKind.GeminiCli);
            Assert(File.ReadAllText(path) == original, "Duplicate environment restore was not exact");
        });

        test("MultiClient profile validates, copies independently, and rejects invalid inputs", () =>
        {
            var profile = CreateExternalProfile(HubMultiClientKind.GeminiCli);
            profile.Validate();
            var copy = profile.Copy();
            copy.Name = "changed";
            Assert(profile.Name == "fixture-profile", "Copy mutated original Name");
            Assert(copy.Id == profile.Id, "Copy did not preserve Id");

            var localProfile = new HubMultiClientProfile
            {
                Name = "local-gemini",
                ClientKind = HubMultiClientKind.GeminiCli,
                UseLocalGateway = true,
                BaseUrl = "",
                EncryptedApiKey = "",
                Model = "gemini-2.5-pro",
                AuthMode = "api-key"
            };
            localProfile.Validate();

            foreach (var edit in new Action<HubMultiClientProfile>[]
                     {
                         p => p.Id = Guid.Empty,
                         p => p.Name = "",
                         p => p.Name = new string('n', 81),
                         p => p.Name = "bad\nname",
                         p => p.ClientKind = (HubMultiClientKind)999,
                         p => p.Model = "",
                         p => p.AuthMode = "oauth",
                         p => p.BaseUrl = "http://outside.example.invalid",
                         p => p.EncryptedApiKey = "",
                         p => { p.UseLocalGateway = true; p.BaseUrl = "https://example.invalid"; },
                         p => { p.UseLocalGateway = true; p.BaseUrl = ""; p.EncryptedApiKey = "residual"; }
                     })
            {
                var broken = CreateExternalProfile(HubMultiClientKind.OpenCode);
                edit(broken);
                Reject(broken.Validate);
            }
        });

        test("Gemini CLI .env preview is zero-write & masked, apply preserves unrelated env vars, inspect & exact-byte restore", () =>
        {
            var folder = Path.Combine(suite, Guid.NewGuid().ToString("N"));
            var evidenceRoot = Path.Combine(folder, "evidence");
            var geminiDir = Path.Combine(folder, "gemini");
            Directory.CreateDirectory(geminiDir);
            var envPath = Path.Combine(geminiDir, ".env");

            var original = Encoding.UTF8.GetPreamble()
                .Concat(Encoding.UTF8.GetBytes("# Gemini CLI config\r\nUNRELATED_FLAG=保留中文\r\nGEMINI_API_KEY=old-key\r\nOTHER_TOKEN=keep-me\r\n"))
                .ToArray();
            File.WriteAllBytes(envPath, original);

            var manager = new ApiHubMultiClientSettings(evidenceRoot, geminiDir: geminiDir);
            var profile = CreateExternalProfile(HubMultiClientKind.GeminiCli);
            profile.Model = "gemini-2.5-pro";

            var preview = manager.PreviewApply(profile, Secret);
            Assert(!Directory.Exists(evidenceRoot), "PreviewApply created evidenceRoot");
            Assert(File.ReadAllBytes(envPath).SequenceEqual(original), "PreviewApply modified .env");
            Assert(preview.ClientKind == HubMultiClientKind.GeminiCli, "Preview ClientKind mismatch");
            Assert(preview.TargetPath == envPath, "Preview TargetPath mismatch");
            Assert(!preview.Summary.Contains(Secret, StringComparison.Ordinal), "Preview summary leaked secret");
            Assert(!preview.MaskedContent.Contains(Secret, StringComparison.Ordinal), "Preview masked content leaked secret");
            Assert(preview.MaskedContent.Contains("sk-m************7654", StringComparison.Ordinal), "Preview masked content missing masked key");
            Assert(preview.MaskedContent.Contains("UNRELATED_FLAG=保留中文", StringComparison.Ordinal), "Preview did not preserve unrelated env");

            manager.Apply(preview);
            var status = manager.Inspect(HubMultiClientKind.GeminiCli);
            Assert(status.State == "Applied" && status.CanRestore, "Inspect should report Applied and CanRestore");

            var appliedBytes = File.ReadAllBytes(envPath);
            Assert(appliedBytes.AsSpan().StartsWith(Encoding.UTF8.GetPreamble()), "Apply lost UTF-8 BOM");
            var appliedText = Encoding.UTF8.GetString(appliedBytes, 3, appliedBytes.Length - 3);
            Assert(appliedText.Contains("\r\n", StringComparison.Ordinal), "Apply lost CRLF line endings");
            Assert(appliedText.Contains("# Gemini CLI config", StringComparison.Ordinal), "Apply lost comment");
            Assert(appliedText.Contains("UNRELATED_FLAG=保留中文", StringComparison.Ordinal), "Apply lost unrelated env var");
            Assert(appliedText.Contains("OTHER_TOKEN=keep-me", StringComparison.Ordinal), "Apply lost OTHER_TOKEN");
            Assert(appliedText.Contains($"GEMINI_API_KEY={Secret}", StringComparison.Ordinal), "Apply missing GEMINI_API_KEY");
            Assert(appliedText.Contains("GOOGLE_GEMINI_BASE_URL=https://gateway.example.invalid", StringComparison.Ordinal), "Apply missing GOOGLE_GEMINI_BASE_URL");
            Assert(appliedText.Contains("GEMINI_MODEL=gemini-2.5-pro", StringComparison.Ordinal), "Apply missing GEMINI_MODEL");

            foreach (var file in Directory.GetFiles(evidenceRoot, "*", SearchOption.AllDirectories))
            {
                var content = File.ReadAllText(file);
                Assert(!content.Contains(Secret, StringComparison.Ordinal), "Evidence file leaked plaintext secret");
            }

            manager.Restore(HubMultiClientKind.GeminiCli);
            Assert(File.ReadAllBytes(envPath).SequenceEqual(original), "Restore did not restore exact original bytes");
            var restoredStatus = manager.Inspect(HubMultiClientKind.GeminiCli);
            Assert(restoredStatus.State == "Restored" && !restoredStatus.CanRestore, "Inspect after restore wrong");
        });

        test("OpenCode opencode.json preview, apply preserves unrelated keys, inspect & exact-byte restore", () =>
        {
            var folder = Path.Combine(suite, Guid.NewGuid().ToString("N"));
            var evidenceRoot = Path.Combine(folder, "evidence");
            var opencodeDir = Path.Combine(folder, "opencode");
            Directory.CreateDirectory(opencodeDir);
            var jsonPath = Path.Combine(opencodeDir, "opencode.json");

            const string source = """
                                  {
                                    "theme": "dark",
                                    "mcp": {
                                      "local": { "command": "npx" }
                                    },
                                    "provider": {
                                      "anthropic": { "options": { "apiKey": "keep-anthropic" } },
                                      "custom": { "name": "MyCustom", "options": { "timeout": 30000 } }
                                    }
                                  }
                                  """;
            var original = Encoding.UTF8.GetBytes(source);
            File.WriteAllBytes(jsonPath, original);

            var manager = new ApiHubMultiClientSettings(evidenceRoot, opencodeDir: opencodeDir);
            var profile = CreateExternalProfile(HubMultiClientKind.OpenCode);
            profile.Model = "custom/claude-sonnet-4";

            var preview = manager.PreviewApply(profile, Secret);
            Assert(!Directory.Exists(evidenceRoot), "PreviewApply created evidenceRoot");
            Assert(File.ReadAllBytes(jsonPath).SequenceEqual(original), "PreviewApply modified opencode.json");
            Assert(!preview.MaskedContent.Contains(Secret, StringComparison.Ordinal), "OpenCode preview leaked secret");
            Assert(preview.MaskedContent.Contains("sk-m************7654", StringComparison.Ordinal), "OpenCode preview missing masked key");

            manager.Apply(preview);
            var applied = JsonNode.Parse(File.ReadAllBytes(jsonPath))!.AsObject();
            Assert(applied["theme"]!.GetValue<string>() == "dark", "OpenCode unrelated root field lost");
            Assert(applied["mcp"]!["local"]!["command"]!.GetValue<string>() == "npx", "OpenCode mcp field lost");
            Assert(applied["provider"]!["anthropic"]!["options"]!["apiKey"]!.GetValue<string>() == "keep-anthropic", "OpenCode other provider lost");
            Assert(applied["provider"]!["custom"]!["name"]!.GetValue<string>() == "MyCustom", "OpenCode custom name lost");
            Assert(applied["provider"]!["custom"]!["options"]!["timeout"]!.GetValue<int>() == 30000, "OpenCode custom timeout lost");
            Assert(applied["provider"]!["custom"]!["options"]!["baseURL"]!.GetValue<string>() == "https://gateway.example.invalid/v1", "OpenCode baseURL wrong");
            Assert(applied["provider"]!["custom"]!["options"]!["apiKey"]!.GetValue<string>() == Secret, "OpenCode apiKey wrong");
            Assert(applied["model"]!.GetValue<string>() == "custom/claude-sonnet-4", "OpenCode model wrong");

            Assert(manager.Inspect(HubMultiClientKind.OpenCode).CanRestore, "OpenCode inspect should allow restore");
            manager.Restore(HubMultiClientKind.OpenCode);
            Assert(File.ReadAllBytes(jsonPath).SequenceEqual(original), "OpenCode restore did not restore exact original bytes");
        });

        test("CustomCli agent-env.json preview, apply, inspect & restore", () =>
        {
            var folder = Path.Combine(suite, Guid.NewGuid().ToString("N"));
            var evidenceRoot = Path.Combine(folder, "evidence");
            var customDir = Path.Combine(folder, "custom");
            var manager = new ApiHubMultiClientSettings(evidenceRoot, customDir: customDir);
            var profile = CreateExternalProfile(HubMultiClientKind.CustomCli);
            profile.Model = "kimi-k2";

            var preview = manager.PreviewApply(profile, Secret);
            Assert(!preview.MaskedContent.Contains(Secret, StringComparison.Ordinal), "CustomCli preview leaked secret");
            manager.Apply(preview);

            var target = Path.Combine(customDir, "agent-env.json");
            var applied = JsonNode.Parse(File.ReadAllBytes(target))!.AsObject();
            Assert(applied["OPENAI_BASE_URL"]!.GetValue<string>() == "https://gateway.example.invalid/v1", "CustomCli OPENAI_BASE_URL wrong");
            Assert(applied["OPENAI_API_KEY"]!.GetValue<string>() == Secret, "CustomCli OPENAI_API_KEY wrong");
            Assert(applied["MODEL"]!.GetValue<string>() == "kimi-k2", "CustomCli MODEL wrong");

            manager.Restore(HubMultiClientKind.CustomCli);
            Assert(!File.Exists(target), "CustomCli restore did not remove newly created file");
        });

        foreach (var hadOriginal in new[] { false, true })
        {
            foreach (var replaced in new[] { false, true })
            {
                test($"F15 MultiClient failed restore {(replaced ? "rejects same-content replacement" : "retries owned file")} with {(hadOriginal ? "existing" : "missing")} baseline", () =>
                {
                    var folder = Path.Combine(suite, Guid.NewGuid().ToString("N"));
                    var evidenceRoot = Path.Combine(folder, "evidence");
                    var customDir = Path.Combine(folder, "custom");
                    var target = Path.Combine(customDir, "agent-env.json");
                    var original = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("{\r\n  \"KEEP\": \"原配置\"\r\n}\r\n")).ToArray();
                    Directory.CreateDirectory(customDir);
                    if (hadOriginal) File.WriteAllBytes(target, original);
                    var manager = new ApiHubMultiClientSettings(evidenceRoot, customDir: customDir);
                    manager.Apply(manager.PreviewApply(CreateExternalProfile(HubMultiClientKind.CustomCli), Secret));
                    var managed = File.ReadAllBytes(target);

                    using (var held = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))
                        Reject(() => manager.Restore(HubMultiClientKind.CustomCli));
                    Assert(manager.Inspect(HubMultiClientKind.CustomCli).State == "Restoring", "Failed restore did not retain its interrupted transaction");
                    Assert(File.ReadAllBytes(target).SequenceEqual(managed), "Failed restore changed the managed target");

                    if (replaced)
                    {
                        File.Move(target, target + ".owned");
                        File.WriteAllBytes(target, managed);
                    }
                    var evidenceBefore = Directory.GetFiles(evidenceRoot).ToDictionary(path => path, File.ReadAllBytes);
                    var status = manager.Inspect(HubMultiClientKind.CustomCli);
                    Assert(evidenceBefore.All(file => File.ReadAllBytes(file.Key).SequenceEqual(file.Value)), "Inspect changed restore evidence");
                    if (replaced)
                    {
                        Assert(!status.CanRestore, "Interrupted restore accepted a foreign same-content replacement");
                        Reject(() => manager.Restore(HubMultiClientKind.CustomCli));
                        Assert(File.ReadAllBytes(target).SequenceEqual(managed), "Refused restore modified the foreign replacement");
                        Assert(File.ReadAllBytes(target + ".owned").SequenceEqual(managed), "Refused restore modified the moved owned file");
                    }
                    else
                    {
                        Assert(status.CanRestore, "Interrupted restore rejected the unchanged owned file");
                        manager.Restore(HubMultiClientKind.CustomCli);
                        Assert(hadOriginal ? File.ReadAllBytes(target).SequenceEqual(original) : !File.Exists(target), "Retry did not restore the exact baseline");
                        Assert(manager.Inspect(HubMultiClientKind.CustomCli).State == "Restored", "Retry did not finish the transaction");
                    }
                });
            }

            test($"F15 MultiClient interrupted restore finalizes {(hadOriginal ? "existing" : "missing")} baseline without rewriting it", () =>
            {
                var folder = Path.Combine(suite, Guid.NewGuid().ToString("N"));
                var customDir = Path.Combine(folder, "custom");
                var target = Path.Combine(customDir, "agent-env.json");
                var original = Encoding.UTF8.GetBytes("{ \"KEEP\": \"original\" }\r\n");
                Directory.CreateDirectory(customDir);
                if (hadOriginal) File.WriteAllBytes(target, original);
                var manager = new ApiHubMultiClientSettings(Path.Combine(folder, "evidence"), customDir: customDir);
                manager.Apply(manager.PreviewApply(CreateExternalProfile(HubMultiClientKind.CustomCli), Secret));
                using (var held = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))
                    Reject(() => manager.Restore(HubMultiClientKind.CustomCli));

                // Model a completed target restore whose final evidence write did not finish.
                File.Delete(target);
                if (hadOriginal) File.WriteAllBytes(target, original);
                using var baseline = hadOriginal ? new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
                Assert(manager.Inspect(HubMultiClientKind.CustomCli).CanRestore, "Completed baseline could not finalize interrupted evidence");
                manager.Restore(HubMultiClientKind.CustomCli);
                Assert(hadOriginal ? File.ReadAllBytes(target).SequenceEqual(original) : !File.Exists(target), "Finalization changed the restored baseline");
                Assert(manager.Inspect(HubMultiClientKind.CustomCli).State == "Restored", "Finalization left interrupted evidence");
            });

            test($"F15 MultiClient interrupted reapply retains restore ownership for {(hadOriginal ? "existing" : "missing")} baseline", () =>
            {
                var folder = Path.Combine(suite, Guid.NewGuid().ToString("N"));
                var customDir = Path.Combine(folder, "custom");
                var target = Path.Combine(customDir, "agent-env.json");
                var original = Encoding.UTF8.GetBytes("{ \"KEEP\": \"original\" }\r\n");
                Directory.CreateDirectory(customDir);
                if (hadOriginal) File.WriteAllBytes(target, original);
                var manager = new ApiHubMultiClientSettings(Path.Combine(folder, "evidence"), customDir: customDir);
                var profile = CreateExternalProfile(HubMultiClientKind.CustomCli);
                manager.Apply(manager.PreviewApply(profile, Secret));
                profile.Model = "next-model";
                var preview = manager.PreviewApply(profile, Secret);
                using (var held = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    Reject(() => manager.Apply(preview));
                    Assert(manager.Inspect(HubMultiClientKind.CustomCli).State == "Prepared", "Interrupted reapply did not retain preparation evidence");
                    Reject(() => manager.Restore(HubMultiClientKind.CustomCli));
                }
                Assert(manager.Inspect(HubMultiClientKind.CustomCli).CanRestore, "Interrupted Prepared recovery lost the owned file");
                manager.Restore(HubMultiClientKind.CustomCli);
                Assert(hadOriginal ? File.ReadAllBytes(target).SequenceEqual(original) : !File.Exists(target), "Prepared recovery lost the first baseline");
            });
        }

        test("BuildLaunchEnvironment injects correct variables for local gateway vs external provider", () =>
        {
            var localGemini = new HubMultiClientProfile
            {
                Name = "local-gemini",
                ClientKind = HubMultiClientKind.GeminiCli,
                UseLocalGateway = true,
                Model = "gemini-2.5-flash"
            };
            var geminiEnv = ApiHubMultiClientSettings.BuildLaunchEnvironment(localGemini, Secret, 19473);
            Assert(geminiEnv["GEMINI_API_KEY"] == Secret, "Local Gemini key mismatch");
            Assert(geminiEnv["GOOGLE_GEMINI_BASE_URL"] == "http://127.0.0.1:19473", "Local Gemini base URL mismatch");
            Assert(geminiEnv["GEMINI_MODEL"] == "gemini-2.5-flash", "Local Gemini model mismatch");

            var localOpenCode = new HubMultiClientProfile
            {
                Name = "local-opencode",
                ClientKind = HubMultiClientKind.OpenCode,
                UseLocalGateway = true,
                Model = "opencode-local"
            };
            var openCodeEnv = ApiHubMultiClientSettings.BuildLaunchEnvironment(localOpenCode, Secret, 19473);
            Assert(openCodeEnv["OPENAI_API_KEY"] == Secret, "Local OpenCode key mismatch");
            Assert(openCodeEnv["OPENAI_BASE_URL"] == "http://127.0.0.1:19473/v1", "Local OpenCode base URL mismatch");
            Assert(openCodeEnv["OPENCODE_MODEL"] == "opencode-local", "Local OpenCode model mismatch");

            var externalCustom = CreateExternalProfile(HubMultiClientKind.CustomCli);
            externalCustom.BaseUrl = "https://api.moonshot.cn/v1";
            externalCustom.Model = "kimi-k2-0711";
            var customEnv = ApiHubMultiClientSettings.BuildLaunchEnvironment(externalCustom, Secret, 18473);
            Assert(customEnv["OPENAI_API_KEY"] == Secret, "External CustomCli key mismatch");
            Assert(customEnv["OPENAI_BASE_URL"] == "https://api.moonshot.cn/v1", "External CustomCli base URL should not double /v1");
            Assert(customEnv["MODEL"] == "kimi-k2-0711", "External CustomCli model mismatch");
        });
    }

    private static HubMultiClientProfile CreateExternalProfile(HubMultiClientKind kind) => new()
    {
        Name = "fixture-profile",
        ClientKind = kind,
        UseLocalGateway = false,
        BaseUrl = "https://gateway.example.invalid",
        EncryptedApiKey = "fixture-dpapi-ciphertext",
        Model = "fixture-model",
        AuthMode = "bearer"
    };

    private static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Invalid input was accepted.");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
