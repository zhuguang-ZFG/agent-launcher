using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Worker;

internal sealed partial class Monitor
{
    private readonly Dictionary<Guid,string> stopInboxErrors=[];

    private static bool HasRemoteCompletion(ControlEntry entry)
    {
        var completion=Store.Read<RemoteCompletionEvidence>(Store.FilePath(Path.Combine("attempts",entry.Plan.Id.ToString("N"),"remote-completion.json")));
        return completion is {Version:1}&&completion.AttemptId==entry.Plan.Id&&completion.Digest==entry.Digest&&entry.Digest==Store.Digest(entry.Plan);
    }

    private Response RequestStop(Request request)
    {
        if(ledgerBroken)throw new IOException(ledgerBrokenDetail);
        ControlEntry[] entries;
        if(request.Attempt is {} id)
        {
            var reply=Attempt(request);
            if(!reply.Ok||reply.Entries is not {Length:1})throw new IOException(reply.Message);
            entries=reply.Entries;
            ExecutionSupport.RequireLocal(entries[0].Plan);
            if(string.IsNullOrEmpty(request.Digest)||request.Digest!=entries[0].Digest)throw new IOException("停止请求缺少匹配的计划摘要。");
            if(entries[0].Plan.Kind!="agent")throw new IOException("Git 准备必须等待写入完成，不能强制停止。");
        }
        else entries=ledger.Entries.Where(e=>e.Plan.Kind=="agent"&&e.Plan.RemoteExecution is null&&e.Plan.Command.Adapter!="remote"&&!Store.IsTerminal(e)).ToArray();
        foreach(var entry in entries)
            if(entry.Digest!=Store.Digest(entry.Plan))throw new IOException("停止请求的计划身份不符，未操作任何任务。");
        var before=entries.Select(e=>(Entry:e,e.StopRequestedAt,e.StopError,e.State,e.Detail)).ToArray();
        try
        {
            foreach(var entry in entries.Where(e=>!Store.IsTerminal(e)))
            {
                entry.StopRequestedAt??=DateTimeOffset.UtcNow;entry.StopError=null;
                if(entry.State=="Pending"){entry.State="Revoked";entry.Detail="已停止：预约已撤销，迟到的启动请求不会执行。";}
                else entry.Detail="已保存停止请求，正在核对并结束该尝试的受管进程。";
            }
            Save();
        }
        catch
        {
            foreach(var item in before){item.Entry.StopRequestedAt=item.StopRequestedAt;item.Entry.StopError=item.StopError;item.Entry.State=item.State;item.Entry.Detail=item.Detail;}
            throw;
        }
        return new(true,"停止意图已持久化",entries,Epoch:epoch);
    }

    private void RefreshStops()
    {
        stopInboxErrors.Clear();
        if(ledgerBroken)return;
        foreach(var entry in ledger.Entries.Where(e=>e.Plan.Kind=="agent"&&e.Plan.RemoteExecution is null&&e.Plan.Command.Adapter!="remote"&&!Store.IsTerminal(e)&&e.StopRequestedAt is null).ToArray())
        {
            var path=Store.FilePath(Path.Combine("attempts",entry.Plan.Id.ToString("N"),"stop-request.json"));
            if(!File.Exists(path))continue;
            try
            {
                var intent=Store.Read<AttemptStopIntent>(path);
                if(intent is null||intent.AttemptId!=entry.Plan.Id||intent.Digest!=entry.Digest||entry.Digest!=Store.Digest(entry.Plan))throw new IOException("窗格停止请求的身份不符。");
                RequestStop(new("stop",Guid.NewGuid(),Attempt:entry.Plan.Id,Digest:entry.Digest));
            }
            catch(Exception error)when(error is not OutOfMemoryException)
            {
                blocked="无法保存窗格停止请求："+error.Message;stopInboxErrors[entry.Plan.Id]=blocked;
                // A malformed inbox has no stop authority; it must not prevent another attempt from draining.
            }
        }
        var changed=false;
        foreach(var entry in ledger.Entries.Where(e=>e.Plan.RemoteExecution is null&&e.Plan.Command.Adapter!="remote"&&e.StopRequestedAt is not null&&!Store.IsTerminal(e)).ToArray())
        {
            if(entry.StopError is not null)continue;
            try
            {
                if(entry.Plan.Kind!="agent"||entry.Digest!=Store.Digest(entry.Plan))throw new IOException("停止记录身份无效，请核对控制账本。");
                // RunPane owns this mutex until begin, creation, resume and the Started receipt all finish.
                // Never block here: a creator can be waiting for this monitor to answer its resume request.
                using var gate=new Mutex(false,Store.AttemptLock(entry.Plan.Id));bool own;
                try{own=gate.WaitOne(0);}catch(AbandonedMutexException){own=true;}
                if(!own)continue;
                try
                {
                    if(!jobs.TryGetValue(entry.Plan.Id,out var job))
                    {
                        try{jobs[entry.Plan.Id]=job=new Job(Store.JobName(entry.Plan.Id),openOnly:true);}
                        catch(System.ComponentModel.Win32Exception error)when(error.NativeErrorCode==2)
                        {throw new IOException("该尝试的资源组句柄丢失，无法证明后代已退出；停止仍待核对。",error);}
                    }
                    if(job.Members().Length>0){Native.Check(Native.TerminateJobObject(job.Handle,1));continue;}
                    entry.State="Settled";entry.Detail="已停止：该尝试的受管资源组已确认排空。";changed=true;
                }
                finally{gate.ReleaseMutex();}
            }
            catch(Exception error)when(error is not OutOfMemoryException)
            {entry.StopError="任务停止未确认："+error.Message;entry.Detail=entry.StopError;changed=true;}
        }
        if(changed)PersistRefresh();
    }
}
