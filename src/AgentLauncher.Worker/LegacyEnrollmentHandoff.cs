using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Worker;

internal sealed partial class Monitor
{
    private LegacyCutoverOffer? cutoverOffer;
    private byte[]? cutoverLedgerBytes;
    private JsonObject? enrolledHistory;
    private byte[]? enrolledLedgerBytes;
    private byte[]? enrolledHistoryModel;

    private Response OfferDrainedForCutover(Request request)
    {
        RequireCutoverRequest(request,false);
        var observed=ObserveDispatchDrain(request);
        if(!observed.Ok)return observed;
        var bytes=ReadControlBytes();
        var stored=ReadEnrollmentLedger(bytes);
        if(stored.SchemaVersion!=LedgerMigration.DispatchFencedSchemaVersion||stored.DispatchFenceId!=request.RequestId||
            stored.BootId!=ledger.BootId||stored.Pools.Count!=0||stored.Entries.Any(entry=>!Store.IsTerminal(entry)))
            throw new IOException("EvidenceIncomplete");
        ClaimArchive.Validate(stored);
        var offer=new LegacyCutoverOffer(request.RequestId,epoch,Store.Root,LegacyAdmissionIdentity.RootIdentity(Store.Root),
            HashControl(bytes),root!.Handle.DangerousGetHandle().ToInt64());
        if(offer.RootJobHandle<=0)throw new IOException("OwnerIdentityMismatch");
        cutoverOffer=offer;cutoverLedgerBytes=bytes;
        return new(true,"已核对原根排空；尚未移交执行权",Epoch:epoch,CutoverOffer:offer);
    }

    private Response RetireDrainedForCutover(Request request,LegacyBridgeProcess host)
    {
        RequireCutoverRequest(request,true);
        var enrollment=request.Enrollment!;
        if(cutoverOffer is not {} offer||cutoverLedgerBytes is null||enrollment.PriorMonitor!=LegacyAdmissionIdentity.Inspect(Environment.ProcessId)||
            enrollment.FenceId!=offer.FenceId||enrollment.PriorMonitorEpoch!=offer.MonitorEpoch||enrollment.ScopeRoot!=offer.ScopeRoot||
            enrollment.RootIdentity!=offer.RootIdentity||enrollment.PriorLedgerSha256!=offer.LedgerSha256||
            root is null||root.Handle.DangerousGetHandle().ToInt64()!=offer.RootJobHandle)
            throw new IOException("OwnerIdentityMismatch");
        var observed=ObserveDispatchDrain(request);
        if(!observed.Ok)return observed;
        VerifyEnrollmentOwner(enrollment,host);
        var bytes=ReadControlBytes();
        if(!bytes.AsSpan().SequenceEqual(cutoverLedgerBytes))throw new IOException("OwnerEpochStale");
        var stored=ReadEnrollmentLedger(bytes);
        ClaimArchive.Validate(stored);
        RequireUnusedHostedAttempts(stored,EnrolledAttemptIds(enrollment));
        var document=ParseControl(bytes);
        document["SchemaVersion"]=LedgerMigration.HostEnrolledSchemaVersion;
        document["HostEnrollment"]=JsonSerializer.SerializeToNode(enrollment,Store.Json);
        var next=JsonSerializer.SerializeToUtf8Bytes(document,Store.Json);
        if(next.Length+128*1024>LedgerBudget)throw new IOException("控制账本没有接入增长余量；未裁剪历史。");
        var enrolled=ReadEnrollmentLedger(next);
        if(enrolled.HostEnrollment!=enrollment||enrolled.DispatchFenceId!=request.RequestId)throw new IOException("InvalidContract");
        // Once publication is attempted, its outcome may be uncertain. Never resume old maintenance writes.
        retireRequested=true;
        WriteControlProjection(bytes,document,next);
        ledger=enrolled;
        // Keep old serving closed even when acknowledgement delivery subsequently fails.
        return new(true,"原根已写入 Host 接入账本；等待原进程退出证明",Epoch:epoch,
            CutoverOffer:offer with{LedgerSha256=HashControl(next)});
    }

    private void RequireCutoverRequest(Request request,bool retiring)
    {
        if(admissionBridge is not null||request.RequestId==Guid.Empty||request.Epoch!=epoch||request.Items is not null||
            request.Attempt is not null||request.Digest is not null||request.StatusEpoch is not null||request.StatusSignature is not null||
            request.DraftRevision is not null||request.PolicyHash is not null||request.PlanDigest is not null||request.EnabledSlotIds is not null||
            request.Policy is not null||request.TaskEntryId is not null||request.Release is not null||request.Reattach is not null||request.SharedProjectJoin is not null||
            (retiring?!LegacyAdmissionJson.ValidEnrollment(request.Enrollment):request.Enrollment is not null))
            throw new IOException("InvalidInput");
        if(ledgerBroken)throw new IOException(ledgerBrokenDetail);
    }

    private static void VerifyEnrollmentOwner(LegacyRootEnrollment enrollment,LegacyBridgeProcess host)
    {
        LegacyAdmissionIdentity.Verify(host);
        if(enrollment.Owner.UserSid!=host.UserSid||LegacyAdmissionIdentity.RootIdentity(Store.Root)!=enrollment.RootIdentity)
            throw new IOException("OwnerIdentityMismatch");
        var marker=LegacyAdmissionJson.Read<LegacyBridgeMarker>(ReadBounded(Store.FilePath(LegacyAdmissionBootstrap.MarkerFile),LegacyAdmissionJson.MaxBytes));
        var version=enrollment.SharedBatches is not null?6:enrollment.Batch is not null?4:2;
        var expected=new LegacyBridgeMarker(version,enrollment.BridgeId,enrollment.ScopeRoot,enrollment.RootIdentity,
            enrollment.Owner,enrollment.Attempt,enrollment);
        if(marker with{Batch=null,SharedBatches=null}!=expected||(marker.Batch is null)!=(enrollment.Batch is null)||
            marker.Batch is not null&&!marker.Batch.SequenceEqual(enrollment.Batch!)||
            !LegacyAdmissionJson.SharedBatchesEqual(marker.SharedBatches,enrollment.SharedBatches))throw new IOException("OwnerIdentityMismatch");
        using var owner=JsonDocument.Parse(ReadBounded(Store.FilePath(".chipdeck-owner.json"),LegacyAdmissionJson.MaxBytes));
        var value=owner.RootElement;
        var process=value.GetProperty("processIdentity");
        if(value.GetProperty("ownerId").GetString()!=enrollment.Owner.OwnerId||value.GetProperty("ownerEpoch").GetString()!=enrollment.Owner.OwnerEpoch||
            value.GetProperty("restoreGeneration").GetString()!=enrollment.Owner.RestoreGeneration||
            value.GetProperty("hostAuthorityId").GetString()!=enrollment.Owner.HostAuthorityId||value.GetProperty("authorityEpoch").GetString()!=enrollment.Owner.AuthorityEpoch||
            value.GetProperty("hostClaimId").GetString()!=enrollment.Owner.RootClaimId||value.GetProperty("userSid").GetString()!=host.UserSid||
            value.GetProperty("logonSessionId").GetString()!=host.LogonSessionId||value.GetProperty("bootIdentity").GetString()!=host.BootIdentity||
            value.GetProperty("state").GetString()!="starting"||value.GetProperty("dataRoot").GetProperty("rootId").GetString()!=enrollment.Owner.RootId||
            process.GetProperty("pid").GetInt32()!=host.Pid||process.GetProperty("startedAt").GetString()!=host.StartedAt||
            process.GetProperty("executableDigest").GetString()!=host.ExecutableDigest)
            throw new IOException("OwnerIdentityMismatch");
        using var identity=JsonDocument.Parse(ReadBounded(Store.FilePath(".chipdeck-root.json"),LegacyAdmissionJson.MaxBytes));
        if(identity.RootElement.GetProperty("restoreGeneration").GetString()!=enrollment.Owner.RestoreGeneration||
            identity.RootElement.GetProperty("dataRoot").GetProperty("rootId").GetString()!=enrollment.Owner.RootId)
            throw new IOException("OwnerIdentityMismatch");
        LegacyAdmissionIdentity.Verify(host);
    }

    private void ValidateHostedStartup()
    {
        if(ledgerBroken||ledger.Pools.Count!=0)throw new IOException("OwnerRecoveryRequired");
        if(admissionBridge!.Enrollment is not {} enrollment)
        {
            if(ledger.Entries.Count!=0||ledger.TaskClaims.Count!=0||ledger.HostEnrollment is not null)
                throw new IOException("OwnerRecoveryRequired");
            return;
        }
        if(ledger.SchemaVersion!=LedgerMigration.HostEnrolledSchemaVersion||ledger.HostEnrollment!=enrollment||
            ledger.DispatchFenceId!=enrollment.FenceId||ledger.BootId!=Store.BootId()||ledger.Entries.Any(entry=>!Store.IsTerminal(entry)))
            throw new IOException("OwnerRecoveryRequired");
        var enrolledAttempts=admissionBridge!.Attempts.Select(member=>member.AttemptId).ToHashSet();
        RequireUnusedHostedAttempts(ledger,enrolledAttempts);
        enrolledLedgerBytes=ReadControlBytes();
        var stored=ReadEnrollmentLedger(enrolledLedgerBytes);
        if(JsonSerializer.Serialize(stored,Store.Json)!=JsonSerializer.Serialize(ledger,Store.Json))throw new IOException("OwnerEpochStale");
        enrolledHistory=ParseControl(enrolledLedgerBytes);
        enrolledHistoryModel=HistoryModel(ledger,enrolledAttempts);
    }

    private static IEnumerable<Guid> EnrolledAttemptIds(LegacyRootEnrollment enrollment)=>
        (enrollment.Batch?.Select(member=>member.Attempt.AttemptId)??[enrollment.Attempt.AttemptId])
        .Concat(enrollment.SharedBatches?.SelectMany(batch=>batch.Members).Select(member=>member.Attempt.AttemptId)??[]);

    private void RequireUnusedHostedAttempts(Ledger history,IEnumerable<Guid> attempts)
    {
        foreach(var attempt in attempts)RequireUnusedHostedAttempt(history,attempt);
    }

    private void RequireUnusedHostedAttempt(Ledger history,Guid attempt)
    {
        if(history.Entries.Any(entry=>entry.Plan.Id==attempt)||ClaimArchive.FindByAttempt(history,attempt) is not null||
            Directory.EnumerateFileSystemEntries(Store.Root,"attempts").Any()&&
            Directory.EnumerateFileSystemEntries(Store.FilePath("attempts"),attempt.ToString("N")).Any())
            throw new IOException("OperationConflict");
    }

    private void VerifyEnrolledLedgerForAdmission()
    {
        if(admissionBridge!.Enrollment is null)return;
        if(enrolledLedgerBytes is null)throw new IOException("OwnerRecoveryRequired");
        if(!ReadControlBytes().AsSpan().SequenceEqual(enrolledLedgerBytes))throw new IOException("OwnerEpochStale");
    }

    private void SaveEnrolledLedger()
    {
        var enrollment=admissionBridge!.Enrollment!;
        var enrolledAttempts=admissionBridge!.Attempts.Select(member=>member.AttemptId).ToHashSet();
        if(enrolledHistory is null||enrolledLedgerBytes is null||enrolledHistoryModel is null||ledger.HostEnrollment!=enrollment||
            ledger.SchemaVersion!=LedgerMigration.HostEnrolledSchemaVersion||ledger.DispatchFenceId!=enrollment.FenceId||
            !HistoryModel(ledger,enrolledAttempts).AsSpan().SequenceEqual(enrolledHistoryModel))
            throw new IOException("OwnerRecoveryRequired");
        var next=(JsonObject)enrolledHistory.DeepClone();
        if(next["Entries"] is not JsonArray entries)throw new IOException("InvalidContract");
        var current=ledger.Entries.Where(entry=>enrolledAttempts.Contains(entry.Plan.Id)).ToArray();
        if(current.Select(entry=>entry.Plan.Id).Distinct().Count()!=current.Length)throw new IOException("OwnerRecoveryRequired");
        foreach(var entry in current)entries.Add(JsonSerializer.SerializeToNode(entry,Store.Json));
        var bytes=JsonSerializer.SerializeToUtf8Bytes(next,Store.Json);
        if(bytes.Length>LedgerBudget)throw new IOException("控制账本容量不足；未裁剪旧历史或原占用。");
        WriteControlProjection(enrolledLedgerBytes,next,bytes);
        enrolledLedgerBytes=bytes;
    }

    private static byte[] HistoryModel(Ledger source,IReadOnlySet<Guid> attempts)=>JsonSerializer.SerializeToUtf8Bytes(new
    {
        source.SchemaVersion,source.DispatchFenceId,source.HostEnrollment,source.BootId,
        Entries=source.Entries.Where(entry=>!attempts.Contains(entry.Plan.Id)).ToArray(),source.Pools,source.TaskClaims,source.TaskClaimArchive
    },Store.Json);

    private void WriteControlProjection(byte[] expected,JsonObject document,byte[] next)
    {
        // Same mutex as Store.Save, held across exact old-byte comparison and atomic replacement.
        var key=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(ledgerPath).ToUpperInvariant())));
        using var gate=new Mutex(false,@"Local\AgentLauncher-file-"+key);bool own;
        try{own=gate.WaitOne(2000);}catch(AbandonedMutexException){own=true;}
        if(!own)throw new IOException("控制账本正在写入，未移交或覆盖。");
        try
        {
            if(!ReadControlBytes().AsSpan().SequenceEqual(expected))throw new IOException("OwnerEpochStale");
            Store.Save(ledgerPath,document);
            if(!ReadControlBytes().AsSpan().SequenceEqual(next))throw new IOException("OwnerRecoveryRequired");
        }
        finally{gate.ReleaseMutex();}
    }

    private byte[] ReadControlBytes()=>ReadBounded(ledgerPath,(int)LedgerBudget);
    private static byte[] ReadBounded(string path,int maximum)
    {
        using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
        if(file.Length is <=0||file.Length>maximum)throw new IOException("InvalidContract");
        var bytes=new byte[checked((int)file.Length)];file.ReadExactly(bytes);
        if(file.ReadByte()!=-1)throw new IOException("OwnerEpochStale");
        return bytes;
    }
    private static string HashControl(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static Ledger ReadEnrollmentLedger(byte[] bytes)
    {
        _=ParseControl(bytes);
        return LedgerMigration.Accept(JsonSerializer.Deserialize<Ledger>(bytes,Store.Json)??throw new IOException("InvalidContract"));
    }
    private static JsonObject ParseControl(byte[] bytes)
    {
        using var parsed=JsonDocument.Parse(bytes);
        CheckKeys(parsed.RootElement);
        return JsonNode.Parse(bytes) as JsonObject??throw new IOException("InvalidContract");
        static void CheckKeys(JsonElement value)
        {
            if(value.ValueKind==JsonValueKind.Object)
            {
                var names=new HashSet<string>(StringComparer.Ordinal);
                foreach(var property in value.EnumerateObject())
                {
                    if(!names.Add(property.Name))throw new IOException("InvalidContract");
                    CheckKeys(property.Value);
                }
            }
            else if(value.ValueKind==JsonValueKind.Array)foreach(var item in value.EnumerateArray())CheckKeys(item);
        }
    }
}
