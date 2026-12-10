using System.Collections.Immutable;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Host.Transport;

namespace AgentLauncher.Host.Authority;

// Ordinary-user discovery starts from the protected static manifest, not from
// the coordination record. The SCM-reported service PID must equal the query
// pipe server PID, and the reply must bind the manifest's authority, store,
// payload and service identity before any connectable evidence is returned.
internal static class AuthorityManifestDiscovery
{
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(2);

    internal static AuthorityDiscoveryResult? TryObserve(string operationId, ContractRegistry registry, string productVersion)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentException.ThrowIfNullOrWhiteSpace(productVersion);
        try
        {
            if (!ProvisioningManifestContract.TryReadFixedForClient(out var manifest)) return null;
            var service = CoordinatorServiceInspection.Observe();
            if (service.ProcessId is not > 0) return Unavailable(operationId, "HostAuthorityUnavailable");
            var status = AuthorityPipeClient.QueryProvisioningStatusFromManifestAsync(manifest!,
                service.ProcessId.Value, QueryTimeout).GetAwaiter().GetResult();
            var confirmed = CoordinatorServiceInspection.Observe();
            if (!SameService(service, confirmed)) return Unavailable(operationId, "HostAuthorityUnavailable");
            return Create(operationId, manifest!, service, status, registry);
        }
        catch (ContractError error)
        {
            return Unavailable(operationId, error.Code);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return Unavailable(operationId, "HostAuthorityUnavailable");
        }
    }

    internal static AuthorityDiscoveryResult Create(string operationId, ProvisioningManifest manifest,
        ServiceObservation service, ProvisioningQueryStatus status, ContractRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(registry);
        try
        {
            if (manifest.Body.OperationId != operationId || status.OperationId != operationId)
                throw new ContractError("OperationConflict");
            if (service.State != "running" || service.CurrentState != 4 || service.ProcessId is not > 0 ||
                service.ServiceSidType != CoordinatorServiceInstallation.RestrictedServiceSidType ||
                !MatchesImage(service.ImagePath, manifest.Body.InstallRoot))
                throw new ContractError("HostAuthorityUnavailable");
            if (!status.Ready || status.Phase != "provisioned" || status.Revision != 8 ||
                !IsDigest(status.RecordDigest) || status.Authority is not { } authority || status.Server is not { } server)
                throw new ContractError("HostAuthorityUnavailable");
            AuthorityJson.Validate(registry, "HostAuthorityDescriptor", authority);
            HostAuthority.ValidateProcess(server, registry);
            if (authority.AuthorityId != manifest.Body.AuthorityId ||
                authority.AuthorityEpoch != manifest.Body.AuthorityEpoch ||
                authority.MachineIdentity != manifest.Body.MachineName ||
                authority.CoordinationStoreIdentity != manifest.Body.CoordinationStoreIdentity ||
                authority.ProtocolVersion != manifest.Body.ProtocolVersion ||
                authority.Endpoint != manifest.Body.Endpoint ||
                authority.CoordinatorProcessIdentity != server.Identity ||
                authority.BootIdentity != server.BootIdentity ||
                server.UserSid != manifest.Body.ServiceSid ||
                server.Identity.Pid != service.ProcessId)
                throw new ContractError("OwnerIdentityMismatch");
            return new(1, operationId, "provisioned", null, ImmutableArray<PlanBlocker>.Empty, authority, server,
                status.RecordDigest, manifest.Body.PayloadDigest, manifest.Body.ServiceConfigurationDigest,
                manifest.Body.PublishedAt, true, false);
        }
        catch (ContractError error)
        {
            return Unavailable(operationId, error.Code);
        }
    }

    private static bool SameService(ServiceObservation left, ServiceObservation right) =>
        WireJson.Canonicalize(AuthorityJson.Bytes(left)).AsSpan().SequenceEqual(
            WireJson.Canonicalize(AuthorityJson.Bytes(right)));

    private static bool MatchesImage(string? imagePath, string installRoot)
    {
        if (imagePath is null) return false;
        var text = imagePath.Trim();
        string path;
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            if (end <= 1) return false;
            path = text[1..end];
        }
        else
        {
            var end = text.IndexOf(' ');
            path = end < 0 ? text : text[..end];
        }
        try
        {
            return Path.IsPathFullyQualified(path) &&
                string.Equals(Path.GetFullPath(path),
                    Path.GetFullPath(Path.Combine(installRoot, "AgentLauncher.Host.exe")), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool IsDigest(string? value) => value is { Length: 64 } && value.All(character =>
        character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static AuthorityDiscoveryResult Unavailable(string operationId, string code) =>
        new(1, operationId, "unavailable", code,
            [new(code, "manifest-discovery", "受保护清单、SCM 服务状态与认证查询管道未能共同绑定可连接的服务证据。")],
            null, null, null, null, null, null, false, false);
}
