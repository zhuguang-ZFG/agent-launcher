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
    internal static async Task<JsonElement> AttachAsync(string ownerPath, string sessionId, bool create,
        string? projectId, string? targetId, ContractRegistry registry, TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registry);
        if (!Path.IsPathFullyQualified(ownerPath) || timeout <= TimeSpan.Zero || timeout > TimeSpan.FromSeconds(10))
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
        var request = new Dictionary<string, object> { ["sessionId"] = sessionId };
        if (create) request["create"] = true;
        if (projectId is not null) request["projectId"] = projectId;
        if (targetId is not null) request["targetId"] = targetId;
        var requestElement = JsonSerializer.SerializeToElement(request, AuthorityJson.Options);
        registry.Validate("SessionAttachRequest", requestElement);
        var owner = new RootOwnerBinding(descriptor.DataRoot.RootId, descriptor.RestoreGeneration, descriptor.OwnerId,
            descriptor.OwnerEpoch, descriptor.UserSid, descriptor.HostAuthorityId, descriptor.AuthorityEpoch,
            descriptor.HostClaimId, descriptor.LogonSessionId);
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
        static ContractError Uncertain(string? detail = null) =>
            new("SessionAttachUncertain", detail) { HostMayHaveMutated = true };
        try
        {
            NativeIdentity.Verify(trusted);
            await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false);
            if (NativeIdentity.PipePeer(pipe, serverSide: false) != trusted)
                throw new ContractError("OwnerIdentityMismatch");
            var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            var message = new UserSessionRequest(1, "session.attach", nonce, descriptor.HostAuthorityId,
                descriptor.AuthorityEpoch, owner, requestElement);
            var messageBytes = AuthorityJson.Bytes(message);
            writeStarted = true;
            await AuthorityPipeFrame.WriteAsync(pipe, messageBytes, deadline.Token).ConfigureAwait(false);
            var bytes = await AuthorityPipeFrame.ReadAsync(pipe, deadline.Token).ConfigureAwait(false);
            if (NativeIdentity.PipePeer(pipe, serverSide: false) != trusted)
                throw Uncertain();
            try { NativeIdentity.Verify(trusted); }
            catch (ContractError) { throw Uncertain(); }
            var response = AuthorityJson.Read<UserSessionResponse>(bytes);
            if (response.ProtocolVersion != 1 || response.Nonce != nonce)
                throw Uncertain();
            if (response.Error is { Length: > 0 } code)
            {
                // create=false cannot create, so even an error reply is a safe refusal.
                // create=true may have created the session before failing the reply/validation.
                if (!create)
                {
                    responseRefusal = true;
                    throw new ContractError(code);
                }
                throw Uncertain(code);
            }
            if (response.Result is not { } result) throw Uncertain();
            try { return registry.Validate("SessionAttachResult", result); }
            catch (ContractError) { throw Uncertain(); }
        }
        catch (ContractError error) when (writeStarted && !responseRefusal &&
            error.Code != "SessionAttachUncertain")
        {
            throw Uncertain(error.Code);
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or
            Win32Exception or UnauthorizedAccessException)
        {
            throw writeStarted ? Uncertain() : new ContractError("HostAuthorityUnavailable");
        }
        catch (Exception error) when (writeStarted && error is not (OutOfMemoryException or ContractError))
        {
            throw Uncertain(error.GetType().Name);
        }
    }
}
