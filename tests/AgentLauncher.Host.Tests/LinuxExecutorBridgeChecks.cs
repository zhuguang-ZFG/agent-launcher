using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Credentials;
using AgentLauncher.Host.Executors;
using AgentLauncher.Host.Processes;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Host.Transport;

namespace AgentLauncher.Host.Tests;

// Isolated E19-A bridge fixtures. The local workspace/helper check is opt-in
// via run-local-executor.mjs. No check opens an SSH session.
internal static class LinuxExecutorBridgeChecks
{
    private static readonly ImmutableReference Ref = new(
        "11111111-1111-4111-8111-111111111111", "1", new string('a', 64));

    internal static IReadOnlyList<OwnershipCheckResult> Run(string schemas)
    {
        var registry = ContractRegistry.Load(schemas);
        var descriptor = new HostAuthorityDescriptor(
            "authority-1", "machine-1", "epoch-1", "boot-1",
            new ProcessIdentity(123, "2026-12-12T00:00:00.000Z", new string('d', 64)),
            "store-identity", 1, 1, "endpoint", "ready");
        var binding = Binding();
        var results = new List<OwnershipCheckResult>();

        Check("E19 executor binding passes schema, epoch and fencing dispatch gate", evidence =>
        {
            var validated = LinuxExecutorBridge.ValidateRunBindingForDispatch(binding, registry, descriptor, "token-1");
            Require(validated == binding, "Validated binding differs from input.");
            evidence["remoteRunId"] = validated.RemoteRunId;
        });
        Check("E19 executor binding rejects stale authority epoch", evidence =>
        {
            ExpectContract("OwnerEpochStale", () => LinuxExecutorBridge.ValidateRunBindingForDispatch(
                binding with { AuthorityBinding = binding.AuthorityBinding with { AuthorityEpoch = "epoch-0" } },
                registry, descriptor, "token-1"));
            ExpectContract("OwnerEpochStale", () => LinuxExecutorBridge.ValidateRunBindingForDispatch(
                binding with { AuthorityBinding = binding.AuthorityBinding with { AuthorityId = "authority-0" } },
                registry, descriptor, "token-1"));
            evidence["checked"] = 2;
        });
        Check("E19 executor binding rejects fencing mismatch and empty fields", evidence =>
        {
            ExpectContract("OperationConflict", () => LinuxExecutorBridge.ValidateRunBindingForDispatch(
                binding, registry, descriptor, "token-0"));
            ExpectContract("InvalidContract", () => LinuxExecutorBridge.ValidateRunBindingForDispatch(
                binding with { AuthorityBinding = binding.AuthorityBinding with { FencingToken = "" } },
                registry, descriptor, "token-1"));
            ExpectContract("InvalidContract", () => LinuxExecutorBridge.ValidateRunBindingForDispatch(
                binding with { RemoteRunId = "" }, registry, descriptor, "token-1"));
            evidence["checked"] = 3;
        });
        Check("E19 assert dispatchable binds live fencing token and rejects drift", evidence =>
        {
            var live = LiveBinding();
            var validated = LinuxExecutorBridge.AssertDispatchable(live, registry, descriptor, 7);
            Require(validated == live, "Live-token assertion changed the binding.");
            ExpectContract("OperationConflict", () => LinuxExecutorBridge.AssertDispatchable(
                live, registry, descriptor, 8));
            ExpectContract("OwnerEpochStale", () => LinuxExecutorBridge.AssertDispatchable(
                live with { AuthorityBinding = live.AuthorityBinding with { AuthorityEpoch = "epoch-0" } },
                registry, descriptor, 7));
            ExpectContract("OperationConflict", () => LinuxExecutorBridge.AssertDispatchable(
                binding, registry, descriptor, 7));
            evidence["bindingFencing"] = live.AuthorityBinding.FencingToken;
        });
        Check("E19 credential resolver seam returns connection options", evidence =>
        {
            var resolver = new FakeCredentialResolver();
            var connection = resolver.Resolve("cred-ssh-1");
            Require(resolver.Seen == "cred-ssh-1", "Resolver did not receive the credential reference.");
            Require(connection.Destination == "jdcloud" && connection.Port is null && connection.IdentityFile is null,
                "Resolver connection options differ from fixture.");
            evidence["destinationHost"] = "configured-alias";
        });
        Check("S02 Host credential SSH resolver maps stored secret to connection options", evidence =>
        {
            var directory = Directory.CreateDirectory(Path.Combine(
                Path.GetTempPath(), "embit-bridge-cred-" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                var service = new HostCredentialService(directory);
                var created = service.Create("executor-ssh", "jdcloud", ["executor"],
                    Encoding.UTF8.GetBytes("{\"destination\":\"jdcloud\",\"port\":2222,\"identityFile\":\"/keys/id\"}"));
                var connection = new HostCredentialSshResolver(service).Resolve(created.Ref.Id);
                Require(connection.Destination == "jdcloud" && connection.Port == 2222
                    && connection.IdentityFile == "/keys/id", "Resolver connection differs from stored secret.");
                evidence["destinationHost"] = connection.Destination;
            }
            finally { Directory.Delete(directory, recursive: true); }
        });
        Check("S02 Host credential SSH resolver fails closed on revoked, missing and malformed secrets", evidence =>
        {
            var directory = Directory.CreateDirectory(Path.Combine(
                Path.GetTempPath(), "embit-bridge-cred-" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                var service = new HostCredentialService(directory);
                var resolver = new HostCredentialSshResolver(service);
                var revoked = service.Create("executor-ssh", "jdcloud", ["executor"],
                    Encoding.UTF8.GetBytes("{\"destination\":\"jdcloud\"}"));
                service.Revoke(revoked.Ref.Id);
                ExpectContract("CredentialUnavailable", () => resolver.Resolve(revoked.Ref.Id));
                ExpectContract("CredentialUnavailable", () => resolver.Resolve("missing-credential-id"));
                var malformed = service.Create("executor-ssh", "jdcloud", ["executor"],
                    Encoding.UTF8.GetBytes("not json"));
                ExpectContract("CredentialUnavailable", () => resolver.Resolve(malformed.Ref.Id));
                var badPort = service.Create("executor-ssh", "jdcloud", ["executor"],
                    Encoding.UTF8.GetBytes("{\"destination\":\"jdcloud\",\"port\":70000}"));
                ExpectContract("CredentialUnavailable", () => resolver.Resolve(badPort.Ref.Id));
                var malformedUtf8 = service.Create("executor-ssh", "jdcloud", ["executor"],
                    Encoding.UTF8.GetBytes("{\"destination\":\"host").Concat(new byte[] { 0xFF })
                        .Concat(Encoding.UTF8.GetBytes("\"}")).ToArray());
                ExpectContract("CredentialUnavailable", () => resolver.Resolve(malformedUtf8.Ref.Id));
                evidence["checked"] = 5;
            }
            finally { Directory.Delete(directory, recursive: true); }
        });
        Check("E19 linux profile validates against frozen schema and digest shape", evidence =>
        {
            var profile = Profile();
            var validated = LinuxExecutorBridge.ValidateLinuxProfile(profile, registry);
            Require(validated == profile, "Validated profile differs from input.");
            evidence["kind"] = validated.Kind;
            ExpectContract("InvalidContract", () => LinuxExecutorBridge.ValidateLinuxProfile(
                profile with { AgentBinaryDigest = "not-hex" }, registry));
            ExpectContract("InvalidContract", () => LinuxExecutorBridge.ValidateLinuxProfile(
                profile with { Kind = "local-host" }, registry));
        });
        Check("E19 dispatch builds ssh/local control connections and rejects missing credential", evidence =>
        {
            var installation = Installation();
            var resolver = new FakeCredentialResolver();
            var ssh = LinuxExecutorDispatch.BuildConnection(Profile(), installation, resolver);
            Require(ssh.Kind == "ssh" && ssh.Destination == "jdcloud"
                && ssh.NodeCommand == installation.NodeCommand
                && ssh.SshHostKeyDigest == Profile().Identity.SshHostKeyDigest
                && ssh.SshHostPublicKey == Profile().Identity.SshHostPublicKey
                && ssh.NodeSha256 == installation.NodeSha256 && ssh.HelperSha256 == installation.HelperSha256
                && ssh.ManifestSha256 == installation.ManifestSha256, "ssh control connection differs");
            var local = LinuxExecutorDispatch.BuildConnection(
                Profile() with { Kind = "wsl2", CredentialRef = null }, installation, resolver);
            Require(local.Kind == "local" && local.Destination is null, "local control connection differs");
            ExpectContract("InvalidContract", () => LinuxExecutorDispatch.BuildConnection(
                Profile() with { CredentialRef = null }, installation, resolver));
            ExpectContract("InvalidContract", () => LinuxExecutorDispatch.BuildConnection(
                Profile() with { Identity = Profile().Identity with { SshHostPublicKey = null } }, installation, resolver));
            ExpectContract("InvalidContract", () => LinuxExecutorDispatch.BuildConnection(
                Profile() with { Identity = Profile().Identity with { SshHostKeyDigest = "SHA256:wrong" } }, installation, resolver));
            evidence["kinds"] = new[] { ssh.Kind, local.Kind };
        });

        Check("E19 ssh connection requires pinned installation digests before connection", evidence =>
        {
            var resolver = new FakeCredentialResolver();
            var unpinned = new ExecutorInstallation("/opt/node/bin/node", "/opt/helper.ts", "/opt/manifest.json");
            ExpectContract("InvalidContract", () => LinuxExecutorDispatch.BuildConnection(Profile(), unpinned, resolver));
            var uppercase = Installation() with { HelperSha256 = new string('A', 64) };
            ExpectContract("InvalidContract", () => LinuxExecutorDispatch.BuildConnection(Profile(), uppercase, resolver));
            var shortDigest = Installation() with { NodeSha256 = "abc" };
            ExpectContract("InvalidContract", () => LinuxExecutorDispatch.BuildConnection(Profile(), shortDigest, resolver));
            var local = LinuxExecutorDispatch.BuildConnection(
                Profile() with { Kind = "wsl2", CredentialRef = null }, unpinned, resolver);
            Require(local.Kind == "local" && local.NodeSha256 is null, "local connection must not require pins");
            evidence["rejected"] = 3;
        });

        Check("E19 rejects an SSH helper entry digest that differs from the sealed profile before credential lookup", evidence =>
        {
            var profile = SealedProfile(Profile());
            var resolver = new FakeCredentialResolver();
            var exchanges = 0;
            Task<JsonElement> Exchange(object request)
            {
                exchanges++;
                throw new InvalidOperationException("mismatched helper reached the workspace");
            }
            var installation = Installation() with { HelperSha256 = new string('2', 64) };
            ExpectContract("ExecutorIdentityMismatch", () => LinuxExecutorDispatch.DispatchAsync(
                Exchange, registry, () => descriptor, _ => 7, profile.Bytes, profile.Ref,
                LiveBindingWithProfileRef(profile.Ref), installation, resolver, "/usr/bin/true", [], TimeSpan.FromSeconds(5))
                .GetAwaiter().GetResult());
            Require(resolver.Seen.Length == 0 && exchanges == 0, "mismatched helper accessed credentials or workspace");
            evidence["credentialResolved"] = resolver.Seen.Length != 0;
            evidence["exchanges"] = exchanges;
        });

        Check("E19 session rejects substituted or corrupted artifacts", evidence =>
        {
            const string digest = "ca978112ca1bbdcafac231b39a23dc4da786eff8147c4e72b9807785afee48bb";
            var valid = new { path = "app.bin", remoteRunId = binding.RemoteRunId, offset = 0, size = 1,
                contentBase64 = "YQ==", sha256 = digest, chunkSha256 = digest };
            var reply = Parse("{\"sessionId\":\"artifact-session\"}");
            var session = new LinuxExecutorControlSession(_ => Task.FromResult(reply), Profile().RemoteRoot);
            session.OpenAsync(LinuxExecutorDispatch.BuildConnection(Profile(), Installation(), new FakeCredentialResolver()))
                .GetAwaiter().GetResult();
            ExecutorVerifiedOutput Read() => session.ReadArtifactAsync(binding, valid.path).GetAwaiter().GetResult();
            var invalid = new[] { valid with { path = "other.bin" }, valid with { size = -1 },
                valid with { size = 2 }, valid with { contentBase64 = "YR==" }, valid with { contentBase64 = "Yg==" },
                valid with { size = 8 * 1024 * 1024 + 1 }, valid with { remoteRunId = "foreign" }, valid with { offset = 1 },
                valid with { chunkSha256 = new string('0', 64) }, valid with { sha256 = new string('0', 64) } };
            foreach (var bad in invalid)
            {
                reply = JsonSerializer.SerializeToElement(bad);
                ExpectContract("InvalidContract", () => Read());
            }
            reply = JsonSerializer.SerializeToElement(valid);
            Require(Read().Sha256 == valid.sha256, "verified artifact was lost");
            var emptyHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Array.Empty<byte>()));
            reply = JsonSerializer.SerializeToElement(valid with
                { size = 0, contentBase64 = "", sha256 = emptyHash, chunkSha256 = emptyHash });
            Require(Read().Content.IsEmpty, "empty artifact was lost");
            session.CloseAsync().GetAwaiter().GetResult();
            evidence["rejected"] = invalid.Length;
        });

        Check("E19 session reconstructs a large artifact across bounded workspace frames and rejects chunk drift", evidence =>
        {
            const int block = 393216;
            const string path = "image.bin";
            var data = new byte[3 * block + 5];
            new Random(317).NextBytes(data);
            static string Hash(byte[] bytes) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            var digest = Hash(data);
            var mode = "valid";
            var offsets = new List<int>();
            Task<JsonElement> Exchange(object request)
            {
                var command = JsonSerializer.SerializeToElement(request, AuthorityJson.Options);
                if (command.Text("name") == "executor.session.open") return Task.FromResult(Parse("{\"sessionId\":\"read\"}"));
                if (command.Text("name") == "executor.session.close") return Task.FromResult(Parse("{}"));
                var args = command.Field("params");
                Require(command.Text("method") == "readArtifactChunk" && args.Text("path") == path &&
                    args.Text("remoteRunId") == binding.RemoteRunId && args.Text("remoteRoot") == Profile().RemoteRoot,
                    "chunk request did not match the original artifact");
                var offset = args.Field("offset").GetInt32();
                offsets.Add(offset);
                var bytes = data[offset..Math.Min(offset + block, data.Length)];
                if (offset == block && mode == "truncated") bytes = bytes[..^1];
                if (offset == block && mode == "swapped") bytes = data[..block];
                var chunkSha256 = Hash(bytes);
                if (offset == block && mode == "corrupt") bytes[0] ^= 1;
                var result = new { path, remoteRunId = binding.RemoteRunId, offset, size = data.Length,
                    sha256 = offset == block && mode == "drift" ? new string('a', 64) : digest,
                    contentBase64 = bytes, chunkSha256 };
                var frame = JsonSerializer.SerializeToUtf8Bytes(new { result });
                return Task.FromResult(WireJson.Parse(frame).Field("result"));
            }
            var session = new LinuxExecutorControlSession(Exchange, Profile().RemoteRoot);
            session.OpenAsync(LinuxExecutorDispatch.BuildConnection(Profile(), Installation(), new FakeCredentialResolver()))
                .GetAwaiter().GetResult();
            ExecutorVerifiedOutput Read() => session.ReadArtifactAsync(binding, path).GetAwaiter().GetResult();
            var artifact = Read();
            Require(offsets.SequenceEqual([0, block, 2 * block, 3 * block]) && artifact.Path == path &&
                artifact.Sha256 == digest && artifact.Content.Span.SequenceEqual(data), "reassembled artifact differs");
            evidence["bytes"] = data.Length;
            evidence["frames"] = offsets.Count;
            foreach (var mutation in new[] { "truncated", "corrupt", "drift", "swapped" })
            {
                offsets.Clear();
                mode = mutation;
                ExpectContract("InvalidContract", () => Read());
                Require(offsets.Count == (mode == "swapped" ? 4 : 2), "unexpected chunk acceptance boundary");
            }
            mode = "valid";
            offsets.Clear();
            ExpectContract("OperationConflict", () => session.ReadArtifactAsync(binding, path, () =>
            {
                if (offsets.Count == 2) throw new ContractError("OperationConflict");
            }, digest).GetAwaiter().GetResult());
            Require(offsets.SequenceEqual([0, block]), "read continued after mid-transfer revocation");
            session.CloseAsync().GetAwaiter().GetResult();
        });

        Check("E19 dispatch opens one session, prepares, runs, reads terminal status and closes", evidence =>
        {
            var requests = new List<JsonElement>();
            var closeCount = 0;
            var argv = new[] { "--frozen" };
            Task<JsonElement> Exchange(object request)
            {
                var element = JsonSerializer.SerializeToElement(request, AuthorityJson.Options);
                requests.Add(element.Clone());
                var name = element.GetProperty("name").GetString();
                if (name == "executor.session.open") return Task.FromResult(Parse("{\"sessionId\":\"session-1\"}"));
                if (name == "executor.session.close") { closeCount++; return Task.FromResult(Parse("{}")); }
                var method = element.GetProperty("method").GetString();
                if (method == "inspect") argv[0] = "--mutated-after-await";
                return Task.FromResult(method switch
                {
                    "inspect" => InspectFacts(),
                    "prepare" => Parse("{\"status\":\"prepared\"}"),
                    "run" => Parse("{\"status\":\"running\"}"),
                    "status" => RunView(LiveBinding(), ["--frozen"]),
                    _ => Parse("{}"),
                });
            }
            var result = LinuxExecutorDispatch.DispatchAsync(
                Exchange, registry, () => descriptor, _ => 7, Profile(), LiveBinding(), Installation(),
                new FakeCredentialResolver(), "/usr/bin/true", argv, TimeSpan.FromSeconds(5))
                .GetAwaiter().GetResult();
            Require(!result.TimedOut && result.Final.GetProperty("status").GetString() == "succeeded",
                "dispatch did not reach succeeded");
            var names = requests.Select(request => request.GetProperty("name").GetString()).ToArray();
            Require(names.SequenceEqual(new[]
            {
                "executor.session.open", "executor.session.invoke", "executor.session.invoke",
                "executor.session.invoke", "executor.session.invoke", "executor.session.close",
            }), "dispatch request sequence differs");
            var prepare = requests[1];
            var inspect = requests[1];
            prepare = requests[2];
            Require(inspect.GetProperty("method").GetString() == "inspect"
                && inspect.GetProperty("params").GetProperty("remoteRoot").GetString() == Profile().RemoteRoot,
                "inspect request did not use the session remoteRoot");
            Require(prepare.GetProperty("method").GetString() == "prepare"
                && prepare.GetProperty("params").GetProperty("remoteRunId").GetString() == "run-1"
                && prepare.GetProperty("params").GetProperty("authority").GetProperty("fencingToken").GetString() == "7"
                && prepare.GetProperty("params").GetProperty("args")[0].GetString() == "--frozen",
                "prepare request differs");
            Require(closeCount == 1, "session was not closed exactly once");
            evidence["requests"] = names.Length;
        });

        Check("E19 inspect rejects changed identity, filesystem, protocol and malformed receipts before prepare", evidence =>
        {
            var invalidFacts = new (string Name, string Reply, string Code)[]
            {
                ("protocol", "{\"agentProtocolVersion\":\"2\",\"identity\":{\"hostId\":\"machine-1\",\"bootId\":\"boot-1\",\"distributionId\":\"ubuntu\",\"userId\":\"dev\"},\"filesystem\":{\"identity\":\"statfs:4208:4096\",\"caseSensitive\":true,\"symlinks\":true,\"unixModes\":true,\"freeBytes\":9},\"capabilities\":[]}", "UnsupportedAgentProtocol"),
                ("host", InspectJson(hostId: "other-host"), "ExecutorIdentityMismatch"),
                ("boot", InspectJson(bootId: "other-boot"), "ExecutorIdentityMismatch"),
                ("user", InspectJson(userId: "other-user"), "ExecutorIdentityMismatch"),
                ("distribution", InspectJson(distributionId: "other-distro"), "ExecutorIdentityMismatch"),
                ("filesystem", InspectJson(filesystemIdentity: "other-fs"), "FilesystemSemanticsUnsupported"),
                ("case", InspectJson(caseSensitive: false), "FilesystemSemanticsUnsupported"),
                ("symlink", InspectJson(symlinks: false), "FilesystemSemanticsUnsupported"),
                ("modes", InspectJson(unixModes: false), "FilesystemSemanticsUnsupported"),
                ("empty identity", InspectJson(hostId: ""), "ExecutorIdentityMismatch"),
                ("empty optional distro", InspectJson(distributionId: ""), "ExecutorIdentityMismatch"),
                ("unknown field", InspectJson(extraField: true), "InvalidContract"),
                ("missing filesystem", "{\"agentProtocolVersion\":\"1\",\"identity\":{\"hostId\":\"machine-1\",\"bootId\":\"boot-1\",\"distributionId\":\"ubuntu\",\"userId\":\"dev\"},\"capabilities\":[]}", "InvalidContract"),
            };
            foreach (var invalid in invalidFacts)
            {
                var closeCount = 0;
                var prepareOrRunCount = 0;
                Task<JsonElement> Exchange(object request)
                {
                    var element = JsonSerializer.SerializeToElement(request, AuthorityJson.Options);
                    var name = element.GetProperty("name").GetString();
                    if (name == "executor.session.open") return Task.FromResult(Parse("{\"sessionId\":\"session-invalid\"}"));
                    if (name == "executor.session.close") { closeCount++; return Task.FromResult(Parse("{\"closed\":true}")); }
                    if (element.GetProperty("method").GetString() == "inspect") return Task.FromResult(Parse(invalid.Reply));
                    prepareOrRunCount++;
                    return Task.FromResult(Parse("{}"));
                }
                ExpectContract(invalid.Code, () => LinuxExecutorDispatch.DispatchAsync(
                    Exchange, registry, () => descriptor, _ => 7, Profile(), LiveBinding(), Installation(),
                    new FakeCredentialResolver(), "/usr/bin/true", Array.Empty<string>(), TimeSpan.FromSeconds(5))
                    .GetAwaiter().GetResult());
                Require(closeCount == 1 && prepareOrRunCount == 0,
                    $"{invalid.Name} inspect rejection did not close once before prepare/run");
            }
            evidence["rejectedReceipts"] = invalidFacts.Length;
        });

        Check("E19 inspect allows both distributions absent and capacity changes", evidence =>
        {
            var profile = Profile() with
            {
                Identity = Profile().Identity with { DistributionId = null },
                Filesystem = Profile().Filesystem with { FreeBytes = 1 },
            };
            LinuxExecutorBridge.ValidateConnectedExecutorIdentity(profile,
                Parse(InspectJson(distributionId: null, freeBytes: 0)));
            ExpectContract("ExecutorIdentityMismatch", () => LinuxExecutorBridge.ValidateConnectedExecutorIdentity(
                Profile(), Parse(InspectJson(distributionId: null))));
            ExpectContract("ExecutorIdentityMismatch", () => LinuxExecutorBridge.ValidateConnectedExecutorIdentity(
                Profile() with { Identity = Profile().Identity with { DistributionId = null } },
                Parse(InspectJson(distributionId: "ubuntu"))));
            evidence["capacityChanged"] = true;
            evidence["bothDistributionIdsAbsent"] = true;
        });

        Check("E19 dispatch rejects mismatched status and invalid success before returning a result or timeout", evidence =>
        {
            var live = LiveBinding();
            JsonElement InvalidSuccess(string key, object? value)
            {
                var view = RunView(live, []).EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
                if (value is null) view.Remove(key);
                else view[key] = JsonSerializer.SerializeToElement(value);
                return JsonSerializer.SerializeToElement(view);
            }
            var views = new[]
            {
                RunView(live with { RemoteRunId = "another" }, []),
                RunView(live with { RemoteRunId = "another" }, [], "failed"),
                RunView(live with { RemoteRunId = "another" }, [], "running"),
                RunView(live, [], executable: "/usr/bin/other"),
                RunView(live, ["other"]),
                RunView(live with { AuthorityBinding = live.AuthorityBinding with { FencingToken = "other" } }, []),
                InvalidSuccess("exitCode", null),
                InvalidSuccess("exitCode", Parse("null")),
                InvalidSuccess("exitCode", "0"),
                InvalidSuccess("exitCode", 1),
                InvalidSuccess("exitCode", 0.5),
                InvalidSuccess("signal", "SIGTERM"),
            };
            foreach (var view in views)
            {
                var nowCalls = 0;
                var closed = false;
                Task<JsonElement> Exchange(object request)
                {
                    var message = JsonSerializer.SerializeToElement(request, AuthorityJson.Options);
                    if (message.Text("name") == "executor.session.close") closed = true;
                    return Task.FromResult((message.Text("method") ?? message.Text("name")) switch
                    {
                        "executor.session.open" => Parse("{\"sessionId\":\"session\"}"),
                        "inspect" => InspectFacts(),
                        "status" => view,
                        _ => Parse("{}"),
                    });
                }
                ExpectContract("InvalidContract", () => LinuxExecutorDispatch.DispatchAsync(Exchange, registry,
                    () => descriptor, _ => 7, Profile(), live, Installation(), new FakeCredentialResolver(), "/usr/bin/true", [],
                    TimeSpan.FromSeconds(1), now: () => DateTimeOffset.UnixEpoch.AddSeconds(++nowCalls * 2)).GetAwaiter().GetResult());
                Require(closed, "mismatched run left its session open");
            }
            evidence["rejected"] = views.Length;
        });
        Check("E19 dispatch stops polling when the claim changes during a wait", evidence =>
        {
            var live = LiveBinding();
            var events = new List<string>();
            long token = 7;
            Task<JsonElement> Exchange(object request)
            {
                var message = JsonSerializer.SerializeToElement(request, AuthorityJson.Options);
                var method = message.Text("method") ?? message.GetProperty("name").GetString()!;
                events.Add(method);
                return Task.FromResult(method switch
                {
                    "executor.session.open" => Parse("{\"sessionId\":\"session\"}"),
                    "inspect" => InspectFacts(),
                    "status" => RunView(live, [], token == 7 ? "running" : "succeeded"),
                    _ => Parse("{}"),
                });
            }
            ExpectContract("OperationConflict", () => LinuxExecutorDispatch.DispatchAsync(Exchange, registry,
                () => descriptor, _ => token, Profile(), live, Installation(), new FakeCredentialResolver(),
                "/usr/bin/true", [], TimeSpan.FromSeconds(5), now: () => DateTimeOffset.UnixEpoch,
                delay: _ => { token++; return Task.CompletedTask; }).GetAwaiter().GetResult());
            Require(events.SequenceEqual(["executor.session.open", "inspect", "prepare", "run", "status", "executor.session.close"]),
                "stale claim permitted another poll or replay");
            evidence["events"] = events;
        });
        Check("E19 dispatch reports timeout without inventing a terminal status", evidence =>
        {
            var closeCount = 0;
            var nowCalls = 0;
            var runCount = 0;
            var status = "running";
            Task<JsonElement> Exchange(object request)
            {
                var element = JsonSerializer.SerializeToElement(request, AuthorityJson.Options);
                var name = element.GetProperty("name").GetString();
                if (name == "executor.session.open") return Task.FromResult(Parse("{\"sessionId\":\"session-timeout\"}"));
                if (name == "executor.session.close") { closeCount++; return Task.FromResult(Parse("{}")); }
                if (element.GetProperty("method").GetString() == "inspect") return Task.FromResult(InspectFacts());
                if (element.Text("method") == "run") runCount++;
                return Task.FromResult(RunView(LiveBinding(), [], status));
            }
            LinuxExecutorDispatchResult Dispatch() => LinuxExecutorDispatch.DispatchAsync(
                Exchange, registry, () => descriptor, _ => 7, Profile(), LiveBinding(), Installation(),
                new FakeCredentialResolver(), "/usr/bin/true", Array.Empty<string>(), TimeSpan.FromSeconds(1),
                now: () => DateTimeOffset.UnixEpoch.AddSeconds(++nowCalls * 2),
                delay: _ => Task.CompletedTask,
                outputs: new(_ => throw new InvalidOperationException("timeout resolved outputs"),
                    (_, _) => throw new InvalidOperationException("timeout staged outputs"))).GetAwaiter().GetResult();
            var result = Dispatch();
            Require(result.TimedOut && result.Final.GetProperty("status").GetString() == "running",
                "timeout result differs");
            Require(closeCount == 1, "timed-out session was not closed");
            foreach (var pending in new[] { "unknown", "prepared" })
            {
                status = pending;
                ExpectContract("HostAuthorityUnavailable", () => Dispatch());
            }
            Require(runCount == 3 && closeCount == 3, "an unresolved run was replayed or left open");
            evidence["unresolved"] = 2;
        });

        Check("E19 dispatch closes the session when prepare fails", evidence =>
        {
            var closeCount = 0;
            Task<JsonElement> Exchange(object request)
            {
                var element = JsonSerializer.SerializeToElement(request, AuthorityJson.Options);
                var name = element.GetProperty("name").GetString();
                if (name == "executor.session.open") return Task.FromResult(Parse("{\"sessionId\":\"session-fail\"}"));
                if (name == "executor.session.close") { closeCount++; return Task.FromResult(Parse("{}")); }
                if (element.GetProperty("method").GetString() == "inspect") return Task.FromResult(InspectFacts());
                throw new ContractError("ExecutorUnsupported");
            }
            try
            {
                LinuxExecutorDispatch.DispatchAsync(
                    Exchange, registry, () => descriptor, _ => 7, Profile(), LiveBinding(), Installation(),
                    new FakeCredentialResolver(), "/usr/bin/true", Array.Empty<string>(), TimeSpan.FromSeconds(5))
                    .GetAwaiter().GetResult();
                throw new InvalidOperationException("Expected executor dispatch failure.");
            }
            catch (ContractError error) when (error.Code == "ExecutorUnsupported") { }
            Require(closeCount == 1, "failed dispatch did not close the session");
            evidence["closeCount"] = closeCount;
        });

        Check("E19 sealed profile content store loads only bound verified records", evidence =>
        {
            var sealedProfile = SealedProfile(Profile());
            var registry = ContractRegistry.Load(schemas);
            var fixture = Profile();
            WithContentStore(sealedProfile, sealedProfile.Ref.Digest, sealedProfile.Bytes, root =>
            {
                var loaded = SealedProfileStore.LoadVerifiedProfile(root, sealedProfile.Ref, registry);
                Require(loaded.Id == fixture.Id && loaded.Revision == fixture.Revision && loaded.Kind == fixture.Kind
                    && loaded.Identity == fixture.Identity && loaded.AgentProtocolVersion == fixture.AgentProtocolVersion
                    && loaded.AgentBinaryDigest == fixture.AgentBinaryDigest && loaded.CredentialRef == fixture.CredentialRef
                    && loaded.RemoteRoot == fixture.RemoteRoot && loaded.Filesystem == fixture.Filesystem
                    && loaded.EnvironmentRef == fixture.EnvironmentRef && loaded.NetworkPolicyRef == fixture.NetworkPolicyRef
                    && loaded.SupportedFamilies.SequenceEqual(fixture.SupportedFamilies), "loaded profile differs from fixture");
            });
            evidence["validProfile"] = true;
        });
        Check("E19 sealed profile content store rejects missing or mismatched record", evidence =>
        {
            var sealedProfile = SealedProfile(Profile());
            var registry = ContractRegistry.Load(schemas);
            WithContentStore(sealedProfile, null, sealedProfile.Bytes, root =>
                ExpectContract("AttachmentInvalid", () => SealedProfileStore.LoadVerifiedProfile(root, sealedProfile.Ref, registry)));
            WithContentStore(sealedProfile, new string('c', 64), sealedProfile.Bytes, root =>
                ExpectContract("AttachmentInvalid", () => SealedProfileStore.LoadVerifiedProfile(root, sealedProfile.Ref, registry)));
            evidence["rejected"] = 2;
        });
        Check("E19 sealed profile content store rejects tampered blob bytes", evidence =>
        {
            var sealedProfile = SealedProfile(Profile());
            var registry = ContractRegistry.Load(schemas);
            var tampered = TamperSealedString(sealedProfile.Bytes, "\"remoteRoot\":\"/srv/chipdeck/runs\"", "\"remoteRoot\":\"/srv/evil/runs\"");
            WithContentStore(sealedProfile, sealedProfile.Ref.Digest, tampered, root =>
                ExpectContract("AttachmentInvalid", () => SealedProfileStore.LoadVerifiedProfile(root, sealedProfile.Ref, registry)));
            evidence["tamperedBlob"] = true;
        });
        Check("E19 sealed profile content store rejects a symlink blob where supported", evidence =>
        {
            var sealedProfile = SealedProfile(Profile());
            var registry = ContractRegistry.Load(schemas);
            var root = Path.Combine(Path.GetTempPath(), "sealed-profile-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(root, "blobs"));
            try
            {
                File.WriteAllBytes(Path.Combine(root, "outside"), sealedProfile.Bytes);
                File.WriteAllBytes(Path.Combine(root, "state.json"), ContentStoreState(sealedProfile, sealedProfile.Ref.Digest));
                try { File.CreateSymbolicLink(Path.Combine(root, "blobs", sealedProfile.Ref.Digest), Path.Combine(root, "outside")); }
                catch (Exception error) when (error is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
                {
                    evidence["skipped"] = "Symlink creation unavailable: " + error.GetType().Name;
                    return;
                }
                ExpectContract("InvalidContract", () => SealedProfileStore.LoadVerifiedProfile(root, sealedProfile.Ref, registry));
                evidence["symlinkRejected"] = true;
            }
            finally { Directory.Delete(root, true); }
        });
        Check("E19 sealed profile bytes verify and dispatch proceeds before exchange", evidence =>
        {
            var sealedProfile = SealedProfile(Profile());
            var verified = LinuxExecutorBridge.VerifySealedProfileBytes(sealedProfile.Bytes, sealedProfile.Ref, registry);
            var fixture = Profile();
            Require(verified.Id == fixture.Id && verified.Revision == fixture.Revision && verified.Kind == fixture.Kind
                && verified.Identity == fixture.Identity && verified.AgentProtocolVersion == fixture.AgentProtocolVersion
                && verified.AgentBinaryDigest == fixture.AgentBinaryDigest && verified.CredentialRef == fixture.CredentialRef
                && verified.RemoteRoot == fixture.RemoteRoot && verified.Filesystem == fixture.Filesystem
                && verified.EnvironmentRef == fixture.EnvironmentRef && verified.NetworkPolicyRef == fixture.NetworkPolicyRef
                && verified.SupportedFamilies.SequenceEqual(fixture.SupportedFamilies), "verified profile differs from fixture");

            var exchangeCount = 0;
            Task<JsonElement> Exchange(object request)
            {
                exchangeCount++;
                var element = JsonSerializer.SerializeToElement(request, AuthorityJson.Options);
                var name = element.GetProperty("name").GetString();
                if (name == "executor.session.open") return Task.FromResult(Parse("{\"sessionId\":\"session-sealed\"}"));
                if (name == "executor.session.close") return Task.FromResult(Parse("{}"));
                return Task.FromResult(element.GetProperty("method").GetString() switch
                {
                    "inspect" => InspectFacts(),
                    "prepare" => Parse("{\"status\":\"prepared\"}"),
                    "run" => Parse("{\"status\":\"running\"}"),
                    "status" => RunView(LiveBinding(), []),
                    _ => Parse("{}"),
                });
            }
            var result = LinuxExecutorDispatch.DispatchAsync(
                Exchange, registry, () => descriptor, _ => 7, sealedProfile.Bytes, sealedProfile.Ref, LiveBindingWithProfileRef(sealedProfile.Ref),
                Installation(), new FakeCredentialResolver(), "/usr/bin/true", Array.Empty<string>(), TimeSpan.FromSeconds(5))
                .GetAwaiter().GetResult();
            Require(!result.TimedOut && result.Final.GetProperty("status").GetString() == "succeeded",
                "sealed-byte dispatch did not succeed");
            Require(exchangeCount == 6, $"expected 6 exchanges, got {exchangeCount}");
            evidence["exchangeCount"] = exchangeCount;
        });

        Check("E19 tampered sealed profile bytes reject with zero exchange", evidence =>
        {
            var sealedProfile = SealedProfile(Profile());
            var tamperedRemoteRoot = TamperSealedString(sealedProfile.Bytes, "\"remoteRoot\":\"/srv/chipdeck/runs\"", "\"remoteRoot\":\"/srv/evil/runs\"");
            var tamperedCredential = TamperSealedString(sealedProfile.Bytes, "\"credentialRef\":\"cred-1\"", "\"credentialRef\":\"cred-evil\"");

            ExpectZeroExchangeDispatch("AttachmentInvalid", tamperedRemoteRoot, sealedProfile.Ref, registry, descriptor);
            ExpectZeroExchangeDispatch("AttachmentInvalid", tamperedCredential, sealedProfile.Ref, registry, descriptor);
            evidence["tamperCases"] = 2;
        });

        Check("E19 trusted executor installation config loads valid remote and local paths", evidence =>
        {
            var root = Path.Combine(Path.GetTempPath(), "executor-installation-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var node = Path.Combine(root, "node-bin");
                var helper = Path.Combine(root, "helper.ts");
                var manifest = Path.Combine(root, "manifest.json");
                File.WriteAllText(node, "node-binary");
                File.WriteAllText(helper, "helper");
                File.WriteAllText(manifest, "manifest");
                string DigestOf(string file) => Convert.ToHexStringLower(
                    System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)));
                string Esc(string value) => value.Replace("\\", "\\\\");
                File.WriteAllText(Path.Combine(root, "executor-installation.json"),
                    "{\"nodeCommand\":\"" + Esc(node) + "\",\"helperMainPath\":\"" + Esc(helper) +
                    "\",\"manifestPath\":\"" + Esc(manifest) + "\",\"nodeSha256\":\"" + DigestOf(node) +
                    "\",\"helperSha256\":\"" + DigestOf(helper) + "\",\"manifestSha256\":\"" + DigestOf(manifest) + "\"}");
                var local = ExecutorInstallationStore.Load(root, "wsl2");
                Require(local.NodeCommand == node && local.HelperMainPath == helper && local.ManifestPath == manifest,
                    "local installation differs from operator config");
                var remoteHex = new string('a', 64);
                File.WriteAllText(Path.Combine(root, "executor-installation.json"),
                    "{\"nodeCommand\":\"/opt/node/bin/node\",\"helperMainPath\":\"/opt/helper.ts\",\"manifestPath\":\"/opt/manifest.json\"" +
                    ",\"nodeSha256\":\"" + remoteHex + "\",\"helperSha256\":\"" + remoteHex + "\",\"manifestSha256\":\"" + remoteHex + "\"}");
                var remote = ExecutorInstallationStore.Load(root, "linux-connector");
                Require(remote.NodeCommand == "/opt/node/bin/node", "remote installation differs from operator config");
                evidence["localNodeCommand"] = local.NodeCommand;
                evidence["remotePathsAbsolute"] = true;
                evidence["pinsVerified"] = true;
            }
            finally { Directory.Delete(root, recursive: true); }
        });
        Check("E19 trusted executor installation config rejects invalid files and local paths", evidence =>
        {
            var root = Path.Combine(Path.GetTempPath(), "executor-installation-invalid-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var path = Path.Combine(root, "executor-installation.json");
            var hex = new string('a', 64);
            string Shape(string nodeCommand, string helperPath, string manifestPath) =>
                "{\"nodeCommand\":\"" + nodeCommand + "\",\"helperMainPath\":\"" + helperPath + "\",\"manifestPath\":\"" + manifestPath +
                "\",\"nodeSha256\":\"" + hex + "\",\"helperSha256\":\"" + hex + "\",\"manifestSha256\":\"" + hex + "\"}";
            try
            {
                ExpectContract("InvalidContract", () => ExecutorInstallationStore.Load(root, "wsl2"));
                File.WriteAllText(path, "{");
                ExpectContract("InvalidContract", () => ExecutorInstallationStore.Load(root, "wsl2"));
                File.WriteAllText(path, "{\"nodeCommand\":\"node\",\"helperMainPath\":\"/tmp/helper.ts\",\"manifestPath\":\"/tmp/manifest.json\",\"unexpected\":true,\"nodeSha256\":\"" + hex + "\",\"helperSha256\":\"" + hex + "\",\"manifestSha256\":\"" + hex + "\"}");
                ExpectContract("InvalidContract", () => ExecutorInstallationStore.Load(root, "linux-connector"));
                File.WriteAllText(path, Shape("", "/tmp/helper.ts", "/tmp/manifest.json"));
                ExpectContract("InvalidContract", () => ExecutorInstallationStore.Load(root, "linux-connector"));
                File.WriteAllText(path, Shape("node", "missing-helper.ts", "missing-manifest.json"));
                ExpectContract("InvalidContract", () => ExecutorInstallationStore.Load(root, "wsl2"));
                evidence["rejected"] = 5;
            }
            finally { Directory.Delete(root, recursive: true); }
        });
        Check("E19 trusted executor installation pin rejects digest tampering and unpinned local commands", evidence =>
        {
            var root = Path.Combine(Path.GetTempPath(), "executor-installation-pin-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var node = Path.Combine(root, "node-bin");
                var helper = Path.Combine(root, "helper.ts");
                var manifest = Path.Combine(root, "manifest.json");
                File.WriteAllText(node, "node-binary");
                File.WriteAllText(helper, "helper");
                File.WriteAllText(manifest, "manifest");
                var configPath = Path.Combine(root, "executor-installation.json");
                string DigestOf(string file) => Convert.ToHexStringLower(
                    System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)));
                string Esc(string value) => value.Replace("\\", "\\\\");
                string ValidConfig() =>
                    "{\"nodeCommand\":\"" + Esc(node) + "\",\"helperMainPath\":\"" + Esc(helper) +
                    "\",\"manifestPath\":\"" + Esc(manifest) + "\",\"nodeSha256\":\"" + DigestOf(node) +
                    "\",\"helperSha256\":\"" + DigestOf(helper) + "\",\"manifestSha256\":\"" + DigestOf(manifest) + "\"}";
                File.WriteAllText(configPath, ValidConfig());
                File.WriteAllText(helper, "tampered-helper");
                ExpectContract("InvalidContract", () => ExecutorInstallationStore.Load(root, "wsl2"));
                File.WriteAllText(helper, "helper");
                File.WriteAllText(configPath, ValidConfig().Replace(DigestOf(helper), new string('A', 64)));
                ExpectContract("InvalidContract", () => ExecutorInstallationStore.Load(root, "wsl2"));
                File.WriteAllText(configPath, "{\"nodeCommand\":\"" + Esc(node) + "\",\"helperMainPath\":\"" + Esc(helper) +
                    "\",\"manifestPath\":\"" + Esc(manifest) + "\",\"nodeSha256\":\"" + DigestOf(node) +
                    "\",\"manifestSha256\":\"" + DigestOf(manifest) + "\"}");
                ExpectContract("InvalidContract", () => ExecutorInstallationStore.Load(root, "wsl2"));
                File.WriteAllText(configPath, ValidConfig().Replace(Esc(node), "node"));
                ExpectContract("InvalidContract", () => ExecutorInstallationStore.Load(root, "wsl2"));
                evidence["rejected"] = 4;
            }
            finally { Directory.Delete(root, recursive: true); }
        });
        Check("E19 sealed profile version mismatch and malformed digest reject with zero exchange", evidence =>
        {
            var sealedProfile = SealedProfile(Profile());
            var versionMismatch = sealedProfile.Ref with { Version = "2" };
            ExpectContract("AttachmentInvalid", () => LinuxExecutorBridge.VerifySealedProfileBytes(sealedProfile.Bytes, versionMismatch, registry));
            ExpectZeroExchangeDispatch("AttachmentInvalid", sealedProfile.Bytes, versionMismatch, registry, descriptor);

            var malformedDigest = sealedProfile.Ref with { Digest = "NOT-HEX-" + new string('a', 56) };
            ExpectContract("InvalidContract", () => LinuxExecutorBridge.VerifySealedProfileBytes(sealedProfile.Bytes, malformedDigest, registry));
            ExpectZeroExchangeDispatch("InvalidContract", sealedProfile.Bytes, malformedDigest, registry, descriptor);
            evidence["checked"] = 4;
        });
        Check("E19 Host binds workspace operation and live root claim before a single internal envelope", evidence =>
        {
            var scope = Directory.CreateTempSubdirectory("embit-e19-");
            try
            {
                using var host = HostAuthority.Open(scope.CreateSubdirectory("authority").FullName, registry, "0.1.0-1");
                var owner = host.ClaimRoot(scope.CreateSubdirectory("root").FullName).Binding;
                var other = host.ClaimRoot(scope.CreateSubdirectory("other").FullName).Binding;
                var operation = Guid.NewGuid().ToString("D");
                var claim = host.HoldResources(owner, operation, true, null).Single();
                var credentials = new HostCredentialService(scope.CreateSubdirectory("credentials").FullName);
                var created = credentials.Create("executor-ssh", "jdcloud", ["executor"], "{\"destination\":\"jdcloud\"}"u8.ToArray());
                var profile = SealedProfile(Profile() with { CredentialRef = created.Ref.Id });
                File.WriteAllBytes(Path.Combine(scope.FullName, "executor-installation.json"), AuthorityJson.Bytes(Installation()));
                var run = LiveBindingWithProfileRef(profile.Ref) with
                {
                    ProcessClaimId = claim.ClaimId, ParentOperationId = operation,
                    AuthorityBinding = new(owner.RootId, owner.RestoreGeneration, owner.HostAuthorityId, owner.AuthorityEpoch,
                        claim.FencingToken.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                };
                var request = new RootExecutorDispatchRequest(1, "executor.dispatch", "nonce", owner.HostAuthorityId,
                    owner.AuthorityEpoch, owner, "writer", operation, new(run, "/usr/bin/true", []));
                request.ValidateForWorkspace(owner, "writer");
                ExpectContract("OperationConflict", () => request.ValidateForWorkspace(other, "writer"));
                ExpectContract("OperationConflict", () => request.ValidateForWorkspace(owner, "wrong"));
                ExpectContract("OperationConflict", () => (request with { OperationId = "wrong" }).ValidateForWorkspace(owner, "writer"));
                foreach (var invalid in new[] { run.AuthorityBinding with { RootId = other.RootId },
                    run.AuthorityBinding with { RestoreGeneration = "wrong" } })
                {
                    var mismatch = request with { Request = request.Request with { Binding = run with { AuthorityBinding = invalid } } };
                    ExpectContract("OperationConflict", () => mismatch.ValidateForWorkspace(owner, "writer"));
                }
                var events = new List<string>();
                Task<JsonElement> Exchange(object envelope)
                {
                    var outer = JsonSerializer.SerializeToElement(envelope, AuthorityJson.Options);
                    Require(outer.Text("name") == "executor.internal", "Missing executor.internal envelope");
                    var command = outer.GetProperty("request");
                    var method = command.Text("method") ?? command.Text("name") ?? "";
                    events.Add(method);
                    return Task.FromResult(method switch
                    {
                        "executor.session.open" => Parse("{\"sessionId\":\"session\"}"),
                        "inspect" => InspectFacts(),
                        "prepare" or "run" or "executor.session.close" => Parse("{}"),
                        "status" => RunView(run, []),
                        _ => throw new InvalidOperationException("Unexpected executor command " + method),
                    });
                }
                WithContentStore(profile, profile.Ref.Digest, profile.Bytes, contentRoot =>
                {
                    ExecutorDispatchResult Dispatch(RootOwnerBinding root, ExecutorRunBinding binding, ExecutorOutputTransfer? outputs = null) =>
                        HostSessionRuntime.DispatchExecutorAsync(request.Request with { Binding = binding }, host, root, registry,
                            contentRoot, scope.FullName, credentials, Exchange, outputs).GetAwaiter().GetResult();
                    var missing = new ExecutorOutputTransfer(_ => Task.FromResult<ExecutorOutputManifest?>(null),
                        (_, _) => throw new InvalidOperationException("No Host output was authorized"));
                    ExpectContract("HostAuthorityUnavailable", () => Dispatch(owner, run, missing with { StageAsync = null! }));
                    ExpectContract("OperationConflict", () => Dispatch(owner, run with
                        { AuthorityBinding = run.AuthorityBinding with { RootId = other.RootId } }, missing));
                    ExpectContract("OperationConflict", () => Dispatch(other, run with
                        { AuthorityBinding = run.AuthorityBinding with { RootId = other.RootId, RestoreGeneration = other.RestoreGeneration } }));
                    ExpectContract("OperationConflict", () => Dispatch(owner, run with { ParentOperationId = Guid.NewGuid().ToString("D") }));
                    Require(events.Count == 0, "Foreign claim reached workspace");
                    var referenced = run with { OutputManifestRef = Ref, ExecutorReceiptRef = Ref };
                    Require(Dispatch(owner, referenced).Status == "succeeded", "Host dispatch did not complete");
                    Require(events.SequenceEqual(["executor.session.open", "inspect", "prepare", "run", "status", "executor.session.close"]),
                        "Host command sequence differs");
                    evidence["events"] = events.ToArray();
                    events.Clear();
                    ExpectContract("AttachmentInvalid", () => Dispatch(owner, referenced, missing));
                    Require(!events.Contains("readArtifactChunk"), "Request references independently authorized a transfer");
                });
            }
            finally { scope.Delete(true); }
        });
        Check("E19 dispatch composition loads sealed profile and sequences internal exchange", evidence =>
        {
            var credDir = Directory.CreateDirectory(Path.Combine(
                Path.GetTempPath(), "embit-dispatch-comp-" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                var credentials = new HostCredentialService(credDir);
                var created = credentials.Create("executor-ssh", "jdcloud", ["executor"],
                    Encoding.UTF8.GetBytes("{\"destination\":\"jdcloud\"}"));
                var sealedProfile = SealedProfile(Profile() with { CredentialRef = created.Ref.Id });
                WithContentStore(sealedProfile, sealedProfile.Ref.Digest, sealedProfile.Bytes, contentRoot =>
                {
                    var names = new List<string>();
                    var events = new List<string>();
                    Task<JsonElement> Exchange(object request)
                    {
                        var element = JsonSerializer.SerializeToElement(request, AuthorityJson.Options);
                        Require(element.GetProperty("name").GetString() == "executor.internal", "exchange envelope differs");
                        var inner = element.GetProperty("request");
                        var methodName = inner.GetProperty("name").GetString() ?? "";
                        names.Add(methodName);
                        events.Add(inner.Text("method") ?? methodName);
                        return Task.FromResult(methodName switch
                        {
                            "executor.session.open" => Parse("{\"sessionId\":\"session-comp\"}"),
                            "executor.session.invoke" => inner.GetProperty("method").GetString() switch
                            {
                                "inspect" => InspectFacts(),
                                "prepare" => Parse("{\"status\":\"prepared\"}"),
                                "run" => Parse("{\"status\":\"running\"}"),
                                "status" => RunView(LiveBinding(), []),
                                _ => Parse("{}"),
                            },
                            "executor.session.close" => Parse("{}"),
                            _ => Parse("{}"),
                        });
                    }
                    var service = new ExecutorDispatchService(registry, contentRoot, Installation(), credentials,
                        Exchange,
                        () => { events.Add("descriptor"); return descriptor; },
                        _ => { events.Add("claim"); return 7; });
                    var result = service.DispatchAsync(new ExecutorDispatchRequest(
                        LiveBindingWithProfileRef(sealedProfile.Ref), "/usr/bin/true", [], null)).GetAwaiter().GetResult();
                    Require(result.Status == "succeeded" && result.ExitCode == 0 && !result.TimedOut,
                        "composition result differs");
                    Require(names.SequenceEqual(new[]
                    {
                        "executor.session.open", "executor.session.invoke", "executor.session.invoke",
                        "executor.session.invoke", "executor.session.invoke", "executor.session.close",
                    }), "composition exchange sequence differs");
                    Require(events.SequenceEqual(["descriptor", "claim", "executor.session.open", "inspect",
                        "descriptor", "claim", "prepare", "descriptor", "claim", "run", "descriptor", "claim", "status",
                        "descriptor", "claim", "executor.session.close", "descriptor", "claim"]),
                        "descriptor and claim must be refreshed through session close");
                    evidence["exchanges"] = names.Count;
                    string[] sequence = ["executor.session.open", "inspect", "prepare", "run", "status", "executor.session.close"];
                    foreach (var after in sequence.Skip(1))
                    {
                        foreach (var staleEpoch in new[] { true, false })
                        {
                            events.Clear();
                            var stale = new ExecutorDispatchService(registry, contentRoot, Installation(), credentials, Exchange,
                                () => staleEpoch && events.Contains(after) ? descriptor with { AuthorityEpoch = "epoch-2" } : descriptor,
                                _ => !staleEpoch && events.Contains(after) ? 8 : 7);
                            ExpectContract(staleEpoch ? "OwnerEpochStale" : "OperationConflict", () => stale.DispatchAsync(
                                new ExecutorDispatchRequest(LiveBindingWithProfileRef(sealedProfile.Ref), "/usr/bin/true", []))
                                .GetAwaiter().GetResult());
                            var expected = sequence.TakeWhile(name => name != after).Append(after);
                            if (after != "executor.session.close") expected = expected.Append("executor.session.close");
                            Require(events.SequenceEqual(expected),
                                "dispatch continued after the authority or claim changed");
                        }
                    }
                    evidence["changesRejected"] = (sequence.Length - 1) * 2;
                });
            }
            finally { Directory.Delete(credDir, recursive: true); }
        });
        Check("E19 dispatch stages only a complete Host-authorized output set from the live session", evidence =>
        {
            const string digest = "ca978112ca1bbdcafac231b39a23dc4da786eff8147c4e72b9807785afee48bb";
            var profile = Profile() with { Kind = "wsl2", CredentialRef = null,
                Identity = Profile().Identity with { SshHostKeyDigest = null, SshHostPublicKey = null, WslVersion = 2 } };
            var sealedProfile = SealedProfile(profile);
            WithContentStore(sealedProfile, sealedProfile.Ref.Digest, sealedProfile.Bytes, root =>
            {
                var live = LiveBindingWithProfileRef(sealedProfile.Ref) with { OutputManifestRef = Ref };
                var request = new ExecutorDispatchRequest(live, "/usr/bin/true", ["--build"]);
                var valid = new ExecutorOutputManifest(live, request.Executable, ["--build"],
                    [new("out/app.bin", digest), new("app.log", digest)]);
                ExecutorOutputManifest? manifest = valid;
                var status = "succeeded";
                var failureCode = 1;
                string? signal = null;
                var events = new List<string>();
                string? revokeAt = null;
                Task<JsonElement> Exchange(object envelope)
                {
                    var command = JsonSerializer.SerializeToElement(envelope, AuthorityJson.Options).Field("request");
                    var method = command.Text("method") ?? command.GetProperty("name").GetString()!;
                    if (method == "readArtifactChunk")
                    {
                        var path = command.Field("params").GetProperty("path").GetString()!;
                        events.Add(path);
                        return Task.FromResult(JsonSerializer.SerializeToElement(new { path, remoteRunId = live.RemoteRunId,
                            offset = 0, size = 1, contentBase64 = "YQ==", sha256 = digest, chunkSha256 = digest }));
                    }
                    events.Add(method);
                    return Task.FromResult(method switch
                    {
                        "executor.session.open" => Parse("{\"sessionId\":\"outputs\"}"),
                        "inspect" => InspectFacts(),
                        "status" => RunView(live, request.Args, status, failureCode: failureCode, signal: signal),
                        _ => Parse("{}"),
                    });
                }
                var outputs = new ExecutorOutputTransfer(run =>
                {
                    Require(run == live, "Host resolved a different run");
                    events.Add("resolve");
                    return Task.FromResult<ExecutorOutputManifest?>(manifest);
                }, (run, batch) =>
                {
                    events.Add("stage");
                    Require(run == live && batch.Select(file => file.Path).SequenceEqual(["out/app.bin", "app.log"]) &&
                        batch.All(file => file.Sha256 == digest && file.Content.Span.SequenceEqual("a"u8)),
                        "staged output set differs");
                    return Task.CompletedTask;
                });
                var credentials = new HostCredentialService(Path.Combine(root, "credentials"));
                ExecutorDispatchResult Dispatch(ExecutorOutputTransfer? transfer)
                {
                    events.Clear();
                    var service = new ExecutorDispatchService(registry, root, Installation(), credentials, Exchange,
                        () => descriptor, _ => revokeAt is not null && events.Contains(revokeAt) ? 8 : 7, transfer);
                    return service.DispatchAsync(request).GetAwaiter().GetResult();
                }
                Require(Dispatch(null).Status == "succeeded" && events.Count == 6,
                    "request outputManifestRef independently triggered transfer");
                Require(Dispatch(outputs) == new ExecutorDispatchResult("succeeded", 0, false) && events.SequenceEqual(
                    ["executor.session.open", "inspect", "prepare", "run", "status", "resolve", "out/app.bin",
                        "app.log", "executor.session.close", "stage"]), "Host output handoff sequence differs");
                evidence["events"] = events.ToArray();
                ExpectContract("OperationConflict", () => Dispatch(outputs with
                {
                    StageAsync = (_, _) =>
                    {
                        events.Add("stage-failure");
                        return Task.FromException(new ContractError("OperationConflict"));
                    },
                }));
                Require(events[^2] == "executor.session.close" && events[^1] == "stage-failure" &&
                    events.Count(name => name == "run") == 1 && events.Count(name => name == "stage-failure") == 1,
                    "receiver failure caused a replay");
                ExecutorOutputManifest?[] invalid = [null, valid with { Binding = live with { RemoteRunId = "other" } },
                    valid with { Executable = "other" }, valid with { Args = [] }, valid with { Files = [] },
                    valid with { Files = [valid.Files[0], valid.Files[0]] }, valid with { Files = [new("../app", digest)] },
                    valid with { Files = [valid.Files[0], new("/app", digest)] }, valid with { Files = [new("app", "bad")] }];
                foreach (var candidate in invalid)
                {
                    manifest = candidate;
                    ExpectContract("AttachmentInvalid", () => Dispatch(outputs));
                    Require(events.Count == 7 && events[^2] == "resolve" && events[^1] == "executor.session.close",
                        "invalid manifest reached the reader or receiver");
                }
                evidence["invalidManifests"] = invalid.Length;
                manifest = valid with { Files = [valid.Files[0], new("app.log", new string('0', 64))] };
                ExpectContract("AttachmentInvalid", () => Dispatch(outputs));
                Require(events[^2] == "app.log" && events[^1] == "executor.session.close" && !events.Contains("stage"),
                    "self-consistent but unauthorized content was staged");
                manifest = valid;
                foreach (var step in new[] { "resolve", "out/app.bin", "app.log", "executor.session.close", "stage" })
                {
                    revokeAt = step;
                    ExpectContract("OperationConflict", () => Dispatch(outputs));
                    Require(events.Count(name => name == "executor.session.close") == 1 &&
                        (step == "stage" ? events[^1] == "stage" : !events.Contains("stage")) &&
                        (step is "stage" or "executor.session.close" || events[^2] == step), "continued after revocation");
                }
                revokeAt = null;
                foreach (var failed in new[] { "failed", "cancelled" })
                {
                    status = failed;
                    Require(Dispatch(outputs).Status == status && events.Count == 6, "unsuccessful run resolved outputs");
                }
                status = "failed";
                failureCode = 5;
                var findings = valid with { ErcViolations = true, Files = [new("root.erc.json", digest)] };
                var failedCheck = new ExecutorDispatchResult("failed", 5, false);
                foreach (var untrusted in new[] { null, valid, findings with { ErcViolations = false } })
                {
                    manifest = untrusted;
                    Require(Dispatch(outputs) == failedCheck && events.Count == 7 && events[^2] == "resolve",
                        "exit code or report path authorized an ERC transfer");
                }
                foreach (var invalidReport in new[] { valid with { ErcViolations = true },
                    findings with { Files = [valid.Files[0]] }, findings with { Binding = live with { RemoteRunId = "other" } } })
                {
                    manifest = invalidReport;
                    ExpectContract("AttachmentInvalid", () => Dispatch(outputs));
                    Require(events.Count == 7 && events[^2] == "resolve", "invalid ERC manifest reached the reader");
                }
                manifest = findings;
                signal = "SIGTERM";
                Require(Dispatch(outputs) == failedCheck && events.Count == 6, "signalled failure authorized findings");
                signal = null;
                status = "succeeded";
                ExpectContract("AttachmentInvalid", () => Dispatch(outputs));
                Require(events.Count == 7 && events[^2] == "resolve", "success accepted a violations receipt");
                status = "failed";
                var ercOutputs = outputs with { StageAsync = (run, batch) =>
                {
                    events.Add("stage");
                    Require(run == live && batch.Count == 1 && batch[0].Path == "root.erc.json" && batch[0].Sha256 == digest,
                        "wrong ERC transfer");
                    return Task.CompletedTask;
                } };
                Require(Dispatch(ercOutputs) == failedCheck && events.SequenceEqual(["executor.session.open", "inspect",
                    "prepare", "run", "status", "resolve", "root.erc.json", "executor.session.close", "stage"]),
                    "trusted ERC transfer did not preserve the failed run");
                evidence["ercEvents"] = events.ToArray();
            });
        });
        Check("E19 dispatch composition rejects tampered profile, stale fencing and missing credential before exchange", evidence =>
        {
            var credDir = Directory.CreateDirectory(Path.Combine(
                Path.GetTempPath(), "embit-dispatch-comp2-" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                var credentials = new HostCredentialService(credDir);
                var created = credentials.Create("executor-ssh", "jdcloud", ["executor"],
                    Encoding.UTF8.GetBytes("{\"destination\":\"jdcloud\"}"));
                var sealedProfile = SealedProfile(Profile() with { CredentialRef = created.Ref.Id });
                var tampered = TamperSealedString(sealedProfile.Bytes,
                    "\"remoteRoot\":\"/srv/chipdeck/runs\"", "\"remoteRoot\":\"/srv/evil/runs\"");
                var exchangeCount = 0;
                var descriptorCalls = 0;
                var claimCalls = 0;
                Task<JsonElement> CountingExchange(object _)
                {
                    exchangeCount++;
                    return Task.FromResult(Parse("{}"));
                }
                ExecutorDispatchService Service(string contentRoot, HostCredentialService serviceCredentials, long fencing) =>
                    new(registry, contentRoot, Installation(), serviceCredentials, CountingExchange,
                        () => { descriptorCalls++; return descriptor; },
                        _ => { claimCalls++; return fencing; });
                ExecutorDispatchRequest Request() => new(
                    LiveBindingWithProfileRef(sealedProfile.Ref), "/usr/bin/true", [], null);

                WithContentStore(sealedProfile, sealedProfile.Ref.Digest, tampered, contentRoot =>
                {
                    ExpectContract("AttachmentInvalid",
                        () => Service(contentRoot, credentials, 7).DispatchAsync(Request()).GetAwaiter().GetResult());
                });
                Require(exchangeCount == 0, "tampered sealed profile reached exchange");
                Require(descriptorCalls == 0 && claimCalls == 0,
                    "sealed verification must precede descriptor/claim providers");
                WithContentStore(sealedProfile, sealedProfile.Ref.Digest, sealedProfile.Bytes, contentRoot =>
                {
                    ExpectContract("OperationConflict",
                        () => Service(contentRoot, credentials, 999).DispatchAsync(Request()).GetAwaiter().GetResult());
                });
                Require(exchangeCount == 0, "stale fencing reached exchange");
                Require(descriptorCalls == 1 && claimCalls == 1, "providers must run once for stale fencing case");
                descriptorCalls = 0;
                claimCalls = 0;
                WithContentStore(sealedProfile, sealedProfile.Ref.Digest, sealedProfile.Bytes, contentRoot =>
                {
                    var failing = new ExecutorDispatchService(registry, contentRoot, Installation(), credentials,
                        CountingExchange, () => throw new ContractError("OwnerEpochStale"), _ => 7);
                    ExpectContract("OwnerEpochStale",
                        () => failing.DispatchAsync(Request()).GetAwaiter().GetResult());
                });
                Require(exchangeCount == 0, "descriptor provider failure reached exchange");
                var emptyCredentials = new HostCredentialService(credDir + "-empty");
                try
                {
                    WithContentStore(sealedProfile, sealedProfile.Ref.Digest, sealedProfile.Bytes, contentRoot =>
                    {
                        ExpectContract("CredentialUnavailable",
                            () => Service(contentRoot, emptyCredentials, 7).DispatchAsync(Request()).GetAwaiter().GetResult());
                    });
                }
                finally { Directory.Delete(credDir + "-empty", recursive: true); }
                Require(exchangeCount == 0, "missing credential reached exchange");
                evidence["rejectedBeforeExchange"] = 4;
            }
            finally { Directory.Delete(credDir, recursive: true); }
        });

        if (Environment.GetEnvironmentVariable("EMBIT_TEST_EXECUTOR_FIXTURE") is { } fixture)
        {
            Check("E19 local Host workspace and helper transfer a multi-frame artifact", evidence =>
                CheckLocalTransferAsync(fixture, registry, evidence).GetAwaiter().GetResult());
            Check("E19 authenticated dispatch can return after the two-second handshake budget", evidence =>
                CheckDispatchTimeoutAsync(fixture, registry, evidence).GetAwaiter().GetResult());
        }

        return results;

        void Check(string name, Action<Dictionary<string, object?>> action)
        {
            var evidence = new Dictionary<string, object?>();
            try { action(evidence); results.Add(new(name, true, null, evidence)); }
            catch (Exception error) { results.Add(new(name, false, error.ToString(), evidence)); }
        }
    }

    private sealed record LocalFixture(string Node, string NodeDigest, string Runtime, string RuntimeDigest,
        string Helper, string Manifest);

    private static async Task CheckDispatchTimeoutAsync(string fixture, ContractRegistry registry, Dictionary<string, object?> evidence)
    {
        var input = AuthorityJson.Read<LocalFixture>(Encoding.UTF8.GetBytes(fixture));
        var scope = Directory.CreateTempSubdirectory("e19-deadline-");
        using var host = HostAuthority.Open(scope.CreateSubdirectory("authority").FullName, registry, "0.1.0-1");
        var root = scope.CreateSubdirectory("root").FullName;
        var owner = host.ClaimRoot(root).Binding;
        var script = Path.Combine(scope.FullName, "dispatch.mjs");
        await File.WriteAllTextAsync(script, """
            import { readSync, writeSync } from 'node:fs';
            import { pathToFileURL } from 'node:url';
            const { AuthorityRootPipe } = await import(pathToFileURL(process.argv[2]));
            function read(n) {
                const b = Buffer.alloc(n);
                for (let p = 0; p < n;) {
                    const count = readSync(0, b, p, n-p, null);
                    if (!count) throw Error('unexpected eof');
                    p += count;
                }
                return b;
            }
            const c = JSON.parse(read(read(4).readUInt32LE()));
            const pipe = new AuthorityRootPipe(c.endpoint, c.owner, c.claimId, Buffer.from(c.key, 'hex'));
            const reply = await pipe.dispatchExecutor(c.request).catch(e => ({ error: e.code }));
            pipe.dispose();
            const data = Buffer.from(JSON.stringify(reply));
            const header = Buffer.alloc(4);
            header.writeUInt32LE(data.length);
            writeSync(1, Buffer.concat([header, data]));
            """);
        using var channel = new WorkspaceBootstrapChannel();
        var client = Path.Combine(input.Runtime, "packages/workspace-service/src/operations/authority-root-pipe.ts");
        var writer = host.PrepareRootProcess(owner, Guid.NewGuid().ToString("D"),
            new AgentLauncher.Core.CommandSpec(input.Node, [script, client], "exe"), root, [], input.NodeDigest,
            channel.ChildHandles, workspaceWriter: true);
        channel.ReleaseChildHandles();
        host.ResumeRootProcess(owner, writer.ClaimId);
        var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var operation = Guid.NewGuid().ToString("D");
        var claim = host.HoldResources(owner, operation, true, null).Single();
        var run = Binding() with
        {
            ParentOperationId = operation, RemoteRunId = Guid.NewGuid().ToString("D"), ProcessClaimId = claim.ClaimId,
            AuthorityBinding = new(owner.RootId, owner.RestoreGeneration, owner.HostAuthorityId, owner.AuthorityEpoch,
                claim.FencingToken.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        };
        var calls = 0;
        using var server = new AuthorityPipeServer(host, [writer.Process], root: new(writer, key), executorDispatch: async request =>
        {
            Require(request.Binding == run && request.TimeoutMs == 5000, "dispatch request identity or budget changed");
            calls++;
            await Task.Delay(2300);
            return new ExecutorDispatchResult("succeeded", 0, false);
        });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await AuthorityPipeFrame.WriteAsync(channel.ToChild, AuthorityJson.Bytes(new { server.Endpoint, owner, writer.ClaimId,
            key = Convert.ToHexStringLower(key), request = new ExecutorDispatchRequest(run, "/usr/bin/true", [], 5000) }), deadline.Token);
        var result = WireJson.Parse(await AuthorityPipeFrame.ReadAsync(channel.FromChild, deadline.Token).WaitAsync(deadline.Token));
        Require(calls == 1 && result.Text("status") == "succeeded" && result.Integer("exitCode") == 0 &&
            result.Field("timedOut").ValueKind == JsonValueKind.False,
            $"Expected one delayed dispatch reply, received {result.Text("error")} after {calls} calls");
        evidence["calls"] = calls;
        evidence["delayMs"] = 2300;
    }

    private static async Task CheckPromptDeadlineAsync(HostAuthority host, RootProcessClaim writer,
        Dictionary<string, object?> evidence)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var sessionId = Guid.NewGuid().ToString("D");
        var operationId = Guid.NewGuid().ToString("D");
        var calls = 0;
        using var server = new AuthorityPipeServer(host, [], userSession: new(writer, async (name, request) =>
        {
            Require(name == "session.prompt" && request.Text("operationId") == operationId, "Unexpected session command");
            calls++;
            await Task.Delay(2300, deadline.Token);
            throw new ContractError("OperationConflict");
        }));
        using var pipe = new NamedPipeClientStream(".", server.Endpoint, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(deadline.Token);
        var nonce = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var message = new UserSessionRequest(1, "session.prompt", nonce, host.Descriptor.AuthorityId,
            host.Descriptor.AuthorityEpoch, writer.Owner, JsonSerializer.SerializeToElement(new
            {
                sessionId, operationId, prompt = "test",
                submission = new { sessionId, operationId, draftId = Guid.NewGuid().ToString("D"), draftRevision = 1,
                    submittedContentDigest = WireJson.Hash("test"u8.ToArray()) },
            }, AuthorityJson.Options));
        await AuthorityPipeFrame.WriteAsync(pipe, AuthorityJson.Bytes(message), deadline.Token);
        var reply = AuthorityJson.Read<UserSessionResponse>(await AuthorityPipeFrame.ReadAsync(pipe, deadline.Token));
        Require(calls == 1 && reply.Nonce == nonce && reply.Error == "OperationConflict" && reply.Result is null,
            "Delayed prompt refusal was lost or misrouted");
        evidence["sessionPromptRefusalDelayMs"] = 2300;
    }

    private static async Task CheckLocalTransferAsync(string fixture, ContractRegistry registry, Dictionary<string, object?> evidence)
    {
        var input = AuthorityJson.Read<LocalFixture>(Encoding.UTF8.GetBytes(fixture));
        var scope = Directory.CreateTempSubdirectory("e19-");
        using var host = HostAuthority.Open(scope.CreateSubdirectory("authority").FullName, registry, "0.1.0-1");
        var owner = host.ClaimRoot(scope.CreateSubdirectory("root").FullName).Binding;
        using var workspace = await WorkspaceBootstrap.BindAsync(host, owner, Guid.NewGuid().ToString("D"),
            input.Node, input.NodeDigest, input.Runtime, input.RuntimeDigest, [], true);
        await workspace.AttachRootControlAsync(host);
        await CheckPromptDeadlineAsync(host, workspace.Claim, evidence);
        var operation = Guid.NewGuid().ToString("D");
        var claim = host.HoldResources(owner, operation, true, null).Single();
        var profile = SealedProfile(Profile() with
        {
            Kind = "wsl2", CredentialRef = null, RemoteRoot = scope.CreateSubdirectory("remote").FullName,
            Identity = Profile().Identity with { SshHostKeyDigest = null, SshHostPublicKey = null, WslVersion = 2 },
        });
        var content = scope.CreateSubdirectory("content");
        await File.WriteAllBytesAsync(Path.Combine(content.FullName, "state.json"), ContentStoreState(profile, profile.Ref.Digest));
        await File.WriteAllBytesAsync(Path.Combine(content.CreateSubdirectory("blobs").FullName, profile.Ref.Digest), profile.Bytes);
        var installation = new ExecutorInstallation(input.Node, input.Helper, input.Manifest, input.NodeDigest,
            WireJson.Hash(File.ReadAllBytes(input.Helper)), WireJson.Hash(File.ReadAllBytes(input.Manifest)));
        await File.WriteAllBytesAsync(Path.Combine(scope.FullName, "executor-installation.json"), AuthorityJson.Bytes(installation));
        var run = Binding() with
        {
            ExecutorProfileRef = profile.Ref,
            ProcessClaimId = claim.ClaimId, ParentOperationId = operation, RemoteRunId = Guid.NewGuid().ToString("D"),
            AuthorityBinding = new(owner.RootId, owner.RestoreGeneration, owner.HostAuthorityId, owner.AuthorityEpoch,
                claim.FencingToken.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        };
        var offsets = new List<int>();
        long? toolPid = null;
        var closed = false;
        async Task<JsonElement> Exchange(object envelope)
        {
            var command = JsonSerializer.SerializeToElement(envelope, AuthorityJson.Options).Field("request");
            // The Windows test helper cannot probe /etc/machine-id or the Linux boot ID.
            if (command.Text("method") == "inspect") return InspectFacts();
            var result = await workspace.ExchangeControlAsync(envelope);
            if (command.Text("name") == "executor.session.close") closed = true;
            if (command.Text("method") == "status") toolPid = result.Integer("pid");
            if (result.Has("chunkSha256")) offsets.Add(result.Field("offset").GetInt32());
            return result;
        }
        const string script = "const data=Buffer.alloc(1179653); for(let i=0;i<data.length;i++)data[i]=i%251; " +
            "require('node:fs').writeFileSync('../output/image.bin',data)";
        const string digest = "5482f3bf328c2c5f35bb2c09e5ab9cb969b67a9da9081e584c9bd47a712d4dce";
        var manifest = new ExecutorOutputManifest(run, input.Node, ["-e", script], [new("image.bin", digest)]);
        ExecutorVerifiedOutput? artifact = null;
        var outputs = new ExecutorOutputTransfer(id => Task.FromResult(id == run ? manifest : null), (id, files) =>
        {
            Require(id == run && closed && artifact is null, "Output transfer must stage once after session close");
            artifact = files.Single();
            return Task.CompletedTask;
        });
        var credentials = new HostCredentialService(scope.CreateSubdirectory("credentials").FullName);
        var result = await HostSessionRuntime.DispatchExecutorAsync(new(run, input.Node, ["-e", script]), host, owner,
            registry, content.FullName, scope.FullName, credentials, Exchange, outputs);
        Require(result == new ExecutorDispatchResult("succeeded", 0, false) && artifact?.Sha256 == digest && toolPid > 0,
            "The installed helper did not deliver the expected test artifact.");
        var bytes = artifact!.Content.ToArray();
        Require(offsets.SequenceEqual([0, 393216, 786432, 1179648]) && bytes.Length == 1179653 &&
            !bytes.Where((value, index) => value != index % 251).Any(), "The transferred artifact differs from the test pattern.");
        evidence["bytes"] = bytes.Length;
        evidence["sha256"] = artifact.Sha256;
        evidence["offsets"] = offsets;
        evidence["workspacePid"] = workspace.Claim.Process.Identity.Pid;
        evidence["toolPid"] = toolPid;
        evidence["inspect"] = "fixture";
        evidence["manifest"] = "fixture";
    }

    private static ExecutorInstallation Installation() => new(
        "/opt/node/bin/node", "/opt/embit/helper/src/main.ts", "/opt/embit/helper/executor-manifest.json",
        new string('1', 64), Profile().AgentBinaryDigest, new string('3', 64));

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static JsonElement InspectFacts() => Parse(InspectJson());

    private static JsonElement RunView(ExecutorRunBinding run, string[] args, string status = "succeeded",
        string executable = "/usr/bin/true", int failureCode = 1, string? signal = null) => JsonSerializer.SerializeToElement(new
        {
            run.RemoteRunId, status, executable, args, authority = run.AuthorityBinding,
            toolId = "true", toolSha256 = new string('a', 64), createdAt = "2026-12-12T00:00:00.000Z",
            exitCode = status is "running" or "prepared" or "unknown" ? (int?)null : status == "failed" ? failureCode : 0,
            signal,
        }, AuthorityJson.Options);

    private static string InspectJson(
        string protocol = "1", string hostId = "machine-1", string bootId = "boot-1", string? distributionId = "ubuntu",
        string userId = "dev", string filesystemIdentity = "statfs:4208:4096", bool caseSensitive = true,
        bool symlinks = true, bool unixModes = true, long freeBytes = 1073741824L, bool extraField = false)
    {
        var distribution = distributionId is null ? "" : $",\"distributionId\":\"{distributionId}\"";
        var extra = extraField ? ",\"unexpected\":true" : "";
        return $"{{\"agentProtocolVersion\":\"{protocol}\",\"identity\":{{\"hostId\":\"{hostId}\",\"bootId\":\"{bootId}\",\"userId\":\"{userId}\"{distribution}}},\"filesystem\":{{\"identity\":\"{filesystemIdentity}\",\"caseSensitive\":{caseSensitive.ToString().ToLowerInvariant()},\"symlinks\":{symlinks.ToString().ToLowerInvariant()},\"unixModes\":{unixModes.ToString().ToLowerInvariant()},\"freeBytes\":{freeBytes}}},\"capabilities\":[]{extra}}}";
    }

    private static ExecutorRunBinding Binding() => new(
        Ref, "op-1", "run-1", "boot-1", "claim-1",
        new ExecutorAuthorityBinding("root-1", "gen-1", "authority-1", "epoch-1", "token-1"), Ref);

    private static ExecutorRunBinding LiveBinding() => new(
        Ref, "op-1", "run-1", "boot-1", "claim-1",
        new ExecutorAuthorityBinding("root-1", "gen-1", "authority-1", "epoch-1", "7"), Ref);

    private sealed class FakeCredentialResolver : IExecutorCredentialResolver
    {
        internal string Seen = "";

        public ExecutorSshConnection Resolve(string credentialRef)
        {
            Seen = credentialRef;
            return new ExecutorSshConnection("jdcloud", null, null);
        }
    }

    private static LinuxBuildExecutorProfile Profile() => new(
        "profile-1", 1, "linux-connector",
        new LinuxExecutorIdentity("machine-1", "boot-1", "ubuntu", null,
            "SHA256:bbXpuKG6zhzdmnxq256TlqzFBzRl2f6OOg722cYNbU8",
            "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAINdamAGCsQq31Uv+08lkBzoO4XLz2qYjJa8CGmj3B1Ea", "dev"),
        "1", new string('b', 64), "cred-1", "/srv/chipdeck/runs",
        new LinuxFilesystemFacts("statfs:4208:4096", true, true, true, 1073741824L),
        Ref, Ref, ["yocto", "buildroot"]);

    private static ExecutorRunBinding LiveBindingWithProfileRef(ImmutableReference profileRef) => new(
        profileRef, "op-1", "run-1", "boot-1", "claim-1",
        new ExecutorAuthorityBinding("root-1", "gen-1", "authority-1", "epoch-1", "7"), Ref);

    private static (byte[] Bytes, ImmutableReference Ref) SealedProfile(LinuxBuildExecutorProfile profile)
    {
        var bytes = WireJson.Canonicalize(AuthorityJson.Bytes(profile));
        var digest = WireJson.Digest(bytes);
        var reference = new ImmutableReference(
            "22222222-2222-4222-8222-222222222222",
            profile.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture),
            digest);
        return (bytes, reference);
    }

    private static byte[] TamperSealedString(byte[] bytes, string original, string replacement)
    {
        var json = Encoding.UTF8.GetString(bytes);
        var index = json.IndexOf(original, StringComparison.Ordinal);
        if (index < 0) throw new InvalidOperationException($"Missing sealed fragment: {original}");
        return Encoding.UTF8.GetBytes(json.Replace(original, replacement, StringComparison.Ordinal));
    }

    private static void WithContentStore((byte[] Bytes, ImmutableReference Ref) profile, string? recordDigest, byte[] blob,
        Action<string> action)
    {
        var root = Path.Combine(Path.GetTempPath(), "sealed-profile-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "blobs"));
        try
        {
            File.WriteAllBytes(Path.Combine(root, "state.json"), ContentStoreState(profile, recordDigest));
            File.WriteAllBytes(Path.Combine(root, "blobs", profile.Ref.Digest), blob);
            action(root);
        }
        finally { Directory.Delete(root, true); }
    }

    private static byte[] ContentStoreState((byte[] Bytes, ImmutableReference Ref) profile, string? recordDigest)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1,
            lastSequence = 0,
            entries = recordDigest is null ? Array.Empty<object>() : new object[]
            {
                new { artifactId = profile.Ref.Id, version = profile.Ref.Version, digest = recordDigest, state = "sealed" }
            }
        }, AuthorityJson.Options);
        var checksum = WireJson.Digest(payload);
        using var payloadDocument = JsonDocument.Parse(payload);
        var state = JsonSerializer.SerializeToUtf8Bytes(new { payload = payloadDocument.RootElement, checksum }, AuthorityJson.Options);
        return WireJson.Canonicalize(state);
    }

    private static void ExpectZeroExchangeDispatch(
        string code,
        byte[] sealedBytes,
        ImmutableReference profileRef,
        ContractRegistry registry,
        HostAuthorityDescriptor descriptor)
    {
        var exchangeCount = 0;
        Task<JsonElement> Exchange(object _)
        {
            exchangeCount++;
            return Task.FromResult(Parse("{}"));
        }
        try
        {
            LinuxExecutorDispatch.DispatchAsync(
                Exchange, registry, () => descriptor, _ => 7, sealedBytes, profileRef, LiveBindingWithProfileRef(profileRef),
                Installation(), new FakeCredentialResolver(), "/usr/bin/true", Array.Empty<string>(), TimeSpan.FromSeconds(5))
                .GetAwaiter().GetResult();
            throw new InvalidOperationException($"Expected ContractError {code}.");
        }
        catch (ContractError error) when (error.Code == code) { }
        Require(exchangeCount == 0, $"expected zero exchanges, got {exchangeCount}");
    }

    private static void ExpectContract(string code, Action action)
    {
        try { action(); }
        catch (ContractError error) when (error.Code == code) { return; }
        throw new InvalidOperationException($"Expected ContractError {code}.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
