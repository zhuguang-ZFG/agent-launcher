using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Hardware;
using AgentLauncher.Host.Processes;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Host.Transport;

namespace AgentLauncher.Host;

internal static class Program
{
    private static int Main(string[] args) => HostCommandBoundary.Run(() => RunCommand(args), Console.Error);

    private static int RunCommand(string[] args)
    {
        var version = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(Program).Assembly.GetName().Version?.ToString() ?? "unknown";
        if (args is ["--version"])
        {
            Console.WriteLine($"ChipDeck Host {version}");
            return 0;
        }
        if (args is ["--help"] or ["authority", "--help"] or ["bootstrap", "--help"])
        {
            Console.WriteLine("芯舟 Host：--version、--diagnostics、authority plan [--action provision|service-upgrade|repair|decommission]、authority status --operation-id <UUID>。");
            Console.WriteLine("authority discover --operation-id <UUID>：只读返回已认证固定服务 descriptor 与进程证据；不启动服务、不写记录。");
            Console.WriteLine("authority claim-root --operation-id <UUID> --root <已存在的绝对目录> --accept-root：经认证服务准入后，仅以当前用户在该根目录发布本地 owner 文件；不创建根目录、不写协调记录，也不声明就绪或可执行。");
            Console.WriteLine("authority apply --plan <文件> --plan-digest <SHA-256> --operation-id <UUID> --accept-plan；authority resume --plan-digest <SHA-256> --operation-id <UUID> --accept-plan。");
            Console.WriteLine("authority repair --plan <修复计划文件> --plan-digest <SHA-256> --operation-id <UUID> --accept-plan：只沿原 OperationId/原计划摘要继续已知安全预置阶段，不新建操作或重置 claim。");
            Console.WriteLine("authority root-drain status --operation-id <UUID> [--coordination-store <目录>]：仅从用户隔离存储定位存活 Host，经同用户认证管道读取原根停止记录中的子/写者回执；不停止、不重发、不写入固定存储。缺省存储时返回 unavailable/4。");
            Console.WriteLine("session attach --owner <.chipdeck-owner.json> --session-id <UUID> [--create] [--project-id <UUID>] [--target-id <UUID>]：经实际 Host 进程身份核验的同用户管道附着会话；不启动 workspace，不写第二会话存储。");
            Console.WriteLine("session state --owner <.chipdeck-owner.json> --session-id <UUID>：只读返回 sessionId/revision/phase；不写分页 artifact，可安全重复探测。");
            Console.WriteLine("session status --owner <.chipdeck-owner.json> --session-id <UUID> [--page-size <1..64>]：返回权威 SessionSnapshot；不创建会话、不启动回合、不改变阶段，但分页会持久化页 artifact。");
            Console.WriteLine("session list --owner <.chipdeck-owner.json>：只读枚举已存会话的 sessionId/phase；不创建会话。");
            Console.WriteLine("session prompt --owner <.chipdeck-owner.json> --session-id <UUID> --operation-id <UUID> --draft-id <UUID> --draft-revision <n> --prompt-file <abs>：经认证管道提交提示并返回终态回执；发送后失败为 SessionAttachUncertain（hostMayHaveMutated=true），须以 session state 核对。");
            Console.WriteLine("hardware parse --request <abs>：以包内固定 Node 与受控解析 worker 解析一条请求文件；输出单个 JSON 结果，worker 崩溃/超时/超限单独失败。");
            Console.WriteLine("start --root <abs> --operation-id <UUID> --node <abs> --node-digest <SHA-256> --runtime <abs> --manifest-digest <SHA-256>：固定协调存储就绪后绑定并持有该根 workspace，直到进程被中断（Ctrl+C）；未就绪时拒绝执行（退出 4）；--credential-id/--credential-provider/--credential-revision 三件套可选，绑定本根唯一可解析凭据。");
            Console.WriteLine("plan 和 status 只读，不创建目录、不启动服务、不请求提权。证据不足时列出阻塞项并退出 4。");
            Console.WriteLine("apply/resume/repair 仅可在已提权的管理员上下文中运行，不会自行请求 UAC；apply 只沿原 OperationId 建立原记录，重复 apply 只查询原回执；resume 不新建操作、不重置 claim、不改计划；repair 必须另行批准 action=repair 计划，并沿原 OperationId/原计划摘要继续已知安全阶段。");
            Console.WriteLine("bootstrap provision --plan-digest <SHA-256> [--operation-id <UUID>] --accept-machine-plan：仅在原用户交互上下文预览机器计划并经一次可见 UAC 调用固定 apply 辅助进程；拒绝授权返回 MachineProvisioningRequired 与操作 ID。无交互会话不弹窗。");
            Console.WriteLine("authority serve 仅供固定 Windows SCM 服务调用；服务生命周期就绪不表示根或资源准入已开放。");
            return 0;
        }
        if (args is ["authority", "discover", "--operation-id", var discoveryId])
        {
            if (!Guid.TryParseExact(discoveryId, "D", out var id) || id == Guid.Empty || id.ToString("D") != discoveryId)
            {
                Console.Error.WriteLine("操作 ID 必须是非空、小写的标准 UUID。");
                return 2;
            }
            var registry = Protocol.ContractRegistry.LoadEmbedded();
            var result = AuthorityManifestDiscovery.TryObserve(discoveryId, registry, version) ??
                AuthorityDiscovery.Observe(discoveryId, registry, version);
            Console.WriteLine(JsonSerializer.Serialize(result, AuthorityJson.Options));
            return result.ExitCode;
        }
        if (args is ["authority", "plan"] || args is ["authority", "plan", "--action", "provision" or "service-upgrade" or "repair" or "decommission"])
        {
            var result = AuthorityPlanning.Observe(args.Length == 2 ? "provision" : args[3],
                Protocol.ContractRegistry.LoadEmbedded(), version);
            Console.WriteLine(JsonSerializer.Serialize(result, AuthorityJson.Options));
            return result.Plan.Blockers.Length == 0 ? 0 : 4;
        }
        if (args is ["authority", "status", "--operation-id", var operationId])
        {
            if (!Guid.TryParseExact(operationId, "D", out var id) || id == Guid.Empty || id.ToString("D") != operationId)
            {
                Console.Error.WriteLine("操作 ID 必须是非空、小写的标准 UUID。");
                return 2;
            }
            var result = AuthorityStatus.Observe(operationId, Protocol.ContractRegistry.LoadEmbedded(), version);
            Console.WriteLine(JsonSerializer.Serialize(result, AuthorityJson.Options));
            return result.ExitCode;
        }
        if (args is ["authority", "claim-root", ..]) return RunClaimRoot(args, version);
        if (args is ["authority", "root-drain", "status", ..]) return RunRootDrainStatus(args, version);
        if (args is ["session", "attach", ..]) return RunSessionAttach(args, version);
        if (args is ["session", "state", ..]) return RunSessionState(args);
        if (args is ["session", "status", ..]) return RunSessionStatus(args);
        if (args is ["session", "list", ..]) return RunSessionList(args);
        if (args is ["session", "prompt", ..]) return RunSessionPrompt(args);
        if (args is ["hardware", "parse", ..]) return HardwareParseWorker.Run(args);
        if (args is ["authority", "apply" or "resume" or "repair", ..]) return RunApplyOrResume(args, version);
        if (args is ["bootstrap", "provision", ..]) return RunBootstrap(args, version);
        if (args is ["authority", "serve"]) return CoordinatorServiceRuntime.Run(version);
        if (args is ["--diagnostics"])
        {
            var store = FixedCoordinationStore.Diagnose();
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                component = "chipdeck-host",
                version,
                state = "not-ready",
                runtime = RuntimeInformation.FrameworkDescription,
                architecture = RuntimeInformation.ProcessArchitecture.ToString(),
                authorityReady = false,
                executionAvailable = false,
                coordinationStoreError = store.Error,
                coordinationStorePath = store.Path,
                coordinationStoreDetail = store.Detail,
                missing = new[] { "host-authority", "root-owner", "authenticated-transport", "durable-process-claims", "terminal-service" },
            }));
            return 0;
        }
        if (args is ["start", ..]) return HostStart.Run(args[1..], version);
        Console.Error.WriteLine("Host execution is unavailable. Use --version, --diagnostics or authority --help.");
        return 2;
    }

    private static int RunClaimRoot(string[] args, string version)
    {
        if (!AuthorityRootClaim.TryParse(args[2..], out var parsed, out var error))
        {
            Console.Error.WriteLine(error);
            return 2;
        }
        var registry = Protocol.ContractRegistry.LoadEmbedded();
        var discovery = AuthorityDiscovery.Observe(parsed!.OperationId, registry, version);
        var outcome = AuthorityRootClaim.Claim(parsed, discovery, registry, version);
        Console.WriteLine(outcome.Json);
        return outcome.ExitCode;
    }

    private static int RunSessionAttach(string[] args, string version)
    {
        string? ownerPath = null, sessionId = null, projectId = null, targetId = null;
        var create = false;
        for (var index = 2; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--owner" when ownerPath is null && index + 1 < args.Length:
                    ownerPath = args[++index];
                    break;
                case "--session-id" when sessionId is null && index + 1 < args.Length:
                    sessionId = args[++index];
                    break;
                case "--create" when !create:
                    create = true;
                    break;
                case "--project-id" when projectId is null && index + 1 < args.Length:
                    projectId = args[++index];
                    break;
                case "--target-id" when targetId is null && index + 1 < args.Length:
                    targetId = args[++index];
                    break;
                default:
                    Console.Error.WriteLine("未知、重复或缺少取值的选项：" + args[index]);
                    return 2;
            }
        }
        if (ownerPath is null || !Path.IsPathFullyQualified(ownerPath))
        {
            Console.Error.WriteLine("--owner 必须是绝对路径。");
            return 2;
        }
        if (!CanonicalUuid(sessionId) || (projectId is not null && !CanonicalUuid(projectId)) ||
            (targetId is not null && !CanonicalUuid(targetId)))
        {
            Console.Error.WriteLine("会话、工程和目标 ID 必须是非空、小写的标准 UUID。");
            return 2;
        }
        try
        {
            var result = SessionAttachClient.AttachAsync(ownerPath, sessionId!, create, projectId, targetId,
                Protocol.ContractRegistry.LoadEmbedded(), TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            Console.WriteLine(JsonSerializer.Serialize(new { result }, AuthorityJson.Options));
            return 0;
        }
        catch (ContractError error)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                error = error.Code,
                hostMayHaveMutated = error.HostMayHaveMutated,
            }, AuthorityJson.Options));
            return 1;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                error = "HostAuthorityUnavailable",
                hostMayHaveMutated = false,
            }, AuthorityJson.Options));
            return 1;
        }
    }

    private static int RunSessionState(string[] args)
    {
        string? ownerPath = null, sessionId = null;
        for (var index = 2; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--owner" when ownerPath is null && index + 1 < args.Length:
                    ownerPath = args[++index];
                    break;
                case "--session-id" when sessionId is null && index + 1 < args.Length:
                    sessionId = args[++index];
                    break;
                default:
                    Console.Error.WriteLine("未知、重复或缺少取值的选项：" + args[index]);
                    return 2;
            }
        }
        if (ownerPath is null || !Path.IsPathFullyQualified(ownerPath))
        {
            Console.Error.WriteLine("--owner 必须是绝对路径。");
            return 2;
        }
        if (!CanonicalUuid(sessionId))
        {
            Console.Error.WriteLine("会话 ID 必须是非空、小写的标准 UUID。");
            return 2;
        }
        try
        {
            var result = SessionAttachClient.StateAsync(ownerPath, sessionId!,
                Protocol.ContractRegistry.LoadEmbedded(), TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            Console.WriteLine(JsonSerializer.Serialize(new { result }, AuthorityJson.Options));
            return 0;
        }
        catch (ContractError error)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                error = error.Code,
                hostMayHaveMutated = false,
            }, AuthorityJson.Options));
            return 1;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                error = "HostAuthorityUnavailable",
                hostMayHaveMutated = false,
            }, AuthorityJson.Options));
            return 1;
        }
    }

    private static int RunSessionList(string[] args)
    {
        string? ownerPath = null;
        for (var index = 2; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--owner" when ownerPath is null && index + 1 < args.Length:
                    ownerPath = args[++index];
                    break;
                default:
                    Console.Error.WriteLine("未知、重复或缺少取值的选项：" + args[index]);
                    return 2;
            }
        }
        if (ownerPath is null || !Path.IsPathFullyQualified(ownerPath))
        {
            Console.Error.WriteLine("--owner 必须是绝对路径。");
            return 2;
        }
        try
        {
            var result = SessionAttachClient.ListAsync(ownerPath,
                Protocol.ContractRegistry.LoadEmbedded(), TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            Console.WriteLine(JsonSerializer.Serialize(new { result }, AuthorityJson.Options));
            return 0;
        }
        catch (ContractError error)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                error = error.Code,
                hostMayHaveMutated = false,
            }, AuthorityJson.Options));
            return 1;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                error = "HostAuthorityUnavailable",
                hostMayHaveMutated = false,
            }, AuthorityJson.Options));
            return 1;
        }
    }

    private static int RunSessionPrompt(string[] args)
    {
        string? ownerPath = null, sessionId = null, operationId = null, draftId = null, promptFile = null;
        long? draftRevision = null;
        for (var index = 2; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--owner" when ownerPath is null && index + 1 < args.Length:
                    ownerPath = args[++index];
                    break;
                case "--session-id" when sessionId is null && index + 1 < args.Length:
                    sessionId = args[++index];
                    break;
                case "--operation-id" when operationId is null && index + 1 < args.Length:
                    operationId = args[++index];
                    break;
                case "--draft-id" when draftId is null && index + 1 < args.Length:
                    draftId = args[++index];
                    break;
                case "--draft-revision" when draftRevision is null && index + 1 < args.Length:
                    if (!long.TryParse(args[++index], out var parsed) || parsed < 0)
                    {
                        Console.Error.WriteLine("--draft-revision 必须是非负整数。");
                        return 2;
                    }
                    draftRevision = parsed;
                    break;
                case "--prompt-file" when promptFile is null && index + 1 < args.Length:
                    promptFile = args[++index];
                    break;
                default:
                    Console.Error.WriteLine("未知、重复或缺少取值的选项：" + args[index]);
                    return 2;
            }
        }
        if (ownerPath is null || !Path.IsPathFullyQualified(ownerPath)
            || promptFile is null || !Path.IsPathFullyQualified(promptFile))
        {
            Console.Error.WriteLine("--owner 与 --prompt-file 必须是绝对路径。");
            return 2;
        }
        if (!CanonicalUuid(sessionId) || !CanonicalUuid(operationId) || !CanonicalUuid(draftId) || draftRevision is null)
        {
            Console.Error.WriteLine("会话、操作与草稿 ID 必须是非空、小写的标准 UUID，--draft-revision 必填。");
            return 2;
        }
        string prompt;
        try
        {
            // Bounded read: 1 Mi chars is at most 4 MiB of UTF-8; reject beyond
            // that bound during the read instead of allocating an unbounded file.
            const int promptByteCap = 4 * 1048576 + 1;
            using var stream = File.OpenRead(promptFile);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            var tooLarge = false;
            while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
            {
                if (buffer.Length + read > promptByteCap) { tooLarge = true; break; }
                buffer.Write(chunk, 0, read);
            }
            if (tooLarge)
            {
                Console.Error.WriteLine("提示文件超过 4 MiB 字节上限。");
                return 2;
            }
            prompt = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(buffer.ToArray());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or DecoderFallbackException)
        {
            Console.Error.WriteLine("无法读取提示文件（须为有效 UTF-8）：" + promptFile);
            return 2;
        }
        if (prompt.Length is 0 or > 1048576)
        {
            Console.Error.WriteLine("提示长度须为 1..1048576 字符。");
            return 2;
        }
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prompt))).ToLowerInvariant();
        try
        {
            var result = SessionAttachClient.PromptAsync(ownerPath, sessionId!, operationId!, prompt, draftId!,
                draftRevision.Value, digest, Protocol.ContractRegistry.LoadEmbedded(),
                TimeSpan.FromMinutes(10)).GetAwaiter().GetResult();
            Console.WriteLine(JsonSerializer.Serialize(new { result }, AuthorityJson.Options));
            return 0;
        }
        catch (ContractError error)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                error = error.Code,
                hostMayHaveMutated = error.HostMayHaveMutated,
            }, AuthorityJson.Options));
            return 1;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                error = "HostAuthorityUnavailable",
                hostMayHaveMutated = false,
            }, AuthorityJson.Options));
            return 1;
        }
    }

    private static int RunSessionStatus(string[] args)
    {
        string? ownerPath = null, sessionId = null;
        int? pageSize = null;
        for (var index = 2; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--owner" when ownerPath is null && index + 1 < args.Length:
                    ownerPath = args[++index];
                    break;
                case "--session-id" when sessionId is null && index + 1 < args.Length:
                    sessionId = args[++index];
                    break;
                case "--page-size" when pageSize is null && index + 1 < args.Length:
                    if (!int.TryParse(args[++index], out var parsed) || parsed < 1 || parsed > 64)
                    {
                        Console.Error.WriteLine("--page-size 必须是 1 到 64 的整数。");
                        return 2;
                    }
                    pageSize = parsed;
                    break;
                default:
                    Console.Error.WriteLine("未知、重复或缺少取值的选项：" + args[index]);
                    return 2;
            }
        }
        if (ownerPath is null || !Path.IsPathFullyQualified(ownerPath))
        {
            Console.Error.WriteLine("--owner 必须是绝对路径。");
            return 2;
        }
        if (!CanonicalUuid(sessionId))
        {
            Console.Error.WriteLine("会话 ID 必须是非空、小写的标准 UUID。");
            return 2;
        }
        try
        {
            var result = SessionAttachClient.SnapshotAsync(ownerPath, sessionId!, pageSize,
                Protocol.ContractRegistry.LoadEmbedded(), TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            Console.WriteLine(JsonSerializer.Serialize(new { result }, AuthorityJson.Options));
            return 0;
        }
        catch (ContractError error)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                error = error.Code,
                hostMayHaveMutated = false,
            }, AuthorityJson.Options));
            return 1;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                error = "HostAuthorityUnavailable",
                hostMayHaveMutated = false,
            }, AuthorityJson.Options));
            return 1;
        }
    }

    private static bool CanonicalUuid(string? value) =>
        value is not null && Guid.TryParseExact(value, "D", out var parsed) && parsed != Guid.Empty &&
        parsed.ToString("D") == value;

    private static int RunRootDrainStatus(string[] args, string version)
    {
        string? operationId = null, coordinationStore = null;
        for (var index = 3; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--operation-id" when operationId is null && index + 1 < args.Length:
                    operationId = args[++index];
                    break;
                case "--coordination-store" when coordinationStore is null && index + 1 < args.Length:
                    coordinationStore = args[++index];
                    break;
                default:
                    Console.Error.WriteLine("未知、重复或缺少取值的选项：" + args[index]);
                    return 2;
            }
        }
        if (!AuthorityApply.IsCanonicalOperationId(operationId))
        {
            Console.Error.WriteLine("操作 ID 必须是非空、小写的标准 UUID。");
            return 2;
        }
        var result = RootDrainStatus.Observe(operationId!, coordinationStore, Protocol.ContractRegistry.LoadEmbedded(), version);
        Console.WriteLine(JsonSerializer.Serialize(result, AuthorityJson.Options));
        return result.ExitCode;
    }

    private static int RunApplyOrResume(string[] args, string version)
    {
        var resume = args[1] == "resume";
        var repair = args[1] == "repair";
        string? planPath = null, planDigest = null, operationId = null;
        var acceptPlan = false;
        for (var index = 2; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--accept-plan" when !acceptPlan:
                    acceptPlan = true;
                    break;
                case "--plan" when !resume && planPath is null && index + 1 < args.Length:
                    planPath = args[++index];
                    break;
                case "--plan-digest" when planDigest is null && index + 1 < args.Length:
                    planDigest = args[++index];
                    break;
                case "--operation-id" when operationId is null && index + 1 < args.Length:
                    operationId = args[++index];
                    break;
                default:
                    Console.Error.WriteLine("未知、重复或缺少取值的选项：" + args[index]);
                    return 2;
            }
        }
        if (!acceptPlan)
        {
            Console.Error.WriteLine("apply/resume/repair 需要显式 --accept-plan，确认使用已审阅的冻结计划。");
            return 2;
        }
        if (!AuthorityApply.IsCanonicalOperationId(operationId))
        {
            Console.Error.WriteLine("操作 ID 必须是非空、小写的标准 UUID。");
            return 2;
        }
        if (!AuthorityApply.IsSha256(planDigest))
        {
            Console.Error.WriteLine("计划摘要必须是 64 位小写十六进制 SHA-256。");
            return 2;
        }
        AuthorityPlanResult? plan = null;
        if (!resume)
        {
            if (planPath is null)
            {
                Console.Error.WriteLine("apply/repair 需要 --plan <冻结计划文件>。");
                return 2;
            }
            try
            {
                var file = new FileInfo(planPath);
                if (!file.Exists || file.Length is 0 or > AuthorityJson.MaxBytes)
                {
                    Console.Error.WriteLine("计划文件不存在或超出 64 KiB 读取上限。");
                    return 2;
                }
                plan = AuthorityJson.Read<AuthorityPlanResult>(File.ReadAllBytes(planPath));
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Console.Error.WriteLine("计划文件无法按计划契约读取：" + error.Message);
                return 2;
            }
        }
        var registry = Protocol.ContractRegistry.LoadEmbedded();
        var result = repair
            ? AuthorityApply.Repair(plan!, operationId!, planDigest!, registry, version)
            : resume
                ? AuthorityApply.Resume(operationId!, planDigest!, registry, version)
                : AuthorityApply.Apply(plan!, operationId!, planDigest!, registry, version);
        Console.WriteLine(JsonSerializer.Serialize(result, AuthorityJson.Options));
        return result.ExitCode;
    }

    private static int RunBootstrap(string[] args, string version)
    {
        string? planDigest = null, operationId = null;
        var consent = false;
        for (var index = 2; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--help" when index == 2 && args.Length == 3:
                    Console.WriteLine("bootstrap provision --plan-digest <SHA-256> [--operation-id <UUID>] --accept-machine-plan");
                    Console.WriteLine("在已预览机器计划并明确同意后，经一次可见 UAC 调用固定 authority apply 辅助进程；拒绝授权返回 MachineProvisioningRequired。");
                    return 0;
                case "--accept-machine-plan" when !consent:
                    consent = true;
                    break;
                case "--plan-digest" when planDigest is null && index + 1 < args.Length:
                    planDigest = args[++index];
                    break;
                case "--operation-id" when operationId is null && index + 1 < args.Length:
                    operationId = args[++index];
                    break;
                default:
                    Console.Error.WriteLine("未知、重复或缺少取值的选项：" + args[index]);
                    return 2;
            }
        }
        operationId ??= Guid.NewGuid().ToString("D");
        var registry = Protocol.ContractRegistry.LoadEmbedded();
        var result = BootstrapProvisioning.Provision(operationId, planDigest, consent,
            BootstrapProvisioning.ProductionHooks(registry, version));
        Console.WriteLine(JsonSerializer.Serialize(result, AuthorityJson.Options));
        return result.ExitCode;
    }
}
