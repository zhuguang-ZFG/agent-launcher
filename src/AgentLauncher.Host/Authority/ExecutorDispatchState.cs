using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Authority;

internal sealed partial class HostAuthority
{
    /// <summary>
    /// Returns the live fencing token for a held shared-resource claim, for
    /// executor dispatch gating (E19-A). Read-only and lock-scoped: the
    /// caller compares it against the binding under the same authority
    /// lock discipline via LinuxExecutorBridge. A missing, released or
    /// epoch-stale claim is a dispatch conflict, never a silent pass.
    /// </summary>
    internal long ExecutorClaimFencingToken(RootOwnerBinding owner, string operationId, string claimId)
    {
        lock (sync)
        {
            RequireAdmission(RequireBoundOwner(owner));
            var claim = resourceClaims.SingleOrDefault(candidate => candidate.ClaimId == claimId)
                ?? throw new ContractError("OperationConflict", $"executor claim {claimId} not found");
            if (claim.State != "held" || !claim.BelongsTo(owner, operationId))
                throw new ContractError("OperationConflict", "executor claim is not held by this root and operation");
            if (claim.HostAuthorityId != Descriptor.AuthorityId || claim.AuthorityEpoch != Descriptor.AuthorityEpoch)
                throw new ContractError("OwnerEpochStale");
            return claim.FencingToken;
        }
    }

    internal HostAuthorityDescriptor CurrentDescriptor()
    {
        lock (sync)
        {
            return Descriptor;
        }
    }
}
