using System.Diagnostics;
using System.IO.Pipes;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Worker;

// The existing pane runner owns the claim, Job chain, synchronization and receipts.
// This process owns only its console, so a view can detach while the agent keeps running.
internal sealed class EmbeddedTerminalHost
{
    private readonly TerminalScreen screen = new(100, 28);
    // A new pipe gets its own empty frame slots. A late publish for a detached view
    // can never become the first snapshot or readback of the next connection.
    private sealed class ViewConnection
    {
        public byte[]? LatestFrame;
        public TerminalReadRequest? RequestedRead;
        public byte[]? ReadbackFrame;
        public TerminalReadRequest? RequestedTranscript;
        public byte[]? TranscriptFrame;
        public TerminalTranscript? Transcript;
        public int TranscriptId;
    }

    private int requestedSize;
    private ViewConnection? connectedView;
    private int everConnected;
    private int processCompleted;

    public int Run(Guid attempt, bool reattach)
    {
        using var host = new ConPtyHost(100, 28);
        using var stopping = new CancellationTokenSource();
        var server = ServeAsync(attempt, host, stopping.Token);
        try
        {
            if (server.IsCompleted) server.GetAwaiter().GetResult();
            var args = reattach ? new[] { "pane", attempt.ToString(), "reattach" } : new[] { "embedded-pane", attempt.ToString() };
            using var runner = host.Start(new CommandSpec(Store.WorkerPath,args,"exe"), Store.Root, []);
            try
            {
                // 记录宿主身份：PID 加启动时间，供重新打开前核对宿主仍在，防止 PID 复用把死会话当成可重开。
                using var self=Process.GetCurrentProcess();
                Store.Save(Store.FilePath(Path.Combine("attempts",attempt.ToString("N"),"embedded.json")),new{Pid=self.Id,ProcessTime=self.StartTime.ToUniversalTime().ToFileTimeUtc()});
                runner.Resume();
            }
            catch { runner.AbortBeforeResume(); throw; }

            var bytes = new byte[16 * 1024];
            var frameAge = Stopwatch.StartNew();
            var dirty = true;
            do
            {
                var count = host.ReadOutput(bytes,TimeSpan.FromMilliseconds(40),default);
                if (count > 0) { screen.Feed(bytes.AsSpan(0,count)); dirty = true; }
                var size = Interlocked.Exchange(ref requestedSize,0);
                if (size != 0)
                {
                    var cols=(short)(size >> 16); var rows=(short)(size & 0xffff);
                    host.Resize(cols,rows); screen.Resize(cols,rows); dirty=true;
                }
                if (Volatile.Read(ref connectedView) is { } view)
                {
                    if (view.LatestFrame is null || dirty && frameAge.ElapsedMilliseconds >= 50)
                    {
                        Publish(view); dirty=false; frameAge.Restart();
                    }
                    PublishReadback(view);
                }
                if (runner.Process.HasExited && count==0) break;
            } while (!host.OutputClosed);
            runner.Process.WaitForExit();
            Volatile.Write(ref processCompleted,1);
            var exitCode = runner.Process.ExitCode;
            var finalDirty = true;
            // 进程已结束，账本正常终结。仅为已打开的视图保留有界输出；关闭视图即释放宿主。
            // 极短任务可能早于首次连接结束，允许与客户端相同的 5 秒初次连接窗口。
            var completionAge=Stopwatch.StartNew();
            while (true)
            {
                var waitForFirstView = Volatile.Read(ref everConnected) == 0 && completionAge.ElapsedMilliseconds < 5000;
                var view = Volatile.Read(ref connectedView);
                if (view is null && !waitForFirstView) break;
                var finalSize=Interlocked.Exchange(ref requestedSize,0);
                if(finalSize!=0){screen.Resize(finalSize>>16,finalSize&0xffff);finalDirty=true;}
                if (view is not null)
                {
                    if (finalDirty || view.LatestFrame is null) { Publish(view, exitCode); finalDirty=false; }
                    PublishReadback(view);
                }
                Thread.Sleep(40);
            }
            return exitCode;
        }
        finally
        {
            stopping.Cancel();
            try { server.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult(); }
            catch(Exception e) when(e is OperationCanceledException or TimeoutException or IOException) { }
        }
    }

    private void Publish(ViewConnection view, int? exitCode=null)=>Volatile.Write(ref view.LatestFrame,TerminalWire.Frame(TerminalWire.EncodeSnapshot(screen.Snapshot() with{ExitCode=exitCode})));

    private void PublishReadback(ViewConnection view)
    {
        var read=Interlocked.Exchange(ref view.RequestedRead,null);
        if(read is not null)Volatile.Write(ref view.ReadbackFrame,TerminalWire.Frame(TerminalWire.EncodeReadback(screen.Readback(read))));
        if (Interlocked.Exchange(ref view.RequestedTranscript, null) is not { TranscriptId: { } id } request) return;
        if (request.TopLine == 0)
        {
            view.Transcript = screen.CaptureTranscript();
            view.TranscriptId = id;
        }
        if (view.Transcript is null || view.TranscriptId != id) return;
        var page = view.Transcript.ReadPage(request);
        Volatile.Write(ref view.TranscriptFrame, TerminalWire.Frame(TerminalWire.EncodeReadback(page)));
        if (page.TopLine - page.FirstLine == page.HistoryLines) view.Transcript = null;
    }

    private async Task ServeAsync(Guid id,ConPtyHost host,CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            using var pipe=new NamedPipeServerStream(TerminalPipeClient.PipeName(id),PipeDirection.InOut,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
            await pipe.WaitForConnectionAsync(stop);
            var view = new ViewConnection();
            Volatile.Write(ref connectedView,view);Volatile.Write(ref everConnected,1);
            using var connected=CancellationTokenSource.CreateLinkedTokenSource(stop);
            try
            {
                var input=ReadInputAsync(pipe,host,view,connected.Token);
                var output=WriteFramesAsync(pipe,view,connected.Token);
                await Task.WhenAny(input,output);
                connected.Cancel();pipe.Dispose();
                try { await Task.WhenAll(input,output); }
                // A malformed/disconnected view must not stop the listener for the running Agent.
                catch(Exception e) when(e is IOException or InvalidOperationException or ObjectDisposedException or OperationCanceledException or System.ComponentModel.Win32Exception) { }
            }
            finally{Volatile.Write(ref connectedView,null);}
        }
    }

    private static async Task WriteFramesAsync(Stream pipe,ViewConnection view,CancellationToken ct)
    {
        byte[]? sent=null;
        byte[]? readSent=null;
        byte[]? transcriptSent=null;
        while(!ct.IsCancellationRequested)
        {
            var frame=Volatile.Read(ref view.LatestFrame);
            if(frame!=null && !ReferenceEquals(sent,frame)) { await pipe.WriteAsync(frame,ct); sent=frame; }
            var page=Volatile.Read(ref view.ReadbackFrame);
            if(page!=null && !ReferenceEquals(readSent,page)) { await pipe.WriteAsync(page,ct); readSent=page; }
            var exported = Volatile.Read(ref view.TranscriptFrame);
            if (exported != null && !ReferenceEquals(transcriptSent, exported)) { await pipe.WriteAsync(exported, ct); transcriptSent = exported; }
            await Task.Delay(40,ct);
        }
    }

    private async Task ReadInputAsync(Stream pipe,ConPtyHost host,ViewConnection view,CancellationToken ct)
    {
        while(await TerminalWire.ReadFrameAsync(pipe,ct) is {} frame)
        {
            var message=TerminalWire.Decode(frame);
            if(message is {Kind:TerminalWire.InputKind,Input:{} bytes} && bytes.Length<=TerminalPipeClient.MaxInput)
            {if(Volatile.Read(ref processCompleted)==0)host.WriteInput(bytes);}
            else if(message is {Kind:TerminalWire.ResizeKind,Columns:{} cols,Rows:{} rows} && cols is >=TerminalScreen.MinColumns and <=TerminalScreen.MaxColumns && rows is >=TerminalScreen.MinRows and <=TerminalScreen.MaxRows)
                Interlocked.Exchange(ref requestedSize,(cols<<16)|rows);
            else if(message is {Kind:TerminalWire.ReadKind,Request:{IsWellFormed:true} request})
            {
                if (request.TranscriptId.HasValue) Interlocked.Exchange(ref view.RequestedTranscript, request);
                else Interlocked.Exchange(ref view.RequestedRead, request);
            }
            else break;
        }
    }
}
