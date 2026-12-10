using System.Security.Cryptography;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Authority;

internal sealed partial class HostAuthority
{
    // A resumed administrator helper may continue only the original persisted
    // operation while its record, store and coordination lock identities all
    // match. Starting the fixed service is deliberately not replayed here: the
    // original created-handle custody no longer exists after a process exit.
    internal static HostAuthority ResumeFixedProvisioning(ContractRegistry registry, string productVersion,
        string operationId, string planDigest, AuthorityResumeExpectation? reviewed = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentException.ThrowIfNullOrWhiteSpace(productVersion);
        if (!GuidText(operationId) || !IsSha256(planDigest)) throw Recovery();
        var administrator = ProvisioningAdministratorProof.Capture();
        DirectoryLease? directory = null;
        try
        {
            directory = FixedCoordinationStore.OpenVerified();
            var authority = ResumeCore(directory, registry, productVersion, operationId, planDigest, reviewed, administrator,
                intent => RequireOriginalProvisionerExited(intent, administrator), fixedStore: true);
            directory = null;
            administrator = null; // Custody of the retained admin proof moves to the resumed writer.
            return authority;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            directory?.Dispose();
            throw OwnershipError(error);
        }
        finally { administrator?.Dispose(); }
    }

    // Isolated resume mechanics fixture only. The explicit exit witness replaces
    // the administrator token and proves the original writer is gone; it never
    // reaches the fixed store or the production SCM writer.
    internal static HostAuthority ResumeProvisioningForTest(string coordinationDirectory, ContractRegistry registry,
        string productVersion, string operationId, string planDigest, NativeIdentity.ExitWitness originalExit,
        AuthorityResumeExpectation? reviewed = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(originalExit);
        ArgumentException.ThrowIfNullOrWhiteSpace(productVersion);
        if (!GuidText(operationId) || !IsSha256(planDigest)) throw Recovery();
        DirectoryLease? directory = null;
        try
        {
            directory = DirectoryLease.Open(coordinationDirectory);
            var authority = ResumeCore(directory, registry, productVersion, operationId, planDigest, reviewed, null,
                intent => originalExit.RequireExited(intent.ProvisionerProcess), fixedStore: false);
            directory = null;
            return authority;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            directory?.Dispose();
            throw OwnershipError(error);
        }
    }

    private static HostAuthority ResumeCore(DirectoryLease directory, ContractRegistry registry, string productVersion,
        string operationId, string planDigest, AuthorityResumeExpectation? reviewed,
        ProvisioningAdministratorProof? administrator,
        Action<MachineProvisioningIntent> verifyOriginalExited, bool fixedStore)
    {
        FileStream? ownership = null;
        try
        {
            ownership = directory.OpenExclusive(LockFile, out _, existingOnly: true);
            if (ownership.Length != 0) throw Recovery();
            var lockIdentity = directory.GetOwnershipLockIdentity(ownership, LockFile);
            var bytes = directory.Read(RecordFile) ?? throw Recovery();
            var record = ValidatePrevious(bytes, directory, registry, productVersion);
            var intent = record.MachineProvisioningIntent ?? throw Recovery();
            if (intent.SchemaVersion != 2 || intent.OperationId != operationId || intent.PlanDigest != planDigest ||
                intent.Phase is not ("intent-recorded" or "payload-staging-intent" or "payload-staged" or
                    "scm-create-intent" or "service-configured") ||
                record.CoordinationKind != "provisioning" || record.LockIdentity != lockIdentity.Key ||
                intent.LockIdentity != lockIdentity.Key || intent.StoreIdentity != directory.IdentityKey ||
                record.Process != intent.ProvisionerProcess) throw Recovery();
            if (reviewed is not null &&
                (intent.Revision != reviewed.Revision || intent.Phase != reviewed.Phase ||
                    !string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), reviewed.RecordDigest,
                        StringComparison.Ordinal)))
                throw Recovery();
            if (fixedStore && !StringComparer.OrdinalIgnoreCase.Equals(directory.Path, FixedCoordinationStore.ResolvePath()))
                throw Recovery();
            var process = NativeIdentity.Current();
            ValidateProcess(process, registry);
            NativeIdentity.Verify(process);
            if (record.Process.UserSid != process.UserSid) throw Recovery();
            verifyOriginalExited(intent);
            var authority = new HostAuthority(directory, ownership, lockIdentity, registry, productVersion,
                record.Descriptor, process, intent, record.Process, administrator, () => verifyOriginalExited(intent));
            ownership = null;
            if (!WireJson.Canonicalize(authority.publishedRecord).AsSpan().SequenceEqual(WireJson.Canonicalize(bytes)))
                throw Recovery();
            authority.publishedRecord = bytes;
            authority.VerifyCurrent();
            return authority;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            ownership?.Dispose();
            throw OwnershipError(error);
        }
    }

    private static void RequireOriginalProvisionerExited(MachineProvisioningIntent intent,
        ProvisioningAdministratorProof administrator)
    {
        administrator.VerifyStillValid();
        if (IsOriginalProvisionerLive(intent.ProvisionerProcess))
            throw new ContractError("ResourceBusy", "The original provisioning writer is still active.");
    }

    private static bool IsOriginalProvisionerLive(ProcessEvidence process)
    {
        try { NativeIdentity.Verify(process); return true; }
        catch (ContractError) { return false; }
    }
}
