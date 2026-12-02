using System.IO.Pipes;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

// 画面管道的 WPF 侧客户端。它只做三件事：连上 pane Worker 的当前用户命名管道、把收到的帧交给卡片、
// 把键盘字节和尺寸写回去。它不创建进程、不持有 Job、不解析输出成命令，也不保存可续接的原始字节流。
// 开关为 false 时不会有任何调用方创建它（ET18）；伪造证据 JSON 也不能让它被创建。
public sealed class TerminalPipeClient : IDisposable, IAsyncDisposable
{
    // protocol.md：输入方向最多 64 KiB，超过时暂停从键盘取新字节，不建无界列表。
    public const int MaxInput = 64 * 1024;
    private const int ConnectTimeoutMilliseconds = 5000;

    private readonly NamedPipeClientStream _stream;
    private readonly SemaphoreSlim _write = new(1, 1);
    private bool _disposed;
    private sealed record PendingPage(TerminalReadRequest Request, TaskCompletionSource<TerminalReadback> Completion);
    private PendingPage? _exportPage;
    private int _nextExportPageId = int.MaxValue;
    private readonly SemaphoreSlim _readState = new(1, 1);
    private bool _exporting;
    private bool _frozenPagesAvailable;
    private bool _viewportDeferred;
    private TerminalReadRequest? _pendingViewport;

    private TerminalPipeClient(NamedPipeClientStream stream) => _stream = stream;

    public static string PipeName(Guid attemptId) => Store.Pipe + "-pty-" + attemptId.ToString("N");

    // 连接在同一次尝试的管道上。Worker 还没起来时先等一小段时间，而不是立刻放弃。
    public static async Task<TerminalPipeClient> ConnectAsync(Guid attemptId, TimeSpan timeout, CancellationToken cancellation)
    {
        if (attemptId == Guid.Empty) throw new ArgumentException("尝试标识不能为空。", nameof(attemptId));
        var stream = new NamedPipeClientStream(".", PipeName(attemptId), PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await stream.ConnectAsync((int)Math.Clamp(timeout.TotalMilliseconds, 1, ConnectTimeoutMilliseconds), cancellation);
            return new TerminalPipeClient(stream);
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    // 读到帧结束、长度非法或管道断开就返回：不重连、不补发历史。
    public async Task PumpAsync(Func<TerminalSnapshot, Task> onSnapshot, CancellationToken cancellation, Func<TerminalReadback, Task>? onReadback = null)
    {
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                byte[]? payload;
                try { payload = await TerminalWire.ReadFrameAsync(_stream, cancellation); }
                catch (Exception error) when (error is IOException or InvalidOperationException or ObjectDisposedException) { return; }
                if (payload is null) return;
                var message = TerminalWire.Decode(payload);
                if (message?.Snapshot is { IsWellFormed: true } snapshot) await onSnapshot(snapshot);
                else if (message?.Readback is { } page)
                {
                    if (page.RequestId > TerminalReadRequest.MaxViewportId)
                    {
                        var pending = Volatile.Read(ref _exportPage);
                        if (pending is not null && page.RequestId == pending.Request.RequestId &&
                            (page.TranscriptId is null || page.TranscriptId == pending.Request.TranscriptId))
                            pending.Completion.TrySetResult(page);
                        continue;
                    }
                    await _readState.WaitAsync(cancellation);
                    try
                    {
                        if (page.TranscriptId.HasValue || _pendingViewport?.RequestId != page.RequestId) continue;
                        _pendingViewport = null;
                        _viewportDeferred = false;
                    }
                    finally { _readState.Release(); }
                    if (onReadback is not null) await onReadback(page);
                }
            }
        }
        finally { Volatile.Read(ref _exportPage)?.Completion.TrySetException(new EndOfStreamException("终端已断开。")); }
    }

    public async Task<string> ReadTranscriptAsync(CancellationToken cancellation)
    {
        await _readState.WaitAsync(cancellation);
        try
        {
            if (_exporting) throw new InvalidOperationException("此终端正在导出。");
            _exporting = true;
        }
        finally { _readState.Release(); }
        try
        {
            var id = _nextExportPageId;
            var history = new List<string>();
            TerminalReadback? first = null;
            var top = 0;
            while (true)
            {
                var request = new TerminalReadRequest(_nextExportPageId, top, TranscriptId: id);
                _nextExportPageId = _nextExportPageId == TerminalReadRequest.MaxViewportId + 1 ? int.MaxValue : _nextExportPageId - 1;
                var completion = new TaskCompletionSource<TerminalReadback>(TaskCreationOptions.RunContinuationsAsynchronously);
                Volatile.Write(ref _exportPage, new PendingPage(request, completion));
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                await WriteAsync(TerminalWire.EncodeRead(request), timeout.Token);
                var page = await completion.Task.WaitAsync(timeout.Token);
                if (first is null && page.TranscriptId.HasValue)
                    await ResumeViewportAsync(exportFinished: false);
                first ??= page;
                if (page.TranscriptId != first.TranscriptId) throw new IOException("终端历史读取模式已更改。");
                if (page.TopLine != first.FirstLine + (long)history.Count || page.FirstLine != first.FirstLine ||
                    page.HistoryLines != first.HistoryLines || page.Active != first.Active || page.Columns != first.Columns ||
                    (page.TranscriptId is null && page.Rows != first.Rows))
                    throw new IOException("历史分页不连续。");
                var remaining = first.HistoryLines - history.Count;
                if (remaining == 0)
                    return TerminalText.BuildTranscript(history, page.Cells, page.Columns);
                // Older hosts answer with an ordinary viewport that can extend into the live screen.
                if (page.TranscriptId.HasValue && page.Rows > remaining) throw new IOException("历史分页越界。");
                for (var row = 0; row < Math.Min(page.Rows, remaining); row++)
                    history.Add(TerminalText.ExtractLine(page.Cells.AsSpan(row * page.Columns, page.Columns)));
                top = checked(first.FirstLine + history.Count);
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { throw new TimeoutException("读取终端历史超时。"); }
        finally
        {
            Volatile.Write(ref _exportPage, null);
            await ResumeViewportAsync(exportFinished: true);
        }
    }

    private async Task ResumeViewportAsync(bool exportFinished)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task write;
        await _readState.WaitAsync();
        try
        {
            if (exportFinished) _exporting = false;
            else _frozenPagesAvailable = true;
            // A legacy host has one read mailbox. Export may also have displaced a request sent just before it.
            if (_pendingViewport is null || (!_viewportDeferred && _frozenPagesAvailable)) return;
            _viewportDeferred = false;
            write = WriteAsync(TerminalWire.EncodeRead(_pendingViewport), timeout.Token);
        }
        finally { _readState.Release(); }
        try { await write; }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { Dispose(); }
    }

    public async Task SendReadAsync(TerminalReadRequest request, CancellationToken cancellation)
    {
        if (!request.IsWellFormed || request.TranscriptId.HasValue || request.RequestId > TerminalReadRequest.MaxViewportId)
            throw new ArgumentException("历史读取请求超出边界。", nameof(request));
        await _readState.WaitAsync(cancellation);
        Task write;
        try
        {
            _pendingViewport = request;
            _viewportDeferred = _exporting && !_frozenPagesAvailable;
            if (_viewportDeferred) return;
            write = WriteAsync(TerminalWire.EncodeRead(request), cancellation);
        }
        finally { _readState.Release(); }
        await write;
    }

    public async Task SendInputAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellation)
    {
        if (bytes.IsEmpty) return;
        // 超过上限时抛给调用方去暂停取键；这里不截断，也不排队。
        if (bytes.Length > MaxInput) throw new ArgumentOutOfRangeException(nameof(bytes), $"输入超过 {MaxInput} 字节上限。");
        await WriteAsync(TerminalWire.EncodeInput(bytes.Span), cancellation);
    }

    public async Task SendResizeAsync(int columns, int rows, CancellationToken cancellation)
    {
        if (columns is < TerminalScreen.MinColumns or > TerminalScreen.MaxColumns) throw new ArgumentOutOfRangeException(nameof(columns));
        if (rows is < TerminalScreen.MinRows or > TerminalScreen.MaxRows) throw new ArgumentOutOfRangeException(nameof(rows));
        await WriteAsync(TerminalWire.EncodeResize(columns, rows), cancellation);
    }

    private async Task WriteAsync(byte[] payload, CancellationToken cancellation)
    {
        var frame = TerminalWire.Frame(payload);
        await _write.WaitAsync(cancellation);
        try { await _stream.WriteAsync(frame, cancellation); await _stream.FlushAsync(cancellation); }
        finally { _write.Release(); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stream.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _stream.DisposeAsync();
    }
}
