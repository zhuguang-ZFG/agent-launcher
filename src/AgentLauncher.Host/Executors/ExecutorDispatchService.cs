using System.Text.Json;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Credentials;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Executors;

/// <summary>Composes the Host-owned trust checks and credential resolution for dispatch.</summary>
internal sealed record ExecutorDispatchRequest(ExecutorRunBinding Binding, string Executable, string[] Args, int? TimeoutMs = null);
internal sealed record ExecutorDispatchResult(string Status, int? ExitCode, bool TimedOut);

internal sealed class ExecutorDispatchService(
    ContractRegistry registry,
    string contentDirectory,
    ExecutorInstallation installation,
    HostCredentialService credentials,
    Func<object, Task<JsonElement>> exchange,
    Func<HostAuthorityDescriptor> descriptorProvider,
    Func<string, long> fencingTokenForClaim)
{
    internal async Task<ExecutorDispatchResult> DispatchAsync(ExecutorDispatchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Loading verifies the sealed record, blob digest and profile schema before any exchange.
        var profile = SealedProfileStore.LoadVerifiedProfile(contentDirectory,
            request.Binding.ExecutorProfileRef, registry);
        var liveDescriptor = descriptorProvider();
        var fencingToken = fencingTokenForClaim(request.Binding.ProcessClaimId);
        var resolved = await LinuxExecutorDispatch.DispatchAsync(
            command => exchange(new { name = "executor.internal", request = command }), registry, liveDescriptor,
            fencingToken, profile, request.Binding, installation, new HostCredentialSshResolver(credentials),
            request.Executable, request.Args, TimeSpan.FromMilliseconds(request.TimeoutMs ?? 30_000)).ConfigureAwait(false);

        var status = resolved.Final.Text("status") ??
            throw new ContractError("InvalidContract", "executor status reply has no status");
        int? exitCode = resolved.Final.Field("exitCode").ValueKind == JsonValueKind.Number &&
            resolved.Final.Field("exitCode").TryGetInt32(out var code) ? code : null;
        return new ExecutorDispatchResult(status, exitCode, resolved.TimedOut);
    }
}
