using System.Diagnostics;
using System.IO.Pipes;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class LocalExecutionChecks
{
    public static async Task<int> RunAsync()
    {
        TestIsolation.Require();
        if(Environment.GetEnvironmentVariable("AGENT_LAUNCHER_FAKE_SAMPLE")!="1")throw new IOException("Local-only checks require isolated fake samples.");
        Directory.CreateDirectory(Store.Root);var cwd=Store.FilePath("work");Directory.CreateDirectory(cwd);
        var config=new Configuration();config.Draft.Project=cwd;Store.Save(Store.FilePath("configuration.json"),config);
        await RejectLegacyMonitorRemoteGrantAsync(cwd);
        LaunchItem Remote(string name)=>new(Guid.NewGuid(),Guid.NewGuid(),1,name,cwd,PhysicalDirectory.Workspace(cwd),true,
            new("codex",[],"remote"),0,AgentId:"codex",RemoteExecution:new("retired.invalid",22,"fixture","fixture","codex","/"+name,[],null,null));
        var oldRemote=Remote("old-remote");
        var legacy=new ControlEntry{Plan=oldRemote,Digest=Store.Digest(oldRemote),State="Disconnected",Epoch="old",Detail="retained unknown remote history"};
        Store.Save(Store.FilePath("control.json"),new Ledger{BootId=Store.BootId(),Entries=[legacy]});
        using var monitor=Process.Start(new ProcessStartInfo(Store.WorkerPath){ArgumentList={"monitor"},UseShellExecute=false,CreateNoWindow=true})!;
        var results=new List<string>{"runner rejects old monitor remote grants without changing old receipts or executing SSH"};
        void Assert(bool value,string reason){if(!value)throw new IOException(reason);}
        async Task<Response> Send(Request request)=>await Ipc.SendAsync(request);
        try
        {
            var status=await Send(new("status",Guid.NewGuid()));Assert(status.Ok,status.Message);
            var newRemote=Remote("new-remote");
            var reserved=await Send(new("reserve",Guid.NewGuid(),[newRemote]));
            Assert(!reserved.Ok&&reserved.Message.Contains("本机"),"new remote reservation was not explicitly retired: "+reserved.Message);
            Assert(!Store.Read<Ledger>(Store.FilePath("control.json"))!.Entries.Any(entry=>entry.Plan.Id==newRemote.Id),"remote refusal created a reservation");
            results.Add("new remote reservation refused before authority mutation");
            foreach(var operation in new[]{"begin","resume","reattach-remote","reattach-poll","reattach-begin","release-remote"})
            {
                var response=await Send(new(operation,Guid.NewGuid(),Attempt:oldRemote.Id,Epoch:"old",Digest:legacy.Digest));
                Assert(!response.Ok&&response.Message.Contains("本机"),"legacy remote action remained available: "+operation+" "+response.Message);
            }
            results.Add("legacy grants, reconnect and remote release refuse without transport");
            await RejectCurrentMonitorRemoteAttemptAsync(oldRemote.Id);
            results.Add("runner preserves old receipts when the current monitor refuses remote begin");
            var singleStop=await Send(new("stop",Guid.NewGuid(),Attempt:oldRemote.Id,Digest:legacy.Digest));
            Assert(!singleStop.Ok&&singleStop.Message.Contains("本机"),"legacy remote stop attempted transport");
            await ManagedTaskStop.StopAsync();
            var retained=Store.Read<Ledger>(Store.FilePath("control.json"))!.Entries.Single(entry=>entry.Plan.Id==oldRemote.Id);
            Assert(retained.State=="Disconnected"&&retained.StopRequestedAt is null&&retained.Digest==legacy.Digest,"local stop-all rewrote unknown remote history");
            results.Add("stop-all leaves old remote evidence unknown and unchanged");
            var local=new LaunchItem(Guid.NewGuid(),Guid.NewGuid(),1,"local",cwd,PhysicalDirectory.Workspace(cwd),true,
                new(Environment.ProcessPath!,["--hold","10"],"exe"),ResourcePolicy.AgentBudget,AgentId:"codex");
            var localReservation=await Send(new("reserve",Guid.NewGuid(),[local]));Assert(localReservation.Ok,localReservation.Message);
            await ManagedTaskStop.StopAsync(local.Id);
            results.Add("local reservation and cancellation remain available with legacy remote history");
            var draft=new Draft{Project=cwd};foreach(var slot in draft.Slots)slot.Enabled=false;
            draft.Slots[0].Enabled=true;draft.Slots[0].RemoteHostId=Guid.NewGuid();draft.Slots[0].RemoteDirectory="/retired";
            try{await new WorkspacePreparer().PrepareAsync(draft,_=>{},_=>Task.FromResult(false),CancellationToken.None);throw new Exception("remote preparation succeeded");}
            catch(IOException error){Assert(error.Message.Contains("本机"),"preparation failed after entering a remote path: "+error.Message);}
            Assert(!File.Exists(Store.FilePath("preparation.lock")),"retired remote preparation touched disk authority");
            results.Add("legacy remote preparation refuses before lock, Git or SSH");
            Store.Save(Store.FilePath("local-execution-results.json"),new{Passed=true,Checks=results});
            foreach(var result in results)Console.WriteLine("PASS R42 "+result);
            return 0;
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {Store.Save(Store.FilePath("local-execution-results.json"),new{Passed=false,Checks=results,Error=error.ToString()});Console.WriteLine("FAIL R42 "+error);return 1;}
        finally{if(!monitor.HasExited){monitor.Kill();await monitor.WaitForExitAsync();}}
    }

    private static async Task RejectCurrentMonitorRemoteAttemptAsync(Guid attempt)
    {
        Store.Save(Store.ReceiptPath(attempt),new Receipt("Disconnected",17,19,255,"retained remote evidence before begin refusal",DateTimeOffset.UtcNow));
        var receiptBytes=File.ReadAllBytes(Store.ReceiptPath(attempt));
        var before=Store.Read<Ledger>(Store.FilePath("control.json"))!.Entries.Single(entry=>entry.Plan.Id==attempt);
        var outputEncoding=System.Text.CodePagesEncodingProvider.Instance.GetEncoding(0)??System.Text.Encoding.UTF8;
        var start=new ProcessStartInfo(Store.WorkerPath){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,
            StandardOutputEncoding=outputEncoding,StandardErrorEncoding=outputEncoding};
        start.ArgumentList.Add("run");start.ArgumentList.Add(attempt.ToString());
        using var runner=Process.Start(start)??throw new IOException("Refused runner fixture did not start.");
        var stdout=runner.StandardOutput.ReadToEndAsync();var stderr=runner.StandardError.ReadToEndAsync();
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await runner.WaitForExitAsync(timeout.Token);var error=await stderr;await stdout;
            if(runner.ExitCode==0||!error.Contains(ExecutionSupport.LocalOnlyMessage))throw new IOException("Current monitor did not explicitly refuse remote runner begin: "+error);
            if(!receiptBytes.SequenceEqual(File.ReadAllBytes(Store.ReceiptPath(attempt))))throw new IOException("Runner replaced old remote receipt after current monitor retirement refusal.");
            var after=Store.Read<Ledger>(Store.FilePath("control.json"))!.Entries.Single(entry=>entry.Plan.Id==attempt);
            if(after.State!=before.State||after.Digest!=before.Digest||after.StopRequestedAt!=before.StopRequestedAt)
                throw new IOException("Runner changed unknown remote authority after current monitor retirement refusal.");
        }
        finally{if(!runner.HasExited){runner.Kill();await runner.WaitForExitAsync();}}
    }

    private static async Task RejectLegacyMonitorRemoteGrantAsync(string cwd)
    {
        foreach(var mode in new[]{"run","embedded-pane"})
        {
            var plan=new LaunchItem(Guid.NewGuid(),Guid.NewGuid(),1,"old-monitor-remote",cwd,PhysicalDirectory.Workspace(cwd),true,
                new("codex",[],"remote"),0,AgentId:"codex",RemoteExecution:new("retired.invalid",22,"fixture","fixture","codex","/legacy",[],null,null));
            var entry=new ControlEntry{Plan=plan,Digest=Store.Digest(plan),State="Disconnected",Epoch="old",Detail="remote execution is unknown"};
            var ledgerPath=Store.FilePath("control.json");Store.Save(ledgerPath,new Ledger{BootId=Store.BootId(),Entries=[entry]});
            Store.Save(Store.ReceiptPath(plan.Id),new Receipt("Disconnected",17,19,255,"retained old remote evidence",DateTimeOffset.UtcNow));
            var ledgerBytes=File.ReadAllBytes(ledgerPath);var receiptBytes=File.ReadAllBytes(Store.ReceiptPath(plan.Id));
            using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var pipe=new NamedPipeServerStream(Store.Pipe,PipeDirection.InOut,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
            var requests=new List<string>();
            async Task Serve()
            {
                while(!stop.IsCancellationRequested)
                {
                    await pipe.WaitForConnectionAsync(stop.Token);
                    try
                    {
                        var request=await Ipc.ReadAsync<Request>(pipe,stop.Token);requests.Add(request.Operation);
                        // The old peer grants begin, but never resume. Even the unfixed test cannot start SSH.
                        var reply=request.Operation=="begin"?new Response(true,"legacy grant",[entry],Epoch:"old"):new Response(false,"fixture denies all execution");
                        await Ipc.WriteResponseAsync(pipe,reply,stop.Token);pipe.WaitForPipeDrain();
                    }
                    catch(IOException){}
                    finally{if(pipe.IsConnected)pipe.Disconnect();}
                }
            }
            var serving=Serve();
            // A console-less Windows worker uses the active Windows code page for its early error output.
            var outputEncoding=System.Text.CodePagesEncodingProvider.Instance.GetEncoding(0)??System.Text.Encoding.UTF8;
            var start=new ProcessStartInfo(Store.WorkerPath){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,
                StandardOutputEncoding=outputEncoding,StandardErrorEncoding=outputEncoding};
            start.ArgumentList.Add(mode);start.ArgumentList.Add(plan.Id.ToString());
            using var runner=Process.Start(start)??throw new IOException("Runner fixture did not start.");
            var stdout=runner.StandardOutput.ReadToEndAsync();var stderr=runner.StandardError.ReadToEndAsync();
            try
            {
                await runner.WaitForExitAsync(stop.Token);
                var error=await stderr;await stdout;
                if(runner.ExitCode==0||!error.Contains("当前仅支持本机"))throw new IOException(mode+" did not reject the remote grant at the runner boundary: "+error);
                if(!requests.SequenceEqual(new[]{"begin"}))throw new IOException(mode+" continued the old remote grant beyond begin.");
                if(!ledgerBytes.SequenceEqual(File.ReadAllBytes(ledgerPath))||!receiptBytes.SequenceEqual(File.ReadAllBytes(Store.ReceiptPath(plan.Id))))
                    throw new IOException(mode+" rewrote unknown remote evidence on retirement refusal.");
                if(File.Exists(Store.FilePath(Path.Combine("attempts",plan.Id.ToString("N"),"remote-stop-v1.json"))))
                    throw new IOException(mode+" created remote execution evidence after retirement.");
            }
            finally
            {
                if(!runner.HasExited){runner.Kill();await runner.WaitForExitAsync();}
                stop.Cancel();try{await serving;}catch(OperationCanceledException)when(stop.IsCancellationRequested){}
            }
        }
    }
}
