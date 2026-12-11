using System.Security.Cryptography;
using System.Text.Json.Serialization;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Host.Transport;
using Microsoft.Win32;

namespace AgentLauncher.Host.Authority;

// An initial state of the original authority record, never a second deployment journal.
internal sealed record MachineProvisioningIntent(
    int SchemaVersion, string ProvisioningId, string OperationId, string PlanDigest, string RequestDigest,
    long Revision, string Phase, AuthorityPlan FrozenPlan, string StoreIdentity, string LockIdentity,
    string AuthorityId, string AuthorityEpoch, ProcessEvidence ProvisionerProcess,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? HandoffNonce = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ProvisioningPayloadStageReceipt? PayloadStage = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ServiceConfigurationDigest = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ProvisioningReceipt? ProvisionedReceipt = null);

// Persisted only in the original HostAuthority record. The receipt binds copied
// protected bytes and physical identities to the frozen provisioning operation.
internal sealed record ProvisioningPayloadStageReceipt(int SchemaVersion, string ProvisioningId, string OperationId,
    string PlanDigest, string PayloadDigest, string RawManifestDigest, string CanonicalManifestDigest,
    string StoreIdentity, string BinDirectoryIdentity, string TargetDirectoryIdentity, string ManifestFileIdentity,
    string ClosureDigest, int FileCount, long TotalBytes);

internal sealed record ProvisioningReceipt(int SchemaVersion, string ProvisioningId, string OperationId, string PlanDigest,
    string RequestDigest, string HandoffNonce, string AuthorityId, string AuthorityEpoch, string StoreIdentity,
    string LockIdentity, string PayloadDigest, string RawManifestDigest, string CanonicalManifestDigest,
    string ServiceConfigurationDigest, ProcessEvidence ServiceProcess, string PublishedAt, string HealthState);

// Persisted in the original record before any machine payload or SCM removal.
// The committed phase is the protected retirement tombstone; the original
// provisioning intent is dropped only in that final record.
internal sealed record DecommissionIntent(int SchemaVersion, string OperationId, string PlanDigest,
    string OriginalRecordDigest, long OriginalRevision, string AuthorityId, string AuthorityEpoch,
    string StoreIdentity, string BinDirectoryIdentity, string TargetDirectoryIdentity,
    string PayloadDigest, string ServiceConfigurationDigest,
    long Revision, string Phase, string ScmState, string PayloadState, string RecordedAt,
    string? PreviousPayloadDigest = null, string? PreviousTargetDirectoryIdentity = null);

internal sealed partial class HostAuthority
{
    private MachineProvisioningIntent? machineProvisioningIntent;
    private ProvisioningPayloadStageProof? provisioningPayloadStageProof;
    private CoordinatorServiceRegistrationProof? provisioningRegistrationProof;

    // Isolated storage kernel only: the held authority does not prove exclusive creation of a protected
    // machine directory. A production caller must supply that independent primitive before CLI exposure.
    // Payload evidence here is the already observed frozen request, not a protected-stage revalidation.
    // This state proves neither deployment, service identity, nor readiness.
    internal MachineProvisioningIntent PrepareProvisioning(AuthorityPlanResult frozenPlan, string operationId)
    {
        lock (sync)
        {
            RequireProvisioningWriter();
            if (!GuidText(operationId)) throw Recovery();
            ValidateFrozenProvisioningPlan(frozenPlan);
            if (machineProvisioningIntent is { } original)
            {
                if (original.SchemaVersion != 2 || original.OperationId != operationId || original.PlanDigest != frozenPlan.PlanDigest ||
                    !SameCanonical(original.FrozenPlan, frozenPlan.Plan)) throw Recovery();
                return CopyProvisioning(original);
            }
            var record = ValidatePrevious(publishedRecord, directory, registry, productVersion);
            if (!EmptyForProvisioning(record) || record.CoordinationKind != "isolated") throw Recovery();
            if (NativeIdentity.Current() != Process || frozenPlan.Plan.Policy.ClientSids.Length != 1 ||
                frozenPlan.Plan.Policy.ClientSids[0] != Process.UserSid) throw Recovery();
            VerifyProvisioningObservations(frozenPlan.Plan);
            var candidate = new MachineProvisioningIntent(2, Guid.NewGuid().ToString("D"), operationId,
                frozenPlan.PlanDigest, string.Empty, 1, "intent-recorded",
                AuthorityJson.Read<AuthorityPlan>(AuthorityJson.Bytes(frozenPlan.Plan)), directory.IdentityKey,
                lockIdentity.Key, Descriptor.AuthorityId, Descriptor.AuthorityEpoch, Process);
            candidate = candidate with { RequestDigest = ProvisioningRequestDigest(candidate) };
            PublishProvisioning(candidate);
            return CopyProvisioning(candidate);
        }
    }

    internal MachineProvisioningIntent BeginPayloadStaging(string operationId, string planDigest)
    {
        lock (sync)
        {
            RequireProvisioningWriter();
            var original = RequireCurrentProvisioning(operationId, planDigest);
            if (original.SchemaVersion != 2 || original.Phase != "intent-recorded" || original.Revision != 1 ||
                original.PayloadStage is not null || original.ServiceConfigurationDigest is not null ||
                !WriterAuthorized()) throw Recovery();
            var next = original with { Revision = 2, Phase = "payload-staging-intent" };
            PublishProvisioning(next);
            return CopyProvisioning(next);
        }
    }

    internal MachineProvisioningIntent CompletePayloadStaging(string operationId, string planDigest,
        ProvisioningPayloadStageProof proof)
    {
        ArgumentNullException.ThrowIfNull(proof);
        lock (sync)
        {
            RequireProvisioningWriter();
            var original = RequireCurrentProvisioning(operationId, planDigest);
            if (!proof.IsNative) throw Recovery();
            proof.VerifyStillValid();
            var receipt = proof.Receipt;
            ValidatePayloadStageReceipt(original, receipt);
            if (original.SchemaVersion != 2 || original.Phase != "payload-staging-intent" || original.Revision != 2 ||
                original.PayloadStage is not null || !WriterAuthorized()) throw Recovery();
            var next = original with { Revision = 3, Phase = "payload-staged", PayloadStage = receipt };
            PublishProvisioning(next);
            try { proof.VerifyStillValid(); }
            catch { faulted = true; throw; }
            provisioningPayloadStageProof = proof;
            return CopyProvisioning(next);
        }
    }

    // Storage transition fixture only; a serialized receipt cannot attest to
    // live filesystem handles and is rejected for the fixed machine store.
    internal MachineProvisioningIntent CompletePayloadStagingForTest(string operationId, string planDigest,
        ProvisioningPayloadStageReceipt receipt)
    {
        if (StringComparer.OrdinalIgnoreCase.Equals(directory.Path, FixedCoordinationStore.ResolvePath())) throw Recovery();
        lock (sync)
        {
            RequireProvisioningWriter();
            var original = RequireCurrentProvisioning(operationId, planDigest);
            ValidatePayloadStageReceipt(original, receipt);
            if (original.SchemaVersion != 2 || original.Phase != "payload-staging-intent" || original.Revision != 2 ||
                original.PayloadStage is not null || !WriterAuthorized()) throw Recovery();
            var next = original with { Revision = 3, Phase = "payload-staged", PayloadStage = receipt };
            PublishProvisioning(next);
            return CopyProvisioning(next);
        }
    }

    // Must be flushed before CreateService. If a crash leaves a named service,
    // exact name/configuration alone is not enough to adopt it for this operation.
    internal MachineProvisioningIntent BeginScmCreation(string operationId, string planDigest)
    {
        lock (sync)
        {
            RequireProvisioningWriter();
            var original = RequireCurrentProvisioning(operationId, planDigest);
            if (original.SchemaVersion != 2 || original.Phase != "payload-staged" || original.Revision != 3 ||
                original.PayloadStage is null || original.ServiceConfigurationDigest is not null ||
                !WriterAuthorized()) throw Recovery();
            var next = original with { Revision = 4, Phase = "scm-create-intent" };
            PublishProvisioning(next);
            return CopyProvisioning(next);
        }
    }

    internal MachineProvisioningIntent CompleteScmRegistration(string operationId, string planDigest,
        CoordinatorServiceRegistrationProof proof)
    {
        ArgumentNullException.ThrowIfNull(proof);
        lock (sync)
        {
            RequireProvisioningWriter();
            var original = RequireCurrentProvisioning(operationId, planDigest);
            if (!proof.IsNative || proof.PayloadDigest != original.FrozenPlan.TargetPayload.PayloadDigest) throw Recovery();
            proof.VerifyStillValid();
            var completed = CompleteScmRegistrationCore(operationId, planDigest, proof.ConfigurationDigest);
            try { proof.VerifyStillValid(); }
            catch { faulted = true; throw; }
            provisioningRegistrationProof = proof; // Ownership transfers only after durable publication and revalidation.
            return completed;
        }
    }

    // Storage transition fixture only. A synthetic digest cannot advance the
    // fixed production store or substitute for a live same-handle SCM proof.
    internal MachineProvisioningIntent CompleteScmRegistrationForTest(string operationId, string planDigest,
        string serviceConfigurationDigest)
    {
        if (StringComparer.OrdinalIgnoreCase.Equals(directory.Path, FixedCoordinationStore.ResolvePath())) throw Recovery();
        return CompleteScmRegistrationCore(operationId, planDigest, serviceConfigurationDigest);
    }

    // Called only by the proven fixed coordinator after it acquires the original
    // helper handoff lock. This records service readiness; root admission remains
    // closed until later cross-SID authority contracts are implemented.
    internal MachineProvisioningIntent CompleteProvisioningHandoff(string operationId, string planDigest, string handoffNonce)
    {
        lock (sync)
        {
            RequireProvisioningWriter();
            var original = RequireCurrentServiceProvisioning(operationId, planDigest);
            var proof = coordinatorProcessProof ?? throw Recovery();
            if (original.SchemaVersion == 2 && original.Phase == "provisioned" && original.Revision == 8 &&
                original.ProvisionedReceipt is { } prior && prior.HandoffNonce == handoffNonce &&
                prior.ServiceProcess == Process && proof.ProcessEvidence == Process)
            {
                proof.VerifyStillValid();
                PublishProvisioningManifest(original);
                return CopyProvisioning(original);
            }
            if (original.SchemaVersion != 2 || original.Phase != "service-owned" || original.Revision != 7 ||
                original.HandoffNonce != handoffNonce || original.PayloadStage is null ||
                !IsSha256(original.ServiceConfigurationDigest!) || original.ProvisionedReceipt is not null ||
                proof.ServiceSid != AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName) ||
                proof.ProcessEvidence != Process || Process.UserSid != AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName))
                throw Recovery();

            proof.VerifyStillValid();
            var receipt = new ProvisioningReceipt(1, original.ProvisioningId, original.OperationId, original.PlanDigest,
                original.RequestDigest, original.HandoffNonce!, original.AuthorityId, original.AuthorityEpoch,
                original.StoreIdentity, original.LockIdentity, original.PayloadStage.PayloadDigest,
                original.PayloadStage.RawManifestDigest, original.PayloadStage.CanonicalManifestDigest,
                original.ServiceConfigurationDigest!, proof.ProcessEvidence,
                DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture),
                "fixed-service-running-identity-verified");
            var next = original with { Revision = 8, Phase = "provisioned", ProvisionedReceipt = receipt };
            PublishProvisioningManifest(next);
            PublishProvisioning(next);
            try { proof.VerifyStillValid(); }
            catch { faulted = true; throw; }
            return CopyProvisioning(next);
        }
    }

    private MachineProvisioningIntent CompleteScmRegistrationCore(string operationId, string planDigest,
        string serviceConfigurationDigest)
    {
        lock (sync)
        {
            RequireProvisioningWriter();
            var original = RequireCurrentProvisioning(operationId, planDigest);
            if (original.SchemaVersion != 2 || original.Phase != "scm-create-intent" || original.Revision != 4 ||
                original.PayloadStage is null || !IsSha256(serviceConfigurationDigest) ||
                !WriterAuthorized()) throw Recovery();
            var next = original with { Revision = 5, Phase = "service-configured",
                ServiceConfigurationDigest = serviceConfigurationDigest };
            PublishProvisioning(next);
            return CopyProvisioning(next);
        }
    }

    internal MachineProvisioningIntent PrepareProvisioningHandoff(string operationId, string planDigest)
    {
        lock (sync)
        {
            var next = PublishProvisioningHandoff(operationId, planDigest);
            // Release the original lock only after its pending handoff has been flushed and re-read.
            // This object is permanently closed; only an independently proved service may continue later.
            Dispose();
            return CopyProvisioning(next);
        }
    }

    internal CoordinatorServiceStartLease PrepareFixedCoordinatorServiceStart(string operationId, string planDigest)
    {
        lock (sync)
        {
            RequireProvisioningWriter();
            if (!StringComparer.OrdinalIgnoreCase.Equals(directory.Path, FixedCoordinationStore.ResolvePath()) ||
                provisioningRegistrationProof is not { IsNative: true } registration ||
                provisioningPayloadStageProof is not { IsNative: true } payload) throw Recovery();
            using var administrator = ProvisioningAdministratorProof.Capture();
            administrator.VerifyStillValid();
            var next = PublishProvisioningHandoff(operationId, planDigest);
            CoordinatorServiceStartLease? startup = null;
            try
            {
                startup = CoordinatorServiceStartLease.RetainForHandoff(next, registry, productVersion, registration, payload);
                // The startup lease owns the exact created SCM object and copied
                // payload while Dispose releases only the original writer lock.
                provisioningRegistrationProof = null;
                provisioningPayloadStageProof = null;
                Dispose();
                return startup;
            }
            catch
            {
                try { startup?.Dispose(); }
                finally { Dispose(); }
                throw;
            }
        }
    }

    private MachineProvisioningIntent PublishProvisioningHandoff(string operationId, string planDigest)
    {
        RequireProvisioningWriter();
        var record = ValidatePrevious(publishedRecord, directory, registry, productVersion);
        var original = record.MachineProvisioningIntent ?? throw Recovery();
        var allowedStart = original.SchemaVersion == 2 && original.Phase == "service-configured" && original.Revision == 5 &&
                original.PayloadStage is not null && IsSha256(original.ServiceConfigurationDigest!);
        if (original.OperationId != operationId || original.PlanDigest != planDigest || !allowedStart ||
            original.ProvisionerProcess != RecordedProcess || !WriterAuthorized()) throw Recovery();
        var next = original with { Revision = original.Revision + 1, Phase = "handoff-pending",
            HandoffNonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)) };
        PublishProvisioning(next);
        return CopyProvisioning(next);
    }

    internal static MachineProvisioningIntent InspectProvisioning(string coordinationDirectory, ContractRegistry registry,
        string productVersion, string operationId, string planDigest)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(registry);
            if (!GuidText(operationId) || !IsSha256(planDigest)) throw Recovery();
            using var directory = DirectoryLease.Open(coordinationDirectory);
            return InspectProvisioningCore(directory, registry, productVersion, operationId, planDigest);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { throw OwnershipError(error); }
    }

    internal static MachineProvisioningIntent InspectFixedProvisioning(ContractRegistry registry,
        string productVersion, string operationId)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(registry);
            if (!GuidText(operationId)) throw Recovery();
            using var directory = FixedCoordinationStore.OpenVerified();
            return InspectProvisioningCore(directory, registry, productVersion, operationId, null);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { throw OwnershipError(error); }
    }

    // The fixed service holds LockFile with share mode 0 for its lifetime, so a
    // readiness reader cannot retain the lock while the writer is alive. This
    // read-only projection validates the stable record without touching the lock;
    // the caller must still authenticate the live writer before reporting ready.
    internal sealed record ProvisioningStatusTarget(MachineProvisioningIntent Intent, HostAuthorityDescriptor Descriptor,
        ProcessEvidence Process, string RecordDigest, UpgradeIntent? Upgrade = null);

    internal static ProvisioningStatusTarget ReadFixedProvisioningTarget(ContractRegistry registry,
        string productVersion, string operationId)
    {
        ArgumentNullException.ThrowIfNull(registry);
        using var directory = FixedCoordinationStore.OpenVerified();
        return ReadProvisioningTarget(directory, registry, productVersion, operationId);
    }

    internal static ProvisioningStatusTarget ReadProvisioningTarget(string coordinationDirectory, ContractRegistry registry,
        string productVersion, string operationId)
    {
        ArgumentNullException.ThrowIfNull(registry);
        using var directory = DirectoryLease.Open(coordinationDirectory);
        return ReadProvisioningTarget(directory, registry, productVersion, operationId);
    }

    // Read-only lifecycle view for decommission planning. It validates the same
    // fixed record and lock identity but does not infer authority or service
    // readiness and performs no mutation.
    internal static AuthorityLifecycleInventory ReadFixedLifecycleInventory(ContractRegistry registry,
        string productVersion) => ReadLifecycleInventory(FixedCoordinationStore.ResolvePath(), registry, productVersion);

    internal static AuthorityLifecycleInventory ReadLifecycleInventory(string coordinationDirectory,
        ContractRegistry registry, string productVersion)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentException.ThrowIfNullOrWhiteSpace(productVersion);
        using var directory = DirectoryLease.Open(coordinationDirectory);
        var bytes = directory.Read(RecordFile) ?? throw Recovery();
        var record = ValidatePrevious(bytes, directory, registry, productVersion);
        var intent = record.MachineProvisioningIntent ?? throw Recovery();
        var again = directory.Read(RecordFile);
        if (again is null || !again.AsSpan().SequenceEqual(bytes)) throw Recovery();
        var frozen = intent.FrozenPlan;
        var claims = record.ResourceClaims.Select(claim => new LifecycleClaimInventory("resource", claim.ClaimId,
                claim.State, claim.RootId, claim.OperationId, claim.OwnerSid))
            .Concat(record.ProcessClaims.Select(claim => new LifecycleClaimInventory("process", claim.ClaimId,
                claim.State, claim.Owner.RootId, claim.OperationId, claim.Owner.UserSid)))
            .Concat(record.VolumeReservations.Select(claim => new LifecycleClaimInventory("volume", claim.Id,
                claim.State, claim.RootId, claim.OperationId, null)))
            .Concat(record.DeviceTopology.Select(claim => new LifecycleClaimInventory("device",
                claim.RootId + ":" + claim.OperationId, "held", claim.RootId, claim.OperationId, null)))
            .ToArray();
        var recovery = record.RootRecoveryIntent;
        var upgrade = record.UpgradeIntent;
        var effectivePayload = upgrade?.Phase switch
        {
            "handoff-pending" or "new-started" or "committed" => upgrade.TargetPayloadDigest,
            "rollback-started" or "rolled-back" => upgrade.OriginalPayloadDigest,
            _ => intent.ProvisionedReceipt?.PayloadDigest ?? intent.PayloadStage?.PayloadDigest,
        };
        var effectiveConfiguration = upgrade?.Phase switch
        {
            "handoff-pending" or "new-started" or "committed" => upgrade.TargetServiceConfigurationDigest,
            "rollback-started" or "rolled-back" => upgrade.OriginalServiceConfigurationDigest,
            _ => intent.ProvisionedReceipt?.ServiceConfigurationDigest ?? intent.ServiceConfigurationDigest,
        };
        var effectiveImage = upgrade?.Phase switch
        {
            "handoff-pending" or "new-started" or "committed" => upgrade.TargetImagePath,
            "rollback-started" or "rolled-back" => upgrade.OriginalImagePath,
            _ => frozen.Policy.ImagePath,
        };
        return new(1, frozen.Machine.MachineName, frozen.Machine.MachineGuid, intent.ProvisioningId,
            intent.OperationId, intent.PlanDigest, intent.RequestDigest, intent.Revision, intent.Phase,
            intent.StoreIdentity, intent.LockIdentity, intent.AuthorityId, intent.AuthorityEpoch,
            effectivePayload, effectiveConfiguration,
            frozen.Policy.ServiceName, frozen.Policy.AccountName, frozen.Policy.ServiceSid,
            effectiveImage, frozen.Policy.ClientSids.ToArray(),
            record.Roots.Select(root => new LifecycleRootInventory(root.RootId, root.RestoreGeneration, root.OwnerId,
                root.OwnerEpoch, root.UserSid, root.RootClaimId)).ToArray(),
            claims, record.DeviceTopology.Select(claim => claim.RootId).ToArray(),
            record.LegacyAttempts.Select(attempt => attempt.AttemptId.ToString("D")).ToArray(),
            record.RootAdmissionStarted, recovery?.OperationId, recovery?.Phase,
            Convert.ToHexStringLower(SHA256.HashData(bytes)),
            (record.ProductInstallRegistrations ?? []).Select(install => new LifecycleInstallInventory(
                install.InstallId, install.OwnerSid, install.InstallKind, install.InstallRootIdentity,
                install.DataRootBindings.Select(binding => new LifecycleDataRootBinding(binding.RootId,
                    binding.RestoreGeneration)).ToArray(), install.ProductVersion, install.PackageManifestDigest,
                install.InstallState, install.PendingOperationId)).ToArray(),
            (record.RetentionPins ?? []).Select(pin => new LifecycleRetentionPinInventory(pin.Id,
                pin.ArtifactOrGenerationId, pin.Reason, pin.OwnerRef, pin.DependencyRefs.ToArray(), pin.CreatedAt,
                pin.ReleaseCondition)).ToArray(),
            record.Descriptor.ProtocolVersion, record.Descriptor.ResourceNamespaceVersion);
    }

    private static ProvisioningStatusTarget ReadProvisioningTarget(DirectoryLease directory, ContractRegistry registry,
        string productVersion, string operationId)
    {
        if (!GuidText(operationId)) throw Recovery();
        var bytes = directory.Read(RecordFile) ?? throw Recovery();
        var record = ValidatePrevious(bytes, directory, registry, productVersion);
        var intent = record.MachineProvisioningIntent ?? throw Recovery();
        if (intent.OperationId != operationId) throw new ContractError("OperationConflict");
        var again = directory.Read(RecordFile);
        if (again is null || !again.AsSpan().SequenceEqual(bytes)) throw Recovery();
        return new(CopyProvisioning(intent), record.Descriptor, record.Process,
            Convert.ToHexStringLower(SHA256.HashData(bytes)), record.UpgradeIntent);
    }

    private static MachineProvisioningIntent InspectProvisioningCore(DirectoryLease directory, ContractRegistry registry,
        string productVersion, string operationId, string? planDigest)
    {
            var bytes = directory.Read(RecordFile) ?? throw Recovery();
            var intent = ValidatePrevious(bytes, directory, registry, productVersion).MachineProvisioningIntent ?? throw Recovery();
            if (intent.OperationId != operationId || planDigest is not null && intent.PlanDigest != planDigest) throw Recovery();
            using var ownership = directory.RetainReadOnlyFile(LockFile, writerActive: true);
            if (ownership.Length != 0) throw Recovery();
            var actualLockIdentity = directory.GetOwnershipLockIdentity(ownership, LockFile).Key;
            var record = ValidatePrevious(bytes, directory, registry, productVersion);
            if (actualLockIdentity != record.LockIdentity || actualLockIdentity != intent.LockIdentity) throw Recovery();
            var again = directory.Read(RecordFile);
            if (again is null || !again.AsSpan().SequenceEqual(bytes)) throw Recovery();
            _ = ValidatePrevious(again, directory, registry, productVersion);
            if (directory.GetOwnershipLockIdentity(ownership, LockFile).Key != actualLockIdentity) throw Recovery();
            return CopyProvisioning(intent);
    }

    // No operation or nonce comes from SCM command-line arguments. The proven
    // service completes only the original intent already held under its lock.
    internal MachineProvisioningIntent CompleteFixedCoordinatorServiceHandoff()
    {
        lock (sync)
        {
            RequireProvisioningWriter();
            var intent = machineProvisioningIntent ?? throw Recovery();
            return CompleteProvisioningHandoff(intent.OperationId, intent.PlanDigest, intent.HandoffNonce ?? throw Recovery());
        }
    }

    internal void VerifyFixedCoordinatorService()
    {
        lock (sync) { _ = VerifyFixedCoordinatorServiceCore(); }
    }

    private MachineProvisioningIntent VerifyFixedCoordinatorServiceCore()
    {
        RequireProvisioningWriter();
        var intent = machineProvisioningIntent ?? throw Recovery();
        _ = RequireCurrentServiceProvisioning(intent.OperationId, intent.PlanDigest);
        if (intent.Phase != "provisioned" || intent.ProvisionedReceipt is null) throw Recovery();
        return intent;
    }

    // The service-owned query is guarded by the same retained-lock, record and
    // live-process checks as the dispatcher's verify callback. A faulted writer
    // returns no ready projection even if a post-rename rev 8 record remains.
    internal ProvisioningQueryStatus QueryFixedProvisioningStatus(string operationId)
    {
        lock (sync)
        {
            var intent = VerifyFixedCoordinatorServiceCore();
            if (intent.OperationId != operationId) throw new ContractError("OperationConflict");
            var descriptor = Descriptor with
            {
                CoordinatorProcessIdentity = Process.Identity,
                BootIdentity = Process.BootIdentity
            };
            return new(intent.OperationId, intent.Phase, intent.Revision, ProvisioningRecordDigest(), true,
                descriptor, Process);
        }
    }

    internal void EnsureFixedProvisioningQueryServer()
    {
        lock (sync)
        {
            if (readOnlyQueryServer is not null) return;
            var intent = VerifyFixedCoordinatorServiceCore();
            if (intent.FrozenPlan.Policy.ClientSids.Length != 1) throw Recovery();
            readOnlyQueryServer = new AuthorityPipeServer(this, [],
                provisioningUserSid: intent.FrozenPlan.Policy.ClientSids[0], provisioningQuery: QueryFixedProvisioningStatus,
                rootAdmit: (peer, request) => AdmitRoot(request, peer),
                rootProcessRegister: (peer, request) => RegisterExternalRootProcess(peer, request.Claim, request.JobHandle),
                rootProcessCommand: DispatchExternalRootProcessCommand);
        }
    }

    // The isolated first-record fixture uses the same query server and client
    // round trip, but its verifier is the generic retained-lock/record check
    // instead of the fixed-service proof. Restricted to revision 1 by construction.
    internal void EnsureProvisioningQueryServerForTest()
    {
        lock (sync)
        {
            if (readOnlyQueryServer is not null) return;
            var intent = machineProvisioningIntent ?? throw Recovery();
            if (intent.SchemaVersion != 2 || intent.Revision != 1 || intent.FrozenPlan.Policy.ClientSids.Length != 1)
                throw Recovery();
            readOnlyQueryServer = new AuthorityPipeServer(this, [],
                provisioningUserSid: Process.UserSid, provisioningQuery: QueryProvisioningStatusForTest);
        }
    }

    internal ProvisioningQueryStatus QueryProvisioningStatusForTest(string operationId)
    {
        lock (sync)
        {
            RequireProvisioningWriter();
            var intent = machineProvisioningIntent ?? throw Recovery();
            if (intent.OperationId != operationId) throw new ContractError("OperationConflict");
            return new(intent.OperationId, intent.Phase, intent.Revision, ProvisioningRecordDigest(),
                intent.Phase == "provisioned" && intent.ProvisionedReceipt is not null);
        }
    }

    private string ProvisioningRecordDigest() =>
        Convert.ToHexStringLower(SHA256.HashData(publishedRecord));

    private MachineProvisioningIntent RequireCurrentServiceProvisioning(string operationId, string planDigest)
    {
        var record = ValidatePrevious(publishedRecord, directory, registry, productVersion);
        var intent = record.MachineProvisioningIntent ?? throw Recovery();
        var proof = coordinatorProcessProof;
        if (intent.OperationId != operationId || intent.PlanDigest != planDigest || record.Process != RecordedProcess ||
            (!serviceRestart && record.Process != Process) ||
            (!serviceRestartTest && (proof is null || proof.ProcessEvidence != Process || NativeIdentity.Current() != Process ||
                proof.ServiceSid != AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName) ||
                Process.UserSid != proof.ServiceSid)) ||
            intent.Phase is not ("service-owned" or "provisioned")) throw Recovery();
        proof?.VerifyStillValid();
        return intent;
    }

    // Dedicated one-way helper-to-service lock transfer. The caller must be the
    // actual fixed service process represented by the unforgeable OS-derived proof.
    // Successful return transfers proof ownership to this HostAuthority instance.
    // It deliberately leaves provisioning admission closed; user roots/claims still
    // require a later client-authenticated cross-SID contract.
    internal static HostAuthority AcquireProvisioningHandoff(ContractRegistry registry, string productVersion,
        string operationId, string planDigest, string handoffNonce, CoordinatorServiceProcessProof proof)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(proof);
        if (!GuidText(operationId) || !IsSha256(planDigest) || !IsSha256(handoffNonce)) throw Recovery();
        var expectedServiceSid = AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName);
        if (proof.ServiceSid != expectedServiceSid || NativeIdentity.Current() != proof.ProcessEvidence)
            throw Recovery();
        proof.VerifyStillValid();

        DirectoryLease? directory = null;
        FileStream? ownershipLock = null;
        HostAuthority? authority = null;
        try
        {
            directory = FixedCoordinationStore.OpenVerifiedForService();
            ownershipLock = directory.OpenExclusive(LockFile, out _, existingOnly: true);
            if (ownershipLock.Length != 0) throw Recovery();
            var lockIdentity = directory.GetOwnershipLockIdentity(ownershipLock, LockFile);
            var bytes = directory.Read(RecordFile) ?? throw Recovery();
            var record = ValidatePrevious(bytes, directory, registry, productVersion);
            var intent = record.MachineProvisioningIntent ?? throw Recovery();
            if (intent.SchemaVersion != 2 || !EmptyForProvisioning(record) || record.CoordinationKind != "provisioning" ||
                intent.OperationId != operationId || intent.PlanDigest != planDigest || intent.HandoffNonce != handoffNonce ||
                intent.Phase != "handoff-pending" || intent.Revision != 6 || intent.LockIdentity != lockIdentity.Key ||
                intent.StoreIdentity != directory.IdentityKey || record.LockIdentity != lockIdentity.Key ||
                record.Process != intent.ProvisionerProcess || proof.ProcessEvidence.UserSid != expectedServiceSid ||
                Path.GetFileName(Path.GetDirectoryName(proof.ImagePath)) != intent.FrozenPlan.TargetPayload.PayloadDigest)
                throw Recovery();

            proof.VerifyStillValid();
            var serviceProcess = proof.ProcessEvidence;
            var descriptor = record.Descriptor with
            {
                CoordinatorProcessIdentity = serviceProcess.Identity,
                BootIdentity = serviceProcess.BootIdentity,
                State = "starting"
            };
            var serviceIntent = intent with { Revision = intent.Revision + 1, Phase = "service-owned" };
            authority = new HostAuthority(directory, ownershipLock, lockIdentity, registry, productVersion,
                descriptor, serviceProcess, null);
            directory = null;
            ownershipLock = null;
            authority.machineProvisioningIntent = serviceIntent;
            var next = authority.RecordBytes([], [], []);
            _ = ValidatePrevious(next, authority.directory, registry, productVersion);
            proof.VerifyStillValid();
            authority.directory.Publish(RecordFile, next, bytes);
            authority.publishedRecord = next;
            authority.coordinatorProcessProof = proof;
            authority.VerifyCurrent();
            return authority;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (authority is not null)
            {
                authority.faulted = true;
                authority.Dispose();
            }
            else
            {
                ownershipLock?.Dispose();
                directory?.Dispose();
            }
            throw OwnershipError(error);
        }
    }

    // The SCM entry point has no caller-selected operation arguments. It obtains
    // the one pending operation from the fixed record, then the dedicated
    // handoff reopens the same store/lock and validates every frozen binding.
    internal static HostAuthority AcquireFixedCoordinatorServiceHandoff(ContractRegistry registry,
        string productVersion, CoordinatorServiceProcessProof proof, out bool needsCompletion)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(proof);
        string operationId;
        string planDigest;
        string handoffNonce;
        bool provisioned;
        using (var directory = FixedCoordinationStore.OpenVerifiedForService())
        {
            var bytes = directory.Read(RecordFile) ?? throw Recovery();
            var record = ValidatePrevious(bytes, directory, registry, productVersion);
            var intent = record.MachineProvisioningIntent ?? throw Recovery();
            provisioned = intent.Phase == "provisioned";
            if (intent.SchemaVersion != 2 || intent.Phase is not ("handoff-pending" or "provisioned") ||
                provisioned && intent.ProvisionedReceipt is null || !provisioned && intent.ProvisionedReceipt is not null ||
                intent.HandoffNonce is null) throw Recovery();
            using var ownership = directory.RetainReadOnlyFile(LockFile);
            if (ownership.Length != 0 || directory.GetOwnershipLockIdentity(ownership, LockFile).Key != intent.LockIdentity ||
                record.LockIdentity != intent.LockIdentity) throw Recovery();
            var again = directory.Read(RecordFile);
            if (again is null || !again.AsSpan().SequenceEqual(bytes)) throw Recovery();
            _ = ValidatePrevious(again, directory, registry, productVersion);
            if (directory.GetOwnershipLockIdentity(ownership, LockFile).Key != intent.LockIdentity) throw Recovery();
            operationId = intent.OperationId;
            planDigest = intent.PlanDigest;
            handoffNonce = intent.HandoffNonce;
        }
        if (provisioned)
        {
            needsCompletion = false;
            return AcquireFixedProvisionedService(registry, productVersion, proof);
        }
        needsCompletion = true;
        return AcquireProvisioningHandoff(registry, productVersion, operationId, planDigest, handoffNonce, proof);
    }

    private static HostAuthority AcquireFixedProvisionedService(ContractRegistry registry, string productVersion,
        CoordinatorServiceProcessProof proof)
    {
        DirectoryLease? directory = null;
        FileStream? ownershipLock = null;
        HostAuthority? authority = null;
        try
        {
            directory = FixedCoordinationStore.OpenVerifiedForService();
            ownershipLock = directory.OpenExclusive(LockFile, out _, existingOnly: true);
            if (ownershipLock.Length != 0) throw Recovery();
            var lockIdentity = directory.GetOwnershipLockIdentity(ownershipLock, LockFile);
            authority = OpenProvisionedService(directory, ownershipLock, lockIdentity, registry, productVersion, proof, false);
            directory = null;
            ownershipLock = null;
            return authority;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (authority is not null)
            {
                authority.faulted = true;
                authority.Dispose();
            }
            else
            {
                ownershipLock?.Dispose();
                directory?.Dispose();
            }
            throw OwnershipError(error);
        }
    }

    // Isolated parser/writer fixture: the same record transition as a real
    // service restart, but without SCM or native service proof. It is rejected
    // for the fixed production store and still requires the original lock,
    // provisioned revision 8 record, receipt and service SID bindings.
    internal static HostAuthority AcquireProvisionedServiceForTest(string coordinationDirectory, ContractRegistry registry,
        string productVersion)
    {
        if (StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(coordinationDirectory),
            FixedCoordinationStore.ResolvePath())) throw Recovery();
        DirectoryLease? directory = null;
        FileStream? ownershipLock = null;
        HostAuthority? authority = null;
        try
        {
            directory = DirectoryLease.Open(coordinationDirectory);
            ownershipLock = directory.OpenExclusive(LockFile, out _, existingOnly: true);
            if (ownershipLock.Length != 0) throw Recovery();
            var lockIdentity = directory.GetOwnershipLockIdentity(ownershipLock, LockFile);
            authority = OpenProvisionedService(directory, ownershipLock, lockIdentity, registry, productVersion, null, true);
            directory = null;
            ownershipLock = null;
            return authority;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (authority is not null)
            {
                authority.faulted = true;
                authority.Dispose();
            }
            else
            {
                ownershipLock?.Dispose();
                directory?.Dispose();
            }
            throw OwnershipError(error);
        }
    }

    private static HostAuthority OpenProvisionedService(DirectoryLease directory, FileStream ownershipLock,
        DirectoryLease.FileIdentity lockIdentity, ContractRegistry registry, string productVersion,
        CoordinatorServiceProcessProof? proof, bool test)
    {
        var bytes = directory.Read(RecordFile) ?? throw Recovery();
        var record = ValidatePrevious(bytes, directory, registry, productVersion);
        var intent = record.MachineProvisioningIntent ?? throw Recovery();
        var serviceSid = AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName);
        var upgrade = record.UpgradeIntent;
        if (record.CoordinationKind != "provisioning" || intent.SchemaVersion != 2 ||
            intent.Phase != "provisioned" || intent.Revision != 8 || intent.ProvisionedReceipt is not { } receipt ||
            record.Process.UserSid != serviceSid ||
            intent.LockIdentity != lockIdentity.Key || record.LockIdentity != lockIdentity.Key ||
            intent.StoreIdentity != directory.IdentityKey || intent.AuthorityId != record.Descriptor.AuthorityId ||
            intent.AuthorityEpoch != record.Descriptor.AuthorityEpoch) throw Recovery();
        var effectivePayload = upgrade?.Phase switch
        {
            "handoff-pending" or "new-started" or "committed" => upgrade.TargetPayloadDigest,
            "rollback-started" or "rolled-back" => upgrade.OriginalPayloadDigest,
            "intent-recorded" or "payload-staged" or "scm-configured" =>
                throw Recovery(),
            null => receipt.PayloadDigest,
            _ => throw Recovery(),
        };
        var activeRecordProcess = upgrade?.Phase switch
        {
            "new-started" or "committed" => upgrade.ServiceProcess ?? throw Recovery(),
            "rolled-back" => upgrade.RollbackServiceProcess ?? throw Recovery(),
            "rollback-started" => record.Process,
            _ => receipt.ServiceProcess,
        };
        if (activeRecordProcess != record.Process) throw Recovery();
        var serviceProcess = test ? record.Process : proof?.ProcessEvidence ?? throw Recovery();
        if (!test)
        {
            if (proof is null || proof.ServiceSid != serviceSid ||
                NativeIdentity.Current() != serviceProcess || serviceProcess.UserSid != serviceSid ||
                Path.GetFileName(Path.GetDirectoryName(proof.ImagePath)) != effectivePayload) throw Recovery();
            proof.VerifyStillValid();
        }
        var authority = new HostAuthority(directory, ownershipLock, lockIdentity, registry, productVersion,
            record.Descriptor, serviceProcess, intent, record.Process, proof, test);
        authority.upgradeIntent = upgrade;
        authority.admittedRoots.Clear();
        foreach (var binding in record.Roots) authority.admittedRoots.Add(binding.RootId, binding);
        foreach (var host in record.RootOwnerProcesses ?? []) authority.rootOwnerProcesses.Add(host.Owner.RootId, host.Process);
        authority.resourceClaims = record.ResourceClaims;
        authority.volumeReservations = record.VolumeReservations;
        authority.processClaims = record.ProcessClaims;
        authority.deviceTopology = record.DeviceTopology;
        authority.legacyAttempts = record.LegacyAttempts;
        authority.rootDrainIntents = record.RootDrainIntents;
        authority.rootRecoveryIntent = record.RootRecoveryIntent;
        authority.rootAdmissionStarted = record.RootAdmissionStarted;
        authority.publishedRecord = bytes;
        authority.VerifyCurrent();
        proof?.VerifyStillValid();
        return authority;
    }

    private static void ValidateDecommission(DecommissionIntent? intent, MachineProvisioningIntent? provisioning,
        HostAuthorityDescriptor descriptor, string lockIdentity, ProductInstallRegistration[] installs, RetentionPin[] pins,
        UpgradeIntent? upgrade)
    {
        if (intent is null) return;
        var phaseRevision = intent.Phase switch
        {
            "intent-recorded" => 1,
            "scm-retiring" => 2,
            "scm-retired" => 3,
            "payload-removed" => 4,
            "committed" => 5,
            _ => 0,
        };
        if (intent.SchemaVersion != 1 || phaseRevision == 0 || intent.Revision != phaseRevision ||
            !GuidText(intent.OperationId) || !IsSha256(intent.PlanDigest) || !IsSha256(intent.OriginalRecordDigest) ||
            intent.OriginalRevision < 1 || !GuidText(intent.AuthorityId) || !GuidText(intent.AuthorityEpoch) ||
            string.IsNullOrEmpty(intent.StoreIdentity) || string.IsNullOrEmpty(intent.BinDirectoryIdentity) ||
            string.IsNullOrEmpty(intent.TargetDirectoryIdentity) || !IsSha256(intent.PayloadDigest) ||
            !IsSha256(intent.ServiceConfigurationDigest) ||
            !DateTime.TryParseExact(intent.RecordedAt, "yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                out var recorded) ||
            recorded.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture) != intent.RecordedAt ||
            intent.AuthorityId != descriptor.AuthorityId || intent.AuthorityEpoch != descriptor.AuthorityEpoch ||
            intent.ScmState is not ("present" or "stopped" or "removed" or "absent" or "marked-for-delete") ||
            intent.PayloadState is not ("present" or "removed" or "absent") ||
            (intent.PreviousPayloadDigest is null) != (intent.PreviousTargetDirectoryIdentity is null) ||
            intent.PreviousPayloadDigest is not null && (!IsSha256(intent.PreviousPayloadDigest) ||
                string.IsNullOrEmpty(intent.PreviousTargetDirectoryIdentity) ||
                intent.PreviousPayloadDigest == intent.PayloadDigest) ||
            installs.Length != 0 || pins.Length != 0)
            throw Recovery();
        var scmRetired = intent.Phase is "scm-retired" or "payload-removed" or "committed";
        var payloadRemoved = intent.Phase is "payload-removed" or "committed";
        if ((intent.Phase == "scm-retiring" && intent.ScmState is not ("stopped" or "marked-for-delete")) ||
            (scmRetired && intent.ScmState is not ("removed" or "absent" or "marked-for-delete")) ||
            (payloadRemoved && intent.PayloadState is not ("removed" or "absent")) ||
            (!payloadRemoved && intent.PayloadState != "present"))
            throw Recovery();
        if (intent.Phase == "committed")
        {
            if (provisioning is not null) throw Recovery();
            return;
        }
        if (provisioning is not { Phase: "provisioned", Revision: 8 } ||
            provisioning.ProvisionedReceipt is not { } receipt || provisioning.PayloadStage is not { } stage ||
            provisioning.OperationId == intent.OperationId)
            throw Recovery();
        var upgraded = upgrade is { Phase: "new-started" or "committed" };
        var expectedPayload = upgraded ? upgrade!.TargetPayloadDigest : receipt.PayloadDigest;
        var expectedConfiguration = upgraded ? upgrade!.TargetServiceConfigurationDigest : receipt.ServiceConfigurationDigest;
        var expectedTargetIdentity = upgraded ? upgrade!.TargetDirectoryIdentity : stage.TargetDirectoryIdentity;
        if (upgraded && (intent.PreviousPayloadDigest != receipt.PayloadDigest ||
                intent.PreviousTargetDirectoryIdentity != stage.TargetDirectoryIdentity) ||
            !upgraded && intent.PreviousPayloadDigest is not null ||
            expectedPayload != intent.PayloadDigest ||
            expectedConfiguration != intent.ServiceConfigurationDigest ||
            stage.BinDirectoryIdentity != intent.BinDirectoryIdentity ||
            expectedTargetIdentity != intent.TargetDirectoryIdentity ||
            provisioning.StoreIdentity != intent.StoreIdentity || provisioning.LockIdentity != lockIdentity)
            throw Recovery();
    }

    private void RequireProvisioningWriter()
    {
        if (disposed) throw new ContractError("OwnerEpochStale");
        if (faulted) throw Recovery();
        VerifyAuthorityOrFault();
    }

    private void PublishProvisioningManifest(MachineProvisioningIntent intent)
    {
        var body = ProvisioningManifestContract.Create(intent, Descriptor.Endpoint);
        directory.PublishManifest(ProvisioningManifestContract.Bytes(body));
    }

    private void PublishProvisioning(MachineProvisioningIntent intent)
    {
        try
        {
            machineProvisioningIntent = intent;
            var bytes = RecordBytes([], resourceClaims, volumeReservations);
            _ = ValidatePrevious(bytes, directory, registry, productVersion);
            directory.Publish(RecordFile, bytes, publishedRecord);
            publishedRecord = bytes;
            VerifyCurrent();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // A failed publication may already have renamed its bytes. Never reopen this writer.
            faulted = true;
            throw OwnershipError(error);
        }
    }

    private static void ValidateProvisioning(AuthorityRecord record, DirectoryLease directory, ContractRegistry registry)
    {
        ValidateDecommission(record.DecommissionIntent, record.MachineProvisioningIntent, record.Descriptor,
            record.LockIdentity, record.ProductInstallRegistrations ?? [], record.RetentionPins ?? [], record.UpgradeIntent);
        ValidateUpgrade(record.UpgradeIntent, record.MachineProvisioningIntent, record.Descriptor, record.LockIdentity);
        var intent = record.MachineProvisioningIntent;
        if (intent is null)
        {
            if (record.CoordinationKind == "retired" && record.DecommissionIntent is { Phase: "committed" } &&
                !record.RootAdmissionStarted && record.Roots.Length == 0 && record.ResourceClaims.Length == 0 &&
                record.VolumeReservations.Length == 0 && record.ProcessClaims.Length == 0 &&
                record.DeviceTopology.Length == 0 && record.LegacyAttempts.Length == 0 &&
                record.RootRecoveryIntent is null && record.RootDrainIntents.Length == 0)
                return;
            if (record.CoordinationKind != "isolated") throw Recovery();
            return;
        }
        if (record.CoordinationKind != "provisioning") throw Recovery();
        if (intent.FrozenPlan is null) throw Recovery();
        ValidateFrozenProvisioningPlan(new(1, intent.PlanDigest, intent.FrozenPlan, false, false));
        var validV1Phase = intent.SchemaVersion == 1 &&
            (intent.Phase == "intent-recorded" && intent.Revision == 1 && intent.HandoffNonce is null &&
                intent.PayloadStage is null && intent.ServiceConfigurationDigest is null ||
             intent.Phase == "handoff-pending" && intent.Revision == 2 && IsSha256(intent.HandoffNonce!) &&
                intent.PayloadStage is null && intent.ServiceConfigurationDigest is null ||
             intent.Phase == "service-owned" && intent.Revision == 3 && IsSha256(intent.HandoffNonce!) &&
                intent.PayloadStage is null && intent.ServiceConfigurationDigest is null);
        var validV2Phase = intent.SchemaVersion == 2 &&
            (intent.Phase == "intent-recorded" && intent.Revision == 1 && intent.HandoffNonce is null &&
                intent.PayloadStage is null && intent.ServiceConfigurationDigest is null ||
             intent.Phase == "payload-staging-intent" && intent.Revision == 2 && intent.HandoffNonce is null &&
                intent.PayloadStage is null && intent.ServiceConfigurationDigest is null ||
             intent.Phase == "payload-staged" && intent.Revision == 3 && intent.HandoffNonce is null &&
                intent.PayloadStage is not null && intent.ServiceConfigurationDigest is null ||
             intent.Phase == "scm-create-intent" && intent.Revision == 4 && intent.HandoffNonce is null &&
                intent.PayloadStage is not null && intent.ServiceConfigurationDigest is null ||
             intent.Phase == "service-configured" && intent.Revision == 5 && intent.HandoffNonce is null &&
                intent.PayloadStage is not null && IsSha256(intent.ServiceConfigurationDigest!) ||
             intent.Phase == "handoff-pending" && intent.Revision == 6 && IsSha256(intent.HandoffNonce!) &&
                intent.PayloadStage is not null && IsSha256(intent.ServiceConfigurationDigest!) ||
             intent.Phase == "service-owned" && intent.Revision == 7 && IsSha256(intent.HandoffNonce!) &&
                intent.PayloadStage is not null && IsSha256(intent.ServiceConfigurationDigest!) && intent.ProvisionedReceipt is null ||
             intent.Phase == "provisioned" && intent.Revision == 8 && IsSha256(intent.HandoffNonce!) &&
                intent.PayloadStage is not null && IsSha256(intent.ServiceConfigurationDigest!) && intent.ProvisionedReceipt is not null);
        var admitsRoots = intent.Phase == "provisioned";
        if (record.CoordinationKind != "provisioning" || record.RootAdmissionStarted && !admitsRoots ||
            !admitsRoots && !EmptyForProvisioning(record) ||
            !GuidText(intent.ProvisioningId) || !GuidText(intent.OperationId) || !IsSha256(intent.PlanDigest) ||
            !IsSha256(intent.RequestDigest) || intent.StoreIdentity != directory.IdentityKey ||
            intent.StoreIdentity != record.Descriptor.CoordinationStoreIdentity || intent.LockIdentity != record.LockIdentity ||
            string.IsNullOrEmpty(intent.LockIdentity) || intent.AuthorityId != record.Descriptor.AuthorityId ||
            intent.AuthorityEpoch != record.Descriptor.AuthorityEpoch ||
            intent.FrozenPlan.Machine.MachineName != record.Descriptor.MachineIdentity ||
            intent.FrozenPlan.Policy.ClientSids.Length != 1 ||
            !StringComparer.OrdinalIgnoreCase.Equals(intent.FrozenPlan.CoordinationStore.Path, directory.Path) ||
            !validV1Phase && !validV2Phase) throw Recovery();
        if (record.RootAdmissionStarted)
        {
            foreach (var binding in record.Roots)
            {
                var claim = record.ResourceClaims.SingleOrDefault(candidate => candidate.ClaimId == binding.RootClaimId);
                if (claim is null || claim.ResourceKind != "data-root" || claim.ClaimClass != "resource-reservation" ||
                    claim.State is not ("held" or "unknown") || claim.RootId != binding.RootId ||
                    claim.RestoreGeneration != binding.RestoreGeneration ||
                    claim.OwnerSid != binding.UserSid || claim.FencingToken < 1)
                    throw Recovery();
            }
        }
        if (intent.SchemaVersion == 1 && intent.PayloadStage is not null || intent.SchemaVersion == 2 &&
            intent.Phase is ("payload-staged" or "scm-create-intent" or "service-configured" or "handoff-pending" or "service-owned" or "provisioned"))
            ValidatePayloadStageReceipt(intent, intent.PayloadStage ?? throw Recovery());
        if (intent.SchemaVersion == 1 && intent.ProvisionedReceipt is not null || intent.SchemaVersion == 2 &&
            intent.Phase is ("intent-recorded" or "payload-staging-intent" or "payload-staged" or "scm-create-intent" or
                "service-configured" or "handoff-pending" or "service-owned") && intent.ProvisionedReceipt is not null)
            throw Recovery();
        if (intent.SchemaVersion == 2 && intent.Phase == "provisioned")
        {
            var receipt = intent.ProvisionedReceipt ?? throw Recovery();
            ValidateProvisioningReceipt(intent, receipt);
            var activeProcess = record.UpgradeIntent switch
            {
                { Phase: "new-started" or "committed", ServiceProcess: { } service } => service,
                { Phase: "rolled-back", RollbackServiceProcess: { } rollback } => rollback,
                { Phase: "rollback-started" } => record.Process,
                _ => receipt.ServiceProcess,
            };
            if (activeProcess != record.Process) throw Recovery();
        }
        if (intent.Phase is "intent-recorded" or "payload-staging-intent" or "payload-staged" or "scm-create-intent" or "service-configured" or "handoff-pending")
        {
            if (intent.ProvisionerProcess != record.Process || intent.FrozenPlan.Policy.ClientSids[0] != record.Process.UserSid)
                throw Recovery();
        }
        else if (intent.ProvisionerProcess.UserSid != intent.FrozenPlan.Policy.ClientSids[0] ||
            record.Process.UserSid != AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName)) throw Recovery();
        ValidateProcess(intent.ProvisionerProcess, registry);
        VerifyProvisioningMachine(intent.FrozenPlan);
        if (intent.RequestDigest != ProvisioningRequestDigest(intent)) throw Recovery();
    }

    private static bool EmptyForProvisioning(AuthorityRecord record) => !record.RootAdmissionStarted &&
        record.Roots.Length == 0 && record.ResourceClaims.Length == 0 && record.VolumeReservations.Length == 0 &&
        record.ProcessClaims.Length == 0 && record.DeviceTopology.Length == 0 && record.LegacyAttempts.Length == 0 &&
        record.RootRecoveryIntent is null;

    private MachineProvisioningIntent RequireCurrentProvisioning(string operationId, string planDigest)
    {
        var record = ValidatePrevious(publishedRecord, directory, registry, productVersion);
        var intent = record.MachineProvisioningIntent ?? throw Recovery();
        if (intent.OperationId != operationId || intent.PlanDigest != planDigest ||
            intent.ProvisionerProcess != RecordedProcess || intent.AuthorityId != Descriptor.AuthorityId ||
            intent.AuthorityEpoch != Descriptor.AuthorityEpoch || intent.StoreIdentity != directory.IdentityKey ||
            intent.LockIdentity != lockIdentity.Key || !WriterAuthorized()) throw Recovery();
        return intent;
    }

    // The frozen request names the original provisioner. Only a live writer that
    // is the same process, or a resumed admin writer admitted by the dedicated
    // resume factory, may publish the next stage of that same record.
    private bool WriterAuthorized()
    {
        if (NativeIdentity.Current() != Process) return false;
        resumeAdministrator?.VerifyStillValid();
        return true;
    }

    internal static void ValidatePayloadStageReceipt(MachineProvisioningIntent intent, ProvisioningPayloadStageReceipt receipt)
    {
        if (receipt.SchemaVersion != 1 || receipt.ProvisioningId != intent.ProvisioningId ||
            receipt.OperationId != intent.OperationId || receipt.PlanDigest != intent.PlanDigest ||
            receipt.PayloadDigest != intent.FrozenPlan.TargetPayload.PayloadDigest ||
            !IsSha256(receipt.RawManifestDigest) || !IsSha256(receipt.CanonicalManifestDigest) ||
            receipt.RawManifestDigest != intent.FrozenPlan.TargetPayload.ManifestDigest ||
            receipt.CanonicalManifestDigest != receipt.PayloadDigest ||
            receipt.StoreIdentity != intent.StoreIdentity || string.IsNullOrEmpty(receipt.BinDirectoryIdentity) ||
            string.IsNullOrEmpty(receipt.TargetDirectoryIdentity) || string.IsNullOrEmpty(receipt.ManifestFileIdentity) ||
            !IsSha256(receipt.ClosureDigest) || receipt.FileCount < 1 || receipt.FileCount > 5000 ||
            receipt.TotalBytes < 1 || receipt.TotalBytes > 1024L * 1024 * 1024 ||
            receipt.FileCount != intent.FrozenPlan.TargetPayload.FileCount ||
            receipt.TotalBytes != intent.FrozenPlan.TargetPayload.TotalBytes) throw Recovery();
    }

    private static void ValidateProvisioningReceipt(MachineProvisioningIntent intent, ProvisioningReceipt receipt)
    {
        // PayloadDigest identifies the canonical manifest; the executable's own
        // digest is independently bound to its manifest member by the sealed proof.
        if (receipt.SchemaVersion != 1 || receipt.ProvisioningId != intent.ProvisioningId ||
            receipt.OperationId != intent.OperationId || receipt.PlanDigest != intent.PlanDigest ||
            receipt.RequestDigest != intent.RequestDigest || receipt.HandoffNonce != intent.HandoffNonce ||
            receipt.AuthorityId != intent.AuthorityId || receipt.AuthorityEpoch != intent.AuthorityEpoch ||
            receipt.StoreIdentity != intent.StoreIdentity || receipt.LockIdentity != intent.LockIdentity ||
            receipt.PayloadDigest != intent.PayloadStage?.PayloadDigest ||
            receipt.RawManifestDigest != intent.PayloadStage?.RawManifestDigest ||
            receipt.CanonicalManifestDigest != intent.PayloadStage?.CanonicalManifestDigest ||
            receipt.ServiceConfigurationDigest != intent.ServiceConfigurationDigest ||
            receipt.ServiceProcess.UserSid != AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName) ||
            !IsSha256(receipt.ServiceProcess.Identity.ExecutableDigest) ||
            receipt.HealthState != "fixed-service-running-identity-verified" ||
            !DateTime.TryParseExact(receipt.PublishedAt, "yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var published) ||
            published.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture) != receipt.PublishedAt)
            throw Recovery();
    }

    private static void ValidateFrozenProvisioningPlan(AuthorityPlanResult result)
    {
        try { ValidateFrozenProvisioningPlanCore(result); }
        catch (Exception error) when (error is not OutOfMemoryException) { throw OwnershipError(error); }
    }

    private static void ValidateFrozenProvisioningPlanCore(AuthorityPlanResult result)
    {
        if (result is null || result.SchemaVersion != 1 || result.AuthorityReady || result.ExecutionAvailable ||
            !IsSha256(result.PlanDigest) || result.Plan is not { SchemaVersion: 1, Action: "provision", State: "reviewable" } plan ||
            plan.Blockers.IsDefault || plan.Blockers.Length != 0 || plan.Policy is null || plan.Machine is null ||
            plan.CoordinationStore is null || plan.Service is null || plan.TargetPayload is null || plan.Precondition is null ||
            plan.Policy.ClientSids.IsDefault || plan.Policy.ClientSids.Length != 1 ||
            plan.TargetPayload.FileCount < 1 || plan.TargetPayload.TotalBytes < 1 ||
            plan.TargetPayload.Error is not null || plan.TargetPayload.TrustKind != "admin-reviewed-digest" ||
            !Path.IsPathFullyQualified(plan.TargetPayload.PayloadDirectory) ||
            plan.TargetPayload.ManifestPath != Path.Combine(plan.TargetPayload.PayloadDirectory, "payload-manifest.json") ||
            result.PlanDigest != WireJson.Digest(AuthorityJson.Bytes(plan)) ||
            plan.PolicyDigest != WireJson.Digest(AuthorityJson.Bytes(plan.Policy))) throw Recovery();
        var expected = AuthorityPlanning.Create("provision", plan.Machine, plan.Policy.ClientSids[0],
            plan.CoordinationStore, plan.Service, plan.TargetPayload);
        if (expected.Plan.State != "reviewable" || !SameCanonical(plan, expected.Plan)) throw Recovery();
    }

    private void VerifyProvisioningObservations(AuthorityPlan plan)
    {
        VerifyProvisioningMachine(plan);
        if (!StringComparer.OrdinalIgnoreCase.Equals(plan.CoordinationStore.Path, directory.Path)) throw Recovery();
        var current = FixedCoordinationStore.ObserveForPlanAt(directory.Path);
        if (current.State != "present" || current.ErrorCode is not null || current.TargetIdentity != directory.IdentityKey ||
            current.ParentIdentity != plan.CoordinationStore.ParentIdentity ||
            !SameCanonical(current.Anchors, plan.CoordinationStore.Anchors)) throw Recovery();
    }

    private static void VerifyProvisioningMachine(AuthorityPlan plan)
    {
        try { VerifyProvisioningMachineCore(plan); }
        catch (Exception error) when (error is not OutOfMemoryException) { throw OwnershipError(error); }
    }

    private static void VerifyProvisioningMachineCore(AuthorityPlan plan)
    {
        if (plan.Machine.MachineName != Environment.MachineName || !OperatingSystem.IsWindows()) throw Recovery();
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var cryptography = machine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography", writable: false);
        if (cryptography?.GetValue("MachineGuid", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string machineGuid ||
            plan.Machine.MachineGuid != machineGuid)
            throw Recovery();
    }

    private static string ProvisioningRequestDigest(MachineProvisioningIntent intent) => WireJson.Digest(AuthorityJson.Bytes(new
    {
        intent.SchemaVersion, intent.ProvisioningId, intent.OperationId, intent.PlanDigest, intent.FrozenPlan,
        intent.StoreIdentity, intent.LockIdentity, intent.AuthorityId, intent.AuthorityEpoch, intent.ProvisionerProcess,
    }));

    private static bool SameCanonical<T>(T left, T right) =>
        WireJson.Canonicalize(AuthorityJson.Bytes(left)).AsSpan().SequenceEqual(WireJson.Canonicalize(AuthorityJson.Bytes(right)));

    private static MachineProvisioningIntent CopyProvisioning(MachineProvisioningIntent intent) =>
        AuthorityJson.Read<MachineProvisioningIntent>(AuthorityJson.Bytes(intent));
}
