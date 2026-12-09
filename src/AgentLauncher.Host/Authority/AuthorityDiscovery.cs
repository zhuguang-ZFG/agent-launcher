using System.Collections.Immutable;
using System.Text.Json.Serialization;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Authority;

// Read-only service discovery. A descriptor or process identity is exposed only
// after AuthorityStatus has independently verified the fixed service process,
// the original provisioned receipt, a stable record reread and the live
// writer's authenticated query. Callers may use the result to connect; this
// type never creates, repairs, starts or admits anything itself.
internal sealed record AuthorityDiscoveryResult(int SchemaVersion, string OperationId, string State,
    string? Error, ImmutableArray<PlanBlocker> Blockers, HostAuthorityDescriptor? Authority,
    ProcessEvidence? Server, string? RecordDigest, string? PayloadDigest,
    string? ServiceConfigurationDigest, string? PublishedAt, bool AuthorityReady, bool ExecutionAvailable)
{
    [JsonIgnore]
    internal int ExitCode => State == "provisioned" ? 0 : 4;
}

internal static class AuthorityDiscovery
{
    internal static AuthorityDiscoveryResult Observe(string operationId, ContractRegistry registry, string productVersion)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentException.ThrowIfNullOrWhiteSpace(productVersion);
        HostAuthorityDescriptor? authority = null;
        ProcessEvidence? server = null;
        string? recordDigest = null;
        var status = AuthorityStatus.Observe(operationId, registry, productVersion, (descriptor, process, digest) =>
        {
            authority = descriptor;
            server = process;
            recordDigest = digest;
        });
        return Create(operationId, registry, status, authority, server, recordDigest);
    }

    // Pure projection over already-verified status and service evidence. The
    // production caller above can supply the latter only from the authenticated
    // process proof after the live writer has answered.
    internal static AuthorityDiscoveryResult Create(string operationId, ContractRegistry registry,
        AuthorityStatusResult status, HostAuthorityDescriptor? authority, ProcessEvidence? server, string? recordDigest)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(status);
        if (!Guid.TryParseExact(operationId, "D", out var id) || id == Guid.Empty || id.ToString("D") != operationId)
            throw new ArgumentException("A canonical nonempty lowercase UUID operation ID is required.", nameof(operationId));
        if (!status.AuthorityReady)
            return new(1, operationId, status.State, status.Error, status.Blockers, null, null, null,
                status.ProvisionedReceipt?.PayloadDigest, status.ProvisionedReceipt?.ServiceConfigurationDigest,
                status.ProvisionedReceipt?.PublishedAt, false, false);
        try
        {
            if (status.State != "provisioned" || status.CurrentHealth != "running-identity-verified" ||
                status.ProvisionedReceipt is not { } receipt || status.Provisioning is not { } provisioning ||
                authority is null || server is null || !IsDigest(recordDigest))
                throw new ContractError("HostAuthorityUnavailable");
            AuthorityJson.Validate(registry, "HostAuthorityDescriptor", authority);
            HostAuthority.ValidateProcess(server, registry);
            if (authority.AuthorityId != provisioning.AuthorityId ||
                authority.AuthorityEpoch != provisioning.AuthorityEpoch ||
                authority.CoordinatorProcessIdentity != server.Identity ||
                authority.BootIdentity != server.BootIdentity ||
                server.UserSid != AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName) ||
                authority.ProtocolVersion != 1 ||
                receipt.OperationId != operationId ||
                receipt.PayloadDigest != status.ProvisionedReceipt.PayloadDigest ||
                receipt.ServiceConfigurationDigest != status.ProvisionedReceipt.ServiceConfigurationDigest)
                throw new ContractError("OwnerIdentityMismatch");
            return new(1, operationId, "provisioned", null, ImmutableArray<PlanBlocker>.Empty, authority, server,
                recordDigest, receipt.PayloadDigest, receipt.ServiceConfigurationDigest, receipt.PublishedAt, true, false);
        }
        catch (ContractError error)
        {
            return new(1, operationId, "unavailable", error.Code,
                [new(error.Code, "service-discovery", "已验证的服务状态无法投影为可连接的服务发现信息。")],
                null, null, null, null, null, null, false, false);
        }
    }

    private static bool IsDigest(string? value) => value is { Length: 64 } && value.All(character =>
        character is >= '0' and <= '9' or >= 'a' and <= 'f');
}
