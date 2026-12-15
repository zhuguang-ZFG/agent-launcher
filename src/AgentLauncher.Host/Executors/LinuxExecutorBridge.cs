using System.Globalization;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Executors;

internal sealed record ExecutorAuthorityBinding(
    string RootId, string RestoreGeneration, string AuthorityId, string AuthorityEpoch, string FencingToken);

internal sealed record ExecutorRunBinding(
    ImmutableReference ExecutorProfileRef, string ParentOperationId, string RemoteRunId,
    string ExecutorBootId, string ProcessClaimId, ExecutorAuthorityBinding AuthorityBinding,
    ImmutableReference InputManifestRef,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ImmutableReference? OutputManifestRef = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ImmutableReference? ExecutorReceiptRef = null);

internal sealed record LinuxExecutorIdentity(
    string HostId, string BootId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DistributionId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? WslVersion,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SshHostKeyDigest,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SshHostPublicKey,
    string UserId);

internal sealed record LinuxFilesystemFacts(string Identity, bool CaseSensitive, bool Symlinks, bool UnixModes, long FreeBytes);

internal sealed record LinuxExecutorInspectFacts(
    string AgentProtocolVersion,
    LinuxExecutorInspectIdentity Identity,
    LinuxFilesystemFacts Filesystem,
    string[] Capabilities);

internal sealed record LinuxExecutorInspectIdentity(
    string? HostId, string? BootId, string? DistributionId, string? UserId);

internal sealed record LinuxBuildExecutorProfile(
    string Id, int Revision, string Kind, LinuxExecutorIdentity Identity,
    string AgentProtocolVersion, string AgentBinaryDigest,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CredentialRef,
    string RemoteRoot, LinuxFilesystemFacts Filesystem,
    ImmutableReference EnvironmentRef, ImmutableReference NetworkPolicyRef,
    string[] SupportedFamilies);

/// <summary>
/// Host-side dispatch gate for Linux executor runs (E19-A). Pure validation:
/// shapes are enforced by the frozen contracts registry, the binding's
/// authority epoch is rechecked against the live descriptor, and fencing is
/// compared with the caller's current claim token before any dispatch.
/// Errors reuse HostAuthority vocabulary: OwnerEpochStale for authority/epoch
/// drift, OperationConflict for fencing mismatch.
/// </summary>
/// <summary>
/// Resolves an executor profile credential reference (S02) to SSH
/// connection options. The production implementation lands with the S02
/// credential store; until then the bridge only carries the seam so callers
/// never invent their own resolution path.
/// </summary>
internal interface IExecutorCredentialResolver
{
    ExecutorSshConnection Resolve(string credentialRef);
}

internal sealed record ExecutorSshConnection(string Destination, int? Port, string? IdentityFile);

internal static class LinuxExecutorBridge
{
    /// <summary>
    /// Validates the unwrapped InspectFacts returned by executor.session.invoke
    /// and binds stable identity/filesystem semantics to the sealed profile.
    /// Free capacity is validated as a fact but intentionally not compared.
    /// </summary>
    internal static void ValidateConnectedExecutorIdentity(LinuxBuildExecutorProfile profile, JsonElement receipt)
    {
        var facts = ParseInspectFacts(receipt);
        if (facts.AgentProtocolVersion != "1" || facts.AgentProtocolVersion != profile.AgentProtocolVersion)
            throw new ContractError("UnsupportedAgentProtocol", "connected executor helper protocol does not match the sealed profile");

        RequireInspectIdentity(profile.Identity.HostId, facts.Identity.HostId, "hostId");
        RequireInspectIdentity(profile.Identity.BootId, facts.Identity.BootId, "bootId");
        RequireInspectIdentity(profile.Identity.UserId, facts.Identity.UserId, "userId");
        var expectedDistribution = profile.Identity.DistributionId;
        var actualDistribution = facts.Identity.DistributionId;
        if (expectedDistribution is not null || actualDistribution is not null)
            RequireInspectIdentity(expectedDistribution, actualDistribution, "distributionId");

        var expectedFs = profile.Filesystem;
        var actualFs = facts.Filesystem;
        if (!string.Equals(expectedFs.Identity, actualFs.Identity, StringComparison.Ordinal)
            || expectedFs.CaseSensitive != actualFs.CaseSensitive
            || expectedFs.Symlinks != actualFs.Symlinks
            || expectedFs.UnixModes != actualFs.UnixModes)
            throw new ContractError("FilesystemSemanticsUnsupported", "connected executor filesystem does not match the sealed profile");
    }

    private static LinuxExecutorInspectFacts ParseInspectFacts(JsonElement receipt)
    {
        if (receipt.ValueKind != JsonValueKind.Object)
            throw new ContractError("InvalidContract", "executor inspect reply must be an object");
        RequireKeys(receipt, "agentProtocolVersion", "identity", "filesystem", "capabilities");
        var protocol = RequiredString(receipt, "agentProtocolVersion", "inspect.agentProtocolVersion");

        var identity = receipt.GetProperty("identity");
        if (identity.ValueKind != JsonValueKind.Object)
            throw new ContractError("InvalidContract", "inspect.identity must be an object");
        RequireKeys(identity, "hostId", "bootId", "userId", "distributionId");
        var hostId = IdentityString(identity, "hostId");
        var bootId = IdentityString(identity, "bootId");
        var userId = IdentityString(identity, "userId");
        var distributionId = OptionalString(identity, "distributionId", "inspect.identity.distributionId");

        var filesystem = receipt.GetProperty("filesystem");
        if (filesystem.ValueKind != JsonValueKind.Object)
            throw new ContractError("InvalidContract", "inspect.filesystem must be an object");
        RequireKeys(filesystem, "identity", "caseSensitive", "symlinks", "unixModes", "freeBytes");
        var fsIdentity = RequiredString(filesystem, "identity", "inspect.filesystem.identity");
        var caseSensitive = RequiredBoolean(filesystem, "caseSensitive", "inspect.filesystem.caseSensitive");
        var symlinks = RequiredBoolean(filesystem, "symlinks", "inspect.filesystem.symlinks");
        var unixModes = RequiredBoolean(filesystem, "unixModes", "inspect.filesystem.unixModes");
        var freeBytesElement = filesystem.GetProperty("freeBytes");
        if (freeBytesElement.ValueKind != JsonValueKind.Number
            || !freeBytesElement.TryGetInt64(out var freeBytes) || freeBytes < 0)
            throw new ContractError("InvalidContract", "inspect.filesystem.freeBytes must be a non-negative integer");

        var capabilitiesElement = receipt.GetProperty("capabilities");
        if (capabilitiesElement.ValueKind != JsonValueKind.Array)
            throw new ContractError("InvalidContract", "inspect.capabilities must be an array");
        var capabilities = new List<string>();
        foreach (var capability in capabilitiesElement.EnumerateArray())
        {
            if (capability.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(capability.GetString()))
                throw new ContractError("InvalidContract", "inspect.capabilities entries must be non-empty strings");
            capabilities.Add(capability.GetString()!);
        }

        return new LinuxExecutorInspectFacts(protocol,
            new LinuxExecutorInspectIdentity(hostId, bootId, distributionId, userId),
            new LinuxFilesystemFacts(fsIdentity, caseSensitive, symlinks, unixModes, freeBytes),
            capabilities.ToArray());
    }

    private static void RequireKeys(JsonElement value, params string[] allowed)
    {
        var set = new HashSet<string>(allowed, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!set.Contains(property.Name) || !seen.Add(property.Name))
                throw new ContractError("InvalidContract", $"executor inspect reply has an unknown or duplicate field {property.Name}");
        foreach (var key in allowed)
            if (!seen.Contains(key) && !(key == "distributionId"))
                throw new ContractError("InvalidContract", $"executor inspect reply is missing {key}");
    }

    private static string RequiredString(JsonElement value, string key, string name)
    {
        if (!value.TryGetProperty(key, out var property) || property.ValueKind != JsonValueKind.String
            || string.IsNullOrEmpty(property.GetString()) || property.GetString()!.Contains('\0'))
            throw new ContractError("InvalidContract", $"{name} must be a non-empty string");
        return property.GetString()!;
    }

    private static string? IdentityString(JsonElement value, string key)
    {
        if (!value.TryGetProperty(key, out var property) || property.ValueKind != JsonValueKind.String)
            return null;
        var result = property.GetString();
        return string.IsNullOrEmpty(result) || result!.Contains('\0') ? null : result;
    }

    private static string? OptionalString(JsonElement value, string key, string name)
    {
        if (!value.TryGetProperty(key, out var property)) return null;
        if (property.ValueKind != JsonValueKind.String || property.GetString()!.Contains('\0'))
            throw new ContractError("InvalidContract", $"{name} must be a string when present");
        return property.GetString();
    }

    private static bool RequiredBoolean(JsonElement value, string key, string name)
    {
        if (!value.TryGetProperty(key, out var property)
            || property.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ContractError("InvalidContract", $"{name} must be a boolean");
        return property.GetBoolean();
    }

    private static void RequireInspectIdentity(string? expected, string? actual, string field)
    {
        if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(actual) || expected != actual)
            throw new ContractError("ExecutorIdentityMismatch", $"connected executor {field} does not match the sealed profile");
    }

    /// <summary>
    /// Dispatch assertion against live authority state: the binding epoch
    /// must equal the current descriptor epoch and its fencing token must
    /// equal the live claim token. Delegates shape checks to
    /// ValidateRunBindingForDispatch with the token rendered invariantly.
    /// </summary>
    internal static ExecutorRunBinding AssertDispatchable(
        ExecutorRunBinding binding, ContractRegistry registry, HostAuthorityDescriptor descriptor, long liveFencingToken)
    {
        var expected = liveFencingToken.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return ValidateRunBindingForDispatch(binding, registry, descriptor, expected);
    }
    internal static ExecutorRunBinding ValidateRunBindingForDispatch(
        ExecutorRunBinding binding, ContractRegistry registry, HostAuthorityDescriptor descriptor, string expectedFencingToken)
    {
        AuthorityJson.Validate(registry, "ExecutorRunBinding", binding);
        RequireField(binding.ParentOperationId, "parentOperationId");
        RequireField(binding.RemoteRunId, "remoteRunId");
        RequireField(binding.ExecutorBootId, "executorBootId");
        RequireField(binding.ProcessClaimId, "processClaimId");
        RequireField(binding.AuthorityBinding.RootId, "authorityBinding.rootId");
        RequireField(binding.AuthorityBinding.RestoreGeneration, "authorityBinding.restoreGeneration");
        RequireField(binding.AuthorityBinding.AuthorityId, "authorityBinding.authorityId");
        RequireField(binding.AuthorityBinding.AuthorityEpoch, "authorityBinding.authorityEpoch");
        RequireField(binding.AuthorityBinding.FencingToken, "authorityBinding.fencingToken");
        if (binding.AuthorityBinding.AuthorityId != descriptor.AuthorityId
            || binding.AuthorityBinding.AuthorityEpoch != descriptor.AuthorityEpoch)
            throw new ContractError("OwnerEpochStale");
        if (expectedFencingToken.Length == 0)
            throw new ContractError("InvalidContract", "expectedFencingToken must be non-empty");
        if (binding.AuthorityBinding.FencingToken != expectedFencingToken)
            throw new ContractError("OperationConflict");
        return binding;
    }

    internal static LinuxBuildExecutorProfile ValidateLinuxProfile(LinuxBuildExecutorProfile profile, ContractRegistry registry)
    {
        AuthorityJson.Validate(registry, "LinuxBuildExecutorProfile", profile);
        if (profile.AgentBinaryDigest.Length != 64 || !profile.AgentBinaryDigest.All(Uri.IsHexDigit))
            throw new ContractError("InvalidContract", "agentBinaryDigest must be 64 hex characters");
        if (profile.Kind == "linux-connector"
            && (profile.Identity.SshHostKeyDigest is null || profile.Identity.SshHostPublicKey is null))
            throw new ContractError("InvalidContract", "linux-connector profile requires a pinned SSH host key");
        if (profile.Kind == "wsl2"
            && (profile.Identity.SshHostKeyDigest is not null || profile.Identity.SshHostPublicKey is not null))
            throw new ContractError("InvalidContract", "wsl2 profile must not contain SSH host key pins");
        if (profile.Kind == "linux-connector") ValidateSshHostKeyPin(profile.Identity.SshHostKeyDigest!, profile.Identity.SshHostPublicKey!);
        return profile;
    }

    internal static void ValidateSshHostKeyPin(string digest, string publicKey)
    {
        try
        {
            var fields = publicKey.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != 2 || fields[0].Any(char.IsControl) || fields[1].Any(char.IsControl)) throw new FormatException();
            var blob = Convert.FromBase64String(fields[1]);
            if (blob.Length == 0 || Convert.ToBase64String(blob) != fields[1]) throw new FormatException();
            if (blob.Length < 5) throw new FormatException();
            var algorithmLength = BinaryPrimitives.ReadUInt32BigEndian(blob.AsSpan(0, 4));
            if (algorithmLength == 0 || algorithmLength > (uint)(blob.Length - 4)
                || Encoding.ASCII.GetString(blob, 4, checked((int)algorithmLength)) != fields[0]) throw new FormatException();
            if (fields[0] == "ssh-ed25519" && (blob.Length - 4 - checked((int)algorithmLength) != 36
                || BinaryPrimitives.ReadUInt32BigEndian(blob.AsSpan(4 + checked((int)algorithmLength), 4)) != 32)) throw new FormatException();
            var actual = "SHA256:" + Convert.ToBase64String(SHA256.HashData(blob)).TrimEnd('=');
            if (!string.Equals(actual, digest, StringComparison.Ordinal)) throw new FormatException();
        }
        catch (FormatException)
        {
            throw new ContractError("InvalidContract", "SSH host key pin is invalid");
        }
    }

    /// <summary>
    /// Verifies sealed profile bytes against an immutable ref before any dispatch
    /// exchange. Digest is computed over canonicalized JSON bytes (same shape as
    /// TS sealLinuxProfile/canonicalDigest) and compared case-sensitively to the
    /// expected lowercase-hex digest. Revision must match the ref version.
    /// </summary>
    private static readonly JsonSerializerOptions SealedProfileReadOptions = new(AuthorityJson.Options)
    {
        RespectRequiredConstructorParameters = false,
    };

    internal static LinuxBuildExecutorProfile VerifySealedProfileBytes(
        byte[] sealedBytes, ImmutableReference expectedRef, ContractRegistry registry)
    {
        if (sealedBytes is null) throw new ContractError("InvalidContract", "sealed profile bytes are required");
        if (expectedRef is null) throw new ContractError("InvalidContract", "executor profile ref is required");
        RequireDigest(expectedRef.Digest);

        JsonElement parsed;
        try { parsed = WireJson.Parse(sealedBytes); }
        catch (ContractError error) when (error.Code is "InvalidJson" or "FrameTooLarge" or "FrameTooDeep" or "DuplicateJsonKey")
        {
            throw new ContractError("InvalidContract", "sealed executor profile is not valid canonical JSON");
        }
        var actualDigest = WireJson.Hash(WireJson.CanonicalizeValue(parsed));
        if (!string.Equals(actualDigest, expectedRef.Digest, StringComparison.Ordinal))
            throw new ContractError("AttachmentInvalid", "executor profile digest mismatch");

        LinuxBuildExecutorProfile profile;
        try
        {
            profile = parsed.Deserialize<LinuxBuildExecutorProfile>(SealedProfileReadOptions)
                ?? throw new ContractError("InvalidContract");
        }
        catch (JsonException)
        {
            throw new ContractError("InvalidContract", "sealed executor profile could not be parsed");
        }
        if (profile is null) throw new ContractError("InvalidContract", "sealed executor profile could not be parsed");
        if (!int.TryParse(expectedRef.Version, NumberStyles.None, CultureInfo.InvariantCulture, out var expectedRevision)
            || profile.Revision != expectedRevision)
            throw new ContractError("AttachmentInvalid", "executor profile revision mismatch");
        return ValidateLinuxProfile(profile, registry);
    }

    private static void RequireDigest(string digest)
    {
        if (digest is null || digest.Length != 64)
            throw new ContractError("InvalidContract", "executor profile digest must be 64 lowercase hex characters");
        for (var i = 0; i < digest.Length; i++)
        {
            var c = digest[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                throw new ContractError("InvalidContract", "executor profile digest must be 64 lowercase hex characters");
        }
    }

    private static void RequireField(string value, string name)
    {
        if (value.Length == 0) throw new ContractError("InvalidContract", $"{name} must be non-empty");
    }
}
