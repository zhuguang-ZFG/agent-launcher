using System.Text.Json;

namespace AgentLauncher.Host.Protocol;

public sealed record TerminalControlState(
    TerminalTarget Target, WriterLease? WriterLease, bool InputFrozen, long LastInputSequence, long ResizeRevision,
    PendingTerminalWrite? PendingWrite = null);

public sealed record PendingTerminalWrite(
    TerminalTarget Target, string WriterLeaseId, long WriterLeaseEpoch, string OperationId,
    long InputSequence, string BytesDigest, int ByteLength);

public static class TerminalChecks
{
    public static TerminalSnapshot TransferWriter(ContractRegistry registry, JsonElement snapshot, JsonElement request)
    {
        var current = Contracts.Read<TerminalSnapshot>(registry.Validate("TerminalSnapshot", snapshot));
        var transfer = Contracts.Read<TerminalWriterTransferRequest>(registry.Validate("TerminalWriterTransferRequest", request));
        RequireTarget(current.Target, transfer.Target);
        if (current.WriterLease is not { } previous || previous.Id != transfer.ExpectedWriterLeaseId ||
            previous.Epoch != transfer.ExpectedWriterLeaseEpoch || transfer.NextWriterLease.Epoch != previous.Epoch + 1)
            throw new ContractError("WriterLeaseStale");
        return current with { WriterLease = transfer.NextWriterLease };
    }

    public static TerminalWriteRequest CheckWrite(
        ContractRegistry registry, TerminalControlState state, string authenticatedClientId, JsonElement request)
    {
        var write = Contracts.Read<TerminalWriteRequest>(registry.Validate("TerminalWriteRequest", request));
        RequireWriter(state, authenticatedClientId, write.Target, write.WriterLeaseId, write.WriterLeaseEpoch);
        if (state.InputFrozen)
            throw new ContractError("TerminalInputFrozen");
        if (state.PendingWrite is not null)
            throw new ContractError("ResourceBusy");
        if (write.InputSequence != state.LastInputSequence + 1)
            throw new ContractError("InputSequenceMismatch");
        return write;
    }

    // The service commits the reservation and sequence with journal acceptance.
    public static TerminalControlState ReserveWrite(ContractRegistry registry, TerminalControlState state,
        string authenticatedClientId, string operationId, JsonElement request)
    {
        var write = CheckWrite(registry, state, authenticatedClientId, request);
        registry.Validate("Uuid", JsonSerializer.SerializeToElement(operationId));
        return state with
        {
            LastInputSequence = write.InputSequence,
            PendingWrite = new(write.Target, write.WriterLeaseId, write.WriterLeaseEpoch, operationId,
                write.InputSequence, write.BytesDigest, Convert.FromBase64String(write.BytesBase64).Length),
        };
    }

    public static TerminalControlState RecordWrite(ContractRegistry registry, TerminalControlState state, JsonElement settlement)
    {
        var settled = Contracts.Read<TerminalWriteSettlement>(registry.Validate("TerminalWriteSettlement", settlement));
        RequireTarget(state.Target, settled.Target);
        if (state.PendingWrite is not { } pending || pending.OperationId != settled.OperationId ||
            pending.WriterLeaseId != settled.WriterLeaseId || pending.WriterLeaseEpoch != settled.WriterLeaseEpoch ||
            pending.InputSequence != settled.InputSequence || state.LastInputSequence != settled.InputSequence ||
            pending.BytesDigest != settled.BytesDigest)
            throw new ContractError("OperationConflict");
        RequireTarget(pending.Target, settled.Target);

        var outcome = settled.Result;
        RequireWriteCount(outcome, pending.ByteLength);
        return state with
        {
            PendingWrite = null,
            InputFrozen = state.InputFrozen || outcome.WriteResult is "partial" or "unknown",
        };
    }

    internal static void RequireWriteCount(TerminalWriteResult outcome, int byteLength)
    {
        var validBytes = outcome.WriteResult switch
        {
            "written" => outcome.WrittenBytes == byteLength,
            "partial" => outcome.WrittenBytes < byteLength,
            "unknown" => outcome.WrittenBytes is null || outcome.WrittenBytes <= byteLength,
            _ => true,
        };
        if (!validBytes) throw new ContractError("InvalidContract");
    }

    public static TerminalResizeRequest CheckResize(
        ContractRegistry registry, TerminalControlState state, string authenticatedClientId, JsonElement request)
    {
        var resize = Contracts.Read<TerminalResizeRequest>(registry.Validate("TerminalResizeRequest", request));
        RequireWriter(state, authenticatedClientId, resize.Target, resize.WriterLeaseId, resize.WriterLeaseEpoch);
        if (resize.ResizeRevision <= state.ResizeRevision)
            throw new ContractError("ResizeRevisionStale");
        return resize;
    }

    private static void RequireWriter(TerminalControlState state, string clientId, TerminalTarget target, string leaseId, long epoch)
    {
        RequireTarget(state.Target, target);
        if (state.WriterLease is not { } writer || writer.Id != leaseId || writer.Epoch != epoch || writer.ClientId != clientId)
            throw new ContractError("WriterLeaseStale");
    }

    private static void RequireTarget(TerminalTarget current, TerminalTarget submitted)
    {
        if (current != submitted)
            throw new ContractError("TerminalTargetStale");
    }
}
