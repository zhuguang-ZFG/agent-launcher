using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Executors;

/// <summary>
/// Per-node helper installation paths. The Host's S02 layer resolves the SSH
/// credential; this record only carries the fixed runtime/helper/manifest
/// locations chosen at install time.
/// </summary>
internal sealed record ExecutorInstallation(
    string NodeCommand, string HelperMainPath, string ManifestPath,
    string? NodeSha256 = null, string? HelperSha256 = null, string? ManifestSha256 = null);

/// <summary>
/// JSON shape for executor.session.open. Null optional fields are omitted so
/// the workspace's local/SSH validators see disjoint key sets.
/// </summary>
internal sealed record ExecutorControlConnection(
    string Kind,
    string NodeCommand,
    string HelperMainPath,
    string ManifestPath,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Destination = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Port = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? IdentityFile = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NodeSha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? HelperSha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ManifestSha256 = null);

internal sealed record LinuxExecutorDispatchResult(JsonElement Final, bool TimedOut);

internal sealed class LinuxExecutorControlSession : IAsyncDisposable
{
    private readonly Func<object, Task<JsonElement>> exchange;
    private readonly string remoteRoot;
    private string? sessionId;

    internal LinuxExecutorControlSession(Func<object, Task<JsonElement>> exchange, string remoteRoot)
    {
        this.exchange = exchange;
        this.remoteRoot = remoteRoot;
    }

    internal async Task OpenAsync(ExecutorControlConnection connection)
    {
        if (sessionId is not null) throw new ContractError("OperationConflict", "executor session already open");
        var result = await exchange(new { name = "executor.session.open", connection }).ConfigureAwait(false);
        if (result.ValueKind != JsonValueKind.Object
            || !result.TryGetProperty("sessionId", out var id)
            || id.GetString() is not { Length: > 0 } value)
            throw new ContractError("InvalidContract", "executor session reply has no sessionId");
        sessionId = value;
    }

    internal async Task<JsonElement> InvokeAsync(string method, object parameters)
    {
        if (sessionId is null) throw new ContractError("InvalidContract", "executor session is not open");
        return await exchange(new
        {
            name = "executor.session.invoke",
            sessionId,
            method,
            @params = parameters,
        }).ConfigureAwait(false);
    }

    internal Task<JsonElement> PrepareAsync(ExecutorRunBinding binding, string executable, string[] args) =>
        InvokeAsync("prepare", new
        {
            remoteRoot,
            remoteRunId = binding.RemoteRunId,
            executable,
            args,
            authority = binding.AuthorityBinding,
        });

    internal Task<JsonElement> InspectAsync() =>
        InvokeAsync("inspect", new { remoteRoot });

    internal Task<JsonElement> RunAsync(ExecutorRunBinding binding) =>
        InvokeAsync("run", new { remoteRoot, remoteRunId = binding.RemoteRunId });

    internal Task<JsonElement> StatusAsync(ExecutorRunBinding binding) =>
        InvokeAsync("status", new { remoteRoot, remoteRunId = binding.RemoteRunId });

    internal Task<JsonElement> CancelAsync(ExecutorRunBinding binding, int? timeoutMs = null) =>
        InvokeAsync("cancel", timeoutMs is null
            ? new { remoteRoot, remoteRunId = binding.RemoteRunId }
            : new { remoteRoot, remoteRunId = binding.RemoteRunId, timeoutMs });

    internal Task<JsonElement> ReadArtifactAsync(ExecutorRunBinding binding, string path) =>
        InvokeAsync("readArtifact", new { remoteRoot, remoteRunId = binding.RemoteRunId, path });

    internal async Task CloseAsync()
    {
        var id = sessionId;
        if (id is null) return;
        sessionId = null;
        await exchange(new { name = "executor.session.close", sessionId = id }).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        try { await CloseAsync().ConfigureAwait(false); }
        catch (ContractError) { /* Shutdown must not mask the primary dispatch error. */ }
    }
}

internal static class LinuxExecutorDispatch
{
    /// <summary>
    /// Resolves the control connection from the validated profile plus the
    /// installed helper paths. linux-connector requires an S02 credential
    /// reference; wsl2 uses the local transport branch.
    /// </summary>
    internal static ExecutorControlConnection BuildConnection(
        LinuxBuildExecutorProfile profile,
        ExecutorInstallation installation,
        IExecutorCredentialResolver resolver)
    {
        Require(installation.NodeCommand, "installation.nodeCommand");
        Require(installation.HelperMainPath, "installation.helperMainPath");
        Require(installation.ManifestPath, "installation.manifestPath");
        if (profile.Kind == "linux-connector")
        {
            if (profile.CredentialRef is not { Length: > 0 } credentialRef)
                throw new ContractError("InvalidContract", "linux-connector profile requires credentialRef");
            var ssh = resolver.Resolve(credentialRef);
            Require(ssh.Destination, "ssh.destination");
            if (!installation.NodeCommand.StartsWith('/')
                || !installation.HelperMainPath.StartsWith('/')
                || !installation.ManifestPath.StartsWith('/'))
                throw new ContractError("InvalidContract", "ssh installation paths must be absolute remote paths");
            var nodeSha256 = RequireDigest(installation.NodeSha256);
            var helperSha256 = RequireDigest(installation.HelperSha256);
            var manifestSha256 = RequireDigest(installation.ManifestSha256);
            return new ExecutorControlConnection(
                "ssh", installation.NodeCommand, installation.HelperMainPath, installation.ManifestPath,
                ssh.Destination, ssh.Port, ssh.IdentityFile, nodeSha256, helperSha256, manifestSha256);
        }
        if (profile.Kind == "wsl2")
        {
            return new ExecutorControlConnection(
                "local", installation.NodeCommand, installation.HelperMainPath, installation.ManifestPath);
        }
        throw new ContractError("InvalidContract", $"unsupported executor kind {profile.Kind}");
    }

    private static string RequireDigest(string? digest)
    {
        if (digest is null || digest.Length != 64 || digest.Any(character =>
                !((character >= '0' && character <= '9') || (character >= 'a' && character <= 'f'))))
            throw new ContractError("InvalidContract", "ssh installation digests must be 64 lowercase hex characters");
        return digest;
    }

    /// <summary>
    /// Production entry: verifies sealed profile bytes against the expected
    /// immutable ref (digest + revision) before any exchange, then delegates to
    /// the validated dispatch path.
    /// </summary>
    internal static Task<LinuxExecutorDispatchResult> DispatchAsync(
        Func<object, Task<JsonElement>> exchange,
        ContractRegistry registry,
        HostAuthorityDescriptor descriptor,
        long liveFencingToken,
        byte[] sealedProfileBytes,
        ImmutableReference profileRef,
        ExecutorRunBinding binding,
        ExecutorInstallation installation,
        IExecutorCredentialResolver resolver,
        string executable,
        string[] args,
        TimeSpan timeout,
        Func<DateTimeOffset>? now = null,
        Func<int, Task>? delay = null)
    {
        var profile = LinuxExecutorBridge.VerifySealedProfileBytes(sealedProfileBytes, profileRef, registry);
        return DispatchAsync(exchange, registry, descriptor, liveFencingToken, profile, binding,
            installation, resolver, executable, args, timeout, now, delay);
    }

    /// <summary>
    /// Validates the profile/binding against live authority state, opens one
    /// persistent helper session, prepares and runs, then polls status until a
    /// terminal state or the timeout. The session is always closed.
    /// </summary>
    internal static async Task<LinuxExecutorDispatchResult> DispatchAsync(
        Func<object, Task<JsonElement>> exchange,
        ContractRegistry registry,
        HostAuthorityDescriptor descriptor,
        long liveFencingToken,
        LinuxBuildExecutorProfile profile,
        ExecutorRunBinding binding,
        ExecutorInstallation installation,
        IExecutorCredentialResolver resolver,
        string executable,
        string[] args,
        TimeSpan timeout,
        Func<DateTimeOffset>? now = null,
        Func<int, Task>? delay = null)
    {
        LinuxExecutorBridge.ValidateLinuxProfile(profile, registry);
        LinuxExecutorBridge.AssertDispatchable(binding, registry, descriptor, liveFencingToken);
        // The ref id is the sealed content artifact, not profile.Id; the
        // revision is the profile revision and must match.
        if (binding.ExecutorProfileRef.Version != profile.Revision.ToString(CultureInfo.InvariantCulture))
            throw new ContractError("InvalidContract", "binding executor profile revision does not match the profile");
        if (binding.ExecutorBootId != profile.Identity.BootId)
            throw new ContractError("InvalidContract", "binding executor boot id does not match the profile");
        Require(executable, "executable");
        if (args is null) throw new ContractError("InvalidContract", "args must not be null");
        if (timeout <= TimeSpan.Zero) throw new ContractError("InvalidContract", "timeout must be positive");

        // Capture caller-owned mutable input before the first asynchronous
        // boundary so a concurrent caller cannot change the dispatched argv.
        var frozenArgs = args.ToArray();

        var connection = BuildConnection(profile, installation, resolver);
        Func<DateTimeOffset> clock = now ?? (() => DateTimeOffset.UtcNow);
        Func<int, Task> wait = delay ?? (milliseconds => Task.Delay(milliseconds));
        await using var session = new LinuxExecutorControlSession(exchange, profile.RemoteRoot);
        await session.OpenAsync(connection).ConfigureAwait(false);
        var inspect = await session.InspectAsync().ConfigureAwait(false);
        LinuxExecutorBridge.ValidateConnectedExecutorIdentity(profile, inspect);
        await session.PrepareAsync(binding, executable, frozenArgs).ConfigureAwait(false);
        await session.RunAsync(binding).ConfigureAwait(false);

        var deadline = clock() + timeout;
        while (true)
        {
            var status = await session.StatusAsync(binding).ConfigureAwait(false);
            if (status.ValueKind != JsonValueKind.Object
                || !status.TryGetProperty("status", out var state)
                || state.GetString() is not { Length: > 0 } terminal)
                throw new ContractError("InvalidContract", "executor status reply has no status");
            if (terminal is "succeeded" or "failed" or "cancelled") return new LinuxExecutorDispatchResult(status, false);
            if (clock() >= deadline) return new LinuxExecutorDispatchResult(status, true);
            await wait(250).ConfigureAwait(false);
        }
    }

    private static void Require(string value, string name)
    {
        if (string.IsNullOrEmpty(value) || value.Contains('\0'))
            throw new ContractError("InvalidContract", $"{name} must be a non-empty string");
    }
}
