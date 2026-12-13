using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentLauncher.Core;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Credentials;
using AgentLauncher.Host.Processes;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Host.Transport;
using AgentLauncher.Windows;

namespace AgentLauncher.Host.Tests;

internal static class RootDrainControlChecks
{
    internal static IReadOnlyList<OwnershipCheckResult> Run(string scratch, string schemaDirectory, string node,
        string nodeDigest, string runtimePath, string runtimeManifestDigest, string? onlyCheck = null)
    {
        var run = Directory.CreateDirectory(Path.Combine(scratch, "r")).FullName;
        var registry = ContractRegistry.Load(schemaDirectory);
        var checks = new List<OwnershipCheckResult>();
        Check("F06 root drain persists original operation and freezes exact claims without stopping writer", evidence =>
        {
            var scope = NewDirectory(run, "durable");
            var coordinator = NewDirectory(scope, "authority");
            using var terminalJob = HostedProcess.CreateCustodyJob(@"Local\ChipDeck-tests-drain-" + Guid.NewGuid().ToString("N"));
            using var authority = HostAuthority.Open(coordinator, registry, "0.1.0-alpha.1");
            var root = NewDirectory(scope, "root");
            var owner = authority.ClaimRoot(root).Binding;
            using var workspace = WorkspaceBootstrap.BindAsync(authority, owner, Id(), node, nodeDigest,
                runtimePath, runtimeManifestDigest, [], true).GetAwaiter().GetResult();
            using var writerProcess = Process.GetProcessById(workspace.Claim.Process.Identity.Pid);
            _ = writerProcess.Handle;
            var child = authority.PrepareRootProcess(owner, Id(), Idle(), root, [], nodeDigest);
            var resource = authority.HoldResources(owner, Id(), true, null).Single();
            var writer = new WriterLease(Id(), 1, Id());
            var terminal = authority.PrepareTerminal(owner, Id(), Id(), 1, writer, Idle(), root, [terminalJob], nodeDigest, 80, 24);
            workspace.AttachRootControlAsync(authority).GetAwaiter().GetResult();
            var operationId = Id();
            var first = Control(workspace, "root.beginDrain", operationId);
            var intent = AuthorityJson.Read<RootDrainIntent>(first);
            var canonical = AuthorityJson.Bytes(intent);
            Require(intent.Owner == owner && intent.OperationId == operationId && intent.WorkspaceClaimId == workspace.Claim.ClaimId &&
                intent.State == "draining" && intent.ProcessClaimIds.Order().SequenceEqual(new[] { workspace.Claim.ClaimId, child.ClaimId, terminal.Target.ProcessClaimId }.Order()) &&
                intent.ResourceClaimIds.Contains(resource.ClaimId) && intent.TerminalTargets.SequenceEqual([terminal.Target]),
                "The persisted root drain did not freeze the original exact identity set.");
            using (var record = JsonDocument.Parse(File.ReadAllBytes(Record(coordinator))))
                Require(AuthorityJson.Bytes(AuthorityJson.Read<RootDrainIntent>(record.RootElement.GetProperty("rootDrainIntents")[0])).SequenceEqual(canonical),
                    "Root drain fence lost the original operation and workspace claim in the durable authority record.");
            Require(!writerProcess.HasExited && File.Exists(Path.Combine(root, "workspace.sqlite")), "Barrier stopped its own writer.");
            Require(Control(workspace, "root.beginDrain", operationId).GetRawText() == first.GetRawText() &&
                Control(workspace, "root.queryDrain", operationId).GetRawText() == first.GetRawText(), "Same operation did not replay the frozen intent.");
            Expect(() => Control(workspace, "root.beginDrain", Id()), "OperationConflict");
            Expect(() => Control(workspace, "root.queryDrain", Id()), "OperationConflict");
            Expect(() => authority.PrepareRootProcess(owner, Id(), Idle(), root, [], nodeDigest), "ResourceBusy");
            Expect(() => authority.ResumeRootProcess(owner, child.ClaimId), "ResourceBusy");
            Expect(() => authority.PrepareTerminal(owner, Id(), Id(), 1, writer, Idle(), root, [], nodeDigest, 80, 24), "ResourceBusy");
            Expect(terminal.Resume, "ResourceBusy");
            Expect(() => terminal.Resize(writer.ClientId, Contracts.ToJson(new TerminalResizeRequest(terminal.Target, writer.Id, 1, 1, 90, 30))), "ResourceBusy");
            var bytes = "x"u8.ToArray();
            var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var input = new PendingTerminalWrite(terminal.Target, writer.Id, 1, Id(), 1, digest, 1);
            Expect(() => terminal.WriteCommitted(writer.ClientId, input,
                Contracts.ToJson(new TerminalWriteRequest(terminal.Target, writer.Id, 1, 1, digest, Convert.ToBase64String(bytes)))), "ResourceBusy");
            Expect(() => terminal.QueryWrite(writer.ClientId, input), "EvidenceIncomplete");
            Require(terminal.Snapshot(owner).LastInputSequence == 0, "Blocked input consumed a sequence.");
            intent.ProcessClaimIds[0] = Id();
            intent.ResourceClaimIds[0] = Id();
            intent.TerminalTargets[0] = intent.TerminalTargets[0] with { ProcessClaimId = Id() };
            Require(AuthorityJson.Bytes(authority.QueryRootDrainOperation(workspace.Claim, operationId)).SequenceEqual(canonical), "Caller mutated durable intent arrays.");
            authority.StopRootProcess(owner, child.ClaimId);
            terminal.Close(terminal.Target);
            Require(Control(workspace, "root.queryDrain", operationId).GetRawText() == first.GetRawText() && !writerProcess.HasExited,
                "Existing stop changed the frozen set or stopped the writer.");
            evidence["intent"] = AuthorityJson.Read<RootDrainIntent>(first);
            evidence["writerAliveAfterStops"] = true;
        });

        Check("F11 session attach over the same-user Host pipe returns one authoritative snapshot", evidence =>
        {
            var scope = NewDirectory(run, "session-attach");
            var coordinator = NewDirectory(scope, "authority");
            using var authority = HostAuthority.Open(coordinator, registry, "0.1.0-alpha.1");
            var root = NewDirectory(scope, "root");
            var owner = authority.ClaimRoot(root).Binding;
            using var workspace = WorkspaceBootstrap.BindAsync(authority, owner, Id(), node, nodeDigest,
                runtimePath, runtimeManifestDigest, [], true).GetAwaiter().GetResult();
            workspace.AttachRootControlAsync(authority).GetAwaiter().GetResult();
            workspace.AttachSession(authority);
            var endpoint = "ChipDeck-Session-" + owner.RootClaimId;

            UserSessionResponse Send(RootOwnerBinding requestOwner, object request, string name = "session.attach")
            {
                using var client = new NamedPipeClientStream(".", endpoint, PipeDirection.InOut, PipeOptions.Asynchronous);
                client.Connect(3000);
                var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
                var message = new UserSessionRequest(1, name, nonce, authority.Descriptor.AuthorityId,
                    authority.Descriptor.AuthorityEpoch, requestOwner,
                    JsonSerializer.SerializeToElement(request, AuthorityJson.Options));
                AuthorityPipeFrame.WriteAsync(client, AuthorityJson.Bytes(message), CancellationToken.None)
                    .GetAwaiter().GetResult();
                var response = AuthorityJson.Read<UserSessionResponse>(
                    AuthorityPipeFrame.ReadAsync(client, CancellationToken.None).GetAwaiter().GetResult());
                Require(response.ProtocolVersion == 1 && response.Nonce == nonce,
                    "The session pipe did not bind the reply to the request nonce.");
                return response;
            }

            var sessionId = Id();
            var created = Send(owner, new { sessionId, create = true });
            Require(created.Error is null && created.Result is not null &&
                created.Result.Value.GetProperty("created").GetBoolean() &&
                created.Result.Value.GetProperty("snapshot").GetProperty("sessionId").GetString() == sessionId,
                "Creating a session through the user pipe did not return the authoritative snapshot.");
            var createdSnapshot = created.Result!.Value.GetProperty("snapshot");
            var again = Send(owner, new { sessionId });
            Require(again.Error is null && again.Result is { } againResult &&
                !againResult.GetProperty("created").GetBoolean() &&
                againResult.GetProperty("snapshot").GetProperty("sessionId").GetString() == sessionId,
                "Re-attaching an existing session reported a second creation.");
            var status = Send(owner, new { sessionId, pageSize = 64 }, "session.snapshot");
            Require(status.Error is null && status.Result is { } statusResult &&
                statusResult.GetProperty("sessionId").GetString() == sessionId &&
                statusResult.GetProperty("revision").GetInt64() ==
                    createdSnapshot.GetProperty("revision").GetInt64() &&
                statusResult.GetProperty("phase").GetString() == "idle",
                "Read-only session status did not return the unchanged authoritative snapshot.");
            var state = Send(owner, new { sessionId }, "session.state");
            Require(state.Error is null && state.Result is { } stateResult &&
                stateResult.GetProperty("sessionId").GetString() == sessionId &&
                stateResult.GetProperty("revision").GetInt64() == createdSnapshot.GetProperty("revision").GetInt64() &&
                stateResult.GetProperty("phase").GetString() == "idle",
                "The minimal session state projection disagreed with the authoritative snapshot.");
            var missingState = Send(owner, new { sessionId = Id() }, "session.state");
            Require(missingState.Error == "InvalidInput" && missingState.Result is null,
                "Querying state for a missing session did not fail explicitly.");
            var missingStatus = Send(owner, new { sessionId = Id() }, "session.snapshot");
            Require(missingStatus.Error == "InvalidInput" && missingStatus.Result is null,
                "Querying a missing session did not fail explicitly.");
            var foreignStatus = Send(owner with { RootId = Id() }, new { sessionId }, "session.snapshot");
            Require(foreignStatus.Error == "OperationConflict" && foreignStatus.Result is null,
                "A foreign owner tuple reached the session status handler.");
            var missing = Send(owner, new { sessionId = Id() });
            Require(missing.Error == "InvalidInput" && missing.Result is null,
                "Attaching a missing session without create=true did not fail explicitly.");
            var foreign = Send(owner with { RootId = Id() }, new { sessionId });
            Require(foreign.Error == "OperationConflict" && foreign.Result is null,
                "A foreign owner tuple reached the workspace instead of failing at the Host.");
            var helperSession = Id();
            var helperResult = SessionAttachClient.AttachAsync(Path.Combine(root, ".chipdeck-owner.json"), helperSession,
                true, null, null, registry, TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            Require(helperResult.GetProperty("created").GetBoolean() &&
                helperResult.GetProperty("snapshot").GetProperty("sessionId").GetString() == helperSession,
                "The native CLI client did not attach through the verified Host process.");
            var helperStatus = SessionAttachClient.SnapshotAsync(Path.Combine(root, ".chipdeck-owner.json"),
                helperSession, 64, registry, TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            Require(helperStatus.GetProperty("sessionId").GetString() == helperSession &&
                helperStatus.GetProperty("revision").GetInt64() == 1 &&
                helperStatus.GetProperty("phase").GetString() == "idle",
                "The native CLI client did not read the authoritative snapshot.");
            var helperState = SessionAttachClient.StateAsync(Path.Combine(root, ".chipdeck-owner.json"),
                helperSession, registry, TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            Require(helperState.GetProperty("sessionId").GetString() == helperSession &&
                helperState.GetProperty("revision").GetInt64() == 1 &&
                helperState.GetProperty("phase").GetString() == "idle",
                "The native CLI client did not read the minimal session state.");
            evidence["nativeClient"] = true;
            evidence["nativeStatus"] = true;
            evidence["nativeState"] = true;
            evidence["created"] = true;
            evidence["foreignOwnerRefused"] = true;
        });

        Check("F06 session control disconnect releases the runtime without joining its own handler", evidence =>
        {
            var scope = NewDirectory(run, "control-disconnect");
            var coordinator = NewDirectory(scope, "authority");
            using var authority = HostAuthority.Open(coordinator, registry, "0.1.0-alpha.1");
            var root = NewDirectory(scope, "root");
            var owner = authority.ClaimRoot(root).Binding;
            var fixture = CreateControlCrashRuntime(scope, runtimePath);
            using var workspace = WorkspaceBootstrap.BindAsync(authority, owner, Id(), node, nodeDigest,
                fixture.RuntimePath, fixture.ManifestDigest, [], true).GetAwaiter().GetResult();
            using var writer = Process.GetProcessById(workspace.Claim.Process.Identity.Pid);
            _ = writer.Handle;
            workspace.AttachSession(authority);
            var refusal = Refusal(() => SessionAttachClient.StateAsync(Path.Combine(root, ".chipdeck-owner.json"),
                Id(), registry, TimeSpan.FromSeconds(3)).GetAwaiter().GetResult());
            Require(refusal == "HostAuthorityUnavailable", "The lost session response was reported as a successful state.");
            Require(writer.WaitForExit(2000) && writer.ExitCode == 54,
                "The workspace fixture did not exit while handling the authenticated session command.");
            const string replacement = "// runtime lease released after control disconnect\n";
            try { File.WriteAllText(fixture.EntryPath, replacement); }
            catch (IOException error)
            {
                throw new InvalidOperationException("The exited workspace still pins its runtime after the session control disconnect.", error);
            }
            Require(File.ReadAllText(fixture.EntryPath) == replacement,
                "The released runtime could not be replaced after the control disconnect.");
            workspace.Dispose();
            Require(writer.HasExited, "Disposing the failed workspace revived its writer.");
            evidence["scope"] = "isolated-real-host-node-control-crash-fixture";
            evidence["refusal"] = refusal;
            evidence["writerExitCode"] = writer.ExitCode;
            evidence["runtimeLeaseReleased"] = true;
        });

        Check("F11 production session host holds one bound workspace and serves its session pipe", evidence =>
        {
            var scope = NewDirectory(run, "session-host-runtime");
            var coordinator = NewDirectory(scope, "authority");
            var root = NewDirectory(scope, "root");
            var startOperationId = Id();
            Require(HostStart.TryParse(new[]
            {
                "--operation-id", startOperationId, "--root", root, "--node", node,
                "--node-digest", nodeDigest, "--runtime", runtimePath, "--manifest-digest", runtimeManifestDigest,
            }, out var parsedStart, out var parseError) && parsedStart!.OperationId == startOperationId &&
                parsedStart.Root == Path.GetFullPath(root) && parsedStart.NodeDigest == nodeDigest &&
                parsedStart.ManifestDigest == runtimeManifestDigest,
                "Valid production start arguments were rejected: " + parseError);
            Require(!HostStart.TryParse(new[] { "--operation-id", startOperationId }, out _, out _),
                "Incomplete production start arguments were accepted.");
            Require(!HostStart.TryParse(new[]
            {
                "--operation-id", startOperationId, "--root", root, "--node", node,
                "--node-digest", nodeDigest.ToUpperInvariant(), "--runtime", runtimePath,
                "--manifest-digest", runtimeManifestDigest,
            }, out _, out _), "An uppercase node digest was accepted for production start.");
            Require(!HostStart.TryParse(new[]
            {
                "--operation-id", startOperationId, "--root", "relative-root", "--node", node,
                "--node-digest", nodeDigest, "--runtime", runtimePath, "--manifest-digest", runtimeManifestDigest,
            }, out _, out _), "A relative root was accepted for production start.");
            Require(!HostStart.TryParse(new[]
            {
                "--operation-id", startOperationId, "--root", root, "--node", node,
                "--node-digest", nodeDigest, "--runtime", runtimePath, "--manifest-digest", runtimeManifestDigest,
                "--coordination-store", coordinator,
            }, out _, out _), "A caller-supplied coordination store was accepted for production start.");
            Require(!HostStart.TryParse(new[]
            {
                "--operation-id", startOperationId, "--root", root, "--node", node,
                "--node-digest", nodeDigest, "--runtime", runtimePath, "--manifest-digest", runtimeManifestDigest,
                "--credential-id", Id(),
            }, out _, out _), "A partial credential binding was accepted for production start.");
            var credentialId = Id();
            Require(HostStart.TryParse(new[]
            {
                "--operation-id", startOperationId, "--root", root, "--node", node,
                "--node-digest", nodeDigest, "--runtime", runtimePath, "--manifest-digest", runtimeManifestDigest,
                "--credential-id", credentialId, "--credential-provider", "provider-chat", "--credential-revision", "1",
            }, out var boundStart, out _) && boundStart!.CredentialId == credentialId &&
                boundStart.CredentialProvider == "provider-chat" && boundStart.CredentialBindingRevision == 1,
                "A complete credential binding was rejected for production start.");
            var credentialScope = Path.Combine(scope, "credentials");
            var credentialService = new HostCredentialService(credentialScope);
            var createdCredential = credentialService.Create("provider-chat",
                NativeIdentity.Current().UserSid, ["chat"], "f08-integration-secret"u8);
            var pinnedCredentialId = Guid.ParseExact(createdCredential.Ref.Id, "N").ToString("D");
            var credentialBinding = new HostCredentialBinding(pinnedCredentialId, "provider-chat",
                createdCredential.Ref.BindingRevision);
            var runtime = HostSessionRuntime.StartNewRootAsync(coordinator, root, Id(), node, nodeDigest,
                runtimePath, runtimeManifestDigest, registry, "0.1.0-alpha.1",
                credentialDirectory: credentialScope,
                credentialBinding: credentialBinding).GetAwaiter().GetResult();
            var pid = runtime.Claim.Process.Identity.Pid;
            using var writerProcess = Process.GetProcessById(pid);
            var sessionId = Id();
            try
            {
                Require(File.Exists(Path.Combine(root, ".chipdeck-owner.json")),
                    "The held Host did not publish the root owner descriptor.");
                string stage = "attach";
                JsonElement attached, state;
                try
                {
                    attached = SessionAttachClient.AttachAsync(Path.Combine(root, ".chipdeck-owner.json"), sessionId,
                        true, null, null, registry, TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
                    stage = "state";
                    state = SessionAttachClient.StateAsync(Path.Combine(root, ".chipdeck-owner.json"), sessionId,
                        registry, TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    throw new InvalidOperationException(stage + ": " + error.GetType().Name + ": " + error.Message, error);
                }
                Require(attached.GetProperty("created").GetBoolean() &&
                    attached.GetProperty("snapshot").GetProperty("sessionId").GetString() == sessionId,
                    "The held Host did not serve attach on its authenticated session pipe.");
                Require(state.GetProperty("sessionId").GetString() == sessionId &&
                    state.GetProperty("phase").GetString() == "idle",
                    "The held Host did not serve the minimal state projection.");
                // F08: the pinned resolver boundary accepts exactly the pinned
                // credential. (The root pipe itself only admits the bound
                // workspace process as peer; the TS client exchange is covered
                // by the platform runtime tests against a fake Host endpoint.)
                var resolvedPinned = HostSessionRuntime.ResolvePinnedCredential(credentialService, credentialBinding,
                    pinnedCredentialId, "provider-chat", createdCredential.Ref.BindingRevision, runtime.Claim.Owner);
                Require(resolvedPinned.SecretVersion == createdCredential.SecretVersion &&
                    resolvedPinned.Secret.AsSpan().SequenceEqual("f08-integration-secret"u8),
                    "The pinned credential did not resolve through the pinned boundary.");
                CryptographicOperations.ZeroMemory(resolvedPinned.Secret);
                Require(Refusal(() => HostSessionRuntime.ResolvePinnedCredential(credentialService, credentialBinding,
                    Id(), "provider-chat", createdCredential.Ref.BindingRevision, runtime.Claim.Owner)) == "OwnerIdentityMismatch",
                    "A non-pinned credential id resolved through the pinned boundary.");
                Require(Refusal(() => HostSessionRuntime.ResolvePinnedCredential(credentialService, credentialBinding,
                    pinnedCredentialId, "other-provider", createdCredential.Ref.BindingRevision, runtime.Claim.Owner)) == "OwnerIdentityMismatch",
                    "A mismatched provider resolved through the pinned boundary.");
                Require(Refusal(() => HostSessionRuntime.ResolvePinnedCredential(credentialService, credentialBinding,
                    pinnedCredentialId, "provider-chat", createdCredential.Ref.BindingRevision + 1, runtime.Claim.Owner)) == "OwnerIdentityMismatch",
                    "A mismatched binding revision resolved through the pinned boundary.");
                var foreignCredential = credentialService.Create("provider-chat",
                    "S-1-5-21-999-999-999-1001", ["chat"], "foreign-principal-secret"u8);
                var foreignDashed = Guid.ParseExact(foreignCredential.Ref.Id, "N").ToString("D");
                Require(Refusal(() => HostSessionRuntime.ResolvePinnedCredential(credentialService,
                    new HostCredentialBinding(foreignDashed, "provider-chat", foreignCredential.Ref.BindingRevision),
                    foreignDashed, "provider-chat", foreignCredential.Ref.BindingRevision, runtime.Claim.Owner)) == "OwnerIdentityMismatch",
                    "A foreign-principal credential resolved through the pinned boundary.");
                var unscopedCredential = credentialService.Create("provider-chat",
                    NativeIdentity.Current().UserSid, ["other"], "unscoped-secret"u8);
                var unscopedDashed = Guid.ParseExact(unscopedCredential.Ref.Id, "N").ToString("D");
                Require(Refusal(() => HostSessionRuntime.ResolvePinnedCredential(credentialService,
                    new HostCredentialBinding(unscopedDashed, "provider-chat", unscopedCredential.Ref.BindingRevision),
                    unscopedDashed, "provider-chat", unscopedCredential.Ref.BindingRevision, runtime.Claim.Owner)) == "OwnerIdentityMismatch",
                    "An unscoped credential resolved through the pinned boundary.");
                evidence["credentialResolved"] = true;
                evidence["workspaceClaimId"] = runtime.Claim.ClaimId;
                evidence["bound"] = true;
            }
            finally
            {
                runtime.Dispose();
            }
            Require(writerProcess.WaitForExit(5000), "Disposing the held Host did not end its workspace writer.");
            evidence["writerExited"] = true;
            // The resolved secret must exist only in memory: no file under the
            // isolated scope (credential store, workspace, logs) may contain it.
            var secretNeedle = "f08-integration-secret"u8.ToArray();
            foreach (var file in Directory.EnumerateFiles(scope, "*", SearchOption.AllDirectories))
            {
                var content = File.ReadAllBytes(file);
                Require(content.AsSpan().IndexOf(secretNeedle) < 0,
                    "The resolved credential secret was persisted to disk: " + file);
            }
            evidence["secretNotPersisted"] = true;
        });

        Check("F08 bound writer resolves the pinned credential over the root pipe", evidence =>
        {
            var scope = NewDirectory(run, "credential-pipe");
            var coordinator = NewDirectory(scope, "authority");
            using var authority = HostAuthority.Open(coordinator, registry, "0.1.0-alpha.1");
            var root = NewDirectory(scope, "root");
            var owner = authority.ClaimRoot(root).Binding;
            var credentialService = new HostCredentialService(Path.Combine(scope, "credentials"));
            var created = credentialService.Create("provider-chat", owner.UserSid, ["chat"], "f08-pipe-secret"u8);
            var pinnedId = Guid.ParseExact(created.Ref.Id, "N").ToString("D");
            var resultPath = Path.Combine(scope, "credential-result.json");
            var fixture = CreateControlCrashRuntime(scope, runtimePath,
                CredentialProbeBootstrap(pinnedId, created.Ref.BindingRevision, resultPath.Replace('\\', '/')));
            using var workspace = WorkspaceBootstrap.BindAsync(authority, owner, Id(), node, nodeDigest,
                fixture.RuntimePath, fixture.ManifestDigest, [], true).GetAwaiter().GetResult();
            workspace.AttachRootControlAsync(authority,
                credentialResolve: HostSessionRuntime.CreateCredentialResolveDelegate(credentialService,
                    new HostCredentialBinding(pinnedId, "provider-chat", created.Ref.BindingRevision))).GetAwaiter().GetResult();
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (!File.Exists(resultPath) && DateTime.UtcNow < deadline) Thread.Sleep(50);
            Require(File.Exists(resultPath), "The credential probe writer did not report.");
            var report = JsonDocument.Parse(File.ReadAllText(resultPath)).RootElement;
            Require(report.GetProperty("validSecretMatches").GetBoolean(),
                "The bound writer did not resolve the pinned credential over the root pipe.");
            Require(report.GetProperty("validSecretVersion").GetInt32() == created.SecretVersion,
                "The resolved secret version differed.");
            Require(report.GetProperty("wrongIdError").GetString() == "OwnerIdentityMismatch",
                "A non-pinned credential id resolved in the bound writer.");
            Require(report.GetProperty("wrongProviderError").GetString() == "OwnerIdentityMismatch",
                "A mismatched provider resolved in the bound writer.");
            Require(report.GetProperty("wrongRevisionError").GetString() == "OwnerIdentityMismatch",
                "A mismatched binding revision resolved in the bound writer.");
            evidence["credentialResolvedByBoundWriter"] = true;
            evidence["mismatchesRefused"] = true;
        });

        Check("F11 session attach client refuses a same-name pipe server with a foreign process", evidence =>
        {
            var scope = NewDirectory(run, "session-attach-foreign");
            var coordinator = NewDirectory(scope, "authority");
            using var authority = HostAuthority.Open(coordinator, registry, "0.1.0-alpha.1");
            var root = NewDirectory(scope, "root");
            var owner = authority.ClaimRoot(root).Binding;
            var ready = Path.Combine(scope, "fake-ready");
            var seen = Path.Combine(scope, "fake-seen");
            var script = """
                const net = require("node:net");
                const fs = require("node:fs");
                const [endpoint, ready, seen] = process.argv.slice(1);
                const server = net.createServer((socket) => {
                    socket.on("data", () => {
                        try { fs.writeFileSync(seen, "1"); } catch { }
                    });
                    socket.resume();
                });
                server.listen(endpoint, () => fs.writeFileSync(ready, "1"));
                setTimeout(() => process.exit(0), 15000);
                """;
            var start = new ProcessStartInfo(node) { UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add("-e");
            start.ArgumentList.Add(script);
            start.ArgumentList.Add(@"\\.\pipe\ChipDeck-Session-" + owner.RootClaimId);
            start.ArgumentList.Add(ready);
            start.ArgumentList.Add(seen);
            var fake = Process.Start(start) ?? throw new InvalidOperationException("The fake session pipe server did not start.");
            try
            {
                var until = DateTime.UtcNow.AddSeconds(5);
                while (!File.Exists(ready) && DateTime.UtcNow < until) Thread.Sleep(20);
                Require(File.Exists(ready), "The fake session pipe server did not become ready.");
                var rejected = false;
                try
                {
                    SessionAttachClient.AttachAsync(Path.Combine(root, ".chipdeck-owner.json"), Id(), true, null, null,
                        registry, TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
                }
                catch (ContractError error) when (error.Code == "OwnerIdentityMismatch") { rejected = true; }
                Require(rejected, "The native client accepted a same-name pipe server with a foreign process.");
                Require(!File.Exists(seen), "The native client sent bytes before verifying the pipe server.");
                evidence["foreignServerRefused"] = true;
            }
            finally
            {
                try { if (!fake.HasExited) fake.Kill(true); } catch (Exception error) when (error is not OutOfMemoryException) { }
                fake.WaitForExit(2000);
                fake.Dispose();
            }
        });

        Check("F11 session attach separates pre-send unavailability from a lost post-send reply", evidence =>
        {
            var scope = NewDirectory(run, "session-attach-ack-loss");
            var coordinator = NewDirectory(scope, "authority");
            using var authority = HostAuthority.Open(coordinator, registry, "0.1.0-alpha.1");
            var root = NewDirectory(scope, "root");
            using var owner = authority.ClaimRoot(root);
            var ownerPath = Path.Combine(root, ".chipdeck-owner.json");
            var sessionId = Id();

            var preSend = false;
            try
            {
                SessionAttachClient.AttachAsync(ownerPath, sessionId, true, null, null, registry,
                    TimeSpan.FromSeconds(1)).GetAwaiter().GetResult();
            }
            catch (ContractError error) when (error.Code == "HostAuthorityUnavailable" && !error.HostMayHaveMutated)
            {
                preSend = true;
            }
            Require(preSend, "A connect failure before send was not classified as a safe HostAuthorityUnavailable.");

            var endpoint = "ChipDeck-Session-" + owner.Binding.RootClaimId;
            using var server = new NamedPipeServerStream(endpoint, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var served = Task.Run(async () =>
            {
                await server.WaitForConnectionAsync();
                var frame = await AuthorityPipeFrame.ReadAsync(server, CancellationToken.None);
                var request = AuthorityJson.Read<UserSessionRequest>(frame);
                server.Dispose();
                return request.Nonce;
            });
            var uncertain = false;
            try
            {
                SessionAttachClient.AttachAsync(ownerPath, sessionId, true, null, null, registry,
                    TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            }
            catch (ContractError error) when (error.Code == "SessionAttachUncertain" && error.HostMayHaveMutated)
            {
                uncertain = true;
            }
            var nonce = served.GetAwaiter().GetResult();
            Require(uncertain && nonce.Length == 64,
                "A lost reply after the request was sent was not classified as uncertain.");
            evidence["preSendUnavailable"] = true;
            evidence["uncertainAfterSend"] = true;
        });

        Check("F07 Host root.stop sender binds the owner tuple and returns the workspace outcome", evidence =>
        {
            var scope = NewDirectory(run, "root-stop");
            var coordinator = NewDirectory(scope, "authority");
            using var authority = HostAuthority.Open(coordinator, registry, "0.1.0-alpha.1");
            var rootPath = NewDirectory(scope, "root");
            var owner = authority.ClaimRoot(rootPath).Binding;
            using var workspace = WorkspaceBootstrap.BindAsync(authority, owner, Id(), node, nodeDigest,
                runtimePath, runtimeManifestDigest, [], true).GetAwaiter().GetResult();
            using var writerProcess = Process.GetProcessById(workspace.Claim.Process.Identity.Pid);
            _ = writerProcess.Handle;

            // Without an attached root control the workspace cannot drain; the sender refuses
            // locally and must not disturb the running writer.
            Expect(() => workspace.StopRootAndExitAsync(authority, Id()).GetAwaiter().GetResult(), "HostAuthorityUnavailable");
            Require(!writerProcess.HasExited, "An unattached root.stop sender terminated the workspace writer.");

            workspace.AttachRootControlAsync(authority).GetAwaiter().GetResult();
            Expect(() => workspace.StopRootAndExitAsync(authority, "invalid").GetAwaiter().GetResult(), "InvalidContract");
            Require(!writerProcess.HasExited, "An invalid operation id reached the workspace or stopped its writer.");

            // A foreign durable drain makes the workspace's beginDrain fail with a real contract
            // error; its outcome must come back intact, without the Host stopping the writer.
            var foreign = Id();
            authority.BeginRootDrainOperation(workspace.Claim, foreign);
            var requestId = Id();
            var outcome = workspace.StopRootAndExitAsync(authority, requestId).GetAwaiter().GetResult();
            Require(outcome.OperationId == requestId && !outcome.Complete && outcome.ChildStop is null &&
                outcome.WriterStop is null && !outcome.WriterReady && outcome.Reconciled.Length == 0 &&
                outcome.Unresolved.Length == 0 && outcome.Errors.SequenceEqual(["OperationConflict"]),
                "The sender did not return the workspace's exact root.stop outcome.");
            Require(!writerProcess.HasExited, "A refused drain stop terminated the writer without its receipt.");
            evidence["outcome"] = outcome;
            evidence["writerAliveAfterRefusal"] = true;
        });

        Check("F06 root drain rejects identity and operation collisions while other roots remain available", evidence =>
        {
            var scope = NewDirectory(run, "identity");
            var coordinator = NewDirectory(scope, "authority");
            using var authority = HostAuthority.Open(coordinator, registry, "0.1.0-alpha.1");
            var path = NewDirectory(scope, "root");
            var owner = authority.ClaimRoot(path).Binding;
            var secondPath = NewDirectory(scope, "other");
            var second = authority.ClaimRoot(secondPath).Binding;
            var claim = authority.PrepareRootProcess(owner, Id(), Idle(), path, [], nodeDigest, workspaceWriter: true);
            var other = authority.PrepareRootProcess(second, Id(), Idle(), secondPath, [], nodeDigest, workspaceWriter: true);
            var held = authority.HoldResources(second, Id(), true, null).Single();
            var before = File.ReadAllBytes(Record(coordinator));
            Expect(() => authority.BeginRootDrainOperation(claim with { Owner = owner with { OwnerEpoch = Id() } }, Id()), "OwnerEpochStale");
            Expect(() => authority.BeginRootDrainOperation(claim with { ClaimId = Id() }, Id()), "OperationConflict");
            Expect(() => authority.BeginRootDrainOperation(claim with { Owner = second }, Id()), "OperationConflict");
            Expect(() => authority.BeginRootDrainOperation(claim, claim.OperationId), "OperationConflict");
            Expect(() => authority.BeginRootDrainOperation(claim, held.OperationId), "OperationConflict");
            Require(File.ReadAllBytes(Record(coordinator)).SequenceEqual(before), "Refused request mutated authority bytes.");
            var id = Id();
            authority.BeginRootDrainOperation(claim, id);
            var after = File.ReadAllBytes(Record(coordinator));
            Expect(() => authority.HoldResources(second, id, true, null), "OperationConflict");
            Expect(() => authority.PrepareRootProcess(second, id, Idle(), secondPath, [], nodeDigest), "OperationConflict");
            Expect(() => authority.BeginRootDrainOperation(other, id), "OperationConflict");
            Require(File.ReadAllBytes(Record(coordinator)).SequenceEqual(after), "Another root repurposed the drain operation.");
            var next = authority.HoldResources(second, Id(), true, null).Single();
            Require(next.RootId == second.RootId, "Unrelated root was fenced.");
            authority.ResumeRootProcess(second, other.ClaimId);
            authority.StopRootProcess(second, other.ClaimId);
            evidence["unrelatedClaim"] = next;
        });

        foreach (var ownerFailure in new[] { true, false })
        Check(ownerFailure ? "F06 root drain owner publication failure preserves barrier and original control" :
            "F06 root drain intent publication failure preserves barrier and original control", evidence =>
        {
            var scope = NewDirectory(run, ownerFailure ? "owner-failure" : "intent-failure");
            var coordinator = NewDirectory(scope, "authority");
            using var authority = HostAuthority.Open(coordinator, registry, "0.1.0-alpha.1");
            var path = NewDirectory(scope, "root");
            var root = authority.ClaimRoot(path);
            var otherRoot = authority.ClaimRoot(NewDirectory(scope, "other")).Binding;
            var claim = authority.PrepareRootProcess(root.Binding, Id(), Idle(), path, [], nodeDigest, workspaceWriter: true);
            var pending = authority.PrepareRootProcess(root.Binding, Id(), Idle(), path, [], nodeDigest);
            var record = Record(coordinator);
            var before = File.ReadAllBytes(record);
            var id = Id();
            using (File.Open(ownerFailure ? Path.Combine(path, ".chipdeck-owner.json") : record, FileMode.Open, FileAccess.Read, FileShare.Read))
                Expect(() => authority.BeginRootDrainOperation(claim, id), "OwnerRecoveryRequired");
            Require(root.DrainRequested && File.ReadAllBytes(record).SequenceEqual(before), "Failed publication cleared fence or changed the authority record.");
            Expect(() => authority.BeginRootDrainOperation(claim, Id()), "OwnerRecoveryRequired");
            Expect(() => authority.QueryRootDrainOperation(claim, id), "OperationConflict");
            var ledger = "{\"schemaVersion\":6}"u8.ToArray();
            Expect(() => authority.PrepareLegacyRollback(root.Binding, Id(), new string('a', 64), 6, ledger, ledger), "OperationConflict");
            Expect(() => authority.HoldResources(otherRoot, id, true, null), "OperationConflict");
            Expect(() => authority.PrepareLegacyRollback(otherRoot, id, new string('a', 64), 6, ledger, ledger), "OperationConflict");
            Require(File.ReadAllBytes(record).SequenceEqual(before), "Failed drain was repurposed by another lifecycle or ordinary operation.");
            Expect(() => authority.ResumeRootProcess(root.Binding, pending.ClaimId), "ResourceBusy");
            authority.StopRootProcess(root.Binding, pending.ClaimId);
            using var process = Process.GetProcessById(claim.Process.Identity.Pid);
            Require(!process.HasExited, "Failed barrier publication stopped writer.");
            evidence["drainRequested"] = root.DrainRequested;
            evidence["originalStopAvailable"] = true;
        });

        Check("F06 root drain lost reply queries the original intent without repeating begin", evidence =>
        {
            var scope = NewDirectory(run, "lost-reply");
            var coordinator = NewDirectory(scope, "authority");
            using var authority = HostAuthority.Open(coordinator, registry, "0.1.0-alpha.1");
            var root = NewDirectory(scope, "root");
            var owner = authority.ClaimRoot(root).Binding;
            using var workspace = WorkspaceBootstrap.BindAsync(authority, owner, Id(), node, nodeDigest,
                runtimePath, runtimeManifestDigest, [], true).GetAwaiter().GetResult();
            var replies = 0;
            workspace.AttachRootControlAsync(authority, (_, _) =>
            {
                Interlocked.Increment(ref replies);
                throw new IOException("Isolated dropped reply");
            }).GetAwaiter().GetResult();
            var operation = Id();
            Expect(() => Control(workspace, "root.beginDrain", operation), "HostAuthorityUnavailable");
            var before = File.ReadAllBytes(Record(coordinator));
            var result = Control(workspace, "root.queryDrain", operation);
            Require(result.GetProperty("operationId").GetString() == operation && replies == 1 &&
                File.ReadAllBytes(Record(coordinator)).SequenceEqual(before), "Query re-dispatched begin or lost the original operation.");
            evidence["beginRepliesDropped"] = replies;
            evidence["intent"] = result;
        });

        Check("F06 root drain recovery reads the original intent and refuses reopening or corrupt records", evidence =>
        {
            var scope = NewDirectory(run, "AgentLauncher-tests-recovery");
            var start = new ProcessStartInfo(Environment.ProcessPath ?? throw new InvalidOperationException("Missing harness executable."))
            { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var value in new[] { typeof(RootDrainControlChecks).Assembly.Location, "--root-drain-recovery-child", "--scratch", scope,
                "--schemas", Path.GetFullPath(schemaDirectory), "--node", node }) start.ArgumentList.Add(value);
            using var child = Process.Start(start) ?? throw new InvalidOperationException("Recovery child did not start.");
            var errors = child.StandardError.ReadToEndAsync();
            JsonElement childResult;
            try
            {
                var output = child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult()
                    ?? throw new InvalidOperationException("Recovery child did not publish its intent: " + errors.GetAwaiter().GetResult());
                childResult = WireJson.Parse(System.Text.Encoding.UTF8.GetBytes(output));
                var writer = AuthorityJson.Read<ProcessEvidence>(childResult.GetProperty("writer"));
                using var witness = NativeIdentity.ExitWitness.Capture(writer);
                child.StandardInput.WriteLine("exit");
                child.StandardInput.Flush();
                Require(child.WaitForExit(10_000), "Recovery child did not exit.");
                Require(child.ExitCode == 0, "Recovery child failed: " + errors.GetAwaiter().GetResult());
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                Require(witness.WaitUntilExited(deadline.Token), "Original writer Job did not exit with its Host.");
                witness.RequireExited(writer);
            }
            finally { if (!child.HasExited) { child.Kill(entireProcessTree: true); child.WaitForExit(2000); } }
            var coordinator = childResult.GetProperty("coordinator").GetString()!;
            var path = childResult.GetProperty("rootPath").GetString()!;
            var intent = AuthorityJson.Read<RootDrainIntent>(childResult.GetProperty("intent"));
            var writerEvidence = AuthorityJson.Read<ProcessEvidence>(childResult.GetProperty("writer"));
            var recordPath = Record(coordinator);
            var record = File.ReadAllBytes(recordPath);
            var ownerBytes = File.ReadAllBytes(Path.Combine(path, ".chipdeck-owner.json"));
            var inspected = HostAuthority.InspectRootDrainOperation(coordinator, registry, "0.1.0-alpha.1", intent.Owner, intent.WorkspaceClaimId, intent.OperationId);
            Require(AuthorityJson.Bytes(intent).SequenceEqual(AuthorityJson.Bytes(inspected)), "Recovery inspection replaced the original intent.");
            Expect(() => HostAuthority.InspectRootDrainOperation(coordinator, registry, "0.1.0-alpha.1", intent.Owner, intent.WorkspaceClaimId, Id()), "OperationConflict");
            Expect(() => { using var ignored = HostAuthority.Open(coordinator, registry, "0.1.0-alpha.1"); }, "OwnerRecoveryRequired");
            Require(record.SequenceEqual(File.ReadAllBytes(recordPath)) && ownerBytes.SequenceEqual(File.ReadAllBytes(Path.Combine(path, ".chipdeck-owner.json"))),
                "Inspection or refused reopen changed durable bytes.");
            var invalid = JsonNode.Parse(record)!.AsObject();
            invalid["rootDrainIntents"]![0]!["processClaimIds"] = new JsonArray();
            File.WriteAllText(recordPath, invalid.ToJsonString());
            var corrupt = File.ReadAllBytes(recordPath);
            Expect(() => HostAuthority.InspectRootDrainOperation(coordinator, registry, "0.1.0-alpha.1", intent.Owner, intent.WorkspaceClaimId, intent.OperationId), "OwnerRecoveryRequired");
            Require(corrupt.SequenceEqual(File.ReadAllBytes(recordPath)), "Inspection repaired a corrupted frozen claim set.");
            invalid["schemaVersion"] = 15;
            File.WriteAllText(recordPath, invalid.ToJsonString());
            Expect(() => { using var ignored = HostAuthority.Open(coordinator, registry, "0.1.0-alpha.1"); }, "OwnerVersionConflict");
            evidence["preservedRecoveryIntent"] = intent;
            evidence["originalHostExited"] = child.Id;
            evidence["writerExited"] = writerEvidence.Identity.Pid;
        });

        Check("F06 root drain preflights record capacity before closing admission", evidence =>
        {
            var scope = NewDirectory(run, "capacity");
            var coordinator = NewDirectory(scope, "authority");
            using var authority = HostAuthority.Open(coordinator, registry, "0.1.0-alpha.1");
            var path = NewDirectory(scope, "root");
            var root = authority.ClaimRoot(path);
            var writer = authority.PrepareRootProcess(root.Binding, Id(), Idle(), path, [], nodeDigest, workspaceWriter: true);
            var ids = new List<string>();
            var operation = Id();
            for (var i = 0; i < 150; i++)
            {
                var claim = authority.HoldResources(root.Binding, Id(), false, NewDirectory(scope, "project")).Single();
                ids.Add(claim.ClaimId);
                var intent = new RootDrainIntent(1, root.Binding, operation, writer.ClaimId, "draining", [writer.ClaimId], [], ids.Order(StringComparer.Ordinal).ToArray());
                if (File.ReadAllBytes(Record(coordinator)).Length + AuthorityJson.Bytes(intent).Length > AuthorityJson.MaxBytes) break;
            }
            var before = File.ReadAllBytes(Record(coordinator));
            Expect(() => authority.BeginRootDrainOperation(writer, operation), "FrameTooLarge");
            Require(!root.DrainRequested && before.SequenceEqual(File.ReadAllBytes(Record(coordinator))), "Oversized record closed admission or changed bytes.");
            authority.ResumeRootProcess(root.Binding, writer.ClaimId);
            evidence["resourceCount"] = ids.Count;
            evidence["recordBytes"] = before.Length;
        });

        Check("F06 root drain authenticates the actual Node peer and rejects altered or oversized requests", evidence =>
        {
            var scope = NewDirectory(run, "transport");
            var coordinator = NewDirectory(scope, "authority");
            using var authority = HostAuthority.Open(coordinator, registry, "0.1.0-alpha.1");
            var path = NewDirectory(scope, "root");
            var root = authority.ClaimRoot(path);
            var script = Path.Combine(scope, "transport-fixture.cjs");
            File.WriteAllText(script, TransportFixture);
            using var channel = new WorkspaceBootstrapChannel();
            var claim = authority.PrepareRootProcess(root.Binding, Id(), new CommandSpec(node, [script], "exe"), path, [],
                nodeDigest, channel.ChildHandles, workspaceWriter: true);
            channel.ReleaseChildHandles();
            authority.ResumeRootProcess(root.Binding, claim.ClaimId);
            var key = RandomNumberGenerator.GetBytes(32);
            using var server = new AuthorityPipeServer(authority, [claim.Process], root: new(claim, key));
            using (var stranger = new NamedPipeClientStream(".", server.Endpoint, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                stranger.Connect(2000);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try
                {
                    AuthorityPipeFrame.WriteAsync(stranger, RandomNumberGenerator.GetBytes(32), timeout.Token).GetAwaiter().GetResult();
                    _ = AuthorityPipeFrame.ReadAsync(stranger, timeout.Token).GetAwaiter().GetResult();
                    throw new InvalidOperationException("Unregistered actual process was accepted.");
                }
                catch (IOException) { }
            }
            var before = File.ReadAllBytes(Record(coordinator));
            var operation = Id();
            foreach (var mode in new[] { "owner", "claim", "epoch", "extra", "nonce", "oversize", "query" })
            {
                var response = ExchangeFixture(new { endpoint = server.Endpoint, key = Convert.ToHexStringLower(key),
                    authorityId = authority.Descriptor.AuthorityId, authorityEpoch = authority.Descriptor.AuthorityEpoch,
                    owner = root.Binding, workspaceClaimId = claim.ClaimId, operationId = operation, mode });
                Require(response.GetProperty("accepted").GetBoolean() == false && !root.DrainRequested &&
                    before.SequenceEqual(File.ReadAllBytes(Record(coordinator))), "Altered transport request mutated authority: " + mode);
            }
            var accepted = ExchangeFixture(new { endpoint = server.Endpoint, key = Convert.ToHexStringLower(key),
                authorityId = authority.Descriptor.AuthorityId, authorityEpoch = authority.Descriptor.AuthorityEpoch,
                owner = root.Binding, workspaceClaimId = claim.ClaimId, operationId = operation, mode = "valid" });
            Require(accepted.GetProperty("accepted").GetBoolean() && root.DrainRequested, "Authenticated original Node request failed.");
            CryptographicOperations.ZeroMemory(key);
            evidence["rejectedModes"] = new[] { "unregistered-process", "owner", "claim", "epoch", "extra", "nonce", "oversize", "query" };

            JsonElement ExchangeFixture<T>(T request)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                AuthorityPipeFrame.WriteAsync(channel.ToChild, AuthorityJson.Bytes(request), deadline.Token).WaitAsync(deadline.Token).GetAwaiter().GetResult();
                return WireJson.Parse(AuthorityPipeFrame.ReadAsync(channel.FromChild, deadline.Token).WaitAsync(deadline.Token).GetAwaiter().GetResult());
            }
        });

        Check("F06 root child stop preserves the writer and replays one authoritative receipt", evidence =>
        {
            var scope = NewDirectory(run, "child-stop");
            var coordinator = NewDirectory(scope, "authority");
            using var authority = HostAuthority.Open(coordinator, registry, "0.1.0-alpha.1");
            var rootPath = NewDirectory(scope, "root");
            var owner = authority.ClaimRoot(rootPath).Binding;
            using var workspace = WorkspaceBootstrap.BindAsync(authority, owner, Id(), node, nodeDigest,
                runtimePath, runtimeManifestDigest, [], true).GetAwaiter().GetResult();
            using var writerProcess = Process.GetProcessById(workspace.Claim.Process.Identity.Pid);
            _ = writerProcess.Handle;
            var child = authority.PrepareRootProcess(owner, Id(), Idle(), rootPath, [], nodeDigest);
            using var childProcess = Process.GetProcessById(child.Process.Identity.Pid);
            var resource = authority.HoldResources(owner, Id(), true, null).Single();
            using var terminalJob = HostedProcess.CreateCustodyJob(@"Local\ChipDeck-tests-drain-" + Guid.NewGuid().ToString("N"));
            var writer = new WriterLease(Id(), 1, Id());
            var terminal = authority.PrepareTerminal(owner, Id(), Id(), 1, writer, Idle(), rootPath, [terminalJob], nodeDigest, 80, 24);
            using var terminalProcess = Process.GetProcessById(terminal.ProcessId);
            workspace.AttachRootControlAsync(authority).GetAwaiter().GetResult();
            var operationId = Id();
            var first = Control(workspace, "root.beginDrain", operationId);
            var frozen = AuthorityJson.Read<RootDrainIntent>(first);
            Require(frozen.ChildStop is null, "The barrier unexpectedly carried a child receipt.");
            Expect(() => Control(workspace, "root.queryChildren", operationId), "OperationConflict");
            var stoppedAt = Control(workspace, "root.stopChildren", operationId);
            var receipt = AuthorityJson.Read<RootChildStop>(stoppedAt);
            evidence["receipt"] = receipt;
            var expectedStopped = new[] { child.ClaimId, terminal.Target.ProcessClaimId }.Order(StringComparer.Ordinal).ToArray();
            Require(receipt.SchemaVersion == 1 && receipt.State == "children-stopped" && receipt.ProcessRecordError is null &&
                receipt.StoppedProcessClaimIds.SequenceEqual(expectedStopped) && receipt.UnresolvedProcessClaimIds.Length == 0 &&
                receipt.StoppedTerminalTargets.SequenceEqual([terminal.Target]) && receipt.UnresolvedTerminalTargets.Length == 0,
                "The child stop receipt did not partition every frozen non-writer identity.");
            Require(childProcess.WaitForExit(5000) && terminalProcess.WaitForExit(5000), "Frozen non-writer processes were not stopped.");
            Require(!writerProcess.HasExited && File.Exists(Path.Combine(rootPath, "workspace.sqlite")), "Child stop touched its own writer.");
            using var storedRecord = JsonDocument.Parse(File.ReadAllBytes(Record(coordinator)));
            var stored = AuthorityJson.Read<RootChildStop>(storedRecord.RootElement.GetProperty("rootDrainIntents")[0].GetProperty("childStop"));
            Require(AuthorityJson.Bytes(stored).SequenceEqual(AuthorityJson.Bytes(receipt)), "The authority record lost the child stop receipt.");
            var states = storedRecord.RootElement.GetProperty("processClaims").EnumerateArray()
                .ToDictionary(claim => claim.GetProperty("claimId").GetString()!, claim => claim.GetProperty("state").GetString()!);
            Require(expectedStopped.All(id => states[id] == "stopped"), "Stopped claims were not persisted with the receipt.");
            Require(Control(workspace, "root.stopChildren", operationId).GetRawText() == stoppedAt.GetRawText() &&
                Control(workspace, "root.queryChildren", operationId).GetRawText() == stoppedAt.GetRawText(),
                "Same operation replay repeated stop effects or changed the receipt.");
            var after = AuthorityJson.Read<RootDrainIntent>(Control(workspace, "root.queryDrain", operationId));
            Require(after.ChildStop is not null && AuthorityJson.Bytes(after.ChildStop).SequenceEqual(AuthorityJson.Bytes(receipt)) &&
                after.ProcessClaimIds.SequenceEqual(frozen.ProcessClaimIds) && after.TerminalTargets.SequenceEqual(frozen.TerminalTargets),
                "Query drain lost the frozen set or the child stop receipt.");
            var inspected = HostAuthority.InspectRootDrainChildren(coordinator, registry, "0.1.0-alpha.1", owner,
                workspace.Claim.ClaimId, operationId);
            Require(AuthorityJson.Bytes(inspected).SequenceEqual(AuthorityJson.Bytes(receipt)), "Recovery inspection changed the receipt.");
            Expect(() => HostAuthority.InspectRootDrainChildren(coordinator, registry, "0.1.0-alpha.1", owner, workspace.Claim.ClaimId, Id()),
                "OperationConflict");
            evidence["receipt"] = receipt;
            evidence["resource"] = resource.ClaimId;
        });

        Check("F06 root child stop refuses foreign tuples without mutation or writer stop", evidence =>
        {
            var scope = NewDirectory(run, "child-tuples");
            var coordinator = NewDirectory(scope, "authority");
            using var authority = HostAuthority.Open(coordinator, registry, "0.1.0-alpha.1");
            var path = NewDirectory(scope, "root");
            var owner = authority.ClaimRoot(path).Binding;
            var secondPath = NewDirectory(scope, "other");
            var second = authority.ClaimRoot(secondPath).Binding;
            var claim = authority.PrepareRootProcess(owner, Id(), Idle(), path, [], nodeDigest, workspaceWriter: true);
            var child = authority.PrepareRootProcess(owner, Id(), Idle(), path, [], nodeDigest);
            using var childProcess = Process.GetProcessById(child.Process.Identity.Pid);
            var operation = Id();
            authority.BeginRootDrainOperation(claim, operation);
            var before = File.ReadAllBytes(Record(coordinator));
            Expect(() => authority.StopRootDrainChildren(claim with { ClaimId = Id() }, operation), "OperationConflict");
            Expect(() => authority.StopRootDrainChildren(claim with { Owner = second }, operation), "OperationConflict");
            Expect(() => authority.StopRootDrainChildren(claim, Id()), "OperationConflict");
            Expect(() => authority.QueryRootDrainChildren(claim, Id()), "OperationConflict");
            Expect(() => authority.StopRootDrainChildren(child, operation), "OperationConflict");
            Require(File.ReadAllBytes(Record(coordinator)).SequenceEqual(before) && !childProcess.HasExited,
                "Refused child stop mutated authority bytes or stopped a frozen claim.");
            var other = authority.PrepareRootProcess(second, Id(), Idle(), secondPath, [], nodeDigest);
            var drained = authority.DrainRoot(second);
            Require(drained.FenceError is null && drained.ProcessRecordError is null &&
                drained.StoppedProcesses.Contains(other.ClaimId) && drained.Stopped.Length == 0,
                "Another root's admission or legacy drain changed behavior.");
            var receipt = authority.StopRootDrainChildren(claim, operation);
            Require(receipt.State == "children-stopped" && receipt.StoppedProcessClaimIds.SequenceEqual([child.ClaimId]) &&
                childProcess.WaitForExit(5000), "The original tuple did not stop after foreign refusals.");
            evidence["refusedTuples"] = new[] { "wrong-claim", "wrong-owner", "wrong-operation", "non-writer", "query" };
            evidence["otherRootClaim"] = other.ClaimId;
        });

        Check("F06 root child stop publication failure preserves the original record and fails closed", evidence =>
        {
            var scope = NewDirectory(run, "child-failure");
            var coordinator = NewDirectory(scope, "authority");
            using var authority = HostAuthority.Open(coordinator, registry, "0.1.0-alpha.1");
            var path = NewDirectory(scope, "root");
            var owner = authority.ClaimRoot(path).Binding;
            var claim = authority.PrepareRootProcess(owner, Id(), Idle(), path, [], nodeDigest, workspaceWriter: true);
            var child = authority.PrepareRootProcess(owner, Id(), Idle(), path, [], nodeDigest);
            using var childProcess = Process.GetProcessById(child.Process.Identity.Pid);
            var operation = Id();
            authority.BeginRootDrainOperation(claim, operation);
            var before = File.ReadAllBytes(Record(coordinator));
            using (File.Open(Record(coordinator), FileMode.Open, FileAccess.Read, FileShare.Read))
                Expect(() => authority.StopRootDrainChildren(claim, operation), "OwnerRecoveryRequired");
            Require(File.ReadAllBytes(Record(coordinator)).SequenceEqual(before) && childProcess.WaitForExit(5000),
                "Failed receipt publication changed the record or left the stopped child running.");
            Expect(() => authority.StopRootDrainChildren(claim, operation), "OwnerRecoveryRequired");
            Expect(() => authority.QueryRootDrainChildren(claim, operation), "OwnerRecoveryRequired");
            Expect(() => authority.QueryRootDrainOperation(claim, operation), "OwnerRecoveryRequired");
            evidence["originalBytes"] = before.Length;
            evidence["failClosed"] = new[] { "restop", "query-children", "query-drain" };
        });

        Check("F06 root child stop keeps a registered claim without a live handle unresolved", evidence =>
        {
            var scope = NewDirectory(run, "child-unresolved");
            var coordinator = NewDirectory(scope, "authority");
            using var authority = HostAuthority.Open(coordinator, registry, "0.1.0-alpha.1");
            var path = NewDirectory(scope, "root");
            var owner = authority.ClaimRoot(path).Binding;
            var claim = authority.PrepareRootProcess(owner, Id(), Idle(), path, [], nodeDigest, workspaceWriter: true);
            var child = authority.PrepareRootProcess(owner, Id(), Idle(), path, [], nodeDigest);
            using var childProcess = Process.GetProcessById(child.Process.Identity.Pid);
            var operation = Id();
            authority.BeginRootDrainOperation(claim, operation);
            authority.ForgetLiveProcessForTest(child.ClaimId);
            var receipt = authority.StopRootDrainChildren(claim, operation);
            Require(receipt.State == "children-unresolved" && receipt.StoppedProcessClaimIds.Length == 0 &&
                receipt.UnresolvedProcessClaimIds.SequenceEqual([child.ClaimId]) && receipt.StoppedTerminalTargets.Length == 0 &&
                receipt.UnresolvedTerminalTargets.Length == 0 && receipt.ProcessRecordError is null,
                "A frozen claim without a live handle was silently dropped or reported stopped.");
            Require(AuthorityJson.Bytes(authority.QueryRootDrainChildren(claim, operation)).SequenceEqual(AuthorityJson.Bytes(receipt)) &&
                AuthorityJson.Bytes(authority.StopRootDrainChildren(claim, operation)).SequenceEqual(AuthorityJson.Bytes(receipt)),
                "The unresolved receipt did not replay identically.");
            using var storedRecord = JsonDocument.Parse(File.ReadAllBytes(Record(coordinator)));
            var stored = AuthorityJson.Read<RootChildStop>(storedRecord.RootElement.GetProperty("rootDrainIntents")[0].GetProperty("childStop"));
            Require(AuthorityJson.Bytes(stored).SequenceEqual(AuthorityJson.Bytes(receipt)), "The unresolved receipt was not persisted.");
            var state = storedRecord.RootElement.GetProperty("processClaims").EnumerateArray()
                .Single(entry => entry.GetProperty("claimId").GetString() == child.ClaimId).GetProperty("state").GetString();
            Require(state == "registered" && childProcess.WaitForExit(5000), "The unresolved claim was settled or its handle survived.");
            evidence["receipt"] = receipt;
        });

        Check("F06 root child stop recovery refuses an invalid persisted process error unchanged", evidence =>
        {
            var scope = NewDirectory(run, "child-error-code");
            var coordinator = NewDirectory(scope, "authority");
            using var authority = HostAuthority.Open(coordinator, registry, "0.1.0-alpha.1");
            var rootPath = NewDirectory(scope, "root");
            var owner = authority.ClaimRoot(rootPath).Binding;
            var writer = authority.PrepareRootProcess(owner, Id(), Idle(), rootPath, [], nodeDigest, workspaceWriter: true);
            var operation = Id();
            authority.BeginRootDrainOperation(writer, operation);
            var receipt = authority.StopRootDrainChildren(writer, operation);
            Require(receipt.State == "children-stopped" && receipt.ProcessRecordError is null,
                "The valid child-stop receipt fixture did not complete.");
            var recordPath = Record(coordinator);
            var tampered = JsonNode.Parse(File.ReadAllBytes(recordPath))!;
            tampered["rootDrainIntents"]![0]!["childStop"]!["state"] = "children-unresolved";
            tampered["rootDrainIntents"]![0]!["childStop"]!["processRecordError"] = "unregistered-error-code";
            File.WriteAllText(recordPath, tampered.ToJsonString());
            var bytes = File.ReadAllBytes(recordPath);
            Expect(() => HostAuthority.InspectRootDrainChildren(coordinator, registry, "0.1.0-alpha.1", owner,
                writer.ClaimId, operation), "OwnerRecoveryRequired");
            Require(bytes.SequenceEqual(File.ReadAllBytes(recordPath)), "Recovery inspection rewrote the malformed process error code.");
            evidence["invalidErrorCodeRefused"] = true;
            evidence["recordBytesPreserved"] = bytes.Length;
        });

        Check("F07 writer stop refuses until a complete child receipt is persisted", evidence =>
        {
            var scope = NewDirectory(run, "writer-refuse");
            var coordinator = NewDirectory(scope, "authority");
            using var authority = HostAuthority.Open(coordinator, registry, "0.1.0-alpha.1");
            var rootPath = NewDirectory(scope, "root");
            var owner = authority.ClaimRoot(rootPath).Binding;
            using var workspace = WorkspaceBootstrap.BindAsync(authority, owner, Id(), node, nodeDigest,
                runtimePath, runtimeManifestDigest, [], true).GetAwaiter().GetResult();
            using var writerProcess = Process.GetProcessById(workspace.Claim.Process.Identity.Pid);
            _ = writerProcess.Handle;
            var child = authority.PrepareRootProcess(owner, Id(), Idle(), rootPath, [], nodeDigest);
            workspace.AttachRootControlAsync(authority).GetAwaiter().GetResult();
            var operationId = Id();
            Control(workspace, "root.beginDrain", operationId);
            var before = File.ReadAllBytes(Record(coordinator));
            Expect(() => Control(workspace, "root.readyWriter", operationId), "OperationConflict");
            Expect(() => Control(workspace, "root.stopWriter", operationId), "OperationConflict");
            Expect(() => Control(workspace, "root.queryWriter", operationId), "OperationConflict");
            Expect(() => authority.ReadyRootDrainWriter(workspace.Claim, operationId), "OperationConflict");
            Expect(() => authority.StopRootDrainWriter(workspace.Claim, operationId), "OperationConflict");
            Expect(() => authority.QueryRootDrainWriter(workspace.Claim, operationId), "OperationConflict");
            Require(before.SequenceEqual(File.ReadAllBytes(Record(coordinator))) && !writerProcess.HasExited &&
                File.Exists(Path.Combine(rootPath, "workspace.sqlite")),
                "A missing child receipt stopped the writer, removed its workspace file or changed bytes.");
            // An unresolved child receipt keeps the writer out of reach as well.
            authority.ForgetLiveProcessForTest(child.ClaimId);
            var unresolved = AuthorityJson.Read<RootChildStop>(Control(workspace, "root.stopChildren", operationId));
            Require(unresolved.State == "children-unresolved" && unresolved.ProcessRecordError is null,
                "The fixture did not produce an unresolved child receipt.");
            var afterChild = File.ReadAllBytes(Record(coordinator));
            Expect(() => Control(workspace, "root.readyWriter", operationId), "OperationConflict");
            Expect(() => authority.ReadyRootDrainWriter(workspace.Claim, operationId), "OperationConflict");
            Expect(() => authority.StopRootDrainWriter(workspace.Claim, operationId), "OperationConflict");
            Expect(() => authority.QueryRootDrainWriter(workspace.Claim, operationId), "OperationConflict");
            Require(afterChild.SequenceEqual(File.ReadAllBytes(Record(coordinator))) && !writerProcess.HasExited &&
                File.Exists(Path.Combine(rootPath, "workspace.sqlite")), "An unresolved child receipt allowed a writer stop.");
            evidence["refusedWithoutChildReceipt"] = true;
            evidence["refusedWithUnresolvedChildReceipt"] = true;
            evidence["writerAlive"] = true;
        });

        Check("F07 writer stop records exit evidence and replays one authoritative receipt", evidence =>
        {
            var scope = NewDirectory(run, "writer-stop");
            var coordinator = NewDirectory(scope, "authority");
            using var authority = HostAuthority.Open(coordinator, registry, "0.1.0-alpha.1");
            var rootPath = NewDirectory(scope, "root");
            var owner = authority.ClaimRoot(rootPath).Binding;
            var writerOperation = Id();
            var slot = authority.HoldResources(owner, writerOperation, true, null).Single();
            var writer = authority.PrepareRootProcess(owner, writerOperation, Idle(), rootPath, [], nodeDigest,
                executionResourceClaimIds: [slot.ClaimId], workspaceWriter: true);
            using var writerProcess = Process.GetProcessById(writer.Process.Identity.Pid);
            _ = writerProcess.Handle;
            var child = authority.PrepareRootProcess(owner, Id(), Idle(), rootPath, [], nodeDigest);
            using var childProcess = Process.GetProcessById(child.Process.Identity.Pid);
            // Another root's original writer must already exist before this root starts draining.
            var otherPath = NewDirectory(scope, "other");
            var otherRoot = authority.ClaimRoot(otherPath).Binding;
            var otherWriter = authority.PrepareRootProcess(otherRoot, Id(), Idle(), otherPath, [], nodeDigest, workspaceWriter: true);
            authority.ResumeRootProcess(otherRoot, otherWriter.ClaimId);
            using var otherWriterProcess = Process.GetProcessById(otherWriter.Process.Identity.Pid);
            _ = otherWriterProcess.Handle;
            var operationId = Id();
            authority.BeginRootDrainOperation(writer, operationId);
            var childReceipt = authority.StopRootDrainChildren(writer, operationId);
            Require(childReceipt.State == "children-stopped" && childProcess.WaitForExit(5000),
                "The complete child receipt fixture did not stop its child.");
            Expect(() => authority.QueryRootDrainWriter(writer, operationId), "OperationConflict");
            var receipt = authority.StopRootDrainWriter(writer, operationId);
            Require(receipt.SchemaVersion == 1 && receipt.State == "writer-stopped" && receipt.WriterClaimId == writer.ClaimId &&
                receipt.ParentExited && receipt.ExitCode is not null && receipt.JobEmpty &&
                receipt.FenceError is null && receipt.ProcessRecordError is null,
                "The writer stop receipt did not carry the observed exit evidence.");
            Require(writerProcess.WaitForExit(5000), "One writer stop did not close the writer's Job.");
            using (var storedRecord = JsonDocument.Parse(File.ReadAllBytes(Record(coordinator))))
            {
                var stored = AuthorityJson.Read<RootWriterStop>(storedRecord.RootElement.GetProperty("rootDrainIntents")[0].GetProperty("writerStop"));
                Require(AuthorityJson.Bytes(stored).SequenceEqual(AuthorityJson.Bytes(receipt)), "The authority record lost the writer stop receipt.");
                var states = storedRecord.RootElement.GetProperty("processClaims").EnumerateArray()
                    .ToDictionary(claim => claim.GetProperty("claimId").GetString()!, claim => claim.GetProperty("state").GetString()!);
                Require(states[writer.ClaimId] == "stopped" && states[child.ClaimId] == "stopped",
                    "The writer claim was not persisted stopped with the receipt.");
                var otherClaim = storedRecord.RootElement.GetProperty("processClaims").EnumerateArray()
                    .Single(claim => claim.GetProperty("claimId").GetString() == otherWriter.ClaimId);
                Require(otherClaim.GetProperty("state").GetString() == "registered" &&
                    otherClaim.GetProperty("workspaceWriter").GetBoolean(),
                    "This root's stops changed another root's registered writer claim.");
                Require(!otherWriterProcess.HasExited, "This root's stops stopped another root's writer process.");
                var released = storedRecord.RootElement.GetProperty("resourceClaims").EnumerateArray()
                    .Single(claim => claim.GetProperty("claimId").GetString() == slot.ClaimId).GetProperty("state").GetString();
                Require(released == "released", "The stopped writer's execution resource was not released in the same record.");
            }
            Require(AuthorityJson.Bytes(authority.StopRootDrainWriter(writer, operationId)).SequenceEqual(AuthorityJson.Bytes(receipt)) &&
                AuthorityJson.Bytes(authority.QueryRootDrainWriter(writer, operationId)).SequenceEqual(AuthorityJson.Bytes(receipt)),
                "The stopped writer did not replay one authoritative receipt.");
            var inspected = HostAuthority.InspectRootDrainWriter(coordinator, registry, "0.1.0-alpha.1", owner, writer.ClaimId, operationId);
            Require(AuthorityJson.Bytes(inspected).SequenceEqual(AuthorityJson.Bytes(receipt)), "Recovery inspection changed the writer receipt.");
            Expect(() => HostAuthority.InspectRootDrainWriter(coordinator, registry, "0.1.0-alpha.1", owner, writer.ClaimId, Id()),
                "OperationConflict");
            // The writer's pipe is gone; a surviving Host serves the same record by operation id
            // and must return the durable receipt without a stop or a replayed writer command.
            using var statusServer = new AuthorityPipeServer(authority, [authority.Process], allowSameUserReadOnly: true);
            var survived = RootDrainStatus.ObserveAt(coordinator, operationId, registry, "0.1.0-alpha.1");
            var survivedReceipt = survived.WriterStop ?? throw new InvalidOperationException("The surviving observer returned no writer receipt.");
            Require(survived.State == "found" && survived.DrainState == "draining" && survived.OperationId == operationId &&
                survived.WorkspaceClaimId == writer.ClaimId &&
                AuthorityJson.Bytes(survivedReceipt).SequenceEqual(AuthorityJson.Bytes(receipt)),
                "A surviving observer did not read the durable writer receipt by operation id.");
            using (new AuthorityPipeServer(authority, [authority.Process]))
            {
                var description = AuthorityPipeClient.DescribeAsync(authority.Descriptor, authority.Process,
                    TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
                Require(description.Descriptor.Endpoint == authority.Descriptor.Endpoint,
                    "Descriptor discovery did not remain available beside the read-only query.");
                var alongsideDiscovery = RootDrainStatus.ObserveAt(coordinator, operationId, registry, "0.1.0-alpha.1");
                Require(AuthorityJson.Bytes(alongsideDiscovery.WriterStop!).SequenceEqual(AuthorityJson.Bytes(receipt)),
                    "A read-only query collided with the descriptor discovery endpoint.");
            }
            var absent = RootDrainStatus.ObserveAt(coordinator, Id(), registry, "0.1.0-alpha.1");
            Require(absent.State == "absent" && absent.Error == "OperationConflict" &&
                absent.WriterStop is null && absent.ChildStop is null,
                "An unknown operation id returned a receipt or a non-absent state.");
            evidence["survivingObserverReceipt"] = survivedReceipt;
            // The untouched root still admits and runs a new process after this root's stops.
            var admitted = authority.PrepareRootProcess(otherRoot, Id(), Idle(), otherPath, [], nodeDigest);
            authority.ResumeRootProcess(otherRoot, admitted.ClaimId);
            using var admittedProcess = Process.GetProcessById(admitted.Process.Identity.Pid);
            _ = admittedProcess.Handle;
            Require(!otherWriterProcess.HasExited && !admittedProcess.HasExited,
                "Another root stopped admitting or running after this root's stops.");
            var drained = authority.DrainRoot(otherRoot);
            Require(drained.FenceError is null && drained.ProcessRecordError is null &&
                drained.StoppedProcesses.Contains(otherWriter.ClaimId) && drained.StoppedProcesses.Contains(admitted.ClaimId),
                "Another root no longer admits or drains normally.");
            Require(otherWriterProcess.WaitForExit(5000) && admittedProcess.WaitForExit(5000),
                "This root's writer stop left another root's processes outside its own drain.");
            evidence["receipt"] = receipt;
            evidence["releasedResource"] = slot.ClaimId;
            evidence["otherRootWriterSurvived"] = true;
            evidence["otherRootWriterClaim"] = otherWriter.ClaimId;
            evidence["otherRootAdmission"] = admitted.ClaimId;
        });

        Check("F07 writer stop publication failure preserves the original record and fails closed", evidence =>
        {
            var scope = NewDirectory(run, "writer-failure");
            var coordinator = NewDirectory(scope, "authority");
            using var authority = HostAuthority.Open(coordinator, registry, "0.1.0-alpha.1");
            var path = NewDirectory(scope, "root");
            var owner = authority.ClaimRoot(path).Binding;
            var writerOperation = Id();
            var slot = authority.HoldResources(owner, writerOperation, true, null).Single();
            var writer = authority.PrepareRootProcess(owner, writerOperation, Idle(), path, [], nodeDigest,
                executionResourceClaimIds: [slot.ClaimId], workspaceWriter: true);
            using var writerProcess = Process.GetProcessById(writer.Process.Identity.Pid);
            _ = writerProcess.Handle;
            var child = authority.PrepareRootProcess(owner, Id(), Idle(), path, [], nodeDigest);
            using var childProcess = Process.GetProcessById(child.Process.Identity.Pid);
            var operation = Id();
            authority.BeginRootDrainOperation(writer, operation);
            Require(authority.StopRootDrainChildren(writer, operation).State == "children-stopped" &&
                childProcess.WaitForExit(5000), "The child receipt fixture did not complete.");
            var before = File.ReadAllBytes(Record(coordinator));
            using (File.Open(Record(coordinator), FileMode.Open, FileAccess.Read, FileShare.Read))
                Expect(() => authority.StopRootDrainWriter(writer, operation), "OwnerRecoveryRequired");
            Require(File.ReadAllBytes(Record(coordinator)).SequenceEqual(before) && writerProcess.WaitForExit(5000),
                "Failed writer publication changed the record or left the stopped writer running.");
            using (var storedRecord = JsonDocument.Parse(File.ReadAllBytes(Record(coordinator))))
            {
                var state = storedRecord.RootElement.GetProperty("processClaims").EnumerateArray()
                    .Single(claim => claim.GetProperty("claimId").GetString() == writer.ClaimId).GetProperty("state").GetString();
                Require(state == "registered" && !storedRecord.RootElement.GetProperty("rootDrainIntents")[0].TryGetProperty("writerStop", out _),
                    "Failed publication did not preserve the registered claim and the original receipt-free record.");
            }
            Expect(() => authority.StopRootDrainWriter(writer, operation), "OwnerRecoveryRequired");
            Expect(() => authority.QueryRootDrainWriter(writer, operation), "OwnerRecoveryRequired");
            Expect(() => HostAuthority.InspectRootDrainWriter(coordinator, registry, "0.1.0-alpha.1", owner, writer.ClaimId, operation),
                "OperationConflict");
            evidence["originalBytes"] = before.Length;
            evidence["failClosed"] = new[] { "restop", "query-writer", "inspect" };
        });

        Check("F07 writer stop refuses foreign tuples without mutation", evidence =>
        {
            var scope = NewDirectory(run, "writer-tuples");
            var coordinator = NewDirectory(scope, "authority");
            using var authority = HostAuthority.Open(coordinator, registry, "0.1.0-alpha.1");
            var path = NewDirectory(scope, "root");
            var owner = authority.ClaimRoot(path).Binding;
            var secondPath = NewDirectory(scope, "other");
            var second = authority.ClaimRoot(secondPath).Binding;
            var writerOperation = Id();
            var slot = authority.HoldResources(owner, writerOperation, true, null).Single();
            var claim = authority.PrepareRootProcess(owner, writerOperation, Idle(), path, [], nodeDigest,
                executionResourceClaimIds: [slot.ClaimId], workspaceWriter: true);
            using var claimProcess = Process.GetProcessById(claim.Process.Identity.Pid);
            _ = claimProcess.Handle;
            var child = authority.PrepareRootProcess(owner, Id(), Idle(), path, [], nodeDigest);
            using var childProcess = Process.GetProcessById(child.Process.Identity.Pid);
            var other = authority.PrepareRootProcess(second, Id(), Idle(), secondPath, [], nodeDigest, workspaceWriter: true);
            using var otherProcess = Process.GetProcessById(other.Process.Identity.Pid);
            var operation = Id();
            authority.BeginRootDrainOperation(claim, operation);
            Require(authority.StopRootDrainChildren(claim, operation).State == "children-stopped" &&
                childProcess.WaitForExit(5000), "The child receipt fixture did not complete.");
            var before = File.ReadAllBytes(Record(coordinator));
            Expect(() => authority.StopRootDrainWriter(claim with { ClaimId = Id() }, operation), "OperationConflict");
            Expect(() => authority.StopRootDrainWriter(claim with { Owner = second }, operation), "OperationConflict");
            Expect(() => authority.StopRootDrainWriter(claim, Id()), "OperationConflict");
            Expect(() => authority.QueryRootDrainWriter(claim, Id()), "OperationConflict");
            Expect(() => authority.StopRootDrainWriter(child, operation), "OperationConflict");
            Expect(() => authority.StopRootDrainWriter(other, operation), "OperationConflict");
            Require(File.ReadAllBytes(Record(coordinator)).SequenceEqual(before) && !claimProcess.HasExited && !otherProcess.HasExited,
                "Refused writer stop mutated authority bytes or stopped a foreign process.");
            var receipt = authority.StopRootDrainWriter(claim, operation);
            Require(receipt.State == "writer-stopped" && claimProcess.WaitForExit(5000),
                "The original tuple did not stop the writer after foreign refusals.");
            evidence["refusedTuples"] = new[] { "wrong-claim", "wrong-owner", "wrong-operation", "non-writer", "other-root", "query" };
            evidence["receipt"] = receipt;
        });

        Check("F07 writer stop recovery refuses an invalid persisted writer stop unchanged", evidence =>
        {
            var scope = NewDirectory(run, "writer-recovery");
            var coordinator = NewDirectory(scope, "authority");
            using var authority = HostAuthority.Open(coordinator, registry, "0.1.0-alpha.1");
            var rootPath = NewDirectory(scope, "root");
            var owner = authority.ClaimRoot(rootPath).Binding;
            var writerOperation = Id();
            var slot = authority.HoldResources(owner, writerOperation, true, null).Single();
            var writer = authority.PrepareRootProcess(owner, writerOperation, Idle(), rootPath, [], nodeDigest,
                executionResourceClaimIds: [slot.ClaimId], workspaceWriter: true);
            using var writerProcess = Process.GetProcessById(writer.Process.Identity.Pid);
            _ = writerProcess.Handle;
            var operation = Id();
            authority.BeginRootDrainOperation(writer, operation);
            Require(authority.StopRootDrainChildren(writer, operation).State == "children-stopped",
                "The child receipt fixture did not complete.");
            var receipt = authority.StopRootDrainWriter(writer, operation);
            Require(receipt.State == "writer-stopped" && writerProcess.WaitForExit(5000),
                "The valid writer stop fixture did not complete.");
            var recordPath = Record(coordinator);
            var valid = File.ReadAllBytes(recordPath);
            void Tamper(Action<JsonNode> mutate, string label)
            {
                var tampered = JsonNode.Parse(valid)!;
                mutate(tampered["rootDrainIntents"]![0]!["writerStop"]!);
                File.WriteAllText(recordPath, tampered.ToJsonString());
                var bytes = File.ReadAllBytes(recordPath);
                Expect(() => HostAuthority.InspectRootDrainWriter(coordinator, registry, "0.1.0-alpha.1", owner,
                    writer.ClaimId, operation), "OwnerRecoveryRequired");
                Require(bytes.SequenceEqual(File.ReadAllBytes(recordPath)), "Recovery inspection rewrote the " + label + " tamper.");
            }
            Tamper(stop => stop["state"] = "writer-unresolved", "state");
            Tamper(stop => stop["exitCode"] = null, "exit-evidence");
            Tamper(stop => stop["writerClaimId"] = Id(), "writer-claim");
            Tamper(stop => stop["processRecordError"] = "unregistered-error-code", "error-code");
            Tamper(stop => stop["fenceError"] = "ResourceBusy", "fence-error");
            File.WriteAllBytes(recordPath, valid);
            Require(HostAuthority.InspectRootDrainWriter(coordinator, registry, "0.1.0-alpha.1", owner, writer.ClaimId, operation)
                is { State: "writer-stopped" }, "The restored original writer receipt was not readable.");
            evidence["refusedTampers"] = new[] { "state", "exit-evidence", "writer-claim", "error-code", "fence-error" };
            evidence["recordBytesPreserved"] = valid.Length;
        });

        Check("F07 writer stop authenticated transport rejects altered tuples without mutation", evidence =>
        {
            var scope = NewDirectory(run, "writer-transport");
            var coordinator = NewDirectory(scope, "authority");
            using var authority = HostAuthority.Open(coordinator, registry, "0.1.0-alpha.1");
            var path = NewDirectory(scope, "root");
            var root = authority.ClaimRoot(path);
            var script = Path.Combine(scope, "writer-transport-fixture.cjs");
            File.WriteAllText(script, WriterTransportFixture);
            using var channel = new WorkspaceBootstrapChannel();
            var claim = authority.PrepareRootProcess(root.Binding, Id(), new CommandSpec(node, [script], "exe"), path, [],
                nodeDigest, channel.ChildHandles, workspaceWriter: true);
            channel.ReleaseChildHandles();
            authority.ResumeRootProcess(root.Binding, claim.ClaimId);
            using var writerProcess = Process.GetProcessById(claim.Process.Identity.Pid);
            _ = writerProcess.Handle;
            var operation = Id();
            authority.BeginRootDrainOperation(claim, operation);
            Require(authority.StopRootDrainChildren(claim, operation).State == "children-stopped",
                "The transport fixture could not complete the child receipt.");
            var key = RandomNumberGenerator.GetBytes(32);
            using (var server = new AuthorityPipeServer(authority, [claim.Process], root: new(claim, key)))
            {
                var before = File.ReadAllBytes(Record(coordinator));
                foreach (var mode in new[] { "owner", "claim", "epoch", "extra", "nonce", "oversize", "query" })
                {
                    var response = ExchangeFixture(new { endpoint = server.Endpoint, key = Convert.ToHexStringLower(key),
                        authorityId = authority.Descriptor.AuthorityId, authorityEpoch = authority.Descriptor.AuthorityEpoch,
                        owner = root.Binding, workspaceClaimId = claim.ClaimId, operationId = operation, mode });
                    Require(response.GetProperty("accepted").GetBoolean() == false && before.SequenceEqual(File.ReadAllBytes(Record(coordinator))) &&
                        !writerProcess.HasExited, "Altered writer transport request mutated authority: " + mode);
                }
                var readiness = ExchangeFixture(new { endpoint = server.Endpoint, key = Convert.ToHexStringLower(key),
                    authorityId = authority.Descriptor.AuthorityId, authorityEpoch = authority.Descriptor.AuthorityEpoch,
                    owner = root.Binding, workspaceClaimId = claim.ClaimId, operationId = operation, mode = "valid" });
                Require(readiness.GetProperty("accepted").GetBoolean() &&
                    readiness.GetProperty("state").GetString() == "writer-ready",
                    "The live writer did not receive its readiness acknowledgement: " + readiness.GetRawText());
                Require(writerProcess.WaitForExit(5000), "The authenticated original writer stop did not close the writer.");
            }
            // Dispose joined the serving loop, so the stop's publication is complete and no authority
            // record handle is open while this inspection opens the same directory.
            // The stopped writer's own root-control query must fail even though its claim object is
            // still in hand; only the surviving Host record remains authoritative.
            Expect(() => authority.QueryRootDrainOperation(claim, operation), "OperationConflict");
            var receipt = HostAuthority.InspectRootDrainWriter(coordinator, registry, "0.1.0-alpha.1", root.Binding, claim.ClaimId, operation);
            Require(receipt.State == "writer-stopped" && receipt.WriterClaimId == claim.ClaimId &&
                AuthorityJson.Bytes(authority.QueryRootDrainWriter(claim, operation)).SequenceEqual(AuthorityJson.Bytes(receipt)),
                "The surviving Host could not query the authoritative receipt after the writer exited.");
            CryptographicOperations.ZeroMemory(key);
            evidence["rejectedModes"] = new[] { "owner", "claim", "epoch", "extra", "nonce", "oversize", "query" };
            evidence["readinessAcknowledged"] = true;
            evidence["receipt"] = receipt;

            JsonElement ExchangeFixture<T>(T request)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                AuthorityPipeFrame.WriteAsync(channel.ToChild, AuthorityJson.Bytes(request), deadline.Token).WaitAsync(deadline.Token).GetAwaiter().GetResult();
                return WireJson.Parse(AuthorityPipeFrame.ReadAsync(channel.FromChild, deadline.Token).WaitAsync(deadline.Token).GetAwaiter().GetResult());
            }
        });

        Check("F07 stopped bootstrap writer leaves the durable receipt to surviving Host inspection", evidence =>
        {
            // The session ledger adds "-journal" beside events/sessions.sqlite. Keep this
            // fixture's scope short so the CI TEMP prefix stays below the Windows MAX_PATH
            // boundary; this check covers receipt ownership, not long-path support.
            var scope = NewDirectory(run, "receipt");
            var coordinator = NewDirectory(scope, "authority");
            using var authority = HostAuthority.Open(coordinator, registry, "0.1.0-alpha.1");
            var rootPath = NewDirectory(scope, "root");
            var owner = authority.ClaimRoot(rootPath).Binding;
            using var workspace = WorkspaceBootstrap.BindAsync(authority, owner, Id(), node, nodeDigest,
                runtimePath, runtimeManifestDigest, [], true).GetAwaiter().GetResult();
            using var writerProcess = Process.GetProcessById(workspace.Claim.Process.Identity.Pid);
            _ = writerProcess.Handle;
            var operation = Id();
            authority.BeginRootDrainOperation(workspace.Claim, operation);
            Require(authority.StopRootDrainChildren(workspace.Claim, operation).State == "children-stopped",
                "The bootstrap writer's empty child partition was not stopped.");
            var receipt = authority.StopRootDrainWriter(workspace.Claim, operation);
            Require(receipt.State == "writer-stopped" && writerProcess.WaitForExit(5000),
                "The bootstrap writer did not stop with a complete receipt.");
            Expect(() => authority.QueryRootDrainOperation(workspace.Claim, operation), "OperationConflict");
            var inspected = HostAuthority.InspectRootDrainWriter(coordinator, registry, "0.1.0-alpha.1", owner,
                workspace.Claim.ClaimId, operation);
            Require(AuthorityJson.Bytes(inspected).SequenceEqual(AuthorityJson.Bytes(receipt)),
                "The surviving Host inspection did not return the durable bootstrap writer receipt.");
            // The surviving same-user app reads the receipt through the live Host pipe instead of
            // opening the fixed coordination store, which only the service identity may open.
            var hosted = RootDrainStatus.ObserveAtHost(coordinator, operation, registry, "0.1.0-alpha.1");
            Require(hosted.State == "found" && hosted.OperationId == operation && hosted.WorkspaceClaimId == workspace.Claim.ClaimId &&
                hosted.WriterStop is { } hostedWriter && AuthorityJson.Bytes(hostedWriter).SequenceEqual(AuthorityJson.Bytes(receipt)),
                "The live Host did not serve the durable bootstrap writer receipt: " + AuthorityJson.Bytes(hosted).Length + " bytes");
            // A separate non-elevated process must obtain the very same persisted receipt from the
            // live Host pipe after the writer exited, without writing or stopping anything itself.
            var recordBeforeChild = File.ReadAllBytes(Record(coordinator));
            var writerExitedBeforeChild = writerProcess.HasExited;
            var start = new ProcessStartInfo(Environment.ProcessPath ?? throw new InvalidOperationException("Missing harness executable."))
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var value in new[] { typeof(RootDrainControlChecks).Assembly.Location, "--root-drain-query-child",
                "--coordination-store", coordinator, "--operation-id", operation, "--product-version", "0.1.0-alpha.1" })
                start.ArgumentList.Add(value);
            using var queryChild = Process.Start(start) ?? throw new InvalidOperationException("Root status child did not start.");
            var childErrors = queryChild.StandardError.ReadToEndAsync();
            string childOutput;
            string childStderr;
            try
            {
                childOutput = queryChild.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
                childStderr = childErrors.GetAwaiter().GetResult();
                Require(queryChild.WaitForExit(10_000), "Root status child did not exit: " + childOutput + childStderr);
            }
            finally
            {
                if (!queryChild.HasExited) { queryChild.Kill(entireProcessTree: true); queryChild.WaitForExit(2000); }
            }
            Require(queryChild.ExitCode == 0, "Root status child failed with exit " + queryChild.ExitCode + ": " + childStderr);
            using var childDocument = JsonDocument.Parse(childOutput);
            var childResult = AuthorityJson.Read<RootDrainStatusResult>(childDocument.RootElement);
            Require(childResult.State == "found" && childResult.OperationId == operation &&
                childResult.WriterStop is { } childWriter && AuthorityJson.Bytes(childWriter).SequenceEqual(AuthorityJson.Bytes(receipt)),
                "The separate same-user process did not obtain the persisted writer receipt from the live Host: " + childOutput);
            Require(recordBeforeChild.SequenceEqual(File.ReadAllBytes(Record(coordinator))) && writerProcess.HasExited == writerExitedBeforeChild,
                "The surviving Host query changed the durable record or the stopped writer's state.");
            evidence["hostedReceipt"] = hosted;
            evidence["childProcessId"] = queryChild.Id;
            evidence["receipt"] = receipt;
            evidence["writerExitObserved"] = true;
        });

        Check("F07 root status query refuses a wrong owner or claim without returning a receipt", evidence =>
        {
            var scope = NewDirectory(run, "status-refusal");
            var coordinator = NewDirectory(scope, "authority");
            using var authority = HostAuthority.Open(coordinator, registry, "0.1.0-alpha.1");
            var rootPath = NewDirectory(scope, "root");
            var owner = authority.ClaimRoot(rootPath).Binding;
            using var workspace = WorkspaceBootstrap.BindAsync(authority, owner, Id(), node, nodeDigest,
                runtimePath, runtimeManifestDigest, [], true).GetAwaiter().GetResult();
            using var writerProcess = Process.GetProcessById(workspace.Claim.Process.Identity.Pid);
            _ = writerProcess.Handle;
            var operation = Id();
            authority.BeginRootDrainOperation(workspace.Claim, operation);
            Require(authority.StopRootDrainChildren(workspace.Claim, operation).State == "children-stopped",
                "The refusal fixture's empty child partition was not stopped.");
            var receipt = authority.StopRootDrainWriter(workspace.Claim, operation);
            Require(receipt.State == "writer-stopped" && writerProcess.WaitForExit(5000),
                "The refusal fixture's writer did not stop with a complete receipt.");
            var wrongOwner = authority.ClaimRoot(NewDirectory(scope, "wrong-root")).Binding;
            var before = File.ReadAllBytes(Record(coordinator));
            var queryDescriptor = authority.Descriptor with
            {
                Endpoint = AuthorityPipeServer.QueryEndpoint(authority.Descriptor.Endpoint),
            };
            var refusals = new List<string>();
            foreach (var (candidate, claim) in new[] { (wrongOwner, workspace.Claim.ClaimId), (owner, Id()) })
                refusals.Add(Refusal(() => AuthorityPipeClient.QueryRootStatusAsync(queryDescriptor, authority.Process,
                    candidate, claim, operation, TimeSpan.FromSeconds(2)).GetAwaiter().GetResult()));
            Require(before.SequenceEqual(File.ReadAllBytes(Record(coordinator))),
                "A refused root status query changed the durable authority record.");
            var served = AuthorityPipeClient.QueryRootStatusAsync(queryDescriptor, authority.Process, owner,
                workspace.Claim.ClaimId, operation, TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            Require(served.State == "found" && served.OperationId == operation && served.WriterStop is { } writerStop &&
                AuthorityJson.Bytes(writerStop).SequenceEqual(AuthorityJson.Bytes(receipt)),
                "The live Host did not serve the exact receipt to its bound owner and workspace claim.");
            evidence["refusedWith"] = refusals;
            evidence["servedReceipt"] = served;
        });

        Check("F07 root status CLI serves the persisted writer receipt after writer exit", evidence =>
        {
            // The real Host CLI validates the store's recorded product version against its own
            // informational version, so this fixture must be opened with that exact string.
            var productVersion = typeof(HostAuthority).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? throw new InvalidOperationException("The Host assembly carries no informational version.");
            var scope = NewDirectory(run, "status-cli");
            var coordinator = NewDirectory(scope, "authority");
            using var authority = HostAuthority.Open(coordinator, registry, productVersion);
            var rootPath = NewDirectory(scope, "root");
            var owner = authority.ClaimRoot(rootPath).Binding;
            using var workspace = WorkspaceBootstrap.BindAsync(authority, owner, Id(), node, nodeDigest,
                runtimePath, runtimeManifestDigest, [], true).GetAwaiter().GetResult();
            using var writerProcess = Process.GetProcessById(workspace.Claim.Process.Identity.Pid);
            _ = writerProcess.Handle;
            var operation = Id();
            authority.BeginRootDrainOperation(workspace.Claim, operation);
            Require(authority.StopRootDrainChildren(workspace.Claim, operation).State == "children-stopped",
                "The CLI fixture's empty child partition was not stopped.");
            var receipt = authority.StopRootDrainWriter(workspace.Claim, operation);
            Require(receipt.State == "writer-stopped" && writerProcess.WaitForExit(5000),
                "The CLI fixture's writer did not stop with a complete receipt.");
            var receiptBytes = AuthorityJson.Bytes(receipt);
            var recordBefore = File.ReadAllBytes(Record(coordinator));
            // The surviving Host runs in this standard-user process; the CLI child inherits that token.
            var elevatedParent = BootstrapProcess.IsElevated();
            Require(!elevatedParent, "The CLI fixture requires a non-elevated standard-user parent.");
            var start = new ProcessStartInfo(Environment.ProcessPath ?? throw new InvalidOperationException("Missing harness executable."))
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var value in new[] { typeof(HostAuthority).Assembly.Location,
                "authority", "root-drain", "status", "--operation-id", operation, "--coordination-store", coordinator })
                start.ArgumentList.Add(value);
            using var cli = Process.Start(start) ?? throw new InvalidOperationException("The root status CLI did not start.");
            var errors = cli.StandardError.ReadToEndAsync();
            string output;
            string stderr;
            try
            {
                output = cli.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
                stderr = errors.WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
                Require(cli.WaitForExit(20_000), "The root status CLI did not exit: " + output + stderr);
            }
            finally
            {
                if (!cli.HasExited) { cli.Kill(entireProcessTree: true); cli.WaitForExit(2000); }
            }
            Require(cli.ExitCode == 0, "The root status CLI failed with exit " + cli.ExitCode + ": " + output + stderr);
            using var document = JsonDocument.Parse(output);
            var result = AuthorityJson.Read<RootDrainStatusResult>(document.RootElement);
            Require(result.State == "found" && result.OperationId == operation &&
                result.WorkspaceClaimId == workspace.Claim.ClaimId && result.WriterStop is { } served &&
                AuthorityJson.Bytes(served).SequenceEqual(receiptBytes),
                "The real Host CLI did not serve the persisted writer receipt: " + output + stderr);
            Require(writerProcess.HasExited, "The CLI query resurrected the stopped writer.");
            var preserved = recordBefore.SequenceEqual(File.ReadAllBytes(Record(coordinator)));
            Require(preserved, "The root status CLI changed the durable authority record.");
            evidence["productVersion"] = productVersion;
            evidence["cliExitCode"] = cli.ExitCode;
            evidence["elevatedParent"] = elevatedParent;
            evidence["recordBytesPreserved"] = preserved;
            evidence["receipt"] = receipt;
        });

        return checks;

        CommandSpec Idle() => new(node, ["-e", "setInterval(()=>{},1000)"], "exe");
        void Check(string name, Action<Dictionary<string, object?>> action)
        {
            if (onlyCheck is not null && !string.Equals(name, onlyCheck, StringComparison.Ordinal)) return;
            Console.Error.WriteLine("START " + name);
            var evidence = new Dictionary<string, object?> { ["scope"] = "isolated-real-host-node" };
            var elapsed = Stopwatch.StartNew();
            try { action(evidence); checks.Add(new(name, true, null, evidence)); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                evidence["elapsedMilliseconds"] = elapsed.ElapsedMilliseconds;
                evidence["exception"] = error.ToString();
                checks.Add(new(name, false, error.GetType().Name + ": " + error.Message, evidence));
            }
            Console.Error.WriteLine($"END {name} (passed={checks[^1].Passed})");
        }
    }

    internal static int RunRecoveryChild(string scratch, string schemaDirectory, string node)
    {
        var digest = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(node)));
        if (digest != "63c259c81e5d472b5f11c8d506070130cb04a1ecf84b80377a34ed6ec9048088") return 4;
        var coordinator = NewDirectory(scratch, "authority");
        var rootPath = NewDirectory(scratch, "root");
        // Deliberately bypass IDisposable below: the OS must close the original Host's Job handles.
        var authority = HostAuthority.Open(coordinator, ContractRegistry.Load(schemaDirectory), "0.1.0-alpha.1");
        var root = authority.ClaimRoot(rootPath);
        var writer = authority.PrepareRootProcess(root.Binding, Id(), new CommandSpec(node, ["-e", "setInterval(()=>{},1000)"], "exe"),
            rootPath, [], digest, workspaceWriter: true);
        authority.ResumeRootProcess(root.Binding, writer.ClaimId);
        var intent = authority.BeginRootDrainOperation(writer, Id());
        Console.WriteLine(JsonSerializer.Serialize(new { coordinator, rootPath, intent, writer = writer.Process }, AuthorityJson.Options));
        Console.Out.Flush();
        if (Console.ReadLine() != "exit") return 4;
        Environment.Exit(0);
        return 0;
    }

    private static JsonElement Control(WorkspaceBootstrap workspace, string name, string operationId) =>
        workspace.ExchangeControlAsync(new { name, operationId }).GetAwaiter().GetResult();
    private static string Record(string directory) => Path.Combine(directory, ".chipdeck-authority.json");
    private static string NewDirectory(string parent, string prefix) => Directory.CreateDirectory(Path.Combine(parent, prefix + "-" + Guid.NewGuid().ToString("N"))).FullName;
    private static string Id() => Guid.NewGuid().ToString("D");
    private static void Require(bool condition, string error) { if (!condition) throw new InvalidOperationException(error); }
    private static void Expect(Action action, string code)
    {
        try { action(); }
        catch (ContractError error) when (error.Code == code) { return; }
        throw new InvalidOperationException("Expected " + code);
    }
    private static string Refusal(Action action)
    {
        try { action(); }
        catch (ContractError error) { return error.Code; }
        throw new InvalidOperationException("The refused root status query returned a result.");
    }

    private static (string RuntimePath, string ManifestDigest, string EntryPath) CreateControlCrashRuntime(string scope, string source,
        string entrySource = ControlCrashBootstrap)
    {
        var runtime = Path.Combine(scope, "runtime");
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(source, "workspace-runtime.json")))!.AsObject();
        var files = manifest["files"]!.AsArray();
        foreach (var file in files)
        {
            var relative = file!["path"]!.GetValue<string>();
            var target = Path.Combine(runtime, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(Path.Combine(source, relative.Replace('/', Path.DirectorySeparatorChar)), target);
        }
        var entry = Path.Combine(runtime, WorkspaceRuntimeLease.Entry);
        File.WriteAllText(entry, entrySource);
        files.Single(file => file!["path"]!.GetValue<string>() == WorkspaceRuntimeLease.Entry)!["sha256"] =
            Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(entry)));
        var manifestBytes = AuthorityJson.Bytes(manifest);
        File.WriteAllBytes(Path.Combine(runtime, "workspace-runtime.json"), manifestBytes);
        return (runtime, Convert.ToHexStringLower(SHA256.HashData(manifestBytes)), entry);
    }

    // Bound-writer credential probe: ACK startup, accept root.attach, then drive the
    // real TS AuthorityRootPipe credential exchange and report only booleans/codes
    // (never the secret) to the result file. Blocks on stdin until the Host closes it.
    private static string CredentialProbeBootstrap(string pinnedId, int bindingRevision, string resultPath) => """
        import { readSync, writeSync, writeFileSync } from 'node:fs';
        import { AuthorityRootPipe } from './operations/authority-root-pipe.ts';
        function exact(n) { const b=Buffer.alloc(n); for(let p=0;p<n;){const c=readSync(0,b,p,n-p,null);if(!c)throw Error('eof');p+=c;}return b; }
        function read() { return JSON.parse(exact(exact(4).readUInt32LE()).toString()); }
        function write(v) { const b=Buffer.from(JSON.stringify(v)),h=Buffer.alloc(4);h.writeUInt32LE(b.length);for(const part of [h,b])for(let p=0;p<part.length;)p+=writeSync(1,part,p,part.length-p); }
        const start = read();
        write({protocolVersion:1, nonce:start.nonce, owner:start.owner, claimId:start.claimId, pid:process.pid});
        const attach = read();
        write({ result: null });
        const pipe = new AuthorityRootPipe(attach.endpoint, start.owner, start.claimId, Buffer.from(attach.launchKey, 'hex'));
        async function attempt(credentialId, providerId, revision) {
          try { const r = await pipe.resolveCredential(credentialId, providerId, revision); return { secret: r.secret, secretVersion: r.secretVersion }; }
          catch (e) { return { error: e?.code ?? 'unknown' }; }
        }
        const valid = await attempt('__PINNED__', 'provider-chat', __REVISION__);
        const wrongId = await attempt('__WRONG__', 'provider-chat', __REVISION__);
        const wrongProvider = await attempt('__PINNED__', 'other-provider', __REVISION__);
        const wrongRevision = await attempt('__PINNED__', 'provider-chat', __REVISION__ + 1);
        writeFileSync('__RESULT__', JSON.stringify({
          validSecretMatches: valid.secret === 'f08-pipe-secret',
          validSecretVersion: valid.secretVersion ?? null,
          wrongIdError: wrongId.error ?? null,
          wrongProviderError: wrongProvider.error ?? null,
          wrongRevisionError: wrongRevision.error ?? null,
        }));
        pipe.dispose();
        for (;;) { read(); }
        """.Replace("__PINNED__", pinnedId)
            .Replace("__WRONG__", Guid.NewGuid().ToString("D"))
            .Replace("__REVISION__", bindingRevision.ToString())
            .Replace("__RESULT__", resultPath);

    // Protocol fault injection only: complete the private startup ACK, then exit on the state command.
    private const string ControlCrashBootstrap = """
        import { readSync, writeSync } from 'node:fs';
        function exact(n) { const b=Buffer.alloc(n); for(let p=0;p<n;){const c=readSync(0,b,p,n-p,null);if(!c)throw Error('eof');p+=c;}return b; }
        function read() { return JSON.parse(exact(exact(4).readUInt32LE()).toString()); }
        function write(v) { const b=Buffer.from(JSON.stringify(v)),h=Buffer.alloc(4);h.writeUInt32LE(b.length);for(const part of [h,b])for(let p=0;p<part.length;)p+=writeSync(1,part,p,part.length-p); }
        const start=read();write({protocolVersion:1,nonce:start.nonce,owner:start.owner,claimId:start.claimId,pid:process.pid});
        const command=read();if(command.name!=='session.state')process.exit(53);process.exit(54);
        """;

    private const string TransportFixture = """
        const fs = require('node:fs');
        const net = require('node:net');
        const crypto = require('node:crypto');
        function exact(n) { const b=Buffer.alloc(n); for(let p=0;p<n;){const c=fs.readSync(0,b,p,n-p,null);if(!c)throw Error('eof');p+=c;}return b; }
        function write(b) { const h=Buffer.alloc(4);h.writeUInt32LE(b.length);for(const part of [h,b])for(let p=0;p<part.length;)p+=fs.writeSync(1,part,p,part.length-p); }
        function send(s,b) { const h=Buffer.alloc(4);h.writeUInt32LE(b.length);return new Promise((resolve,reject)=>s.write(Buffer.concat([h,b]),e=>e?reject(e):resolve())); }
        async function exchange(c) {
          const s=net.connect('\\\\.\\pipe\\'+c.endpoint);const timer=setTimeout(()=>s.destroy(Error('timeout')),2000);
          try {
            await new Promise((resolve,reject)=>{s.once('connect',resolve);s.once('error',reject);});
            const iterator=s[Symbol.asyncIterator]();let b=Buffer.alloc(0);
            async function read(n){while(b.length<n){const v=await iterator.next();if(v.done)throw Error('eof');b=Buffer.concat([b,v.value]);}const out=b.subarray(0,n);b=b.subarray(n);return out;}
            async function frame(){const n=(await read(4)).readUInt32LE();if(!n||n>1048576)throw Error('size');return read(n);}
            const challenge=crypto.randomBytes(32);await send(s,challenge);const proof=await frame();
            const expected=crypto.createHmac('sha256',Buffer.from(c.key,'hex')).update(challenge).digest();
            if(proof.length!==32||!crypto.timingSafeEqual(proof,expected))throw Error('proof');
            const request={protocolVersion:1,name:c.mode==='query'?'root.queryDrain':'root.beginDrain',nonce:challenge.toString('hex'),authorityId:c.authorityId,authorityEpoch:c.authorityEpoch,owner:c.owner,workspaceClaimId:c.workspaceClaimId,operationId:c.operationId};
            if(c.mode==='owner')request.owner={...request.owner,rootId:crypto.randomUUID()};
            if(c.mode==='claim')request.workspaceClaimId=crypto.randomUUID();
            if(c.mode==='epoch')request.authorityEpoch=crypto.randomUUID();
            if(c.mode==='nonce')request.nonce=crypto.randomBytes(32).toString('hex');
            if(c.mode==='extra')request.extra=true;
            if(c.mode==='oversize')request.extra='x'.repeat(65536);
            await send(s,Buffer.from(JSON.stringify(request)));const reply=JSON.parse((await frame()).toString());
            return {accepted:reply.result!==null&&reply.error===null,state:reply.result?.state??null};
          } catch { return {accepted:false}; } finally {clearTimeout(timer);s.destroy();}
        }
        (async()=>{for(;;){let c;try{const n=exact(4).readUInt32LE();c=JSON.parse(exact(n));}catch{return;}write(Buffer.from(JSON.stringify(await exchange(c))));}})().catch(()=>process.exitCode=4);
        """;

    private const string WriterTransportFixture = """
        const fs = require('node:fs');
        const net = require('node:net');
        const crypto = require('node:crypto');
        function exact(n) { const b=Buffer.alloc(n); for(let p=0;p<n;){const c=fs.readSync(0,b,p,n-p,null);if(!c)throw Error('eof');p+=c;}return b; }
        function write(b) { const h=Buffer.alloc(4);h.writeUInt32LE(b.length);for(const part of [h,b])for(let p=0;p<part.length;)p+=fs.writeSync(1,part,p,part.length-p); }
        function send(s,b) { const h=Buffer.alloc(4);h.writeUInt32LE(b.length);return new Promise((resolve,reject)=>s.write(Buffer.concat([h,b]),e=>e?reject(e):resolve())); }
        async function exchange(c) {
          const s=net.connect('\\\\.\\pipe\\'+c.endpoint);const timer=setTimeout(()=>s.destroy(Error('timeout')),2000);
          try {
            await new Promise((resolve,reject)=>{s.once('connect',resolve);s.once('error',reject);});
            const iterator=s[Symbol.asyncIterator]();let b=Buffer.alloc(0);
            async function read(n){while(b.length<n){const v=await iterator.next();if(v.done)throw Error('eof');b=Buffer.concat([b,v.value]);}const out=b.subarray(0,n);b=b.subarray(n);return out;}
            async function frame(){const n=(await read(4)).readUInt32LE();if(!n||n>1048576)throw Error('size');return read(n);}
            const challenge=crypto.randomBytes(32);await send(s,challenge);const proof=await frame();
            const expected=crypto.createHmac('sha256',Buffer.from(c.key,'hex')).update(challenge).digest();
            if(proof.length!==32||!crypto.timingSafeEqual(proof,expected))throw Error('proof');
            const request={protocolVersion:1,name:c.mode==='query'?'root.queryWriter':'root.readyWriter',nonce:challenge.toString('hex'),authorityId:c.authorityId,authorityEpoch:c.authorityEpoch,owner:c.owner,workspaceClaimId:c.workspaceClaimId,operationId:c.operationId};
            if(c.mode==='owner')request.owner={...request.owner,rootId:crypto.randomUUID()};
            if(c.mode==='claim')request.workspaceClaimId=crypto.randomUUID();
            if(c.mode==='epoch')request.authorityEpoch=crypto.randomUUID();
            if(c.mode==='nonce')request.nonce=crypto.randomBytes(32).toString('hex');
            if(c.mode==='extra')request.extra=true;
            if(c.mode==='oversize')request.extra='x'.repeat(65536);
            await send(s,Buffer.from(JSON.stringify(request)));const reply=JSON.parse((await frame()).toString());
            const result={accepted:reply.result!==null&&reply.error===null,state:reply.result?.state??null};
            write(Buffer.from(JSON.stringify(result)));
            return result;
          } catch { write(Buffer.from(JSON.stringify({accepted:false}))); } finally {clearTimeout(timer);s.destroy();}
        }
        (async()=>{for(;;){let c;try{const n=exact(4).readUInt32LE();c=JSON.parse(exact(n));}catch{return;}await exchange(c);}})().catch(()=>process.exitCode=4);
        """;
}
