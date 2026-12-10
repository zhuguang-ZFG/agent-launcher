using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using AgentLauncher.Host.Protocol;
using Microsoft.Win32.SafeHandles;

namespace AgentLauncher.Host.Authority;

internal sealed record BootstrapStatusObservation(string? State, string? Health, string? Error);
internal sealed record BootstrapLaunch(string Outcome, int? ExitCode, string? Error);

internal sealed record BootstrapResult(int SchemaVersion, string State, string OperationId, string? PlanDigest,
    string? PlanState, int? HelperExitCode, string? Error, string? Detail, string? StatusState, string? StatusHealth,
    string? StatusError, ImmutableArray<PlanBlocker> Blockers)
{
    [JsonIgnore]
    internal int ExitCode => State switch
    {
        "machine-provisioning-requested" => 0,
        "machine-provisioning-required" => 11,
        "recovery-required" => 4,
        "invalid-request" => 2,
        _ => 4,
    };
}

internal sealed class BootstrapHooks
{
    internal required Func<AuthorityPlanResult> ObservePlan { get; init; }
    internal required Func<byte[], string, BootstrapPlanFile> CreatePlanFile { get; init; }
    internal required Func<bool> IsElevated { get; init; }
    internal required Func<bool> IsInteractive { get; init; }
    internal required Func<string?> ResolveHelperExecutable { get; init; }
    internal required Func<string, string, IReadOnlyList<string>, BootstrapLaunch> LaunchElevated { get; init; }
    internal required Func<string, BootstrapStatusObservation> ObserveStatus { get; init; }
}

// The installer-side entry. It never mutates machine state itself: it previews the
// frozen machine plan, pins those exact bytes, requests one visible UAC elevation
// for the fixed helper, then returns to this original user process. It never
// prompts, never retries and never reports authority or execution readiness.
internal static class BootstrapProvisioning
{
    private const string HelperFileName = "AgentLauncher.Host.exe";

    internal static BootstrapResult Provision(string? operationId, string? acceptedPlanDigest, bool consented, BootstrapHooks hooks)
    {
        ArgumentNullException.ThrowIfNull(hooks);
        if (!AuthorityApply.IsCanonicalOperationId(operationId))
            return Invalid("", "InvalidOperationId", "操作 ID 必须是非空、小写的标准 UUID。");
        if (!consented)
            return Required(operationId!, null, null, "ConsentRequired",
                "需要通过 --accept-machine-plan 明确同意已预览的机器计划；未请求提权，未发生机器写入。",
                ImmutableArray<PlanBlocker>.Empty);
        if (!AuthorityApply.IsSha256(acceptedPlanDigest))
            return Invalid(operationId!, "PlanDigestRequired", "计划摘要必须是 64 位小写十六进制 SHA-256。");
        if (hooks.IsElevated())
            return Invalid(operationId!, "ElevatedContextRefused",
                "安装引导必须在原用户上下文中运行；提升会话不能替代每用户安装，本入口不接受提升上下文。");
        if (!hooks.IsInteractive())
            return Required(operationId!, null, null, "InteractiveSessionRequired",
                "无交互会话不得弹出 UAC 或等待输入；请由组织管理员部署同一受信机器组件后重试。",
                ImmutableArray<PlanBlocker>.Empty);

        AuthorityPlanResult plan;
        try { plan = hooks.ObservePlan(); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return new(1, "machine-provisioning-required", operationId!, null, null, null, "PlanObservationFailed",
                "无法只读核对机器计划；未请求提权，未发生机器写入。", null, null, null, ImmutableArray<PlanBlocker>.Empty);
        }
        if (plan.Plan.State != "reviewable" || plan.Plan.Blockers.Length != 0)
        {
            var recovery = plan.Plan.Blockers.Any(blocker => blocker.Code is "RecoveryRequired" or "OwnerRecoveryRequired");
            return new(1, recovery ? "recovery-required" : "machine-provisioning-required", operationId!,
                plan.PlanDigest, plan.Plan.State, null,
                recovery ? "OwnerRecoveryRequired" : "MachineProvisioningRequired",
                recovery ? "机器原预置记录需要恢复核验；未请求提权，未发生机器写入。"
                    : "机器计划尚不可审阅；列出阻塞项，未请求提权，未发生机器写入。",
                null, null, null, plan.Plan.Blockers);
        }
        if (plan.PlanDigest != acceptedPlanDigest)
            return Required(operationId!, plan.PlanDigest, plan.Plan.State, "PlanChanged",
                "重新观察到的机器计划与已确认摘要不一致；请重新预览计划后再授权。",
                ImmutableArray<PlanBlocker>.Empty);

        var helper = hooks.ResolveHelperExecutable();
        if (helper is null || !string.Equals(Path.GetFileName(helper), HelperFileName, StringComparison.OrdinalIgnoreCase))
            return Required(operationId!, plan.PlanDigest, plan.Plan.State, "PackagedEntryRequired",
                "安装引导必须由包内固定 Host 入口运行；当前入口无法作为受限辅助进程，未请求提权。",
                ImmutableArray<PlanBlocker>.Empty);

        BootstrapPlanFile file;
        try { file = hooks.CreatePlanFile(AuthorityJson.Bytes(plan), operationId!); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return Required(operationId!, plan.PlanDigest, plan.Plan.State, "BootstrapEnvironmentUnavailable",
                "无法安全准备机器计划文件；未请求提权，未发生机器写入。",
                ImmutableArray<PlanBlocker>.Empty);
        }

        BootstrapLaunch launch;
        using (file)
        {
            file.VerifyStillValid();
            launch = hooks.LaunchElevated(helper, AppContext.BaseDirectory,
            [
                "authority", "apply", "--plan", file.Path, "--plan-digest", plan.PlanDigest,
                "--operation-id", operationId!, "--accept-plan",
            ]);
        }

        if (launch.Outcome == "cancelled")
            return Required(operationId!, plan.PlanDigest, plan.Plan.State, "UacDeclined",
                "用户取消了 Windows 管理员授权；未发起机器写入，可用原操作 ID 重新运行同一安装流程。",
                ImmutableArray<PlanBlocker>.Empty);
        if (launch.Outcome != "exited" || launch.ExitCode is not int exit)
            return Required(operationId!, plan.PlanDigest, plan.Plan.State, "ElevationUnavailable",
                "无法启动受限管理员辅助进程；未发起机器写入，请检查组织策略后重试。",
                ImmutableArray<PlanBlocker>.Empty);
        if (exit != 0)
            return new(1, "recovery-required", operationId!, plan.PlanDigest, plan.Plan.State, exit,
                "HelperExit:" + exit.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "受限辅助进程未完成机器预置；禁止重放启动，请用原操作 ID 查询 authority status 并按恢复诊断处理。",
                null, null, null, ImmutableArray<PlanBlocker>.Empty);

        BootstrapStatusObservation status;
        try { status = hooks.ObserveStatus(operationId!); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            status = new(null, null, "StatusUnavailable");
        }
        return new(1, "machine-provisioning-requested", operationId!, plan.PlanDigest, plan.Plan.State, exit, null,
            "受限辅助进程已沿原计划只发出一次机器预置与固定服务启动请求；安装器现在回到原用户上下文继续每用户安装。此结果不发布 authority 或 execution 就绪，服务身份握手仍须独立核验。",
            status.State, status.Health, status.Error, ImmutableArray<PlanBlocker>.Empty);
    }

    internal static BootstrapHooks ProductionHooks(ContractRegistry registry, string productVersion)
    {
        ArgumentNullException.ThrowIfNull(registry);
        return new()
        {
            ObservePlan = () => AuthorityPlanning.Observe("provision", registry, productVersion),
            CreatePlanFile = BootstrapPlanFile.Create,
            IsElevated = BootstrapProcess.IsElevated,
            IsInteractive = () => Environment.UserInteractive,
            ResolveHelperExecutable = BootstrapProcess.PackagedHelperExecutable,
            LaunchElevated = BootstrapProcess.LaunchElevated,
            ObserveStatus = operationId =>
            {
                try
                {
                    var status = AuthorityStatus.Observe(operationId, registry, productVersion);
                    return new(status.State, status.CurrentHealth, status.Error);
                }
                catch (ContractError error) { return new(null, null, error.Code); }
                catch (Exception error) when (error is not OutOfMemoryException) { return new(null, null, "StatusUnavailable"); }
            },
        };
    }

    private static BootstrapResult Invalid(string operationId, string error, string detail) =>
        new(1, "invalid-request", operationId, null, null, null, error, detail, null, null, null, ImmutableArray<PlanBlocker>.Empty);

    private static BootstrapResult Required(string operationId, string? planDigest, string? planState, string error,
        string detail, ImmutableArray<PlanBlocker> blockers) =>
        new(1, "machine-provisioning-required", operationId, planDigest, planState, null, error, detail,
            null, null, null, blockers);
}

internal sealed class BootstrapPlanFile : IDisposable
{
    private readonly FileStream stream;
    private readonly string sha256;
    private bool disposed;

    private BootstrapPlanFile(FileStream stream, string sha256) => (this.stream, this.sha256) = (stream, sha256);

    internal string Path => stream.Name;

    internal static BootstrapPlanFile Create(byte[] content, string operationId)
    {
        ArgumentNullException.ThrowIfNull(content);
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
            "ChipDeck.Bootstrap." + operationId + "." + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)) + ".plan.json");
        FileStream? writer = null;
        FileStream? reader = null;
        var published = false;
        try
        {
            writer = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
            writer.Write(content);
            writer.Flush(flushToDisk: true);
            writer.Dispose();
            writer = null;
            // Read-only sharing keeps this handle while the elevated helper reads the
            // same bytes; same-user writers are denied for the whole launch window.
            reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var digest = Convert.ToHexStringLower(SHA256.HashData(reader));
            reader.Position = 0;
            var file = new BootstrapPlanFile(reader, digest);
            reader = null;
            published = true;
            return file;
        }
        finally
        {
            reader?.Dispose();
            writer?.Dispose();
            if (!published)
            {
                try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }

    internal void VerifyStillValid()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        stream.Position = 0;
        var current = Convert.ToHexStringLower(SHA256.HashData(stream));
        stream.Position = 0;
        if (current != sha256) throw new ContractError("OwnerRecoveryRequired");
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        var path = stream.Name;
        stream.Dispose();
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

internal static class BootstrapProcess
{
    private const uint TokenQuery = 0x0008;
    private const int TokenElevationClass = 20;
    private const uint SeeMaskNoCloseProcess = 0x00000040;
    private const uint SeeMaskNoAsync = 0x00000100;
    private const int SwShowNormal = 1;
    private const uint Infinite = 0xFFFFFFFF;
    private const int ErrorCancelled = 1223;

    internal static bool IsElevated()
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out var token)) return true;
        using (token)
        {
            if (!GetTokenInformation(token, TokenElevationClass, out var elevation, sizeof(int), out var returned) ||
                returned != sizeof(int))
                return true;
            return elevation != 0;
        }
    }

    internal static string? PackagedHelperExecutable()
    {
        var path = Environment.ProcessPath;
        if (path is null || !string.Equals(Path.GetFileName(path), "AgentLauncher.Host.exe", StringComparison.OrdinalIgnoreCase))
            return null;
        return path;
    }

    internal static BootstrapLaunch LaunchElevated(string executable, string workingDirectory, IReadOnlyList<string> arguments)
    {
        var info = new ShellExecuteInfo
        {
            cbSize = Marshal.SizeOf<ShellExecuteInfo>(),
            fMask = SeeMaskNoCloseProcess | SeeMaskNoAsync,
            lpVerb = "runas",
            lpFile = executable,
            lpParameters = JoinArguments(arguments),
            lpDirectory = workingDirectory,
            nShow = SwShowNormal,
        };
        if (!ShellExecuteExW(ref info))
        {
            var error = Marshal.GetLastWin32Error();
            return error == ErrorCancelled
                ? new("cancelled", null, "Win32:1223")
                : new("failed", null, "Win32:" + error.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        if (info.hProcess == IntPtr.Zero) return new("failed", null, "NoProcessHandle");
        try
        {
            _ = WaitForSingleObject(info.hProcess, Infinite);
            if (!GetExitCodeProcess(info.hProcess, out var code)) return new("failed", null, "ExitCodeUnavailable");
            return new("exited", unchecked((int)code), null);
        }
        finally { CloseHandle(info.hProcess); }
    }

    private static string JoinArguments(IReadOnlyList<string> arguments) =>
        string.Join(' ', arguments.Select(QuoteArgument));

    private static string QuoteArgument(string value)
    {
        if (value.Length > 0 && !value.Any(character => character is ' ' or '\t' or '"')) return value;
        var builder = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var character in value)
        {
            if (character == '\\') { backslashes++; continue; }
            if (character == '"') { builder.Append('\\', backslashes * 2 + 1).Append('"'); backslashes = 0; continue; }
            builder.Append('\\', backslashes).Append(character);
            backslashes = 0;
        }
        builder.Append('\\', backslashes * 2).Append('"');
        return builder.ToString();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellExecuteInfo
    {
        public int cbSize;
        public uint fMask;
        public IntPtr hwnd;
        public string? lpVerb;
        public string? lpFile;
        public string? lpParameters;
        public string? lpDirectory;
        public int nShow;
        public IntPtr hInstApp;
        public IntPtr lpIDList;
        public string? lpClass;
        public IntPtr hkeyClass;
        public uint dwHotKey;
        public IntPtr hIcon;
        public IntPtr hProcess;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ShellExecuteExW(ref ShellExecuteInfo info);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass,
        out int information, int length, out int returnedLength);
}
