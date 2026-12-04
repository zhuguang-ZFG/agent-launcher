using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

internal sealed record SecurityCommand(string Executable, string[] Arguments, string? Input = null);
internal sealed record SecurityCommandResult(int ExitCode, string Output, string Error);

/// <summary>Only fixed Defender and NetSecurity operations cross this OS boundary.</summary>
public sealed class SecurityCenterService
{
    private const string RulePrefix = "AgentLauncher.Security.";
    public static TimeSpan FirewallPreviewLifetime => TimeSpan.FromMinutes(10);
    private readonly Func<SecurityCommand, IProgress<string>?, CancellationToken, Task<SecurityCommandResult>> run;
    private readonly Func<bool> isAdministrator;
    private readonly Func<string> defenderExecutable;
    private readonly string recordsRoot;
    private static readonly SemaphoreSlim ScanGate = new(1, 1);
    private readonly SemaphoreSlim firewallGate = new(1, 1);
    private readonly object scanState = new();
    private (string Executable, Task<SecurityCommandResult> Completion)? activeScan;
    private TaskCompletionSource? cancelDrain;
    internal Action<string>? FaultInjector { get; set; }

    public SecurityCenterService() : this(RunProcessAsync, IsAdministrator, FindDefenderExecutable,
        Path.Combine(Store.Root, "security-center")) { }

    internal SecurityCenterService(Func<SecurityCommand, IProgress<string>?, CancellationToken, Task<SecurityCommandResult>> run,
        Func<bool> isAdministrator, Func<string> defenderExecutable, string recordsRoot)
    {
        this.run = run; this.isAdministrator = isAdministrator; this.defenderExecutable = defenderExecutable;
        this.recordsRoot = Path.GetFullPath(recordsRoot);
    }

    public static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public async Task<SecurityCenterSnapshot> ReadSnapshotAsync(CancellationToken cancellationToken = default)
    {
        var json = await QueryAsync(SnapshotScript, null, cancellationToken);
        return JsonSerializer.Deserialize<SecurityCenterSnapshot>(json, Store.Json)
            ?? throw new InvalidDataException("系统没有返回安全状态。");
    }

    public async Task<string> ReadQuarantineAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        var result = await run(new(defenderExecutable(), ["-Restore", "-ListAll"]), null, timeout.Token);
        EnsureSuccess(result, "读取隔离列表");
        return string.IsNullOrWhiteSpace(result.Output) ? "Defender 未返回隔离列表内容。" : RedactOutput(result.Output.Trim());
    }

    public async Task<SecurityScanRecord> ScanAsync(SecurityScanKind kind, string? target, IProgress<string>? progress = null)
    {
        if (!Enum.IsDefined(kind)) throw new ArgumentException("扫描类型无效。");
        var fullTarget = kind == SecurityScanKind.Custom ? ValidateExistingPath(target, executable: false) : "";
        if (!await ScanGate.WaitAsync(0).ConfigureAwait(false))
            throw new InvalidOperationException("安全中心已有扫描或取消命令未结束，请等待后再启动。");
        try
        {
            var executable = defenderExecutable();
            var args = kind == SecurityScanKind.Quick ? new[] { "-Scan", "-ScanType", "1" }
                : new[] { "-Scan", "-ScanType", "3", "-File", fullTarget, "-DisableRemediation" };
            var startedAt = DateTimeOffset.UtcNow;
            progress?.Report("正在启动 Defender 扫描；Defender 不提供可靠的百分比。\n");
            // Killing this client is not proof that the engine stopped. Cancellation uses its documented command.
            var command = run(new(executable, args), progress, CancellationToken.None);
            lock (scanState) activeScan = (executable, command);
            SecurityCommandResult result;
            Task? cancellation;
            DateTimeOffset finishedAt;
            try { result = await command.ConfigureAwait(false); }
            finally
            {
                finishedAt = DateTimeOffset.UtcNow;
                lock (scanState)
                {
                    activeScan = null;
                    cancellation = cancelDrain?.Task;
                }
                // Defender cancellation is not targeted at a PID. Do not let it overlap the next owned scan.
                if (cancellation is not null) await cancellation.ConfigureAwait(false);
            }
            var outcome = cancellation is not null ? SecurityScanOutcome.FinishedAfterCancelRequest
                : result.ExitCode == 0 ? SecurityScanOutcome.Completed : SecurityScanOutcome.NeedsAttention;
            var summary = cancellation is not null ? "已尝试请求取消，本次扫描进程已结束；请核对输出，不能据此认定扫描完整或取消生效。"
                : result.ExitCode == 0 ? "Defender 报告扫描完成；可能未发现威胁或已按系统策略处理，请核对检测记录。"
                : $"Defender 返回 {result.ExitCode}，扫描错误或威胁仍需处理。请查看输出及 Windows 安全中心。";
            var record = new SecurityScanRecord(Guid.NewGuid(), kind, RedactOutput(fullTarget), startedAt, finishedAt,
                result.ExitCode, outcome, RedactOutput(result.Output + (result.Error.Length == 0 ? "" : "\n" + result.Error)), summary);
            await Task.Run(() => SaveRecord("scan-" + record.Id.ToString("N") + ".json", record)).ConfigureAwait(false);
            return record;
        }
        finally
        {
            lock (scanState) cancelDrain = null;
            ScanGate.Release();
        }
    }

    public async Task<string> CancelScanAsync()
    {
        string executable;
        TaskCompletionSource drained;
        lock (scanState)
        {
            if (activeScan is not { } active || active.Completion.IsCompleted)
                throw new InvalidOperationException("本窗口没有正在执行的扫描。");
            if (cancelDrain is not null) throw new InvalidOperationException("本次扫描已请求取消，请等待结果。");
            executable = active.Executable;
            cancelDrain = drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var result = await run(new(executable, ["-Scan", "-Cancel"]), null, timeout.Token).ConfigureAwait(false);
            EnsureSuccess(result, "请求取消扫描");
            return "Defender 已返回取消命令结果；不能据此认定扫描已取消。\n" + RedactOutput(result.Output);
        }
        finally { drained.SetResult(); }
    }

    public IReadOnlyList<SecurityScanRecord> ReadScanHistory()
    {
        if (!Directory.Exists(recordsRoot)) return [];
        RejectReparseAncestors(recordsRoot);
        return Directory.EnumerateFiles(recordsRoot, "scan-*.json").OrderByDescending(File.GetLastWriteTimeUtc).Take(100)
            .Select(path => { RejectReparseAncestors(path); return Store.Read<SecurityScanRecord>(path) ?? throw new InvalidDataException("扫描记录为空：" + Path.GetFileName(path)); })
            .ToArray();
    }

    public IReadOnlyList<SecurityFirewallReceipt> ReadFirewallHistory()
    {
        if (!Directory.Exists(recordsRoot)) return [];
        RejectReparseAncestors(recordsRoot);
        return Directory.EnumerateFiles(recordsRoot, "firewall-*.json").OrderByDescending(File.GetLastWriteTimeUtc).Take(100)
            .Select(path => { RejectReparseAncestors(path); return Store.Read<SecurityFirewallReceipt>(path) ?? throw new InvalidDataException("防火墙回执为空：" + Path.GetFileName(path)); })
            .ToArray();
    }

    public async Task<SecurityFirewallPlan> PreviewEnableProfileAsync(string profile, CancellationToken cancellationToken = default)
    {
        ValidateProfile(profile, allowAny: false);
        var state = await ReadTargetAsync("Profile", profile, cancellationToken);
        using var document = JsonDocument.Parse(state);
        if (document.RootElement.GetProperty("Enabled").GetString() == "True") throw new InvalidOperationException("本地防火墙配置已开启。实际生效状态请查看概览。");
        return new(Guid.NewGuid(), DateTimeOffset.UtcNow, SecurityFirewallChange.EnableProfile, profile, state, null,
            $"开启 {profile} 的本地防火墙配置。执行前核对原状态并保存回滚记录；域策略可能影响实际生效状态。");
    }

    public async Task<SecurityFirewallPlan> PreviewAddRuleAsync(string program, string direction, string action, string profile,
        CancellationToken cancellationToken = default)
    {
        var fullPath = ValidateExistingPath(program, executable: true);
        ValidateRuleValues(direction, action, profile);
        var name = RulePrefix + Guid.NewGuid().ToString("N");
        var rule = new SecurityFirewallRule(name, "AgentLauncher · " + Path.GetFileName(fullPath), fullPath, direction, action, profile, "True");
        var state = await ReadTargetAsync("Rule", name, cancellationToken);
        return new(Guid.NewGuid(), DateTimeOffset.UtcNow, SecurityFirewallChange.AddApplicationRule, name, state, rule,
            $"新增应用规则：{fullPath}\n方向：{direction}；操作：{action}；配置：{profile}；协议/地址/端口：任意。\n仅此可执行文件受影响，保存回滚记录后执行。");
    }

    public async Task<SecurityFirewallPlan> PreviewRemoveRuleAsync(string name, CancellationToken cancellationToken = default)
    {
        ValidateRuleName(name);
        var state = await ReadTargetAsync("Rule", name, cancellationToken);
        var rule = ParseRuleState(state) ?? throw new InvalidOperationException("规则已不存在，请刷新。");
        return new(Guid.NewGuid(), DateTimeOffset.UtcNow, SecurityFirewallChange.RemoveApplicationRule, name, state, rule,
            $"删除本工具创建的应用规则：{rule.DisplayName}\n{rule.Program}\n方向：{rule.Direction}；操作：{rule.Action}；配置：{rule.Profile}。保存原状态后执行，可回滚。");
    }

    public async Task<SecurityFirewallReceipt> ExecuteFirewallPlanAsync(SecurityFirewallPlan plan)
    {
        ValidatePlan(plan);
        if (plan.Change == SecurityFirewallChange.AddApplicationRule) ValidateExistingPath(plan.Rule!.Program, executable: true);
        if (!isAdministrator()) throw new UnauthorizedAccessException("修改防火墙需要管理员权限。请使用“以管理员身份打开”，再生成预览。");
        if (DateTimeOffset.UtcNow - plan.CreatedAt >= FirewallPreviewLifetime) throw new InvalidOperationException("预览已超过 10 分钟，请重新生成。");
        if (!await firewallGate.WaitAsync(0)) throw new InvalidOperationException("另一项防火墙操作尚未结束。");
        try
        {
            var receipt = new SecurityFirewallReceipt(plan, DateTimeOffset.UtcNow, "Prepared", null, "已保存原状态，尚未确认系统修改。");
            await Task.Run(() => SaveFirewallReceipt(receipt));
            try
            {
                var state = await MutateAsync(plan, rollback: false, plan.ExpectedStateJson);
                receipt = receipt with { At = DateTimeOffset.UtcNow, Phase = "Applied", ResultStateJson = state, Message = "命令成功且本地配置已核对。请刷新概览核对实际生效策略。" };
                await Task.Run(() => SaveFirewallReceipt(receipt));
                return receipt;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                receipt = receipt with { At = DateTimeOffset.UtcNow, Phase = "Unconfirmed", Message = "未确认完成；请重新读取实际状态，勿盲目重试。" + RedactOutput(ex.Message) };
                await Task.Run(() => SaveFirewallReceipt(receipt));
                throw;
            }
        }
        finally { firewallGate.Release(); }
    }

    public async Task<SecurityFirewallReceipt> RollbackFirewallAsync(SecurityFirewallReceipt receipt)
    {
        ValidatePlan(receipt.Plan);
        if (receipt.Phase is not ("Applied" or "RollingBack") || receipt.ResultStateJson is null) throw new InvalidOperationException("仅已确认执行或回滚中断的记录可自动回滚。");
        if (!isAdministrator()) throw new UnauthorizedAccessException("回滚防火墙需要管理员权限。");
        if (!await firewallGate.WaitAsync(0)) throw new InvalidOperationException("另一项防火墙操作尚未结束。");
        try
        {
            RejectReparseAncestors(ReceiptPath(receipt.Plan.Id));
            var persisted = await Task.Run(() => Store.Read<SecurityFirewallReceipt>(ReceiptPath(receipt.Plan.Id)));
            if (persisted != receipt) throw new InvalidOperationException("回执已变化，请刷新历史记录。");
            var resuming = receipt.Phase == "RollingBack";
            if (!resuming)
            {
                var current = await ReadTargetAsync(receipt.Plan.Change == SecurityFirewallChange.EnableProfile ? "Profile" : "Rule", receipt.Plan.TargetName, CancellationToken.None);
                if (current != receipt.ResultStateJson) throw new InvalidOperationException("执行后的防火墙状态已变化，未开始回滚；请核对实际配置。");
                receipt = receipt with { At = DateTimeOffset.UtcNow, Phase = "RollingBack", Message = "已记录回滚意图；重试时核对执行后状态或原状态。" };
                await Task.Run(() => SaveFirewallReceipt(receipt));
            }
            FaultInjector?.Invoke("after-rollback-intent");
            var state = await MutateAsync(receipt.Plan, rollback: true, receipt.ResultStateJson!, allowCompletedRollback: resuming);
            FaultInjector?.Invoke("after-firewall-rollback");
            var rolledBack = receipt with { At = DateTimeOffset.UtcNow, Phase = "RolledBack", Message = "已恢复预览时的本地配置，并核对原状态。" };
            if (state != receipt.Plan.ExpectedStateJson) throw new InvalidOperationException("回滚后状态不一致，请到 Windows 高级防火墙核对。");
            await Task.Run(() => SaveFirewallReceipt(rolledBack));
            return rolledBack;
        }
        finally { firewallGate.Release(); }
    }

    private async Task<string> MutateAsync(SecurityFirewallPlan plan, bool rollback, string expectedState, bool allowCompletedRollback = false)
    {
        var data = new { Kind = plan.Change == SecurityFirewallChange.EnableProfile ? "Profile" : "Rule", Name = plan.TargetName,
            Operation = plan.Change.ToString(), Rule = plan.Rule, ExpectedState = expectedState, OriginalState = plan.ExpectedStateJson,
            Rollback = rollback, AllowCompletedRollback = allowCompletedRollback };
        // Mutations are not killed on a UI timeout: their completion must be observed before another write.
        var result = await run(PowerShellCommand(MutationScript, data), null, CancellationToken.None);
        EnsureSuccess(result, "修改防火墙");
        return NormalizeJson(result.Output);
    }

    private async Task<string> ReadTargetAsync(string kind, string name, CancellationToken cancellationToken) =>
        NormalizeJson(await QueryAsync(TargetFunctions + "\nConvert-TargetJson (Get-Target $data.Kind $data.Name)", new { Kind = kind, Name = name }, cancellationToken));

    private async Task<string> QueryAsync(string script, object? data, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var result = await run(PowerShellCommand(script, data), null, timeout.Token);
        EnsureSuccess(result, "查询安全状态");
        return result.Output.Trim();
    }

    private static SecurityCommand PowerShellCommand(string script, object? data)
    {
        const string preamble = "$ErrorActionPreference='Stop'; [Console]::OutputEncoding=New-Object System.Text.UTF8Encoding($false); [Console]::InputEncoding=New-Object System.Text.UTF8Encoding($false); $data=[Console]::In.ReadToEnd() | ConvertFrom-Json;\n";
        return new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe"),
            ["-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(preamble + script))],
            JsonSerializer.Serialize(data, Store.Json));
    }

    private static void EnsureSuccess(SecurityCommandResult result, string operation)
    {
        if (result.ExitCode != 0) throw new InvalidOperationException(RedactOutput($"{operation}失败（退出码 {result.ExitCode}）：{result.Error}\n{result.Output}".Trim()));
    }

    private static string RedactOutput(string text) => SensitiveTextRedactor.Redact(text,
        new RedactionOptions(RedactPrivatePaths: false, RedactEmailsAndPhones: false)).RedactedText;

    private static string NormalizeJson(string json)
    {
        using var document = JsonDocument.Parse(json.Trim());
        return document.RootElement.GetRawText();
    }

    private string ReceiptPath(Guid id) => Path.Combine(recordsRoot, "firewall-" + id.ToString("N") + ".json");
    private void SaveFirewallReceipt(SecurityFirewallReceipt receipt) => SaveRecord("firewall-" + receipt.Plan.Id.ToString("N") + ".json", receipt);
    private void SaveRecord<T>(string name, T data)
    {
        RejectReparseAncestors(recordsRoot);
        var path = Path.Combine(recordsRoot, name);
        RejectReparseAncestors(path); RejectReparseAncestors(path + ".bak");
        Store.Save(path, data);
    }

    private static string ValidateExistingPath(string? path, bool executable)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.Any(char.IsControl)
            || path.StartsWith(@"\\", StringComparison.Ordinal)) throw new ArgumentException("请选择本机绝对路径，不能使用网络路径或控制字符。");
        var full = Path.GetFullPath(path);
        if (!File.Exists(full) && !Directory.Exists(full)) throw new FileNotFoundException("路径不存在。", full);
        if (executable && (!File.Exists(full) || !full.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))) throw new ArgumentException("应用规则必须选择现有 .exe 文件。");
        RejectReparseAncestors(full);
        return full;
    }

    private static void RejectReparseAncestors(string path)
    {
        for (string? current = Path.GetFullPath(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("安全操作不接受重解析路径：" + current);
    }

    private static void ValidateProfile(string profile, bool allowAny)
    {
        if (profile is not ("Domain" or "Private" or "Public") && !(allowAny && profile == "Any")) throw new ArgumentException("防火墙配置无效。");
    }

    private static void ValidateRuleValues(string direction, string action, string profile)
    {
        if (direction is not ("Inbound" or "Outbound") || action is not ("Allow" or "Block")) throw new ArgumentException("防火墙规则方向或操作无效。");
        ValidateProfile(profile, allowAny: true);
    }

    private static void ValidateRuleName(string name)
    {
        if (!name.StartsWith(RulePrefix, StringComparison.Ordinal) || !Guid.TryParseExact(name[RulePrefix.Length..], "N", out _))
            throw new ArgumentException("仅可修改本工具创建的规则。");
    }

    private static SecurityFirewallRule? ParseRuleState(string state)
    {
        using var document = JsonDocument.Parse(state);
        if (document.RootElement.ValueKind == JsonValueKind.Null) return null;
        var rule = JsonSerializer.Deserialize<SecurityFirewallRule>(state, Store.Json) ?? throw new InvalidDataException("规则状态为空。");
        ValidateRuleName(rule.Name); ValidateRuleValues(rule.Direction, rule.Action, rule.Profile);
        return rule;
    }

    private static void ValidatePlan(SecurityFirewallPlan plan)
    {
        if (plan.Id == Guid.Empty || !Enum.IsDefined(plan.Change) || plan.CreatedAt > DateTimeOffset.UtcNow.AddMinutes(1)) throw new ArgumentException("防火墙预览无效。");
        if (plan.Change == SecurityFirewallChange.EnableProfile)
        {
            ValidateProfile(plan.TargetName, allowAny: false);
            using var original = JsonDocument.Parse(plan.ExpectedStateJson);
            if (original.RootElement.GetProperty("Name").GetString() != plan.TargetName
                || original.RootElement.GetProperty("Enabled").GetString() is not ("True" or "False" or "NotConfigured")) throw new ArgumentException("原防火墙配置无效。");
        }
        else
        {
            ValidateRuleName(plan.TargetName);
            var rule = plan.Rule ?? throw new ArgumentException("预览缺少应用规则。");
            if (rule.Name != plan.TargetName || rule.DisplayName != "AgentLauncher · " + Path.GetFileName(rule.Program)
                || rule.Enabled != "True" || !Path.IsPathFullyQualified(rule.Program) || rule.Program.StartsWith(@"\\", StringComparison.Ordinal) || rule.Program.Any(char.IsControl)
                || !rule.Program.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("应用规则无效。");
            ValidateRuleValues(rule.Direction, rule.Action, rule.Profile);
            if (plan.Change == SecurityFirewallChange.AddApplicationRule && plan.ExpectedStateJson != "null") throw new ArgumentException("新增规则的原状态必须为空。");
            if (plan.Change == SecurityFirewallChange.RemoveApplicationRule && ParseRuleState(plan.ExpectedStateJson) != rule) throw new ArgumentException("移除规则与原状态不一致。");
        }
    }

    public static void OpenAdministratorWindow()
    {
        var info = CreateAdministratorStartInfo();
        if (!File.Exists(info.FileName)) throw new FileNotFoundException("请从完整预览包打开安全中心。", info.FileName);
        using var process = Process.Start(info) ?? throw new IOException("未能打开管理员安全中心。");
    }

    internal static ProcessStartInfo CreateAdministratorStartInfo()
    {
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "AgentLauncher.App.exe")) { UseShellExecute = true, Verb = "runas" };
        info.ArgumentList.Add("--security-center");
        info.ArgumentList.Add("--data-directory");
        info.ArgumentList.Add(Store.Root);
        return info;
    }

    public static void OpenSystemTool(string tool)
    {
        var target = tool switch
        {
            "defender" => "windowsdefender:",
            "startup" => "ms-settings:startupapps",
            "firewall" => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "wf.msc"),
            "processes" => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "Taskmgr.exe"),
            _ => throw new ArgumentException("不支持的系统工具。")
        };
        using var process = Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
    }

    internal static string FindDefenderExecutable()
    {
        var platform = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Microsoft\Windows Defender\Platform");
        if (Directory.Exists(platform))
        {
            RejectReparseAncestors(platform);
            foreach (var dir in Directory.EnumerateDirectories(platform)
                .OrderByDescending(path => Version.TryParse(Path.GetFileName(path).Split('-')[0], out var version) ? version : new Version()))
            {
                var executable = Path.Combine(dir, "MpCmdRun.exe");
                if (!File.Exists(executable)) continue;
                RejectReparseAncestors(executable); return executable;
            }
        }
        var fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Windows Defender\MpCmdRun.exe");
        if (File.Exists(fallback)) { RejectReparseAncestors(fallback); return fallback; }
        throw new FileNotFoundException("没有找到 Windows Defender 扫描工具，请检查 Windows 安全中心。");
    }

    private static async Task<SecurityCommandResult> RunProcessAsync(SecurityCommand command, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(command.Executable) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = command.Input is not null,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        if (command.Input is not null) info.StandardInputEncoding = new UTF8Encoding(false);
        foreach (var argument in command.Arguments) info.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = info };
        cancellationToken.ThrowIfCancellationRequested();
        if (!process.Start()) throw new IOException("系统工具未能启动。");
        var stdout = ReadBoundedAsync(process.StandardOutput, progress);
        var stderr = ReadBoundedAsync(process.StandardError, progress);
        try
        {
            if (command.Input is not null) { await process.StandardInput.WriteAsync(command.Input); process.StandardInput.Close(); }
            await process.WaitForExitAsync(cancellationToken);
        }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            await Task.WhenAll(stdout, stderr);
            throw;
        }
        return new(process.ExitCode, await stdout, await stderr);
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, IProgress<string>? progress)
    {
        var text = new StringBuilder(); var pendingLine = new StringBuilder(); var buffer = new char[4096]; var truncated = false;
        while (await reader.ReadAsync(buffer.AsMemory()) is var count && count > 0)
        {
            if (text.Length < 524288)
            {
                var chunk = new string(buffer, 0, Math.Min(count, 524288 - text.Length)); text.Append(chunk);
                if (progress is not null)
                    foreach (var character in chunk)
                    {
                        pendingLine.Append(character);
                        if (character == '\n') { progress.Report(RedactOutput(pendingLine.ToString())); pendingLine.Clear(); }
                    }
            }
            else truncated = true;
        }
        if (pendingLine.Length > 0) progress?.Report(RedactOutput(pendingLine.ToString()));
        if (truncated) throw new InvalidDataException("系统输出超过 512 KiB，结果不完整；请到 Windows 安全中心核对。");
        return text.ToString();
    }

    private const string SnapshotScript = """
        # security-snapshot
        $errors=New-Object 'System.Collections.Generic.List[string]'
        $defender=$null; $profiles=@(); $products=@(); $detections=@(); $rules=@()
        try {
            $d=Get-MpComputerStatus
            $updated=''; if($d.AntivirusSignatureLastUpdated){$updated=$d.AntivirusSignatureLastUpdated.ToString('o')}
            $defender=[ordered]@{RunningMode=[string]$d.AMRunningMode;ServiceEnabled=$d.AMServiceEnabled;AntivirusEnabled=$d.AntivirusEnabled;RealTimeProtectionEnabled=$d.RealTimeProtectionEnabled;SignatureVersion=[string]$d.AntivirusSignatureVersion;SignatureUpdatedAt=$updated}
        } catch {$errors.Add('Defender 状态：'+$_.Exception.Message)}
        try {$profiles=@(Get-NetFirewallProfile -PolicyStore ActiveStore | ForEach-Object {[ordered]@{Name=[string]$_.Name;Enabled=[string]$_.Enabled;InboundAction=[string]$_.DefaultInboundAction;OutboundAction=[string]$_.DefaultOutboundAction}})} catch {$errors.Add('防火墙状态：'+$_.Exception.Message)}
        try {$products=@(Get-CimInstance -Namespace root/SecurityCenter2 -ClassName AntivirusProduct | ForEach-Object {[ordered]@{Name=[string]$_.displayName;ProductState=[int]$_.productState}})} catch {$errors.Add('已注册安全产品：'+$_.Exception.Message)}
        try {$detections=@(Get-MpThreatDetection | Sort-Object InitialDetectionTime -Descending | Select-Object -First 200 | ForEach-Object {
            $at=''; if($_.InitialDetectionTime){$at=$_.InitialDetectionTime.ToString('o')}
            [ordered]@{DetectionId=[string]$_.DetectionID;ThreatId=[string]$_.ThreatID;DetectedAt=$at;Status=[string]$_.ThreatStatusID;ActionSucceeded=$_.ActionSuccess;Resources=@($_.Resources | ForEach-Object {[string]$_})}
        })} catch {$errors.Add('检测历史：'+$_.Exception.Message)}
        try {$rules=@(Get-NetFirewallRule -PolicyStore PersistentStore | Where-Object {$_.Name -like 'AgentLauncher.Security.*'} | Select-Object -First 200 | ForEach-Object {
            $app=$_ | Get-NetFirewallApplicationFilter
            [ordered]@{Name=[string]$_.Name;DisplayName=[string]$_.DisplayName;Program=[string]$app.Program;Direction=[string]$_.Direction;Action=[string]$_.Action;Profile=[string]$_.Profile;Enabled=[string]$_.Enabled}
        })} catch {$errors.Add('应用规则：'+$_.Exception.Message)}
        [ordered]@{ObservedAt=[DateTimeOffset]::UtcNow.ToString('o');Defender=$defender;FirewallProfiles=$profiles;Products=$products;Detections=$detections;ManagedRules=$rules;Errors=@($errors)} | ConvertTo-Json -Compress -Depth 12
        """;

    // Restricted rules have fixed Any filters. If another administrator customizes them, refuse to delete/restore them.
    private const string TargetFunctions = """
        # security-target
        function Get-Target($kind,$name) {
            if($kind -eq 'Profile') {
                $p=Get-NetFirewallProfile -PolicyStore PersistentStore -Name $name
                return [ordered]@{Name=[string]$p.Name;Enabled=[string]$p.Enabled}
            }
            $all=@(Get-NetFirewallRule -PolicyStore PersistentStore | Where-Object {$_.Name -eq $name})
            if($all.Count -eq 0){return $null}
            if($all.Count -ne 1){throw '规则名称不唯一。'}
            $r=$all[0]; $a=$r | Get-NetFirewallApplicationFilter; $port=$r | Get-NetFirewallPortFilter
            $address=$r | Get-NetFirewallAddressFilter; $service=$r | Get-NetFirewallServiceFilter
            $interface=$r | Get-NetFirewallInterfaceFilter; $type=$r | Get-NetFirewallInterfaceTypeFilter
            $security=$r | Get-NetFirewallSecurityFilter
            if([string]$r.Group -ne 'AgentLauncher.Security' -or [string]$r.Enabled -ne 'True' -or [string]$r.EdgeTraversalPolicy -ne 'Block' -or
               ([string]$a.Package -ne '' -and [string]$a.Package -ne 'Any') -or [string]$port.Protocol -ne 'Any' -or [string]$port.LocalPort -ne 'Any' -or [string]$port.RemotePort -ne 'Any' -or
               [string]$address.LocalAddress -ne 'Any' -or [string]$address.RemoteAddress -ne 'Any' -or [string]$service.Service -ne 'Any' -or
               [string]$interface.InterfaceAlias -ne 'Any' -or [string]$type.InterfaceType -ne 'Any' -or
               [string]$security.Authentication -ne 'NotRequired' -or [string]$security.Encryption -ne 'NotRequired' -or
               [string]$security.LocalUser -ne 'Any' -or [string]$security.RemoteUser -ne 'Any' -or [string]$security.RemoteMachine -ne 'Any' -or
               [string]$security.OverrideBlockRules -ne 'False' -or $r.LooseSourceMapping -or $r.LocalOnlyMapping -or
               [string]$port.IcmpType -ne 'Any' -or [string]$port.DynamicTarget -ne 'Any' -or [string]$r.Description -ne '') {throw '规则含有本工具不支持的外部修改，请在 Windows 高级防火墙管理。'}
            return [ordered]@{Name=[string]$r.Name;DisplayName=[string]$r.DisplayName;Program=[string]$a.Program;Direction=[string]$r.Direction;Action=[string]$r.Action;Profile=[string]$r.Profile;Enabled=[string]$r.Enabled}
        }
        function Convert-TargetJson($target) {
            if($null -eq $target){return 'null'}
            ConvertTo-Json -InputObject $target -Compress -Depth 12
        }
        function Write-Rule($r) {
            New-NetFirewallRule -PolicyStore PersistentStore -Name $r.Name -DisplayName $r.DisplayName -Group 'AgentLauncher.Security' -Program $r.Program -Direction $r.Direction -Action $r.Action -Profile $r.Profile -Enabled True -Protocol Any -LocalAddress Any -RemoteAddress Any -LocalPort Any -RemotePort Any -EdgeTraversalPolicy Block | Out-Null
        }
        """;

    private static readonly string MutationScript = TargetFunctions + "\n" + """
        # security-mutation
        $mutex=New-Object System.Threading.Mutex($false,'Global\AgentLauncher-SecurityFirewall')
        $owned=$false
        try {
        try {$owned=$mutex.WaitOne(0)} catch [System.Threading.AbandonedMutexException] {$owned=$true}
        if(!$owned){throw '另一个安全中心正在修改防火墙，请稍后重新生成预览。'}
        $current=Get-Target $data.Kind $data.Name
        $json=Convert-TargetJson $current
        if($data.Rollback -and $data.AllowCompletedRollback -and $json -ceq $data.OriginalState){$json;return}
        if($json -cne $data.ExpectedState){throw '预览或回执已过期：目标状态已被其他操作修改，未执行任何修改。'}
        if($data.Kind -eq 'Profile') {
            $enabled='True'
            if($data.Rollback){$original=$data.OriginalState | ConvertFrom-Json; $enabled=$original.Enabled}
            Set-NetFirewallProfile -PolicyStore PersistentStore -Name $data.Name -Enabled $enabled
        } else {
            $remove=($data.Operation -eq 'RemoveApplicationRule' -and !$data.Rollback) -or ($data.Operation -eq 'AddApplicationRule' -and $data.Rollback)
            if($remove){Get-NetFirewallRule -PolicyStore PersistentStore | Where-Object {$_.Name -eq $data.Name} | Remove-NetFirewallRule}
            else {Write-Rule $data.Rule}
        }
        $after=Get-Target $data.Kind $data.Name
        $afterJson=Convert-TargetJson $after
        if($data.Rollback){if($afterJson -cne $data.OriginalState){throw '回滚后核对不一致。'}}
        elseif($data.Kind -eq 'Profile'){if($after.Enabled -ne 'True'){throw '防火墙配置写入后未开启。'}}
        elseif($data.Operation -eq 'RemoveApplicationRule'){if($null -ne $after){throw '规则删除后仍存在。'}}
        else {if($null -eq $after -or $after.Program -ne $data.Rule.Program -or $after.Direction -ne $data.Rule.Direction -or $after.Action -ne $data.Rule.Action -or $after.Profile -ne $data.Rule.Profile){throw '应用规则写入后核对不一致。'}}
        $afterJson
        } finally {if($owned){$mutex.ReleaseMutex()};$mutex.Dispose()}
        """;
}
