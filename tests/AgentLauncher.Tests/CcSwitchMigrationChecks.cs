using System.Text;
using System.Text.Json;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class CcSwitchMigrationChecks
{
    public static void Run(Action<string, Action> test)
    {
        test("H2.8 CCS preview is read only and distinguishes supported providers from archive-only", () => WithFixture(f =>
        {
            using var plan = f.Service.Preview(f.Source.SourcePath);
            Require(!Directory.Exists(f.Target), "preview must not create target data");
            Require(plan.Summary.Providers.Count(row => row.Status == "可导入") == 2, "project Claude and Codex connection records");
            Require(plan.Summary.Providers.Single(row => row.AppType == "future-client").Status == "仅归档", "unknown client must not claim runtime support");
            Require(plan.Summary.Skills.Single().FileCount == 1 && plan.Summary.McpCount == 1, "include skills and MCP in review");
            Require(!JsonSerializer.Serialize(plan.Summary, Store.Json).Contains(Fixture.Secret, StringComparison.Ordinal), "preview cannot expose credentials");
        }));
        test("H2.8 CCS encrypts complete source above DPAPI per-secret limit and projects usable profiles", () => WithFixture(f =>
        {
            using var plan = f.Service.Preview(f.Source.SourcePath); var receipt = f.Service.Apply(plan);
            var state = f.Store.Load();
            Require(state.ClientProfiles.Count == 1 && state.CodexProfiles.Count == 1 && state.LocalGateway.Upstreams.Count == 2, "native Hub records created");
            Require(state.CodexProfiles[0].UseLocalGateway && state.LocalGateway.EncryptedAccessKey.Length > 0, "Codex credentials available through configured gateway");
            Require(f.Store.Unprotect(state.ClientProfiles[0].EncryptedApiKey) == Fixture.Secret, "credential retains exact value under encryption");
            var hub = File.ReadAllText(Path.Combine(f.Target, "api-hub.json"));
            Require(!hub.Contains(Fixture.Secret, StringComparison.Ordinal) && !hub.Contains("mcp-secret-value", StringComparison.Ordinal) && state.McpServers.Count == 0, "no plaintext provider/MCP credentials in Hub");
            var archivePath = Path.Combine(f.Target, "cc-switch-migrations", receipt.ArchiveRelativePath);
            Require(!File.ReadAllText(archivePath).Contains(Fixture.Secret, StringComparison.Ordinal), "archive is ciphertext");
            var archive = CcSwitchMigrationArchive.Read(archivePath, f.Store);
            Require(archive.Source.Tables["future_config"][0].GetProperty("opaque").GetString() == Fixture.Secret, "unknown config fields survive encrypted roundtrip");
            Require(archive.Source.Files.Single(file => file.RelativePath == "settings.json").Content.Length > 16384, "archive handles configuration beyond Protect 16 KiB bound");
            var skill = Path.Combine(f.Target, receipt.ManagedSkillsRelativePath, "demo", "SKILL.md");
            Require(File.ReadAllText(skill) == "# Demo\nOriginal skill content\n", "managed skill retains exact original bytes");
        }));
        test("H2.8 CCS repeated import is idempotent and preserves imported identities", () => WithFixture(f =>
        {
            CcSwitchMigrationReceipt first;
            using (var plan = f.Service.Preview(f.Source.SourcePath)) first = f.Service.Apply(plan);
            var original = CcSwitchMigrationService.StateHash(f.Store.Load());
            using (var repeated = f.Service.Preview(f.Source.SourcePath))
            {
                Require(repeated.Summary.Providers.Count(row => row.Status == "已导入") == 2, "repeat preview identifies existing records");
                var receipt = f.Service.Apply(repeated); Require(receipt.Id == first.Id, "same snapshot and target reuses completed receipt");
            }
            Require(f.Service.ReadHistory().Count == 1 && CcSwitchMigrationService.StateHash(f.Store.Load()) == original, "repeat must not rewrite keys or add profiles");
        }));
        test("H2.8 CCS rejects source changes and target changes after preview", () => WithFixture(f =>
        {
            using var plan = f.Service.Preview(f.Source.SourcePath);
            f.Source = f.Source with { Files = [.. f.Source.Files, new("added.json", Encoding.UTF8.GetBytes("{}"))] };
            Reject(() => f.Service.Apply(plan)); Require(!Directory.Exists(f.Target), "changed source stops before archive/target write");
            using var next = f.Service.Preview(f.Source.SourcePath);
            var state = f.Store.Load(); state.LocalGateway.Port++; f.Store.Save(state);
            Reject(() => f.Service.Apply(next)); Require(f.Service.ReadHistory().Count == 0 && f.Store.Load().LocalGateway.Upstreams.Count == 0, "changed target stops migration");
        }));
        test("H2.8 CCS recovery restores exact prior Hub while refusing later edits", () => WithFixture(f =>
        {
            var before = CcSwitchMigrationService.StateHash(f.Store.Load());
            using var plan = f.Service.Preview(f.Source.SourcePath); var receipt = f.Service.Apply(plan);
            var imported = f.Store.Load(); var changed = imported.Copy(); changed.LocalGateway.Port++; f.Store.Save(changed);
            Reject(() => f.Service.Restore(receipt.Id)); Require(f.Store.Load().LocalGateway.Port == changed.LocalGateway.Port, "preserve later edits");
            f.Store.Save(imported); var restored = f.Service.Restore(receipt.Id);
            Require(restored.Phase == "Restored" && CcSwitchMigrationService.StateHash(f.Store.Load()) == before, "restore pre-migration content");
            Require(Directory.Exists(Path.Combine(f.Target, receipt.ManagedSkillsRelativePath)), "retain managed file evidence instead of deleting files");
        }));
        test("H2.8 CCS prepared receipt recovers a crash after Hub save", () => WithFixture(f =>
        {
            var before = CcSwitchMigrationService.StateHash(f.Store.Load());
            using var plan = f.Service.Preview(f.Source.SourcePath);
            f.Service.FaultInjector = phase => { if (phase == "after-hub-save") throw new IOException("injected interruption"); };
            Reject(() => f.Service.Apply(plan));
            var receipt = f.Service.ReadHistory().Single(); Require(receipt.Phase == "Prepared", "never mark an unconfirmed commit as complete");
            Require(f.Store.Load().LocalGateway.Upstreams.Count == 2, "fixture interrupted after persisted Hub write");
            f.Service.Restore(receipt.Id);
            Require(CcSwitchMigrationService.StateHash(f.Store.Load()) == before, "authenticated prepared recovery point remains usable");
        }));
        foreach (var interruption in new[] { "after-restore-intent", "after-restore-hub-save" })
            test("H2.8 CCS interrupted restore resumes from " + interruption, () => WithFixture(f =>
            {
                using var plan = f.Service.Preview(f.Source.SourcePath); var receipt = f.Service.Apply(plan);
                f.Service.FaultInjector = phase => { if (phase == interruption) throw new IOException("injected restore interruption"); };
                Reject(() => f.Service.Restore(receipt.Id));
                Require(f.Service.ReadHistory().Single().Phase == "Restoring", "durable restore intent must precede the Hub restore");
                var interruptedHash = CcSwitchMigrationService.StateHash(f.Store.Load());
                Require(interruptedHash == (interruption == "after-restore-intent" ? receipt.AfterStateHash : receipt.BeforeStateHash), "interrupt at the intended persistence boundary");
                var restarted = new CcSwitchMigrationService(f.Target);
                var restored = restarted.Restore(receipt.Id);
                Require(restored.Phase == "Restored" && CcSwitchMigrationService.StateHash(f.Store.Load()) == receipt.BeforeStateHash, "fresh service finishes the persisted restore without source access");
                Require(Directory.Exists(Path.Combine(f.Target, receipt.ManagedSkillsRelativePath)), "recovery retains managed skill evidence");
            }));
        test("H2.8 CCS interrupted restore rejects external edits and a tampered encrypted archive", () => WithFixture(f =>
        {
            using var plan = f.Service.Preview(f.Source.SourcePath); var receipt = f.Service.Apply(plan);
            f.Service.FaultInjector = phase => { if (phase == "after-restore-hub-save") throw new IOException("injected restore interruption"); };
            Reject(() => f.Service.Restore(receipt.Id));
            var baseline = f.Store.Load(); var changed = baseline.Copy(); changed.LocalGateway.Port++; f.Store.Save(changed);
            var restarted = new CcSwitchMigrationService(f.Target);
            Reject(() => restarted.Restore(receipt.Id));
            Require(CcSwitchMigrationService.StateHash(f.Store.Load()) == CcSwitchMigrationService.StateHash(changed), "restore retry must preserve external edits");
            f.Store.Save(baseline);
            var path = Path.Combine(f.Target, "cc-switch-migrations", receipt.ArchiveRelativePath);
            var envelope = JsonSerializer.Deserialize<CcSwitchArchiveEnvelope>(File.ReadAllBytes(path), Store.Json)!;
            envelope.Ciphertext[0] ^= 1; Store.Save(path, envelope);
            Reject(() => restarted.Restore(receipt.Id));
            Require(restarted.ReadHistory().Single().Phase == "Restoring" && CcSwitchMigrationService.StateHash(f.Store.Load()) == receipt.BeforeStateHash,
                "even already restored content needs authenticated archive evidence before confirming completion");
        }));
        test("H2.8 CCS applied receipt cannot adopt externally restored content without restore intent", () => WithFixture(f =>
        {
            var baseline = f.Store.Load();
            using var plan = f.Service.Preview(f.Source.SourcePath); var receipt = f.Service.Apply(plan);
            f.Store.Save(baseline);
            Reject(() => new CcSwitchMigrationService(f.Target).Restore(receipt.Id));
            Require(f.Service.ReadHistory().Single().Phase == "Applied", "baseline alone is not proof of an interrupted owned restore");
        }));
        test("H2.8 CCS MCP remains encrypted until separately previewed controlled client apply", () => WithFixture(f =>
        {
            using var plan = f.Service.Preview(f.Source.SourcePath); var receipt = f.Service.Apply(plan);
            var client = Path.Combine(f.Target, "managed-clients", "claude");
            var target = Path.Combine(f.Target, "managed-clients", ".claude.json");
            using var mcp = f.Service.PreviewMcp(receipt.Id, "claude", client);
            Require(!File.Exists(target) && !Directory.Exists(client), "MCP preview must not write client config");
            mcp.Apply();
            using var config = JsonDocument.Parse(File.ReadAllText(target));
            Require(!File.Exists(Path.Combine(client, ".claude.json")), "MCP apply must not write inside Claude's config directory");
            var server = config.RootElement.GetProperty("mcpServers").GetProperty("demo-mcp");
            Require(server.GetProperty("env").GetProperty("MCP_SECRET").GetString() == "mcp-secret-value", "explicit client apply preserves required environment");
            Require(f.Store.Load().McpServers.Count == 0, "client apply never stores raw MCP environment in Hub state");
            Require(!mcp.Summary.Contains("mcp-secret-value", StringComparison.Ordinal), "MCP review contains no secret");
            f.Service.RestoreMcp(receipt.Id, "claude", client);
            Require(!File.Exists(target), "restore exact missing-file baseline after controlled MCP apply");
        }));
        test("H2.8 CCS rejects tampered archive without changing Hub", () => WithFixture(f =>
        {
            using var plan = f.Service.Preview(f.Source.SourcePath); var receipt = f.Service.Apply(plan);
            var expected = CcSwitchMigrationService.StateHash(f.Store.Load());
            var path = Path.Combine(f.Target, "cc-switch-migrations", receipt.ArchiveRelativePath);
            var envelope = JsonSerializer.Deserialize<CcSwitchArchiveEnvelope>(File.ReadAllBytes(path), Store.Json)!;
            envelope.Ciphertext[0] ^= 1; Store.Save(path, envelope);
            Reject(() => f.Service.Restore(receipt.Id)); Require(CcSwitchMigrationService.StateHash(f.Store.Load()) == expected, "authentication failure must stop restore");
        }));
        test("H2.8 CCS preserves custom headers and secret prompts only in encrypted archive", () => WithFixture(f =>
        {
            var row = JsonSerializer.SerializeToElement(new { id = "custom-headers", app_type = "omp", name = "custom", settings_config = JsonSerializer.Serialize(new
            { baseUrl = "https://example.com", apiKey = Fixture.Secret, api = "openai-completions", headers = new { Authorization = Fixture.Secret }, models = new[] { new { id = "test" } } }) });
            f.Source.Tables["providers"] = [row];
            f.Source.Tables["prompts"] = [JsonSerializer.SerializeToElement(new { id = "prompt", app_type = "claude", name = "secret", content = Fixture.Secret, enabled = 1 })];
            using var plan = f.Service.Preview(f.Source.SourcePath);
            Require(plan.Summary.Providers.Single().Status == "仅归档", "do not silently discard required headers");
            f.Service.Apply(plan); Require(f.Store.Load().LocalGateway.Upstreams.Count == 0 && f.Store.Load().Prompts.Count == 0, "unsupported semantics and secret prompt must not become active plaintext config");
        }));
        test("H2.8 CCS supported static User-Agent stays encrypted and Claude uses its gateway route", () => WithFixture(f =>
        {
            f.Source.Tables["providers"] = [JsonSerializer.SerializeToElement(new
            {
                id = "claude-header", app_type = "claude", name = "Header client", meta = JsonSerializer.Serialize(new { customUserAgent = "CCSwitch-Test/1.0", apiKeyField = "ANTHROPIC_API_KEY" }),
                settings_config = JsonSerializer.Serialize(new { env = new { ANTHROPIC_BASE_URL = "https://claude.example", ANTHROPIC_API_KEY = Fixture.Secret, ANTHROPIC_MODEL = "claude-test" } })
            })];
            using var plan = f.Service.Preview(f.Source.SourcePath); f.Service.Apply(plan);
            var state = f.Store.Load(); var upstream = state.LocalGateway.Upstreams.Single();
            Require(state.ClientProfiles.Single().UseLocalGateway && upstream.AuthMode == "api-key", "route Claude through header-aware gateway and honor source auth field");
            var requestRules = JsonSerializer.Deserialize<ApiHubAdminRequestOverrides>(f.Store.Unprotect(upstream.EncryptedRequestOverrides), Store.Json)!;
            Require(requestRules.Headers["User-Agent"] == "CCSwitch-Test/1.0", "preserve supported static header");
            Require(!File.ReadAllText(Path.Combine(f.Target, "api-hub.json")).Contains("CCSwitch-Test/1.0", StringComparison.Ordinal), "static request overrides remain encrypted at rest");
        }));
        test("H2.8 CCS quoted Grokbuild tables preserve a unique responses connection", () => WithFixture(f =>
        {
            f.Source.Tables["providers"] = [JsonSerializer.SerializeToElement(new { id = "grok", app_type = "grokbuild", name = "Grok", settings_config = JsonSerializer.Serialize(new
            { config = "[models]\ndefault = \"provider.test\"\n[model]\ndefault = \"provider.test\"\n[model.\"provider.test\"]\nmodel = \"grok-test\"\napi_backend = \"responses\"\nbase_url = \"https://grok.example/v1\"\napi_key = \"" + Fixture.Secret + "\"\n" }) })];
            using var plan = f.Service.Preview(f.Source.SourcePath); f.Service.Apply(plan);
            var upstream = f.Store.Load().LocalGateway.Upstreams.Single();
            Require(upstream.Protocol == "openai" && upstream.Models.Single().Value == "grok-test", "quoted model name cannot hide the unique connection fields");
        }));
        test("H2.8 CCS expressions and invalid header credentials remain local failures", () => WithFixture(f =>
        {
            var invalid = new[] { "!powershell -NoProfile -Command 'read-secret'", "${TOKEN}", "secret with spaces", "非ASCII密钥", "YOUR_API_KEY" };
            f.Source.Tables["providers"] = [.. f.Source.Tables["providers"], .. invalid.Select((key, index) => JsonSerializer.SerializeToElement(new
            { id = "invalid-" + index, app_type = "omp", name = "Expression", settings_config = JsonSerializer.Serialize(new { baseUrl = "https://omp.example/v1", api = "openai-completions", apiKey = key, models = new[] { new { id = "test" } } }) }))];
            using var plan = f.Service.Preview(f.Source.SourcePath); f.Service.Apply(plan);
            var state = f.Store.Load(); Require(state.LocalGateway.Upstreams.Count == 2, "valid providers still import while expressions are archived");
            Require(state.LocalGateway.Upstreams.All(item => CcSwitchMigrationMapper.IsStaticCredential(f.Store.Unprotect(item.EncryptedApiKey))), "no invalid key can prevent the gateway from starting");
        }));
        test("H2.8 CCS upgrades an unsafe legacy projection by disabling only its owned static route", () => WithFixture(f =>
        {
            const string expression = "!powershell -Command 'source-secret'";
            var id = CcSwitchMigrationMapper.Identity(f.Source.SourcePath, "provider", "omp:legacy-expression");
            f.Source.Tables["providers"] = [JsonSerializer.SerializeToElement(new { id = "legacy-expression", app_type = "omp", name = "Legacy", settings_config = JsonSerializer.Serialize(new
            { baseUrl = "https://omp.example/v1", api = "openai-completions", apiKey = expression, models = new[] { new { id = "test" } } }) })];
            var old = f.Store.Load(); old.LocalGateway.Upstreams.Add(new HubUpstream { Id = id, Name = "Legacy", BaseUrl = "https://omp.example/v1", EncryptedApiKey = f.Store.Protect(expression), Enabled = true, Models = new() { ["legacy"] = "test" } }); f.Store.Save(old);
            using var plan = f.Service.Preview(f.Source.SourcePath); f.Service.Apply(plan);
            var migrated = f.Store.Load().LocalGateway.Upstreams.Single();
            Require(!migrated.Enabled && f.Store.Unprotect(migrated.EncryptedApiKey) == expression, "disable unsafe old routing without executing or discarding the original expression");
        }));
        test("H2.8 CCS unchanged source can add newly supported projections after an older import", () => WithFixture(f =>
        {
            using (var partial = f.Service.Preview(f.Source.SourcePath))
            {
                var codexId = partial.Candidate.CodexProfiles.Single().Id;
                partial.Candidate.CodexProfiles.Clear(); partial.Candidate.LocalGateway.Upstreams.RemoveAll(item => item.Id == codexId);
                f.Service.Apply(partial);
            }
            using var upgraded = f.Service.Preview(f.Source.SourcePath); f.Service.Apply(upgraded);
            Require(f.Store.Load().CodexProfiles.Count == 1 && f.Store.Load().LocalGateway.Upstreams.Count == 2 && f.Service.ReadHistory().Count == 2,
                "same source digest cannot suppress a newer mapper's additional projection");
        }));
    }

    private sealed class Fixture
    {
        internal const string Secret = "sk-migration-fixture-secret-123456789";
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-ccswitch-" + Guid.NewGuid().ToString("N"));
        internal string Target => Path.Combine(Root, "target");
        internal CcSwitchSourceSnapshot Source { get; set; }
        internal CcSwitchMigrationService Service { get; }
        internal ApiHubStore Store { get; }
        internal Fixture()
        {
            Directory.CreateDirectory(Path.Combine(Root, "source"));
            var providers = new[]
            {
                JsonSerializer.SerializeToElement(new { id = "claude-a", app_type = "claude", name = "Claude", settings_config = JsonSerializer.Serialize(new { env = new { ANTHROPIC_BASE_URL = "https://claude.example", ANTHROPIC_AUTH_TOKEN = Secret, ANTHROPIC_MODEL = "claude-test" } }), unknown_extension = new { credential = Secret } }),
                JsonSerializer.SerializeToElement(new { id = "codex-a", app_type = "codex", name = "Codex", settings_config = JsonSerializer.Serialize(new { auth = new { OPENAI_API_KEY = Secret }, config = "model = \"codex-test\"\nmodel_provider = \"source\"\n[model_providers.source]\nbase_url = \"https://codex.example/v1\"\nwire_api = \"responses\"\n" }) }),
                JsonSerializer.SerializeToElement(new { id = "future-a", app_type = "future-client", name = "Future", settings_config = JsonSerializer.Serialize(new { oauth = new { token = Secret } }) })
            };
            Source = new(Path.Combine(Root, "source", "cc-switch.db"), new(StringComparer.Ordinal)
            {
                ["providers"] = providers,
                ["future_config"] = [JsonSerializer.SerializeToElement(new { opaque = Secret })],
                ["skills"] = [JsonSerializer.SerializeToElement(new { id = "demo", name = "Demo", directory = "demo" })],
                ["mcp_servers"] = [JsonSerializer.SerializeToElement(new { id = "demo-mcp", name = "Demo", enabled_claude = 1, enabled_codex = 1, server_config = JsonSerializer.Serialize(new { type = "stdio", command = "node", args = new[] { "server.js", "--token", "mcp-secret-value" }, env = new { MCP_SECRET = "mcp-secret-value" } }) })],
                ["prompts"] = [JsonSerializer.SerializeToElement(new { id = "plain-prompt", name = "Review", app_type = "claude", enabled = 1, content = "Review carefully." })]
            }, [new("skills/demo/SKILL.md", Encoding.UTF8.GetBytes("# Demo\nOriginal skill content\n")), new("settings.json", Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { token = Secret, extension = new string('x', 24000) })))], ["fixture"]);
            Store = new(Target);
            Service = new(Target, _ => JsonSerializer.Deserialize<CcSwitchSourceSnapshot>(JsonSerializer.SerializeToUtf8Bytes(Source, AgentLauncher.Windows.Store.Json), AgentLauncher.Windows.Store.Json)!);
        }
    }
    private static void WithFixture(Action<Fixture> action)
    {
        var fixture = new Fixture(); try { action(fixture); } finally { Directory.Delete(fixture.Root, recursive: true); }
    }
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static void Reject(Action action)
    {
        try { action(); } catch (Exception error) when (error is not OutOfMemoryException) { return; }
        throw new InvalidOperationException("Expected migration operation to reject.");
    }
}
