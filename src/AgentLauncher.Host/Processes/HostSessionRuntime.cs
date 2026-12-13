using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Processes;

/// <summary>
/// Owns the production session-host lifetime: one verified authority, one claimed root,
/// one bound workspace writer and its authenticated session pipe. The public `start`
/// command still refuses execution until the fixed coordination service is ready; when
/// that gate opens, this type is the component that holds the workspace instead of
/// returning after a test-only bind.
/// </summary>
internal sealed class HostSessionRuntime : IDisposable
{
    private readonly HostAuthority authority;
    private readonly RootOwner owner;
    private readonly WorkspaceBootstrap workspace;
    private bool disposed;

    private HostSessionRuntime(HostAuthority authority, RootOwner owner, WorkspaceBootstrap workspace)
    {
        this.authority = authority;
        this.owner = owner;
        this.workspace = workspace;
    }

    internal RootProcessClaim Claim => workspace.Claim;
    internal OwnerDescriptor Owner => owner.Descriptor;

    internal static async Task<HostSessionRuntime> StartNewRootAsync(string coordinationDirectory, string rootDirectory,
        string operationId, string node, string nodeDigest, string runtimePath, string manifestDigest,
        ContractRegistry registry, string productVersion, bool? create = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentException.ThrowIfNullOrWhiteSpace(productVersion);
        HostAuthority? authority = null;
        RootOwner? owner = null;
        var stage = "open-authority";
        try
        {
            authority = HostAuthority.Open(coordinationDirectory, registry, productVersion);
            stage = "claim-root";
            owner = authority.ClaimRoot(rootDirectory);
            stage = "bind-workspace";
            var initialize = create ?? !File.Exists(Path.Combine(owner.RootPath, "workspace.sqlite"));
            var workspace = await WorkspaceBootstrap.BindAsync(authority, owner.Binding, operationId, node, nodeDigest,
                runtimePath, manifestDigest, [], initialize).ConfigureAwait(false);
            stage = "attach-root-control";
            await workspace.AttachRootControlAsync(authority).ConfigureAwait(false);
            stage = "attach-session";
            try
            {
                workspace.AttachSession(authority);
                return new HostSessionRuntime(authority, owner, workspace);
            }
            catch
            {
                workspace.Dispose();
                throw;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            owner?.Dispose();
            authority?.Dispose();
            if (error is ContractError contract)
                throw new ContractError(contract.Code, $"{stage}: {contract.Message}");
            throw;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        workspace.Dispose();
        owner.Dispose();
        authority.Dispose();
    }
}
