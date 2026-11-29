#if INTEGRATION_TESTS
using System.IO;
using System.IO.Pipes;
using System.Text;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private async Task CheckMalformedTerminalRecoveryAsync(LaunchItem plan)
    {
        if(!Store.Root.Contains("AgentLauncher-tests-"))throw new InvalidOperationException("Terminal protocol checks require an isolated test root.");
        var view=embeddedViews[plan.Id];
        var count=embeddedViews.Count;
        var marker=Store.FilePath(Path.Combine("attempts",plan.Id.ToString("N"),"embedded.json"));
        var hostBefore=Store.Read<EmbeddedMarker>(marker)??throw new IOException("畸形帧回归缺少宿主身份。");
        var agentBefore=Store.Read<Receipt>(Store.ReceiptPath(plan.Id))??throw new IOException("畸形帧回归缺少 Agent 回执。");
        if(agentBefore.Phase!="Started")throw new IOException("畸形帧回归需要运行中的 Agent。");
        async Task WaitFor(Func<bool> ready,string message)
        {
            for(var i=0;i<100;i++){if(ready())return;await Task.Delay(50);}
            throw new IOException(message+" / "+view.Status.Text);
        }
        view.Client!.Dispose();
        await WaitFor(()=>view.Finished,"畸形帧回归未释放原连接");
        using(var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        using(var malformed=new NamedPipeClientStream(".",TerminalPipeClient.PipeName(plan.Id),PipeDirection.InOut,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly))
        {
            await malformed.ConnectAsync(5000,timeout.Token);
            var frame=TerminalWire.Frame(Encoding.UTF8.GetBytes("{\"Kind\":\"resize\",\"Columns\":\"80\",\"Rows\":24}"));
            await malformed.WriteAsync(frame,timeout.Token);
            await malformed.FlushAsync(timeout.Token);
            // The malformed connection must close; a previously published snapshot may precede EOF.
            try { while(await TerminalWire.ReadFrameAsync(malformed,timeout.Token) is not null) { } }
            catch(IOException) { }
        }
        var framesBefore=view.Card.View.AppliedCount;
        OpenEmbedded(plan);
        await WaitFor(()=>view.Client is not null&&!view.Finished&&view.Card.View.AppliedCount>framesBefore,"畸形尺寸后原宿主未恢复画面连接");
        await view.Client!.SendInputAsync(Encoding.UTF8.GetBytes("badframe\r"),view.Stop.Token);
        await WaitFor(()=>view.Card.ViewportText.Contains("ACK badframe",StringComparison.Ordinal),"畸形尺寸后原 Agent 未响应输入");
        var agentAfter=Store.Read<Receipt>(Store.ReceiptPath(plan.Id));
        if(Store.Read<EmbeddedMarker>(marker)!=hostBefore||!EmbeddedHostAlive(marker)
            ||agentAfter is not {Phase:"Started"}||agentAfter.Pid!=agentBefore.Pid||agentAfter.ProcessTime!=agentBefore.ProcessTime
            ||embeddedViews.Count!=count||!ReferenceEquals(embeddedViews[plan.Id],view))
            throw new IOException("畸形帧恢复更换了宿主、Agent 或视图。");
    }
}
#endif
