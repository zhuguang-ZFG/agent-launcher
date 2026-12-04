using System.Text.Json.Nodes;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class AgentWorkbenchMcpChecks
{
    public static void Run(Action<string, Action> test)
    {
        test("MCP01 exposes all 21 workbench and cleaner tools with valid JSON schemas", () =>
        {
            var tools = WorkbenchAgentBridge.GetToolDefinitions();
            Assert(tools.Count == 21, $"expected 21 tools, got {tools.Count}");
            foreach (var t in tools)
            {
                Assert(!string.IsNullOrWhiteSpace(t.Name), "tool name required");
                Assert(!string.IsNullOrWhiteSpace(t.Description), "tool description required");
                Assert(t.InputSchema["type"]?.GetValue<string>() == "object", $"schema type must be object for {t.Name}");
            }
        });

        test("MCP02 stdio JSON-RPC server handles initialize, notification, tools/list and tools/call", () =>
        {
            var input = string.Join("\n",
            [
                """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""",
                """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
                """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
                """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"workbench_protocol_parse_hex","arguments":{"hexInput":"01 03 00 00 00 0A C5 CD","endianness":"BigEndian","checkTrailingModbusCrc":true}}}""",
                """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"workbench_embedded_crash_analyze","arguments":{"logText":"HardFault_Handler at PC=0x08001234"}}}""",
                """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"workbench_dev_redact_text","arguments":{"text":"Bearer sk-secret-1234567890"}}}""",
                """{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"workbench_learning_prompt","arguments":{"topic":"Modbus CRC16","mode":"socratic"}}}""",
                """{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"nonexistent_tool","arguments":{}}}"""
            ]);

            using var reader = new StringReader(input);
            using var writer = new StringWriter();
            var exit = WorkbenchAgentBridge.RunMcpStdioServer(reader, writer);
            Assert(exit == 0, $"expected exit 0, got {exit}");

            var lines = writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert(lines.Length == 7, $"expected 7 responses (notification produces none), got {lines.Length}");

            var initResp = JsonNode.Parse(lines[0])!.AsObject();
            Assert(initResp["result"]?["serverInfo"]?["name"]?.GetValue<string>() == "agent-launcher-workbench", "serverInfo name mismatch");

            var listResp = JsonNode.Parse(lines[1])!.AsObject();
            var toolArray = listResp["result"]?["tools"]?.AsArray();
            Assert(toolArray is not null && toolArray.Count == 21, "tools/list count mismatch");

            var hexResp = JsonNode.Parse(lines[2])!.AsObject();
            Assert(hexResp["result"]?["isError"]?.GetValue<bool>() == false, "hex tool should succeed");
            var hexText = hexResp["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? "";
            Assert(hexText.Contains("true", StringComparison.OrdinalIgnoreCase), "Modbus CRC should validate true");

            var crashResp = JsonNode.Parse(lines[3])!.AsObject();
            var crashText = crashResp["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? "";
            Assert(crashText.Contains("HardFault", StringComparison.OrdinalIgnoreCase), "crash tool should extract HardFault");

            var redactResp = JsonNode.Parse(lines[4])!.AsObject();
            var redactText = redactResp["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? "";
            Assert(!redactText.Contains("sk-secret-1234567890", StringComparison.Ordinal), "redacted output must not expose secret");

            var learnResp = JsonNode.Parse(lines[5])!.AsObject();
            Assert(learnResp["result"]?["isError"]?.GetValue<bool>() == false, "learning tool should succeed");

            var unknownResp = JsonNode.Parse(lines[6])!.AsObject();
            Assert(unknownResp["result"]?["isError"]?.GetValue<bool>() == true, "unknown tool should return isError=true");
        });

        test("MCP04 category filters cannot select update caches, installers or offline build caches", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-mcp-cleaning-" + Guid.NewGuid().ToString("N"));
            var temp = Path.Combine(root, "temp");
            var update = Path.Combine(root, "update");
            var dev = Path.Combine(root, "packages");
            var downloads = Path.Combine(root, "downloads");
            var files = new[] { Path.Combine(temp, "old.log"), Path.Combine(update, "update.bin"), Path.Combine(dev, "cached", "package.bin"), Path.Combine(downloads, "installer.zip") };
            var old = DateTime.UtcNow.AddDays(-20);
            try
            {
                foreach (var path in files)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllBytes(path, new byte[16]);
                    File.SetLastWriteTimeUtc(path, old);
                }
                Directory.SetLastWriteTimeUtc(Path.Combine(dev, "cached"), old);
                var scan = SystemDeepCleanerService.ScanDeep(new DeepCleanScanOptions
                {
                    TempRoots = [temp], CrashDumpRoots = [], WindowsUpdateRoots = [update], ThumbnailCacheRoots = [],
                    DevCacheRoots = [dev], BrowserCacheRoots = [], LargeFileRoots = [downloads], EmptyDirRoots = [],
                    LargeFileThresholdBytes = 1, MinAgeDays = 7
                });
                Assert(scan.Candidates.Count == 4, "Fixture did not exercise all four cleanup categories");
                foreach (var candidate in scan.Candidates) candidate.Selected = true;
                var unsafeOnly = SystemDeepCleanerService.ExecuteDefaultDeepClean(scan, ["WindowsUpdateCache", "LargeInstallers", "DevPackageCache"], dryRun: false);
                Assert(unsafeOnly.DeletedFiles == 0 && files.All(File.Exists), "Agent category filter authorized a scan-default-unselected path");
                var narrowed = SystemDeepCleanerService.ExecuteDefaultDeepClean(scan, ["SystemTemp", "WindowsUpdateCache", "LargeInstallers", "DevPackageCache"], dryRun: false);
                Assert(narrowed.DeletedFiles == 1 && !File.Exists(files[0]) && files.Skip(1).All(File.Exists), "Category filter failed to preserve the scanner's original safe selection");
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        });

        test("MCP04 execution refuses a zero age threshold before scanning", () =>
        {
            var (ok, _) = WorkbenchAgentBridge.ExecuteTool("workbench_deep_clean_execute", new JsonObject { ["minAgeDays"] = 0, ["dryRun"] = false });
            Assert(!ok, "Agent execution accepted a zero age threshold");
        });

        test("MCP04 execution refuses a real delete before scanning", () =>
        {
            var (ok, text) = WorkbenchAgentBridge.ExecuteTool("workbench_deep_clean_execute", new JsonObject { ["dryRun"] = false });
            Assert(!ok && text.Contains("不能直接删除", StringComparison.Ordinal), "Agent execution deleted or accepted a non-preview cleanup");
        });

        test("MCP03 cleaner dryRun, proxy parse and MCP config snippet work end-to-end", () =>
        {
            var (okProxy, proxyText) = WorkbenchAgentBridge.ExecuteTool("workbench_proxy_parse", new JsonObject
            {
                ["content"] = "ss://YWVzLTI1Ni1nY206cGFzcw@1.2.3.4:8388#DemoNode"
            });
            Assert(okProxy && proxyText.Contains("DemoNode", StringComparison.Ordinal), "proxy parse failed");

            var snippet = WorkbenchAgentBridge.BuildMcpClientConfigSnippet(@"C:\Tools\AgentLauncher.Worker.exe");
            Assert(snippet.Contains("agent-launcher-workbench", StringComparison.Ordinal) && snippet.Contains("\"mcp\"", StringComparison.Ordinal), "MCP snippet invalid");

            var (okSm2, sm2Text) = WorkbenchAgentBridge.ExecuteTool("workbench_learning_sm2_schedule", new JsonObject
            {
                ["topic"] = "DMA",
                ["question"] = "HT vs TC?",
                ["answer"] = "Half vs Full",
                ["grade"] = "Good"
            });
            Assert(okSm2 && sm2Text.Contains("\"intervalDays\": 1", StringComparison.Ordinal), "SM-2 schedule failed");

            var tempHosts = Path.Combine(Path.GetTempPath(), $"AgentLauncher-tests-hosts-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempHosts);
            var secretHosts = Path.Combine(tempHosts, "secrets.txt");
            File.WriteAllText(secretHosts, "SECRET-HOSTS-MARKER\n");
            try
            {
                var (okHosts, hostsPreview) = WorkbenchAgentBridge.ExecuteTool("workbench_hosts_preview", new JsonObject
                {
                    ["hostsPath"] = secretHosts,
                    ["groupName"] = "dev",
                    ["entries"] = new JsonArray { new JsonObject { ["ip"] = "127.0.0.1", ["host"] = "dev.local" } }
                });
                Assert(!okHosts && !hostsPreview.Contains("SECRET-HOSTS-MARKER", StringComparison.Ordinal), "agent hosts preview leaked or accepted an arbitrary file");
            }
            finally
            {
                if (Directory.Exists(tempHosts)) Directory.Delete(tempHosts, recursive: true);
            }

            var (okBaud, baudText) = WorkbenchAgentBridge.ExecuteTool("workbench_serial_send_read", new JsonObject
            {
                ["portName"] = "COM200",
                ["baudRate"] = 1199,
                ["command"] = "AT"
            });
            Assert(!okBaud && baudText.Contains("波特率", StringComparison.Ordinal) && !baudText.Contains("无法打开串口", StringComparison.Ordinal), "agent serial open skipped baud validation");
            var (okSerial, serialText) = WorkbenchAgentBridge.ExecuteTool("workbench_serial_send_read", new JsonObject
            {
                ["portName"] = "COM200",
                ["baudRate"] = 115200,
                ["command"] = new string('A', Win32SerialSession.MaxSendBytes)
            });
            Assert(!okSerial && serialText.Contains("字节", StringComparison.Ordinal) && !serialText.Contains("无法打开串口", StringComparison.Ordinal), "agent serial send accepted an oversized command");
        });
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
