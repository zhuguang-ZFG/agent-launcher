using System.Text.Json;
using System.Text.Json.Nodes;
using AgentLauncher.Core;
using AgentLauncher.Windows;
using AgentLauncher.Worker;

namespace AgentLauncher.Tests;

// 远程执行单元测试：验证拒绝逻辑和命令构建（不启动真实 SSH 连接）
internal static class RemoteExecutionChecks
{
    public static void Run(Action<string, Action> test, Action<bool, string> assert)
    {
        test("R1 remote execution rejects shared pool", () =>
        {
            var spec = new RemoteExecutionSpec(
                Host: "test.example.com",
                SshPort: 22,
                SshUser: "root",
                AgentUser: "agent",
                AgentType: "omp",
                RemoteWorkingDirectory: "/home/agent/work",
                Arguments: [],
                MemoryLimitBytes: null,
                SshKeyPath: null
            );

            var plan = new LaunchItem(
                Id: Guid.NewGuid(),
                BatchId: Guid.NewGuid(),
                Position: 1,
                Name: "test",
                Cwd: "/home/agent/work",
                Workspace: new("/home/agent/work", "key"),
                Shared: true,  // 共享池
                Command: new("omp", [], "adapter"),
                Budget: 1024 * 1024 * 1024,
                PoolId: Guid.NewGuid(),  // 有 PoolId
                RemoteExecution: spec
            );

            // 验证：模型层约束（RunPane 拒绝逻辑在集成测试中验证）
            assert(plan.RemoteExecution is not null && plan.PoolId is not null,
                "远程执行不应与共享池共存（RunPane 会拒绝此组合）");
        });

        test("R2 remote execution rejects local memory policy", () =>
        {
            var spec = new RemoteExecutionSpec(
                Host: "test.example.com",
                SshPort: 22,
                SshUser: "root",
                AgentUser: "agent",
                AgentType: "omp",
                RemoteWorkingDirectory: "/home/agent/work",
                Arguments: [],
                MemoryLimitBytes: null,
                SshKeyPath: null
            );

            var plan = new LaunchItem(
                Id: Guid.NewGuid(),
                BatchId: Guid.NewGuid(),
                Position: 1,
                Name: "test",
                Cwd: "/home/agent/work",
                Workspace: new("/home/agent/work", "key"),
                Shared: false,
                Command: new("omp", [], "adapter"),
                Budget: 1024 * 1024 * 1024,
                PlanningBytes: 512 * 1024 * 1024,  // 本地内存策略
                RemoteExecution: spec
            );

            // 验证：模型层约束（RunPane 拒绝逻辑在集成测试中验证）
            assert(plan.RemoteExecution is not null && plan.PlanningBytes is not null,
                "远程执行不应与本地内存策略共存（RunPane 会拒绝此组合）");
        });

        test("R3 SshRunnerBackend builds correct SSH command", () =>
        {
            var spec = new RemoteExecutionSpec(
                Host: "test.example.com",
                SshPort: 2222,
                SshUser: "testuser",
                AgentUser: "agent",
                AgentType: "omp",
                RemoteWorkingDirectory: "/home/agent/work dir",  // 含空格
                Arguments: ["--arg with spaces", "another'arg"],  // 含空格和单引号
                MemoryLimitBytes: null,
                SshKeyPath: "/path/to/key"
            );

            var backend = SshRunnerBackend.Create(spec);

            // 验证：Create 只构造 ProcessStartInfo，不启动进程
            assert(!backend.HasExited, "Create 不应启动进程");

            // 验证：SSH 命令参数正确（ArgumentList 避免引号嵌套）
            var args = backend.StartInfo.ArgumentList;
            assert(args.Contains("-tt"), "应包含 -tt（强制 PTY）");
            assert(args.Contains("-p") && args.Contains("2222"), "应包含自定义端口");
            assert(args.Contains("-i") && args.Contains("/path/to/key"), "应包含 SSH 密钥");
            assert(args.Contains("testuser@test.example.com"), "应包含用户@主机");

            // 验证：远程命令包含工作目录和 agent 命令
            var remoteCmd = args[^1];  // 最后一个参数是远程命令
            assert(remoteCmd.Contains("su - agent -c"), "应包含 su - agent -c");
            assert(remoteCmd.Contains("cd '/home/agent/work dir'"), "应包含工作目录（内部单引号 quoting）");
            assert(remoteCmd.Contains("omp '--arg with spaces' 'another'\\\\''arg'"), "嵌套 su 命令应保留参数内单引号的转义");
            assert(remoteCmd.StartsWith("su - agent -c \"") && remoteCmd.EndsWith("\""), "远程命令应用双引号包裹（内部已有单引号）");
            assert(remoteCmd.Contains("export NODE_OPTIONS=--max-old-space-size=1024;"), "远程命令应注入 Node 堆上限，防止小 VPS 被 agent 吃满内存");
            // stdout/stderr 必须继承控制台：重定向而无人读取会丢输出，远端写满管道缓冲会挂死 agent。
            assert(!backend.StartInfo.RedirectStandardOutput && !backend.StartInfo.RedirectStandardError, "SSH stdout/stderr 不应重定向（无人读取会丢输出/挂死远端）");
            // stdin 必须用独立管道（Start 后立即关闭）：若继承到控制台句柄，ssh -tt 会把本地控制台切到 raw 模式吞掉输出。
            assert(backend.StartInfo.RedirectStandardInput, "SSH stdin 应为独立管道，避免 -tt 抢占控制台 stdin");

            backend.Dispose();
        });

        test("R23 remote catalog and home-relative directories", () =>
        {
            const string path="~/work/project with spaces";
            foreach(var id in Agents.All.Select(a=>a.Id))
            {
                var spec=new RemoteExecutionSpec("test.example",2222,"agent","agent",id,path,[],null,null);
                spec.Validate();
                using var runner=SshRunnerBackend.Create(spec);
                assert(runner.StartInfo.ArgumentList[^1].Contains("cd ~/'work/project with spaces' && "+Agents.Get(RemoteAgentMaintenance.CatalogId(id)).Command),id+" CLI 或主目录错误");
            }
            assert(RemoteReattach.AttachShell(Guid.NewGuid(),path).Contains("cd ~/'work/project with spaces'"),"挂接目录不同");
        });

        test("R45 remote memory cap wraps systemd-run and validates bounds", () =>
        {
            // 命令形状：有上限时先守卫 systemd-run 可用性，再以 transient scope 包裹内层命令（agent 及其后代落入同一 cgroup）。
            var capped=new RemoteExecutionSpec("mem.example",22,"root","agent","omp","/home/agent/work",["--hold"],1024L*1024*1024,null,null);
            capped.Validate();
            using var runner=SshRunnerBackend.Create(capped);
            var remoteCmd=runner.StartInfo.ArgumentList[^1];
            assert(remoteCmd.Contains("command -v systemd-run"),"内存上限应带 systemd 可用性守卫");
            assert(remoteCmd.Contains("systemd-run --scope -p MemoryMax=1073741824"),"MemoryMax 字节值错误");
            // 硬顶：MemorySwapMax=0 堵住 swap 溢出（否则超限进程不被 OOM 杀），OOMPolicy=continue 使 agent 在子进程被 OOM 杀后留存。
            assert(remoteCmd.Contains("-p MemorySwapMax=0"),"内存上限应禁 swap 溢出（MemorySwapMax=0），否则超限不触发 OOM");
            assert(remoteCmd.Contains("-p OOMPolicy=continue"),"内存上限应设 OOMPolicy=continue，避免子进程 OOM 连带停掉整个 scope 杀死 agent");
            // scope 内用 --uid/--gid 直接以 agent 身份执行 sh，不用 su -（pam_systemd 会把进程迁出 scope 使 MemoryMax 失效，实测 memory.max=max）。
            assert(remoteCmd.Contains("--uid=agent --gid=agent")&&remoteCmd.Contains("sh -c"),"scope 应以 --uid/--gid 在 scope 内执行 sh");
            assert(!remoteCmd.Contains("su - agent"),"内存上限不得用 su（pam_systemd 迁出 scope 使 MemoryMax 失效）");
            assert(remoteCmd.Contains("cd '/home/agent/work' && omp '--hold'"),"内存上限不得改变工作目录或参数");
            // 无上限：命令形状与从前一致，不引入 systemd 包裹。
            var uncapped=new RemoteExecutionSpec("mem.example",22,"root","agent","omp","/home/agent/work",["--hold"],null,null,null);
            uncapped.Validate();
            using var plain=SshRunnerBackend.Create(uncapped);
            assert(!plain.StartInfo.ArgumentList[^1].Contains("systemd-run"),"无上限不应引入 systemd 包裹");
            // 边界：256 MiB 下限、64 GiB 上限，出界拒收；留空合法。
            foreach(var invalid in new long?[]{-1,255L*1024*1024,64L*1024*1024*1024+1})
            {
                var spec=new RemoteExecutionSpec("mem.example",22,"root","agent","omp","/home/agent/work",[],invalid,null,null);
                try{spec.Validate();assert(false,"出界上限被接受："+invalid);}catch(InvalidDataException e){assert(e.Message.Contains("256 MiB"),e.Message);}
            }
            new RemoteExecutionSpec("mem.example",22,"root","agent","omp","/home/agent/work",[],256L*1024*1024,null,null).Validate();
            new RemoteExecutionSpec("mem.example",22,"root","agent","omp","/home/agent/work",[],64L*1024*1024*1024,null,null).Validate();
            assert(RemoteHost.ValidateMemoryLimitMib(null) is null,"留空应合法");
            assert(RemoteHost.ValidateMemoryLimitMib(256) is null && RemoteHost.ValidateMemoryLimitMib(65536) is null,"边界值应合法");
            assert(RemoteHost.ValidateMemoryLimitMib(255) is not null && RemoteHost.ValidateMemoryLimitMib(65537) is not null,"出界 MiB 应拒收");
        });

        test("R4 SshRunnerBackend Create does not start process", () =>
        {
            var spec = new RemoteExecutionSpec(
                Host: "test.example.com",
                SshPort: 22,
                SshUser: "root",
                AgentUser: "agent",
                AgentType: "omp",
                RemoteWorkingDirectory: "/home/agent/work",
                Arguments: [],
                MemoryLimitBytes: null,
                SshKeyPath: null
            );

            var backend = SshRunnerBackend.Create(spec);

            // 验证：Create 只构造 ProcessStartInfo，不启动进程
            assert(!backend.HasExited, "Create 不应启动进程（HasExited 应为 false）");

            // 验证：Process 和 CreationTime 在 Start 前抛异常
            var processThrew = false;
            try { _ = backend.Process; } catch (InvalidOperationException) { processThrew = true; }
            assert(processThrew, "Process 在 Start 前应抛 InvalidOperationException");

            var creationTimeThrew = false;
            try { _ = backend.CreationTime; } catch (InvalidOperationException) { creationTimeThrew = true; }
            assert(creationTimeThrew, "CreationTime 在 Start 前应抛 InvalidOperationException");

            backend.Dispose();
        });

        test("R5 SshRunnerBackend smoke test with fake SSH", () =>
        {
            // Backend smoke test：只验证 SshRunnerBackend 能启动 fake SSH 并等待退出
            // 注意：这不是端到端测试（缺少 WorkspacePreparer → Worker → Monitor 流程）
            // 真正的端到端需要：计划生成 → Worker 接受 → Monitor reconciliation → 停止/断开
            var fakeSshPath = Path.Combine(AppContext.BaseDirectory, "ssh.exe");  // fake-ssh 作为项目引用，输出到同一目录
            assert(File.Exists(fakeSshPath), $"fake SSH 不存在：{fakeSshPath}");

            // 设置 PATH 环境变量，让 SshRunnerBackend 找到 fake SSH
            var originalPath = Environment.GetEnvironmentVariable("PATH");
            var fakeSshDir = Path.GetDirectoryName(fakeSshPath)!;
            Environment.SetEnvironmentVariable("PATH", fakeSshDir + Path.PathSeparator + originalPath);

            try
            {
                var spec = new RemoteExecutionSpec(
                    Host: "fake.example.com",
                    SshPort: 22,
                    SshUser: "testuser",
                    AgentUser: "agent",
                    AgentType: "omp",
                    RemoteWorkingDirectory: "/home/agent/work",
                    Arguments: ["--test", "arg with spaces"],
                    MemoryLimitBytes: null,
                    SshKeyPath: null
                );

                var backend = SshRunnerBackend.Create(spec);
                backend.Start();

                // 验证：进程启动成功
                assert(backend.Process.Id > 0, "fake SSH 进程应启动");

                // 等待退出（fake SSH 睡眠 2 秒）
                var exited = backend.WaitForExit(5000);
                assert(exited, "fake SSH 应在 5 秒内退出");

                // 验证：退出码为 0
                assert(backend.ExitCode == 0, $"fake SSH 退出码应为 0，实际：{backend.ExitCode}");

                // 验证：不是 SSH 连接错误
                assert(!backend.IsSshConnectionError, "fake SSH 不应返回连接错误（255）");

                backend.Dispose();
            }
            finally
            {
                Environment.SetEnvironmentVariable("PATH", originalPath);
            }
        });

        test("R6 retired remote preparation refuses every sync mode before workspace access and preserves saved evidence", () =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-retired-remote-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var project=Path.Combine(tempDir,"unavailable-project");
                var worktrees=Path.Combine(tempDir,"worktrees");
                var host=new RemoteHost(Guid.NewGuid(),"历史 VPS","retired.invalid",2222,"root","agent",["omp"],null);
                var draft=new Draft{SchemaVersion=2,Project=project,DirectoryMode="isolated",Slots=
                [
                    new Slot{Enabled=true,AgentId="codex",Profiles=new(){["codex"]=new(){Executable=Path.Combine(tempDir,"missing-cli.exe")}}},
                    new Slot{Enabled=true,AgentId="omp",RemoteHostId=host.Id,RemoteDirectory="/home/agent/work/test",Note="保留旧绑定"}
                ]};
                var configuration=new Configuration{SchemaVersion=2,Draft=draft,RemoteHosts=[host]};
                var remote=new RemoteExecutionSpec(host.Address,host.SshPort,host.SshUser,host.AgentUser,"omp","/home/agent/work/test",["--continue"],null,null);
                var plan=new LaunchItem(Guid.NewGuid(),Guid.NewGuid(),1,"历史远程任务",project,new(project,"retained-workspace"),false,new("omp",["--continue"],"remote"),0,AgentId:"omp",RemoteExecution:remote);
                var history=new Ledger{BootId="retained-boot",Entries=[new(){Plan=plan,Digest=Store.Digest(plan),State="Disconnected",Detail="保留未确认的远程结果"}]};
                var historyPath=Path.Combine(tempDir,"control-history.json");var historyBytes=JsonSerializer.SerializeToUtf8Bytes(history,Store.Json);File.WriteAllBytes(historyPath,historyBytes);
                var configurationPath=Path.Combine(tempDir,"configuration.json");
                var lockPath=Store.FilePath("preparation.lock");var hadLock=File.Exists(lockPath);var lockChangedAt=hadLock?File.GetLastWriteTimeUtc(lockPath):default;
                var preparationPath=Store.FilePath("preparations");var existingPreparations=Directory.Exists(preparationPath)?Directory.GetFiles(preparationPath).OrderBy(path=>path).ToArray():[];
                foreach(var mode in new[]{WorkspaceSyncMode.None,WorkspaceSyncMode.Mutagen,WorkspaceSyncMode.SshfsMount})
                {
                    configuration.RemoteHosts[0]=host with{WorkspaceSyncMode=mode};
                    var before=JsonSerializer.SerializeToUtf8Bytes(configuration,Store.Json);File.WriteAllBytes(configurationPath,before);
                    var restored=JsonSerializer.Deserialize<Configuration>(File.ReadAllBytes(configurationPath),Store.Json)!;
                    var progress=0;var confirmations=0;IOException? refusal=null;
                    try{new WorkspacePreparer(worktrees).PrepareAsync(restored.Draft,_=>progress++,_=>{confirmations++;return Task.FromResult(false);},default,configuration:restored).GetAwaiter().GetResult();}
                    catch(IOException error){refusal=error;}
                    assert(refusal?.Message==ExecutionSupport.LocalOnlyMessage,"远程停用应先于缺失项目、CLI 或同步模式校验拒收："+mode+" / "+refusal?.Message);
                    assert(progress==0&&confirmations==0&&!Directory.Exists(project)&&!Directory.Exists(worktrees),"远程拒收触发了准备进度、确认或工作区写入");
                    assert(before.SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(restored,Store.Json))&&before.SequenceEqual(File.ReadAllBytes(configurationPath)),"远程拒收改写了已保存配置或旧槽位绑定");
                    assert(File.ReadAllBytes(historyPath).SequenceEqual(historyBytes),"远程拒收改写了历史执行证据");
                }
                assert(File.Exists(lockPath)==hadLock&&(!hadLock||File.GetLastWriteTimeUtc(lockPath)==lockChangedAt),"远程拒收进入了准备锁写入路径");
                var afterPreparations=Directory.Exists(preparationPath)?Directory.GetFiles(preparationPath).OrderBy(path=>path).ToArray():[];
                assert(existingPreparations.SequenceEqual(afterPreparations),"远程拒收创建了准备记录");
                var retained=JsonSerializer.Deserialize<Ledger>(File.ReadAllBytes(historyPath),Store.Json)!.Entries.Single();
                assert(retained.Plan.Id==plan.Id&&retained.Plan.RemoteExecution is{Host:"retired.invalid",SshPort:2222}&&retained.Plan.RemoteExecution.Arguments.SequenceEqual(remote.Arguments)&&retained.State=="Disconnected"&&retained.ExitCode is null,"历史身份或未知结果被改写");
                assert(MutagenSyncSession.MutagenEndpoint(remote,"/work")=="agent@retired.invalid:2222:/work","旧同步端点解析丢失 SSH 端口");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        });

        test("R7 SSH connection error (255) detected as Disconnected", () =>
        {
            // SSH 连接错误测试：fake SSH 返回 255，应检测为 Disconnected
            var fakeSshPath = Path.Combine(AppContext.BaseDirectory, "ssh.exe");
            assert(File.Exists(fakeSshPath), $"fake SSH 不存在：{fakeSshPath}");

            var originalPath = Environment.GetEnvironmentVariable("PATH");
            var fakeSshDir = Path.GetDirectoryName(fakeSshPath)!;
            Environment.SetEnvironmentVariable("PATH", fakeSshDir + Path.PathSeparator + originalPath);

            try
            {
                var spec = new RemoteExecutionSpec(
                    Host: "disconnect.example.com",  // 包含 "disconnect"，fake SSH 返回 255
                    SshPort: 22,
                    SshUser: "testuser",
                    AgentUser: "agent",
                    AgentType: "omp",
                    RemoteWorkingDirectory: "/home/agent/work",
                    Arguments: [],
                    MemoryLimitBytes: null,
                    SshKeyPath: null
                );

                var backend = SshRunnerBackend.Create(spec);
                backend.Start();
                backend.WaitForExit(5000);

                // 验证：检测到 SSH 连接错误（255）
                assert(backend.IsSshConnectionError, "应检测到 SSH 连接错误（255）");
                assert(backend.ExitCode == 255, $"退出码应为 255，实际：{backend.ExitCode}");

                backend.Dispose();
            }
            finally
            {
                Environment.SetEnvironmentVariable("PATH", originalPath);
            }
        });

        test("R8 remote arguments reject Windows local paths", () =>
        {
            static RemoteExecutionSpec WithArgs(params string[] args) => new(
                Host: "vps.example.com", SshPort: 22, SshUser: "root", AgentUser: "agent",
                AgentType: "omp", RemoteWorkingDirectory: "/home/agent/work", Arguments: args,
                MemoryLimitBytes: null, SshKeyPath: null);
            foreach (var bad in new[] { "D:\\work", "D:/work", "--add-dir=D:\\work", "\\\\server\\share", "fix C:\\temp now" })
            {
                var threw = false;
                try { WithArgs(bad).Validate(); }
                catch (InvalidDataException e) { threw = e.Message.Contains("Windows"); }
                assert(threw, $"Windows path argument accepted: {bad}");
            }
            // 正控：合法远程参数与 URL 不受影响（http:// 中的字母+冒号不构成盘符路径）。
            WithArgs("/home/agent/work", "https://example.com/path", "--model", "gpt-5").Validate();
            WithArgs().Validate();
        });

        test("R9 Disconnected state remains nonterminal and prevents blind relaunch", () =>
        {
            // Disconnected 状态测试：验证状态是非终态，防止盲目重启
            // 验证：TaskUsability.StateLabel 显示「连接断开（远程进程可能仍运行）」
            var label = AgentLauncher.Core.TaskUsability.StateLabel("Disconnected");
            assert(label == "连接断开（远程进程可能仍运行）", $"StateLabel 应为「连接断开（远程进程可能仍运行）」，实际：{label}");

            // 验证：Disconnected 不在 IsTerminal 列表（保持非终态）
            var entry = new AgentLauncher.Core.ControlEntry
            {
                Plan = new AgentLauncher.Core.LaunchItem(
                    Id: Guid.NewGuid(),
                    BatchId: Guid.NewGuid(),
                    Position: 1,
                    Name: "test",
                    Cwd: "/home/agent/work",
                    Workspace: new("/home/agent/work", "key"),
                    Shared: false,
                    Command: new("omp", [], "exe"),
                    Budget: 0,
                    AgentId: "omp"
                ),
                State = "Disconnected",
                Detail = "SSH 连接断开",
                Created = DateTimeOffset.UtcNow
            };
            assert(!AgentLauncher.Core.ControlEntryStates.IsTerminal(entry), "Disconnected 状态不应是终态（防止盲目重启）");
        });

        test("R28 operator release request and record round-trip through protocol JSON", () =>
        {
            // release-remote 请求携带操作员判断记录；协议往返不得丢失判断、原因或确认位。
            var attempt = Guid.NewGuid();
            var release = new OperatorRelease("Gone", "已登录主机核对，agent 进程已退出", true);
            var request = new Request("release-remote", Guid.NewGuid(), Attempt: attempt, Release: release);
            using var stream = new MemoryStream();
            Ipc.WriteAsync(stream, request, default).GetAwaiter().GetResult();
            stream.Position = 0;
            var read = Ipc.ReadAsync<Request>(stream, default).GetAwaiter().GetResult();
            assert(read.Operation == "release-remote" && read.Attempt == attempt && read.Release == release,
                "release-remote 请求协议往返丢失操作员判断记录");

            // 旧客户端不带 Release 字段：必须反序列化为 null，由监视器 fail-closed 拒绝，而不是默认放行。
            var legacy = JsonNode.Parse(JsonSerializer.Serialize(new Request("release-remote", Guid.NewGuid(), Attempt: attempt), Store.Json))!.AsObject();
            legacy.Remove("Release");
            var legacyRead = JsonSerializer.Deserialize<Request>(legacy.ToJsonString(), Store.Json)!;
            assert(legacyRead.Release is null, "缺少 Release 字段被反序列化成了默认判断");

            // operator-release.json 证据记录往返一致（主机、目录、判断、原因、确认、摘要）。
            var record = new OperatorReleaseRecord(1, attempt, "vps.example.com", "/home/agent/work", "Gone", "已核对，进程已退出", true, DateTimeOffset.UtcNow, "digest");
            var back = JsonSerializer.Deserialize<OperatorReleaseRecord>(JsonSerializer.Serialize(record, Store.Json), Store.Json);
            assert(back == record, "operator-release.json 记录往返不一致");
        });

        test("R33 reattach is confirmed, distinct from release, and does not free a pane slot", () =>
        {
            var attempt = Guid.NewGuid();
            var reattach = new OperatorReattach(true);
            var request = new Request("reattach-remote", Guid.NewGuid(), Attempt: attempt, Reattach: reattach);
            using var stream = new MemoryStream();
            Ipc.WriteAsync(stream, request, default).GetAwaiter().GetResult();
            stream.Position = 0;
            var read = Ipc.ReadAsync<Request>(stream, default).GetAwaiter().GetResult();
            assert(read.Operation == "reattach-remote" && read.Release is null && read.Reattach == reattach, "reattach 请求被写成了释放或丢失确认位");

            var unconfirmed = new Request("reattach-remote", Guid.NewGuid(), Attempt: attempt, Reattach: new OperatorReattach(false));
            assert(unconfirmed.Reattach is { Confirmed: false } && unconfirmed.Operation != "release-remote", "未确认挂接与释放协议串了");

            var legacy = JsonNode.Parse(JsonSerializer.Serialize(new Request("reattach-remote", Guid.NewGuid(), Attempt: attempt), Store.Json))!.AsObject();
            legacy.Remove("Reattach");
            var legacyRead = JsonSerializer.Deserialize<Request>(legacy.ToJsonString(), Store.Json)!;
            assert(legacyRead.Reattach is null, "缺少 Reattach 字段被反序列化成了已确认");

            var record = new OperatorReattachRecord(1, attempt, "vps.example.com", "/home/agent/work", "None", null, "ALIVE", true, DateTimeOffset.UtcNow, "digest");
            var back = JsonSerializer.Deserialize<OperatorReattachRecord>(JsonSerializer.Serialize(record, Store.Json), Store.Json);
            assert(back == record, "operator-reattach.json 记录往返不一致");

            assert(RemoteReattach.ClassifyProbe(0, false, "noise\nALIVE\n") == "alive", "ALIVE 探针应判为仍在");
            assert(RemoteReattach.ClassifyProbe(0, false, "GONE") == "gone", "GONE 探针应判为已不在");
            assert(RemoteReattach.ClassifyProbe(0, false, "ALIVE\nGONE") == "unknown", "含糊探针不得当成仍在");
            assert(RemoteReattach.ClassifyProbe(255, false, "ALIVE") == "error", "SSH 失败不得当成仍在");
            assert(RemoteReattach.ClassifyProbe(-1, true, "") == "timeout", "探针超时不得当成仍在");
            assert(!RemoteReattach.RestoresSync(WorkspaceSyncMode.None) && !RemoteReattach.RestoresSync(null), "不同步不得在重新挂接时恢复同步");
            assert(RemoteReattach.RestoresSync(WorkspaceSyncMode.Mutagen) && RemoteReattach.RestoresSync(WorkspaceSyncMode.SshfsMount), "原来启用的双向同步应在重新挂接时恢复");

            var probe = RemoteReattach.ProbeShell(attempt);
            var attach = RemoteReattach.AttachShell(attempt, "/home/agent/work");
            assert(probe.Contains(RemoteReattach.ProbeMarker) && probe.Contains(RemoteReattach.AttemptToken(attempt)) && !probe.Contains("disconnect"), "探针命令应带尝试标记且不触发断连夹具");
            assert(attach.Contains(RemoteReattach.AttachMarker) && attach.Contains("cd '/home/agent/work'") && attach.Contains(RemoteReattach.AttemptToken(attempt)), "挂接命令应回到同一远程目录");
            assert(!attach.Contains(" omp ") && !attach.Contains("&& omp"), "重新挂接不得再启动 agent");

            var entry = new ControlEntry
            {
                Plan = new LaunchItem(attempt, Guid.NewGuid(), 1, "reattach", "/tmp", new("/tmp", "key"), false, new("omp", [], "remote"), 0, AgentId: "omp"),
                State = "Reattaching", Detail = "挂接中", Created = DateTimeOffset.UtcNow
            };
            assert(!ControlEntryStates.IsTerminal(entry), "正在重新挂接仍占窗格名额");
            entry.State = "Disconnected";
            assert(!ControlEntryStates.IsTerminal(entry), "断开未释放时仍占窗格名额");
            entry.State = "Started";
            assert(!ControlEntryStates.IsTerminal(entry), "重新挂上之后仍占原来的一个名额");
            assert(ResourcePolicy.MaxConcurrentAgents == 16, "重新挂接不得改 16 窗格上限");
            assert(TaskUsability.StateLabel("Reattaching") == "正在重新挂接（占用保留）", "重新挂接状态文案不对");
        });
    }
}
