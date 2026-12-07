using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Authority;

internal sealed partial class HostAuthority
{
    // This creates only the original machine record. No caller-selected path,
    // payload deployment, SCM mutation, service start or execution admission.
    internal static HostAuthority CreateFixedProvisioning(AuthorityPlanResult frozenPlan, string operationId,
        ContractRegistry registry, string productVersion)
    {
        using var administrator = ProvisioningAdministratorProof.Capture();
        ArgumentNullException.ThrowIfNull(registry);
        ValidateFrozenProvisioningPlan(frozenPlan);
        if (!GuidText(operationId)) throw Recovery();
        VerifyProvisioningMachine(frozenPlan.Plan);
        var process = NativeIdentity.Current();
        if (frozenPlan.Plan.Policy.ClientSids[0] != process.UserSid) throw Recovery();

        // A service without an original record is never an empty environment.
        void VerifyWriter()
        {
            administrator.VerifyStillValid();
            var service = CoordinatorServiceInspection.Observe();
            if (service.ServiceName != AuthorityPlanning.ServiceName || service.State != "absent" || service.Error != "Win32:1060")
                throw Recovery();
        }

        DirectoryLease? created = null;
        try
        {
            VerifyWriter();
            created = FixedCoordinationStore.CreateExpectedAbsent(frozenPlan.Plan, VerifyWriter);
            var transferred = created;
            created = null; // The shared initial-publication kernel owns all cleanup from here.
            return CreateInitialProvisioningRecord(transferred, frozenPlan, operationId, registry, productVersion, VerifyWriter);
        }
        finally { created?.Dispose(); }
    }

    // The private persistence kernel is also exercised with a real newly-created
    // current-user TEMP lease. Its verifier then proves only that fixture writer,
    // never administrator authorization or production trust-anchor creation.
    private static HostAuthority CreateInitialProvisioningRecord(DirectoryLease createdDirectory,
        AuthorityPlanResult frozenPlan, string operationId, ContractRegistry registry, string productVersion, Action verifyWriter)
    {
        ArgumentNullException.ThrowIfNull(createdDirectory);
        FileStream? ownership = null;
        HostAuthority? authority = null;
        try
        {
            ArgumentNullException.ThrowIfNull(registry);
            ArgumentNullException.ThrowIfNull(verifyWriter);
            ValidateFrozenProvisioningPlan(frozenPlan);
            if (!GuidText(operationId)) throw Recovery();
            VerifyProvisioningMachine(frozenPlan.Plan);
            var process = NativeIdentity.Current();
            ValidateProcess(process, registry);
            if (frozenPlan.Plan.Policy.ClientSids[0] != process.UserSid ||
                !StringComparer.OrdinalIgnoreCase.Equals(frozenPlan.Plan.CoordinationStore.Path, createdDirectory.Path)) throw Recovery();
            var observation = FixedCoordinationStore.ObserveForPlanAt(createdDirectory.Path);
            if (observation.State != "present" || observation.ErrorCode is not null ||
                observation.TargetIdentity != createdDirectory.IdentityKey ||
                observation.ParentIdentity != frozenPlan.Plan.CoordinationStore.ParentIdentity ||
                !SameCanonical(observation.Anchors, frozenPlan.Plan.CoordinationStore.Anchors)) throw Recovery();
            createdDirectory.Verify();
            verifyWriter();
            RequirePristine(createdDirectory);
            ownership = createdDirectory.OpenExclusive(LockFile, out var newLock);
            if (!newLock || ownership.Length != 0) throw Recovery();
            var lockIdentity = createdDirectory.GetOwnershipLockIdentity(ownership, LockFile);
            var descriptor = new HostAuthorityDescriptor(Guid.NewGuid().ToString("D"), Environment.MachineName,
                Guid.NewGuid().ToString("D"), process.BootIdentity, process.Identity, createdDirectory.IdentityKey,
                1, 1, EndpointFor(createdDirectory), "starting");
            AuthorityJson.Validate(registry, "HostAuthorityDescriptor", descriptor);
            authority = new HostAuthority(createdDirectory, ownership, lockIdentity, registry, productVersion, descriptor, process, null);
            ownership = null;
            var intent = new MachineProvisioningIntent(2, Guid.NewGuid().ToString("D"), operationId,
                frozenPlan.PlanDigest, string.Empty, 1, "intent-recorded",
                AuthorityJson.Read<AuthorityPlan>(AuthorityJson.Bytes(frozenPlan.Plan)), createdDirectory.IdentityKey,
                lockIdentity.Key, descriptor.AuthorityId, descriptor.AuthorityEpoch, process);
            authority.machineProvisioningIntent = intent with { RequestDigest = ProvisioningRequestDigest(intent) };
            var bytes = authority.RecordBytes([], [], []);
            _ = ValidatePrevious(bytes, createdDirectory, registry, productVersion);
            authority.VerifyProvisioningObservations(frozenPlan.Plan);
            RequirePristine(createdDirectory, LockFile);
            verifyWriter();
            createdDirectory.Publish(RecordFile, bytes);
            authority.publishedRecord = bytes;
            authority.VerifyCurrent();
            return authority;
        }
        catch (Exception error)
        {
            // Any created directory/lock or already-renamed record stays on disk.
            // Only these retained handles are released; no restart or deletion.
            if (authority is not null)
            {
                authority.faulted = true;
                authority.Dispose();
            }
            else
            {
                try { ownership?.Dispose(); }
                finally { createdDirectory.Dispose(); }
            }
            if (error is OutOfMemoryException) throw;
            throw OwnershipError(error);
        }
    }
}
