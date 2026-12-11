using System.Security.Cryptography;
using System.Security.Principal;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Authority;

// Persisted in the original provisioning record. The original receipt remains
// immutable; the upgrade records the target closure and the service process
// that currently owns the fixed lock. A rolled-back intent is retained so the
// operation cannot be confused with a fresh upgrade.
internal sealed record UpgradeIntent(int SchemaVersion, string OperationId, string PlanDigest, string RequestDigest,
    string OriginalRecordDigest, long OriginalRevision, string AuthorityId, string AuthorityEpoch,
    string StoreIdentity, string LockIdentity, string ServiceName, string AccountName, string ServiceSid,
    string OriginalPayloadDigest, string OriginalServiceConfigurationDigest, string OriginalImagePath,
    string TargetPayloadDigest, string TargetManifestDigest, string TargetRawManifestDigest,
    string TargetImagePath, string TargetServiceConfigurationDigest,
    int ProtocolVersion, long ResourceNamespaceVersion,
    string BinDirectoryIdentity, string TargetDirectoryIdentity, long FileCount, long TotalBytes,
    long Revision, string Phase, string ScmState, string RecordedAt,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    ProcessEvidence? ServiceProcess = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    ProcessEvidence? RollbackServiceProcess = null);

internal sealed partial class HostAuthority
{
    private ProvisioningAdministratorProof? upgradeAdministrator;
    private Action? verifyUpgradeCustody;
    private readonly SecurityIdentifier? upgradeManifestOwner;

    private HostAuthority(DirectoryLease directory, FileStream ownershipLock, DirectoryLease.FileIdentity lockIdentity,
        ContractRegistry registry, string productVersion, AuthorityRecord record, byte[] published,
        ProvisioningAdministratorProof? administrator, Action? verifyCustody, bool upgrade,
        SecurityIdentifier? manifestOwner)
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
        upgradeIntent = record.UpgradeIntent;
        productInstallRegistrations = record.ProductInstallRegistrations ?? [];
        retentionPins = record.RetentionPins ?? [];
        upgradeAdministrator = administrator;
        verifyUpgradeCustody = verifyCustody;
        upgradeManifestOwner = manifestOwner;
        HydrateRecordState(record);
        publishedRecord = published;
    }

    internal UpgradeIntent? Upgrade => upgradeIntent;

    internal sealed record UpgradeStatusTarget(UpgradeIntent Intent, HostAuthorityDescriptor Descriptor,
        string StorePath, string RecordDigest, MachineProvisioningIntent Provisioning);

    internal static void ValidateUpgradePlan(AuthorityPlanResult plan, string operationId, string planDigest)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (!GuidText(operationId) || !IsSha256(planDigest) || plan.PlanDigest != planDigest ||
            WireJson.Digest(AuthorityJson.Bytes(plan.Plan)) != planDigest ||
            plan.Plan is not { SchemaVersion: 1, Action: "service-upgrade", State: "reviewable" } frozen ||
            frozen.Blockers.IsDefault || frozen.Blockers.Length != 0 ||
            frozen.Lifecycle is not { } lifecycle || lifecycle.OperationId == operationId ||
            frozen.TargetPayload is not { State: "Observed" } target ||
            !IsSha256(target.PayloadDigest!) || !IsSha256(target.ManifestDigest!) ||
            target.ProtocolVersion != lifecycle.ProtocolVersion ||
            target.ResourceNamespaceVersion != lifecycle.ResourceNamespaceVersion ||
            lifecycle.PayloadDigest is not { } originalPayload || target.PayloadDigest == originalPayload ||
            lifecycle.StoreIdentity.Length == 0 || lifecycle.ImagePath is not { } originalImage ||
            frozen.Policy.ImagePath is not { } targetImage || frozen.CoordinationStore.Path is not { } storePath ||
            targetImage != ProvisioningManifestContract.ImagePath(storePath, target.PayloadDigest!) ||
            frozen.Precondition.ProvisioningId != lifecycle.ProvisioningId ||
            frozen.Precondition.CurrentPayloadDigest != lifecycle.PayloadDigest)
            throw new ContractError("InvalidRequest", "The service-upgrade plan is not a complete frozen review snapshot.");
    }

    internal static UpgradeStatusTarget? ReadUpgrade(string coordinationDirectory, string operationId,
        ContractRegistry registry, string productVersion)
    {
        ArgumentNullException.ThrowIfNull(registry);
        using var directory = DirectoryLease.Open(coordinationDirectory);
        var bytes = directory.Read(RecordFile) ?? throw Recovery();
        var record = ValidatePrevious(bytes, directory, registry, productVersion);
        if (record.UpgradeIntent is not { } intent) return null;
        if (intent.OperationId != operationId) throw new ContractError("OperationConflict");
        var again = directory.Read(RecordFile);
        if (again is null || !again.AsSpan().SequenceEqual(bytes)) throw Recovery();
        return new(intent, record.Descriptor, directory.Path,
            Convert.ToHexStringLower(SHA256.HashData(bytes)), record.MachineProvisioningIntent ?? throw Recovery());
    }

    internal static UpgradeStatusTarget? ReadFixedUpgrade(string operationId, ContractRegistry registry,
        string productVersion) => ReadUpgrade(FixedCoordinationStore.ResolvePath(), operationId, registry, productVersion);

    // The fixed service is stopped before this writer opens the original lock.
    // The frozen plan can therefore bind the original record bytes without
    // competing with the service writer.
    internal static HostAuthority ResumeFixedUpgrade(AuthorityPlanResult plan, string operationId, string planDigest,
        ContractRegistry registry, string productVersion) => ResumeUpgradeCore(FixedCoordinationStore.ResolvePath(),
            plan, operationId, planDigest, registry, productVersion, fixedStore: true, verifyExited: null,
            administrator: ProvisioningAdministratorProof.Capture());

    internal static HostAuthority ResumeFixedUpgrade(string operationId, string planDigest,
        ContractRegistry registry, string productVersion, Action verifyExited) => ResumeUpgradeCore(
            FixedCoordinationStore.ResolvePath(), null, operationId, planDigest, registry, productVersion,
            fixedStore: true, verifyExited, administrator: ProvisioningAdministratorProof.Capture());

    internal static HostAuthority ResumeUpgradeForTest(string coordinationDirectory, AuthorityPlanResult? plan,
        string operationId, string planDigest, ContractRegistry registry, string productVersion,
        Action verifyExited) => ResumeUpgradeCore(coordinationDirectory, plan, operationId, planDigest, registry,
            productVersion, fixedStore: false, verifyExited, administrator: null);

    private static HostAuthority ResumeUpgradeCore(string coordinationDirectory, AuthorityPlanResult? plan,
        string operationId, string planDigest, ContractRegistry registry, string productVersion, bool fixedStore,
        Action? verifyExited, ProvisioningAdministratorProof? administrator)
    {
        DirectoryLease? directory = null;
        FileStream? ownership = null;
        try
        {
            if (!GuidText(operationId) || !IsSha256(planDigest)) throw Recovery();
            if (fixedStore && !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(coordinationDirectory),
                FixedCoordinationStore.ResolvePath())) throw Recovery();
            directory = fixedStore ? FixedCoordinationStore.OpenVerified() : DirectoryLease.Open(coordinationDirectory);
            ownership = directory.OpenExclusive(LockFile, out _, existingOnly: true);
            if (ownership.Length != 0) throw Recovery();
            var lockIdentity = directory.GetOwnershipLockIdentity(ownership, LockFile);
            var bytes = directory.Read(RecordFile) ?? throw Recovery();
            var record = ValidatePrevious(bytes, directory, registry, productVersion);
            if (record.DecommissionIntent is not null) throw Recovery();
            var provisioning = record.MachineProvisioningIntent ?? throw Recovery();
            if (provisioning.Phase != "provisioned" || provisioning.Revision != 8 ||
                provisioning.ProvisionedReceipt is not { } receipt || provisioning.PayloadStage is not { } stage)
                throw Recovery();
            if (record.LockIdentity != lockIdentity.Key || record.Descriptor.CoordinationStoreIdentity != directory.IdentityKey ||
                provisioning.LockIdentity != lockIdentity.Key || provisioning.StoreIdentity != directory.IdentityKey)
                throw Recovery();
            verifyExited?.Invoke();

            var current = record.UpgradeIntent;
            if (current is not null && current.OperationId != operationId)
                throw new ContractError("OperationConflict");
            if (current is not null && current.PlanDigest != planDigest) throw Recovery();

            if (current is null)
            {
                if (plan is null) throw Recovery();
                var lifecycle = plan.Plan.Lifecycle ?? throw Recovery();
                if (plan.Plan.Action != "service-upgrade" || plan.Plan.State != "reviewable" ||
                    plan.PlanDigest != planDigest || lifecycle.OperationId != provisioning.OperationId ||
                    lifecycle.RecordDigest != Convert.ToHexStringLower(SHA256.HashData(bytes)) ||
                    lifecycle.Revision != provisioning.Revision ||
                    lifecycle.PayloadDigest != receipt.PayloadDigest ||
                    lifecycle.ServiceConfigurationDigest != receipt.ServiceConfigurationDigest ||
                    plan.Plan.TargetPayload.PayloadDigest is not { } targetDigest ||
                    plan.Plan.TargetPayload.ManifestDigest is not { } targetManifest ||
                    plan.Plan.Policy.ImagePath is not { } targetImage)
                    throw Recovery();
                var intent = new UpgradeIntent(1, operationId, planDigest, provisioning.RequestDigest,
                    lifecycle.RecordDigest, lifecycle.Revision, record.Descriptor.AuthorityId,
                    record.Descriptor.AuthorityEpoch, directory.IdentityKey, lockIdentity.Key,
                    plan.Plan.Policy.ServiceName, plan.Plan.Policy.AccountName, plan.Plan.Policy.ServiceSid,
                    receipt.PayloadDigest, receipt.ServiceConfigurationDigest,
                    provisioning.FrozenPlan.Policy.ImagePath ?? throw Recovery(),
                    targetDigest, targetManifest, targetManifest,
                    targetImage, targetImage == provisioning.FrozenPlan.Policy.ImagePath ? receipt.ServiceConfigurationDigest : Hash(targetImage),
                    plan.Plan.TargetPayload.ProtocolVersion, record.Descriptor.ResourceNamespaceVersion,
                    stage.BinDirectoryIdentity, "", plan.Plan.TargetPayload.FileCount,
                    plan.Plan.TargetPayload.TotalBytes, 1, "intent-recorded", "old-stopped", UpgradeTimestamp(),
                    ServiceProcess: null, RollbackServiceProcess: null);
                current = intent;
                ValidateUpgrade(current, provisioning, record.Descriptor, lockIdentity.Key);
            }

            var authority = new HostAuthority(directory, ownership, lockIdentity, registry, productVersion, record, bytes,
                administrator, verifyExited, upgrade: true,
                manifestOwner: fixedStore ? null : new SecurityIdentifier(NativeIdentity.Current().UserSid));
            directory = null;
            ownership = null;
            administrator = null;
            authority.upgradeIntent = current;
            authority.BeginUpgrade(current);
            return authority;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            ownership?.Dispose();
            directory?.Dispose();
            administrator?.Dispose();
            throw OwnershipError(error);
        }
    }

    private static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));

    private static string UpgradeTimestamp() => DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
        System.Globalization.CultureInfo.InvariantCulture);

    private void HydrateRecordState(AuthorityRecord record)
    {
        admittedRoots.Clear();
        foreach (var binding in record.Roots) admittedRoots.Add(binding.RootId, binding);
        rootOwnerProcesses.Clear();
        foreach (var host in record.RootOwnerProcesses ?? []) rootOwnerProcesses.Add(host.Owner.RootId, host.Process);
        resourceClaims = record.ResourceClaims;
        volumeReservations = record.VolumeReservations;
        processClaims = record.ProcessClaims;
        deviceTopology = record.DeviceTopology;
        legacyAttempts = record.LegacyAttempts;
        rootDrainIntents = record.RootDrainIntents;
        rootRecoveryIntent = record.RootRecoveryIntent;
        rootAdmissionStarted = record.RootAdmissionStarted;
    }

    private void BeginUpgrade(UpgradeIntent next)
    {
        lock (sync)
        {
            RequireUpgradeWriter();
            if (upgradeIntent is null || upgradeIntent.OperationId != next.OperationId ||
                upgradeIntent.PlanDigest != next.PlanDigest) throw Recovery();
            upgradeIntent = next;
            PublishUpgradeBytes();
        }
    }

    internal UpgradeIntent BeginUpgradeTargetStaging(UpgradeIntent current)
    {
        lock (sync)
        {
            RequireUpgradeWriter();
            if (upgradeIntent is null || current.OperationId != upgradeIntent.OperationId ||
                current.PlanDigest != upgradeIntent.PlanDigest || upgradeIntent.Phase != "intent-recorded" ||
                current.BinDirectoryIdentity.Length == 0 || current.TargetDirectoryIdentity.Length != 0)
                throw Recovery();
            var next = current with { Revision = 2, Phase = "payload-staged", ScmState = "old-stopped" };
            upgradeIntent = next;
            PublishUpgradeBytes();
            return next;
        }
    }

    internal UpgradeIntent CompleteUpgradeTargetStaging(string binIdentity, string targetIdentity,
        string rawManifestDigest, long fileCount, long totalBytes)
    {
        lock (sync)
        {
            RequireUpgradeWriter();
            var current = upgradeIntent ?? throw Recovery();
            if (current.Phase != "payload-staged" || current.BinDirectoryIdentity.Length == 0 ||
                current.TargetDirectoryIdentity.Length != 0 || binIdentity != current.BinDirectoryIdentity ||
                !IsSha256(rawManifestDigest) || rawManifestDigest != current.TargetManifestDigest ||
                fileCount != current.FileCount || totalBytes != current.TotalBytes ||
                fileCount < 1 || fileCount > 5000 ||
                totalBytes < 1 || totalBytes > 1024L * 1024 * 1024)
                throw Recovery();
            var next = current with
            {
                BinDirectoryIdentity = binIdentity,
                TargetDirectoryIdentity = targetIdentity,
                TargetRawManifestDigest = rawManifestDigest,
                FileCount = fileCount,
                TotalBytes = totalBytes,
            };
            ValidateUpgrade(next, machineProvisioningIntent, Descriptor, lockIdentity.Key);
            upgradeIntent = next;
            PublishUpgradeBytes();
            return next;
        }
    }

    internal UpgradeIntent CompleteUpgradeTargetStagingForTest(string operationId, string planDigest,
        string binIdentity, string targetIdentity, string rawManifestDigest, long fileCount, long totalBytes)
    {
        var current = upgradeIntent ?? throw Recovery();
        if (current.OperationId != operationId || current.PlanDigest != planDigest) throw Recovery();
        return CompleteUpgradeTargetStaging(binIdentity, targetIdentity, rawManifestDigest, fileCount, totalBytes);
    }

    internal UpgradeIntent CompleteUpgradeScmConfiguration(string serviceConfigurationDigest)
    {
        lock (sync)
        {
            RequireUpgradeWriter();
            var current = upgradeIntent ?? throw Recovery();
            if (current.Phase != "payload-staged" || !IsSha256(serviceConfigurationDigest)) throw Recovery();
            var next = current with
            {
                Revision = 3,
                Phase = "scm-configured",
                ScmState = "target-configured",
                TargetServiceConfigurationDigest = serviceConfigurationDigest,
            };
            ValidateUpgrade(next, machineProvisioningIntent, Descriptor, lockIdentity.Key);
            upgradeIntent = next;
            PublishUpgradeBytes();
            PublishUpgradeManifest(next);
            return next;
        }
    }

    internal UpgradeIntent PrepareUpgradeHandoff()
    {
        lock (sync)
        {
            RequireUpgradeWriter();
            var current = upgradeIntent ?? throw Recovery();
            if (current.Phase != "scm-configured") throw Recovery();
            var next = current with { Revision = 4, Phase = "handoff-pending" };
            ValidateUpgrade(next, machineProvisioningIntent, Descriptor, lockIdentity.Key);
            PublishUpgradeManifest(next);
            upgradeIntent = next;
            PublishUpgradeBytes();
            return next;
        }
    }

    // Called only by the fixed service after it opens the target image and before
    // it serves any client. The record adopts the live service process so status
    // and manifest discovery compare against the actual owner.
    internal void AdvanceFixedUpgradeFromService()
    {
        lock (sync)
        {
            if (upgradeIntent is not { } current) return;
            var proof = coordinatorProcessProof ?? throw Recovery();
            if (proof.ProcessEvidence != Process ||
                Process.UserSid != AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName)) throw Recovery();
            AdvanceFixedUpgrade(current, proof.ImagePath, proof.VerifyStillValid);
        }
    }

    // Isolated fixture transition. Native service proof cannot be fabricated; the
    // record process and image path are supplied by the caller.
    internal UpgradeIntent AdvanceFixedUpgradeFromServiceForTest(string imagePath)
    {
        lock (sync)
        {
            var current = upgradeIntent ?? throw Recovery();
            AdvanceFixedUpgrade(current, imagePath, null);
            return upgradeIntent!;
        }
    }

    private void AdvanceFixedUpgrade(UpgradeIntent current, string imagePath, Action? verifyNative)
    {
            if (current.Phase == "handoff-pending")
            {
                if (Path.GetFileName(Path.GetDirectoryName(imagePath)) != current.TargetPayloadDigest)
                    throw Recovery();
                var next = current with
                {
                    Revision = 5,
                    Phase = "new-started",
                    ScmState = "target-running",
                    ServiceProcess = Process,
                };
                ValidateUpgrade(next, machineProvisioningIntent, Descriptor with
                {
                    CoordinatorProcessIdentity = Process.Identity,
                    BootIdentity = Process.BootIdentity,
                }, lockIdentity.Key);
                upgradeIntent = next;
                Descriptor = Descriptor with
                {
                    CoordinatorProcessIdentity = Process.Identity,
                    BootIdentity = Process.BootIdentity,
                };
                recordedProcessOverride = Process;
                verifyNative?.Invoke();
                PublishUpgradeBytes();
                VerifyCurrent();
                return;
            }
            if (current.Phase == "rollback-started") return;
            if (current.Phase is not ("new-started" or "committed" or "rolled-back")) throw Recovery();
            var expectedPayload = current.Phase == "rolled-back" ? current.OriginalPayloadDigest : current.TargetPayloadDigest;
            if (Path.GetFileName(Path.GetDirectoryName(imagePath)) != expectedPayload) throw Recovery();
            var expectedProcess = current.Phase == "rolled-back" ? current.RollbackServiceProcess : current.ServiceProcess;
            if (expectedProcess == Process) return;
            var adopted = current.Phase == "rolled-back"
                ? current with { RollbackServiceProcess = Process }
                : current with { ServiceProcess = Process };
            Descriptor = Descriptor with
            {
                CoordinatorProcessIdentity = Process.Identity,
                BootIdentity = Process.BootIdentity,
            };
            ValidateUpgrade(adopted, machineProvisioningIntent, Descriptor, lockIdentity.Key);
            upgradeIntent = adopted;
            recordedProcessOverride = Process;
            verifyNative?.Invoke();
            PublishUpgradeBytes();
            VerifyCurrent();
    }

    internal void CompleteFixedUpgrade()
    {
        lock (sync)
        {
            if (upgradeIntent is not { } current) return;
            if (current.Phase == "rollback-started")
            {
                CompleteUpgradeRollbackFromService();
                return;
            }
            if (current.Phase != "new-started") return;
            var next = current with { Revision = 6, Phase = "committed", ScmState = "target-running" };
            ValidateUpgrade(next, machineProvisioningIntent, Descriptor, lockIdentity.Key);
            upgradeIntent = next;
            PublishUpgradeBytes();
            VerifyCurrent();
        }
    }

    internal UpgradeIntent BeginUpgradeRollback()
    {
        lock (sync)
        {
            RequireUpgradeWriter();
            var current = upgradeIntent ?? throw Recovery();
            if (current.Phase == "rolled-back") return current;
            if (current.Phase is "rollback-started") return current;
            var next = current with { Revision = 7, Phase = "rollback-started", ScmState = "target-stopped" };
            ValidateUpgrade(next, machineProvisioningIntent, Descriptor, lockIdentity.Key);
            upgradeIntent = next;
            PublishUpgradeBytes();
            PublishOriginalManifest();
            return next;
        }
    }

    internal void CompleteUpgradeRollbackFromService()
    {
        lock (sync)
        {
            var proof = coordinatorProcessProof ?? throw Recovery();
            if (proof.ProcessEvidence != Process) throw Recovery();
            CompleteUpgradeRollbackFromService(proof.ImagePath, proof.VerifyStillValid);
        }
    }

    // Isolated fixture transition for the rollback commit normally performed by
    // the restored fixed service.
    internal UpgradeIntent CompleteUpgradeRollbackFromServiceForTest(string imagePath)
    {
        lock (sync)
        {
            CompleteUpgradeRollbackFromService(imagePath, null);
            return upgradeIntent!;
        }
    }

    private void CompleteUpgradeRollbackFromService(string imagePath, Action? verifyNative)
    {
        var current = upgradeIntent ?? throw Recovery();
        if (current.Phase != "rollback-started" ||
            Path.GetFileName(Path.GetDirectoryName(imagePath)) != current.OriginalPayloadDigest)
            throw Recovery();
        var next = current with
        {
            Revision = 8,
            Phase = "rolled-back",
            ScmState = "old-running",
            RollbackServiceProcess = Process,
        };
        Descriptor = Descriptor with
        {
            CoordinatorProcessIdentity = Process.Identity,
            BootIdentity = Process.BootIdentity,
        };
        ValidateUpgrade(next, machineProvisioningIntent, Descriptor, lockIdentity.Key);
        upgradeIntent = next;
        recordedProcessOverride = Process;
        verifyNative?.Invoke();
        PublishUpgradeBytes();
        VerifyCurrent();
    }

    private void PublishUpgradeManifest(UpgradeIntent intent)
    {
        var provisioning = machineProvisioningIntent ?? throw Recovery();
        var body = ProvisioningManifestContract.CreateForUpgrade(provisioning, intent, Descriptor.Endpoint);
        directory.PublishManifest(ProvisioningManifestContract.Bytes(body), upgradeManifestOwner);
    }

    private void PublishOriginalManifest()
    {
        var provisioning = machineProvisioningIntent ?? throw Recovery();
        var body = ProvisioningManifestContract.Create(provisioning, Descriptor.Endpoint);
        directory.ReplaceManifest(ProvisioningManifestContract.Bytes(body), upgradeManifestOwner);
    }

    internal void RestoreUpgradeManifest() => PublishOriginalManifest();

    private void PublishUpgradeBytes()
    {
        try
        {
            var next = RecordBytes([], resourceClaims, volumeReservations, upgrade: upgradeIntent);
            directory.Publish(RecordFile, next, publishedRecord);
            publishedRecord = next;
        }
        catch
        {
            faulted = true;
            throw;
        }
    }

    private void RequireUpgradeWriter()
    {
        if (disposed || faulted) throw Recovery();
        verifyUpgradeCustody?.Invoke();
        upgradeAdministrator?.VerifyStillValid();
    }

    private static void ValidateUpgrade(UpgradeIntent? intent, MachineProvisioningIntent? provisioning,
        HostAuthorityDescriptor descriptor, string lockIdentity)
    {
        if (intent is null) return;
        var phaseRevision = intent.Phase switch
        {
            "intent-recorded" => 1,
            "payload-staged" => 2,
            "scm-configured" => 3,
            "handoff-pending" => 4,
            "new-started" => 5,
            "committed" => 6,
            "rollback-started" => 7,
            "rolled-back" => 8,
            _ => 0,
        };
        if (intent.SchemaVersion != 1 || phaseRevision == 0 || intent.Revision != phaseRevision ||
            !GuidText(intent.OperationId) || !IsSha256(intent.PlanDigest) || !IsSha256(intent.RequestDigest) ||
            !IsSha256(intent.OriginalRecordDigest) || intent.OriginalRevision < 1 ||
            intent.AuthorityId != descriptor.AuthorityId || intent.AuthorityEpoch != descriptor.AuthorityEpoch ||
            intent.StoreIdentity != descriptor.CoordinationStoreIdentity || intent.LockIdentity != lockIdentity ||
            !IsSha256(intent.OriginalPayloadDigest) || !IsSha256(intent.OriginalServiceConfigurationDigest) ||
            !IsSha256(intent.TargetPayloadDigest) || !IsSha256(intent.TargetManifestDigest) ||
            !IsSha256(intent.TargetRawManifestDigest) || !IsSha256(intent.TargetServiceConfigurationDigest) ||
            intent.ProtocolVersion != 1 || intent.ResourceNamespaceVersion != descriptor.ResourceNamespaceVersion ||
            !Timestamp(intent.RecordedAt) ||
            intent.ServiceName != AuthorityPlanning.ServiceName || intent.AccountName != AuthorityPlanning.AccountName ||
            intent.ServiceSid != AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName))
            throw Recovery();
        if (provisioning is not { Phase: "provisioned", Revision: 8 } ||
            provisioning.ProvisionedReceipt is not { } receipt || provisioning.PayloadStage is not { } stage ||
            intent.OperationId == provisioning.OperationId ||
            intent.OriginalPayloadDigest != receipt.PayloadDigest ||
            intent.OriginalPayloadDigest != stage.PayloadDigest ||
            intent.OriginalServiceConfigurationDigest != receipt.ServiceConfigurationDigest ||
            intent.OriginalImagePath != provisioning.FrozenPlan.Policy.ImagePath ||
            intent.TargetPayloadDigest == intent.OriginalPayloadDigest)
            throw Recovery();
        var expectedTargetImage = ProvisioningManifestContract.ImagePath(
            provisioning.FrozenPlan.CoordinationStore.Path ?? throw Recovery(), intent.TargetPayloadDigest);
        if (intent.TargetImagePath != expectedTargetImage) throw Recovery();
        var staged = intent.Phase is "scm-configured" or "handoff-pending" or "new-started" or "committed";
        if (staged && (string.IsNullOrEmpty(intent.BinDirectoryIdentity) || string.IsNullOrEmpty(intent.TargetDirectoryIdentity) ||
            intent.FileCount < 1 || intent.FileCount > 5000 || intent.TotalBytes < 1 || intent.TotalBytes > 1024L * 1024 * 1024))
            throw Recovery();
        if (intent.Phase is ("intent-recorded" or "payload-staged") && intent.ScmState != "old-stopped" ||
            intent.Phase == "scm-configured" && intent.ScmState != "target-configured" ||
            intent.Phase == "handoff-pending" && intent.ScmState != "target-configured" ||
            intent.Phase is ("new-started" or "committed") && intent.ScmState != "target-running" ||
            intent.Phase == "rollback-started" && intent.ScmState != "target-stopped" ||
            intent.Phase == "rolled-back" && intent.ScmState != "old-running")
            throw Recovery();
        if (intent.Phase is ("new-started" or "committed") &&
            (intent.ServiceProcess is null || intent.ServiceProcess.UserSid != AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName)))
            throw Recovery();
        if (intent.Phase == "rolled-back" &&
            (intent.RollbackServiceProcess is null ||
             intent.RollbackServiceProcess.UserSid != AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName)))
            throw Recovery();
    }

    private static bool Timestamp(string value) =>
        DateTime.TryParseExact(value, "yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
            out var parsed) &&
        parsed.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture) == value;
}
