using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Worker;

internal sealed class LegacyAdmissionBridge
{
    private readonly LegacyBridgeBootstrap bootstrap;
    private readonly LegacyAdmissionClient client;
    internal string Epoch { get; } = Guid.NewGuid().ToString("N");
    internal LegacyAttemptKey Attempt => bootstrap.Attempt;
    internal IReadOnlyList<LegacyAttemptKey> Attempts { get; }
    internal LegacyRootEnrollment? Enrollment => bootstrap.Enrollment;
    internal static bool OrdinaryRefused { get; private set; }

    private LegacyAdmissionBridge(LegacyBridgeBootstrap bootstrap)
    {
        this.bootstrap = bootstrap;
        client = new(bootstrap, Epoch);
        Attempts = (bootstrap.Batch?.Select(member => member.Attempt) ?? [bootstrap.Attempt])
            .Concat(bootstrap.SharedBatches?.SelectMany(batch => batch.Members).Select(member => member.Attempt) ?? []).ToArray();
    }

    internal static int RunMonitor()
    {
        var parent = LegacyAdmissionIdentity.InheritedParent();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var bytes = LegacyAdmissionWire.ReadAsync(Console.OpenStandardInput(), deadline.Token).GetAwaiter().GetResult();
        var bootstrap = LegacyAdmissionJson.Read<LegacyBridgeBootstrap>(bytes);
        LegacyAdmissionIdentity.Verify(parent);
        if (!LegacyAdmissionJson.ValidBootstrapEnrollment(bootstrap) || bootstrap.Role != "monitor" || bootstrap.TrustedPeer != parent ||
            bootstrap.Owner?.UserSid != parent.UserSid || LegacyAdmissionIdentity.Inspect(Environment.ProcessId).UserSid != parent.UserSid)
            throw new IOException("OwnerIdentityMismatch");
        var bridge = new LegacyAdmissionBridge(bootstrap);
        bridge.VerifyRoot();
        if (bootstrap.Enrollment is null && Directory.EnumerateFileSystemEntries(bootstrap.ScopeRoot).Any(path => Path.GetFileName(path).ToLowerInvariant() is
            "control.json" or "control.json.bak" or "attempts" or "monitor-pid.json"))
            throw new IOException("OwnerRecoveryRequired");
        LegacyAdmissionBootstrap.SelectRoot(bootstrap.ScopeRoot);
        if (Store.Root != bootstrap.ScopeRoot) throw new IOException("OwnerIdentityMismatch");
        return new Monitor(bridge).Run();
    }

#if INTEGRATION_TESTS
    // The host gate uses this to stand in for a package that never learned ownership file names.
    // Production builds do not compile the switch.
    internal static bool AssumeUnawarePackage =>
        string.Equals(Environment.GetEnvironmentVariable("AGENT_LAUNCHER_ASSUME_UNAWARE_PACKAGE"), "1", StringComparison.Ordinal);
#else
    internal static bool AssumeUnawarePackage => false;
#endif

    internal static void RefuseOrdinaryExecution()
    {
        if (AssumeUnawarePackage) return;
        var root = Store.Root;
        try { LegacyAdmissionBootstrap.RefuseOrdinary(root); }
        catch (IOException) { OrdinaryRefused = true; throw; }
    }

    internal void VerifyRoot()
    {
        LegacyAdmissionIdentity.Verify(bootstrap.TrustedPeer);
        if (LegacyAdmissionIdentity.RootIdentity(bootstrap.ScopeRoot) != bootstrap.RootIdentity) throw new IOException("OwnerIdentityMismatch");
        var markerPath = Path.Combine(bootstrap.ScopeRoot, LegacyAdmissionBootstrap.MarkerFile);
        using var file = new FileStream(markerPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is < 1 or > LegacyAdmissionJson.MaxBytes) throw new IOException("OwnerIdentityMismatch");
        var bytes = new byte[checked((int)file.Length)]; file.ReadExactly(bytes);
        var marker = LegacyAdmissionJson.Read<LegacyBridgeMarker>(bytes);
        var expected = new LegacyBridgeMarker(bootstrap.ProtocolVersion, bootstrap.BridgeId, bootstrap.ScopeRoot, bootstrap.RootIdentity,
            bootstrap.Owner, bootstrap.Attempt, bootstrap.Enrollment);
        if (marker with { Batch = null, SharedBatches = null } != expected ||
            (marker.Batch is null) != (bootstrap.Batch is null) ||
            marker.Batch is not null && !marker.Batch.SequenceEqual(bootstrap.Batch!) ||
            !LegacyAdmissionJson.SharedBatchesEqual(marker.SharedBatches, bootstrap.SharedBatches))
            throw new IOException("OwnerIdentityMismatch");
    }

    internal void Acknowledge()
    {
        VerifyRoot();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        LegacyAdmissionWire.WriteAsync(Console.OpenStandardOutput(), LegacyAdmissionJson.Bytes(new LegacyBridgeAcknowledgement(bootstrap.ProtocolVersion,
            bootstrap.BridgeId, Store.Root, LegacyAdmissionIdentity.RootIdentity(Store.Root), Epoch)), deadline.Token).GetAwaiter().GetResult();
    }

    internal LegacyAttemptSnapshot[] HoldAll(LaunchItem[] plans, LegacySharedProjectJoin? join)
    {
        VerifyRoot();
        if (join is not null) return client.JoinSharedBatchAsync(plans, join).GetAwaiter().GetResult();
        return bootstrap.Batch is not null ? client.HoldBatchAsync(plans).GetAwaiter().GetResult() : [client.HoldAsync(plans[0]).GetAwaiter().GetResult()];
    }

    internal LaunchItem[] RequireReservation(Request request)
    {
        if (request.RequestId == Guid.Empty || request.Items is not { Length: >= 1 and <= ResourcePolicy.MaxConcurrentAgents } || request.Attempt is not null || request.Epoch is not null ||
            request.Digest is not null || request.DraftRevision is not null || request.PolicyHash is not null || request.PlanDigest is not null ||
            request.EnabledSlotIds is not null || request.Policy is not null || request.TaskEntryId is not null || request.Release is not null || request.Reattach is not null || request.Enrollment is not null ||
            request.StatusEpoch is not null || request.StatusSignature is not null)
            throw new IOException("InvalidInput");
        if (request.Items.Any(plan => plan is null)) throw new IOException("InvalidInput");
        var plans = request.Items.Select(LaunchPlanDigest.Freeze).ToArray();
        foreach (var plan in plans) LegacyAdmissionJson.RequirePlan(plan);
        var batchId = plans[0].BatchId;
        var members = bootstrap.Batch;
        if (request.SharedProjectJoin is { } join)
        {
            if (!LegacyAdmissionJson.ValidSharedProjectJoin(join) ||
                bootstrap.SharedBatches?.SingleOrDefault(candidate => candidate.BatchId == batchId) is not { } batch ||
                batch.HolderBatchId != join.HolderBatchId || plans.Any(plan => !plan.Shared))
                throw new IOException("OperationConflict");
            members = batch.Members;
        }
        else if (bootstrap.SharedBatches is { } catalog && batchId != catalog[0].HolderBatchId)
            throw new IOException("OperationConflict");

        LegacyAttemptKey[] attempts = members?.Select(member => member.Attempt).ToArray() ?? [bootstrap.Attempt];
        if (plans.Length != attempts.Length || plans.Select(plan => plan.Id).Distinct().Count() != plans.Length ||
            plans.Any(plan => !attempts.Contains(new LegacyAttemptKey(plan.Id, LaunchPlanDigest.Compute(plan)))))
            throw new IOException("OperationConflict");
        if (members is null ? plans[0].Shared : plans.Any(plan => plan.BatchId != batchId || plan.Id == batchId))
            throw new IOException("OperationConflict");
        return plans;
    }

    internal LegacyAttemptSnapshot Query(Request request)
    {
        return Query(BoundAttempt(request));
    }

    internal LegacyAttemptSnapshot Query()
    {
        return Query(bootstrap.Attempt);
    }

    internal LegacyAttemptSnapshot Query(LegacyAttemptKey attempt)
    {
        VerifyRoot();
        if (!Attempts.Contains(attempt)) throw new IOException("OperationConflict");
        return client.QueryAsync(attempt).GetAwaiter().GetResult();
    }

    internal LegacyAttemptSnapshot Create(Request request)
    {
        return client.CreateAsync(BoundAttempt(request)).GetAwaiter().GetResult();
    }

    internal LegacyAttemptSnapshot Resume(Request request)
    {
        return client.ResumeAsync(BoundAttempt(request)).GetAwaiter().GetResult();
    }

    internal LegacyAttemptSnapshot Stop(Request request)
    {
        return client.StopAsync(BoundAttempt(request)).GetAwaiter().GetResult();
    }

    internal void RequireAttempt(Request request)
    {
        _ = BoundAttempt(request);
    }

    private LegacyAttemptKey BoundAttempt(Request request)
    {
        VerifyRoot();
        if (request.RequestId == Guid.Empty || request.Items is not null || request.DraftRevision is not null ||
            request.PolicyHash is not null || request.PlanDigest is not null || request.EnabledSlotIds is not null || request.Policy is not null ||
            request.TaskEntryId is not null || request.Release is not null || request.Reattach is not null || request.Enrollment is not null || request.SharedProjectJoin is not null ||
            request.StatusEpoch is not null || request.StatusSignature is not null)
            throw new IOException("InvalidInput");
        var attempt = Attempts.SingleOrDefault(member => member.AttemptId == request.Attempt && member.PlanDigest == request.Digest)
            ?? throw new IOException("OperationConflict");
        if (request.Epoch != Epoch) throw new IOException("OwnerEpochStale");
        return attempt;
    }
}
