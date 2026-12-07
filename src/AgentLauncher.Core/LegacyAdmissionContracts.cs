using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace AgentLauncher.Core;

public sealed record LegacyBridgeOwner(string RootId, string RestoreGeneration, string OwnerId, string OwnerEpoch,
    string UserSid, string HostAuthorityId, string AuthorityEpoch, string RootClaimId);
public sealed record LegacyBridgeProcess(int Pid, string StartedAt, string ExecutableDigest, string CreationFileTime,
    string UserSid, string LogonSessionId, string BootIdentity);
public sealed record LegacyAttemptKey(Guid AttemptId, string PlanDigest);
public sealed record LegacyBatchMember(LegacyAttemptKey Attempt, string ExecutableDigest);
public sealed record LegacySharedBatch(Guid BatchId, Guid HolderBatchId, LegacyBatchMember[] Members);
public sealed record LegacySharedProjectJoin(Guid HolderBatchId, LegacyResourceReference Project);
public sealed record LegacyCutoverOffer(Guid FenceId, string MonitorEpoch, string ScopeRoot, string RootIdentity,
    string LedgerSha256, long RootJobHandle);
public sealed record LegacyRootEnrollment(int Version, Guid TransitionId, Guid FenceId, string ScopeRoot, string RootIdentity,
    LegacyBridgeProcess PriorMonitor, string PriorMonitorEpoch, string PriorLedgerSha256, Guid BridgeId,
    LegacyBridgeOwner Owner, LegacyAttemptKey Attempt)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public LegacyBatchMember[]? Batch { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public LegacySharedBatch[]? SharedBatches { get; init; }

    // Batch is persisted as an array but must compare by content across ledger and bootstrap instances.
    public bool Equals(LegacyRootEnrollment? other) => other is not null && Version == other.Version &&
        TransitionId == other.TransitionId && FenceId == other.FenceId && ScopeRoot == other.ScopeRoot && RootIdentity == other.RootIdentity &&
        PriorMonitor == other.PriorMonitor && PriorMonitorEpoch == other.PriorMonitorEpoch && PriorLedgerSha256 == other.PriorLedgerSha256 &&
        BridgeId == other.BridgeId && Owner == other.Owner && Attempt == other.Attempt &&
        (Batch is null ? other.Batch is null : other.Batch is not null && Batch.SequenceEqual(other.Batch)) &&
        LegacyAdmissionJson.SharedBatchesEqual(SharedBatches, other.SharedBatches);
    public override int GetHashCode() => HashCode.Combine(HashCode.Combine(Version, TransitionId, FenceId, ScopeRoot, RootIdentity),
        HashCode.Combine(PriorLedgerSha256, BridgeId, Owner, Attempt, Batch?.Length ?? 0));
}
public sealed record LegacyResourceReference(string ClaimId, string ResourceKind, string ResourceIdentity, long FencingToken);
public sealed record LegacyAttemptSnapshot(LegacyAttemptKey Attempt, LegacyBridgeOwner Owner, string OperationId,
    string DurablePhase, LegacyResourceReference[] Resources, string? ProcessClaimId, LegacyBridgeProcess? Process,
    string ResumeState, bool? ParentExited, int? ExitCode, bool? JobEmpty);
public sealed record LegacyBridgeBootstrap(int ProtocolVersion, string Role, Guid BridgeId, string ScopeRoot,
    string RootIdentity, LegacyBridgeOwner Owner, string Endpoint, LegacyBridgeProcess TrustedPeer,
    LegacyAttemptKey Attempt, string LaunchKey,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LegacyRootEnrollment? Enrollment = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public LegacyBatchMember[]? Batch { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public LegacySharedBatch[]? SharedBatches { get; init; }
}
public sealed record LegacyBridgeMarker(int ProtocolVersion, Guid BridgeId, string ScopeRoot, string RootIdentity,
    LegacyBridgeOwner Owner, LegacyAttemptKey Attempt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LegacyRootEnrollment? Enrollment = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public LegacyBatchMember[]? Batch { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public LegacySharedBatch[]? SharedBatches { get; init; }
}
public sealed record LegacyBridgeAcknowledgement(int ProtocolVersion, Guid BridgeId, string ScopeRoot,
    string RootIdentity, string MonitorEpoch);
public sealed record LegacyAdmissionRequest(int ProtocolVersion, string Name, string Nonce, Guid BridgeId,
    LegacyBridgeOwner Owner, string MonitorEpoch, LegacyAttemptKey Attempt, LaunchItem? Plan = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public LaunchItem[]? Plans { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public LegacySharedProjectJoin? SharedProjectJoin { get; init; }
}
public sealed record LegacyAdmissionResponse(int ProtocolVersion, string Nonce, LegacyAttemptSnapshot? Snapshot, string? Error)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public LegacyAttemptSnapshot[]? Snapshots { get; init; }
}

// Preserve the original Store.Json plan bytes, including property order, casing and enum conversion.
// In particular, computing a Host plan identity must never initialize Store.Root.
public static class LaunchPlanDigest
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false, Converters = { new JsonStringEnumConverter() } };
    public static byte[] Bytes(LaunchItem plan) => JsonSerializer.SerializeToUtf8Bytes(plan, Json);
    public static string Compute(LaunchItem plan) => Convert.ToHexString(SHA256.HashData(Bytes(plan)));
    public static LaunchItem Freeze(LaunchItem plan) => JsonSerializer.Deserialize<LaunchItem>(Bytes(plan), Json)!;
}

// Private .NET 8 protocol only. Existing legacy JSON options remain unchanged.
public static class LegacyAdmissionJson
{
    public const int ProtocolVersion = 1;
    public const int MaxBytes = 64 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions Json = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(info =>
        {
            if (info.Type.Namespace == typeof(LegacyAdmissionRequest).Namespace && info.Type.Name.StartsWith("Legacy", StringComparison.Ordinal))
                foreach (var property in info.Properties)
                    property.IsRequired = !((info.Type == typeof(LegacyBridgeBootstrap) || info.Type == typeof(LegacyBridgeMarker)) &&
                        property.Name is "enrollment" or "batch" or "sharedBatches" || info.Type == typeof(LegacyRootEnrollment) && property.Name is "batch" or "sharedBatches" ||
                        info.Type == typeof(LegacyAdmissionRequest) && property.Name is "plans" or "sharedProjectJoin" ||
                        info.Type == typeof(LegacyAdmissionResponse) && property.Name == "snapshots");
        });
        return new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            MaxDepth = 32, TypeInfoResolver = resolver };
    }

    public static byte[] Bytes<T>(T value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        if (bytes.Length is < 1 or > MaxBytes) throw new InvalidDataException("InvalidContract");
        return bytes;
    }

    public static T Read<T>(byte[] bytes)
    {
        if (bytes.Length is < 1 or > MaxBytes) throw new InvalidDataException("InvalidContract");
        _ = Utf8.GetCharCount(bytes);
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
        CheckKeys(document.RootElement);
        return JsonSerializer.Deserialize<T>(bytes, Json) ?? throw new InvalidDataException("InvalidContract");
    }

    private static void CheckKeys(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!keys.Add(property.Name)) throw new InvalidDataException("InvalidContract");
                CheckKeys(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array) foreach (var item in value.EnumerateArray()) CheckKeys(item);
    }

    public static bool Uuid(string? value) => Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty && id.ToString("D") == value;
    public static bool Digest(string? value, bool upper = false) => value is { Length: 64 } &&
        value.All(c => c is >= '0' and <= '9' || (upper ? c is >= 'A' and <= 'F' : c is >= 'a' and <= 'f'));
    public static bool ValidOwner(LegacyBridgeOwner? owner) => owner is not null && Uuid(owner.RootId) && Uuid(owner.RestoreGeneration) &&
        Uuid(owner.OwnerId) && Uuid(owner.OwnerEpoch) && Uuid(owner.HostAuthorityId) && Uuid(owner.AuthorityEpoch) &&
        Uuid(owner.RootClaimId) && owner.UserSid is { Length: > 0 and <= 512 };
    public static bool ValidAttempt(LegacyAttemptKey? attempt) => attempt is not null && attempt.AttemptId != Guid.Empty && Digest(attempt.PlanDigest, true);
    public static bool ValidEpoch(string? epoch) => Guid.TryParseExact(epoch, "N", out var id) && id != Guid.Empty && id.ToString("N") == epoch;
    public static bool ValidNonce(string? nonce) => nonce is { Length: 64 } && Digest(nonce);
    public static bool ValidProcess(LegacyBridgeProcess? process) => process is { Pid: > 0 } &&
        Digest(process.ExecutableDigest) && Uuid(process.BootIdentity) && process.UserSid is { Length: > 0 and <= 512 } &&
        long.TryParse(process.CreationFileTime, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var created) && created > 0 &&
        ulong.TryParse(process.LogonSessionId, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _) &&
        DateTimeOffset.TryParse(process.StartedAt, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _);
    public static bool ValidEnrollment(LegacyRootEnrollment? enrollment) => enrollment is { Version: 1 } &&
        enrollment.TransitionId != Guid.Empty && enrollment.FenceId != Guid.Empty && enrollment.BridgeId != Guid.Empty &&
        enrollment.ScopeRoot is { Length: > 0 and <= 32768 } && enrollment.RootIdentity is { Length: > 0 and <= 1024 } &&
        ValidProcess(enrollment.PriorMonitor) && ValidEpoch(enrollment.PriorMonitorEpoch) && Digest(enrollment.PriorLedgerSha256) &&
        ValidOwner(enrollment.Owner) && enrollment.PriorMonitor.UserSid == enrollment.Owner.UserSid && ValidAttempt(enrollment.Attempt) &&
        (enrollment.Batch is null || ValidBatch(enrollment.Batch, enrollment.Attempt)) &&
        (enrollment.SharedBatches is null || ValidSharedBatches(enrollment.Batch, enrollment.SharedBatches, enrollment.Attempt));
    public static bool ValidBatch(LegacyBatchMember[]? batch, LegacyAttemptKey primary) => batch is { Length: >= 2 and <= ResourcePolicy.MaxConcurrentAgents } &&
        batch.All(member => member is not null && ValidAttempt(member.Attempt) && Digest(member.ExecutableDigest)) &&
        batch.Select(member => member.Attempt.AttemptId).Distinct().Count() == batch.Length &&
        batch.Select(member => member.Attempt.PlanDigest).Distinct(StringComparer.Ordinal).Count() == batch.Length &&
        batch.Any(member => member.Attempt == primary);
    public static bool ValidSharedProjectJoin(LegacySharedProjectJoin? join) => join is not null && join.HolderBatchId != Guid.Empty &&
        join.Project is { ResourceKind: "project", FencingToken: > 0, ResourceIdentity.Length: > 0 and <= 1024 } project && Uuid(project.ClaimId);
    public static bool SharedBatchesEqual(LegacySharedBatch[]? left, LegacySharedBatch[]? right) => left is null ? right is null :
        right is not null && left.Length == right.Length && left.Zip(right).All(pair => pair.First is not null && pair.Second is not null &&
            pair.First.BatchId == pair.Second.BatchId && pair.First.HolderBatchId == pair.Second.HolderBatchId &&
            pair.First.Members is not null && pair.Second.Members is not null && pair.First.Members.SequenceEqual(pair.Second.Members));
    public static LegacySharedBatch[]? FreezeSharedBatches(LegacySharedBatch[]? batches) =>
        batches?.Select(batch => batch with { Members = batch.Members.ToArray() }).ToArray();
    public static bool ValidSharedBatches(LegacyBatchMember[]? primary, LegacySharedBatch[]? batches, LegacyAttemptKey attempt)
    {
        if (!ValidBatch(primary, attempt) || batches is not { Length: > 0 and <= ResourcePolicy.MaxConcurrentAgents } ||
            batches.Any(batch => batch is null || batch.BatchId == Guid.Empty || batch.HolderBatchId == Guid.Empty || batch.BatchId == batch.HolderBatchId ||
                batch.Members is not { Length: >= 2 } || batch.Members[0] is null || !ValidBatch(batch.Members, batch.Members[0].Attempt))) return false;
        var members = primary!.Concat(batches.SelectMany(batch => batch.Members)).ToArray();
        var ids = batches.Select(batch => batch.BatchId).Append(batches[0].HolderBatchId).ToArray();
        return members.Length <= ResourcePolicy.MaxConcurrentAgents && batches.All(batch => batch.HolderBatchId == batches[0].HolderBatchId) &&
            ids.Distinct().Count() == ids.Length && members.All(member => !ids.Contains(member.Attempt.AttemptId)) &&
            members.Select(member => member.Attempt.AttemptId).Distinct().Count() == members.Length &&
            members.Select(member => member.Attempt.PlanDigest).Distinct(StringComparer.Ordinal).Count() == members.Length;
    }
    public static bool ValidBootstrapEnrollment(LegacyBridgeBootstrap bootstrap) => bootstrap.ProtocolVersion switch
    {
        5 => bootstrap.Enrollment is null && ValidSharedBatches(bootstrap.Batch, bootstrap.SharedBatches, bootstrap.Attempt),
        6 => bootstrap.Enrollment is { Batch: not null, SharedBatches: not null } enrollment && bootstrap.Batch is not null &&
            ValidSharedBatches(bootstrap.Batch, bootstrap.SharedBatches, bootstrap.Attempt) && ValidEnrollment(enrollment) &&
            enrollment.Batch.SequenceEqual(bootstrap.Batch) && SharedBatchesEqual(enrollment.SharedBatches, bootstrap.SharedBatches) &&
            EnrollmentMatchesBootstrap(bootstrap, enrollment),
        3 => bootstrap.SharedBatches is null && bootstrap.Enrollment is null && ValidBatch(bootstrap.Batch, bootstrap.Attempt),
        4 => bootstrap.SharedBatches is null && bootstrap.Enrollment is { Batch: not null, SharedBatches: null } enrollment && bootstrap.Batch is not null &&
            ValidBatch(bootstrap.Batch, bootstrap.Attempt) && ValidEnrollment(enrollment) &&
            enrollment.Batch.SequenceEqual(bootstrap.Batch) && EnrollmentMatchesBootstrap(bootstrap, enrollment),
        _ => bootstrap.SharedBatches is null && bootstrap.Batch is null && (bootstrap.ProtocolVersion == 1 ? bootstrap.Enrollment is null
            : bootstrap.ProtocolVersion == 2 && bootstrap.Enrollment is { Batch: null, SharedBatches: null } enrollment &&
              ValidEnrollment(enrollment) && EnrollmentMatchesBootstrap(bootstrap, enrollment)),
    };

    private static bool EnrollmentMatchesBootstrap(LegacyBridgeBootstrap bootstrap, LegacyRootEnrollment enrollment) =>
        enrollment.BridgeId == bootstrap.BridgeId && enrollment.ScopeRoot == bootstrap.ScopeRoot &&
        enrollment.RootIdentity == bootstrap.RootIdentity && enrollment.Owner == bootstrap.Owner &&
        enrollment.Attempt == bootstrap.Attempt;

    public static void RequirePlan(LaunchItem? plan)
    {
        if (plan is null || plan.Id == Guid.Empty || plan.BatchId == Guid.Empty || plan.Kind != "agent" ||
            plan.PoolId is not null || plan.RemoteExecution is not null || plan.RetryOf is not null || plan.SourceSlotId is not null ||
            plan.Command is not { Adapter: "exe", Arguments: not null } ||
            plan.Command.Arguments.Any(argument => argument is null || argument.Contains('\0')) || plan.Workspace is null ||
            string.IsNullOrWhiteSpace(plan.Cwd) || string.IsNullOrWhiteSpace(plan.Command.Executable) ||
            plan.Budget != 0 || plan.PlanningBytes != 0 || plan.ResourceMode != ResourcePolicy.UnlimitedMode)
            throw new InvalidDataException("InvalidInput");
    }
}
