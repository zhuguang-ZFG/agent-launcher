using System.Text;
using System.Text.Json.Nodes;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class ApiHubMcpSettingsChecks
{
    public static void Run(Action<string, Action> test)
    {
        test("F15 MCP Codex quoted keys comments dotted assignments and inline tables reject collisions without writes", () => InTemp((root, claudeDir, codexHome) =>
        {
            Directory.CreateDirectory(codexHome);
            var path = Path.Combine(codexHome, "config.toml");
            foreach (var original in new[]
            {
                "[mcp_servers.\"fs\"] # user config\ncommand = \"npx\"\n",
                "[ 'mcp_servers' . 'fs' . env ]\nKEY = \"value\"\n",
                "[\"mcp_servers\".\"f\\u0073\"]\ncommand = \"npx\"\n",
                "mcp_servers.fs.command = \"npx\"\n",
                "mcp_servers = { fs = { command = \"npx\" } }\n",
                "[mcp_servers]\nfs = { command = \"npx\" }\n",
                "# BEGIN AGENT-LAUNCHER MCP\n[unknown]\nvalue = 123\n# END AGENT-LAUNCHER MCP\n"
            })
            {
                File.WriteAllText(path, original, new UTF8Encoding(false));
                var manager = new ApiHubMcpSettings(root, claudeDir, codexHome);
                Reject(() => manager.PreviewCodex(SampleServers()));
                Equal(original, File.ReadAllText(path));
                Assert(!Directory.Exists(root), "Rejected preview wrote evidence");
            }
        }));

        test("F15 MCP Codex preserves unknown multiline strings markers quoted dots and mixed newlines", () => InTemp((root, claudeDir, codexHome) =>
        {
            Directory.CreateDirectory(codexHome);
            var path = Path.Combine(codexHome, "config.toml");
            const string original = "notes = '''\r\n# BEGIN AGENT-LAUNCHER MCP\n[mcp_servers.fs]\n# END AGENT-LAUNCHER MCP\r\n'''\n[mcp_servers.\"fs.env\"] # different name\ncommand = \"other\"\r\n";
            File.WriteAllText(path, original, new UTF8Encoding(false));
            var manager = new ApiHubMcpSettings(root, claudeDir, codexHome);
            using var preview = manager.PreviewCodex(SampleServers());
            manager.Apply(preview);
            Assert(File.ReadAllText(path).StartsWith(original, StringComparison.Ordinal), "Unknown TOML content was altered");
            manager.RestoreCodex();
            Equal(original, File.ReadAllText(path));
        }));

        test("MCP HubMcpServer validates stdio, http, sse, and rejects invalid inputs", () =>
        {
            var stdio = new HubMcpServer
            {
                Name = "filesystem",
                Transport = "stdio",
                Command = "npx",
                Arguments = ["-y", "@modelcontextprotocol/server-filesystem", "D:\\Work"],
                Environment = new(StringComparer.Ordinal) { ["NODE_ENV"] = "production" },
                Enabled = true,
                SyncClaude = true,
                SyncCodex = true
            };
            stdio.Validate();

            var http = new HubMcpServer
            {
                Name = "remote-http",
                Transport = "http",
                Url = "https://mcp.example.invalid/mcp"
            };
            http.Validate();

            var sse = new HubMcpServer
            {
                Name = "remote-sse",
                Transport = "sse",
                Url = "http://127.0.0.1:8080/sse"
            };
            sse.Validate();

            var copy = stdio.Copy();
            copy.Arguments.Add("extra");
            copy.Environment["EXTRA"] = "1";
            Equal(3, stdio.Arguments.Count);
            Assert(!stdio.Environment.ContainsKey("EXTRA"), "Copy aliased Environment dictionary");

            Reject(() => new HubMcpServer { Name = "", Transport = "stdio", Command = "npx" }.Validate());
            Reject(() => new HubMcpServer { Name = "bad name", Transport = "stdio", Command = "npx" }.Validate());
            Reject(() => new HubMcpServer { Name = "bad\nname", Transport = "stdio", Command = "npx" }.Validate());
            Reject(() => new HubMcpServer { Name = "ok", Transport = "grpc", Command = "npx" }.Validate());
            Reject(() => new HubMcpServer { Name = "ok", Transport = "stdio", Command = "" }.Validate());
            Reject(() => new HubMcpServer { Name = "ok", Transport = "stdio", Command = "npx", Url = "https://example.invalid" }.Validate());
            Reject(() => new HubMcpServer { Name = "ok", Transport = "http", Url = "" }.Validate());
            Reject(() => new HubMcpServer { Name = "ok", Transport = "http", Url = "ftp://example.invalid/mcp" }.Validate());
            Reject(() => new HubMcpServer { Name = "ok", Transport = "sse", Url = "https://user:pass@example.invalid/sse" }.Validate());
            Reject(() => new HubMcpServer { Name = "ok", Transport = "http", Command = "npx", Url = "https://example.invalid/mcp" }.Validate());
            Reject(() => new HubMcpServer
            {
                Name = "ok",
                Transport = "stdio",
                Command = "npx",
                Environment = new(StringComparer.Ordinal) { ["9BAD"] = "1" }
            }.Validate());
            Reject(() => new HubMcpServer
            {
                Name = "ok",
                Transport = "stdio",
                Command = "npx",
                Environment = new(StringComparer.Ordinal) { ["GOOD"] = "bad\u0001val" }
            }.Validate());
        });

        test("MCP Claude .claude.json preview is zero-write, apply preserves keys and BOM, and restore is exact", () => InTemp((root, claudeDir, codexHome) =>
        {
            var claudePath = ClaudeMcpPath(claudeDir);
            Directory.CreateDirectory(claudeDir);
            var original = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("{\r\n  \"theme\": \"dark\",\r\n  \"projects\": {\r\n    \"D:/work\": { \"allowedTools\": [\"Bash\"] }\r\n  }\r\n}\r\n")).ToArray();
            File.WriteAllBytes(claudePath, original);

            var manager = new ApiHubMcpSettings(root, claudeDir, codexHome);
            var servers = SampleServers();

            using var preview = manager.PreviewClaude(servers);
            Equal(claudePath, preview.ConfigPath);
            Assert(!Directory.Exists(root), "Preview created evidence directory");
            Assert(File.ReadAllBytes(claudePath).SequenceEqual(original), "Preview modified .claude.json");

            manager.Apply(preview);
            Assert(!File.Exists(Path.Combine(claudeDir, ".claude.json")), "Claude MCP was written inside the config directory");
            Equal("Applied", manager.InspectClaude().State);
            Assert(manager.InspectClaude().CanRestore, "Applied Claude MCP should be restorable");

            var appliedBytes = File.ReadAllBytes(claudePath);
            Assert(appliedBytes.AsSpan().StartsWith(Encoding.UTF8.GetPreamble()), "Apply lost UTF-8 BOM");
            var appliedText = Encoding.UTF8.GetString(appliedBytes, 3, appliedBytes.Length - 3);
            Assert(appliedText.Contains("\r\n", StringComparison.Ordinal), "Apply lost CRLF line endings");

            var parsed = JsonNode.Parse(appliedText)!.AsObject();
            Equal("dark", parsed["theme"]!.GetValue<string>());
            Assert(parsed["projects"]!["D:/work"]!["allowedTools"]!.AsArray().Count == 1, "Apply lost existing projects key");
            var mcpServers = parsed["mcpServers"]!.AsObject();
            Assert(mcpServers.ContainsKey("fs"), "Enabled SyncClaude stdio server missing");
            Assert(mcpServers.ContainsKey("docs-http"), "Enabled SyncClaude http server missing");
            Assert(!mcpServers.ContainsKey("disabled-srv"), "Disabled server was projected");
            Assert(!mcpServers.ContainsKey("codex-only"), "Codex-only server was projected to Claude");

            manager.RestoreClaude();
            Assert(File.ReadAllBytes(claudePath).SequenceEqual(original), "Restore did not return exact original bytes");
            Equal("Restored", manager.InspectClaude().State);
            Assert(!manager.InspectClaude().CanRestore, "Restored status should not offer restore");
        }));

        test("MCP Codex rejects duplicate [mcp_servers.<name>] outside managed block", () => InTemp((root, claudeDir, codexHome) =>
        {
            Directory.CreateDirectory(codexHome);
            var codexPath = Path.Combine(codexHome, "config.toml");
            File.WriteAllText(codexPath, "[mcp_servers.fs]\ncommand = \"npx\"\n");
            var manager = new ApiHubMcpSettings(root, claudeDir, codexHome);
            var servers = SampleServers();
            Reject(() => manager.PreviewCodex(servers));
        }));

        test("MCP Claude external edit blocks apply and restore without overwriting", () => InTemp((root, claudeDir, codexHome) =>
        {
            var claudePath = ClaudeMcpPath(claudeDir);
            Directory.CreateDirectory(claudeDir);
            File.WriteAllText(claudePath, "{\"theme\":\"light\"}\n");

            var manager = new ApiHubMcpSettings(root, claudeDir, codexHome);
            using var preview = manager.PreviewClaude(SampleServers());
            manager.Apply(preview);

            File.WriteAllText(claudePath, "{\"theme\":\"external-edit\"}\n");
            var externalBytes = File.ReadAllBytes(claudePath);

            var status = manager.InspectClaude();
            Assert(!status.CanRestore, "External edit must block restore");
            Reject(() => manager.PreviewClaude(SampleServers()));
            Reject(manager.RestoreClaude);
            Assert(File.ReadAllBytes(claudePath).SequenceEqual(externalBytes), "External edit was overwritten");
        }));

        test("MCP Codex config.toml preview is zero-write, apply preserves user TOML, update & restore are exact", () => InTemp((root, claudeDir, codexHome) =>
        {
            var configPath = Path.Combine(codexHome, "config.toml");
            Directory.CreateDirectory(codexHome);
            var originalText = "model = \"gpt-5\"\r\nmodel_provider = \"custom\"\r\n\r\n[model_providers.custom]\r\nname = \"Custom\"\r\nbase_url = \"https://example.invalid/v1\"\r\n";
            var original = Encoding.UTF8.GetBytes(originalText);
            File.WriteAllBytes(configPath, original);

            var manager = new ApiHubMcpSettings(root, claudeDir, codexHome);
            var servers = SampleServers();

            using var preview = manager.PreviewCodex(servers);
            Equal(configPath, preview.ConfigPath);
            Assert(!Directory.Exists(root), "Preview created evidence directory");
            Assert(File.ReadAllBytes(configPath).SequenceEqual(original), "Preview modified config.toml");

            manager.Apply(preview);
            Equal("Applied", manager.InspectCodex().State);
            Assert(manager.InspectCodex().CanRestore, "Applied Codex MCP should be restorable");

            var applied = File.ReadAllText(configPath);
            Assert(applied.Contains("model = \"gpt-5\"", StringComparison.Ordinal), "Existing model lost");
            Assert(applied.Contains("[model_providers.custom]", StringComparison.Ordinal), "Existing model_providers lost");
            Assert(applied.Contains("# BEGIN AGENT-LAUNCHER MCP", StringComparison.Ordinal), "Managed begin marker missing");
            Assert(applied.Contains("# END AGENT-LAUNCHER MCP", StringComparison.Ordinal), "Managed end marker missing");
            Assert(applied.Contains("[mcp_servers.fs]", StringComparison.Ordinal), "stdio server missing in Codex config");
            Assert(applied.Contains("[mcp_servers.codex-only]", StringComparison.Ordinal), "Codex-only server missing in Codex config");
            Assert(!applied.Contains("docs-http", StringComparison.Ordinal), "Claude-only server leaked into Codex config");
            Assert(!applied.Contains("disabled-srv", StringComparison.Ordinal), "Disabled server leaked into Codex config");

            // Update managed block with a new server list
            var updatedServers = new List<HubMcpServer>
            {
                new()
                {
                    Name = "updated-sse",
                    Transport = "sse",
                    Url = "https://mcp.example.invalid/sse",
                    Enabled = true,
                    SyncClaude = false,
                    SyncCodex = true
                }
            };
            using var updatePreview = manager.PreviewCodex(updatedServers);
            manager.Apply(updatePreview);

            var updatedText = File.ReadAllText(configPath);
            Assert(updatedText.Contains("[mcp_servers.updated-sse]", StringComparison.Ordinal), "Updated server missing");
            Assert(!updatedText.Contains("[mcp_servers.fs]", StringComparison.Ordinal), "Old managed server survived update");
            Assert(updatedText.Contains("[model_providers.custom]", StringComparison.Ordinal), "User TOML lost on update");

            manager.RestoreCodex();
            Assert(File.ReadAllBytes(configPath).SequenceEqual(original), "Restore did not return exact original config.toml bytes");
            Equal("Restored", manager.InspectCodex().State);
        }));

        test("MCP restore deletes newly created config files when originally absent", () => InTemp((root, claudeDir, codexHome) =>
        {
            var manager = new ApiHubMcpSettings(root, claudeDir, codexHome);
            using var claudePreview = manager.PreviewClaude(SampleServers());
            manager.Apply(claudePreview);
            using var codexPreview = manager.PreviewCodex(SampleServers());
            manager.Apply(codexPreview);

            var claudePath = ClaudeMcpPath(claudeDir);
            var codexPath = Path.Combine(codexHome, "config.toml");
            Assert(File.Exists(claudePath) && File.Exists(codexPath), "Targets were not created");

            manager.RestoreClaude();
            manager.RestoreCodex();
            Assert(!File.Exists(claudePath), "Created .claude.json survived restore");
            Assert(!File.Exists(codexPath), "Created config.toml survived restore");
        }));
    }

    private static string ClaudeMcpPath(string claudeDir) => ApiHubMcpSettings.ResolveClaudeMcpPath(claudeDir);

    private static List<HubMcpServer> SampleServers() =>
    [
        new()
        {
            Name = "fs",
            Transport = "stdio",
            Command = "npx",
            Arguments = ["-y", "@modelcontextprotocol/server-filesystem", "D:\\Work"],
            Environment = new(StringComparer.Ordinal) { ["LOG_LEVEL"] = "info" },
            Enabled = true,
            SyncClaude = true,
            SyncCodex = true
        },
        new()
        {
            Name = "docs-http",
            Transport = "http",
            Url = "https://docs.example.invalid/mcp",
            Enabled = true,
            SyncClaude = true,
            SyncCodex = false
        },
        new()
        {
            Name = "codex-only",
            Transport = "sse",
            Url = "http://127.0.0.1:9090/sse",
            Enabled = true,
            SyncClaude = false,
            SyncCodex = true
        },
        new()
        {
            Name = "disabled-srv",
            Transport = "stdio",
            Command = "node",
            Enabled = false,
            SyncClaude = true,
            SyncCodex = true
        }
    ];

    private static void InTemp(Action<string, string, string> action)
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-mcp-" + Guid.NewGuid().ToString("N"));
        var root = Path.Combine(baseDir, "evidence");
        var claudeDir = Path.Combine(baseDir, "claude");
        var codexHome = Path.Combine(baseDir, "codex");
        try { action(root, claudeDir, codexHome); }
        finally
        {
            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
        }
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("invalid MCP operation was accepted");
    }

    private static void Equal<T>(T expected, T actual) => Assert(EqualityComparer<T>.Default.Equals(expected, actual), $"unexpected value: expected {expected}, got {actual}");
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
