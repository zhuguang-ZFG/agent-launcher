using System.Security.Cryptography;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Authority;

internal sealed partial class HostAuthority
{
    private HostAuthority(DirectoryLease directory, FileStream ownershipLock, DirectoryLease.FileIdentity lockIdentity,
        ContractRegistry registry, string productVersion, AuthorityRecord record, byte[] published,
        ProvisioningAdministratorProof? administrator, Action? verifyCustody)
    {
        this.directory = directory;
        this.ownershipLock = ownershipLock;
        this.lockIdentity = lockIdentity;
        this.registry = registry;
        this.productVersion = productVersion;
        Descriptor = record.Descriptor;
        Process = record.Process;
        recordedProcessOverride = record.Process;
        machineProvisioningIntent = record.MachineProvisioningIntent;
        decommissionIntent = record.DecommissionIntent;
        upgradeIntent = record.UpgradeIntent;
        productInstallRegistrations = record.ProductInstallRegistrations ?? [];
        retentionPins = record.RetentionPins ?? [];
        decommissionAdministrator = administrator;
        verifyDecommissionCustody = verifyCustody;
        decommissioning = true;
        publishedRecord = published;
    }

    internal DecommissionIntent? Decommission => decommissionIntent;
    internal MachineProvisioningIntent ProvisioningIntent =>
        machineProvisioningIntent ?? throw Recovery();
    internal string StorePath => directory.Path;

    internal sealed record DecommissionStatusTarget(DecommissionIntent Intent, HostAuthorityDescriptor Descriptor,
        string StorePath, string RecordDigest, string CoordinationKind, MachineProvisioningIntent? Provisioning);

    internal static HostAuthority ResumeFixedDecommission(string operationId, string planDigest,
        ContractRegistry registry, string productVersion)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentException.ThrowIfNullOrWhiteSpace(productVersion);
        if (!GuidText(operationId) || !IsSha256(planDigest)) throw Recovery();
        var administrator = ProvisioningAdministratorProof.Capture();
        DirectoryLease? directory = null;
        try
        {
            directory = FixedCoordinationStore.OpenVerified();
            var authority = ResumeDecommissionOperationCore(directory, operationId, planDigest, registry, productVersion,
                administrator, intent => RequireServiceExited(intent), fixedStore: true);
            directory = null;
            administrator = null;
            return authority;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            directory?.Dispose();
            throw OwnershipError(error);
        }
        finally { administrator?.Dispose(); }
    }

    internal static HostAuthority ResumeDecommissionOperationForTest(string coordinationDirectory, string operationId,
        string planDigest, ContractRegistry registry, string productVersion, Action verifyExited)
    {
        ArgumentNullException.ThrowIfNull(verifyExited);
        DirectoryLease? directory = null;
        try
        {
            directory = DirectoryLease.Open(coordinationDirectory);
            var authority = ResumeDecommissionOperationCore(directory, operationId, planDigest, registry, productVersion,
                null, _ => verifyExited(), fixedStore: false);
            directory = null;
            return authority;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            directory?.Dispose();
            throw OwnershipError(error);
        }
    }

    // Stable read-only retirement projection. A missing decommission intent is
    // not an error; callers keep the provisioning status path.
    internal static DecommissionStatusTarget? ReadDecommission(string coordinationDirectory, string operationId,
        ContractRegistry registry, string productVersion)
    {
        ArgumentNullException.ThrowIfNull(registry);
        using var directory = DirectoryLease.Open(coordinationDirectory);
        var bytes = directory.Read(RecordFile) ?? throw Recovery();
        var record = ValidatePrevious(bytes, directory, registry, productVersion);
        if (record.DecommissionIntent is not { } intent) return null;
        if (intent.OperationId != operationId) throw new ContractError("OperationConflict");
        var again = directory.Read(RecordFile);
        if (again is null || !again.AsSpan().SequenceEqual(bytes)) throw Recovery();
        return new(intent, record.Descriptor, directory.Path,
            Convert.ToHexStringLower(SHA256.HashData(bytes)), record.CoordinationKind, record.MachineProvisioningIntent);
    }

    internal static DecommissionStatusTarget? ReadFixedDecommission(string operationId, ContractRegistry registry,
        string productVersion) => ReadDecommission(FixedCoordinationStore.ResolvePath(), operationId, registry, productVersion);

    private static HostAuthority ResumeDecommissionOperationCore(DirectoryLease directory, string operationId,
        string planDigest, ContractRegistry registry, string productVersion, ProvisioningAdministratorProof? administrator,
        Action<MachineProvisioningIntent> verifyExited, bool fixedStore)
    {
        FileStream? ownership = null;
        try
        {
            if (fixedStore && !StringComparer.OrdinalIgnoreCase.Equals(directory.Path, FixedCoordinationStore.ResolvePath()))
                throw Recovery();
            ownership = directory.OpenExclusive(LockFile, out _, existingOnly: true);
            if (ownership.Length != 0) throw Recovery();
            var lockIdentity = directory.GetOwnershipLockIdentity(ownership, LockFile);
            var bytes = directory.Read(RecordFile) ?? throw Recovery();
            var record = ValidatePrevious(bytes, directory, registry, productVersion);
            var intent = record.DecommissionIntent ?? throw Recovery();
            if (intent.OperationId != operationId || intent.PlanDigest != planDigest ||
                record.LockIdentity != lockIdentity.Key ||
                record.Descriptor.CoordinationStoreIdentity != directory.IdentityKey)
                throw Recovery();
            if (record.MachineProvisioningIntent is { } provisioning)
            {
                var receipt = provisioning.ProvisionedReceipt ?? throw Recovery();
                var stage = provisioning.PayloadStage ?? throw Recovery();
                if (intent.Phase == "committed" || record.CoordinationKind != "provisioning" ||
                    provisioning.Phase != "provisioned" || provisioning.Revision != 8 ||
                    receipt.PayloadDigest != intent.PayloadDigest ||
                    receipt.ServiceConfigurationDigest != intent.ServiceConfigurationDigest ||
                    stage.BinDirectoryIdentity != intent.BinDirectoryIdentity ||
                    stage.TargetDirectoryIdentity != intent.TargetDirectoryIdentity ||
                    provisioning.StoreIdentity != intent.StoreIdentity ||
                    !EmptyForDecommission(record))
                    throw Recovery();
                verifyExited(provisioning);
            }
            else if (intent.Phase != "committed" || record.CoordinationKind != "retired" ||
                !EmptyForDecommission(record))
                throw Recovery();
            var authority = new HostAuthority(directory, ownership, lockIdentity, registry, productVersion, record, bytes,
                administrator, administrator is null ? null : administrator.VerifyStillValid);
            ownership = null;
            authority.VerifyCurrent();
            return authority;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            ownership?.Dispose();
            throw OwnershipError(error);
        }
    }
    internal static HostAuthority ResumeFixedDecommission(AuthorityPlanResult frozenPlan, string operationId,
        string planDigest, ContractRegistry registry, string productVersion)
    {
        ArgumentNullException.ThrowIfNull(frozenPlan);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentException.ThrowIfNullOrWhiteSpace(productVersion);
        ValidateDecommissionPlan(frozenPlan, operationId, planDigest);
        var administrator = ProvisioningAdministratorProof.Capture();
        DirectoryLease? directory = null;
        try
        {
            directory = FixedCoordinationStore.OpenVerified();
            var authority = ResumeDecommissionCore(directory, frozenPlan, operationId, planDigest, registry, productVersion,
                administrator, intent => RequireServiceExited(intent), fixedStore: true);
            directory = null;
            administrator = null;
            return authority;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            directory?.Dispose();
            throw OwnershipError(error);
        }
        finally { administrator?.Dispose(); }
    }

    internal static void VerifyDecommissionPlanSnapshot(AuthorityPlanResult frozenPlan, ContractRegistry registry,
        string productVersion) => VerifyDecommissionPlanSnapshot(FixedCoordinationStore.ResolvePath(), frozenPlan,
            registry, productVersion);

    internal static void VerifyDecommissionPlanSnapshot(string coordinationDirectory, AuthorityPlanResult frozenPlan,
        ContractRegistry registry, string productVersion)
    {
        var lifecycle = frozenPlan.Plan.Lifecycle ?? throw Recovery();
        var current = ReadLifecycleInventory(coordinationDirectory, registry, productVersion);
        if (!WireJson.Canonicalize(AuthorityJson.Bytes(current)).AsSpan().SequenceEqual(
                WireJson.Canonicalize(AuthorityJson.Bytes(lifecycle))))
            throw Recovery();
    }

    // Isolated transaction fixture. The injected custody action must prove the
    // original service writer exited; this path never reaches fixed storage.
    internal static HostAuthority ResumeDecommissionForTest(string coordinationDirectory, AuthorityPlanResult frozenPlan,
        string operationId, string planDigest, ContractRegistry registry, string productVersion, Action verifyExited)
    {
        ArgumentNullException.ThrowIfNull(verifyExited);
        ValidateDecommissionPlan(frozenPlan, operationId, planDigest);
        DirectoryLease? directory = null;
        try
        {
            directory = DirectoryLease.Open(coordinationDirectory);
            var authority = ResumeDecommissionCore(directory, frozenPlan, operationId, planDigest, registry, productVersion,
                null, _ => verifyExited(), fixedStore: false);
            directory = null;
            return authority;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            directory?.Dispose();
            throw OwnershipError(error);
        }
    }

    internal static void ValidateDecommissionPlan(AuthorityPlanResult frozenPlan, string operationId, string planDigest)
    {
        if (frozenPlan.SchemaVersion != 1 || frozenPlan.AuthorityReady || frozenPlan.ExecutionAvailable ||
            frozenPlan.PlanDigest != planDigest || frozenPlan.Plan is not
            { SchemaVersion: 1, Action: "decommission", State: "reviewable" } plan ||
            plan.Blockers.IsDefault || plan.Blockers.Length != 0 || plan.Policy is null || plan.Machine is null ||
            plan.CoordinationStore is null || plan.Service is null || plan.Lifecycle is not { } lifecycle ||
            WireJson.Digest(AuthorityJson.Bytes(plan)) != planDigest || lifecycle.SchemaVersion != 1 ||
            lifecycle.OperationId is not { } originalOperation || !GuidText(originalOperation) ||
            !GuidText(operationId) || operationId == originalOperation ||
            lifecycle.PayloadDigest is not { } lifecyclePayload || !IsSha256(lifecyclePayload) ||
            lifecycle.ServiceConfigurationDigest is not { } lifecycleConfiguration ||
            !IsSha256(lifecycleConfiguration) || !IsSha256(lifecycle.PlanDigest) || !IsSha256(lifecycle.RecordDigest) ||
            lifecycle.Revision < 1 || lifecycle.Phase != "provisioned" ||
            lifecycle.ServiceName != AuthorityPlanning.ServiceName ||
            lifecycle.AccountName != AuthorityPlanning.AccountName ||
            lifecycle.ServiceSid != AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName) ||
            plan.CoordinationStore.Path is not { } storePath || !Path.IsPathFullyQualified(storePath))
            throw Recovery();
    }

    private static HostAuthority ResumeDecommissionCore(DirectoryLease directory, AuthorityPlanResult frozenPlan,
        string operationId, string planDigest, ContractRegistry registry, string productVersion,
        ProvisioningAdministratorProof? administrator, Action<MachineProvisioningIntent> verifyExited, bool fixedStore)
    {
        FileStream? ownership = null;
        try
        {
            if (fixedStore && !StringComparer.OrdinalIgnoreCase.Equals(directory.Path, FixedCoordinationStore.ResolvePath()) ||
                !StringComparer.OrdinalIgnoreCase.Equals(directory.Path, frozenPlan.Plan.CoordinationStore.Path))
                throw Recovery();
            ownership = directory.OpenExclusive(LockFile, out _, existingOnly: true);
            if (ownership.Length != 0) throw Recovery();
            var lockIdentity = directory.GetOwnershipLockIdentity(ownership, LockFile);
            var bytes = directory.Read(RecordFile) ?? throw Recovery();
            var record = ValidatePrevious(bytes, directory, registry, productVersion);
            if (record.UpgradeIntent is { Phase: "intent-recorded" or "payload-staged" or "scm-configured" or
                "handoff-pending" or "rollback-started" })
                throw Recovery();
            var provisioning = record.MachineProvisioningIntent;
            var decommission = record.DecommissionIntent;
            var lifecycle = frozenPlan.Plan.Lifecycle ?? throw Recovery();
            if (record.LockIdentity != lockIdentity.Key || !EmptyForDecommission(record) ||
                record.Descriptor.AuthorityId != lifecycle.AuthorityId ||
                record.Descriptor.AuthorityEpoch != lifecycle.AuthorityEpoch ||
                record.Descriptor.CoordinationStoreIdentity != directory.IdentityKey)
                throw Recovery();
            if (provisioning is null)
            {
                if (decommission is not { Phase: "committed" } committed ||
                    record.CoordinationKind != "retired" ||
                    committed.OperationId != operationId || committed.PlanDigest != planDigest ||
                    committed.OriginalRecordDigest != lifecycle.RecordDigest ||
                    committed.OriginalRevision != lifecycle.Revision ||
                    committed.AuthorityId != lifecycle.AuthorityId ||
                    committed.AuthorityEpoch != lifecycle.AuthorityEpoch ||
                    committed.StoreIdentity != lifecycle.StoreIdentity ||
                    committed.PayloadDigest != lifecycle.PayloadDigest ||
                    committed.ServiceConfigurationDigest != lifecycle.ServiceConfigurationDigest)
                    throw Recovery();
            }
            else
            {
                var receipt = provisioning.ProvisionedReceipt ?? throw Recovery();
                var upgrade = record.UpgradeIntent;
                var upgraded = upgrade is { Phase: "new-started" or "committed" };
                var effectivePayload = upgraded ? upgrade!.TargetPayloadDigest : receipt.PayloadDigest;
                var effectiveConfiguration = upgraded ? upgrade!.TargetServiceConfigurationDigest :
                    receipt.ServiceConfigurationDigest;
                if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != lifecycle.RecordDigest ||
                    provisioning.SchemaVersion != 2 || provisioning.Phase != "provisioned" ||
                    provisioning.Revision != 8 || provisioning.OperationId != lifecycle.OperationId ||
                    provisioning.PlanDigest != lifecycle.PlanDigest ||
                    provisioning.ProvisioningId != lifecycle.ProvisioningId ||
                    provisioning.AuthorityId != lifecycle.AuthorityId ||
                    provisioning.AuthorityEpoch != lifecycle.AuthorityEpoch ||
                    provisioning.StoreIdentity != lifecycle.StoreIdentity ||
                    provisioning.PayloadStage is not { } stage || receipt.PayloadDigest != stage.PayloadDigest ||
                    effectivePayload != lifecycle.PayloadDigest ||
                    stage.BinDirectoryIdentity is null || stage.TargetDirectoryIdentity is null ||
                    effectiveConfiguration != lifecycle.ServiceConfigurationDigest ||
                    record.CoordinationKind != "provisioning" ||
                    provisioning.LockIdentity != lockIdentity.Key ||
                    provisioning.StoreIdentity != directory.IdentityKey ||
                    provisioning.Revision != lifecycle.Revision)
                    throw Recovery();
                if (decommission is { } existing &&
                    (existing.OperationId != operationId || existing.PlanDigest != planDigest ||
                     existing.OriginalRecordDigest != lifecycle.RecordDigest ||
                     existing.OriginalRevision != lifecycle.Revision))
                    throw Recovery();
                verifyExited(provisioning);
            }
            var authority = new HostAuthority(directory, ownership, lockIdentity, registry, productVersion, record, bytes,
                administrator, administrator is null ? null : administrator.VerifyStillValid);
            ownership = null;
            authority.VerifyCurrent();
            return authority;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            ownership?.Dispose();
            throw OwnershipError(error);
        }
    }

    internal DecommissionIntent BeginDecommission(string operationId, string planDigest, string scmState)
    {
        RequireDecommissionWriter();
        if (scmState is not ("stopped" or "absent")) throw Recovery();
        var original = machineProvisioningIntent ?? throw Recovery();
        var receipt = original.ProvisionedReceipt ?? throw Recovery();
        var stage = original.PayloadStage ?? throw Recovery();
        var upgraded = upgradeIntent is { Phase: "new-started" or "committed" };
        var payloadDigest = upgraded ? upgradeIntent!.TargetPayloadDigest : receipt.PayloadDigest;
        var targetIdentity = upgraded ? upgradeIntent!.TargetDirectoryIdentity : stage.TargetDirectoryIdentity;
        var configurationDigest = upgraded ? upgradeIntent!.TargetServiceConfigurationDigest : receipt.ServiceConfigurationDigest;
        if (decommissionIntent is { } existing)
        {
            if (existing.OperationId != operationId || existing.PlanDigest != planDigest ||
                existing.OriginalRevision != original.Revision ||
                existing.PayloadDigest != payloadDigest ||
                existing.BinDirectoryIdentity != stage.BinDirectoryIdentity ||
                existing.TargetDirectoryIdentity != targetIdentity)
                throw Recovery();
            return existing;
        }
        var intent = new DecommissionIntent(1, operationId, planDigest,
            Convert.ToHexStringLower(SHA256.HashData(publishedRecord)), original.Revision,
            Descriptor.AuthorityId, Descriptor.AuthorityEpoch, original.StoreIdentity,
            stage.BinDirectoryIdentity, targetIdentity, payloadDigest,
            configurationDigest, 1, "intent-recorded", scmState, "present", Now(),
            upgraded ? receipt.PayloadDigest : null,
            upgraded ? stage.TargetDirectoryIdentity : null);
        WriteDecommission(intent);
        return intent;
    }

    internal DecommissionIntent AdvanceDecommission(string phase, string scmState, string payloadState)
    {
        RequireDecommissionWriter();
        var current = decommissionIntent ?? throw Recovery();
        var expected = current.Phase switch
        {
            "intent-recorded" => "scm-retiring",
            "scm-retiring" => "scm-retired",
            "scm-retired" => "payload-removed",
            "payload-removed" => "committed",
            _ => throw Recovery(),
        };
        if (phase != expected) throw Recovery();
        var next = current with
        {
            Revision = current.Revision + 1, Phase = phase, ScmState = scmState, PayloadState = payloadState,
            RecordedAt = Now(),
        };
        WriteDecommission(next);
        return next;
    }

    internal DecommissionIntent CommitDecommission()
    {
        RequireDecommissionWriter();
        var current = decommissionIntent ?? throw Recovery();
        if (current.Phase != "payload-removed" || current.PayloadState is not ("removed" or "absent"))
            throw Recovery();
        machineProvisioningIntent = null;
        upgradeIntent = null;
        var next = current with { Revision = 5, Phase = "committed", RecordedAt = Now() };
        WriteDecommission(next);
        return next;
    }

    private void WriteDecommission(DecommissionIntent next)
    {
        RequireDecommissionWriter();
        try
        {
            decommissionIntent = next;
            var bytes = RecordBytes([], resourceClaims, volumeReservations, decommission: next);
            _ = ValidatePrevious(bytes, directory, registry, productVersion);
            directory.Publish(RecordFile, bytes, publishedRecord);
            publishedRecord = bytes;
            VerifyCurrent();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            faulted = true;
            throw OwnershipError(error);
        }
    }

    private void RequireDecommissionWriter()
    {
        if (disposed) throw new ContractError("OwnerEpochStale");
        if (faulted || !decommissioning) throw Recovery();
        verifyDecommissionCustody?.Invoke();
        decommissionAdministrator?.VerifyStillValid();
        VerifyCurrent();
    }

    private static bool EmptyForDecommission(AuthorityRecord record) =>
        !record.RootAdmissionStarted && record.Roots.Length == 0 && record.ResourceClaims.Length == 0 &&
        record.VolumeReservations.Length == 0 && record.ProcessClaims.Length == 0 &&
        record.DeviceTopology.Length == 0 && record.LegacyAttempts.Length == 0 &&
        record.RootDrainIntents.Length == 0 && record.RootRecoveryIntent is null &&
        (record.ProductInstallRegistrations?.Length ?? 0) == 0 && (record.RetentionPins?.Length ?? 0) == 0;

    private static void RequireServiceExited(MachineProvisioningIntent intent)
    {
        if (intent.ProvisionedReceipt is null) throw Recovery();
        if (IsOriginalProvisionerLive(intent.ProvisionedReceipt.ServiceProcess))
            throw new ContractError("ResourceBusy", "The fixed service process is still active.");
    }

    private static string Now() => DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
        System.Globalization.CultureInfo.InvariantCulture);
}
