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
        new("workbench_deep_clean_scan", "深度扫描系统临时文件、崩溃转储、更新缓存、缩略图、开发包缓存与浏览器缓存（严格保护 Cookies/登录态/.git/源码）。",
            Schema(new JsonObject
            {
                ["minAgeDays"] = Prop("integer", "最小文件陈旧天数，默认 7"),
                ["largeFileThresholdMb"] = Prop("integer", "大安装包阈值(MB)，默认 100")
            })),
        new("workbench_deep_clean_execute", "只预演扫描默认勾选的清理项，不删除文件。dryRun 必须省略或为 true；真实删除只能在工程工具箱里逐项核对并确认。categories 只缩小预演范围，不会选中更新缓存、安装包或开发包缓存。最小陈旧天数为 7。",
            Schema(new JsonObject
            {
                ["dryRun"] = Prop("boolean", "只能为 true 或省略。传 false 会被拒绝，Agent 不能删除文件"),
                ["categories"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "可选，仅过滤扫描默认勾选分类（如 SystemTemp、BrowserCache），不能授权其他分类" },
                ["minAgeDays"] = new JsonObject { ["type"] = "integer", ["description"] = "最小文件陈旧天数，默认 7，不能低于 7", ["minimum"] = 7, ["maximum"] = 3650 }
            })),
        new("workbench_security_audit", "执行系统安全卫生体检：物理内存占用评估、开机自启动项可疑脚本检测、临时目录运行进程审计。",
            Schema(new JsonObject())),
        new("workbench_embedded_ports", "扫描本机串口设备（COM 口及设备提示）。",
            Schema(new JsonObject())),
        new("workbench_embedded_toolchains", "检测本机 STM32 / ESP32 烧录与调试工具链（OpenOCD、STM32CubeProgrammer、esptool 等）。",
            Schema(new JsonObject())),
        new("workbench_embedded_crash_analyze", "从嵌入式串口日志提取 HardFault / Guru Meditation / Backtrace 崩溃关键帧。",
            Schema(new JsonObject { ["logText"] = Prop("string", "串口崩溃日志原文") }, ["logText"])),
        new("workbench_schematic_parse", "解析 KiCad (.kicad_sch)、立创 EDA (.json)、Eagle (.sch) 或 BOM (.csv) 电路图并输出 Markdown 引脚图。",
            Schema(new JsonObject { ["filePath"] = Prop("string", "电路图或 BOM 文件绝对路径") }, ["filePath"])),
        new("workbench_protocol_parse_hex", "解析嵌入式 Hex 协议帧，计算 Modbus CRC16 / IEEE CRC32 并按大小端解码 UInt16。",
            Schema(new JsonObject
            {
                ["hexInput"] = Prop("string", "十六进制字节串，如 '01 03 00 00 00 0A C5 CD'"),
                ["endianness"] = Prop("string", "BigEndian 或 LittleEndian，默认 BigEndian"),
                ["checkTrailingModbusCrc"] = Prop("boolean", "是否校验末尾两字节 Modbus CRC16，默认 true")
            }, ["hexInput"])),
        new("workbench_proxy_parse", "离线解析 Clash YAML、Base64 订阅或 ss/vmess/vless/trojan/hysteria2 节点链接。",
            Schema(new JsonObject { ["content"] = Prop("string", "订阅文本或节点链接") }, ["content"])),
        new("workbench_proxy_discover_kernels", "探测本机 PATH 中的 mihomo / sing-box 代理内核。",
            Schema(new JsonObject())),
        new("workbench_dev_doctor", "运行开发环境健康体检 (Doctor)，检查 git、dotnet、node、python 等工具链。",
            Schema(new JsonObject())),
        new("workbench_dev_listening_ports", "查询本机活跃 TCP/UDP 监听端口与对应进程 PID/名称。",
            Schema(new JsonObject { ["limit"] = Prop("integer", "返回最大条数，默认 50") })),
        new("workbench_dev_redact_text", "对包含 API Key、Bearer Token 或本机路径的敏感文本进行脱敏。",
            Schema(new JsonObject { ["text"] = Prop("string", "待脱敏文本") }, ["text"])),
        new("workbench_git_tech_stack", "探测指定项目目录的语言、框架、构建工具及 Git Worktree 列表。",
            Schema(new JsonObject { ["directory"] = Prop("string", "项目目录绝对路径") }, ["directory"])),
        new("workbench_context_capsule", "为指定项目打包结构化上下文胶囊（Markdown），便于跨 Agent 接力。",
            Schema(new JsonObject
            {
                ["projectDirectory"] = Prop("string", "项目目录绝对路径"),
                ["includeGitSummary"] = Prop("boolean", "是否包含 Git 摘要，默认 true")
            }, ["projectDirectory"])),
        new("workbench_learning_prompt", "生成苏格拉底 / 测验 / 分步引导学习 Prompt。",
            Schema(new JsonObject
            {
                ["topic"] = Prop("string", "学习主题"),
                ["mode"] = Prop("string", "模式：socratic、quiz 或 guided，默认 socratic")
            }, ["topic"])),
        new("workbench_apihub_status", "查询本地 API Hub 网关、公益站账号、上游与客户端配置的安全摘要（绝不输出密钥或 Cookie）。",
            Schema(new JsonObject())),
        new("workbench_apihub_check_in_summary", "汇总各公益站账号今日签到状态、最早签到时间与需重登状态（绝不输出凭证）。",
            Schema(new JsonObject())),
        new("workbench_serial_send_read", "打开指定 COM 串口、可选发送指令并读取响应与崩溃高亮，完成后自动释放串口。",
            Schema(new JsonObject
            {
                ["portName"] = Prop("string", "串口号，如 COM3"),
                ["baudRate"] = Prop("integer", "波特率，默认 115200"),
                ["command"] = Prop("string", "可选，发送的文本指令"),
                ["readWindowMs"] = Prop("integer", "等待读取窗口(ms)，默认 500")
            }, ["portName"])),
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
            }, ["groupName", "entries"])),
        new("workbench_learning_sm2_schedule", "按 SM-2 间隔重复算法计算学习闪卡的下次复习时间与难度系数。",
            Schema(new JsonObject
            {
                ["topic"] = Prop("string", "主题"),
                ["question"] = Prop("string", "问题"),
                ["answer"] = Prop("string", "答案"),
                ["grade"] = Prop("string", "评分：Again、Hard、Good 或 Easy"),
                ["intervalDays"] = Prop("integer", "当前间隔天数，默认 0"),
                ["easeFactor"] = Prop("number", "当前难度系数，默认 2.5"),
                ["repetitions"] = Prop("integer", "当前重复次数，默认 0")
            }, ["topic", "question", "answer", "grade"]))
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
                case "workbench_deep_clean_scan":
                {
                    var minAgeDays = GetInt(args, "minAgeDays", 7);
                    var thresholdMb = GetInt(args, "largeFileThresholdMb", 100);
                    var scan = SystemDeepCleanerService.ScanDeep(new DeepCleanScanOptions
                    {
                        MinAgeDays = minAgeDays,
                        LargeFileThresholdBytes = Math.Max(1L, thresholdMb) * 1024L * 1024L
                    });
                    var summary = new
                    {
                        scan.ScannedAt,
                        scan.TotalBytes,
                        scan.SelectedBytes,
                        CandidateCount = scan.Candidates.Count,
                        Candidates = scan.Candidates.Take(60).Select(c => new
                        {
                            c.Id,
                            Category = c.Category.ToString(),
                            c.Title,
                            c.Path,
                            c.EstimatedBytes,
                            c.FileCount,
                            c.Selected,
                            c.RiskNote
                        })
                    };
                    return (true, JsonSerializer.Serialize(summary, PrettyJsonOpts));
                }
                case "workbench_deep_clean_execute":
                {
                    if (!GetBool(args, "dryRun", true))
                        throw new InvalidDataException("Agent 不能直接删除文件。请在工程工具箱中逐项核对并确认。");
                    var dryRun = true;
                    var minAgeDays = GetInt(args, "minAgeDays", 7);
                    if (minAgeDays is < 7 or > 3650) throw new InvalidDataException("Agent 清理的文件陈旧天数必须在 7 到 3650 之间。");
                    HashSet<string>? categoryFilter = null;
                    if (args?["categories"] is JsonArray catArr && catArr.Count > 0)
                    {
                        categoryFilter = new HashSet<string>(
                            catArr.Select(x => x?.GetValue<string>() ?? "").Where(s => s.Length > 0),
                            StringComparer.OrdinalIgnoreCase);
                    }
                    var scan = SystemDeepCleanerService.ScanDeep(new DeepCleanScanOptions { MinAgeDays = minAgeDays });
                    var report = SystemDeepCleanerService.ExecuteDefaultDeepClean(scan, categoryFilter, dryRun);
                    return (true, JsonSerializer.Serialize(report, PrettyJsonOpts));
                }
                case "workbench_security_audit":
                {
                    var audit = SystemDeepCleanerService.RunSecurityHygieneAudit();
                    return (true, JsonSerializer.Serialize(audit, PrettyJsonOpts));
                }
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
                case "workbench_schematic_parse":
                {
                    var filePath = RequireString(args, "filePath");
                    var summary = SchematicParser.ParseFile(filePath);
                    return (true, summary.ToHardwarePinoutMarkdown());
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
                case "workbench_proxy_parse":
                {
                    var content = RequireString(args, "content");
                    var nodes = ProxySubscriptionParser.Parse(content);
                    return (true, JsonSerializer.Serialize(nodes, PrettyJsonOpts));
                }
                case "workbench_proxy_discover_kernels":
                    return (true, JsonSerializer.Serialize(SystemOpsService.DiscoverProxyKernels(), PrettyJsonOpts));
                case "workbench_dev_doctor":
                    return (true, JsonSerializer.Serialize(DevToolboxService.RunEnvironmentDoctor(), PrettyJsonOpts));
                case "workbench_dev_listening_ports":
                {
                    var limit = Math.Clamp(GetInt(args, "limit", 50), 1, 200);
                    var ports = DevToolboxService.GetListeningPorts().Take(limit).ToArray();
                    return (true, JsonSerializer.Serialize(ports, PrettyJsonOpts));
                }
                case "workbench_dev_redact_text":
                {
                    var text = RequireString(args, "text");
                    var redacted = SensitiveTextRedactor.Redact(text);
                    return (true, JsonSerializer.Serialize(redacted, PrettyJsonOpts));
                }
                case "workbench_git_tech_stack":
                {
                    var dir = RequireString(args, "directory");
                    var stack = GitWorkspaceService.DetectTechStack(dir);
                    IReadOnlyList<GitWorktreeEntry> worktrees = [];
                    string? worktreeNote = null;
                    try { worktrees = GitWorkspaceService.ListWorktrees(dir); }
                    catch (Exception ex) when (ex is not OutOfMemoryException) { worktreeNote = ex.Message; }
                    return (true, JsonSerializer.Serialize(new { stack, worktrees, worktreeNote }, PrettyJsonOpts));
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
                case "workbench_learning_prompt":
                {
                    var topic = RequireString(args, "topic");
                    var mode = GetString(args, "mode", "socratic");
                    return (true, LearningCenterManager.BuildStudyPrompt(topic, mode));
                }
                case "workbench_apihub_status":
                {
                    var state = new ApiHubStore(Store.Root).Load();
                    var safeSummary = new
                    {
                        AccountCount = state.Accounts.Count,
                        Accounts = state.Accounts.Select(a => new { a.Name, a.BaseUrl, a.Enabled, a.EarliestCheckInHour, a.RequireReloginBeforeCheckIn, a.LastStatus }),
                        LocalGateway = new
                        {
                            state.LocalGateway.Port,
                            UpstreamCount = state.LocalGateway.Upstreams.Count,
                            Upstreams = state.LocalGateway.Upstreams.Select(u => new { u.Name, u.Protocol, u.BaseUrl, u.Enabled, ModelCount = u.Models.Count })
                        },
                        ClientProfileCount = state.ClientProfiles.Count,
                        ClientProfiles = state.ClientProfiles.Select(c => new { c.Name, Source = c.UseLocalGateway ? "local-gateway" : c.BaseUrl, c.Model })
                    };
                    return (true, JsonSerializer.Serialize(safeSummary, PrettyJsonOpts));
                }
                case "workbench_apihub_check_in_summary":
                {
                    var state = new ApiHubStore(Store.Root).Load();
                    var summary = ApiHubAccountAggregator.Summarize(state.Accounts);
                    return (true, JsonSerializer.Serialize(summary, PrettyJsonOpts));
                }
                case "workbench_serial_send_read":
                {
                    var portName = RequireString(args, "portName");
                    var baudRate = GetInt(args, "baudRate", 115200);
                    var command = args?["command"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(command))
                    {
                        var payload = command.EndsWith('\n') ? command : command + "\r\n";
                        if (Encoding.UTF8.GetByteCount(payload) > Win32SerialSession.MaxSendBytes)
                            throw new InvalidDataException($"串口单次发送不能超过 {Win32SerialSession.MaxSendBytes} 字节。");
                    }
                    var waitMs = Math.Clamp(GetInt(args, "readWindowMs", 500), 50, 3000);
                    var received = new List<SerialLineEntry>();
                    using var session = new Win32SerialSession(new SerialPortConfig { PortName = portName, BaudRate = baudRate });
                    session.LineReceived += entry => { lock (received) received.Add(entry); };
                    session.Open();
                    if (!string.IsNullOrEmpty(command))
                        session.SendTextAsync(command).GetAwaiter().GetResult();
                    Thread.Sleep(waitMs);
                    SerialLineEntry[] snapshot;
                    lock (received) snapshot = [.. received];
                    var crashes = Win32SerialSession.ExtractRecentCrashLines(snapshot);
                    return (true, JsonSerializer.Serialize(new { Port = session.Config.PortName, BaudRate = baudRate, Lines = snapshot, CrashHighlights = crashes }, PrettyJsonOpts));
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
                case "workbench_learning_sm2_schedule":
                {
                    var topic = RequireString(args, "topic");
                    var question = RequireString(args, "question");
                    var answer = RequireString(args, "answer");
                    var gradeText = RequireString(args, "grade");
                    if (!Enum.TryParse<LearningReviewGrade>(gradeText, ignoreCase: true, out var grade))
                        throw new ArgumentException($"无效评分: {gradeText}");
                    var card = new LearningFlashcard
                    {
                        Topic = topic,
                        Question = question,
                        Answer = answer,
                        IntervalDays = GetInt(args, "intervalDays", 0),
                        EaseFactor = args?["easeFactor"] is JsonValue ev && ev.TryGetValue<double>(out var ef) ? ef : 2.5,
                        Repetitions = GetInt(args, "repetitions", 0)
                    };
                    var next = LearningCenterManager.ScheduleNextReview(card, grade, DateTimeOffset.UtcNow);
                    return (true, JsonSerializer.Serialize(next, PrettyJsonOpts));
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
