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
        try
        {
            NativeIdentity.Verify(trusted);
            await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false);
            if (NativeIdentity.PipePeer(pipe, serverSide: false) != trusted)
                throw new ContractError("OwnerIdentityMismatch");
            var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            var message = new UserSessionRequest(1, "session.attach", nonce, descriptor.HostAuthorityId,
                descriptor.AuthorityEpoch, owner, requestElement);
            await AuthorityPipeFrame.WriteAsync(pipe, AuthorityJson.Bytes(message), deadline.Token).ConfigureAwait(false);
            var bytes = await AuthorityPipeFrame.ReadAsync(pipe, deadline.Token).ConfigureAwait(false);
            if (NativeIdentity.PipePeer(pipe, serverSide: false) != trusted)
                throw new ContractError("OwnerIdentityMismatch");
            NativeIdentity.Verify(trusted);
            var response = AuthorityJson.Read<UserSessionResponse>(bytes);
            if (response.ProtocolVersion != 1 || response.Nonce != nonce)
                throw new ContractError("OwnerIdentityMismatch");
            if (response.Error is { Length: > 0 } code) throw new ContractError(code);
            if (response.Result is not { } result) throw new ContractError("InvalidContract");
            return registry.Validate("SessionAttachResult", result);
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or
            Win32Exception or UnauthorizedAccessException)
        {
            throw new ContractError("HostAuthorityUnavailable");
        }
    }
}
