using System.Text.Json;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Processes;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Windows;

namespace AgentLauncher.Host.Terminals;

// The authenticated workspace adapter supplies the committed journal reservation. This class owns no journal.
internal sealed class ConPtySession
{
    private readonly HostAuthority authority;
    private readonly RootOwnerBinding owner;
    private readonly ContractRegistry registry;
    private readonly HostedProcess process;
    private readonly ConPtyHost terminal;
    private TerminalControlState state;
    private sealed record WriteEvidence(string ClientId, PendingTerminalWrite Reservation, TerminalWriteResult Result);
    private WriteEvidence? lastWrite;

    internal ConPtySession(HostAuthority authority, RootOwnerBinding owner, ContractRegistry registry,
        HostedProcess process, ConPtyHost terminal, TerminalTarget target, WriterLease writer)
    {
        this.authority = authority;
        this.owner = owner;
        this.registry = registry;
        this.process = process;
        this.terminal = terminal;
        process.BindTerminal(target.ProcessClaimId);
        state = new(target, writer, false, 0, 0);
    }

    internal TerminalTarget Target => state.Target;
    internal int ProcessId => process.ProcessId;
    internal long CreationTime => process.CreationTime;
    internal bool OutputClosed => terminal.OutputClosed;
    internal int ReadOutput(Span<byte> buffer, TimeSpan wait, CancellationToken cancellation) => terminal.ReadOutput(buffer, wait, cancellation);
    internal bool BelongsTo(HostAuthority candidate) => authority == candidate;
    internal TerminalControlState Snapshot(RootOwnerBinding binding)
    {
        if (owner != binding) throw new ContractError("TerminalTargetStale");
        return Volatile.Read(ref state);
    }

    internal TerminalControlState SnapshotForAttachment(RootOwnerBinding binding)
    {
        process.RequireAttachableTerminal();
        return Snapshot(binding);
    }

    internal void Resume()
    {
        authority.AdmitTerminalInput(owner, () =>
        {
            process.ResumeTerminal();
            return true;
        });
    }

    internal void StopOwned() => process.StopTerminal(TimeSpan.FromSeconds(2));

    internal void ReleaseAfterDrain()
    {
        try { process.DisposeAfterJobDrain(); }
        finally { terminal.Dispose(); }
    }

    internal void ReleaseCustody()
    {
        try { process.Dispose(); }
        finally { terminal.Dispose(); }
    }

    // Stop existing effects before attempting persistence; a failed commit keeps the original claim.
    internal void Close(TerminalTarget authenticatedTarget)
    {
        if (state.Target != authenticatedTarget) throw new ContractError("TerminalTargetStale");
        StopOwned();
        if (authority.RecordStoppedTerminal(owner, this) is { } error) throw new ContractError(error);
    }

    internal void Resize(string clientId, JsonElement request)
    {
        authority.AdmitTerminalInput(owner, () =>
        {
            var resize = TerminalChecks.CheckResize(registry, state, clientId, request);
            try { process.ResizeTerminal((short)resize.Cols, (short)resize.Rows); }
            catch (ArgumentOutOfRangeException) { throw new ContractError("InvalidInput"); }
            state = state with { ResizeRevision = resize.ResizeRevision };
            return true;
        });
    }

    // Only the most recent settlement is retained, with no input body. Absence proves nothing.
    internal TerminalWriteResult QueryWrite(string clientId, PendingTerminalWrite reservation)
    {
        if (Target != reservation.Target) throw new ContractError("TerminalTargetStale");
        var evidence = Volatile.Read(ref lastWrite);
        if (evidence is null || evidence.Reservation.OperationId != reservation.OperationId)
            throw new ContractError("EvidenceIncomplete");
        if (evidence.ClientId != clientId) throw new ContractError("WriterLeaseStale");
        if (evidence.Reservation != reservation) throw new ContractError("OperationConflict");
        return evidence.Result;
    }

    internal TerminalWriteResult WriteCommitted(string clientId, PendingTerminalWrite committed, JsonElement request)
    {
        return authority.AdmitTerminalInput(owner, () =>
        {
            var next = TerminalChecks.ReserveWrite(registry, state, clientId, committed.OperationId, request);
            if (next.PendingWrite != committed) throw new ContractError("OperationConflict");
            var write = Contracts.Read<TerminalWriteRequest>(request);
            var bytes = Convert.FromBase64String(write.BytesBase64);
            state = next;
            var result = new TerminalWriteResult("unknown", null);
            try
            {
                var count = process.WriteTerminalInput(bytes);
                result = count switch
                {
                    0 => new("rejected", 0),
                    int length when length == bytes.Length => new("written", length),
                    > 0 when count < bytes.Length => new("partial", count),
                    _ => result,
                };
                return result;
            }
            finally
            {
                var settlement = new TerminalWriteSettlement(state.Target, committed.WriterLeaseId, committed.WriterLeaseEpoch,
                    committed.OperationId, committed.InputSequence, committed.BytesDigest, result);
                state = TerminalChecks.RecordWrite(registry, state, Contracts.ToJson(settlement));
                Volatile.Write(ref lastWrite, new(clientId, committed, result));
            }
        });
    }
}
