using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace AgentLauncher.Windows;

public enum EmbeddedDebugState { Connecting, Unknown, Running, Stopped, Exited, Detached, Lost }

public sealed record EmbeddedDebugFrame(int? Level, string? Address, string? Function, string? File, int? Line)
{
    public string Location => File is null ? Address ?? "—" : Line is { } line ? $"{File}:{line}" : File;
}

public sealed record EmbeddedDebugBreakpoint(int Number, string Location, string? Address);
public sealed record EmbeddedDebugSnapshot(EmbeddedDebugState State, string Reason, EmbeddedDebugFrame? Frame, long Revision);
public sealed class EmbeddedDebugCommandException(string message) : IOException(message);

public sealed class EmbeddedDebugSession : IAsyncDisposable
{
    private const int MaxRecordCharacters = 64 * 1024;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(6);
    private readonly object sync = new();
    private readonly SemaphoreSlim commands = new(1, 1);
    private readonly StringBuilder line = new();
    private readonly HashSet<int> breakpoints = [];
    private readonly FileStream elfLease;
    private readonly FileStream toolLease;
    private readonly ManagedToolProcess process;
    private TaskCompletionSource<GdbMiRecord>? pending;
    private TaskCompletionSource change = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private EmbeddedDebugSnapshot snapshot = new(EmbeddedDebugState.Connecting, "正在连接", null, 0);
    private int token;
    private bool disposed;
    private bool detachConfirmed;

    public EmbeddedDebugSnapshot Snapshot { get { lock (sync) return snapshot; } }
    public event Action? Changed;

    private EmbeddedDebugSession(string tool, FileStream elfLease, FileStream toolLease)
    {
        this.elfLease = elfLease;
        this.toolLease = toolLease;
        var start = new ProcessStartInfo(tool) { RedirectStandardInput = true, WorkingDirectory = Path.GetDirectoryName(tool)! };
        start.Environment["DEBUGINFOD_URLS"] = "";
        start.ArgumentList.Add("--nx");
        start.ArgumentList.Add("--quiet");
        start.ArgumentList.Add("--interpreter=mi2");
        process = new(start, onOutput: null, onStandardOutput: Receive);
        _ = ObserveExitAsync();
    }

    public static async Task<EmbeddedDebugSession> ConnectAsync(string elfPath, string toolPath, int port, CancellationToken cancellationToken = default)
    {
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port), "请输入 1–65535 的本机 GDB Server 端口。");
        cancellationToken.ThrowIfCancellationRequested();
        var elf = EmbeddedProbeAndFlasher.OpenLinkedElf(elfPath, out var machine);
        FileStream? tool = null;
        EmbeddedDebugSession? session = null;
        try
        {
            EmbeddedProbeAndFlasher.RequireLocalFile(toolPath, ".exe", "GDB 工具");
            if (!EmbeddedProbeAndFlasher.DebuggerNames(machine).Contains(Path.GetFileNameWithoutExtension(toolPath), StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException("GDB 工具与 ELF 架构不匹配。请选择对应的 ARM、Xtensa 或 RISC-V 工具链。");
            tool = File.Open(toolPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            session = new(toolPath, elf, tool);
            foreach (var command in new[] { "-gdb-set auto-load off", "-gdb-set confirm off", "-gdb-set pagination off", "-gdb-set mi-async on", "-gdb-set tcp auto-retry off", "-gdb-set tcp connect-timeout 4", "-gdb-set remotetimeout 4" })
                _ = await session.SendAsync(command, "done", cancellationToken).ConfigureAwait(false);
            _ = await session.SendAsync("-file-exec-and-symbols " + GdbMiRecord.Quote(elfPath.Replace('\\', '/')), "done", cancellationToken).ConfigureAwait(false);
            _ = await session.SendAsync($"-target-select extended-remote 127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}", "connected", cancellationToken).ConfigureAwait(false);
            // GDB may report a valid stop before the connection result; never overwrite it with the handshake.
            session.Publish(EmbeddedDebugState.Unknown, "已连接，尚未收到停机或运行报告", onlyFrom: EmbeddedDebugState.Connecting);
            if (session.Snapshot.State == EmbeddedDebugState.Lost)
                throw new IOException("GDB 连接已失去，未确认目标状态。");
            return session;
        }
        catch
        {
            if (session is not null) await session.DisposeAsync().ConfigureAwait(false);
            else { tool?.Dispose(); elf.Dispose(); }
            throw;
        }
    }

    public Task ContinueAsync(CancellationToken cancellationToken = default) => ExecuteAsync("-exec-continue", waitForStop: false, cancellationToken);
    public Task StepInstructionAsync(CancellationToken cancellationToken = default) => ExecuteAsync("-exec-step-instruction", waitForStop: true, cancellationToken);
    public Task NextAsync(CancellationToken cancellationToken = default) => ExecuteAsync("-exec-next", waitForStop: true, cancellationToken);

    public async Task PauseAsync(CancellationToken cancellationToken = default)
    {
        await commands.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RequireState(EmbeddedDebugState.Running, EmbeddedDebugState.Unknown);
            var revision = Snapshot.Revision;
            _ = await SendAsync("-exec-interrupt --all", "done", cancellationToken).ConfigureAwait(false);
            await WaitForTargetAsync(revision, waitForStop: true, cancellationToken).ConfigureAwait(false);
        }
        finally { commands.Release(); }
    }

    private async Task ExecuteAsync(string command, bool waitForStop, CancellationToken cancellationToken)
    {
        await commands.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RequireState(EmbeddedDebugState.Stopped);
            var revision = Snapshot.Revision;
            _ = await SendAsync(command, "running", cancellationToken).ConfigureAwait(false);
            await WaitForTargetAsync(revision, waitForStop, cancellationToken).ConfigureAwait(false);
        }
        finally { commands.Release(); }
    }

    public async Task<EmbeddedDebugFrame[]> ReadStackAsync(CancellationToken cancellationToken = default)
    {
        await commands.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RequireState(EmbeddedDebugState.Stopped);
            var reply = await SendAsync("-stack-list-frames 0 15", "done", cancellationToken).ConfigureAwait(false);
            var frames = reply.Fields.Get("stack")?.Children ?? throw new IOException("GDB 未返回调用栈。");
            return frames.Select(item => ReadFrame(item.Value)).ToArray();
        }
        finally { commands.Release(); }
    }

    public async Task<EmbeddedDebugBreakpoint> AddBreakpointAsync(string location, CancellationToken cancellationToken = default)
    {
        if (location.Length is 0 or > 380 || location.Any(char.IsControl) || location.StartsWith('-'))
            throw new InvalidDataException("请输入函数名，或使用 文件:行号 形式指定断点位置。");
        await commands.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RequireState(EmbeddedDebugState.Stopped);
            var reply = await SendAsync("-break-insert -h " + GdbMiRecord.Quote(location), "done", cancellationToken).ConfigureAwait(false);
            var info = reply.Fields.Get("bkpt");
            if (info is null || info.Read("type") != "hw breakpoint" || GdbMiRecord.Number(info.Read("number")) is not > 0)
            {
                Publish(EmbeddedDebugState.Unknown, "GDB 未确认断点类型；请断开并核对目标。");
                throw new IOException("GDB 未返回可核对的硬件断点，不会当作已设置。");
            }
            var number = GdbMiRecord.Number(info.Read("number"))!.Value;
            breakpoints.Add(number);
            return new(number, info.Read("original-location") ?? location, info.Read("addr"));
        }
        finally { commands.Release(); }
    }

    public async Task RemoveBreakpointAsync(int number, CancellationToken cancellationToken = default)
    {
        await commands.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RequireState(EmbeddedDebugState.Stopped);
            if (!breakpoints.Contains(number)) throw new InvalidOperationException("只能移除当前会话设置的断点。");
            _ = await SendAsync("-break-delete " + number.ToString(CultureInfo.InvariantCulture), "done", cancellationToken).ConfigureAwait(false);
            breakpoints.Remove(number);
        }
        finally { commands.Release(); }
    }

    public async Task DetachAsync(CancellationToken cancellationToken = default)
    {
        await commands.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RequireState(EmbeddedDebugState.Stopped, EmbeddedDebugState.Running, EmbeddedDebugState.Unknown, EmbeddedDebugState.Exited);
            if (Snapshot.State != EmbeddedDebugState.Exited)
                _ = await SendAsync("-target-detach", "done", cancellationToken).ConfigureAwait(false);
            lock (sync) detachConfirmed = true;
            Publish(EmbeddedDebugState.Detached, "已断开；未向服务器发送关闭命令");
            _ = await SendAsync("-gdb-exit", "exit", cancellationToken).ConfigureAwait(false);
        }
        finally { commands.Release(); }
    }

    private void RequireState(params EmbeddedDebugState[] allowed)
    {
        if (disposed) throw new ObjectDisposedException(nameof(EmbeddedDebugSession));
        if (!allowed.Contains(Snapshot.State)) throw new InvalidOperationException("当前目标状态不允许此操作；请先停止目标或断开连接。");
    }

    private async Task<GdbMiRecord> SendAsync(string command, string expected, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = new TaskCompletionSource<GdbMiRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
        int id;
        lock (sync)
        {
            if (process.Completion.IsCompleted || snapshot.State == EmbeddedDebugState.Lost)
                throw new IOException("GDB 进程已退出或连接中断。");
            id = ++token;
            pending = result;
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Deadline);
        try
        {
            await process.WriteInputAsync(id.ToString(CultureInfo.InvariantCulture) + command, timeout.Token).ConfigureAwait(false);
            var reply = await result.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            if (reply.Class == "error") throw new EmbeddedDebugCommandException(reply.Fields.Read("msg") ?? "GDB 拒绝了该操作。");
            if (reply.Class != expected) throw new IOException($"GDB 返回 {reply.Class}，未确认操作结果。");
            return reply;
        }
        catch (OperationCanceledException)
        {
            LoseTransport("未收到命令确认；已停止本应用的 GDB，目标状态未知。");
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("GDB 响应超时，操作未确认。不要按成功处理或盲目重试。");
        }
        catch (IOException error) when (error is not EmbeddedDebugCommandException)
        {
            LoseTransport("调试协议中断；已停止本应用的 GDB，目标状态未知。");
            throw;
        }
        finally
        {
            lock (sync) if (ReferenceEquals(pending, result)) pending = null;
        }
    }

    private async Task WaitForTargetAsync(long revision, bool waitForStop, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Deadline);
        try
        {
            while (true)
            {
                Task next;
                lock (sync)
                {
                    if (snapshot.State == EmbeddedDebugState.Lost) throw new IOException("连接已中断，目标状态未知。");
                    if (HasTargetReport(snapshot, revision, waitForStop)) return;
                    next = change.Task;
                }
                await next.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            var latest = Snapshot;
            if (!cancellationToken.IsCancellationRequested && HasTargetReport(latest, revision, waitForStop)) return;
            Publish(EmbeddedDebugState.Unknown, "没有收到预期的目标事件；请暂停核对或断开，不会自动重发。", expectedRevision: latest.Revision);
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("未收到预期的目标事件，不能确认目标状态。");
        }
    }

    private static bool HasTargetReport(EmbeddedDebugSnapshot current, long after, bool waitForStop) =>
        current.Revision > after && (current.State is EmbeddedDebugState.Stopped or EmbeddedDebugState.Exited
            || !waitForStop && current.State == EmbeddedDebugState.Running);

    private void Receive(string text)
    {
        foreach (var ch in text)
        {
            if (ch == '\n')
            {
                if (line.Length == 0) continue;
                var record = line.ToString().TrimEnd('\r');
                line.Clear();
                try { Handle(GdbMiRecord.Parse(record)); }
                catch (Exception error) when (error is FormatException or OverflowException)
                { FailPending("GDB 返回无法解读的记录。", error); return; }
            }
            else if (line.Length < MaxRecordCharacters) line.Append(ch);
            else { line.Clear(); FailPending("GDB 返回的记录超出 64 Ki 字符。", null); return; }
        }
    }

    private void Handle(GdbMiRecord? record)
    {
        if (record is null) return;
        if (record.Kind == '^')
        {
            lock (sync) if (record.Token == token) pending?.TrySetResult(record);
        }
        else if (record.Kind == '*' && record.Class == "running")
            Publish(EmbeddedDebugState.Running, "目标正在运行");
        else if (record.Kind == '*' && record.Class == "stopped")
        {
            var reason = record.Fields.Read("reason") ?? "stopped";
            if (reason.StartsWith("exited", StringComparison.Ordinal)) Publish(EmbeddedDebugState.Exited, reason);
            else Publish(EmbeddedDebugState.Stopped, reason, record.Fields.Get("frame") is { } frame ? ReadFrame(frame) : null);
        }
        else if (record.Kind == '=' && record.Class == "thread-group-exited")
            Publish(EmbeddedDebugState.Unknown, "GDB 已移除目标会话；板卡状态未确认。");
    }

    private static EmbeddedDebugFrame ReadFrame(GdbMiValue frame) => new(GdbMiRecord.Number(frame.Read("level")), frame.Read("addr"),
        frame.Read("func"), frame.Read("fullname") ?? frame.Read("file"), GdbMiRecord.Number(frame.Read("line")));

    private void Publish(EmbeddedDebugState status, string reason, EmbeddedDebugFrame? frame = null,
        EmbeddedDebugState? onlyFrom = null, long? expectedRevision = null)
    {
        lock (sync)
        {
            if (onlyFrom is { } expected && snapshot.State != expected) return;
            if (expectedRevision is { } revision && snapshot.Revision != revision) return;
            if (snapshot.State is EmbeddedDebugState.Detached or EmbeddedDebugState.Lost) return;
            snapshot = new(status, reason, frame, snapshot.Revision + 1);
            change.TrySetResult(); change = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        Changed?.Invoke();
    }

    private void FailPending(string reason, Exception? error)
    {
        lock (sync) pending?.TrySetException(new IOException(reason, error));
        Publish(EmbeddedDebugState.Lost, reason);
    }

    private void LoseTransport(string reason)
    {
        Publish(EmbeddedDebugState.Lost, reason);
        if (!process.Completion.IsCompleted) process.RequestStop();
    }

    private async Task ObserveExitAsync()
    {
        try { await process.Completion.ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or InvalidOperationException or TimeoutException or OperationCanceledException or System.ComponentModel.Win32Exception)
        { FailPending("GDB 未能正常退出。", error); return; }
        lock (sync) if (detachConfirmed) return;
        FailPending("GDB 已退出；未确认目标是否恢复运行。", null);
    }

    public async ValueTask DisposeAsync()
    {
        await commands.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed) return;
            disposed = true;
            try { await process.DisposeAsync().ConfigureAwait(false); }
            finally { elfLease.Dispose(); toolLease.Dispose(); }
        }
        finally { commands.Release(); }
    }
}
