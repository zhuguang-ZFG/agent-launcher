using System.Globalization;
using System.Security.Cryptography;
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
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SshHostKeyDigest = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SshHostPublicKey = null,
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

    private sealed record ArtifactChunk(string Path, string RemoteRunId, int Offset, int Size,
        string Sha256, string ContentBase64, string ChunkSha256);

    internal async Task<ExecutorVerifiedOutput> ReadArtifactAsync(ExecutorRunBinding binding, string path,
        Action? assertLive = null, string? expectedSha256 = null)
    {
        // 384 KiB encodes to 512 KiB, leaving room in the workspace's 1 MiB frame.
        const int chunkSize = 384 * 1024;
        byte[]? bytes = null;
        string? sha256 = null;
        var offset = 0;
        do
        {
            assertLive?.Invoke();
            var result = await InvokeAsync("readArtifactChunk", new { remoteRoot, remoteRunId = binding.RemoteRunId, path, offset })
                .ConfigureAwait(false);
            assertLive?.Invoke();
            var chunk = AuthorityJson.Read<ArtifactChunk>(result);
            if (chunk.Path != path || chunk.RemoteRunId != binding.RemoteRunId || chunk.Offset != offset ||
                chunk.Size is < 0 or > 8 * 1024 * 1024 || chunk.Sha256 is not { Length: 64 } ||
                (bytes is not null && (chunk.Size != bytes.Length || chunk.Sha256 != sha256)))
                throw new ContractError("InvalidContract", "invalid executor artifact chunk metadata");
            if (expectedSha256 is not null && expectedSha256 != chunk.Sha256)
                throw new ContractError("AttachmentInvalid", "executor output differs from the Host manifest");
            bytes ??= new byte[chunk.Size];
            sha256 ??= chunk.Sha256;
            var length = Math.Min(chunkSize, bytes.Length - offset);
            var part = bytes.AsSpan(offset, length);
            if (chunk.ContentBase64?.Length != 4 * ((length + 2) / 3) ||
                !Convert.TryFromBase64String(chunk.ContentBase64, part, out var count) || count != length ||
                Convert.ToBase64String(part) != chunk.ContentBase64 ||
                Convert.ToHexStringLower(SHA256.HashData(part)) != chunk.ChunkSha256)
                throw new ContractError("InvalidContract", "executor artifact chunk integrity check failed");
            offset += length;
        } while (offset < bytes.Length);
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != sha256)
            throw new ContractError("InvalidContract", "executor artifact integrity check failed");
        return new ExecutorVerifiedOutput(path, sha256, bytes);
    }

    internal async Task<IReadOnlyList<ExecutorVerifiedOutput>?> ReadOutputsAsync(ExecutorRunBinding binding,
        string executable, string[] args, ExecutorOutputTransfer outputs, Action assertLive, bool failedWithFive)
    {
        assertLive();
        var manifest = await outputs.ResolveAsync(binding).ConfigureAwait(false);
        assertLive();
        // Only a trusted Host receipt distinguishes verify-kicad findings from an ordinary exit 5.
        if (failedWithFive && manifest?.ErcViolations != true) return null;
        if (manifest is null || manifest.ErcViolations != failedWithFive ||
            manifest.Binding != binding || manifest.Executable != executable ||
            manifest.Args is null || !manifest.Args.SequenceEqual(args) || manifest.Files is not { Length: > 0 })
            throw new ContractError("AttachmentInvalid", "missing or mismatched Host output manifest");

        // Freeze every entry and reject ambiguous output names before requesting any bytes.
        var files = manifest.Files.ToArray();
        const string suffix = ".erc.json";
        if (failedWithFive && (files.Length != 1 || files[0]?.Path is not { } report ||
            report.Length <= suffix.Length || !report.EndsWith(suffix, StringComparison.Ordinal) || report.Contains('/')))
            throw new ContractError("AttachmentInvalid", "expected a single KiCad ERC report");
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            if (file is null || string.IsNullOrEmpty(file.Path) || file.Path.Any(char.IsControl) ||
                file.Path.IndexOfAny(['\\', ':']) >= 0 || file.Path.Split('/').Any(part => part is "" or "." or "..") ||
                !paths.Add(file.Path) || file.Sha256 is not { Length: 64 } || !file.Sha256.All(char.IsAsciiHexDigitLower))
                throw new ContractError("AttachmentInvalid", "invalid Host output manifest entry");
        }
        var verified = new List<ExecutorVerifiedOutput>(files.Length);
        foreach (var file in files)
            verified.Add(await ReadArtifactAsync(binding, file.Path, assertLive, file.Sha256).ConfigureAwait(false));
        return verified.AsReadOnly();
    }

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
            var sshHostKeyDigest = profile.Identity.SshHostKeyDigest;
            var sshHostPublicKey = profile.Identity.SshHostPublicKey;
            if (sshHostKeyDigest is null || sshHostPublicKey is null)
                throw new ContractError("InvalidContract", "linux-connector profile requires a pinned SSH host key");
            LinuxExecutorBridge.ValidateSshHostKeyPin(sshHostKeyDigest, sshHostPublicKey);
            if (!installation.NodeCommand.StartsWith('/')
                || !installation.HelperMainPath.StartsWith('/')
                || !installation.ManifestPath.StartsWith('/'))
                throw new ContractError("InvalidContract", "ssh installation paths must be absolute remote paths");
            var nodeSha256 = RequireDigest(installation.NodeSha256);
            var helperSha256 = RequireDigest(installation.HelperSha256);
            var manifestSha256 = RequireDigest(installation.ManifestSha256);
            // The sealed agent digest and the SSH preflight both identify the installed helper entry file.
            if (helperSha256 != profile.AgentBinaryDigest)
                throw new ContractError("ExecutorIdentityMismatch", "installed helper differs from the sealed executor profile");
            var ssh = resolver.Resolve(credentialRef);
            Require(ssh.Destination, "ssh.destination");
            return new ExecutorControlConnection(
                "ssh", installation.NodeCommand, installation.HelperMainPath, installation.ManifestPath,
                ssh.Destination, ssh.Port, ssh.IdentityFile, sshHostKeyDigest, sshHostPublicKey,
                nodeSha256, helperSha256, manifestSha256);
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
        Func<HostAuthorityDescriptor> descriptorProvider,
        Func<string, long> fencingTokenForClaim,
        byte[] sealedProfileBytes,
        ImmutableReference profileRef,
        ExecutorRunBinding binding,
        ExecutorInstallation installation,
        IExecutorCredentialResolver resolver,
        string executable,
        string[] args,
        TimeSpan timeout,
        Func<DateTimeOffset>? now = null,
        Func<int, Task>? delay = null,
        ExecutorOutputTransfer? outputs = null)
    {
        var profile = LinuxExecutorBridge.VerifySealedProfileBytes(sealedProfileBytes, profileRef, registry);
        return DispatchAsync(exchange, registry, descriptorProvider, fencingTokenForClaim, profile, binding,
            installation, resolver, executable, args, timeout, now, delay, outputs);
    }

    /// <summary>
    /// Validates the profile/binding against live authority state, opens one
    /// persistent helper session, prepares and runs, then polls status until a
    /// terminal state or the timeout. The session is always closed.
    /// </summary>
    internal static async Task<LinuxExecutorDispatchResult> DispatchAsync(
        Func<object, Task<JsonElement>> exchange,
        ContractRegistry registry,
        Func<HostAuthorityDescriptor> descriptorProvider,
        Func<string, long> fencingTokenForClaim,
        LinuxBuildExecutorProfile profile,
        ExecutorRunBinding binding,
        ExecutorInstallation installation,
        IExecutorCredentialResolver resolver,
        string executable,
        string[] args,
        TimeSpan timeout,
        Func<DateTimeOffset>? now = null,
        Func<int, Task>? delay = null,
        ExecutorOutputTransfer? outputs = null)
    {
        void AssertLive() => LinuxExecutorBridge.AssertDispatchable(binding, registry,
            descriptorProvider(), fencingTokenForClaim(binding.ProcessClaimId));

        LinuxExecutorBridge.ValidateLinuxProfile(profile, registry);
        AssertLive();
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
        AssertLive();
        await session.PrepareAsync(binding, executable, frozenArgs).ConfigureAwait(false);
        AssertLive();
        await session.RunAsync(binding).ConfigureAwait(false);

        var deadline = clock() + timeout;
        while (true)
        {
            AssertLive();
            var status = await session.StatusAsync(binding).ConfigureAwait(false);
            AssertLive();
            var terminal = status.Text("status");
            var arguments = status.Field("args");
            var authority = status.Field("authority");
            if (terminal is not ("prepared" or "running" or "unknown" or "succeeded" or "failed" or "cancelled") ||
                status.Text("remoteRunId") != binding.RemoteRunId || status.Text("executable") != executable ||
                arguments.ValueKind != JsonValueKind.Array || arguments.GetArrayLength() != frozenArgs.Length ||
                arguments.EnumerateArray().Where((arg, i) => arg.ValueKind != JsonValueKind.String || arg.GetString() != frozenArgs[i]).Any() ||
                authority.ValueKind != JsonValueKind.Object || AuthorityJson.Read<ExecutorAuthorityBinding>(authority) != binding.AuthorityBinding)
                throw new ContractError("InvalidContract", "executor status does not match the dispatched run");
            if (terminal == "succeeded")
            {
                var exitCode = status.Field("exitCode");
                if (exitCode.ValueKind != JsonValueKind.Number || !exitCode.TryGetInt32(out var code) || code != 0 ||
                    status.Field("signal").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                    throw new ContractError("InvalidContract", "executor success requires zero exit code and no signal");
            }
            var finished = terminal is "succeeded" or "failed" or "cancelled";
            if (finished || clock() >= deadline)
            {
                // Only a confirmed running process can produce a timed-out ExecutorDispatchResult.
                // Unresolved runs stay interrupted in the workspace journal for reconciliation.
                if (terminal is "unknown" or "prepared")
                    throw new ContractError("HostAuthorityUnavailable", "executor run state unresolved at timeout");
                var failedWithFive = terminal == "failed" && status.Field("exitCode").ValueKind == JsonValueKind.Number &&
                    status.Field("exitCode").TryGetInt32(out var failure) && failure == 5 &&
                    status.Field("signal").ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;
                var verified = (terminal == "succeeded" || failedWithFive) && outputs is not null
                    ? await session.ReadOutputsAsync(binding, executable, frozenArgs, outputs, AssertLive, failedWithFive).ConfigureAwait(false)
                    : null;
                // Closing is another asynchronous exchange during which the owner or claim can change.
                await session.CloseAsync().ConfigureAwait(false);
                AssertLive();
                if (verified is not null)
                {
                    await outputs!.StageAsync(binding, verified).ConfigureAwait(false);
                    AssertLive();
                }
                return new LinuxExecutorDispatchResult(status, TimedOut: !finished);
            }
            await wait(250).ConfigureAwait(false);
        }
    }

    private static void Require(string value, string name)
    {
        if (string.IsNullOrEmpty(value) || value.Contains('\0'))
            throw new ContractError("InvalidContract", $"{name} must be a non-empty string");
    }
}
