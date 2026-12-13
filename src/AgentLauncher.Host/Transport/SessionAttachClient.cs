using System.ComponentModel;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Transport;

// Native client used by the CLI: it verifies the actual pipe server process from the
// owner descriptor before and after the exchange. A nonce echo alone cannot prove that
// a same-name endpoint belongs to the recorded Host.
internal static class SessionAttachClient
{
    internal static Task<JsonElement> AttachAsync(string ownerPath, string sessionId, bool create,
        string? projectId, string? targetId, ContractRegistry registry, TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registry);
        var request = new Dictionary<string, object> { ["sessionId"] = sessionId };
        if (create) request["create"] = true;
        if (projectId is not null) request["projectId"] = projectId;
        if (targetId is not null) request["targetId"] = targetId;
        var requestElement = JsonSerializer.SerializeToElement(request, AuthorityJson.Options);
        registry.Validate("SessionAttachRequest", requestElement);
        return ExchangeAsync(ownerPath, "session.attach", requestElement, "SessionAttachResult",
            create: create, uncertainAfterSend: true, registry, timeout, cancellationToken);
    }

    // Minimal existence/phase probe: no paging artifact writes, so repeated probes are
    // idempotent and a lost reply cannot be reconciled as a mutation.
    internal static Task<JsonElement> StateAsync(string ownerPath, string sessionId,
        ContractRegistry registry, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registry);
        var request = JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["sessionId"] = sessionId },
            AuthorityJson.Options);
        registry.Validate("SessionStateRequest", request);
        return ExchangeAsync(ownerPath, "session.state", request, "SessionState",
            create: false, uncertainAfterSend: false, registry, timeout, cancellationToken);
    }

    // A status query never creates a session or changes its phase. Post-send IO therefore
    // cannot be a lost mutation and must not be reported as SessionAttachUncertain.
    internal static Task<JsonElement> SnapshotAsync(string ownerPath, string sessionId, int? pageSize,
        ContractRegistry registry, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registry);
        var request = new Dictionary<string, object> { ["sessionId"] = sessionId };
        if (pageSize is not null) request["pageSize"] = pageSize;
        var requestElement = JsonSerializer.SerializeToElement(request, AuthorityJson.Options);
        registry.Validate("SessionSnapshotRequest", requestElement);
        return ExchangeAsync(ownerPath, "session.snapshot", requestElement, "SessionSnapshot",
            create: false, uncertainAfterSend: false, registry, timeout, cancellationToken);
    }

    // Read-only enumeration: never creates a session, so a lost reply cannot be
    // reconciled as a mutation (uncertainAfterSend: false, like StateAsync).
    internal static Task<JsonElement> ListAsync(string ownerPath,
        ContractRegistry registry, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registry);
        var request = JsonSerializer.SerializeToElement(new Dictionary<string, object>(), AuthorityJson.Options);
        registry.Validate("SessionListRequest", request);
        return ExchangeAsync(ownerPath, "session.list", request, "SessionListResult",
            create: false, uncertainAfterSend: false, registry, timeout, cancellationToken);
    }

    // Prompt submission may mutate (accepted events persist before the model
    // call), so a lost reply after send is SessionAttachUncertain, never a
    // silent retry; the caller reconciles via session state for the operation.
    internal static Task<JsonElement> PromptAsync(string ownerPath, string sessionId, string operationId,
        string prompt, string draftId, long draftRevision, string submittedContentDigest,
        ContractRegistry registry, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registry);
        var request = new Dictionary<string, object>
        {
            ["sessionId"] = sessionId,
            ["operationId"] = operationId,
            ["prompt"] = prompt,
            ["submission"] = new Dictionary<string, object>
            {
                ["sessionId"] = sessionId,
                ["draftId"] = draftId,
                ["draftRevision"] = draftRevision,
                ["submittedContentDigest"] = submittedContentDigest,
                ["operationId"] = operationId,
            },
        };
        var requestElement = JsonSerializer.SerializeToElement(request, AuthorityJson.Options);
        if (JsonSerializer.SerializeToUtf8Bytes(requestElement, AuthorityJson.Options).Length > AuthorityJson.MaxBytes)
            throw new ContractError("InvalidInput", "prompt request exceeds the session pipe frame bound");
        registry.Validate("SessionPromptRequest", requestElement);
        return ExchangeAsync(ownerPath, "session.prompt", requestElement, "SessionPromptResult",
            create: false, uncertainAfterSend: true, registry, timeout, cancellationToken);
    }

    private static async Task<JsonElement> ExchangeAsync(string ownerPath, string name, JsonElement requestElement,
        string resultContract, bool create, bool uncertainAfterSend, ContractRegistry registry, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (!Path.IsPathFullyQualified(ownerPath) || timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(10))
            throw new ContractError("InvalidInput");
        byte[] ownerBytes;
        try { ownerBytes = File.ReadAllBytes(ownerPath); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new ContractError("HostAuthorityUnavailable");
        }
        var ownerElement = AuthorityJson.Read<JsonElement>(ownerBytes);
        registry.Validate("OwnerDescriptor", ownerElement);
        var descriptor = AuthorityJson.Read<OwnerDescriptor>(ownerElement);
        if (descriptor.ProtocolVersion != 1) throw new ContractError("HostAuthorityUnavailable");
        if (descriptor.State == "recovery-required") throw new ContractError("HostAuthorityUnavailable");
        if (descriptor.State == "draining") throw new ContractError("OperationConflict");
        var trusted = NativeIdentity.Inspect(descriptor.ProcessIdentity.Pid);
        if (trusted.Identity != descriptor.ProcessIdentity ||
            !StringComparer.OrdinalIgnoreCase.Equals(trusted.UserSid, descriptor.UserSid) ||
            trusted.LogonSessionId != descriptor.LogonSessionId ||
            trusted.BootIdentity != descriptor.BootIdentity)
            throw new ContractError("OwnerIdentityMismatch");
        var owner = new RootOwnerBinding(descriptor.DataRoot.RootId, descriptor.RestoreGeneration, descriptor.OwnerId,
            descriptor.OwnerEpoch, descriptor.UserSid, descriptor.HostAuthorityId, descriptor.AuthorityEpoch,
            descriptor.HostClaimId, descriptor.LogonSessionId, ProductVersion: descriptor.ProductVersion);
        AuthorityJson.Validate(registry, "RootOwnerBinding", owner);
        var endpoint = "ChipDeck-Session-" + descriptor.HostClaimId;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        using var pipe = new NamedPipeClientStream(".", endpoint, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        // Before the first request byte, an IO failure proves no Host mutation. After it,
        // the Host may already have created the session, so only an explicit refusal that
        // cannot create (create=false) is safe; everything else is ResultUnknown upstream.
        var writeStarted = false;
        var responseRefusal = false;
        ContractError Uncertain(string? detail = null) =>
            new("SessionAttachUncertain", detail) { HostMayHaveMutated = true };
        ContractError ReadOnlyFailure(string? detail = null) => new("HostAuthorityUnavailable", detail);
        ContractError Failure(string? detail = null) => uncertainAfterSend ? Uncertain(detail) : ReadOnlyFailure(detail);
        try
        {
            NativeIdentity.Verify(trusted);
            await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false);
            if (NativeIdentity.PipePeer(pipe, serverSide: false) != trusted)
                throw new ContractError("OwnerIdentityMismatch");
            var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            var message = new UserSessionRequest(1, name, nonce, descriptor.HostAuthorityId,
                descriptor.AuthorityEpoch, owner, requestElement);
            var messageBytes = AuthorityJson.Bytes(message);
            writeStarted = true;
            await AuthorityPipeFrame.WriteAsync(pipe, messageBytes, deadline.Token).ConfigureAwait(false);
            var bytes = await AuthorityPipeFrame.ReadAsync(pipe, deadline.Token).ConfigureAwait(false);
            if (NativeIdentity.PipePeer(pipe, serverSide: false) != trusted)
                throw Failure();
            try { NativeIdentity.Verify(trusted); }
            catch (ContractError) { throw Failure(); }
            var response = AuthorityJson.Read<UserSessionResponse>(bytes);
            if (response.ProtocolVersion != 1 || response.Nonce != nonce)
                throw Failure();
            if (response.Error is { Length: > 0 } code)
            {
                // A read-only query (create=false, uncertainAfterSend=false) cannot mutate,
                // so an error reply is a safe refusal. Session creation and prompt
                // submission may already have persisted events before the error reply,
                // so their failures are uncertain and must be reconciled by the caller.
                if (create || uncertainAfterSend)
                    throw Uncertain(code);
                responseRefusal = true;
                throw new ContractError(code);
            }
            if (response.Result is not { } result) throw Failure();
            try { return registry.Validate(resultContract, result); }
            catch (ContractError) { throw Failure(); }
        }
        catch (ContractError error) when (writeStarted && !responseRefusal &&
            error.Code != "SessionAttachUncertain")
        {
            throw uncertainAfterSend ? Uncertain(error.Code) : ReadOnlyFailure(error.Code);
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or
            Win32Exception or UnauthorizedAccessException)
        {
            if (!writeStarted) throw new ContractError("HostAuthorityUnavailable");
            throw uncertainAfterSend ? Uncertain() : ReadOnlyFailure();
        }
        catch (Exception error) when (writeStarted && error is not (OutOfMemoryException or ContractError))
        {
            throw uncertainAfterSend ? Uncertain(error.GetType().Name) : ReadOnlyFailure();
        }
    }
}
