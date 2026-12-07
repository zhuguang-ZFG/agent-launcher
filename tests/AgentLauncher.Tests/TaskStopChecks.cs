using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using AgentLauncher.Core;
using AgentLauncher.Windows;

internal static class TaskStopChecks
{
    public static async Task<int> RunAsync(bool cutover = false)
    {
        AgentLauncher.Tests.TestIsolation.Require();
        if(Environment.GetEnvironmentVariable("AGENT_LAUNCHER_FAKE_SAMPLE")!="1")throw new IOException("Stop checks require a fake sample.");
        Directory.CreateDirectory(Store.Root);var cwd=Store.FilePath("stop-cwd");Directory.CreateDirectory(cwd);
        var config=new Configuration();config.Draft.Project=cwd;config.Draft.Resource.Mode="practical";Store.Save(Store.FilePath("configuration.json"),config);
        SshAgent.PreferGitSshTools();var oldPath=Environment.GetEnvironmentVariable("PATH");
        Environment.SetEnvironmentVariable("PATH",AppContext.BaseDirectory+Path.PathSeparator+oldPath);
        var workers=new List<Process>();var plans=new List<LaunchItem>();var results=new List<object>();var failures=0;
        var ownedMonitors=new List<Process>();
        void Assert(bool ok,string message){if(!ok)throw new Exception(message);}
        async Task Test(string name,Func<Task> body)
        {try{await body();Console.WriteLine("PASS "+name);results.Add(new{name,passed=true});}catch(Exception error){failures++;Console.WriteLine("FAIL "+name+": "+error);results.Add(new{name,passed=false,error=error.ToString()});}}
        LaunchItem Item(string name,string[]? argv=null,string kind="agent")
        {
            var id=Guid.NewGuid();var item=new LaunchItem(id,Guid.NewGuid(),1,name,cwd,PhysicalDirectory.Workspace(cwd),true,
                new(Environment.ProcessPath!,argv??["--pane-ready",Store.FilePath(id.ToString("N")+".ready"),Store.FilePath(id.ToString("N")+".release")],"exe"),
                kind=="git"?ResourcePolicy.GitBudget:ResourcePolicy.AgentBudget,kind,AgentId:kind=="agent"?"codex":null);
            plans.Add(item);return item;
        }
        async Task Reserve(params LaunchItem[] items)
        {var response=await Ipc.EnsureAsync(new("reserve",Guid.NewGuid(),items));Assert(response.Ok,response.Message);PinMonitor();}
        Process PinMonitor()
        {
            var pid=Store.Read<int>(Store.FilePath("monitor-pid.json"));
            var existing=ownedMonitors.FirstOrDefault(p=>p.Id==pid&&!p.HasExited);if(existing is not null)return existing;
            var process=Process.GetProcessById(pid);_ = process.Handle;
            var book=Store.Read<Ledger>(Store.FilePath("control.json"));
            if(!string.Equals(process.MainModule?.FileName,Store.WorkerPath,StringComparison.OrdinalIgnoreCase)||book?.BootId!=Store.BootId()
                ||Math.Abs((File.GetLastWriteTimeUtc(Store.FilePath("monitor-pid.json"))-process.StartTime.ToUniversalTime()).TotalSeconds)>3)
            {process.Dispose();throw new IOException("Fixture monitor identity mismatch");}
            ownedMonitors.Add(process);return process;
        }
        Process Start(LaunchItem plan,string? barrier=null,bool console=false,Dictionary<string,string>? environment=null)
        {
            var start=new ProcessStartInfo(Store.WorkerPath){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,RedirectStandardInput=true};
            start.ArgumentList.Add(console?"pane":"run");start.ArgumentList.Add(plan.Id.ToString());
            if(barrier is not null)start.Environment["AGENT_LAUNCHER_STOP_BARRIER"]=barrier;
            if(environment is not null)foreach(var pair in environment)start.Environment[pair.Key]=pair.Value;
            var process=Process.Start(start)!;workers.Add(process);process.StandardInput.Close();_ = process.StandardOutput.ReadToEndAsync();_ = process.StandardError.ReadToEndAsync();return process;
        }
        async Task Wait(Func<bool> ready,string failure,int seconds=12)
        {var watch=Stopwatch.StartNew();while(!ready()){Assert(watch.Elapsed<TimeSpan.FromSeconds(seconds),failure);await Task.Delay(40);}}
        async Task<Receipt> Started(LaunchItem plan)
        {await Wait(()=>Store.Read<Receipt>(Store.ReceiptPath(plan.Id)) is {Phase:"Started"},"no Started receipt: "+plan.Name);return Store.Read<Receipt>(Store.ReceiptPath(plan.Id))!;}
        bool Alive(Receipt receipt)
        {try{using var process=Process.GetProcessById(receipt.Pid);return !process.HasExited&&process.StartTime.ToFileTimeUtc()==receipt.ProcessTime;}catch(ArgumentException){return false;}}
        async Task<ControlEntry> Entry(LaunchItem plan)
        {var response=await Ipc.EnsureAsync(new("attempt",Guid.NewGuid(),Attempt:plan.Id,Digest:Store.Digest(plan)));Assert(response.Ok&&response.Entries is {Length:1},response.Message);return response.Entries![0];}
        async Task ExpectFailure(Func<Task> action,string message)
        {try{await action();throw new Exception("Expected failure: "+message);}catch(IOException){}}
        try
        {
            if(!cutover)
            {
            await Test("R42 local stop capability leaves retained remote stop intent untouched",async()=>
            {
                var remote=new LaunchItem(Guid.NewGuid(),Guid.NewGuid(),1,"retained-remote",cwd,PhysicalDirectory.Workspace(cwd),true,
                    new("codex",[],"remote"),0,AgentId:"codex",RemoteExecution:new("retired.invalid",22,"fixture","fixture","codex","/legacy",[],null,null));
                var retained=new ControlEntry{Plan=remote,Digest=Store.Digest(remote),State="Disconnected",StopRequestedAt=DateTimeOffset.UtcNow.AddMinutes(-1),Detail="retained remote stop outcome is unknown"};
                var expected=JsonSerializer.Serialize(retained,Store.Json);
                Store.Save(Store.FilePath("control.json"),new Ledger{BootId=Store.BootId(),Entries=[retained]});
                var capability=await Ipc.EnsureAsync(new("stop-capability",Guid.NewGuid()));PinMonitor();
                Assert(capability.Ok&&capability.Message=="managed-stop-local-v2","monitor does not distinguish local-only stop from legacy remote-capable v1");
                var local=Item("local-pending");await Reserve(local);await ManagedTaskStop.StopAsync();
                Assert((await Entry(local)) is {State:"Revoked",StopRequestedAt:not null},"local capability did not stop the local pending attempt");
                var response=await Ipc.SendAsync(new("attempt",Guid.NewGuid(),Attempt:remote.Id,Digest:retained.Digest));
                Assert(response.Ok&&response.Entries is {Length:1}&&JsonSerializer.Serialize(response.Entries[0],Store.Json)==expected,"local stop-all changed an existing remote stop intent or invented terminal evidence");
            });
            await Test("R34 single stop affects only its attempt and duplicate stop is safe",async()=>
            {
                var first=Item("first");var second=Item("second");await Reserve(first,second);Start(first);Start(second);
                var one=await Started(first);var two=await Started(second);using var firstJob=new Job(Store.JobName(first.Id),openOnly:true);using var secondJob=new Job(Store.JobName(second.Id),openOnly:true);
                Assert(firstJob.Members().Contains(one.Pid)&&secondJob.Members().Contains(two.Pid),"missing owned memberships");
                var invalid=await Ipc.SendAsync(new("stop",Guid.NewGuid(),Attempt:first.Id,Digest:Store.Digest(second)));
                Assert(!invalid.Ok&&Alive(one)&&Alive(two),"wrong digest affected a task");
                await ManagedTaskStop.StopAsync(first.Id);
                Assert(!Alive(one)&&Alive(two)&&firstJob.Members().Length==0&&secondJob.Members().Contains(two.Pid),"single stop affects only its attempt");
                Assert(Store.IsTerminal(await Entry(first)),"first lacks terminal authority");
                await ManagedTaskStop.StopAsync(first.Id);Assert(Alive(two),"duplicate stop affected second");
                await ManagedTaskStop.StopAsync(second.Id);
            });
            await Test("R34 stop-all drains children and preserves unrelated Job and Git preparation",async()=>
            {
                using var outsideRoot=new Job(Store.RootJob+"-outside-"+Guid.NewGuid().ToString("N"),root:true);using var outsideJob=new Job(Store.RootJob+"-outside-item-"+Guid.NewGuid().ToString("N"));
                using var outside=new ProtectedProcess(new(Environment.ProcessPath!,["--hold","20000"],"exe"),cwd,outsideRoot,outsideJob,createNoWindow:true);outside.Resume();
                try
                {
                    var childFile=Store.FilePath("managed-child.pid");var first=Item("tree",["--spawn-child","20000","20000",childFile]);var second=Item("all-second");var git=Item("preparation",["--hold","8000"],"git");
                    await Reserve(first,second,git);Start(first);Start(second);Start(git);var one=await Started(first);var two=await Started(second);var preparation=await Started(git);
                    await Wait(()=>File.Exists(childFile),"missing descendant");using var descendant=Process.GetProcessById(int.Parse(File.ReadAllText(childFile)));var descendantTime=descendant.StartTime.ToFileTimeUtc();
                    using var firstJob=new Job(Store.JobName(first.Id),openOnly:true);using var secondJob=new Job(Store.JobName(second.Id),openOnly:true);
                    Assert(firstJob.Members().Contains(descendant.Id),"descendant escaped owned job");
                    await ManagedTaskStop.StopAsync();
                    Assert(firstJob.Members().Length==0&&secondJob.Members().Length==0&&!Alive(one)&&!Alive(two)&&!Alive(new Receipt("Started",descendant.Id,descendantTime,null,"",DateTimeOffset.UtcNow)),"stop-all did not drain owned tree");
                    Assert(Store.IsTerminal(await Entry(first))&&Store.IsTerminal(await Entry(second)),"EveryAttemptIsTerminal");
                    Assert(!outside.Process.HasExited&&outsideJob.Members().Contains(outside.Process.Id)&&Alive(preparation),"unrelated Job or Git preparation was killed");
                    await Wait(()=>!Alive(preparation),"Git did not finish naturally");
                }
                finally{Native.Check(Native.TerminateJobObject(outsideJob.Handle,1));outside.Process.WaitForExit(3000);}
            });
            await Test("R34 Pending revocation prevents late begin and unknown attempt refuses success",async()=>
            {
                var plan=Item("pending");await Reserve(plan);await ManagedTaskStop.StopAsync(plan.Id);
                var entry=await Entry(plan);Assert(entry.State=="Revoked"&&entry.StopRequestedAt is not null,"pending not durably revoked");
                var begin=await Ipc.SendAsync(new("begin",Guid.NewGuid(),Attempt:plan.Id));Assert(!begin.Ok,"late begin accepted");
                await ExpectFailure(()=>ManagedTaskStop.StopAsync(Guid.NewGuid()),"missing attempt");
            });
            await Test("R34 Creating stop interleaves before resume and survives monitor restart",async()=>
            {
                var plan=Item("creating");var barrier=Store.FilePath("creating-barrier");await Reserve(plan);Start(plan,barrier);await Wait(()=>File.Exists(barrier+".ready"),"creation barrier not reached");
                var created=Store.Read<Receipt>(Store.ReceiptPath(plan.Id))!;Assert(created.Phase=="CreatedSuspended"&&Alive(created),"not suspended at race boundary");
                using var job=new Job(Store.JobName(plan.Id),openOnly:true);
                var request=await ManagedTaskStop.RequestAsync(plan.Id,default);Assert(request[0].StopRequestedAt is not null,"intent not durable");
                var monitor=PinMonitor();monitor.Kill();await monitor.WaitForExitAsync();
                await Ipc.EnsureMonitorAsync();PinMonitor();File.WriteAllText(barrier+".release","release");await ManagedTaskStop.StopAsync(plan.Id);
                Assert(job.Members().Length==0&&!Alive(created)&&!File.Exists(plan.Command.Arguments[1]),"late resume executed fixture after stop");
                Assert(Store.IsTerminal(await Entry(plan)),"restarted monitor lost intent");
            });
            await Test("R34 dead embedded runner settles only after owned Job empties",async()=>
            {
                var plan=Item("dead-runner");await Reserve(plan);var runner=Start(plan);var receipt=await Started(plan);using var job=new Job(Store.JobName(plan.Id),openOnly:true);
                Store.Save(Store.FilePath(Path.Combine("attempts",plan.Id.ToString("N"),"embedded.json")),new{Pid=runner.Id});runner.Kill();await runner.WaitForExitAsync();
                Assert(Alive(receipt),"fixture did not survive runner death");await ManagedTaskStop.StopAsync(plan.Id);
                Assert(job.Members().Length==0&&!Alive(receipt)&&Store.IsTerminal(await Entry(plan)),"dead runner did not settle from empty Job");
                Assert(Store.Read<Receipt>(Store.ReceiptPath(plan.Id))?.Phase=="Started","invented exit receipt");
            });
            await Test("R34 actual console close persists intent while monitor is down",async()=>
            {
                var plan=Item("console-close");await Reserve(plan);
                using var terminal=new ConPtyHost(80,24);
                using var runner=terminal.Start(new(Store.WorkerPath,["pane",plan.Id.ToString()],"exe"),cwd,[]);runner.Resume();
                var output=new byte[8192];var startedAt=Stopwatch.StartNew();
                while(Store.Read<Receipt>(Store.ReceiptPath(plan.Id)) is not {Phase:"Started"})
                {terminal.ReadOutput(output,TimeSpan.FromMilliseconds(40),default);Assert(startedAt.Elapsed<TimeSpan.FromSeconds(12),"console did not start");}
                var receipt=await Started(plan);using var job=new Job(Store.JobName(plan.Id),openOnly:true);
                var monitor=PinMonitor();monitor.Kill();await monitor.WaitForExitAsync();
                terminal.Dispose(); // The real ConPTY close boundary used by Windows Terminal.
                await Wait(()=>File.Exists(Store.FilePath(Path.Combine("attempts",plan.Id.ToString("N"),"stop-request.json"))),"console did not persist stop inbox");
                await Wait(()=>runner.Process.HasExited,"console runner did not exit");
                var watch=Stopwatch.StartNew();while(!Store.IsTerminal(await Entry(plan))){Assert(watch.Elapsed<TimeSpan.FromSeconds(12),"console stop not reconciled");await Task.Delay(100);}
                PinMonitor();Assert(job.Members().Length==0&&!Alive(receipt),"console close left task alive");
                await ManagedTaskStop.StopAsync(plan.Id);
            });
            await Test("R34 duplicate pane cannot own a close handler or stop the original",async()=>
            {
                var plan=Item("duplicate");await Reserve(plan);Start(plan);var receipt=await Started(plan);
                using var duplicate=Start(plan,console:true);await duplicate.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
                Assert(duplicate.ExitCode!=0&&Alive(receipt)&&!File.Exists(Store.FilePath(Path.Combine("attempts",plan.Id.ToString("N"),"stop-request.json"))),"duplicate changed original ownership");
                await ManagedTaskStop.StopAsync(plan.Id);
            });
            await Test("R34 mismatched console inbox cannot stop either owned attempt",async()=>
            {
                var first=Item("inbox-first");var second=Item("inbox-second");await Reserve(first,second);Start(first);Start(second);var one=await Started(first);var two=await Started(second);
                Store.Save(Store.FilePath(Path.Combine("attempts",first.Id.ToString("N"),"stop-request.json")),new AttemptStopIntent(second.Id,Store.Digest(second),DateTimeOffset.UtcNow));
                await Ipc.SendAsync(new("status",Guid.NewGuid()));Assert(Alive(one)&&Alive(two)&&(await Entry(first)).StopRequestedAt is null,"mismatched inbox changed authority");
                await ManagedTaskStop.StopAsync(second.Id);Assert(Alive(one)&&!Alive(two),"invalid first inbox starved second stop");
                Assert((await Entry(first)).Detail.Contains("停止请求"),"invalid inbox not reported on first attempt");await ManagedTaskStop.StopAsync(first.Id);
            });
            await Test("R34 monitor retires cleanly on cross-package upgrade while custody retains live Job",async()=>
            {
                var plan=Item("upgrade-live");await Reserve(plan);Start(plan);var receipt=await Started(plan);
                var oldMonitor=PinMonitor();
                var retire=await Ipc.SendAsync(new("retire-for-upgrade",Guid.NewGuid()));
                Assert(retire.Ok,"monitor refused safe upgrade handoff: "+retire.Message);
                await oldMonitor.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Assert(oldMonitor.ExitCode==0&&Alive(receipt),"old monitor did not exit cleanly or killed live task");
                using(var preserved=new Job(Store.JobName(plan.Id),openOnly:true))Assert(preserved.Members().Contains(receipt.Pid),"custody lost live Job handle across monitor upgrade");
                var refreshed=await Ipc.EnsureMonitorAsync();PinMonitor();
                Assert(refreshed.Ok,"new monitor failed to assume authority after upgrade: "+refreshed.Message);
                await ManagedTaskStop.StopAsync(plan.Id);
                Assert(!Alive(receipt)&&Store.IsTerminal(await Entry(plan)),"new monitor did not drain preserved task");
            });
            await Test("R34 operator-confirmed lost-job release requires dead parent and unblocks new launches",async()=>
            {
                using var liveParent=Process.Start(new ProcessStartInfo(Environment.ProcessPath!){UseShellExecute=false,CreateNoWindow=true,ArgumentList={"--hold","20000"}})!;
                workers.Add(liveParent);
                var lostPlan=Item("lost-handle-item");
                var lostEntry=new ControlEntry{Plan=lostPlan,Digest=Store.Digest(lostPlan),State="Started",StopRequestedAt=DateTimeOffset.UtcNow,StopError="任务停止未确认：该尝试的资源组句柄丢失",Detail="lost handle"};
                var ledger=Store.Read<Ledger>(Store.FilePath("control.json"))??new Ledger{BootId=Store.BootId()};
                ledger.Entries.Add(lostEntry);Store.Save(Store.FilePath("control.json"),ledger);
                Store.Save(Store.ReceiptPath(lostPlan.Id),new Receipt("Started",liveParent.Id,liveParent.StartTime.ToUniversalTime().ToFileTimeUtc(),null,"已启动进程（不代表任务完成）",DateTimeOffset.UtcNow));
                var oldMonitor=PinMonitor();oldMonitor.Kill();await oldMonitor.WaitForExitAsync();
                var blockedStatus=await Ipc.EnsureMonitorAsync();PinMonitor();
                Assert(!blockedStatus.Ok&&blockedStatus.ReconcileOffered==true,"lost-handle entry did not block launches with reconcile offered");
                var unconfirmed=await Ipc.SendAsync(new("release-lost-jobs",Guid.NewGuid(),Release:new("Gone","missing confirm",false)));
                Assert(!unconfirmed.Ok&&!Store.IsTerminal(await Entry(lostPlan)),"unconfirmed operator release was accepted");
                var whileAlive=await Ipc.SendAsync(new("release-lost-jobs",Guid.NewGuid(),Release:new("Gone","parent still running",true)));
                Assert(!whileAlive.Ok&&!Store.IsTerminal(await Entry(lostPlan)),"operator release settled an entry whose recorded parent is still alive");
                liveParent.Kill();await liveParent.WaitForExitAsync();
                var autoReconcile=await Ipc.SendAsync(new("reconcile",Guid.NewGuid()));
                Assert(!autoReconcile.Ok&&!Store.IsTerminal(await Entry(lostPlan)),"automatic reconcile settled an unprovable tree without reboot");
                var released=await Ipc.SendAsync(new("release-lost-jobs",Guid.NewGuid(),Release:new("Gone","已核对父进程与子工具均已退出",true)));
                Assert(released.Ok&&Store.IsTerminal(await Entry(lostPlan)),"operator release did not settle dead-parent lost-handle entry: "+released.Message);
                Assert(File.Exists(Store.OperatorReleasePath(lostPlan.Id)),"operator release did not persist operator-release.json before settling");
                await ManagedTaskStop.StopAsync();
            });
            }
            else
            await Test("F06 legacy dispatch fence survives monitor replacement without stopping active work",async()=>
            {
                var running=Item("fence-running");var pending=Item("fence-pending");var permitted=Item("fence-permitted");
                var grantedBarrier=Store.FilePath("cutover-granted-barrier");
                await Reserve(running,pending,permitted);
                Start(running);var live=await Started(running);
                Start(permitted,environment:new(){["AGENT_LAUNCHER_CUTOVER_RESUME_BARRIER"]=grantedBarrier});
                await Wait(()=>File.Exists(grantedBarrier+".ready"),"cutover runner did not receive its original resume grant");
                var monitor=PinMonitor();var epoch=(await Entry(permitted)).Epoch!;var id=Guid.NewGuid();
                var request=new Request("fence-dispatch-for-cutover",id,Epoch:epoch);
                var observation=request with{Operation="observe-dispatch-drain"};
                Assert(!(await Ipc.SendAsync(observation)).Ok,"unfenced monitor confirmed drain");
                Assert(!(await Ipc.SendAsync(request with{Epoch="stale"})).Ok,"stale monitor epoch installed a fence");
                var ledgerPath=Store.FilePath("control.json");var beforeFence=File.ReadAllBytes(ledgerPath);
                using(File.Open(ledgerPath,FileMode.Open,FileAccess.Read,FileShare.Read))
                {
                    Assert(!(await Ipc.SendAsync(request)).Ok,"write denial returned a durable fence acknowledgement");
                    Assert(!(await Ipc.SendAsync(observation)).Ok,"unpublished fence confirmed drain");
                    Assert(!(await Ipc.SendAsync(new("begin",Guid.NewGuid(),Attempt:pending.Id))).Ok,"write denial reopened admission in the live monitor");
                    Assert(File.ReadAllBytes(ledgerPath).AsSpan().SequenceEqual(beforeFence),"failed fence publication changed the original ledger");
                }
                var fenced=await Ipc.SendAsync(request);
                Assert(fenced.Ok,"durable legacy admission fence was not installed: "+fenced.Message);
                var record=Store.Read<Ledger>(ledgerPath);
                Assert(record?.SchemaVersion==LedgerMigration.DispatchFencedSchemaVersion&&record.DispatchFenceId==id,
                    "the original fence identity was not persisted in the fenced ledger format");
                Assert((await Ipc.SendAsync(request)).Ok&&!(await Ipc.SendAsync(request with{RequestId=Guid.NewGuid()})).Ok,"fence reply was not idempotent or accepted a competing cutover");
                Assert(!(await Ipc.SendAsync(observation)).Ok&&!File.Exists(permitted.Command.Arguments[1]),"in-flight original resume grant was treated as drained");
                Assert(!(await Ipc.SendAsync(new("resume",Guid.NewGuid(),Attempt:permitted.Id,Epoch:epoch,Digest:Store.Digest(permitted)))).Ok&&Alive(live),
                    "the fence issued another resume grant or stopped existing work");
                File.WriteAllText(grantedBarrier+".release","release");var allowed=await Started(permitted);
                Assert(Alive(allowed)&&!(await Ipc.SendAsync(observation)).Ok,"the pre-fence resume grant did not remain an unsettled original effect");
                Assert(!(await Ipc.SendAsync(new("begin",Guid.NewGuid(),Attempt:pending.Id))).Ok&&(await Entry(pending)).State=="Pending","fence consumed the old pending reservation");
                var beforeRestart=await Ipc.EnsureMonitorAsync();
                Assert(beforeRestart.Ok&&beforeRestart.AdmissionHardBlockedReason is {Length:>0},"status hid the fence or made current work unavailable");
                monitor.Kill();await monitor.WaitForExitAsync();
                var restarted=await Ipc.EnsureMonitorAsync();var replacement=PinMonitor();
                Assert(replacement.Id!=monitor.Id&&restarted.Ok&&restarted.Epoch!=epoch&&restarted.AdmissionHardBlockedReason==beforeRestart.AdmissionHardBlockedReason,"replacement monitor lost the fence");
                Assert((await Ipc.SendAsync(request with{Epoch=restarted.Epoch})).Ok,"replacement could not confirm original fence");
                Assert(!(await Ipc.SendAsync(observation)).Ok,"stale observation epoch was accepted");
                observation=observation with{Epoch=restarted.Epoch};
                Assert(!(await Ipc.SendAsync(observation)).Ok,"replacement monitor reported drain with active work");
                var newItem=Item("fence-new");
                Assert(!(await Ipc.SendAsync(new("reserve",Guid.NewGuid(),[newItem]))).Ok&&!(await Ipc.SendAsync(new("begin",Guid.NewGuid(),Attempt:pending.Id))).Ok&&Alive(live),"replacement admitted new work or lost existing custody");
                var observeBarrier=Store.FilePath($"observe-{id:N}");
                File.WriteAllText(observeBarrier+".arm", "arm");
                using(var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(8)))
                using(var pipe=new NamedPipeClientStream(".",Store.Pipe,PipeDirection.InOut,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly))
                {
                    await pipe.ConnectAsync(deadline.Token);
                    await Ipc.WriteAsync(pipe,observation,deadline.Token);
                    await Wait(()=>File.Exists(observeBarrier+".ready"),"Monitor did not pause after decoding the drain observation",5);
                    var beforeObservation=File.ReadAllBytes(ledgerPath);
                    Store.Save(Store.FilePath(Path.Combine("attempts",pending.Id.ToString("N"),"stop-request.json")),
                        new AttemptStopIntent(pending.Id,Store.Digest(pending),DateTimeOffset.UtcNow));
                    File.WriteAllText(observeBarrier+".release", "release");
                    var reply=await Ipc.ReadResponseAsync(pipe,deadline.Token);
                    Assert(!reply.Ok&&reply.Epoch==restarted.Epoch,"observation certified a root with unsettled work");
                    // The Monitor still holds this connection, so its independent refresh cannot consume the inbox yet.
                    Assert(File.ReadAllBytes(ledgerPath).AsSpan().SequenceEqual(beforeObservation),"drain observation consumed a pending stop intent and rewrote the ledger");
                }
                var revoked=await Entry(pending);
                Assert(revoked.State=="Revoked"&&revoked.StopRequestedAt is not null,"normal Monitor refresh did not process the same stop intent");
                await ManagedTaskStop.StopAsync(running.Id);await ManagedTaskStop.StopAsync(pending.Id);
                Assert(!(await Ipc.SendAsync(observation)).Ok,"another original attempt was still running");
                await ManagedTaskStop.StopAsync(permitted.Id);
                Assert(!Alive(live)&&Store.IsTerminal(await Entry(running))&&Store.IsTerminal(await Entry(pending)),"fence blocked exact legacy stop or revocation");
                Assert(!Alive(allowed)&&Store.IsTerminal(await Entry(permitted)),"pre-fence grant was not settled on the original attempt");
                Assert(!(await Ipc.SendAsync(observation with{RequestId=Guid.NewGuid()})).Ok,"another cutover ID got drain evidence");
                using(var rootJob=new Job(Store.RootJob,openOnly:true))
                using(var extra=new ProtectedProcess(new(Environment.ProcessPath!,["--hold","10000"],"exe"),cwd,[rootJob],createNoWindow:true))
                {
                    Assert(!(await Ipc.SendAsync(observation)).Ok,"terminal ledger alone masked a live member of the root Job");
                    extra.AbortBeforeResume();
                }
                var drained=await Ipc.SendAsync(observation);
                Assert(drained.Ok,"the fenced empty root did not confirm drain: "+drained.Message);
                using(File.Open(ledgerPath,FileMode.Open,FileAccess.Read,FileShare.None))
                {
                    Assert(!(await Ipc.SendAsync(observation)).Ok,"an unreadable ledger certified drain");
                    Assert(!(await Ipc.SendAsync(request with{Epoch=restarted.Epoch})).Ok,"an unreadable ledger certified a durable fence");
                    Assert(!(await Ipc.SendAsync(new("reserve",Guid.NewGuid(),[newItem]))).Ok,"unreadable on-disk fence reopened live admission");
                }
                Assert((await Ipc.SendAsync(request with{Epoch=restarted.Epoch})).Ok,"read access restored but the original fence could not be verified");
            });
        }
        finally
        {
            foreach(var plan in plans.Where(p=>p.RemoteExecution is null))try{using var job=new Job(Store.JobName(plan.Id),openOnly:true);Native.Check(Native.TerminateJobObject(job.Handle,1));}catch(System.ComponentModel.Win32Exception){}
            foreach(var process in workers){try{if(!process.HasExited){process.Kill();process.WaitForExit(3000);}}catch(InvalidOperationException){}process.Dispose();}
            try
            {
                using var rootJob=new Job(Store.RootJob,openOnly:true);
                using var custodyDocument=JsonDocument.Parse(File.ReadAllText(Store.FilePath("custody.json")));
                var record=custodyDocument.RootElement;using var custody=Process.GetProcessById(record.GetProperty("Pid").GetInt32());
                _ = custody.Handle;
                if(record.GetProperty("BootId").GetString()==Store.BootId()&&rootJob.Members().Length==0&&string.Equals(custody.MainModule?.FileName,Store.WorkerPath,StringComparison.OrdinalIgnoreCase)
                    &&Math.Abs((custody.StartTime.ToUniversalTime()-record.GetProperty("Started").GetDateTimeOffset().UtcDateTime).TotalSeconds)<2)
                {custody.Kill();custody.WaitForExit(3000);}
            }
            catch(Exception error)when(error is IOException or ArgumentException or System.ComponentModel.Win32Exception or InvalidOperationException){}
            foreach(var monitor in ownedMonitors){try{if(!monitor.HasExited){monitor.Kill();monitor.WaitForExit(3000);}}catch(InvalidOperationException){}monitor.Dispose();}
            Environment.SetEnvironmentVariable("PATH",oldPath);Store.Save(Store.FilePath(cutover?"legacy-cutover-results.json":"task-stop-results.json"),results);
        }
        Console.WriteLine($"RESULT {results.Count-failures} passed, {failures} failed. {Store.Root}");return failures==0?0:1;
    }
}
