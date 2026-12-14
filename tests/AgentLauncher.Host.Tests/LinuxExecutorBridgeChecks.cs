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
                && ssh.NodeCommand == installation.NodeCommand
                && ssh.NodeSha256 == installation.NodeSha256 && ssh.HelperSha256 == installation.HelperSha256
                && ssh.ManifestSha256 == installation.ManifestSha256, "ssh control connection differs");
            var local = LinuxExecutorDispatch.BuildConnection(
                Profile() with { Kind = "wsl2", CredentialRef = null }, installation, resolver);
            Require(local.Kind == "local" && local.Destination is null, "local control connection differs");
            ExpectContract("InvalidContract", () => LinuxExecutorDispatch.BuildConnection(
                Profile() with { CredentialRef = null }, installation, resolver));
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
                    "status" => Parse("{\"status\":\"succeeded\",\"exitCode\":0}"),
                    _ => Parse("{}"),
                });
            }
            var result = LinuxExecutorDispatch.DispatchAsync(
                Exchange, registry, descriptor, 7, sealedProfile.Bytes, sealedProfile.Ref, LiveBindingWithProfileRef(sealedProfile.Ref),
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
                        events.Add("exchange:" + methodName);
                        return Task.FromResult(methodName switch
                        {
                            "executor.session.open" => Parse("{\"sessionId\":\"session-comp\"}"),
                            "executor.session.invoke" => inner.GetProperty("method").GetString() switch
                            {
                                "inspect" => InspectFacts(),
                                "prepare" => Parse("{\"status\":\"prepared\"}"),
                                "run" => Parse("{\"status\":\"running\"}"),
                                "status" => Parse("{\"status\":\"succeeded\",\"exitCode\":0}"),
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
                    Require(events.Count(entry => entry == "descriptor") == 1
                        && events.Count(entry => entry == "claim") == 1
                        && events.IndexOf("descriptor") < events.IndexOf("claim")
                        && events.IndexOf("claim") < events.FindIndex(entry => entry.StartsWith("exchange:", StringComparison.Ordinal)),
                        "descriptor/claim providers must run exactly once before first exchange");
                    evidence["exchanges"] = names.Count;
                });
            }
            finally { Directory.Delete(credDir, recursive: true); }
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

        return results;

        void Check(string name, Action<Dictionary<string, object?>> action)
        {
            var evidence = new Dictionary<string, object?>();
            try { action(evidence); results.Add(new(name, true, null, evidence)); }
            catch (Exception error) { results.Add(new(name, false, error.ToString(), evidence)); }
        }
    }

    private static ExecutorInstallation Installation() => new(
        "/opt/node/bin/node", "/opt/embit/helper/src/main.ts", "/opt/embit/helper/executor-manifest.json",
        new string('1', 64), new string('2', 64), new string('3', 64));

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
                Exchange, registry, descriptor, 7, sealedBytes, profileRef, LiveBindingWithProfileRef(profileRef),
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
