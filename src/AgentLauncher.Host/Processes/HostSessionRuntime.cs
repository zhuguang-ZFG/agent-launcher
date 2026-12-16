using System.Security.Cryptography;
using System.Text.Json;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Credentials;
using AgentLauncher.Host.Executors;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Host.Transport;
using AgentLauncher.Windows;

namespace AgentLauncher.Host.Processes;

/// <summary>
/// Owns the production session-host lifetime: one verified authority, one claimed root,
/// one bound workspace writer and its authenticated session pipe. The public `start`
/// command still refuses execution until the fixed coordination service is ready; when
/// that gate opens, this type is the component that holds the workspace instead of
/// returning after a test-only bind.
/// </summary>
internal sealed record HostCredentialBinding(string CredentialId, string ProviderId, int BindingRevision);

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

    /// <summary>
    /// Resolves exactly the credential pinned at startup for this root. The
    /// deployment reference is a dashed UUID while store IDs are undashed hex;
    /// the pinned comparison happens on the dashed form before normalization.
    /// Secret ownership transfers to the caller, which zeroes it after use.
    /// </summary>
    internal static RootCredentialResolution ResolvePinnedCredential(HostCredentialService credentials,
        HostCredentialBinding binding, string credentialId, string providerId, int bindingRevision, RootOwnerBinding owner)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(owner);
        if (credentialId != binding.CredentialId || providerId != binding.ProviderId ||
            bindingRevision != binding.BindingRevision)
            throw new ContractError("OwnerIdentityMismatch", "Credential is not the binding pinned for this root.");
        var normalizedId = credentialId.Replace("-", "", StringComparison.Ordinal);
        HostResolvedCredential resolved;
        try { resolved = credentials.Resolve(normalizedId); }
        catch (HostCredentialException error)
        {
            // Internal store codes are not on the wire: OperationErrorCode only
            // carries the public credential outcomes.
            var publicCode = error.Code is HostCredentialErrorCode.CredentialRevisionConflict or HostCredentialErrorCode.CredentialInvalid
                ? "CredentialRebindRequired" : "CredentialExpired";
            throw new ContractError(publicCode, error.Message);
        }
        try
        {
            if (resolved.Ref.Id != normalizedId || resolved.Ref.Provider != providerId ||
                resolved.Ref.BindingRevision != bindingRevision ||
                resolved.Ref.PrincipalIdentity != owner.UserSid || Array.IndexOf(resolved.Ref.Scope, "chat") < 0)
                throw new ContractError("OwnerIdentityMismatch", "Credential binding does not match this root.");
            return new RootCredentialResolution(resolved.SecretVersion, resolved.Secret);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(resolved.Secret);
            throw;
        }
    }

    internal static Func<string, string, int, RootOwnerBinding, RootCredentialResolution> CreateCredentialResolveDelegate(
        HostCredentialService credentials, HostCredentialBinding binding)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(binding);
        return (credentialId, providerId, bindingRevision, owner) =>
            ResolvePinnedCredential(credentials, binding, credentialId, providerId, bindingRevision, owner);
    }

    internal RootProcessClaim Claim => workspace.Claim;
    internal OwnerDescriptor Owner => owner.Descriptor;

    internal static Task<ExecutorDispatchResult> DispatchExecutorAsync(ExecutorDispatchRequest request,
        HostAuthority authority, RootOwnerBinding owner, ContractRegistry registry, string contentDirectory,
        string dataRoot, HostCredentialService credentials, Func<object, Task<JsonElement>> exchange,
        ExecutorOutputTransfer? executorOutputs = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var binding = request.Binding.AuthorityBinding;
        if (binding.RootId != owner.RootId || binding.RestoreGeneration != owner.RestoreGeneration)
            throw new ContractError("OperationConflict", "Executor dispatch belongs to another workspace.");
        var profile = SealedProfileStore.LoadVerifiedProfile(contentDirectory, request.Binding.ExecutorProfileRef, registry);
        var installation = ExecutorInstallationStore.Load(dataRoot, profile.Kind);
        var dispatch = new ExecutorDispatchService(registry, contentDirectory, installation, credentials,
            exchange, authority.CurrentDescriptor,
            claimId => authority.ExecutorClaimFencingToken(owner, request.Binding.ParentOperationId, claimId), executorOutputs);
        return dispatch.DispatchAsync(request);
    }

    internal static async Task<HostSessionRuntime> StartNewRootAsync(string coordinationDirectory, string rootDirectory,
        string operationId, string node, string nodeDigest, string runtimePath, string manifestDigest,
        ContractRegistry registry, string productVersion, bool? create = null, string? credentialDirectory = null,
        HostCredentialBinding? credentialBinding = null,
        Func<RootOwnerBinding, ExecutorOutputTransfer>? bindExecutorOutputs = null)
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
            // The Host binds a trusted receiver to its own root before the workspace starts.
            // An unconfigured Host supports status only, regardless of references on a request.
            var executorOutputs = bindExecutorOutputs is null ? null : bindExecutorOutputs(owner.Binding)
                ?? throw new ContractError("HostAuthorityUnavailable", "Executor output authority unavailable.");
            stage = "bind-workspace";
            var initialize = create ?? !File.Exists(Path.Combine(owner.RootPath, "workspace.sqlite"));
            var workspace = await WorkspaceBootstrap.BindAsync(authority, owner.Binding, operationId, node, nodeDigest,
                runtimePath, manifestDigest, [], initialize).ConfigureAwait(false);
            stage = "attach-root-control";
            var credentials = new HostCredentialService(credentialDirectory ?? HostCredentialService.DefaultDirectory);
            Func<string, string, int, RootOwnerBinding, RootCredentialResolution>? credentialResolve =
                credentialBinding is null ? null : CreateCredentialResolveDelegate(credentials, credentialBinding);
            var dataRoot = ApplicationDataDirectory.Resolve(
                Environment.GetEnvironmentVariable(ApplicationDataDirectory.EnvironmentName));
            var contentDirectory = Path.Combine(owner.RootPath, "content");
            await workspace.AttachRootControlAsync(authority, credentialResolve: credentialResolve,
                executorDispatch: request => DispatchExecutorAsync(request, authority, owner.Binding, registry,
                    contentDirectory, dataRoot, credentials, workspace.ExchangeControlAsync, executorOutputs)).ConfigureAwait(false);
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
