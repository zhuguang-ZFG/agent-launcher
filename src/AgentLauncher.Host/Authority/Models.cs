using System.Text.Json;
using System.Text.Json.Serialization;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Authority;

internal sealed record ProcessIdentity(int Pid, string StartedAt, string ExecutableDigest);
internal sealed record ProcessEvidence(
    ProcessIdentity Identity, string CreationFileTime, string UserSid, string LogonSessionId, string BootIdentity);
internal sealed record DataRootIdentity(
    int SchemaVersion, string RootId, string CanonicalPath, string VolumeIdentity, string RealPathIdentity);
internal sealed record HostAuthorityDescriptor(
    string AuthorityId, string MachineIdentity, string AuthorityEpoch, string BootIdentity,
    ProcessIdentity CoordinatorProcessIdentity, string CoordinationStoreIdentity,
    long ResourceNamespaceVersion, int ProtocolVersion, string Endpoint, string State);
internal sealed record RootOwnerBinding(
    string RootId, string RestoreGeneration, string OwnerId, string OwnerEpoch, string UserSid,
    string HostAuthorityId, string AuthorityEpoch, string RootClaimId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OwnerLogonSessionId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ProductVersion = null);

// Client evidence is bound to the authenticated pipe peer and the root's
// durable physical identity. The service reopens the root read-only to verify
// that identity, then records only coordination metadata.
internal sealed record RootAdmissionRequest(RootOwnerBinding Owner, string RootPath, string PhysicalIdentity,
    string LockIdentity, string OperationId);
internal sealed record RootAdmissionOutcome(RootOwnerBinding Owner, string RecordDigest);

internal sealed record RootOwnerProcessBinding(RootOwnerBinding Owner, ProcessEvidence Process);
internal sealed record OwnerDescriptor(
    string OwnerId, DataRootIdentity DataRoot, string UserSid, string LogonSessionId,
    string BootIdentity, ProcessIdentity ProcessIdentity, string OwnerEpoch, string RestoreGeneration,
    string HostAuthorityId, string AuthorityEpoch, string HostClaimId, int ProtocolVersion,
    string ProductVersion, string Endpoint, string State);

internal static class AuthorityJson
{
    internal const int MaxBytes = 65_536;
    internal static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        MaxDepth = 32,
    };

    internal static T Read<T>(byte[] bytes)
    {
        if (bytes.Length > MaxBytes) throw new ContractError("FrameTooLarge");
        return Read<T>(WireJson.Parse(bytes));
    }

    internal static T Read<T>(JsonElement payload)
    {
        try
        {
            return payload.Deserialize<T>(Options) ?? throw new ContractError("InvalidContract");
        }
        catch (JsonException) { throw new ContractError("InvalidContract"); }
    }

    internal static byte[] Bytes<T>(T value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Options);
        if (bytes.Length > MaxBytes) throw new ContractError("FrameTooLarge");
        return bytes;
    }

    internal static void Validate<T>(ContractRegistry registry, string schema, T value) =>
        registry.Validate(schema, WireJson.Parse(Bytes(value)));
}
