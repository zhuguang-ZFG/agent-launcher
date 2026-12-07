using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public static class WorkbenchAgentBridge
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly JsonSerializerOptions PrettyJsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public sealed record ToolDefinition(string Name, string Description, JsonObject InputSchema);

    public static IReadOnlyList<ToolDefinition> GetToolDefinitions() =>
    [
        new("workbench_embedded_ports", "扫描本机串口设备（COM 口及设备提示）。",
            Schema(new JsonObject())),
        new("workbench_embedded_toolchains", "检测本机 STM32 / ESP32 烧录与调试工具链（OpenOCD、STM32CubeProgrammer、esptool 等）。",
            Schema(new JsonObject())),
        new("workbench_embedded_crash_analyze", "从嵌入式串口日志提取 HardFault / Guru Meditation / Backtrace 崩溃关键帧。",
            Schema(new JsonObject { ["logText"] = Prop("string", "串口崩溃日志原文") }, ["logText"])),
        new("workbench_protocol_parse_hex", "解析嵌入式 Hex 协议帧，计算 Modbus CRC16 / IEEE CRC32 并按大小端解码 UInt16。",
            Schema(new JsonObject
            {
                ["hexInput"] = Prop("string", "十六进制字节串，如 '01 03 00 00 00 0A C5 CD'"),
                ["endianness"] = Prop("string", "BigEndian 或 LittleEndian，默认 BigEndian"),
                ["checkTrailingModbusCrc"] = Prop("boolean", "是否校验末尾两字节 Modbus CRC16，默认 true")
            }, ["hexInput"])),
        new("workbench_dev_redact_text", "对包含 API Key、Bearer Token 或本机路径的敏感文本进行脱敏。",
            Schema(new JsonObject { ["text"] = Prop("string", "待脱敏文本") }, ["text"])),
        new("workbench_context_capsule", "为指定项目打包结构化上下文胶囊（Markdown），便于跨 Agent 接力。",
            Schema(new JsonObject
            {
                ["projectDirectory"] = Prop("string", "项目目录绝对路径"),
                ["includeGitSummary"] = Prop("boolean", "是否包含 Git 摘要，默认 true")
            }, ["projectDirectory"])),
        new("workbench_hosts_preview", "预览系统 Hosts 文件的分组映射（仅生成预览文本，不修改文件，也不能读取其他路径）。",
            Schema(new JsonObject
            {
                ["hostsPath"] = Prop("string", "可选。省略或填写系统 Hosts 路径；其他路径会被拒绝"),
                ["groupName"] = Prop("string", "分组名称"),
                ["entries"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["ip"] = Prop("string", "IP 地址"),
                            ["host"] = Prop("string", "域名")
                        }
                    },
                    ["description"] = "IP 与域名映射列表"
                }
            }, ["groupName", "entries"]))
    ];

    public static int RunMcpStdioServer(TextReader? input = null, TextWriter? output = null)
    {
        input ??= Console.In;
        output ??= Console.Out;
        while (input.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var response = HandleJsonRpcLine(line);
            if (response is not null)
            {
                output.WriteLine(response);
                output.Flush();
            }
        }
        return 0;
    }

    public static int RunCliToolCommand(string[] args)
    {
        if (args.Length < 2 || args[1] is "list" or "--list")
        {
            var list = GetToolDefinitions().Select(t => new { t.Name, t.Description });
            Console.WriteLine(JsonSerializer.Serialize(list, PrettyJsonOpts));
            return 0;
        }

        var toolName = args[1];
        JsonObject? arguments = null;
        if (args.Length >= 3)
        {
            var rawJson = string.Join(" ", args.Skip(2));
            arguments = JsonNode.Parse(rawJson)?.AsObject();
        }

        var (ok, resultText) = ExecuteTool(toolName, arguments);
        Console.WriteLine(resultText);
        return ok ? 0 : 1;
    }

    public static string? HandleJsonRpcLine(string line)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(line);
        }
        catch (JsonException ex)
        {
            return SerializeRpcError(null, -32700, $"Parse error: {ex.Message}");
        }

        if (root is not JsonObject req)
            return SerializeRpcError(null, -32600, "Invalid Request");

        var idNode = req["id"]?.DeepClone();
        var method = req["method"]?.GetValue<string>() ?? "";
        var paramsObj = req["params"] as JsonObject;

        // Notifications without id should not produce a response
        if (idNode is null && method.StartsWith("notifications/", StringComparison.Ordinal))
            return null;

        try
        {
            switch (method)
            {
                case "initialize":
                {
                    var result = new JsonObject
                    {
                        ["protocolVersion"] = "2024-11-05",
                        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                        ["serverInfo"] = new JsonObject
                        {
                            ["name"] = "agent-launcher-workbench",
                            ["version"] = "1.0.0"
                        }
                    };
                    return SerializeRpcResult(idNode, result);
                }
                case "ping":
                    return SerializeRpcResult(idNode, new JsonObject());
                case "tools/list":
                {
                    var arr = new JsonArray();
                    foreach (var tool in GetToolDefinitions())
                    {
                        arr.Add(new JsonObject
                        {
                            ["name"] = tool.Name,
                            ["description"] = tool.Description,
                            ["inputSchema"] = tool.InputSchema.DeepClone()
                        });
                    }
                    return SerializeRpcResult(idNode, new JsonObject { ["tools"] = arr });
                }
                case "tools/call":
                {
                    var name = paramsObj?["name"]?.GetValue<string>() ?? "";
                    var toolArgs = paramsObj?["arguments"] as JsonObject;
                    var (ok, text) = ExecuteTool(name, toolArgs);
                    var content = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "text",
                            ["text"] = text
                        }
                    };
                    return SerializeRpcResult(idNode, new JsonObject
                    {
                        ["content"] = content,
                        ["isError"] = !ok
                    });
                }
                default:
                    return idNode is null ? null : SerializeRpcError(idNode, -32601, $"Method not found: {method}");
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return idNode is null ? null : SerializeRpcError(idNode, -32603, ex.Message);
        }
    }

    public static (bool Ok, string Text) ExecuteTool(string name, JsonObject? args)
    {
        try
        {
            switch (name)
            {
                case "workbench_embedded_ports":
                    return (true, JsonSerializer.Serialize(EmbeddedProbeAndFlasher.ListSerialPorts(), PrettyJsonOpts));
                case "workbench_embedded_toolchains":
                    return (true, JsonSerializer.Serialize(EmbeddedProbeAndFlasher.DetectToolchains(), PrettyJsonOpts));
                case "workbench_embedded_crash_analyze":
                {
                    var logText = RequireString(args, "logText");
                    var hits = EmbeddedProbeAndFlasher.ExtractCrashHighlights(logText);
                    return (true, JsonSerializer.Serialize(new { HitCount = hits.Count, Highlights = hits }, PrettyJsonOpts));
                }
                case "workbench_protocol_parse_hex":
                {
                    var hexInput = RequireString(args, "hexInput");
                    var endianText = GetString(args, "endianness", "BigEndian");
                    var endian = endianText.Equals("LittleEndian", StringComparison.OrdinalIgnoreCase)
                        ? FrameEndianness.LittleEndian
                        : FrameEndianness.BigEndian;
                    var checkCrc = GetBool(args, "checkTrailingModbusCrc", true);
                    var parsed = ProtocolFrameService.ParseHexFrame(hexInput, endian, checkCrc);
                    return (true, JsonSerializer.Serialize(parsed, PrettyJsonOpts));
                }
                case "workbench_dev_redact_text":
                {
                    var text = RequireString(args, "text");
                    var redacted = SensitiveTextRedactor.Redact(text);
                    return (true, JsonSerializer.Serialize(redacted, PrettyJsonOpts));
                }
                case "workbench_context_capsule":
                {
                    var dir = RequireString(args, "projectDirectory");
                    var includeGit = GetBool(args, "includeGitSummary", true);
                    var capsule = ContextCapsuleService.BuildCapsule(new ContextCapsuleRequest
                    {
                        ProjectDirectory = dir,
                        IncludeGitSummary = includeGit
                    });
                    return (true, capsule.Markdown);
                }
                case "workbench_hosts_preview":
                {
                    var groupName = RequireString(args, "groupName");
                    var entriesNode = args?["entries"] as JsonArray ?? throw new ArgumentException("缺少必需参数: entries");
                    var entries = entriesNode
                        .Select(e => new HostMappingEntry(
                            e?["ip"]?.GetValue<string>() ?? "",
                            e?["host"]?.GetValue<string>() ?? ""))
                        .ToArray();
                    var systemHosts = SystemOpsService.SystemHostsFilePath;
                    var requested = GetString(args, "hostsPath", "");
                    if (requested.Length > 0 && !IsSystemHostsPath(requested, systemHosts))
                        throw new InvalidDataException("Agent 只能预览系统 Hosts 文件，不能读取其他路径。");
                    var preview = SystemOpsService.PreviewHostsGroup(systemHosts, groupName, entries);
                    return (true, preview);
                }
                default:
                    return (false, $"未知工具：{name}");
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return (false, $"工具执行失败 ({name}): {ex.Message}");
        }
    }

    public static string BuildMcpClientConfigSnippet(string? workerExecutablePath = null)
    {
        var exe = string.IsNullOrWhiteSpace(workerExecutablePath)
            ? Path.Combine(AppContext.BaseDirectory, "AgentLauncher.Worker.exe")
            : workerExecutablePath;
        var snippet = new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["agent-launcher-workbench"] = new
                {
                    command = exe,
                    args = new[] { "mcp" }
                }
            }
        };
        return JsonSerializer.Serialize(snippet, PrettyJsonOpts);
    }

    private static JsonObject Schema(JsonObject properties, string[]? required = null)
    {
        var obj = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties
        };
        if (required is { Length: > 0 })
        {
            var reqArr = new JsonArray();
            foreach (var r in required) reqArr.Add(r);
            obj["required"] = reqArr;
        }
        return obj;
    }

    private static JsonObject Prop(string type, string description) => new()
    {
        ["type"] = type,
        ["description"] = description
    };

    private static bool IsSystemHostsPath(string requested, string systemHosts)
    {
        if (!Path.IsPathFullyQualified(requested))
            return false;
        try
        {
            return string.Equals(Path.GetFullPath(requested), Path.GetFullPath(systemHosts), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static string RequireString(JsonObject? args, string key)
    {
        var val = args?[key]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(val))
            throw new ArgumentException($"缺少必需参数: {key}");
        return val;
    }

    private static string GetString(JsonObject? args, string key, string fallback)
        => args?[key]?.GetValue<string>() is { Length: > 0 } val ? val : fallback;

    private static int GetInt(JsonObject? args, string key, int fallback)
    {
        if (args?[key] is not JsonValue v) return fallback;
        return v.TryGetValue<int>(out var n) ? n : fallback;
    }

    private static bool GetBool(JsonObject? args, string key, bool fallback)
    {
        if (args?[key] is not JsonValue v) return fallback;
        return v.TryGetValue<bool>(out var b) ? b : fallback;
    }

    private static string SerializeRpcResult(JsonNode? id, JsonObject result) => new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["result"] = result
    }.ToJsonString(JsonOpts);

    private static string SerializeRpcError(JsonNode? id, int code, string message) => new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["message"] = message
        }
    }.ToJsonString(JsonOpts);
}
