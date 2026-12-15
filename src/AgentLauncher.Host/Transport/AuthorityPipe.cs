using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Executors;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Host.Processes;
using AgentLauncher.Host.Terminals;

namespace AgentLauncher.Host.Transport;

internal sealed record AuthorityDescription(
    HostAuthorityDescriptor Descriptor, ProcessEvidence Process, bool ExecutionAvailable);
internal sealed record DescribeRequest(int ProtocolVersion, string Name, string Nonce, string AuthorityId, string AuthorityEpoch);
internal sealed record DescribeResponse(int ProtocolVersion, string Nonce, AuthorityDescription Description);
internal sealed record TerminalPipeBinding(ProcessEvidence Workspace, string ClientId, ConPtySession Session, byte[]? LaunchKey = null);
internal sealed record TerminalPipeRequest(int ProtocolVersion, string Name, string Nonce, string AuthorityId, string AuthorityEpoch,
    PendingTerminalWrite Reservation, JsonElement Payload);
internal sealed record TerminalPipeQuery(int ProtocolVersion, string Name, string Nonce, string AuthorityId, string AuthorityEpoch,
    PendingTerminalWrite Reservation);
internal sealed record TerminalPipeResponse(int ProtocolVersion, string Nonce, string OperationId, JsonElement? Result, string? Error);
internal sealed record RootPipeBinding(RootProcessClaim Workspace, byte[] LaunchKey);
internal sealed record RootPipeRequest(int ProtocolVersion, string Name, string Nonce, string AuthorityId, string AuthorityEpoch,
    RootOwnerBinding Owner, string WorkspaceClaimId, string OperationId);
internal sealed record RootPipeResponse(int ProtocolVersion, string Nonce, string OperationId, RootDrainIntent? Result, string? Error);
internal sealed record RootChildPipeResponse(int ProtocolVersion, string Nonce, string OperationId, RootChildStop? Result, string? Error);
internal sealed record RootWriterPipeResponse(int ProtocolVersion, string Nonce, string OperationId, RootWriterStop? Result, string? Error);
internal sealed record RootWriterReadyPipeResponse(int ProtocolVersion, string Nonce, string OperationId, RootWriterReady? Result, string? Error);
internal sealed record RootCredentialResolveRequest(int ProtocolVersion, string Name, string Nonce, string AuthorityId, string AuthorityEpoch,
    RootOwnerBinding Owner, string WorkspaceClaimId, string OperationId, string CredentialId, string ProviderId, int BindingRevision);
internal sealed record RootCredentialResolveResult(string CredentialId, string ProviderId, int BindingRevision, int SecretVersion, string Secret);
internal sealed record RootCredentialResolveResponse(int ProtocolVersion, string Nonce, string OperationId, RootCredentialResolveResult? Result, string? Error);
internal sealed record RootExecutorDispatchRequest(int ProtocolVersion, string Name, string Nonce, string AuthorityId, string AuthorityEpoch,
    RootOwnerBinding Owner, string WorkspaceClaimId, string OperationId, ExecutorDispatchRequest Request)
{
    internal void ValidateForWorkspace(RootOwnerBinding owner, string workspaceClaimId)
    {
        if (Name != "executor.dispatch" || Owner != owner || WorkspaceClaimId != workspaceClaimId ||
            Request?.Binding?.AuthorityBinding is not { } binding || string.IsNullOrWhiteSpace(OperationId) ||
            Request.Binding.ParentOperationId != OperationId || binding.RootId != owner.RootId ||
            binding.RestoreGeneration != owner.RestoreGeneration)
            throw new ContractError("OperationConflict");
    }
}
internal sealed record RootExecutorDispatchResponse(int ProtocolVersion, string Nonce, string OperationId, ExecutorDispatchResult? Result, string? Error);
internal sealed record RootCredentialResolution(int SecretVersion, byte[] Secret);
internal sealed record RootStatusQuery(int ProtocolVersion, string Name, string Nonce, string AuthorityId, string AuthorityEpoch,
    RootOwnerBinding Owner, string WorkspaceClaimId, string OperationId);
internal sealed record RootStatusResponse(int ProtocolVersion, string Nonce, string OperationId, RootDrainStatusResult? Result, string? Error);
internal sealed record ProvisioningQueryRequest(int ProtocolVersion, string Name, string Nonce, string AuthorityId,
    string AuthorityEpoch, string OperationId, string? RecordDigest);
internal sealed record ProvisioningQueryResponse(int ProtocolVersion, string Nonce, string OperationId, string? Phase,
    long Revision, string? RecordDigest, bool Ready, string? Error,
    HostAuthorityDescriptor? Authority = null, ProcessEvidence? Server = null);
internal sealed record ProvisioningQueryStatus(string OperationId, string Phase, long Revision, string RecordDigest, bool Ready,
    HostAuthorityDescriptor? Authority = null, ProcessEvidence? Server = null);
internal sealed record RootAdmitRequest(int ProtocolVersion, string Name, string Nonce, string AuthorityId, string AuthorityEpoch,
    RootOwnerBinding Owner, string RootPath, string PhysicalIdentity, string LockIdentity, string OperationId);
internal sealed record RootAdmitResponse(int ProtocolVersion, string Nonce, RootOwnerBinding? Owner, string? RecordDigest, string? Error);
internal sealed record RootProcessRegistrationRequest(int ProtocolVersion, string Name, string Nonce,
    string AuthorityId, string AuthorityEpoch, RootProcessClaim Claim, long JobHandle);
internal sealed record RootProcessCommandRequest(int ProtocolVersion, string Name, string Nonce,
    string AuthorityId, string AuthorityEpoch, RootOwnerBinding Owner, string ClaimId, string OperationId,
    string? WorkspaceClaimId = null);
internal sealed record RootProcessCommandOutcome(RootProcessClaim? Claim = null, RootDrainIntent? Drain = null);
internal sealed record RootProcessResponse(int ProtocolVersion, string Nonce, string ClaimId, string OperationId,
    RootProcessClaim? Claim, RootDrainIntent? Drain, string? Error);
internal sealed record UserSessionRequest(int ProtocolVersion, string Name, string Nonce, string AuthorityId,
    string AuthorityEpoch, RootOwnerBinding Owner, JsonElement Request);
internal sealed record UserSessionResponse(int ProtocolVersion, string Nonce, JsonElement? Result, string? Error);
internal sealed record UserSessionBinding(RootProcessClaim Workspace, Func<string, JsonElement, Task<JsonElement>> Command);

/// <summary>Authenticated discovery and input for explicitly bound, already owned terminals.</summary>
internal sealed class AuthorityPipeServer : IDisposable
{
    internal static readonly TimeSpan PromptTimeout = TimeSpan.FromMinutes(10);
    private readonly HostAuthority authority;
    private readonly ProcessEvidence[] allowedClients;
    private readonly bool allowSameUserReadOnly;
    private readonly Func<string, ProvisioningQueryStatus>? provisioningQuery;
    private readonly string? provisioningUserSid;
    private readonly Func<ProcessEvidence, RootAdmissionRequest, RootAdmissionOutcome>? rootAdmit;
    private readonly Func<ProcessEvidence, RootProcessRegistrationRequest, RootProcessClaim>? rootProcessRegister;
    private readonly Func<ProcessEvidence, RootProcessCommandRequest, RootProcessCommandOutcome>? rootProcessCommand;
    private readonly TerminalPipeBinding? terminal;
    private readonly RootPipeBinding? root;
    private readonly UserSessionBinding? userSession;
    private readonly Func<string, CancellationToken, Task>? dropRootReply;
    private readonly Func<string, string, int, RootOwnerBinding, RootCredentialResolution>? credentialResolve;
    private readonly Func<ExecutorDispatchRequest, Task<ExecutorDispatchResult>>? executorDispatch;
    private readonly NamedPipeServerStream pipe;
    private readonly CancellationTokenSource stop = new();
    private readonly Func<PendingTerminalWrite, CancellationToken, Task>? dropWriteReply;
    private readonly Task serving;

    internal string Endpoint { get; }

    internal static string QueryEndpoint(string descriptorEndpoint) => descriptorEndpoint + "-Query";

    internal AuthorityPipeServer(HostAuthority authority, IReadOnlyList<ProcessEvidence> allowedClients, TerminalPipeBinding? terminal = null,
        Func<PendingTerminalWrite, CancellationToken, Task>? dropWriteReply = null,
        RootPipeBinding? root = null, Func<string, CancellationToken, Task>? dropRootReply = null,
        bool allowSameUserReadOnly = false, Func<string, ProvisioningQueryStatus>? provisioningQuery = null,
        string? provisioningUserSid = null,
        Func<ProcessEvidence, RootAdmissionRequest, RootAdmissionOutcome>? rootAdmit = null,
        Func<ProcessEvidence, RootProcessRegistrationRequest, RootProcessClaim>? rootProcessRegister = null,
        Func<ProcessEvidence, RootProcessCommandRequest, RootProcessCommandOutcome>? rootProcessCommand = null,
        UserSessionBinding? userSession = null,
        Func<string, string, int, RootOwnerBinding, RootCredentialResolution>? credentialResolve = null,
        Func<ExecutorDispatchRequest, Task<ExecutorDispatchResult>>? executorDispatch = null)
    {
        this.authority = authority;
        if ((provisioningQuery is null) != (provisioningUserSid is null) ||
            provisioningQuery is not null && (allowSameUserReadOnly || terminal is not null || root is not null || allowedClients.Count != 0) ||
            rootAdmit is not null && (terminal is not null || root is not null || provisioningQuery is null && !allowSameUserReadOnly) ||
            userSession is not null && (allowSameUserReadOnly || terminal is not null || root is not null ||
                provisioningQuery is not null || rootAdmit is not null || rootProcessRegister is not null ||
                rootProcessCommand is not null || allowedClients.Count != 0) ||
            (rootProcessRegister is null) != (rootProcessCommand is null) ||
            rootProcessRegister is not null && (rootAdmit is null || provisioningQuery is null && !allowSameUserReadOnly) ||
            (credentialResolve is not null || executorDispatch is not null) && root is null)
            throw new ContractError("OwnerIdentityMismatch");
        this.provisioningQuery = provisioningQuery;
        this.provisioningUserSid = provisioningUserSid;
        this.rootAdmit = rootAdmit;
        this.rootProcessRegister = rootProcessRegister;
        this.rootProcessCommand = rootProcessCommand;
        this.credentialResolve = credentialResolve;
        this.executorDispatch = executorDispatch;
        this.userSession = userSession;
        this.allowedClients = provisioningQuery is null ? allowedClients.ToArray() : [];
        if (allowSameUserReadOnly && (terminal is not null || root is not null || userSession is not null))
            throw new ContractError("OwnerIdentityMismatch");
        this.allowSameUserReadOnly = allowSameUserReadOnly;
        if (provisioningQuery is null && userSession is null &&
            (this.allowedClients.Length == 0 || this.allowedClients.Any(client => client.UserSid != authority.Process.UserSid)))
            throw new ContractError("HostAuthorityUnavailable");
        if (terminal is not null && (!this.allowedClients.Contains(terminal.Workspace) || !terminal.Session.BelongsTo(authority)))
            throw new ContractError("OwnerIdentityMismatch");
        this.terminal = terminal;
        if (root is not null)
        {
            if (terminal is not null || root.LaunchKey is not { Length: 32 } || !this.allowedClients.Contains(root.Workspace.Process))
                throw new ContractError("OwnerIdentityMismatch");
            authority.ConfirmRootControlAttachment(root.Workspace);
        }
        this.root = root;
        this.dropRootReply = dropRootReply;
        this.dropWriteReply = dropWriteReply;
        if (provisioningQuery is null) authority.VerifyDiscovery();
        Endpoint = provisioningQuery is not null || allowSameUserReadOnly ? QueryEndpoint(authority.Descriptor.Endpoint) :
            userSession is not null ? "ChipDeck-Session-" + userSession.Workspace.Owner.RootClaimId :
            root is not null ? "ChipDeck-Root-" + Guid.NewGuid().ToString("N") :
            terminal?.LaunchKey is null ? authority.Descriptor.Endpoint : "ChipDeck-Terminal-" + Guid.NewGuid().ToString("N");
        if (provisioningQuery is not null)
        {
            var security = new PipeSecurity();
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(authority.Process.UserSid),
                PipeAccessRights.FullControl, AccessControlType.Allow));
            if (!StringComparer.OrdinalIgnoreCase.Equals(provisioningUserSid, authority.Process.UserSid))
                security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(provisioningUserSid!),
                    PipeAccessRights.ReadWrite, AccessControlType.Allow));
            pipe = NamedPipeServerStreamAcl.Create(Endpoint, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 4096, 4096, security,
                HandleInheritability.None, PipeAccessRights.ChangePermissions);
        }
        else
        {
            pipe = new NamedPipeServerStream(Endpoint, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance, 4096, 4096);
        }
        serving = ServeAsync();
    }

    private async Task ServeAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            var accepted = false;
            try
            {
                await pipe.WaitForConnectionAsync(stop.Token).ConfigureAwait(false);
                accepted = true;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                const int pipeDeadlineMs = 2_000;
                deadline.CancelAfter(pipeDeadlineMs);
                var peer = provisioningQuery is null || rootProcessRegister is not null
                    ? NativeIdentity.PipePeer(pipe, serverSide: true) : null;
                if (peer is not null)
                {
                    var userSessionPeer = userSession is not null;
                    if (userSessionPeer)
                    {
                        if (peer.UserSid != authority.Process.UserSid ||
                            userSession!.Workspace.Owner.OwnerLogonSessionId is { Length: > 0 } expectedLogon &&
                            peer.LogonSessionId != expectedLogon)
                            throw new ContractError("OwnerIdentityMismatch");
                    }
                    var readOnlyPeer = allowSameUserReadOnly && peer.UserSid == authority.Process.UserSid;
                    var provisionedPeer = provisioningUserSid is not null &&
                        StringComparer.OrdinalIgnoreCase.Equals(peer.UserSid, provisioningUserSid);
                    if (!allowedClients.Contains(peer) && !readOnlyPeer && !provisionedPeer && !userSessionPeer)
                        throw new ContractError("OwnerIdentityMismatch");
                }
                string? expectedNonce = null;
                var launchKey = peer is null ? null :
                    root?.Workspace.Process == peer ? root.LaunchKey :
                    terminal?.Workspace == peer ? terminal.LaunchKey : null;
                if (launchKey is { } key)
                {
                    var challenge = await AuthorityPipeFrame.ReadAsync(pipe, deadline.Token, 32).ConfigureAwait(false);
                    if (challenge.Length != 32 || NativeIdentity.PipePeer(pipe, serverSide: true) != peer)
                        throw new ContractError("OwnerIdentityMismatch");
                    await AuthorityPipeFrame.WriteAsync(pipe, HMACSHA256.HashData(key, challenge), deadline.Token).ConfigureAwait(false);
                    expectedNonce = Convert.ToHexStringLower(challenge);
                }
                var frame = await AuthorityPipeFrame.ReadAsync(pipe, deadline.Token,
                    terminal is { } terminalBinding && terminalBinding.Workspace == peer
                        ? WireJson.MaxFrameBytes : AuthorityJson.MaxBytes).ConfigureAwait(false);
                var payload = WireJson.Parse(frame);
                if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String)
                    throw new ContractError("InvalidContract");
                if (peer is not null && NativeIdentity.PipePeer(pipe, serverSide: true) != peer)
                    throw new ContractError("OwnerIdentityMismatch");
                if (expectedNonce is not null && (!payload.TryGetProperty("nonce", out var nonce) ||
                    nonce.ValueKind != JsonValueKind.String || nonce.GetString() != expectedNonce))
                    throw new ContractError("OwnerIdentityMismatch");
                byte[] response;
                (RootProcessClaim Workspace, string OperationId)? acknowledgedWriterReady = null;
                if (name.GetString() == "provisioning.queryStatus" && provisioningQuery is { } query &&
                    frame.Length <= AuthorityJson.MaxBytes)
                {
                    // The pipe DACL admits only the frozen provisioner SID. The
                    // service verifies its own retained lock, current record and
                    // process proof before answering; a faulted writer returns an
                    // error instead of a durable-record-only readiness claim.
                    var request = AuthorityJson.Read<ProvisioningQueryRequest>(payload);
                    ValidateEnvelope(request.ProtocolVersion, request.Nonce, request.AuthorityId, request.AuthorityEpoch);
                    try
                    {
                        var status = query(request.OperationId);
                        if (request.RecordDigest is { Length: > 0 } expected && status.RecordDigest != expected)
                            throw new ContractError("OperationConflict");
                        response = AuthorityJson.Bytes(new ProvisioningQueryResponse(1, request.Nonce, request.OperationId,
                            status.Phase, status.Revision, status.RecordDigest, status.Ready, null,
                            status.Authority, status.Server));
                    }
                    catch (ContractError error)
                    {
                        response = AuthorityJson.Bytes(new ProvisioningQueryResponse(1, request.Nonce, request.OperationId,
                            null, 0, null, false, error.Code));
                    }
                }
                else if (name.GetString() == "root.process.register" && rootProcessRegister is { } register &&
                    peer is not null && frame.Length <= AuthorityJson.MaxBytes)
                {
                    var registration = ReadAuthorizedRootProcessRegistration(payload, name.GetString()!, peer,
                        ValidateEnvelope, authority.AuthorizeExternalRootProcessRegistration);
                    if (registration.Error is { } authorizationError)
                    {
                        var identity = registration.Identity;
                        response = AuthorityJson.Bytes(new RootProcessResponse(1, identity.Nonce, identity.ClaimId,
                            identity.OperationId, null, null, authorizationError));
                    }
                    else
                    {
                        var request = registration.Request!;
                        try
                        {
                            var registrationPeer = NativeIdentity.PipePeer(pipe, serverSide: true);
                            if (registrationPeer != peer || provisioningUserSid is not null &&
                                !StringComparer.OrdinalIgnoreCase.Equals(registrationPeer.UserSid, provisioningUserSid))
                                throw new ContractError("OwnerIdentityMismatch");
                            var claim = register(registrationPeer, request);
                            response = AuthorityJson.Bytes(new RootProcessResponse(1, request.Nonce, claim.ClaimId,
                                claim.OperationId, claim, null, null));
                        }
                        catch (ContractError error)
                        {
                            response = AuthorityJson.Bytes(new RootProcessResponse(1, request.Nonce, request.Claim.ClaimId,
                                request.Claim.OperationId, null, null, error.Code));
                        }
                    }
                }
                else if (name.GetString() is { } commandName && commandName.StartsWith("root.process.", StringComparison.Ordinal) &&
                    commandName != "root.process.register" && rootProcessCommand is { } command && peer is not null &&
                    frame.Length <= AuthorityJson.MaxBytes)
                {
                    var request = AuthorityJson.Read<RootProcessCommandRequest>(payload);
                    ValidateEnvelope(request.ProtocolVersion, request.Nonce, request.AuthorityId, request.AuthorityEpoch);
                    if (request.Name != commandName) throw new ContractError("InvalidContract");
                    try
                    {
                        var commandPeer = NativeIdentity.PipePeer(pipe, serverSide: true);
                        if (commandPeer != peer || provisioningUserSid is not null &&
                            !StringComparer.OrdinalIgnoreCase.Equals(commandPeer.UserSid, provisioningUserSid))
                            throw new ContractError("OwnerIdentityMismatch");
                        var result = command(commandPeer, request);
                        if ((result.Claim is null) == (result.Drain is null)) throw new ContractError("InvalidContract");
                        response = AuthorityJson.Bytes(new RootProcessResponse(1, request.Nonce,
                            result.Claim?.ClaimId ?? request.ClaimId, request.OperationId, result.Claim, result.Drain, null));
                    }
                    catch (ContractError error)
                    {
                        response = AuthorityJson.Bytes(new RootProcessResponse(1, request.Nonce, request.ClaimId,
                            request.OperationId, null, null, error.Code));
                    }
                }
                else if (name.GetString() == "root.admit" && rootAdmit is { } admit && frame.Length <= AuthorityJson.MaxBytes)
                {
                    var request = AuthorityJson.Read<RootAdmitRequest>(payload);
                    ValidateEnvelope(request.ProtocolVersion, request.Nonce, request.AuthorityId, request.AuthorityEpoch);
                    try
                    {
                        // The DACL is not the authentication; the connected token is.
                        var admissionPeer = NativeIdentity.PipePeer(pipe, serverSide: true) ??
                            throw new ContractError("OwnerIdentityMismatch");
                        if (provisioningUserSid is not null &&
                            !StringComparer.OrdinalIgnoreCase.Equals(admissionPeer.UserSid, provisioningUserSid))
                            throw new ContractError("OwnerIdentityMismatch");
                        var admitted = admit(admissionPeer, new(request.Owner, request.RootPath, request.PhysicalIdentity,
                            request.LockIdentity, request.OperationId));
                        response = AuthorityJson.Bytes(new RootAdmitResponse(1, request.Nonce, admitted.Owner,
                            admitted.RecordDigest, null));
                    }
                    catch (ContractError error)
                    {
                        response = AuthorityJson.Bytes(new RootAdmitResponse(1, request.Nonce, null, null, error.Code));
                    }
                }
                else if (name.GetString() is "session.attach" or "session.state" or "session.list" or "session.prompt" or "session.snapshot" && userSession is { } session &&
                    frame.Length <= AuthorityJson.MaxBytes)
                {
                    var request = AuthorityJson.Read<UserSessionRequest>(payload);
                    ValidateEnvelope(request.ProtocolVersion, request.Nonce, request.AuthorityId, request.AuthorityEpoch);
                    if (request.Name != name.GetString()) throw new ContractError("InvalidContract");
                    var sessionPeer = NativeIdentity.PipePeer(pipe, serverSide: true);
                    if (sessionPeer != peer || sessionPeer.UserSid != authority.Process.UserSid ||
                        session.Workspace.Owner.OwnerLogonSessionId is { Length: > 0 } expectedLogon &&
                        sessionPeer.LogonSessionId != expectedLogon)
                        throw new ContractError("OwnerIdentityMismatch");
                    try
                    {
                        if (request.Owner != session.Workspace.Owner)
                            throw new ContractError("OperationConflict");
                        JsonElement result;
                        if (request.Name == "session.attach")
                        {
                            var attachRequest = authority.Registry.Validate("SessionAttachRequest", request.Request);
                            result = authority.Registry.Validate("SessionAttachResult",
                                await session.Command(request.Name, attachRequest).ConfigureAwait(false));
                        }
                        else if (request.Name == "session.state")
                        {
                            var stateRequest = authority.Registry.Validate("SessionStateRequest", request.Request);
                            result = authority.Registry.Validate("SessionState",
                                await session.Command(request.Name, stateRequest).ConfigureAwait(false));
                        }
                        else if (request.Name == "session.list")
                        {
                            var listRequest = authority.Registry.Validate("SessionListRequest", request.Request);
                            result = authority.Registry.Validate("SessionListResult",
                                await session.Command(request.Name, listRequest).ConfigureAwait(false));
                        }
                        else if (request.Name == "session.prompt")
                        {
                            var promptRequest = authority.Registry.Validate("SessionPromptRequest", request.Request);
                            // Use the client prompt budget only after peer, owner and payload validation.
                            deadline.Token.ThrowIfCancellationRequested();
                            deadline.CancelAfter(PromptTimeout);
                            result = authority.Registry.Validate("SessionPromptResult",
                                await session.Command(request.Name, promptRequest).WaitAsync(deadline.Token).ConfigureAwait(false));
                        }
                        else
                        {
                            var snapshotRequest = authority.Registry.Validate("SessionSnapshotRequest", request.Request);
                            result = authority.Registry.Validate("SessionSnapshot",
                                await session.Command(request.Name, snapshotRequest).ConfigureAwait(false));
                        }
                        response = AuthorityJson.Bytes(new UserSessionResponse(1, request.Nonce, result, null));
                    }
                    catch (ContractError error)
                    {
                        response = AuthorityJson.Bytes(new UserSessionResponse(1, request.Nonce, null, error.Code));
                    }
                }
                else if (name.GetString() == "describe" && provisioningQuery is null && !allowSameUserReadOnly &&
                    frame.Length <= AuthorityJson.MaxBytes)
                {
                    var request = AuthorityJson.Read<DescribeRequest>(payload);
                    ValidateEnvelope(request.ProtocolVersion, request.Nonce, request.AuthorityId, request.AuthorityEpoch);
                    authority.VerifyDiscovery();
                    response = AuthorityJson.Bytes(new DescribeResponse(1, request.Nonce,
                        new(authority.Descriptor, authority.Process, authority.ExecutionAvailable)));
                }
                else if (name.GetString() == "root.queryStatus" && allowSameUserReadOnly && frame.Length <= AuthorityJson.MaxBytes)
                {
                    var request = AuthorityJson.Read<RootStatusQuery>(payload);
                    ValidateEnvelope(request.ProtocolVersion, request.Nonce, request.AuthorityId, request.AuthorityEpoch);
                    try
                    {
                        var result = authority.QueryRootDrainStatus(request.Owner, request.WorkspaceClaimId, request.OperationId);
                        response = AuthorityJson.Bytes(new RootStatusResponse(1, request.Nonce, request.OperationId, result, null));
                    }
                    catch (ContractError error)
                    {
                        response = AuthorityJson.Bytes(new RootStatusResponse(1, request.Nonce, request.OperationId, null, error.Code));
                    }
                }
                else if (name.GetString() == "terminal.write" && terminal is { } bound && bound.Workspace == peer)
                {
                    var request = AuthorityJson.Read<TerminalPipeRequest>(payload);
                    ValidateEnvelope(request.ProtocolVersion, request.Nonce, request.AuthorityId, request.AuthorityEpoch);
                    var reply = DispatchTerminal(request.Nonce, request.Reservation.OperationId,
                        () => bound.Session.WriteCommitted(bound.ClientId, request.Reservation, request.Payload));
                    if (dropWriteReply is not null && reply.Error is null)
                    {
                        await dropWriteReply(request.Reservation, deadline.Token).ConfigureAwait(false);
                        continue;
                    }
                    response = AuthorityJson.Bytes(reply);
                }
                else if (name.GetString() == "terminal.queryWrite" && frame.Length <= AuthorityJson.MaxBytes &&
                    terminal is { } queryBinding && queryBinding.Workspace == peer)
                {
                    var request = AuthorityJson.Read<TerminalPipeQuery>(payload);
                    ValidateEnvelope(request.ProtocolVersion, request.Nonce, request.AuthorityId, request.AuthorityEpoch);
                    response = AuthorityJson.Bytes(DispatchTerminal(request.Nonce, request.Reservation.OperationId,
                        () => queryBinding.Session.QueryWrite(queryBinding.ClientId, request.Reservation)));
                }
                else if (name.GetString() == "credential.resolve" && root is { } credentialRoot &&
                    credentialRoot.Workspace.Process == peer && frame.Length <= AuthorityJson.MaxBytes)
                {
                    var request = AuthorityJson.Read<RootCredentialResolveRequest>(payload);
                    ValidateEnvelope(request.ProtocolVersion, request.Nonce, request.AuthorityId, request.AuthorityEpoch);
                    try
                    {
                        if (request.Name != "credential.resolve" || request.Owner != credentialRoot.Workspace.Owner ||
                            request.WorkspaceClaimId != credentialRoot.Workspace.ClaimId)
                            throw new ContractError("OperationConflict");
                        if (credentialResolve is null) throw new ContractError("HostAuthorityUnavailable");
                        var resolution = credentialResolve(request.CredentialId, request.ProviderId, request.BindingRevision,
                            credentialRoot.Workspace.Owner);
                        try
                        {
                            response = AuthorityJson.Bytes(new RootCredentialResolveResponse(1, request.Nonce, request.OperationId,
                                new(request.CredentialId, request.ProviderId, request.BindingRevision, resolution.SecretVersion,
                                    Encoding.UTF8.GetString(resolution.Secret)), null));
                        }
                        finally { CryptographicOperations.ZeroMemory(resolution.Secret); }
                    }
                    catch (ContractError error)
                    {
                        response = AuthorityJson.Bytes(new RootCredentialResolveResponse(1, request.Nonce, request.OperationId, null, error.Code));
                    }
                }
                else if (name.GetString() == "executor.dispatch" && root is { } dispatchRoot &&
                    dispatchRoot.Workspace.Process == peer && frame.Length <= WireJson.MaxFrameBytes)
                {
                    var request = AuthorityJson.Read<RootExecutorDispatchRequest>(payload);
                    ValidateEnvelope(request.ProtocolVersion, request.Nonce, request.AuthorityId, request.AuthorityEpoch);
                    try
                    {
                        request.ValidateForWorkspace(dispatchRoot.Workspace.Owner, dispatchRoot.Workspace.ClaimId);
                        if (executorDispatch is null) throw new ContractError("HostAuthorityUnavailable");
                        // Keep peer authentication on the ordinary deadline. Only this validated
                        // dispatch gets the same response budget as AuthorityRootPipe.dispatchExecutor.
                        var timeoutMs = request.Request.TimeoutMs ?? 30_000;
                        if (timeoutMs <= 0) throw new ContractError("InvalidContract");
                        deadline.Token.ThrowIfCancellationRequested();
                        deadline.CancelAfter((int)Math.Min(int.MaxValue, (long)timeoutMs + pipeDeadlineMs));
                        var result = await executorDispatch(request.Request).ConfigureAwait(false);
                        response = AuthorityJson.Bytes(new RootExecutorDispatchResponse(1, request.Nonce, request.OperationId, result, null));
                    }
                    catch (ContractError error)
                    {
                        response = AuthorityJson.Bytes(new RootExecutorDispatchResponse(1, request.Nonce, request.OperationId, null, error.Code));
                    }
                }
                else if (name.GetString() is "root.beginDrain" or "root.queryDrain" or "root.stopChildren" or "root.queryChildren"
                    or "root.readyWriter" or "root.stopWriter" or "root.queryWriter" &&
                    root is { } rootBinding && rootBinding.Workspace.Process == peer && frame.Length <= AuthorityJson.MaxBytes)
                {
                    var request = AuthorityJson.Read<RootPipeRequest>(payload);
                    ValidateEnvelope(request.ProtocolVersion, request.Nonce, request.AuthorityId, request.AuthorityEpoch);
                    var child = request.Name is "root.stopChildren" or "root.queryChildren";
                    var writer = request.Name is "root.stopWriter" or "root.queryWriter";
                    var ready = request.Name == "root.readyWriter";
                    try
                    {
                        if (request.Owner != rootBinding.Workspace.Owner || request.WorkspaceClaimId != rootBinding.Workspace.ClaimId)
                            throw new ContractError("OperationConflict");
                        if (child)
                        {
                            var receipt = request.Name == "root.stopChildren"
                                ? authority.StopRootDrainChildren(rootBinding.Workspace, request.OperationId)
                                : authority.QueryRootDrainChildren(rootBinding.Workspace, request.OperationId);
                            response = HostAuthority.RootChildResponseBytes(new(1, request.Nonce, request.OperationId, receipt, null));
                        }
                        else if (ready)
                        {
                            var acknowledgement = authority.ReadyRootDrainWriter(rootBinding.Workspace, request.OperationId);
                            response = HostAuthority.RootWriterReadyResponseBytes(new(1, request.Nonce, request.OperationId, acknowledgement, null));
                            acknowledgedWriterReady = (rootBinding.Workspace, request.OperationId);
                        }
                        else if (writer)
                        {
                            var receipt = request.Name == "root.stopWriter"
                                ? authority.StopRootDrainWriter(rootBinding.Workspace, request.OperationId)
                                : authority.QueryRootDrainWriter(rootBinding.Workspace, request.OperationId);
                            response = HostAuthority.RootWriterResponseBytes(new(1, request.Nonce, request.OperationId, receipt, null));
                        }
                        else
                        {
                            var intent = request.Name == "root.beginDrain"
                                ? authority.BeginRootDrainOperation(rootBinding.Workspace, request.OperationId)
                                : authority.QueryRootDrainOperation(rootBinding.Workspace, request.OperationId);
                            if (request.Name == "root.beginDrain" && dropRootReply is not null)
                            {
                                await dropRootReply(request.OperationId, deadline.Token).ConfigureAwait(false);
                            }
                            response = HostAuthority.RootPipeResponseBytes(new(1, request.Nonce, request.OperationId, intent, null));
                        }
                    }
                    catch (ContractError error)
                    {
                        response = child ? HostAuthority.RootChildResponseBytes(new(1, request.Nonce, request.OperationId, null, error.Code))
                            : ready ? HostAuthority.RootWriterReadyResponseBytes(new(1, request.Nonce, request.OperationId, null, error.Code))
                            : writer ? HostAuthority.RootWriterResponseBytes(new(1, request.Nonce, request.OperationId, null, error.Code))
                            : HostAuthority.RootPipeResponseBytes(new(1, request.Nonce, request.OperationId, null, error.Code));
                    }
                }
                else throw new ContractError("InvalidContract");
                await AuthorityPipeFrame.WriteAsync(pipe, response, deadline.Token,
                    root is null ? AuthorityJson.MaxBytes : WireJson.MaxFrameBytes).ConfigureAwait(false);
                if (name.GetString() is "executor.dispatch" or "session.prompt") deadline.CancelAfter(pipeDeadlineMs);
                // Keep the OS peer connected while the client verifies the response.
                // The client closes after its final identity check; no second command is accepted.
                var peerClosed = await pipe.ReadAsync(new byte[1], deadline.Token).ConfigureAwait(false) == 0;
                // The live writer can only report readiness; the Host stops it after the peer has
                // consumed the acknowledgement and closed, so no final receipt can be lost in transit.
                if (peerClosed && acknowledgedWriterReady is { } pending)
                {
                    try { authority.StopRootDrainWriter(pending.Workspace, pending.OperationId); }
                    catch (ContractError) { }
                }
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or ContractError or
                System.ComponentModel.Win32Exception or UnauthorizedAccessException or ObjectDisposedException)
            {
                // Refuse the connection without leaking another user's descriptor or accepting another command.
            }
            finally
            {
                // EOF or a failed write can leave an accepted server in Broken,
                // where IsConnected is false but Disconnect is still required.
                if (accepted && !stop.IsCancellationRequested) pipe.Disconnect();
            }
        }
    }

    private static TerminalPipeResponse DispatchTerminal(string nonce, string operationId, Func<TerminalWriteResult> dispatch)
    {
        try
        {
            return new(1, nonce, operationId, Contracts.ToJson(dispatch()), null);
        }
        catch (ContractError error)
        {
            // The authenticated peer gets the exact refusal, not a fabricated zero-byte result.
            return new(1, nonce, operationId, null, error.Code);
        }
    }

    private sealed record RootProcessRegistrationIdentity(int ProtocolVersion, string Name, string Nonce,
        string AuthorityId, string AuthorityEpoch, string ClaimId, string OperationId, RootOwnerBinding Owner);
    private sealed record RootProcessRegistrationRead(RootProcessRegistrationIdentity Identity,
        RootProcessRegistrationRequest? Request, string? Error);

    private static RootProcessRegistrationRead ReadAuthorizedRootProcessRegistration(JsonElement payload,
        string expectedName, ProcessEvidence peer, Action<int, string, string, string> validateEnvelope,
        Action<ProcessEvidence, RootOwnerBinding> authorize)
    {
        var identity = ReadRootProcessRegistrationIdentity(payload);
        validateEnvelope(identity.ProtocolVersion, identity.Nonce, identity.AuthorityId, identity.AuthorityEpoch);
        if (identity.Name != expectedName) throw new ContractError("InvalidContract");
        try { authorize(peer, identity.Owner); }
        catch (ContractError error) { return new(identity, null, error.Code); }
        return new(identity, AuthorityJson.Read<RootProcessRegistrationRequest>(payload), null);
    }

    private static RootProcessRegistrationIdentity ReadRootProcessRegistrationIdentity(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty("protocolVersion", out var versionValue) ||
            versionValue.ValueKind != JsonValueKind.Number || !versionValue.TryGetInt32(out var version) ||
            !payload.TryGetProperty("claim", out var claim) || claim.ValueKind != JsonValueKind.Object ||
            !claim.TryGetProperty("owner", out var owner) || owner.ValueKind != JsonValueKind.Object ||
            !claim.TryGetProperty("claimId", out var claimId) || claimId.ValueKind != JsonValueKind.String ||
            !claim.TryGetProperty("operationId", out var operationId) || operationId.ValueKind != JsonValueKind.String)
            throw new ContractError("InvalidContract");

        return new(version, ReadRequiredString(payload, "name"), ReadRequiredString(payload, "nonce"),
            ReadRequiredString(payload, "authorityId"), ReadRequiredString(payload, "authorityEpoch"),
            claimId.GetString()!, operationId.GetString()!, AuthorityJson.Read<RootOwnerBinding>(owner));
    }

    private static string ReadRequiredString(JsonElement value, string propertyName)
    {
        if (value.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty(propertyName, out var property) || property.ValueKind != JsonValueKind.String)
            throw new ContractError("InvalidContract");
        return property.GetString()!;
    }

    private void ValidateEnvelope(int version, string nonce, string authorityId, string epoch)
    {
        if (version != 1 || nonce.Length != 64 || !nonce.All(char.IsAsciiHexDigit)) throw new ContractError("InvalidContract");
        if (authorityId != authority.Descriptor.AuthorityId || epoch != authority.Descriptor.AuthorityEpoch)
            throw new ContractError("OwnerEpochStale");
    }

    // A command callback may request shutdown, but only the lifetime owner may join serving.
    internal void RequestStop() => stop.Cancel();

    public void Dispose()
    {
        RequestStop();
        try { serving.GetAwaiter().GetResult(); }
        finally
        {
            pipe.Dispose();
            stop.Dispose();
        }
    }
}

internal static class AuthorityPipeClient
{
    internal static Task<AuthorityDescription> DescribeAsync(
        HostAuthorityDescriptor expected, ProcessEvidence trustedServer, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        ExchangeAsync(expected, trustedServer, timeout, (pipe, nonce, token) =>
            AuthorityPipeFrame.WriteAsync(pipe, AuthorityJson.Bytes(new DescribeRequest(1, "describe", nonce,
                expected.AuthorityId, expected.AuthorityEpoch)), token), (bytes, nonce) =>
        {
            var response = AuthorityJson.Read<DescribeResponse>(bytes);
            if (response.ProtocolVersion != 1 || response.Nonce != nonce || response.Description.Descriptor != expected ||
                response.Description.Process != trustedServer || response.Description.ExecutionAvailable)
                throw new ContractError("OwnerIdentityMismatch");
            return response.Description;
        }, cancellationToken);

    internal static Task<TerminalWriteResult> WriteCommittedAsync(HostAuthorityDescriptor expected, ProcessEvidence trustedServer,
        ContractRegistry registry, PendingTerminalWrite reservation, JsonElement payload, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        ExchangeAsync(expected, trustedServer, timeout, (pipe, nonce, token) =>
            AuthorityPipeFrame.WriteAsync(pipe, JsonSerializer.SerializeToUtf8Bytes(new TerminalPipeRequest(1, "terminal.write", nonce,
                expected.AuthorityId, expected.AuthorityEpoch, reservation, payload), AuthorityJson.Options), token, WireJson.MaxFrameBytes),
            (bytes, nonce) => ReadTerminalResponse(registry, reservation, bytes, nonce), cancellationToken);

    internal static Task<TerminalWriteResult> QueryWriteAsync(HostAuthorityDescriptor expected, ProcessEvidence trustedServer,
        ContractRegistry registry, PendingTerminalWrite reservation, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        ExchangeAsync(expected, trustedServer, timeout, (pipe, nonce, token) =>
            AuthorityPipeFrame.WriteAsync(pipe, AuthorityJson.Bytes(new TerminalPipeQuery(1, "terminal.queryWrite", nonce,
                expected.AuthorityId, expected.AuthorityEpoch, reservation)), token),
            (bytes, nonce) => ReadTerminalResponse(registry, reservation, bytes, nonce), cancellationToken);

    internal static Task<RootDrainStatusResult> QueryRootStatusAsync(HostAuthorityDescriptor expected, ProcessEvidence trustedServer,
        RootOwnerBinding owner, string workspaceClaimId, string operationId, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        ExchangeAsync(expected, trustedServer, timeout, (pipe, nonce, token) =>
            AuthorityPipeFrame.WriteAsync(pipe, AuthorityJson.Bytes(new RootStatusQuery(1, "root.queryStatus", nonce,
                expected.AuthorityId, expected.AuthorityEpoch, owner, workspaceClaimId, operationId)), token),
            (bytes, nonce) =>
            {
                var response = AuthorityJson.Read<RootStatusResponse>(bytes);
                if (response.ProtocolVersion != 1 || response.Nonce != nonce || response.OperationId != operationId)
                    throw new ContractError("OwnerIdentityMismatch");
                if (response.Result is { } result && response.Error is null) return result;
                if (response.Result is null && response.Error is { Length: > 0 } code) throw new ContractError(code);
                throw new ContractError("InvalidContract");
            }, cancellationToken);

    internal static Task<ProvisioningQueryStatus> QueryProvisioningStatusAsync(HostAuthorityDescriptor expected,
        ProcessEvidence trustedServer, string operationId, string recordDigest, TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        ExchangeAsync(expected, trustedServer, timeout, (pipe, nonce, token) =>
            AuthorityPipeFrame.WriteAsync(pipe, AuthorityJson.Bytes(new ProvisioningQueryRequest(1, "provisioning.queryStatus",
                nonce, expected.AuthorityId, expected.AuthorityEpoch, operationId, recordDigest)), token),
            (bytes, nonce) =>
            {
                var response = AuthorityJson.Read<ProvisioningQueryResponse>(bytes);
                if (response.ProtocolVersion != 1 || response.Nonce != nonce || response.OperationId != operationId)
                    throw new ContractError("OwnerIdentityMismatch");
                if (response.Error is { Length: > 0 } code) throw new ContractError(code);
                if (response.Phase is null || response.RecordDigest is null || response.Revision < 1)
                    throw new ContractError("InvalidContract");
                return new ProvisioningQueryStatus(response.OperationId, response.Phase, response.Revision,
                    response.RecordDigest, response.Ready, response.Authority, response.Server);
            }, cancellationToken, crossUser: true);

    internal static Task<ProvisioningQueryStatus> QueryProvisioningStatusFromManifestAsync(ProvisioningManifest manifest,
        uint expectedServerPid, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (expectedServerPid == 0)
            throw new ContractError("HostAuthorityUnavailable");
        return ExchangeForManifestAsync(AuthorityPipeServer.QueryEndpoint(manifest.Body.Endpoint), expectedServerPid, timeout,
            (pipe, nonce, token) =>
            AuthorityPipeFrame.WriteAsync(pipe, AuthorityJson.Bytes(new ProvisioningQueryRequest(1, "provisioning.queryStatus",
                nonce, manifest.Body.AuthorityId, manifest.Body.AuthorityEpoch, manifest.Body.OperationId, null)), token),
            (bytes, nonce) =>
            {
                var response = AuthorityJson.Read<ProvisioningQueryResponse>(bytes);
                if (response.ProtocolVersion != 1 || response.Nonce != nonce ||
                    response.OperationId != manifest.Body.OperationId)
                    throw new ContractError("OwnerIdentityMismatch");
                if (response.Error is { Length: > 0 } code) throw new ContractError(code);
                if (response.Phase is null || response.RecordDigest is null || response.Revision < 1 ||
                    response.Authority is null || response.Server is null)
                    throw new ContractError("InvalidContract");
                return new ProvisioningQueryStatus(response.OperationId, response.Phase, response.Revision,
                    response.RecordDigest, response.Ready, response.Authority, response.Server);
            }, cancellationToken);
    }

    private static async Task<T> ExchangeForManifestAsync<T>(string endpoint, uint expectedServerPid, TimeSpan timeout,
        Func<Stream, string, CancellationToken, Task> send, Func<byte[], string, T> readResponse,
        CancellationToken cancellationToken)
    {
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromSeconds(5) ||
            string.IsNullOrWhiteSpace(endpoint) || endpoint.Length > 128 ||
            endpoint.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '-') ||
            expectedServerPid == 0)
            throw new ContractError("OwnerIdentityMismatch");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        using var pipe = new NamedPipeClientStream(".", endpoint, PipeDirection.InOut,
            PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false);
            if (NativeIdentity.PipePeerProcessId(pipe, serverSide: false) != expectedServerPid)
                throw new ContractError("OwnerIdentityMismatch");
            var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            await send(pipe, nonce, deadline.Token).ConfigureAwait(false);
            var response = await AuthorityPipeFrame.ReadAsync(pipe, deadline.Token).ConfigureAwait(false);
            if (NativeIdentity.PipePeerProcessId(pipe, serverSide: false) != expectedServerPid)
                throw new ContractError("OwnerIdentityMismatch");
            return readResponse(response, nonce);
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or
            System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            throw new ContractError("HostAuthorityUnavailable");
        }
    }

    internal static Task<RootAdmissionOutcome> AdmitRootAsync(HostAuthorityDescriptor expected, ProcessEvidence trustedServer,
        RootAdmissionRequest request, TimeSpan timeout, bool crossUser = false, CancellationToken cancellationToken = default) =>
        ExchangeAsync(expected, trustedServer, timeout, (pipe, nonce, token) =>
            AuthorityPipeFrame.WriteAsync(pipe, AuthorityJson.Bytes(new RootAdmitRequest(1, "root.admit", nonce,
                expected.AuthorityId, expected.AuthorityEpoch, request.Owner, request.RootPath, request.PhysicalIdentity,
                request.LockIdentity, request.OperationId)), token),
            (bytes, nonce) =>
            {
                var response = AuthorityJson.Read<RootAdmitResponse>(bytes);
                if (response.ProtocolVersion != 1 || response.Nonce != nonce)
                    throw new ContractError("OwnerIdentityMismatch");
                if (response.Owner is { } owner && response.RecordDigest is { Length: 64 } digest && response.Error is null)
                    return new RootAdmissionOutcome(owner, digest);
                if (response.Owner is null && response.RecordDigest is null && response.Error is { Length: > 0 } code)
                    throw new ContractError(code);
                throw new ContractError("InvalidContract");
            }, cancellationToken, crossUser: crossUser);

    internal static Task<RootProcessClaim> RegisterRootProcessAsync(HostAuthorityDescriptor expected, ProcessEvidence trustedServer,
        RootProcessClaim claim, long jobHandle, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        ExchangeAsync(expected with { Endpoint = AuthorityPipeServer.QueryEndpoint(expected.Endpoint) }, trustedServer, timeout,
            (pipe, nonce, token) => AuthorityPipeFrame.WriteAsync(pipe, AuthorityJson.Bytes(new RootProcessRegistrationRequest(
                1, "root.process.register", nonce, expected.AuthorityId, expected.AuthorityEpoch, claim, jobHandle)), token),
            (bytes, nonce) =>
            {
                var response = AuthorityJson.Read<RootProcessResponse>(bytes);
                if (response.ProtocolVersion != 1 || response.Nonce != nonce || response.ClaimId != claim.ClaimId ||
                    response.OperationId != claim.OperationId) throw new ContractError("OwnerIdentityMismatch");
                if (response.Error is { Length: > 0 } code) throw new ContractError(code);
                var registered = response.Claim ?? throw new ContractError("InvalidContract");
                if (registered.Owner != claim.Owner || registered.Process != claim.Process ||
                    registered.RootOwnerProcess != NativeIdentity.Current() || registered.OperationId != claim.OperationId ||
                    registered.WorkspaceWriter != claim.WorkspaceWriter || registered.Terminal != claim.Terminal ||
                    !registered.ExecutionResourceClaimIds.SequenceEqual(claim.ExecutionResourceClaimIds))
                    throw new ContractError("OwnerIdentityMismatch");
                return registered;
            }, cancellationToken, crossUser: true);

    internal static Task<RootProcessClaim> BeginExternalProcessResumeAsync(HostAuthorityDescriptor expected,
        ProcessEvidence trustedServer, RootOwnerBinding owner, string claimId, string operationId, TimeSpan timeout,
        CancellationToken cancellationToken = default) => ReadExternalProcessCommandAsync(expected, trustedServer,
        "root.process.beginResume", owner, claimId, operationId, timeout, cancellationToken);

    internal static Task<RootProcessClaim> CompleteExternalProcessResumeAsync(HostAuthorityDescriptor expected,
        ProcessEvidence trustedServer, RootOwnerBinding owner, string claimId, string operationId, TimeSpan timeout,
        CancellationToken cancellationToken = default) => ReadExternalProcessCommandAsync(expected, trustedServer,
        "root.process.completeResume", owner, claimId, operationId, timeout, cancellationToken);

    internal static Task<RootProcessClaim> QueryExternalProcessAsync(HostAuthorityDescriptor expected,
        ProcessEvidence trustedServer, RootOwnerBinding owner, string claimId, string operationId, TimeSpan timeout,
        CancellationToken cancellationToken = default) => ReadExternalProcessCommandAsync(expected, trustedServer,
        "root.process.query", owner, claimId, operationId, timeout, cancellationToken);

    internal static Task<RootProcessClaim> StopExternalProcessAsync(HostAuthorityDescriptor expected,
        ProcessEvidence trustedServer, RootOwnerBinding owner, string claimId, string operationId, TimeSpan timeout,
        CancellationToken cancellationToken = default) => ReadExternalProcessCommandAsync(expected, trustedServer,
        "root.process.stop", owner, claimId, operationId, timeout, cancellationToken);

    internal static Task<RootProcessClaim> ConfirmExternalWorkspaceStartupAsync(HostAuthorityDescriptor expected,
        ProcessEvidence trustedServer, RootOwnerBinding owner, string claimId, string operationId, TimeSpan timeout,
        CancellationToken cancellationToken = default) => ReadExternalProcessCommandAsync(expected, trustedServer,
        "root.process.confirmWorkspaceStartup", owner, claimId, operationId, timeout, cancellationToken);

    internal static Task<RootDrainIntent> BeginExternalRootDrainAsync(HostAuthorityDescriptor expected,
        ProcessEvidence trustedServer, RootOwnerBinding owner, string workspaceClaimId, string operationId, TimeSpan timeout,
        CancellationToken cancellationToken = default) => ReadExternalDrainCommandAsync(expected, trustedServer,
        "root.process.beginDrain", owner, workspaceClaimId, operationId, timeout, cancellationToken);

    internal static Task<RootDrainIntent> QueryExternalRootDrainAsync(HostAuthorityDescriptor expected,
        ProcessEvidence trustedServer, RootOwnerBinding owner, string workspaceClaimId, string operationId, TimeSpan timeout,
        CancellationToken cancellationToken = default) => ReadExternalDrainCommandAsync(expected, trustedServer,
        "root.process.queryDrain", owner, workspaceClaimId, operationId, timeout, cancellationToken);

    private static Task<RootProcessClaim> ReadExternalProcessCommandAsync(HostAuthorityDescriptor expected,
        ProcessEvidence trustedServer, string name, RootOwnerBinding owner, string claimId, string operationId,
        TimeSpan timeout, CancellationToken cancellationToken) =>
        ExchangeExternalProcessCommandAsync(expected, trustedServer, name, owner, claimId, operationId, timeout,
            response => response.Claim ?? throw new ContractError("InvalidContract"), cancellationToken);

    private static Task<RootDrainIntent> ReadExternalDrainCommandAsync(HostAuthorityDescriptor expected,
        ProcessEvidence trustedServer, string name, RootOwnerBinding owner, string workspaceClaimId, string operationId,
        TimeSpan timeout, CancellationToken cancellationToken) =>
        ExchangeExternalProcessCommandAsync(expected, trustedServer, name, owner, workspaceClaimId, operationId, timeout,
            response => response.Drain ?? throw new ContractError("InvalidContract"), cancellationToken);

    private static Task<T> ExchangeExternalProcessCommandAsync<T>(HostAuthorityDescriptor expected,
        ProcessEvidence trustedServer, string name, RootOwnerBinding owner, string claimId, string operationId,
        TimeSpan timeout, Func<RootProcessResponse, T> select, CancellationToken cancellationToken) =>
        ExchangeAsync(expected with { Endpoint = AuthorityPipeServer.QueryEndpoint(expected.Endpoint) }, trustedServer, timeout,
            (pipe, nonce, token) => AuthorityPipeFrame.WriteAsync(pipe, AuthorityJson.Bytes(new RootProcessCommandRequest(
                1, name, nonce, expected.AuthorityId, expected.AuthorityEpoch, owner, claimId, operationId)), token),
            (bytes, nonce) =>
            {
                var response = AuthorityJson.Read<RootProcessResponse>(bytes);
                if (response.ProtocolVersion != 1 || response.Nonce != nonce || response.ClaimId != claimId ||
                    response.OperationId != operationId) throw new ContractError("OwnerIdentityMismatch");
                if (response.Error is { Length: > 0 } code) throw new ContractError(code);
                if (response.Claim is not null && response.Drain is not null) throw new ContractError("InvalidContract");
                return select(response);
            }, cancellationToken, crossUser: true);

    private static TerminalWriteResult ReadTerminalResponse(ContractRegistry registry, PendingTerminalWrite reservation, byte[] bytes, string nonce)
    {
        var response = AuthorityJson.Read<TerminalPipeResponse>(bytes);
        if (response.ProtocolVersion != 1 || response.Nonce != nonce || response.OperationId != reservation.OperationId)
            throw new ContractError("OwnerIdentityMismatch");
        if (response.Result is { } result && response.Error is null)
        {
            var outcome = Contracts.Read<TerminalWriteResult>(registry.Validate("TerminalWriteResult", result));
            TerminalChecks.RequireWriteCount(outcome, reservation.ByteLength);
            return outcome;
        }
        if (response.Result is null && response.Error is { Length: > 0 } code) throw new ContractError(code);
        throw new ContractError("InvalidContract");
    }

    private static async Task<T> ExchangeAsync<T>(HostAuthorityDescriptor expected, ProcessEvidence trustedServer, TimeSpan timeout,
        Func<Stream, string, CancellationToken, Task> send, Func<byte[], string, T> readResponse, CancellationToken cancellationToken,
        bool crossUser = false)
    {
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromSeconds(5) || expected.ProtocolVersion != 1 ||
            expected.BootIdentity != trustedServer.BootIdentity || expected.CoordinatorProcessIdentity != trustedServer.Identity ||
            string.IsNullOrWhiteSpace(expected.Endpoint) || expected.Endpoint.Length > 128 ||
            expected.Endpoint.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '-'))
            throw new ContractError("OwnerIdentityMismatch");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var options = PipeOptions.Asynchronous;
        if (!crossUser) options |= PipeOptions.CurrentUserOnly;
        using var pipe = new NamedPipeClientStream(".", expected.Endpoint, PipeDirection.InOut, options);
        try
        {
            NativeIdentity.Verify(trustedServer);
            await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false);
            if (NativeIdentity.PipePeer(pipe, serverSide: false) != trustedServer) throw new ContractError("OwnerIdentityMismatch");
            var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            await send(pipe, nonce, deadline.Token).ConfigureAwait(false);
            var response = await AuthorityPipeFrame.ReadAsync(pipe, deadline.Token).ConfigureAwait(false);
            if (NativeIdentity.PipePeer(pipe, serverSide: false) != trustedServer)
                throw new ContractError("OwnerIdentityMismatch");
            NativeIdentity.Verify(trustedServer);
            return readResponse(response, nonce);
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or
            System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            throw new ContractError("HostAuthorityUnavailable");
        }
    }
}

internal static class AuthorityPipeFrame
{
    internal static async Task<byte[]> ReadAsync(Stream stream, CancellationToken token, int maxBytes = AuthorityJson.MaxBytes)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > maxBytes) throw new ContractError("FrameTooLarge");
        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return bytes;
    }

    internal static async Task WriteAsync(Stream stream, byte[] bytes, CancellationToken token, int maxBytes = AuthorityJson.MaxBytes)
    {
        if (bytes.Length == 0 || bytes.Length > maxBytes) throw new ContractError("FrameTooLarge");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await stream.WriteAsync(header, token).ConfigureAwait(false);
        await stream.WriteAsync(bytes, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }
}
