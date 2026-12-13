using System.Text;
using System.Text.Json;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Credentials;
using AgentLauncher.Host.Executors;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Tests;

// Pure fixtures for the E19-A Linux executor bridge and dispatch control.
// They prove schema/epoch/fencing gates and request/response composition
// through a fake exchange; no helper process, SSH session or Host authority
// state is involved.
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
                && ssh.NodeCommand == installation.NodeCommand, "ssh control connection differs");
            var local = LinuxExecutorDispatch.BuildConnection(
                Profile() with { Kind = "wsl2", CredentialRef = null }, installation, resolver);
            Require(local.Kind == "local" && local.Destination is null, "local control connection differs");
            ExpectContract("InvalidContract", () => LinuxExecutorDispatch.BuildConnection(
                Profile() with { CredentialRef = null }, installation, resolver));
            evidence["kinds"] = new[] { ssh.Kind, local.Kind };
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
                    "status" => Parse("{\"status\":\"succeeded\",\"exitCode\":0}"),
                    _ => Parse("{}"),
                });
            }
            var result = LinuxExecutorDispatch.DispatchAsync(
                Exchange, registry, descriptor, 7, Profile(), LiveBinding(), Installation(),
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
                    Exchange, registry, descriptor, 7, Profile(), LiveBinding(), Installation(),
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

        Check("E19 dispatch reports timeout without inventing a terminal status", evidence =>
        {
            var closeCount = 0;
            var nowCalls = 0;
            Task<JsonElement> Exchange(object request)
            {
                var element = JsonSerializer.SerializeToElement(request, AuthorityJson.Options);
                var name = element.GetProperty("name").GetString();
                if (name == "executor.session.open") return Task.FromResult(Parse("{\"sessionId\":\"session-timeout\"}"));
                if (name == "executor.session.close") { closeCount++; return Task.FromResult(Parse("{}")); }
                if (element.GetProperty("method").GetString() == "inspect") return Task.FromResult(InspectFacts());
                return Task.FromResult(Parse("{\"status\":\"running\"}"));
            }
            var result = LinuxExecutorDispatch.DispatchAsync(
                Exchange, registry, descriptor, 7, Profile(), LiveBinding(), Installation(),
                new FakeCredentialResolver(), "/usr/bin/true", Array.Empty<string>(), TimeSpan.FromSeconds(1),
                now: () => DateTimeOffset.UnixEpoch.AddSeconds(++nowCalls * 2),
                delay: _ => Task.CompletedTask).GetAwaiter().GetResult();
            Require(result.TimedOut && result.Final.GetProperty("status").GetString() == "running",
                "timeout result differs");
            Require(closeCount == 1, "timed-out session was not closed");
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
                    Exchange, registry, descriptor, 7, Profile(), LiveBinding(), Installation(),
                    new FakeCredentialResolver(), "/usr/bin/true", Array.Empty<string>(), TimeSpan.FromSeconds(5))
                    .GetAwaiter().GetResult();
                throw new InvalidOperationException("Expected executor dispatch failure.");
            }
            catch (ContractError error) when (error.Code == "ExecutorUnsupported") { }
            Require(closeCount == 1, "failed dispatch did not close the session");
            evidence["closeCount"] = closeCount;
        });

        return results;

        void Check(string name, Action<Dictionary<string, object?>> action)
        {
            var evidence = new Dictionary<string, object?>();
            try { action(evidence); results.Add(new(name, true, null, evidence)); }
            catch (Exception error) { results.Add(new(name, false, error.ToString(), evidence)); }
        }
    }

    private static ExecutorInstallation Installation() => new(
        "/opt/node/bin/node", "/opt/embit/helper/src/main.ts", "/opt/embit/helper/executor-manifest.json");

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static JsonElement InspectFacts() => Parse(InspectJson());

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
        new LinuxExecutorIdentity("machine-1", "boot-1", "ubuntu", null, null, "dev"),
        "1", new string('b', 64), "cred-1", "/srv/chipdeck/runs",
        new LinuxFilesystemFacts("statfs:4208:4096", true, true, true, 1073741824L),
        Ref, Ref, ["yocto", "buildroot"]);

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
