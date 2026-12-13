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
    string UserId);

internal sealed record LinuxFilesystemFacts(string Identity, bool CaseSensitive, bool Symlinks, bool UnixModes, long FreeBytes);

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
        return profile;
    }

    private static void RequireField(string value, string name)
    {
        if (value.Length == 0) throw new ContractError("InvalidContract", $"{name} must be non-empty");
    }
}
