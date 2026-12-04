using System.Text;
using System.Text.Json;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class CcSwitchMigrationLiveChecks
{
    public static async Task<int> RunAsync(string sourceDatabase, string targetRoot, string reportPath)
    {
        var observations = new List<object>();
        var verificationRoot = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(targetRoot))!, "AgentLauncher-tests-ccswitch-clients-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(verificationRoot);
        try
        {
            var service = new CcSwitchMigrationService(targetRoot); var store = new ApiHubStore(targetRoot);
            var physicalSource = Path.Combine(PhysicalDirectory.Resolve(Path.GetDirectoryName(Path.GetFullPath(sourceDatabase))!).Path, Path.GetFileName(sourceDatabase));
            var receipt = service.ReadHistory().FirstOrDefault(item => item.Phase == "Applied" && string.Equals(item.Summary.SourcePath, physicalSource, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException("没有已完成的本机 CC Switch 迁移记录。");
            var archive = CcSwitchMigrationArchive.Read(CcSwitchMigrationSource.Child(Path.Combine(targetRoot, "cc-switch-migrations"), receipt.ArchiveRelativePath), store);
            Require(CcSwitchMigrationSource.Fingerprint(archive.Source) == receipt.SourceFingerprint, "encrypted source fingerprint");
            var actual = store.Load(); var projected = CcSwitchMigrationMapper.Project(archive.Source, new ApiHubState(), store);
            Require(actual.LocalGateway.Upstreams.Where(item => item.Enabled).All(item => CcSwitchMigrationMapper.IsStaticCredential(store.Unprotect(item.EncryptedApiKey))), "every enabled upstream has a literal HTTP-safe credential");
            var upstreams = 0; var staticOverrides = 0;
            foreach (var expected in projected.State.LocalGateway.Upstreams)
            {
                var imported = actual.LocalGateway.Upstreams.SingleOrDefault(item => item.Id == expected.Id) ?? throw new InvalidDataException("缺少已映射上游。");
                Require(imported.BaseUrl == expected.BaseUrl && imported.Protocol == expected.Protocol && imported.AuthMode == expected.AuthMode
                    && imported.Models.OrderBy(pair => pair.Key).SequenceEqual(expected.Models.OrderBy(pair => pair.Key))
                    && store.Unprotect(imported.EncryptedApiKey) == store.Unprotect(expected.EncryptedApiKey), "provider semantic projection");
                var expectedRules = expected.EncryptedRequestOverrides.Length == 0 ? "" : store.Unprotect(expected.EncryptedRequestOverrides);
                var actualRules = imported.EncryptedRequestOverrides.Length == 0 ? "" : store.Unprotect(imported.EncryptedRequestOverrides);
                Require(expectedRules == actualRules, "static request header projection");
                if (actualRules.Length > 0) staticOverrides++;
                upstreams++;
            }
            foreach (var expected in projected.State.ClientProfiles)
            {
                var imported = actual.ClientProfiles.Single(item => item.Id == expected.Id);
                Require(imported.Model == expected.Model && imported.BaseUrl == expected.BaseUrl && imported.UseLocalGateway == expected.UseLocalGateway && imported.AuthMode == expected.AuthMode, "Claude profile projection");
                if (!expected.UseLocalGateway) Require(store.Unprotect(imported.EncryptedApiKey) == store.Unprotect(expected.EncryptedApiKey), "Claude protected credential");
            }
            foreach (var expected in projected.State.CodexProfiles)
            {
                var imported = actual.CodexProfiles.Single(item => item.Id == expected.Id);
                Require(JsonSerializer.Serialize(imported, Store.Json) == JsonSerializer.Serialize(expected, Store.Json), "Codex named gateway profile");
            }
            foreach (var expected in projected.State.MultiClientProfiles)
            {
                var imported = actual.MultiClientProfiles.Single(item => item.Id == expected.Id);
                Require(imported.Model == expected.Model && imported.ClientKind == expected.ClientKind && imported.UseLocalGateway == expected.UseLocalGateway, "Multi client profile projection");
            }
            observations.Add(new { Check = "真实配置投影", Passed = true, ProvidersArchived = receipt.Summary.Providers.Length, UpstreamsMatched = upstreams,
                ClaudeMatched = projected.State.ClientProfiles.Count, CodexMatched = projected.State.CodexProfiles.Count, MultiMatched = projected.State.MultiClientProfiles.Count,
                StaticHeaderSetsMatched = staticOverrides, ArchiveOnly = projected.Mappings.Count(mapping => mapping.Status == "仅归档") });
            var copied = 0;
            foreach (var file in archive.Source.Files.Where(file => file.LinkTarget is null && file.RelativePath.StartsWith("skills/", StringComparison.Ordinal)))
            {
                var path = CcSwitchMigrationSource.Child(Path.Combine(targetRoot, receipt.ManagedSkillsRelativePath), file.RelativePath["skills/".Length..]);
                Require(File.Exists(path) && CcSwitchMigrationSource.Hash(File.ReadAllBytes(path)) == CcSwitchMigrationSource.Hash(file.Content), "managed skill bytes"); copied++;
            }
            observations.Add(new { Check = "真实技能原文", Passed = true, FilesMatched = copied, SkillRecords = receipt.Summary.Skills.Length, PreservedLinks = archive.Source.Files.Count(file => file.LinkTarget is not null) });
            foreach (var client in new[] { "claude", "codex" })
            {
                var servers = CcSwitchMigrationMapper.McpServers(archive.Source, client);
                if (servers.Length == 0) { observations.Add(new { Check = client + " MCP", Status = "源未启用此客户端，无应用动作" }); continue; }
                var directory = Path.Combine(verificationRoot, client); Directory.CreateDirectory(directory);
                var path = client == "claude" ? Path.Combine(verificationRoot, ".claude.json") : Path.Combine(directory, "config.toml");
                var baseline = Encoding.UTF8.GetBytes(client == "claude" ? "{\"verificationMarker\":\"original\"}\n" : "model = \"verification-original\"\n");
                await File.WriteAllBytesAsync(path, baseline);
                using var preview = service.PreviewMcp(receipt.Id, client, directory);
                Require(File.ReadAllBytes(path).SequenceEqual(baseline), "MCP preview is read only");
                preview.Apply();
                var applied = await File.ReadAllTextAsync(path);
                if (client == "claude")
                {
                    using var document = JsonDocument.Parse(applied); var configured = document.RootElement.GetProperty("mcpServers");
                    foreach (var expected in servers)
                    {
                        var entry = configured.GetProperty(expected.Name);
                        Require(expected.Transport != "stdio" || entry.GetProperty("command").GetString() == expected.Command, "MCP command preserved");
                        foreach (var pair in expected.Environment) Require(entry.GetProperty("env").GetProperty(pair.Key).GetString() == pair.Value, "MCP environment preserved");
                        if (expected.Arguments.Count > 0) Require(entry.GetProperty("args").EnumerateArray().Select(item => item.GetString()).SequenceEqual(expected.Arguments), "MCP arguments preserved");
                    }
                }
                else foreach (var expected in servers) Require(applied.Contains(expected.Name, StringComparison.Ordinal), "Codex MCP sections present");
                service.RestoreMcp(receipt.Id, client, directory);
                Require(File.ReadAllBytes(path).SequenceEqual(baseline), "MCP restore exact baseline");
                observations.Add(new { Check = client + " MCP 预览/应用/恢复", Passed = true, Servers = servers.Length, CommandsExecuted = 0, OriginalBytesRestored = true });
            }
            var before = CcSwitchMigrationService.StateHash(store.Load());
            using (var repeat = await service.PreviewAsync(sourceDatabase)) await service.ApplyAsync(repeat);
            Require(CcSwitchMigrationService.StateHash(store.Load()) == before, "real import idempotence");
            observations.Add(new { Check = "真实源重复导入幂等", Passed = true, HubUnchanged = true });
            Store.Save(reportPath, new { Passed = true, At = DateTimeOffset.UtcNow, VerificationRoot = verificationRoot, Checks = observations });
            Console.WriteLine(JsonSerializer.Serialize(new { Passed = true, CheckCount = observations.Count, Report = reportPath }, Store.Json)); return 0;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Store.Save(reportPath, new { Passed = false, At = DateTimeOffset.UtcNow, VerificationRoot = verificationRoot, ErrorType = error.GetType().Name,
                Message = SensitiveTextRedactor.Redact(error.Message, new RedactionOptions(RedactPrivatePaths: false, RedactEmailsAndPhones: false)).RedactedText, Checks = observations });
            Console.WriteLine(JsonSerializer.Serialize(new { Passed = false, ErrorType = error.GetType().Name, Report = reportPath }, Store.Json)); return 1;
        }
    }
    private static void Require(bool condition, string behavior) { if (!condition) throw new InvalidDataException("真实迁移验收未通过：" + behavior); }
}
