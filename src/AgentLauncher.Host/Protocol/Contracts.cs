using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace AgentLauncher.Host.Protocol;

public sealed record CommandEnvelope(
    int ProtocolVersion, string NegotiationDigest, string OperationId, string WorkspaceId,
    string? SessionId, string? AttemptId, long? ExpectedRevision, string Name, JsonElement Payload)
{
    internal static CommandEnvelope Read(JsonElement value) =>
        new((int)value.Integer("protocolVersion"), value.Text("negotiationDigest")!, value.Text("operationId")!, value.Text("workspaceId")!,
            value.Text("sessionId"), value.Text("attemptId"), value.Has("expectedRevision") ? value.Integer("expectedRevision") : null,
            value.Text("name")!, value.GetProperty("payload"));
}

public sealed record EventEnvelope(
    int ProtocolVersion, string EventId, string StreamId, string StreamEpoch, string? OperationId,
    string? SessionId, string? AttemptId, long Sequence, string Kind, string TimestampUtc, JsonElement Payload)
{
    internal EventCursor GetCursor() => new(StreamId, StreamEpoch, Sequence);
}

public sealed record EventCursor(string StreamId, string StreamEpoch, long Sequence)
{
    internal static EventCursor Read(JsonElement value) =>
        new(value.Text("streamId")!, value.Text("streamEpoch")!, value.Integer("sequence"));
}

public sealed record OperationError(string Code, string Message, bool Retryable, string DiagnosticId);
public sealed record OperationReceipt(string OperationId, string State, JsonElement Result, OperationError? Error);
public sealed record ImmutableReference(string Id, string Version, string Digest);
public sealed record DigestReference(string Id, string Digest);
public sealed record SnapshotPageReference(string Ref, string Digest, EventCursor AtCursor);
public sealed record SnapshotItems<T>(ImmutableArray<T> Items, SnapshotPageReference? NextPage);
public sealed record InputCapabilities(bool Immediate, bool Queue, bool Steer);
public sealed record SubmissionAssociation(
    string SessionId, string DraftId, long DraftRevision, string SubmittedContentDigest, string OperationId);
public sealed record ApprovalSummary(string ApprovalId, string OperationId, string IntentDigest, string ExpiresAtUtc, string State);

public sealed record SessionSnapshot(
    string SessionId, string? AttemptId, long Revision, string Phase, EventCursor Cursor, InputCapabilities InputCapabilities,
    bool InputAccepting, long AdmissionEpoch, SnapshotItems<JsonElement> InputEntries, SnapshotItems<SubmissionAssociation> Submissions,
    SnapshotItems<OperationReceipt> CurrentOperations, SnapshotItems<ApprovalSummary> PendingApprovals,
    SnapshotItems<OperationReceipt> TerminalReceipts, DigestReference? ContextSnapshotRef);

public sealed record ApiContractRef(string Id, string ApiVersion, string SchemaId, string SchemaDigest);
public sealed record BootstrapHello(
    int BootstrapVersion, ImmutableArray<long> ProtocolMajors, ImmutableArray<ApiContractRef> RequiredContracts,
    ImmutableArray<ApiContractRef> OptionalContracts, string ProductVersion, string PiVersion, string HostVersion,
    string RuntimeManifestDigest, ImmutableArray<string> ExtensionManifestDigests);
public sealed record BootstrapAgreement(
    int BootstrapVersion, int ProtocolVersion, ImmutableArray<ApiContractRef> Contracts, string ClientHelloDigest,
    string HostHelloDigest, string NegotiationDigest);

public sealed record TerminalTarget(
    string RootId, string RestoreGeneration, string TerminalId, long TerminalGeneration, string ProcessClaimId);
public sealed record WriterLease(string Id, long Epoch, string ClientId);
public sealed record TerminalSnapshot(
    TerminalTarget Target, long Cols, long Rows, string Phase, DigestReference ScreenStateRef,
    long ScreenFormatVersion, EventCursor OutputCursor, WriterLease? WriterLease,
    long LastInputSequence, long ResizeRevision, bool InputFrozen);
public sealed record TerminalWriteRequest(
    TerminalTarget Target, string WriterLeaseId, long WriterLeaseEpoch, long InputSequence, string BytesDigest, string BytesBase64);
public sealed record TerminalWriterTransferRequest(
    TerminalTarget Target, string ExpectedWriterLeaseId, long ExpectedWriterLeaseEpoch, WriterLease NextWriterLease);
public sealed record TerminalWriteSettlement(
    TerminalTarget Target, string WriterLeaseId, long WriterLeaseEpoch, string OperationId,
    long InputSequence, string BytesDigest, TerminalWriteResult Result);
public sealed record TerminalResizeRequest(
    TerminalTarget Target, string WriterLeaseId, long WriterLeaseEpoch, long ResizeRevision, long Cols, long Rows);
public sealed record TerminalWriteResult(string WriteResult, long? WrittenBytes);
public sealed record RootDrainSnapshot(
    string RootId, string RestoreGeneration, string State, bool InputAccepting, EventCursor Cursor,
    SnapshotItems<OperationReceipt> CurrentOperations);

public static class Contracts
{
    private static readonly JsonSerializerOptions Options = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(info =>
        {
            if (info.Type == typeof(OperationReceipt))
            {
                var result = info.Properties.Single(property => property.Name == "result");
                result.ShouldSerialize = (_, value) => ((JsonElement)value!).ValueKind != JsonValueKind.Undefined;
            }
        });
        return new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            TypeInfoResolver = resolver,
        };
    }

    public static CommandEnvelope DecodeCommand(ContractRegistry registry, ReadOnlySpan<byte> frame) =>
        CommandEnvelope.Read(registry.Decode("CommandEnvelope", frame));

    public static EventEnvelope DecodeEvent(ContractRegistry registry, ReadOnlySpan<byte> frame) =>
        Read<EventEnvelope>(registry.Decode("EventEnvelope", frame));

    public static SessionSnapshot DecodeSnapshot(ContractRegistry registry, ReadOnlySpan<byte> frame) =>
        Read<SessionSnapshot>(registry.Decode("SessionSnapshot", frame));

    internal static T Read<T>(JsonElement validated) =>
        JsonSerializer.Deserialize<T>(WireJson.CanonicalizeValue(validated), Options)!;

    internal static JsonElement ToJson<T>(T value) => JsonSerializer.SerializeToElement(value, Options);
}
