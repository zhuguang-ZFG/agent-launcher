using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;
using AgentLauncher.Core;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Processes;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Windows;

namespace AgentLauncher.Host.Transport;

// A private endpoint for one exact bootstrapped Monitor. This does not extend public Host RPC permissions.
internal sealed class LegacyAdmissionPipe : IDisposable
{
    private readonly HostAuthority authority;
    private readonly RootOwnerBinding owner;
    private readonly Guid bridgeId;
    private readonly LegacyAttemptKey attempt;
    private readonly string executableDigest;
    private readonly ProcessEvidence monitor;
    private readonly Job rootJob;
    private readonly Job itemJob;
    private readonly LegacyBatchMember[]? batch;
    private readonly LegacySharedBatch[]? sharedBatches;
    private readonly Dictionary<Guid, LegacyAttemptKey> members;
    private readonly IReadOnlyDictionary<Guid, Job> jobs;
    private readonly byte[] launchKey;
    private readonly NamedPipeServerStream pipe;
    private readonly CancellationTokenSource stop = new();
    private readonly Func<LegacyAdmissionRequest, CancellationToken, Task<bool>>? dropReply;
    private readonly Task serving;
    private string? monitorEpoch;
    private int requestBodiesRead;

    internal static string CreateEndpoint() => "ChipDeck-Legacy-Admission-" + Guid.NewGuid().ToString("N");
    internal string Endpoint { get; }
    internal int RequestBodiesRead => Volatile.Read(ref requestBodiesRead);

    internal LegacyAdmissionPipe(HostAuthority authority, RootOwnerBinding owner, Guid bridgeId, LegacyAttemptKey attempt,
        string executableDigest, ProcessEvidence monitor, byte[] launchKey, Job rootJob, Job itemJob,
        Func<LegacyAdmissionRequest, CancellationToken, Task<bool>>? dropReply = null,
        IReadOnlyList<LegacyAttemptLaunch>? batch = null, IReadOnlyDictionary<Guid, Job>? batchJobs = null,
        IReadOnlyList<LegacySharedBatchLaunch>? sharedBatches = null, string? endpoint = null)
    {
        if (monitor.UserSid != authority.Process.UserSid || owner.UserSid != monitor.UserSid || launchKey.Length != 32)
            throw new ContractError("OwnerIdentityMismatch");
        this.authority = authority; this.owner = owner; this.bridgeId = bridgeId; this.attempt = attempt;
        this.executableDigest = executableDigest; this.monitor = monitor; this.launchKey = launchKey.ToArray(); this.dropReply = dropReply;
        this.rootJob = rootJob; this.itemJob = itemJob;
        Endpoint = endpoint ?? CreateEndpoint();
        var frozenPrimary = batch is null ? null : HostAuthority.FreezeLegacyBatch(batch);
        this.batch = frozenPrimary?.Select(HostAuthority.DescribeLegacyMember).ToArray();
        this.sharedBatches = HostAuthority.DescribeLegacySharedBatches(HostAuthority.FreezeLegacySharedBatches(frozenPrimary, sharedBatches));
        members = this.batch is null ? new Dictionary<Guid, LegacyAttemptKey> { [attempt.AttemptId] = attempt } : this.batch
            .Concat(this.sharedBatches?.SelectMany(group => group.Members) ?? [])
            .ToDictionary(member => member.Attempt.AttemptId, member => member.Attempt);
        jobs = batchJobs is null ? new Dictionary<Guid, Job> { [attempt.AttemptId] = itemJob } : new Dictionary<Guid, Job>(batchJobs);
        if (jobs.Count != members.Count || members.Keys.Any(id => !jobs.ContainsKey(id)) ||
            !jobs.TryGetValue(attempt.AttemptId, out var primaryJob) || primaryJob != itemJob)
            throw new ContractError("OperationConflict");
        NativeIdentity.Verify(monitor); authority.VerifyDiscovery();
        VerifyMonitorCustody();
        pipe = new(Endpoint, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance, 4096, 4096);
        serving = ServeAsync();
    }

    internal void VerifyMonitorCustody()
    {
        NativeIdentity.Verify(monitor);
        if (rootJob.Handle.IsClosed || rootJob.Handle.IsInvalid || itemJob.Handle.IsClosed || itemJob.Handle.IsInvalid)
            throw new ContractError("OwnerRecoveryRequired");
        if (jobs.Values.Any(job => job.Handle.IsClosed || job.Handle.IsInvalid)) throw new ContractError("OwnerRecoveryRequired");
        using var process = Native.OpenProcess(0x1000, false, monitor.Identity.Pid);
        if (process.IsInvalid) throw new ContractError("OwnerIdentityMismatch");
        Native.Check(Native.IsProcessInJob(process, rootJob.Handle, out var member));
        if (!member) throw new ContractError("OwnerIdentityMismatch");
        NativeIdentity.Verify(monitor);
    }

    internal void BindMonitorEpoch(string epoch)
    {
        if (!LegacyAdmissionJson.ValidEpoch(epoch) || Interlocked.CompareExchange(ref monitorEpoch, epoch, null) is not null)
            throw new ContractError("OwnerEpochStale");
    }

    private async Task ServeAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            var accepted = false;
            try
            {
                await pipe.WaitForConnectionAsync(stop.Token).ConfigureAwait(false);
                accepted = true;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(2));
                VerifyPeer(); // No body or challenge is read from another OS process.
                var challenge = await LegacyAdmissionWire.ReadAsync(pipe, deadline.Token, 32).ConfigureAwait(false);
                if (challenge.Length != 32) throw new ContractError("InvalidContract");
                VerifyPeer();
                await LegacyAdmissionWire.WriteAsync(pipe, HMACSHA256.HashData(launchKey, challenge), deadline.Token).ConfigureAwait(false);
                var bytes = await LegacyAdmissionWire.ReadAsync(pipe, deadline.Token).ConfigureAwait(false);
                Interlocked.Increment(ref requestBodiesRead);
                VerifyPeer();
                var request = LegacyAdmissionJson.Read<LegacyAdmissionRequest>(bytes);
                LegacyAttemptSnapshot? snapshot = null; LegacyAttemptSnapshot[]? snapshots = null; string? error = null;
                try
                {
                    if (request.ProtocolVersion != 1 || !LegacyAdmissionJson.ValidNonce(request.Nonce) ||
                        request.Name is not ("legacy.hold" or "legacy.holdBatch" or "legacy.joinSharedBatch" or "legacy.query" or "legacy.create" or "legacy.resume" or "legacy.stop") ||
                        request.BridgeId != bridgeId || request.Owner != HostAuthority.LegacyOwner(owner) ||
                        !LegacyAdmissionJson.ValidAttempt(request.Attempt) || !members.TryGetValue(request.Attempt.AttemptId, out var member) || member != request.Attempt ||
                        (request.Name == "legacy.hold") != (request.Plan is not null) ||
                        (request.Name is "legacy.holdBatch" or "legacy.joinSharedBatch") != (request.Plans is not null) ||
                        (request.Name == "legacy.joinSharedBatch") != (request.SharedProjectJoin is not null)) throw new ContractError("OperationConflict");
                    if (Volatile.Read(ref monitorEpoch) is not { } epoch || request.MonitorEpoch != epoch) throw new ContractError("OwnerEpochStale");
                    if (request.Name == "legacy.holdBatch")
                    {
                        if (batch is null || request.Attempt != attempt) throw new ContractError("OperationConflict");
                        snapshots = authority.HoldLegacyBatch(owner, bridgeId, MatchBatch(request.Plans!, batch));
                    }
                    else if (request.Name == "legacy.joinSharedBatch")
                    {
                        var join = request.SharedProjectJoin!;
                        var joining = sharedBatches?.SingleOrDefault(group => group.Members[0].Attempt == request.Attempt);
                        if (joining is null || !LegacyAdmissionJson.ValidSharedProjectJoin(join) || join.HolderBatchId != joining.HolderBatchId ||
                            request.Plans!.Any(plan => plan?.BatchId != joining.BatchId))
                            throw new ContractError("OperationConflict");
                        snapshots = authority.JoinLegacySharedBatch(owner, bridgeId, MatchBatch(request.Plans!, joining.Members), join);
                    }
                    else snapshot = request.Name switch
                    {
                        "legacy.hold" when batch is null => authority.HoldLegacyAttempt(owner, bridgeId, request.Plan!, attempt.PlanDigest, executableDigest),
                        "legacy.hold" => throw new ContractError("OperationConflict"),
                        "legacy.create" => authority.CreateLegacyAttempt(owner, bridgeId, request.Attempt, [rootJob, jobs[request.Attempt.AttemptId]]),
                        "legacy.resume" => authority.ResumeLegacyAttempt(owner, bridgeId, request.Attempt),
                        "legacy.stop" => authority.StopLegacyAttempt(owner, bridgeId, request.Attempt),
                        _ => authority.QueryLegacyAttempt(owner, bridgeId, request.Attempt)
                    };
                }
                catch (ContractError failure) { error = failure.Code; }
                VerifyPeer();
                if (dropReply is not null && await dropReply(request, deadline.Token).ConfigureAwait(false)) continue;
                await LegacyAdmissionWire.WriteAsync(pipe, LegacyAdmissionJson.Bytes(new LegacyAdmissionResponse(1, request.Nonce, snapshot, error) { Snapshots = snapshots }), deadline.Token).ConfigureAwait(false);
                // Retain the actual peer until its final connected-response verification completes.
                _ = await pipe.ReadAsync(new byte[1], deadline.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is ContractError or IOException or OperationCanceledException or JsonException or System.Text.DecoderFallbackException or
                System.ComponentModel.Win32Exception or UnauthorizedAccessException or InvalidOperationException) { }
            finally
            {
                if (!stop.IsCancellationRequested && accepted)
                    try { pipe.Disconnect(); } catch (IOException) { }
            }
        }

        void VerifyPeer()
        {
            if (NativeIdentity.PipePeer(pipe, true) != monitor) throw new ContractError("OwnerIdentityMismatch");
            VerifyMonitorCustody();
        }
    }

    private static LegacyAttemptLaunch[] MatchBatch(LaunchItem[] plans, LegacyBatchMember[] batch)
    {
        if (plans.Length != batch.Length || plans.Any(plan => plan is null) || plans.Select(plan => plan.Id).Distinct().Count() != batch.Length)
            throw new ContractError("OperationConflict");
        var submitted = new LegacyAttemptLaunch[plans.Length];
        for (var index = 0; index < plans.Length; index++)
        {
            var plan = plans[index];
            var key = new LegacyAttemptKey(plan.Id, LaunchPlanDigest.Compute(plan));
            var member = batch.SingleOrDefault(member => member.Attempt == key) ?? throw new ContractError("OperationConflict");
            submitted[index] = new(plan, member.ExecutableDigest);
        }
        return submitted;
    }

    public void Dispose()
    {
        stop.Cancel(); pipe.Dispose();
        try { serving.GetAwaiter().GetResult(); }
        catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException or IOException) { }
        CryptographicOperations.ZeroMemory(launchKey); stop.Dispose();
    }
}
