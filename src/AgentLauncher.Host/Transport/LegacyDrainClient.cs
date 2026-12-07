using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using AgentLauncher.Core;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Windows;

namespace AgentLauncher.Host.Transport;

// ScopeRoot is the exact legacy Store.Root spelling, not a path from a monitor reply.
internal sealed record LegacyDrainTarget(string ScopeRoot, string RootIdentity, ProcessEvidence Monitor, Guid FenceId, string MonitorEpoch);
internal sealed record LegacyDrainObservation(string RootIdentity, ProcessEvidence Monitor, Guid FenceId, string MonitorEpoch);
internal sealed record LegacyDispatchFence(string RootIdentity, ProcessEvidence Monitor, Guid FenceId, string MonitorEpoch);

internal static class LegacyDrainClient
{
    internal static Task<LegacyCutoverOffer> OfferAsync(LegacyDrainTarget target,
        Action<LegacyCutoverOffer> retainOriginal, CancellationToken cancellationToken = default) =>
        ExchangeCutoverAsync(target, "offer-drained-for-cutover", null, retainOriginal, cancellationToken);

    internal static Task<LegacyCutoverOffer> RetireDrainedAsync(LegacyDrainTarget target, LegacyRootEnrollment enrollment,
        Action<LegacyCutoverOffer> verifyCommit, CancellationToken cancellationToken = default) =>
        ExchangeCutoverAsync(target, "retire-drained-for-cutover", enrollment, verifyCommit, cancellationToken);

    private static async Task<LegacyCutoverOffer> ExchangeCutoverAsync(LegacyDrainTarget target, string operation,
        LegacyRootEnrollment? enrollment, Action<LegacyCutoverOffer> retain, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (NativeIdentity.Current().UserSid != target.Monitor.UserSid || target.FenceId == Guid.Empty ||
            !LegacyAdmissionJson.ValidEpoch(target.MonitorEpoch)) throw new ContractError("OwnerIdentityMismatch");
        using var root = DirectoryLease.Open(target.ScopeRoot);
        if (root.IdentityKey != target.RootIdentity) throw new ContractError("OwnerIdentityMismatch");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        using var pipe = new NamedPipeClientStream(".", "AgentLauncher-" + ApplicationDataDirectory.IpcScope(target.Monitor.UserSid, target.ScopeRoot),
            PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false);
            Verify();
            await AuthorityPipeFrame.WriteAsync(pipe, JsonSerializer.SerializeToUtf8Bytes(new Request(operation, target.FenceId,
                Epoch: target.MonitorEpoch, Enrollment: enrollment)), deadline.Token).ConfigureAwait(false);
            var bytes = await AuthorityPipeFrame.ReadAsync(pipe, deadline.Token).ConfigureAwait(false);
            Verify();
            _ = WireJson.Parse(bytes);
            var response = JsonSerializer.Deserialize<Response>(bytes) ?? throw new ContractError("InvalidContract");
            if (response.Epoch != target.MonitorEpoch) throw new ContractError("OwnerEpochStale");
            if (!response.Ok) throw new ContractError("EvidenceIncomplete");
            var offer = response.CutoverOffer;
            if (response.More || offer is null || offer.FenceId != target.FenceId || offer.MonitorEpoch != target.MonitorEpoch ||
                offer.ScopeRoot != target.ScopeRoot || offer.RootIdentity != target.RootIdentity ||
                !LegacyAdmissionJson.Digest(offer.LedgerSha256) || offer.RootJobHandle <= 0) throw new ContractError("OwnerIdentityMismatch");
            retain(offer); // Duplicate the source OS object / retain committed bytes before this original connection closes.
            Verify();
            return offer;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new ContractError("HostAuthorityUnavailable");
        }
        void Verify()
        {
            if (NativeIdentity.PipePeer(pipe, false) != target.Monitor) throw new ContractError("OwnerIdentityMismatch");
            root.Verify();
        }
    }

    internal static async Task<LegacyDrainObservation> ObserveAsync(LegacyDrainTarget target, CancellationToken cancellationToken = default)
    {
        await ExchangeAsync(target, "observe-dispatch-drain", cancellationToken).ConfigureAwait(false);
        return new(target.RootIdentity, target.Monitor, target.FenceId, target.MonitorEpoch);
    }

    // This acknowledges a durable dispatch barrier, never a drained Job or machine-wide execution authority.
    internal static async Task<LegacyDispatchFence> FenceAsync(LegacyDrainTarget target, CancellationToken cancellationToken = default)
    {
        await ExchangeAsync(target, "fence-dispatch-for-cutover", cancellationToken).ConfigureAwait(false);
        return new(target.RootIdentity, target.Monitor, target.FenceId, target.MonitorEpoch);
    }

    private static async Task ExchangeAsync(LegacyDrainTarget target, string operation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var current = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        if (current.User?.Value != target.Monitor.UserSid || target.FenceId == Guid.Empty ||
            !Guid.TryParseExact(target.MonitorEpoch, "N", out var epoch) || epoch == Guid.Empty)
            throw new ContractError("OwnerIdentityMismatch");
        using var root = DirectoryLease.Open(target.ScopeRoot);
        if (root.IdentityKey != target.RootIdentity) throw new ContractError("OwnerIdentityMismatch");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        using var pipe = new NamedPipeClientStream(".", "AgentLauncher-" + ApplicationDataDirectory.IpcScope(target.Monitor.UserSid, target.ScopeRoot),
            PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false);
            VerifyPeer();
            root.Verify();
            var request = JsonSerializer.SerializeToUtf8Bytes(new Request(operation, target.FenceId, Epoch: target.MonitorEpoch));
            await AuthorityPipeFrame.WriteAsync(pipe, request, deadline.Token).ConfigureAwait(false);
            var bytes = await AuthorityPipeFrame.ReadAsync(pipe, deadline.Token).ConfigureAwait(false);
            VerifyPeer();
            root.Verify();
            var reply = WireJson.Parse(bytes);
            if (reply.ValueKind != JsonValueKind.Object || !reply.TryGetProperty("Ok", out var ok) ||
                ok.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                !reply.TryGetProperty("More", out var more) || more.ValueKind != JsonValueKind.False)
                throw new ContractError("InvalidContract");
            if (!reply.TryGetProperty("Epoch", out var replyEpoch) || replyEpoch.ValueKind != JsonValueKind.String ||
                replyEpoch.GetString() != target.MonitorEpoch)
                throw new ContractError("OwnerEpochStale");
            if (!ok.GetBoolean()) throw new ContractError("EvidenceIncomplete");
            if (operation == "fence-dispatch-for-cutover" &&
                (!reply.TryGetProperty("AdmissionHardBlockedReason", out var blocked) || blocked.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(blocked.GetString()))) throw new ContractError("InvalidContract");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new ContractError("HostAuthorityUnavailable");
        }

        void VerifyPeer()
        {
            if (NativeIdentity.PipePeer(pipe, serverSide: false) != target.Monitor) throw new ContractError("OwnerIdentityMismatch");
        }
    }
}
