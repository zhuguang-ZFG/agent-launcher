using AgentLauncher.Host.Protocol;
using AgentLauncher.Host.Transport;

namespace AgentLauncher.Host.Authority;

// User-context side of the service-owned authority. The client prepares the
// root under its own token, asks the authenticated service to persist the root
// binding and data-root reservation, and only then publishes the local owner
// files. It never writes the coordination record.
internal sealed class CoordinatorClient
{
    private readonly HostAuthorityDescriptor authority;
    private readonly ProcessEvidence server;
    private readonly ContractRegistry registry;
    private readonly string productVersion;
    private readonly TimeSpan timeout;

    internal CoordinatorClient(HostAuthorityDescriptor authority, ProcessEvidence server, ContractRegistry registry,
        string productVersion, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(authority);
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(registry);
        if (string.IsNullOrWhiteSpace(productVersion) || productVersion.Length > 128)
            throw new ContractError("InvalidInput");
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromSeconds(5))
            throw new ContractError("InvalidInput");
        this.authority = authority;
        this.server = server;
        this.registry = registry;
        this.productVersion = productVersion;
        this.timeout = timeout;
    }

    internal async Task<RootOwner> ClaimRootAsync(string rootDirectory, CancellationToken cancellationToken = default)
    {
        var root = DirectoryLease.Open(rootDirectory);
        RootOwner? prepared = null;
        try
        {
            prepared = RootOwner.Prepare(root, registry, authority, NativeIdentity.Current(), productVersion, () => { });
            root = null; // Prepare owns the directory on both success and failure.
            var request = new RootAdmissionRequest(prepared.Binding, prepared.RootPath, prepared.IdentityKey,
                prepared.LockIdentity, Guid.NewGuid().ToString("D"));
            var admissionEndpoint = authority with { Endpoint = AuthorityPipeServer.QueryEndpoint(authority.Endpoint) };
            var outcome = await AuthorityPipeClient.AdmitRootAsync(admissionEndpoint, server, request, timeout,
                crossUser: true, cancellationToken).ConfigureAwait(false);
            if (outcome.Owner != prepared.Binding)
                throw new ContractError("OwnerIdentityMismatch");
            // The service persisted the binding before the local owner files exist.
            prepared.Publish();
            var result = prepared;
            prepared = null;
            return result;
        }
        finally
        {
            root?.Dispose();
            prepared?.Dispose();
        }
    }
}
