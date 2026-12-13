using System.Collections.Immutable;
using AgentLauncher.Core;
using AgentLauncher.Host.Processes;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Host.Transport;
using AgentLauncher.Windows;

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

    internal Task<RootProcessClaim> RegisterRootProcessAsync(RootProcess process,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(process);
        if (process.Claim.RootOwnerProcess != NativeIdentity.Current())
            throw new ContractError("OwnerIdentityMismatch");
        return AuthorityPipeClient.RegisterRootProcessAsync(authority, server, process.Claim,
            process.LeafHandleValue, timeout, cancellationToken);
    }

    internal async Task<RootProcessClaim> ResumeRootProcessAsync(RootProcess process,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(process);
        var claim = process.Claim;
        var stage = await AuthorityPipeClient.BeginExternalProcessResumeAsync(authority, server, claim.Owner,
            claim.ClaimId, claim.OperationId, timeout, cancellationToken).ConfigureAwait(false);
        if (stage.ExternalStage == "resume-reported") return stage;
        if (stage.ExternalStage != "resume-intent") throw HostAuthority.Recovery();
        if (!process.ResumeAttempted) process.ResumeExternalAfterIntent(stage);
        if (!process.HasResumed) throw HostAuthority.Recovery();
        return await AuthorityPipeClient.CompleteExternalProcessResumeAsync(authority, server, claim.Owner,
            claim.ClaimId, claim.OperationId, timeout, cancellationToken).ConfigureAwait(false);
    }

    internal Task<RootProcessClaim> QueryRootProcessAsync(RootProcessClaim claim,
        CancellationToken cancellationToken = default) =>
        AuthorityPipeClient.QueryExternalProcessAsync(authority, server, claim.Owner, claim.ClaimId,
            claim.OperationId, timeout, cancellationToken);

    internal Task<RootProcessClaim> StopRootProcessAsync(RootProcess process,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(process);
        process.FenceExternalStop();
        var claim = process.Claim;
        return AuthorityPipeClient.StopExternalProcessAsync(authority, server, claim.Owner, claim.ClaimId,
            claim.OperationId, timeout, cancellationToken);
    }

    internal async Task<RootDrainIntent> BeginRootDrainAsync(RootOwner owner, RootProcessClaim workspace,
        string operationId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(workspace);
        if (workspace.Owner != owner.Binding || !workspace.WorkspaceWriter)
            throw new ContractError("OperationConflict");
        var intent = await AuthorityPipeClient.BeginExternalRootDrainAsync(authority, server, owner.Binding,
            workspace.ClaimId, operationId, timeout, cancellationToken).ConfigureAwait(false);
        _ = owner.BeginDrain(registry);
        return intent;
    }

    internal Task<RootDrainIntent> QueryRootDrainAsync(RootOwnerBinding owner, RootProcessClaim workspace,
        string operationId, CancellationToken cancellationToken = default) =>
        AuthorityPipeClient.QueryExternalRootDrainAsync(authority, server, owner, workspace.ClaimId,
            operationId, timeout, cancellationToken);

    internal RootProcess PrepareWorkspaceProcess(RootOwner owner, string operationId, CommandSpec command,
        IReadOnlyList<Job> jobs, string nodeDigest, ChildStdio stdio)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(jobs);
        ArgumentNullException.ThrowIfNull(stdio);
        AuthorityJson.Validate(registry, "Uuid", operationId);
        owner.VerifyPublished();
        var current = NativeIdentity.Current();
        NativeIdentity.Verify(current);
        NativeIdentity.Verify(server);
        if (owner.Binding.HostAuthorityId != authority.AuthorityId ||
            owner.Binding.AuthorityEpoch != authority.AuthorityEpoch)
            throw new ContractError("OwnerEpochStale");
        var expectedLogonSessionId = owner.Binding.OwnerLogonSessionId ?? server.LogonSessionId;
        if (owner.Binding.UserSid != current.UserSid || current.LogonSessionId != expectedLogonSessionId ||
            authority.BootIdentity != current.BootIdentity)
            throw new ContractError("OwnerIdentityMismatch");
        AuthorityJson.Validate(registry, "RootOwnerBinding", owner.Binding);
        return RootProcess.PrepareExternal(owner.Binding, current, server, operationId, command,
            owner.RootPath, jobs, nodeDigest, stdio, ImmutableArray<string>.Empty, workspaceWriter: true);
    }

    internal async Task<RootProcessClaim> ConfirmWorkspaceStartupAsync(RootProcessClaim claim,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(claim);
        var returned = await AuthorityPipeClient.ConfirmExternalWorkspaceStartupAsync(authority, server,
            claim.Owner, claim.ClaimId, claim.OperationId, timeout, cancellationToken).ConfigureAwait(false);
        if (returned.Owner != claim.Owner || returned.ClaimId != claim.ClaimId ||
            returned.OperationId != claim.OperationId || returned.Process != claim.Process ||
            returned.RootOwnerProcess != NativeIdentity.Current() ||
            returned.WorkspaceWriter != claim.WorkspaceWriter || returned.Terminal != claim.Terminal ||
            returned.State != "registered" || returned.ExternalStage != "resume-reported" ||
            !returned.ExecutionResourceClaimIds.SequenceEqual(claim.ExecutionResourceClaimIds))
            throw new ContractError("OwnerIdentityMismatch");
        return returned;
    }
}
