using System.Diagnostics;
using System.IO.Pipes;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class ManagedStopApiChecks
{
    public static async Task<int> RunAsync()
    {
        TestIsolation.Require();
        Directory.CreateDirectory(Store.Root);
        if(File.Exists(Store.FilePath("monitor-pid.json")))throw new IOException("Stop API checks require a fresh root without a monitor.");
        var results=new List<object>();var failures=0;
        async Task Test(string name,Func<Task> body)
        {
            var watch=Stopwatch.StartNew();
            try{await body();Console.WriteLine("PASS "+name);results.Add(new{name,passed=true,elapsedMs=watch.ElapsedMilliseconds});}
            catch(Exception error)when(error is not OutOfMemoryException)
            {failures++;Console.WriteLine("FAIL "+name+": "+error);results.Add(new{name,passed=false,elapsedMs=watch.ElapsedMilliseconds,error=error.ToString()});}
        }

        foreach(var capability in new[]{new Response(false,"unknown operation"),new Response(true,"managed-stop-v0")})
        {
            await Test("R34 unsupported stop capability refuses mutation: "+capability.Message,async()=>
            {
                await using var monitor=new MonitorFixture{Capability=_=>Task.FromResult(capability)};
                var error=await FailsAsync<IOException>(()=>ManagedTaskStop.StopAsync(monitor.Id));
                Assert(error.Message.Contains("更新"),"old runtime refusal did not explain the required update");
                Assert(monitor.Requests.Select(r=>r.Operation).SequenceEqual(["stop-capability"]),"unsupported monitor received a stop or attempt request");
                Assert(monitor.ReadEntry() is {State:"Disconnected",StopRequestedAt:null},"unsupported monitor changed unknown authority");
            });
        }

        foreach(var requestOnly in new[]{false,true})
        {
            await Test("R42 legacy v1 refuses local stop-all before any stop request: "+(requestOnly?"request":"wait"),async()=>
            {
                await using var monitor=new MonitorFixture{Capability=_=>Task.FromResult(new Response(true,"managed-stop-v1"))};
                var before=File.ReadAllBytes(Store.FilePath("control.json"));
                var error=await FailsAsync<IOException>(async()=>
                {
                    if(requestOnly)await ManagedTaskStop.RequestAsync(null,default);
                    else await ManagedTaskStop.StopAsync();
                });
                Assert(error.Message.Contains("更新"),"legacy v1 was used as local stop authority instead of refusing the incompatible runtime");
                Assert(monitor.Requests.Select(request=>request.Operation).SequenceEqual(["stop-capability"]),"legacy monitor received an unscoped stop that could affect remote attempts");
                Assert(before.SequenceEqual(File.ReadAllBytes(Store.FilePath("control.json"))),"legacy refusal changed retained authority");
            });
        }

        foreach(var legacyAdapterOnly in new[]{false,true})
        {
            await Test("R42 console close refuses retired remote authority before inbox or IPC: "+(legacyAdapterOnly?"adapter":"plan"),async()=>
            {
                await using var monitor=new MonitorFixture();
                var entry=monitor.ReadEntry();
                entry.Plan=entry.Plan with{Command=new("codex",[],"remote"),RemoteExecution=legacyAdapterOnly?null:new("retired.invalid",22,"fixture","fixture","codex","/legacy",[],null,null)};
                entry.Digest=Store.Digest(entry.Plan);monitor.SaveEntry(entry);
                var before=File.ReadAllBytes(Store.FilePath("control.json"));
                var type=System.Reflection.Assembly.Load("AgentLauncher.Worker").GetType("AgentLauncher.Worker.PaneCloseStop")!;
                using var handler=(IDisposable)Activator.CreateInstance(type,[monitor.Id])!;
                var callback=(Delegate)type.GetField("handler",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(handler)!;
                callback.DynamicInvoke(2U);
                Assert(!File.Exists(Store.FilePath(Path.Combine("attempts",monitor.Id.ToString("N"),"stop-request.json"))),"retired remote console close published stop intent for an old monitor");
                Assert(monitor.Requests.Count==0,"retired remote console close contacted the monitor");
                Assert(before.SequenceEqual(File.ReadAllBytes(Store.FilePath("control.json"))),"retired remote console close changed retained authority");
            });
        }

        await Test("R42 replacing a local-capable peer with v1 cannot reinterpret stop-all",async()=>
        {
            await using var monitor=new MonitorFixture{LegacyAfterCapability=true};
            var before=File.ReadAllBytes(Store.FilePath("control.json"));
            var error=await FailsAsync<IOException>(()=>ManagedTaskStop.StopAsync());
            Assert(error.Message.Contains("unknown operation"),"replaced legacy peer did not refuse the new local operation");
            Assert(monitor.Requests.Select(request=>request.Operation).SequenceEqual(["stop-capability","stop-local"]),"peer replacement received an old unscoped stop or replay");
            Assert(before.SequenceEqual(File.ReadAllBytes(Store.FilePath("control.json")))&&monitor.CommittedAt is null,"peer replacement mutated legacy authority");
        });

        await Test("R34 caller cancellation before request preserves cancellation and unknown state",async()=>
        {
            await using var monitor=new MonitorFixture();using var cancellation=new CancellationTokenSource();cancellation.Cancel();
            await FailsAsync<OperationCanceledException>(()=>ManagedTaskStop.StopAsync(monitor.Id,cancellation.Token));
            Assert(monitor.Requests.Count==0,"pre-cancelled call sent a request");
            Assert(monitor.ReadEntry() is {State:"Disconnected",StopRequestedAt:null},"pre-cancelled call changed authority");
        });

        await Test("R34 caller cancellation after stop intent retains unknown authority",async()=>
        {
            await using var monitor=new MonitorFixture{Observe=async(_,token)=>{await Task.Delay(Timeout.Infinite,token);return null;}};
            using var cancellation=new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var stopping=ManagedTaskStop.StopAsync(monitor.Id,cancellation.Token);
            await monitor.Observed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            cancellation.Cancel();
            await FailsAsync<OperationCanceledException>(()=>stopping);
            AssertRetained(monitor);
            Assert(monitor.Requests.Count(r=>r.Operation=="stop-local")==1,"cancellation replayed the stop request");
        });

        await Test("R34 monitor stop failure retains intent and reports the authority error",async()=>
        {
            const string reason="进程归属核对失败，无法确认进程退出。";
            await using var monitor=new MonitorFixture();
            monitor.Observe=(entry,_)=>
            {
                entry.StopError=reason;monitor.SaveEntry(entry);
                return Task.FromResult<Response?>(new(true,"attempt",[entry]));
            };
            var error=await FailsAsync<IOException>(()=>ManagedTaskStop.StopAsync(monitor.Id));
            Assert(error.Message==reason,"authority failure was hidden or replaced with successful completion");
            AssertRetained(monitor);
            Assert(monitor.ReadEntry().StopError==reason,"authority stop error was cleared");
        });

        await Test("R34 lost query response retains intent without inventing terminal completion",async()=>
        {
            await using var monitor=new MonitorFixture{Observe=(_,_)=>Task.FromResult<Response?>(null)};
            await FailsAsync<IOException>(()=>ManagedTaskStop.StopAsync(monitor.Id));
            AssertRetained(monitor);
            Assert(monitor.Requests.Count(r=>r.Operation=="stop-local")==1,"lost response replayed stop");
        });

        await Test("R34 another attempt terminal record cannot confirm stop",async()=>
        {
            await using var monitor=new MonitorFixture{Observe=(entry,_)=>
            {
                entry.Plan=entry.Plan with{Id=Guid.NewGuid()};entry.Digest=Store.Digest(entry.Plan);entry.State="Settled";
                return Task.FromResult<Response?>(new(true,"attempt",[entry]));
            }};
            var error=await FailsAsync<IOException>(()=>ManagedTaskStop.StopAsync(monitor.Id));
            Assert(error.Message.Contains("身份"),"mismatched terminal identity did not explain the refusal");
            AssertRetained(monitor);
        });

        await Test("R34 only exact terminal authority completes stop",async()=>
        {
            await using var monitor=new MonitorFixture();
            monitor.Observe=(entry,_)=>
            {
                entry.State="Settled";entry.Detail="owned processes confirmed gone";monitor.SaveEntry(entry);
                return Task.FromResult<Response?>(new(true,"attempt",[entry]));
            };
            await ManagedTaskStop.StopAsync(monitor.Id);
            Assert(monitor.ReadEntry() is {State:"Settled",StopRequestedAt:not null},"exact terminal authority was not observed");
            Assert(monitor.Requests.Count(r=>r.Operation=="stop-local")==1,"terminal query replayed stop");
        });

        await Test("R34 30-second stop deadline includes capability and retains unknown intent",async()=>
        {
            await using var monitor=new MonitorFixture{Capability=async token=>
            {
                await Task.Delay(TimeSpan.FromSeconds(4),token);
                return new(true,"managed-stop-local-v2");
            }};
            // The 35-second caller guard only bounds a broken implementation. The production deadline remains 30 seconds.
            using var guard=new CancellationTokenSource(TimeSpan.FromSeconds(35));var watch=Stopwatch.StartNew();
            var error=await FailsAsync<IOException>(()=>ManagedTaskStop.StopAsync(monitor.Id,guard.Token));watch.Stop();
            Assert(!guard.IsCancellationRequested,"caller guard replaced the production deadline");
            Assert(watch.Elapsed>=TimeSpan.FromSeconds(29.5)&&watch.Elapsed<TimeSpan.FromSeconds(32),"stop did not enforce its 30-second total deadline: "+watch.Elapsed);
            Assert(error.Message.Contains("30 秒")&&error.Message.Contains("停止请求仍保留"),"deadline did not explain unconfirmed completion and retained intent");
            AssertRetained(monitor);
            Assert(monitor.Requests.Count(r=>r.Operation=="stop-local")==1&&monitor.Requests.Count(r=>r.Operation=="attempt"&&r.Digest is not null)>2,"deadline did not exercise polling after one durable stop");
            Console.WriteLine("EVIDENCE stop deadline elapsedMs="+watch.ElapsedMilliseconds+"; capabilityDelayMs=4000; state="+monitor.ReadEntry().State);
        });

        await Test("R34 stop-all drains healthy entries before throwing an unconfirmed sibling stop error",async()=>
        {
            const string lostReason="任务停止未确认：该尝试的资源组句柄丢失，无法证明后代已退出；停止仍待核对。";
            var secondPlan=new LaunchItem(Guid.NewGuid(),Guid.NewGuid(),1,"live-draining",Store.Root,new(Store.Root,"live-draining"),true,
                new("unused-live-draining.exe",[],"exe"),ResourcePolicy.AgentBudget,AgentId:"codex");
            var second=new ControlEntry{Plan=secondPlan,Digest=Store.Digest(secondPlan),State="Started",Detail="live draining"};
            var secondPolls=0;
            await using var monitor=new MonitorFixture{ExtraEntries=[second]};
            monitor.ObserveMulti=(entry,_)=>
            {
                if(entry.Plan.Id==monitor.Id)
                {
                    entry.StopError=lostReason;monitor.UpdateEntry(entry);
                    return Task.FromResult<Response?>(new(true,"attempt",[entry]));
                }
                if(++secondPolls>=2){entry.State="Settled";entry.Detail="drained";}
                monitor.UpdateEntry(entry);
                return Task.FromResult<Response?>(new(true,"attempt",[entry]));
            };
            var error=await FailsAsync<IOException>(()=>ManagedTaskStop.StopAsync());
            Assert(error.Message.Contains("资源组句柄丢失"),"missing lost-handle stop error: "+error.Message);
            Assert(secondPolls>=2&&monitor.ReadEntry(secondPlan.Id).State=="Settled","stop-all aborted before healthy sibling finished draining");
            Assert(monitor.ReadEntry(monitor.Id).StopError==lostReason&&!Store.IsTerminal(monitor.ReadEntry(monitor.Id)),"lost-handle entry did not retain nonterminal occupancy");
        });

        Store.Save(Store.FilePath("managed-stop-api-results.json"),results);
        Console.WriteLine($"RESULT {results.Count-failures} passed, {failures} failed. {Store.Root}");return failures==0?0:1;
    }

    private static void Assert(bool value,string message){if(!value)throw new Exception(message);}

    private static async Task<T> FailsAsync<T>(Func<Task> action) where T:Exception
    {
        try{await action();}catch(T error){return error;}
        throw new Exception("Expected "+typeof(T).Name+"; stop unexpectedly completed.");
    }

    private static void AssertRetained(MonitorFixture monitor)
    {
        var entry=monitor.ReadEntry();
        Assert(monitor.CommittedAt is not null&&entry.StopRequestedAt==monitor.CommittedAt,"durable stop intent was cleared or changed");
        Assert(entry.State=="Disconnected"&&!Store.IsTerminal(entry),"unknown completion became terminal");
        Assert(entry.Plan.Id==monitor.Id&&entry.Digest==monitor.Digest,"unknown attempt identity changed");
        Assert(!File.Exists(Store.ReceiptPath(monitor.Id)),"client invented a completion receipt");
        Assert(monitor.Requests.All(r=>r.Operation is "stop-capability" or "attempt" or "stop-local"),"failure triggered an unrelated authority mutation");
    }

    // The API and framing are real. Only the monitor's replies are controlled so old/blocked/failing peers
    // can be exercised without stopping processes or weakening the production deadline.
    private sealed class MonitorFixture : IAsyncDisposable
    {
        private readonly NamedPipeServerStream pipe;
        private readonly CancellationTokenSource shutdown=new(TimeSpan.FromSeconds(40));
        private readonly Task serving;
        public Guid Id {get;}=Guid.NewGuid();
        public string Digest {get;}
        public DateTimeOffset? CommittedAt {get;private set;}
        public List<Request> Requests {get;}=[];
        public TaskCompletionSource Observed {get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<CancellationToken,Task<Response>>? Capability {get;init;}
        public bool LegacyAfterCapability {get;init;}
        public Func<ControlEntry,CancellationToken,Task<Response?>>? Observe {get;set;}
        public Func<ControlEntry,CancellationToken,Task<Response?>>? ObserveMulti {get;set;}
        public IReadOnlyList<ControlEntry> ExtraEntries
        {
            init
            {
                if(value.Count==0)return;
                var ledger=Store.Read<Ledger>(Store.FilePath("control.json"))!;
                ledger.Entries.AddRange(value);
                Store.Save(Store.FilePath("control.json"),ledger);
            }
        }

        public MonitorFixture()
        {
            // Keep the same listening instance across requests; a peer never needs to launch a real monitor.
            pipe=new(Store.Pipe,PipeDirection.InOut,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
            var plan=new LaunchItem(Id,Guid.NewGuid(),1,"stop-api-fixture",Store.Root,new(Store.Root,"stop-api-fixture"),true,
                new("unused-stop-api-fixture.exe",[],"exe"),ResourcePolicy.AgentBudget,AgentId:"codex");
            Digest=Store.Digest(plan);
            SaveEntry(new(){Plan=plan,Digest=Digest,State="Disconnected",Detail="fixture has no evidence of process exit"});
            serving=ServeAsync();
        }

        public ControlEntry ReadEntry()=>ReadEntry(Id);
        public ControlEntry ReadEntry(Guid id)=>Store.Read<Ledger>(Store.FilePath("control.json"))!.Entries.Single(e=>e.Plan.Id==id);
        public void SaveEntry(ControlEntry entry)=>Store.Save(Store.FilePath("control.json"),new Ledger{BootId=Store.BootId(),Entries=[entry]});
        public void UpdateEntry(ControlEntry updated)
        {
            var ledger=Store.Read<Ledger>(Store.FilePath("control.json"))!;
            var index=ledger.Entries.FindIndex(e=>e.Plan.Id==updated.Plan.Id);
            ledger.Entries[index]=updated;
            Store.Save(Store.FilePath("control.json"),ledger);
        }

        private async Task ServeAsync()
        {
            while(!shutdown.IsCancellationRequested)
            {
                await pipe.WaitForConnectionAsync(shutdown.Token);
                try
                {
                    var request=await Ipc.ReadAsync<Request>(pipe,shutdown.Token);Requests.Add(request);
                    var reply=await ReplyAsync(request);
                    if(reply is not null)
                    {
                        await Ipc.WriteResponseAsync(pipe,reply,shutdown.Token);
                        pipe.WaitForPipeDrain();
                    }
                }
                // Caller cancellation can close a connected pipe before a full request/reply is transferred.
                catch(IOException){}
                finally{if(pipe.IsConnected)pipe.Disconnect();}
            }
        }

        private async Task<Response?> ReplyAsync(Request request)
        {
            if(request.Operation=="stop-capability")return Capability is null?new(true,"managed-stop-local-v2"):await Capability(shutdown.Token);
            if(LegacyAfterCapability)
            {
                if(request.Operation!="stop"||request.Attempt is not null)return new(false,"unknown operation");
                // Model the old peer's destructive interpretation without starting or contacting any remote process.
                var legacy=ReadEntry();legacy.StopRequestedAt=DateTimeOffset.UtcNow;legacy.State="Settled";SaveEntry(legacy);CommittedAt=legacy.StopRequestedAt;
                return new(true,"legacy unscoped stop accepted",[legacy]);
            }
            if(request.Operation=="stop-local"&&request.Attempt is null)
            {
                var ledger=Store.Read<Ledger>(Store.FilePath("control.json"))!;
                var active=ledger.Entries.Where(e=>!Store.IsTerminal(e)).ToArray();
                foreach(var item in active)item.StopRequestedAt??=DateTimeOffset.UtcNow;
                Store.Save(Store.FilePath("control.json"),ledger);
                CommittedAt??=active.FirstOrDefault()?.StopRequestedAt;
                return new(true,"stop accepted",active);
            }
            if(request.Operation=="attempt"&&ObserveMulti is not null&&request.Attempt is {} targetId)
            {
                var target=ReadEntry(targetId);
                if(request.Digest is not null&&request.Digest!=target.Digest)return new(false,"fixture requires the exact query digest");
                return await ObserveMulti(target,shutdown.Token);
            }
            if(request.Attempt!=Id||request.Operation is not ("attempt" or "stop-local"))return new(false,"fixture rejects unrelated attempts and operations");
            var entry=ReadEntry();
            if(request.Operation=="stop-local")
            {
                if(request.Digest!=Digest)return new(false,"fixture requires the exact stop digest");
                entry.StopRequestedAt??=DateTimeOffset.UtcNow;SaveEntry(entry);CommittedAt=entry.StopRequestedAt;
                return new(true,"stop accepted",[entry]);
            }
            if(request.Digest is not null&&request.Digest!=Digest)return new(false,"fixture requires the exact query digest");
            if(entry.StopRequestedAt is not null)
            {
                Observed.TrySetResult();
                if(Observe is not null)return await Observe(entry,shutdown.Token);
            }
            return new(true,"attempt",[entry]);
        }

        public async ValueTask DisposeAsync()
        {
            shutdown.Cancel();
            try{await serving;}catch(OperationCanceledException)when(shutdown.IsCancellationRequested){}
            finally{pipe.Dispose();shutdown.Dispose();}
        }
    }
}
