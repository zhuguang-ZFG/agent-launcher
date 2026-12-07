using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Worker;

internal sealed partial class Monitor
{
    private bool hostedLedgerPending;
    private readonly HashSet<Guid> hostedCreateSubmitted=[];
    private readonly HashSet<Guid> hostedResumeSubmitted=[];

    private void VerifyHostedCustody()
    {
        admissionBridge!.VerifyRoot();
        if(root is null||!root.Members().Contains(Environment.ProcessId))throw new IOException("OwnerIdentityMismatch");
    }

    private void RefreshHostedAdmission()
    {
        try
        {
            VerifyHostedCustody();
            if(ledgerBroken)throw new IOException(ledgerBrokenDetail);
            var snapshots=admissionBridge!.Attempts.Where(attempt=>HostedEntry(attempt.AttemptId) is not null)
                .Select(admissionBridge.Query).ToArray();
            if(hostedLedgerPending&&snapshots.Length==0)throw new IOException("OwnerRecoveryRequired");
            ApplyHostedSnapshots(snapshots);
            // Recover a failed publication only after observing and saving every projected attempt.
            hostedLedgerPending=false;
            blocked=null;
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            // Disconnection, empty Jobs and a dead parent do not settle common admission.
            blocked="Host 原尝试尚未核实，保留原占用："+error.Message;
        }
    }

    private Response HandleHostedAdmission(Request request)
    {
        if(request.Operation!="reserve"&&request.SharedProjectJoin is not null)throw new IOException("InvalidInput");
        VerifyHostedCustody();
        if(ledgerBroken&&request.Operation is not ("attempt" or "bridge-query" or "query" or "stop" or "stop-local"))
            throw new IOException(ledgerBrokenDetail);
        if(request.Operation=="stop-capability")return new(true,ManagedTaskStop.Capability,Epoch:epoch);
        if(request.Operation=="status")
        {
            RefreshHostedAdmission();
            // Historical status uses the original paging protocol. Bound Host evidence is returned by query/attempt.
            return new(blocked is null,blocked??"已核对原 Host 尝试",ledger.Entries.ToArray(),Epoch:epoch,
                AdmissionBlockedReason:blocked);
        }
        if(request.Operation=="reserve")
        {
            if(ledger.DispatchFenceId is not null&&admissionBridge!.Enrollment is null)throw new IOException(DispatchFencedReason);
            var plans=admissionBridge!.RequireReservation(request);
            var attempts=admissionBridge.Attempts;
            if(ledger.Pools.Count!=0||ledger.Entries.Any(entry=>!Store.IsTerminal(entry)&&
                (entry.Epoch!=epoch||!attempts.Any(attempt=>attempt.AttemptId==entry.Plan.Id&&attempt.PlanDigest==entry.Digest)||
                LaunchPlanDigest.Compute(entry.Plan)!=entry.Digest)))
                throw new IOException("OperationConflict");
            var existing=plans.Select(plan=>HostedEntry(plan.Id)).ToArray();
            if(existing.Any(entry=>entry is not null)&&existing.Any(entry=>entry is null))throw new IOException("OwnerRecoveryRequired");
            foreach(var plan in plans)
            {
                var prior=HostedEntry(plan.Id);
                if(prior is null)RequireUnusedHostedAttempt(ledger,plan.Id);
                else if(prior.Digest!=LaunchPlanDigest.Compute(plan)||prior.Epoch!=epoch||LaunchPlanDigest.Compute(prior.Plan)!=prior.Digest)
                    throw new IOException("OperationConflict");
            }
            ControlEntry[] entries=[];
            if(existing.All(entry=>entry is null))
            {
                var policy=ResourcePolicy.SnapshotFor(new ResourceSettings(),0,0);
                entries=plans.Select(plan=>new ControlEntry{Plan=plan,Digest=LaunchPlanDigest.Compute(plan),Epoch=epoch,PolicySnapshot=policy,
                    Mode=policy.Mode,JobMemoryLimit=0,PlanningBytes=0,PhysicalFloor=0,CommitFloor=0,CpuRate=0,Pool=ResourcePolicy.PoolIndependent}).ToArray();
                foreach(var entry in entries)Ipc.EnsureEntryRepresentable(entry);
            }
            // Refuse an already restored ledger before acquiring Host resources. Publication still CAS-checks later changes.
            VerifyEnrolledLedgerForAdmission();
            var held=admissionBridge.HoldAll(plans,request.SharedProjectJoin);
            if(held.Length!=plans.Length||held.Select(snapshot=>snapshot.Attempt.AttemptId).Distinct().Count()!=held.Length||
                held.Any(snapshot=>!plans.Any(plan=>plan.Id==snapshot.Attempt.AttemptId&&LaunchPlanDigest.Compute(plan)==snapshot.Attempt.PlanDigest)))
                throw new IOException("InvalidContract");
            if(entries.Length==0)
            {
                ApplyHostedSnapshots(held);
                return HostedReservationResponse("原 Host 占用与旧预约已记录",held);
            }
            if(held.Any(snapshot=>snapshot.DurablePhase!="held"))throw new IOException("OwnerRecoveryRequired");
            ledger.Entries.AddRange(entries);
            ApplyHostedSnapshots(held,publish:true);
            return HostedReservationResponse("Host 已保留槽位与物理工程，旧预约已发布",held);
        }
        if(request.Operation is not ("attempt" or "bridge-query" or "query" or "begin" or "resume" or "stop" or "stop-local"))
            throw new IOException("Host 原尝试不支持此操作，未调用旧执行或释放路径。");
        if(request.Operation=="attempt"&&!admissionBridge!.Attempts.Any(attempt=>attempt.AttemptId==request.Attempt))
        {
            if(request.Enrollment is not null)throw new IOException("InvalidInput");
            return Attempt(request); // Historical read only; never mapped to Host execution authority.
        }
        admissionBridge!.RequireAttempt(request);
        if(request.Operation is "attempt" or "bridge-query" or "query")
        {
            var observed=admissionBridge.Query(request);
            if(ledgerBroken||HostedEntry(observed.Attempt.AttemptId) is null)
                return new(true,"已核对原 Host 回执，旧账本记录等待核对",Epoch:epoch,
                    AdmissionBlockedReason:ledgerBroken?ledgerBrokenDetail:blocked??"原 Host 回执尚未完整发布到旧账本。",HostAttempt:observed);
            ApplyHostedSnapshot(observed);
            return HostedResponse("已按原尝试核对 Host 回执",observed);
        }
        var original=ledger.Entries.SingleOrDefault(entry=>entry.Plan.Id==request.Attempt)??throw new IOException("OwnerRecoveryRequired");
        if(original.Digest!=request.Digest||original.Epoch!=epoch||LaunchPlanDigest.Compute(original.Plan)!=original.Digest)
            throw new IOException("OperationConflict");
        if(request.Operation=="begin")
        {
            if(hostedCreateSubmitted.Contains(original.Plan.Id)||hostedLedgerPending||original.State!="Pending"||original.StopRequestedAt is not null)throw new IOException("OperationConflict");
            var held=admissionBridge.Query(request);
            if(held.DurablePhase!="held")throw new IOException("OperationConflict");
            if(!jobs.ContainsKey(original.Plan.Id))jobs.Add(original.Plan.Id,new Job(Store.JobName(original.Plan.Id),openOnly:true));
            if(jobs[original.Plan.Id].Members().Length!=0)throw new IOException("OwnerIdentityMismatch");
            hostedCreateSubmitted.Add(original.Plan.Id);
            original.State="Creating";original.Detail="已提交原 Host 创建；结果未知时只回查";
            PersistHostedIntent();
            var created=admissionBridge.Create(request);
            ApplyHostedSnapshot(created);
            return HostedResponse("Host 已在原 Job 中创建挂起进程",created);
        }
        if(request.Operation=="resume")
        {
            if(hostedResumeSubmitted.Contains(original.Plan.Id)||hostedLedgerPending||original.State!="Creating"||original.StopRequestedAt is not null)throw new IOException("OperationConflict");
            var registered=admissionBridge.Query(request);
            if(registered.DurablePhase!="registered"||registered.ResumeState!="not-submitted")throw new IOException("OperationConflict");
            hostedResumeSubmitted.Add(original.Plan.Id);
            original.Detail="已提交原 Host 恢复；结果未知时只回查";
            PersistHostedIntent();
            var resumed=admissionBridge.Resume(request);
            ApplyHostedSnapshot(resumed);
            return HostedResponse("Host 已恢复原受管进程",resumed);
        }
        // A targeted stop is the only settlement path. Never terminate the shared root Job here.
        original.StopRequestedAt??=DateTimeOffset.UtcNow;
        original.Detail="已请求原 Host 停止；等待原 Job 排空证据";
        Exception? publicationError=null;
        try{PersistHostedIntent();}
        catch(Exception error)when(error is not OutOfMemoryException){publicationError=error;}
        LegacyAttemptSnapshot stopped;
        try{stopped=admissionBridge.Stop(request);}
        catch(Exception error)when(publicationError is not null&&error is not OutOfMemoryException)
        {
            throw new IOException("旧停止意图未持久化，原 Host 停止也未确认；保留原占用："+error.Message,
                new AggregateException(publicationError,error));
        }
        if(publicationError is not null)
            throw new IOException("Host 已返回原停止回执，但旧停止意图未持久化；旧账本保留原占用，需回查核对。",publicationError);
        ApplyHostedSnapshot(stopped);
        return HostedResponse("已核对原 Host 停止与资源结算",stopped);
    }

    private void PersistHostedIntent()
    {
        try{Save();}
        catch
        {
            hostedLedgerPending=true;
            throw;
        }
        // Save serializes the whole ledger, so a successful publication contains every in-memory entry.
        hostedLedgerPending=false;
    }

    private void ApplyHostedSnapshot(LegacyAttemptSnapshot snapshot)
    {
        ApplyHostedSnapshots([snapshot]);
    }

    private void ApplyHostedSnapshots(LegacyAttemptSnapshot[] snapshots,bool publish=false)
    {
        if(snapshots.Length==0)return;
        if(snapshots.Select(snapshot=>snapshot.Attempt.AttemptId).Distinct().Count()!=snapshots.Length)
            throw new IOException("InvalidContract");
        var projections=snapshots.Select(snapshot=>
        {
            var entry=HostedEntry(snapshot.Attempt.AttemptId)??throw new IOException("OwnerRecoveryRequired");
            if(entry.Digest!=snapshot.Attempt.PlanDigest||entry.Epoch!=epoch||LaunchPlanDigest.Compute(entry.Plan)!=entry.Digest)
                throw new IOException("OperationConflict");
            var state=snapshot.DurablePhase switch
            {
                "held" => hostedCreateSubmitted.Contains(entry.Plan.Id)?"Creating":"Pending",
                "registered" or "resume-requested" => "Creating",
                "running" => "Running",
                "stopped" when snapshot.ParentExited==true&&snapshot.JobEmpty==true&&snapshot.ResumeState=="stopped" => "Settled",
                _ => throw new IOException("EvidenceIncomplete")
            };
            if(Store.IsTerminal(entry)&&state!="Settled")throw new IOException("OwnerIdentityMismatch");
            return (Entry:entry,Snapshot:snapshot,State:state,Detail:"Host 原尝试："+snapshot.DurablePhase+" / "+snapshot.ResumeState,
                Previous:(entry.State,entry.Detail,entry.ExitCode));
        }).ToArray();
        foreach(var projection in projections)
        {
            if(projection.Snapshot.DurablePhase is "registered" or "resume-requested" or "running" or "stopped")
                hostedCreateSubmitted.Add(projection.Entry.Plan.Id);
            if(projection.Snapshot.DurablePhase is "resume-requested" or "running" or "stopped")
                hostedResumeSubmitted.Add(projection.Entry.Plan.Id);
        }
        if(publish||hostedLedgerPending||projections.Any(projection=>projection.Entry.State!=projection.State||
            projection.Entry.Detail!=projection.Detail||projection.Entry.ExitCode!=projection.Snapshot.ExitCode))
        {
            foreach(var projection in projections)
            {
                projection.Entry.State=projection.State;projection.Entry.Detail=projection.Detail;
                projection.Entry.ExitCode=projection.Snapshot.ExitCode;
            }
            try{PersistHostedIntent();}
            catch
            {
                // Restore every local projection together when its atomic publication is not confirmed.
                foreach(var projection in projections)
                    (projection.Entry.State,projection.Entry.Detail,projection.Entry.ExitCode)=projection.Previous;
                throw;
            }
        }
        if(!hostedLedgerPending)blocked=null;
    }

    private Response HostedResponse(string message,LegacyAttemptSnapshot snapshot)=>
        new(true,message,HostedEntry(snapshot.Attempt.AttemptId) is {} entry?[entry]:[],Epoch:epoch,HostAttempt:snapshot);

    private Response HostedReservationResponse(string message,LegacyAttemptSnapshot[] snapshots)=>
        new(true,message,snapshots.Select(snapshot=>HostedEntry(snapshot.Attempt.AttemptId)??throw new IOException("OwnerRecoveryRequired")).ToArray(),
            Epoch:epoch,HostAttempt:snapshots.Length==1?snapshots[0]:null);

    private ControlEntry? HostedEntry(Guid attempt)=>ledger.Entries.SingleOrDefault(entry=>entry.Plan.Id==attempt);
}
