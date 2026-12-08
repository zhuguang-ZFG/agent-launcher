using System.Collections.Immutable;
using System.Text.Json;

namespace AgentLauncher.Host.Protocol;

public static class SessionReducer
{
    public static SessionSnapshot Reduce(ContractRegistry registry, SessionSnapshot current, ReadOnlySpan<byte> frame)
    {
        var next = Contracts.Read<EventEnvelope>(registry.Decode("SessionEvent", frame));
        if (next.SessionId != current.SessionId)
            throw new ContractError("StreamReset");
        if (!IsNext(current.Cursor, next.GetCursor()))
            return current;
        var projection = Project(current, next);
        if (!ReferenceEquals(current, projection))
            return projection;
        RequireUnpaged(current);
        return current with { Cursor = next.GetCursor() };
    }

    internal static bool IsNext(EventCursor previous, EventCursor next)
    {
        if (previous.StreamId != next.StreamId || previous.StreamEpoch != next.StreamEpoch)
            throw new ContractError("StreamReset");
        if (next.Sequence <= previous.Sequence)
            return false;
        if (next.Sequence != previous.Sequence + 1)
            throw new ContractError("EventGap");
        return true;
    }

    internal static bool IsAuthority(EventEnvelope next) => next.Kind is "ready" or "state";

    internal static SessionSnapshot Project(SessionSnapshot current, EventEnvelope next)
    {
        if (next.Kind == "input-invalidated")
            throw new ContractError("CursorExpired");
        // Index metadata is a revision CAS event: not attempt-bound and never added to operation receipts.
        if (next.Kind == "metadata")
        {
            var revision = next.Payload.Integer("revision");
            if (revision != current.Revision + 1)
                throw new ContractError("SessionRevisionStale");
            RequireUnpaged(current);
            return current with { Cursor = next.GetCursor(), Revision = revision };
        }
        var authority = IsAuthority(next);
        if (authority ? next.Payload.Integer("revision") <= current.Revision : next.AttemptId != current.AttemptId)
            return current;

        // Existing page references describe the prior cursor. The owner must supply the new snapshot.
        RequireUnpaged(current);

        var result = current with { Cursor = next.GetCursor() };
        if (authority)
        {
            return result with
            {
                Revision = next.Payload.Integer("revision"),
                Phase = next.Payload.Text("phase")!,
                AttemptId = next.AttemptId ?? current.AttemptId,
            };
        }

        if (next.Payload.TryGetProperty("receipt", out var receiptJson))
        {
            var receipt = Contracts.Read<OperationReceipt>(receiptJson);
            if (current.TerminalReceipts.Items.Any(item => item.OperationId == receipt.OperationId))
                return result;
            var existing = current.CurrentOperations.Items.FirstOrDefault(item => item.OperationId == receipt.OperationId);
            if (receipt.State == "accepted" && existing is { State: not "accepted" })
                return result;

            var remaining = current.CurrentOperations.Items.Where(item => item.OperationId != receipt.OperationId).ToImmutableArray();
            result = ContractSemantics.TerminalState(receipt.State)
                ? result with { CurrentOperations = new(remaining, null), TerminalReceipts = new(current.TerminalReceipts.Items.Add(receipt), null) }
                : result with { CurrentOperations = new(remaining.Add(receipt), null) };
        }
        if (next.Kind == "accepted" && next.Payload.TryGetProperty("submission", out var submissionJson))
        {
            var submission = Contracts.Read<SubmissionAssociation>(submissionJson);
            result = result with
            {
                Submissions = new(current.Submissions.Items.Where(item => item.OperationId != submission.OperationId)
                    .Append(submission).ToImmutableArray(), null),
            };
        }
        if (next.Kind == "approval")
        {
            var approval = Contracts.Read<ApprovalSummary>(next.Payload.GetProperty("approval"));
            var remaining = current.PendingApprovals.Items.Where(item => item.ApprovalId != approval.ApprovalId);
            if (approval.State is "pending" or "approved")
                remaining = remaining.Append(approval);
            result = result with { PendingApprovals = new(remaining.ToImmutableArray(), null) };
        }
        return result;
    }

    private static void RequireUnpaged(SessionSnapshot current)
    {
        if (current.CurrentOperations.NextPage is not null || current.TerminalReceipts.NextPage is not null ||
            current.PendingApprovals.NextPage is not null || current.InputEntries.NextPage is not null ||
            current.Submissions.NextPage is not null)
            throw new ContractError("CursorExpired");
    }
}

// The caller delivers events and installs snapshots in receive order on a single connection.
public sealed class SessionReceiver
{
    private static readonly HashSet<string> KnownKinds = new(StringComparer.Ordinal)
    {
        "ready", "state", "accepted", "text", "tool-candidate", "model-terminal", "model-usage",
        "tool-start", "tool-update", "tool-result", "approval", "settled", "metadata", "error", "input-invalidated",
    };
    private readonly HashSet<string> seenEvents = new(StringComparer.Ordinal);
    private readonly OrderedDictionary<string, byte> retiredAttempts = new(StringComparer.Ordinal);
    private readonly ContractRegistry registry;
    private readonly int dedupLimit;
    private bool retiredHistoryIncomplete;
    private (long Revision, long AdmissionEpoch)? inputInvalidationFloor;

    public SessionSnapshot Snapshot { get; private set; }
    public EventCursor ReceivedCursor { get; private set; }
    public string ConnectionState { get; private set; } = "connected";
    public bool Stale => ConnectionState != "connected";
    public bool InputAccepting => !Stale && Snapshot.InputAccepting;

    public SessionReceiver(ContractRegistry registry, ReadOnlySpan<byte> snapshot, int dedupLimit = 4_096)
    {
        if (dedupLimit is < 1 or > 65_536)
            throw new ArgumentOutOfRangeException(nameof(dedupLimit));
        this.registry = registry;
        this.dedupLimit = dedupLimit;
        Snapshot = Contracts.DecodeSnapshot(registry, snapshot);
        ReceivedCursor = Snapshot.Cursor;
    }

    public void Disconnect() => ConnectionState = "disconnected";

    public void Install(ReadOnlySpan<byte> snapshot)
    {
        var next = Contracts.DecodeSnapshot(registry, snapshot);
        if (next.SessionId != Snapshot.SessionId)
            throw new ContractError("StreamReset");
        var sameEpoch = next.Cursor.StreamId == ReceivedCursor.StreamId && next.Cursor.StreamEpoch == ReceivedCursor.StreamEpoch;
        var attemptChanged = next.AttemptId != Snapshot.AttemptId;
        if (next.Revision < Snapshot.Revision || next.AdmissionEpoch < Snapshot.AdmissionEpoch ||
            (sameEpoch && (next.Cursor.Sequence < ReceivedCursor.Sequence ||
            (attemptChanged && next.Revision == Snapshot.Revision) ||
            (next.AttemptId is string attempt && retiredAttempts.ContainsKey(attempt)))))
            throw new ContractError("CursorExpired");
        if (next.Revision == Snapshot.Revision && next.Cursor == Snapshot.Cursor &&
            !InputProjection(next).AsSpan().SequenceEqual(InputProjection(Snapshot)))
            throw new ContractError("CursorExpired");
        if (inputInvalidationFloor is { } floor && (next.Revision < floor.Revision || next.AdmissionEpoch < floor.AdmissionEpoch))
            throw new ContractError("CursorExpired");

        if (!sameEpoch)
        {
            retiredAttempts.Clear();
            retiredHistoryIncomplete = false;
        }
        else if (attemptChanged && Snapshot.AttemptId is string previousAttempt)
        {
            if (retiredAttempts.Count >= dedupLimit)
            {
                retiredAttempts.RemoveAt(0);
                retiredHistoryIncomplete = true;
            }
            retiredAttempts.Add(previousAttempt, 0);
        }
        Snapshot = next;
        ReceivedCursor = next.Cursor;
        seenEvents.Clear();
        inputInvalidationFloor = null;
        ConnectionState = "connected";
    }

    private static byte[] InputProjection(SessionSnapshot snapshot) => WireJson.CanonicalizeValue(Contracts.ToJson(new
    {
        snapshot.AdmissionEpoch,
        snapshot.InputAccepting,
        snapshot.InputCapabilities,
        snapshot.InputEntries,
        snapshot.Submissions,
    }));

    public string Receive(ReadOnlySpan<byte> frame)
    {
        if (Stale)
            throw new ContractError("ResyncRequired");
        try
        {
            var envelope = registry.Decode("EventEnvelope", frame);
            if (envelope.Text("sessionId") != Snapshot.SessionId)
                throw new ContractError("StreamReset");
            if (!KnownKinds.Contains(envelope.Text("kind")!))
                throw new ContractError("UnknownEvent");
            var next = Contracts.Read<EventEnvelope>(registry.Validate("SessionEvent", envelope));
            var cursor = next.GetCursor();
            if (!SessionReducer.IsNext(ReceivedCursor, cursor))
                return "ignored";

            var seen = seenEvents.Contains(next.EventId);
            if (!seen && next.Kind == "input-invalidated")
            {
                inputInvalidationFloor = (Math.Max(Snapshot.Revision, next.Payload.Integer("revision")),
                    Math.Max(Snapshot.AdmissionEpoch, next.Payload.Integer("admissionEpoch")));
                ReceivedCursor = cursor;
                throw new ContractError("CursorExpired");
            }
            if (!seen && seenEvents.Count == dedupLimit)
                throw new ContractError("CursorExpired");
            var authority = SessionReducer.IsAuthority(next);
            var retired = authority && next.AttemptId is string attempt && retiredAttempts.ContainsKey(attempt);
            if (!seen && !retired && retiredHistoryIncomplete && authority && next.AttemptId is not null &&
                next.AttemptId != Snapshot.AttemptId && next.Payload.Integer("revision") > Snapshot.Revision)
                throw new ContractError("CursorExpired");
            var projection = seen || retired ? Snapshot : SessionReducer.Project(Snapshot, next);
            if (Snapshot.AttemptId != projection.AttemptId && Snapshot.AttemptId is string previousAttempt)
            {
                if (retiredAttempts.Count >= dedupLimit)
                    throw new ContractError("CursorExpired");
                retiredAttempts.Add(previousAttempt, 0);
            }
            var applied = !ReferenceEquals(Snapshot, projection);
            Snapshot = projection;
            ReceivedCursor = cursor;
            seenEvents.Add(next.EventId);
            return applied ? "applied" : "ignored";
        }
        catch (ContractError error) when (error.Code is "StreamReset" or "EventGap" or "CursorExpired" or "UnknownEvent")
        {
            ConnectionState = "resyncing";
            throw;
        }
    }
}
