using System.Security.Cryptography;
using System.Text.Json;
using AgentLauncher.Core;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Host.Terminals;
using AgentLauncher.Host.Transport;
using AgentLauncher.Windows;

namespace AgentLauncher.Host.Processes;

/// <summary>Owns the private launch channel. This is not a public discovery or ready endpoint.</summary>
internal sealed class WorkspaceBootstrap : IDisposable
{
    private readonly WorkspaceBootstrapChannel channel;
    private readonly WorkspaceRuntimeLease runtime;
    private AuthorityPipeServer? terminalPipe;
    private byte[]? launchKey;
    private AuthorityPipeServer? rootPipe;
    private AuthorityPipeServer? sessionPipe;
    private byte[]? rootLaunchKey;
    private readonly SemaphoreSlim commands = new(1);
    private sealed record Startup(int ProtocolVersion, RootOwnerBinding Owner, string ClaimId, string Nonce,
        int ExpectedPid, string RootPath, bool Create);
    private sealed record Acknowledgement(int ProtocolVersion, string Nonce, RootOwnerBinding Owner, string ClaimId, int Pid);
    private sealed record StopRootAndExitRequest(string RootId, string RestoreGeneration);

    private WorkspaceBootstrap(RootProcessClaim claim, WorkspaceBootstrapChannel channel, WorkspaceRuntimeLease runtime)
    {
        Claim = claim;
        this.channel = channel;
        this.runtime = runtime;
    }

    internal RootProcessClaim Claim { get; }

    internal static async Task<WorkspaceBootstrap> BindAsync(HostAuthority authority, RootOwnerBinding owner, string operationId,
        string node, string nodeDigest, string runtimePath, string runtimeManifestDigest, IReadOnlyList<Job> jobs, bool create,
        Action? afterAcknowledged = null)
    {
        var rootPath = authority.RootPath(owner);
        var runtime = WorkspaceRuntimeLease.Open(runtimePath, runtimeManifestDigest);
        WorkspaceBootstrapChannel? channel = null;
        RootProcessClaim? claim = null;
        try
        {
            channel = new WorkspaceBootstrapChannel();
            claim = authority.PrepareRootProcess(owner, operationId, new CommandSpec(node, [runtime.EntryPath], "exe"),
                rootPath, jobs, nodeDigest, channel.ChildHandles, workspaceWriter: true);
            channel.ReleaseChildHandles();
            var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            authority.ResumeRootProcess(owner, claim.ClaimId);
            var deadline = TimeSpan.FromSeconds(3);
            await ExchangeAsync(channel, claim, nonce).WaitAsync(deadline).ConfigureAwait(false);
            afterAcknowledged?.Invoke();
            authority.ConfirmWorkspaceStartup(claim);
            authority.EnsureReadOnlyQueryServer();
            return new(claim, channel, runtime);
        }
        catch (Exception error)
        {
            try { if (claim is not null) authority.StopRootProcess(owner, claim.ClaimId); }
            catch (Exception stop) when (stop is not OutOfMemoryException)
            { throw new AggregateException("Workspace startup failed and its owned process could not be durably settled.", error, stop); }
            finally
            {
                try { channel?.Dispose(); }
                finally { runtime.Dispose(); }
            }
            if (error is IOException or TimeoutException) throw new ContractError("HostAuthorityUnavailable");
            throw;
        }

        async Task ExchangeAsync(WorkspaceBootstrapChannel channel, RootProcessClaim expected, string nonce)
        {
            await AuthorityPipeFrame.WriteAsync(channel.ToChild, AuthorityJson.Bytes(new Startup(1, owner,
                expected.ClaimId, nonce, expected.Process.Identity.Pid, rootPath, create)), CancellationToken.None).ConfigureAwait(false);
            var data = await AuthorityPipeFrame.ReadAsync(channel.FromChild, CancellationToken.None).ConfigureAwait(false);
            var ack = AuthorityJson.Read<Acknowledgement>(data);
            if (ack != new Acknowledgement(1, nonce, owner, expected.ClaimId, expected.Process.Identity.Pid))
                throw new ContractError("OwnerIdentityMismatch");
        }
    }

    internal async Task AttachTerminalAsync(HostAuthority authority, ConPtySession session, string scopeId, string actor,
        long grantVersion, long approvedEpoch, string definitionDigest, string configurationDigest,
        Func<PendingTerminalWrite, CancellationToken, Task>? dropWriteReply = null)
    {
        if (terminalPipe is not null) throw new ContractError("OperationConflict");
        var state = authority.ConfirmTerminalAttachment(Claim, session);
        var writer = state.WriterLease ?? throw new ContractError("WriterLeaseStale");
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            terminalPipe = new AuthorityPipeServer(authority, [Claim.Process], new(Claim.Process, writer.ClientId, session, key), dropWriteReply);
            launchKey = key;
            var reply = await ExchangeControlAsync(new { endpoint = terminalPipe.Endpoint, launchKey = Convert.ToHexStringLower(key),
                state.Target, writer, state.LastInputSequence, state.ResizeRevision, state.InputFrozen, scopeId, actor,
                grantVersion, approvedEpoch, definitionDigest, configurationDigest }).ConfigureAwait(false);
            if (reply.ValueKind != JsonValueKind.Null) throw new ContractError("InvalidContract");
            authority.ConfirmTerminalAttachment(Claim, session);
        }
        catch
        {
            Dispose();
            CryptographicOperations.ZeroMemory(key);
            throw;
        }
    }

    internal async Task<JsonElement> ExchangeControlAsync<T>(T request)
    {
        await commands.WaitAsync().ConfigureAwait(false);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await AuthorityPipeFrame.WriteAsync(channel.ToChild, JsonSerializer.SerializeToUtf8Bytes(request, AuthorityJson.Options),
                deadline.Token, WireJson.MaxFrameBytes).WaitAsync(deadline.Token).ConfigureAwait(false);
            var bytes = await AuthorityPipeFrame.ReadAsync(channel.FromChild, deadline.Token, WireJson.MaxFrameBytes).WaitAsync(deadline.Token).ConfigureAwait(false);
            var reply = WireJson.Parse(bytes);
            if (reply.ValueKind != JsonValueKind.Object || reply.EnumerateObject().Count() != 1) throw new ContractError("InvalidContract");
            if (reply.TryGetProperty("result", out var result)) return result;
            if (reply.TryGetProperty("error", out var error) && error.GetString() is { Length: > 0 } code) throw new ContractError(code);
            throw new ContractError("InvalidContract");
        }
        catch (Exception error) when (error is IOException or OperationCanceledException)
        {
            Dispose();
            throw new ContractError("HostAuthorityUnavailable");
        }
        finally { commands.Release(); }
    }

    internal async Task AttachRootControlAsync(HostAuthority authority, Func<string, CancellationToken, Task>? dropReply = null)
    {
        if (rootPipe is not null) throw new ContractError("OperationConflict");
        authority.ConfirmRootControlAttachment(Claim);
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            rootPipe = new AuthorityPipeServer(authority, [Claim.Process], root: new(Claim, key), dropRootReply: dropReply);
            rootLaunchKey = key;
            var result = await ExchangeControlAsync(new { name = "root.attach", endpoint = rootPipe.Endpoint,
                launchKey = Convert.ToHexStringLower(key), workspaceClaimId = Claim.ClaimId }).ConfigureAwait(false);
            if (result.ValueKind != JsonValueKind.Null) throw new ContractError("InvalidContract");
            authority.ConfirmRootControlAttachment(Claim);
        }
        catch
        {
            Dispose();
            CryptographicOperations.ZeroMemory(key);
            throw;
        }
    }

    internal void AttachSession(HostAuthority authority)
    {
        if (sessionPipe is not null) throw new ContractError("OperationConflict");
        sessionPipe = new AuthorityPipeServer(authority, [], userSession: new(Claim,
            request => ExchangeControlAsync(new { name = "session.attach", request })));
    }

    /// <summary>
    /// Sends the single public root.stop command over the authenticated bootstrap channel. The
    /// owner tuple comes from the bound claim, never the caller, so a foreign root cannot be
    /// requested. A lost reply after writer readiness is expected once the Host stops this
    /// writer; callers must reconcile that case against the Host's durable writer-stop receipt.
    /// </summary>
    internal async Task<RootStopOutcome> StopRootAndExitAsync(HostAuthority authority, string operationId)
    {
        authority.ValidateOperationId(operationId);
        if (rootPipe is null) throw new ContractError("HostAuthorityUnavailable");
        var owner = Claim.Owner;
        var result = await ExchangeControlAsync(new
        {
            name = "root.stop",
            operationId,
            request = new StopRootAndExitRequest(owner.RootId, owner.RestoreGeneration),
        }).ConfigureAwait(false);
        return AuthorityJson.Read<RootStopOutcome>(result);
    }

    public void Dispose()
    {
        try
        {
            try
            {
                try { Interlocked.Exchange(ref terminalPipe, null)?.Dispose(); }
                finally { Interlocked.Exchange(ref rootPipe, null)?.Dispose(); }
            }
            finally { Interlocked.Exchange(ref sessionPipe, null)?.Dispose(); }
        }
        finally
        {
            if (Interlocked.Exchange(ref launchKey, null) is { } key) CryptographicOperations.ZeroMemory(key);
            if (Interlocked.Exchange(ref rootLaunchKey, null) is { } rootKey) CryptographicOperations.ZeroMemory(rootKey);
            try { channel.Dispose(); }
            finally { runtime.Dispose(); }
        }
    }
}
