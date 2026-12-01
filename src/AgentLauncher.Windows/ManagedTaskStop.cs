using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public static class ManagedTaskStop
{
    public const string Capability = "managed-stop-local-v2";

    // A stopped view is not evidence. Only the authority's exact, terminal attempt records complete this operation.
    public static async Task StopAsync(Guid? attemptId = null,CancellationToken cancellation = default)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var requested=await RequestAsync(attemptId,deadline.Token);
            var pending=requested.Where(e=>!Store.IsTerminal(e)).ToDictionary(e=>e.Plan.Id,e=>e.Digest);
            var errors=new Dictionary<Guid,string>();
            while(pending.Count>0)
            {
                await Task.Delay(150,deadline.Token);
                foreach(var (id,digest) in pending.ToArray())
                {
                    var reply=await Ipc.EnsureAsync(new("attempt",Guid.NewGuid(),Attempt:id,Digest:digest),deadline.Token);
                    if(!reply.Ok||reply.Entries is not {Length:1})throw new IOException("无法确认任务已停止："+reply.Message);
                    var entry=reply.Entries[0];
                    if(entry.Plan.Id!=id||entry.Digest!=digest||entry.Digest!=Store.Digest(entry.Plan))throw new IOException("停止结果的尝试身份不符，未确认结束。");
                    if(Store.IsTerminal(entry)){pending.Remove(id);errors.Remove(id);}
                    else if(entry.StopError is {Length:>0} error){errors[id]=error;pending.Remove(id);}
                }
            }
            if(errors.Count>0)throw new IOException(string.Join("；",errors.Values.Distinct()));
        }
        catch(OperationCanceledException)when(!cancellation.IsCancellationRequested&&deadline.IsCancellationRequested)
        {throw new IOException("停止任务超过 30 秒，尚未确认全部结束。停止请求仍保留，请检查运行记录后重试。");}
        catch(OperationCanceledException)when(!cancellation.IsCancellationRequested)
        {throw new IOException("监控器停止请求或结果查询超时，尚未确认结束。请检查连接后重试。");}
        catch(TimeoutException error){throw new IOException("停止结果未确认，请检查监控器连接后重试。",error);}
        catch(Exception error)when(error is System.ComponentModel.Win32Exception or UnauthorizedAccessException or System.Text.Json.JsonException)
        {throw new IOException("停止结果未确认："+error.Message+"。请核对监控器和运行记录后重试。",error);}
    }

    // Console shutdown has a short OS deadline. Persist intent and let the independent monitor finish draining.
    public static async Task<ControlEntry[]> RequestAsync(Guid? attemptId,CancellationToken cancellation)
    {
        var capability=await Ipc.EnsureAsync(new("stop-capability",Guid.NewGuid()),cancellation);
        if(!capability.Ok||capability.Message!=Capability)throw new IOException("当前监控器不支持仅停止本机任务。请先更新运行时并核对旧会话，不能确认已结束。");
        string? digest=null;
        if(attemptId is {} id)
        {
            var before=await Ipc.SendAsync(new("attempt",Guid.NewGuid(),Attempt:id),cancellation);
            if(!before.Ok||before.Entries is not {Length:1}||before.Entries[0].Plan.Id!=id)throw new IOException("无法核对待停止的任务："+before.Message);
            ExecutionSupport.RequireLocal(before.Entries[0].Plan);
            digest=before.Entries[0].Digest;
            if(digest!=Store.Digest(before.Entries[0].Plan))throw new IOException("待停止的任务计划摘要不符。");
        }
        // Old monitors must reject the operation even if one replaces the peer after capability negotiation.
        var reply=await Ipc.SendAsync(new("stop-local",Guid.NewGuid(),Attempt:attemptId,Digest:digest),cancellation);
        if(!reply.Ok||reply.Entries is null)throw new IOException("停止请求未确认："+reply.Message);
        if(attemptId is {} expected&&(reply.Entries.Length!=1||reply.Entries[0].Plan.Id!=expected||reply.Entries[0].Digest!=digest))throw new IOException("停止响应的尝试身份不符。");
        if(reply.Entries.Any(e=>e.Plan.Kind!="agent"||e.Plan.RemoteExecution is not null||e.Plan.Command.Adapter=="remote"||e.Digest!=Store.Digest(e.Plan)||!Store.IsTerminal(e)&&e.StopRequestedAt is null))throw new IOException("停止响应缺少本机任务的持久化意图或有效身份。");
        return reply.Entries;
    }
}
