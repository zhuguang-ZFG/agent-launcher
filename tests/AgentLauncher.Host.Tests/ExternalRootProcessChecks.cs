using System.Collections.Immutable;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;
using AgentLauncher.Core;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Processes;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Host.Transport;
using AgentLauncher.Windows;

namespace AgentLauncher.Host.Tests;

internal static class ExternalRootProcessChecks
{
    private const string ProductVersion = "0.1.0-alpha.1";
    private static readonly TimeSpan PipeTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ChildTimeout = TimeSpan.FromSeconds(15);

    private sealed record HostStart(HostAuthorityDescriptor Authority, ProcessEvidence Server, string RootPath,
        string MarkerPath, string StateDirectory);
    private sealed record HostReady(RootOwnerBinding Owner, ProcessEvidence HostProcess, RootProcessClaim Claim, string? Error);
    private sealed record HostCommand(int Sequence, string Name, string? OperationId = null);
    private sealed record HostResult(int Sequence, string? Error, RootProcessClaim? Claim = null, RootDrainIntent? Drain = null);
    private sealed record PeerAttempt(HostAuthorityDescriptor Authority, ProcessEvidence Server, RootProcessClaim Claim);

    internal static IReadOnlyList<OwnershipCheckResult> Run(string scratch, string schemaDirectory)
    {
        var parent = Path.GetFullPath(scratch);
        var registry = ContractRegistry.Load(schemaDirectory);
        var results = new List<OwnershipCheckResult>();

        Check("F06 separate user Host registers only its authenticated child and original Job", evidence =>
        {
            var run = NewDirectory(parent, "external-register");
            var coordinatorPath = NewDirectory(run, "authority");
            var rootPath = NewDirectory(run, "root");
            using var authority = HostAuthority.Open(coordinatorPath, registry, ProductVersion);
            authority.EnsureRootAdmissionQueryServerForTest();
            var host = StartHost(authority, rootPath, Path.Combine(run, "marker.started"), Path.Combine(run, "host"));
            try
            {
                var ready = ReadReady(host);
                Require(ready.HostProcess.Identity.Pid != NativeIdentity.Current().Identity.Pid,
                    "The RootOwner was not created by a separate user Host process.");
                var recordPath = Path.Combine(coordinatorPath, ".chipdeck-authority.json");
                var admitted = ReadRootOwnerProcesses(recordPath);
                Require(admitted.Single(entry => entry.Owner == ready.Owner).Process == ready.HostProcess,
                    "The original authority did not persist the exact OS-authenticated RootOwner peer.");
                evidence["rootOwnerPeerIsSeparateProcess"] = true;
                evidence["ownerLogonSessionId"] = ready.Owner.OwnerLogonSessionId;

                var before = File.ReadAllBytes(recordPath);
                var wrongSession = ready.Claim with
                {
                    ClaimId = Id(), OperationId = Id(),
                    Process = ready.Claim.Process with { LogonSessionId = OtherDecimal(ready.Claim.Process.LogonSessionId) }
                };
                ExpectRefusal(() => authority.RegisterExternalRootProcess(ready.HostProcess, wrongSession, 0), "OwnerIdentityMismatch");
                var wrongSid = ready.Claim with
                {
                    ClaimId = Id(), OperationId = Id(),
                    Process = ready.Claim.Process with { UserSid = "S-1-5-32-544" }
                };
                ExpectRefusal(() => authority.RegisterExternalRootProcess(ready.HostProcess, wrongSid, 0), "OwnerIdentityMismatch");
                Require(before.SequenceEqual(File.ReadAllBytes(recordPath)),
                    "Mismatched child SID or AuthenticationId changed the authority record.");
                evidence["mismatchedSidAndLogonSessionRejectedWithoutMutation"] = true;
                var wrongRoot = ready.Claim with
                {
                    ClaimId = Id(), OperationId = Id(), Owner = ready.Owner with { RootId = Id() }
                };
                ExpectRefusal(() => authority.RegisterExternalRootProcess(ready.HostProcess, wrongRoot, 0), "OwnerIdentityMismatch");
                 Require(before.SequenceEqual(File.ReadAllBytes(recordPath)),
                    "Mismatched SID/session or foreign root changed the authority record.");
                evidence["mismatchedIdentityAndForeignRootRejectedWithoutMutation"] = true;

                ExpectPeerRegistrationRefusal(authority, ready, Path.Combine(run, "peer"));
                Require(before.SequenceEqual(File.ReadAllBytes(recordPath)),
                    "A different authenticated process changed the admitted root record.");
                evidence["differentPipePeerRejected"] = true;
                evidence["sameSidNonOwnerMalformedJobHandleRejectedBeforeDecoding"] = true;
                evidence["malformedJobHandleRefusalLeftAuthorityRecordUnchanged"] = true;

                var foreignResult = Send(host, "register-foreign-job");
                Require(foreignResult.Error == "OwnerIdentityMismatch",
                    "A foreign empty Job was accepted for the child claim.");
                Require(before.SequenceEqual(File.ReadAllBytes(recordPath)),
                    "A foreign Job rejection changed the authority record.");
                evidence["foreignJobRejected"] = true;

                var registration = Send(host, "register");
                var registered = registration.Claim ?? throw new InvalidOperationException(
                    "Registration returned no claim: " + registration.Error);
                Require(registered.Owner == ready.Owner && registered.ClaimId == ready.Claim.ClaimId &&
                    registered.Process == ready.Claim.Process && registered.RootOwnerProcess == ready.HostProcess &&
                    registered.ExternalStage == "not-started" && registered.State == "registered" &&
                    !File.Exists(host.MarkerPath), "The exact suspended child was not durably registered before execution.");
                var directResume = Send(host, "resume-local");
                Require(directResume.Error == "OperationConflict" && !File.Exists(host.MarkerPath),
                    "The user Host bypassed the original Coordinator resume-intent fence.");
                evidence["directResumeBypassRejected"] = true;
                var recordBeforeReplay = File.ReadAllBytes(recordPath);
                var replay = Send(host, "register").Claim ?? throw new InvalidOperationException("Registration replay returned no claim.");
                Require(replay.ClaimId == registered.ClaimId && replay.Process == registered.Process &&
                    recordBeforeReplay.SequenceEqual(File.ReadAllBytes(recordPath)),
                    "Same-claim registration replay changed the process identity or authority record.");
                authority.ForgetExternalRootProcessCustodyForTest(registered.ClaimId);
                var reacquiredBytes = File.ReadAllBytes(recordPath);
                var reacquired = Send(host, "register").Claim ?? throw new InvalidOperationException("The live RootOwner could not reacquire original Job custody.");
                Require(reacquired.ClaimId == registered.ClaimId && reacquired.Process == registered.Process &&
                    reacquiredBytes.SequenceEqual(File.ReadAllBytes(recordPath)),
                    "Live-Host handle reacquisition changed the durable claim or authority record.");
                evidence["exactLiveHostCustodyReacquired"] = true;
                evidence["originalJobRegisteredAndReplayStable"] = true;
                evidence["registeredClaim"] = registered;

                using var record = JsonDocument.Parse(File.ReadAllBytes(recordPath));
                Require(record.RootElement.GetProperty("schemaVersion").GetInt32() == 17,
                    "The external process claim did not use the versioned original authority record.");
                var claimJson = record.RootElement.GetProperty("processClaims").EnumerateArray()
                    .Single(item => item.GetProperty("claimId").GetString() == registered.ClaimId);
                Require(!claimJson.TryGetProperty("jobHandle", out _) && !claimJson.TryGetProperty("threadHandle", out _),
                    "A process-local handle value was persisted as recovery state.");
                evidence["rawHandlesPersisted"] = false;
            }
            finally { FinishHost(host); }
        });

        Check("F06 failed external registration publication releases new custody without settling the claim", evidence =>
        {
            var run = NewDirectory(parent, "external-register-publication-failure");
            var coordinatorPath = NewDirectory(run, "authority");
            using var authority = HostAuthority.Open(coordinatorPath, registry, ProductVersion);
            authority.EnsureRootAdmissionQueryServerForTest();
            var host = StartHost(authority, NewDirectory(run, "root"), Path.Combine(run, "marker.started"), Path.Combine(run, "host"));
            try
            {
                var ready = ReadReady(host);
                var recordPath = Path.Combine(coordinatorPath, ".chipdeck-authority.json");
                var before = File.ReadAllBytes(recordPath);
                using (File.Open(recordPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    var failed = Send(host, "register");
                    Require(failed.Error == "OwnerRecoveryRequired", "A failed external claim publication did not fail closed.");
                }
                var after = File.ReadAllBytes(recordPath);
                Require(before.SequenceEqual(after), "Failed external claim publication changed the durable authority record.");
                Require(!File.Exists(host.MarkerPath), "The child resumed despite the failed external claim publication.");
                var custodyWasRetained = authority.ForgetExternalRootProcessCustodyForTest(ready.Claim.ClaimId);
                Require(!custodyWasRetained, "Failed external claim publication retained duplicate child/Job custody.");
                using var record = JsonDocument.Parse(after);
                Require(!record.RootElement.GetProperty("processClaims").EnumerateArray()
                    .Any(claim => claim.GetProperty("claimId").GetString() == ready.Claim.ClaimId),
                    "A failed external claim publication settled the process claim.");
                evidence["authorityRecordUnchanged"] = true;
                evidence["childRemainedSuspended"] = true;
                evidence["custodyReleased"] = true;
            }
            finally { FinishHost(host); }
        });

        Check("F06 drain-first fences user-Host resume and stops only the frozen Job claim", evidence =>
        {
            var run = NewDirectory(parent, "external-drain-first");
            using var authority = OpenWithRootPipe(run, registry, out _);
            var host = StartHost(authority, NewDirectory(run, "root"), Path.Combine(run, "marker.started"), Path.Combine(run, "host"));
            try
            {
                var ready = ReadReady(host);
                var registered = Send(host, "register").Claim ?? throw new InvalidOperationException("Registration returned no claim.");
                var drainId = Id();
                var intent = Send(host, "begin-drain", drainId).Drain ?? throw new InvalidOperationException("Drain did not return its durable intent.");
                var query = Send(host, "query-drain", drainId).Drain ?? throw new InvalidOperationException("Drain query returned no intent.");
                Require(AuthorityJson.Bytes(intent).SequenceEqual(AuthorityJson.Bytes(query)) &&
                    intent.ProcessClaimIds.SequenceEqual([registered.ClaimId]) && intent.WorkspaceClaimId == registered.ClaimId,
                    "Drain did not freeze the exact original process claim.");
                var resume = Send(host, "resume");
                Require(resume.Error == "ResourceBusy" && !File.Exists(host.MarkerPath),
                    "Drain-first allowed the suspended child to execute.");
                var stopped = Send(host, "stop").Claim ?? throw new InvalidOperationException("Stop returned no claim.");
                Require(stopped.State == "stopped" && stopped.ExternalStage == "stopped" && !File.Exists(host.MarkerPath),
                    "The frozen Job was not verified empty before settlement or the marker ran.");
                Require(ready.Owner == registered.Owner, "The drain settled another root owner.");
                evidence["drainFirstResume"] = resume.Error;
                evidence["frozenClaim"] = intent.ProcessClaimIds;
                evidence["stoppedClaim"] = stopped.ClaimId;
                evidence["markerCreated"] = false;
            }
            finally { FinishHost(host); }
        });

        Check("F06 exact RootOwner stop resolves pending local resume intent without running the child", evidence =>
        {
            var run = NewDirectory(parent, "external-stop-pending-resume");
            using var authority = OpenWithRootPipe(run, registry, out _);
            var host = StartHost(authority, NewDirectory(run, "root"), Path.Combine(run, "marker.started"), Path.Combine(run, "host"));
            try
            {
                _ = ReadReady(host);
                var registered = Send(host, "register").Claim ?? throw new InvalidOperationException("Registration returned no claim.");
                var pending = Send(host, "begin-resume").Claim ?? throw new InvalidOperationException("Resume intent returned no claim.");
                Require(pending.ExternalStage == "resume-intent" && !File.Exists(host.MarkerPath),
                    "The process was not suspended at the durable resume boundary.");
                var stopped = Send(host, "stop").Claim ?? throw new InvalidOperationException("Stop did not reconcile the pending intent.");
                var queried = Send(host, "query").Claim ?? throw new InvalidOperationException("Stopped claim query returned no result.");
                Require(stopped.State == "stopped" && stopped.ExternalStage == "stopped" &&
                    queried.State == "stopped" && queried.ClaimId == registered.ClaimId && !File.Exists(host.MarkerPath),
                    "Stop settled the wrong claim or allowed the marker child to run.");
                evidence["pendingResumeStoppedWithoutExecution"] = true;
                evidence["sameClaimQueriedStopped"] = true;
            }
            finally { FinishHost(host); }
        });

        Check("F06 resume-intent fences drain, local resume is one-shot, and another root remains alive", evidence =>
        {
            var run = NewDirectory(parent, "external-resume-first");
            using var authority = OpenWithRootPipe(run, registry, out _);
            var target = StartHost(authority, NewDirectory(run, "target-root"), Path.Combine(run, "target.started"), Path.Combine(run, "target-host"));
            var other = StartHost(authority, NewDirectory(run, "other-root"), Path.Combine(run, "other.started"), Path.Combine(run, "other-host"));
            try
            {
                var targetReady = ReadReady(target);
                var otherReady = ReadReady(other);
                var targetClaim = Send(target, "register").Claim ?? throw new InvalidOperationException("Target registration returned no claim.");
                var otherClaim = Send(other, "register").Claim ?? throw new InvalidOperationException("Other-root registration returned no claim.");
                Require(targetReady.Owner.RootId != otherReady.Owner.RootId && targetClaim.Owner != otherClaim.Owner,
                    "The unrelated Host fixtures did not own distinct roots.");

                var pending = Send(target, "begin-resume").Claim ?? throw new InvalidOperationException("Resume intent returned no claim.");
                Require(pending.ExternalStage == "resume-intent", "The resume-attempt intent was not durably recorded first.");
                var drainId = Id();
                var blockedDrain = Send(target, "begin-drain", drainId);
                Require(blockedDrain.Error == "ResourceBusy", "Drain committed while the local resume outcome was unresolved.");
                var resumed = Send(target, "resume").Claim ?? throw new InvalidOperationException("The locally resumed claim was not recorded.");
                Require(resumed.ExternalStage == "resume-reported", "The Host did not report its successful local ResumeThread call.");
                WaitForFile(target.MarkerPath, TimeSpan.FromSeconds(3));
                var markerPid = File.ReadAllText(target.MarkerPath);
                var replay = Send(target, "resume").Claim ?? throw new InvalidOperationException("Resume replay returned no claim.");
                Require(replay.ExternalStage == "resume-reported" && File.ReadAllText(target.MarkerPath) == markerPid,
                    "Same-operation resume replay caused a second local resume or child.");

                var intent = Send(target, "begin-drain", drainId).Drain ?? throw new InvalidOperationException("Drain did not commit after resume resolution.");
                Require(intent.ProcessClaimIds.Contains(targetClaim.ClaimId, StringComparer.Ordinal),
                    "Resume-first drain omitted its exact registered process claim.");
                var stopped = Send(target, "stop").Claim ?? throw new InvalidOperationException("Target Job stop returned no claim.");
                Require(stopped.State == "stopped", "Target claim did not settle after its exact Job became empty.");
                NativeIdentity.Verify(otherClaim.Process);
                Require(File.Exists(other.MarkerPath) || Send(other, "resume").Claim is { ExternalStage: "resume-reported" },
                    "Draining one root stopped another root's registered child.");
                Require(!Process.GetProcessById(otherClaim.Process.Identity.Pid).HasExited,
                    "The other root's child exited during target drain.");
                _ = Send(other, "stop");
                evidence["resumeIntentBeforeDrain"] = pending.ExternalStage;
                evidence["drainWhilePending"] = blockedDrain.Error;
                evidence["resumeReplayStage"] = replay.ExternalStage;
                evidence["frozenTargetClaim"] = intent.ProcessClaimIds;
                evidence["otherRootAliveAfterDrain"] = true;
            }
            finally
            {
                FinishHost(target);
                FinishHost(other);
            }
        });

        return results;

        void Check(string name, Action<Dictionary<string, object?>> action)
        {
            var evidence = new Dictionary<string, object?>();
            try { action(evidence); results.Add(new(name, true, null, evidence)); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { results.Add(new(name, false, error.ToString(), evidence)); }
        }
    }

    internal static int RunHostChild(string startPath)
    {
        HostStart? start = null;
        RootOwner? owner = null;
        RootProcess? process = null;
        try
        {
            start = JsonSerializer.Deserialize<HostStart>(File.ReadAllBytes(startPath), AuthorityJson.Options)
                ?? throw new InvalidOperationException("Host start request is invalid.");
            var registry = ContractRegistry.LoadEmbedded();
            var client = new CoordinatorClient(start.Authority, start.Server, registry, "0.1.0-alpha.1", PipeTimeout);
            var claimedOwner = client.ClaimRootAsync(start.RootPath).GetAwaiter().GetResult();
            owner = claimedOwner;
            var hostEvidence = NativeIdentity.Current();
            var executable = Environment.ProcessPath ?? throw new InvalidOperationException("The test runtime path is unavailable.");
            using var image = File.OpenRead(executable);
            var digest = Convert.ToHexStringLower(SHA256.HashData(image));
            var command = new CommandSpec(executable,
                [typeof(ExternalRootProcessChecks).Assembly.Location, "--external-root-process-marker-child", start.MarkerPath], "exe");
            process = RootProcess.PrepareExternal(claimedOwner.Binding, hostEvidence, start.Server, Id(), command,
                Path.GetDirectoryName(start.MarkerPath)!, [], digest, null, ImmutableArray<string>.Empty, workspaceWriter: true);
            WriteJson(ReadyPath(startPath), new HostReady(claimedOwner.Binding, hostEvidence, process.Claim, null));
            var clientState = new CoordinatorClient(start.Authority, start.Server, registry, "0.1.0-alpha.1", PipeTimeout);
            for (var sequence = 1; sequence <= 32; sequence++)
            {
                var requestPath = RequestPath(startPath, sequence);
                var watch = Stopwatch.StartNew();
                while (!File.Exists(requestPath))
                {
                    if (watch.Elapsed > ChildTimeout) throw new TimeoutException("The parent did not send the next host control command.");
                    Thread.Sleep(10);
                }
                var request = JsonSerializer.Deserialize<HostCommand>(File.ReadAllBytes(requestPath), AuthorityJson.Options)
                    ?? throw new InvalidOperationException("Host control command is invalid.");
                File.Delete(requestPath);
                if (request.Sequence != sequence) throw new InvalidOperationException("Host control sequence changed.");
                HostResult result;
                try
                {
                    result = request.Name switch
                    {
                        "register" => new(sequence, null, clientState.RegisterRootProcessAsync(process).GetAwaiter().GetResult()),
                        "resume-local" => ResumeLocal(sequence, process),
                        "register-foreign-job" => RegisterForeignJob(sequence, start, process),
                        "begin-resume" => new(sequence, null, AuthorityPipeClient.BeginExternalProcessResumeAsync(
                            start.Authority, start.Server, claimedOwner.Binding, process.Claim.ClaimId, process.Claim.OperationId,
                            PipeTimeout).GetAwaiter().GetResult()),
                        "resume" => new(sequence, null, clientState.ResumeRootProcessAsync(process).GetAwaiter().GetResult()),
                        "query" => new(sequence, null, clientState.QueryRootProcessAsync(process.Claim).GetAwaiter().GetResult()),
                        "begin-drain" => new(sequence, null, null, clientState.BeginRootDrainAsync(claimedOwner, process.Claim,
                            request.OperationId ?? throw new InvalidOperationException("Drain operation id is absent.")).GetAwaiter().GetResult()),
                        "query-drain" => new(sequence, null, null, clientState.QueryRootDrainAsync(claimedOwner.Binding, process.Claim,
                            request.OperationId ?? throw new InvalidOperationException("Drain operation id is absent.")).GetAwaiter().GetResult()),
                        "stop" => Stop(sequence, clientState, process),
                        "exit" => new(sequence, null),
                        _ => throw new InvalidOperationException("Unknown host control command.")
                    };
                }
                catch (ContractError error) { result = new(sequence, error.Code); }
                WriteJson(ResultPath(startPath, sequence), result);
                if (request.Name == "exit") return 0;
            }
            return 2;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            File.WriteAllText(ErrorPath(startPath), error is ContractError contract ? contract.Code : error.GetType().Name);
            return 1;
        }
        finally
        {
            try
            {
                if (process is not null)
                {
                    try { process.Stop(Stopwatch.GetTimestamp(), TimeSpan.FromSeconds(2)); }
                    finally { process.Dispose(); }
                }
            }
            finally { owner?.Dispose(); }
        }
    }

    internal static int RunPeerChild(string statePath)
    {
        try
        {
            var attempt = JsonSerializer.Deserialize<PeerAttempt>(File.ReadAllBytes(statePath), AuthorityJson.Options)
                ?? throw new InvalidOperationException("Peer attempt is invalid.");
            var current = NativeIdentity.Current();
            var claim = attempt.Claim with
            {
                ClaimId = Id(), OperationId = Id(), Process = current, RootOwnerProcess = current,
                ExternalStage = "not-started", ExecutionResourceClaimIds = ImmutableArray<string>.Empty,
                WorkspaceWriter = false
            };
            Require(current.UserSid == attempt.Claim.Owner.UserSid && current != attempt.Claim.RootOwnerProcess,
                "The competing peer must share the admitted SID without being its frozen RootOwner process.");
            ExpectMalformedPeerRegistrationRefusalAsync(attempt, claim).GetAwaiter().GetResult();
            try
            {
                _ = AuthorityPipeClient.RegisterRootProcessAsync(attempt.Authority, attempt.Server, claim, 0,
                    PipeTimeout).GetAwaiter().GetResult();
                return 2;
            }
            catch (ContractError error) when (error.Code == "OwnerIdentityMismatch") { return 0; }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Console.Error.WriteLine(error is ContractError contract ? contract.Code : error.GetType().Name);
            return 1;
        }
    }

    private static async Task ExpectMalformedPeerRegistrationRefusalAsync(PeerAttempt attempt, RootProcessClaim claim)
    {
        using var deadline = new CancellationTokenSource(PipeTimeout);
        using var pipe = new NamedPipeClientStream(".", AuthorityPipeServer.QueryEndpoint(attempt.Authority.Endpoint),
            PipeDirection.InOut, PipeOptions.Asynchronous);
        NativeIdentity.Verify(attempt.Server);
        await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false);
        Require(NativeIdentity.PipePeer(pipe, serverSide: false) == attempt.Server,
            "The malformed registration connected to another authority process.");
        var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var request = AuthorityJson.Bytes(new
        {
            ProtocolVersion = 1, Name = "root.process.register", Nonce = nonce,
            attempt.Authority.AuthorityId, attempt.Authority.AuthorityEpoch, Claim = claim,
            JobHandle = "not-a-job-handle"
        });
        await AuthorityPipeFrame.WriteAsync(pipe, request, deadline.Token).ConfigureAwait(false);
        var bytes = await AuthorityPipeFrame.ReadAsync(pipe, deadline.Token).ConfigureAwait(false);
        Require(NativeIdentity.PipePeer(pipe, serverSide: false) == attempt.Server,
            "The malformed registration response came from another authority process.");
        NativeIdentity.Verify(attempt.Server);
        var response = AuthorityJson.Read<RootProcessResponse>(bytes);
        Require(response.ProtocolVersion == 1 && response.Nonce == nonce && response.ClaimId == claim.ClaimId &&
            response.OperationId == claim.OperationId,
            "The malformed registration refusal did not preserve its authenticated request identity.");
        Require(response.Error == "OwnerIdentityMismatch" && response.Claim is null && response.Drain is null,
            "A same-SID non-owner reached capability decoding instead of receiving OwnerIdentityMismatch.");
    }

    internal static int RunMarkerChild(string markerPath)
    {
        File.WriteAllText(markerPath, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        while (true) Thread.Sleep(250);
    }

    private static HostAuthority OpenWithRootPipe(string run, ContractRegistry registry, out CoordinatorClient coordinator)
    {
        var authority = HostAuthority.Open(NewDirectory(run, "authority"), registry, ProductVersion);
        authority.EnsureRootAdmissionQueryServerForTest();
        coordinator = new CoordinatorClient(authority.Descriptor, authority.Process, registry, ProductVersion, PipeTimeout);
        return authority;
    }

    private sealed record RunningHost(Process Process, string StatePath, string MarkerPath, string Directory);

    private static RunningHost StartHost(HostAuthority authority, string root, string markerPath, string directory)
    {
        Directory.CreateDirectory(directory);
        var statePath = Path.Combine(directory, "start.json");
        WriteJson(statePath, new HostStart(authority.Descriptor, authority.Process, root, markerPath, directory));
        var start = NewTestProcessStartInfo("--external-root-process-host-child", statePath);
        var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the isolated user Host process.");
        return new(process, statePath, markerPath, directory);
    }

    private static HostReady ReadReady(RunningHost host)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            if (File.Exists(ErrorPath(host.StatePath)))
                throw new InvalidOperationException("User Host setup failed: " + File.ReadAllText(ErrorPath(host.StatePath)));
            if (File.Exists(ReadyPath(host.StatePath)))
                return JsonSerializer.Deserialize<HostReady>(File.ReadAllBytes(ReadyPath(host.StatePath)), AuthorityJson.Options)
                    ?? throw new InvalidOperationException("The user Host emitted no registration fixture.");
            if (host.Process.HasExited || watch.Elapsed > ChildTimeout)
                throw new TimeoutException("The isolated user Host did not publish its authenticated root claim.");
            Thread.Sleep(10);
        }
    }

    private static HostResult Send(RunningHost host, string name, string? operationId = null)
    {
        var sequence = Directory.GetFiles(host.Directory, "request-*.json").Length +
            Directory.GetFiles(host.Directory, "result-*.json").Length + 1;
        var request = new HostCommand(sequence, name, operationId);
        WriteJson(RequestPath(host.StatePath, sequence), request);
        WaitForFile(ResultPath(host.StatePath, sequence), ChildTimeout);
        return JsonSerializer.Deserialize<HostResult>(File.ReadAllBytes(ResultPath(host.StatePath, sequence)), AuthorityJson.Options)
            ?? throw new InvalidOperationException("The user Host emitted no control result.");
    }

    private static HostResult RegisterForeignJob(int sequence, HostStart start, RootProcess process)
    {
        using var foreign = HostedProcess.CreateCustodyJob(@"Local\ChipDeck-test-foreign-" + Guid.NewGuid().ToString("N"));
        try
        {
            var claim = AuthorityPipeClient.RegisterRootProcessAsync(start.Authority, start.Server, process.Claim,
                foreign.Handle.DangerousGetHandle().ToInt64(), PipeTimeout).GetAwaiter().GetResult();
            return new(sequence, null, claim);
        }
        catch (ContractError error) { return new(sequence, error.Code); }
    }

    private static HostResult Stop(int sequence, CoordinatorClient coordinator, RootProcess process)
    {
        var claim = coordinator.StopRootProcessAsync(process).GetAwaiter().GetResult();
        process.Stop(Stopwatch.GetTimestamp(), TimeSpan.FromSeconds(2));
        return new(sequence, null, claim);
    }

    private static HostResult ResumeLocal(int sequence, RootProcess process)
    {
        try { process.Resume(); return new(sequence, null); }
        catch (ContractError error) { return new(sequence, error.Code); }
    }

    private static void ExpectPeerRegistrationRefusal(HostAuthority authority, HostReady ready, string directory)
    {
        Directory.CreateDirectory(directory);
        var statePath = Path.Combine(directory, "peer.json");
        WriteJson(statePath, new PeerAttempt(authority.Descriptor, authority.Process, ready.Claim));
        using var process = Process.Start(NewTestProcessStartInfo("--external-root-process-peer-child", statePath))
            ?? throw new InvalidOperationException("Could not start the second pipe peer.");
        if (!process.WaitForExit((int)ChildTimeout.TotalMilliseconds))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("The competing peer did not finish.");
        }
        Require(process.ExitCode == 0, "A different OS-authenticated process was not rejected as the RootOwner peer.");
    }

    private static ProcessStartInfo NewTestProcessStartInfo(params string[] args)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("The test runtime path is unavailable.");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetTempPath()
        };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(ExternalRootProcessChecks).Assembly.Location);
        foreach (var argument in args) start.ArgumentList.Add(argument);
        return start;
    }

    private static RootProcessClaim[] ReadProcessClaims(string recordPath)
    {
        using var record = JsonDocument.Parse(File.ReadAllBytes(recordPath));
        return record.RootElement.GetProperty("processClaims").Deserialize<RootProcessClaim[]>(AuthorityJson.Options) ?? [];
    }

    private static RootOwnerProcessBinding[] ReadRootOwnerProcesses(string recordPath)
    {
        using var record = JsonDocument.Parse(File.ReadAllBytes(recordPath));
        return record.RootElement.GetProperty("rootOwnerProcesses").Deserialize<RootOwnerProcessBinding[]>(AuthorityJson.Options) ?? [];
    }


    private static void FinishHost(RunningHost host)
    {
        if (host.Process.HasExited) return;
        try
        {
            _ = Send(host, "exit");
            if (!host.Process.WaitForExit((int)ChildTimeout.TotalMilliseconds))
                throw new TimeoutException("The isolated user Host did not exit after its final control command.");
        }
        catch
        {
            if (!host.Process.HasExited) host.Process.Kill(entireProcessTree: true);
            throw;
        }
    }

    private static string ReadyPath(string statePath) => Path.ChangeExtension(statePath, ".ready.json");
    private static string RequestPath(string statePath, int sequence) => Path.Combine(Path.GetDirectoryName(statePath)!, $"request-{sequence:D3}.json");
    private static string ResultPath(string statePath, int sequence) => Path.Combine(Path.GetDirectoryName(statePath)!, $"result-{sequence:D3}.json");
    private static string ErrorPath(string statePath) => Path.ChangeExtension(statePath, ".error.txt");

    private static void WriteJson<T>(string path, T value) =>
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(value, AuthorityJson.Options));

    private static void WaitForFile(string path, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (!File.Exists(path))
        {
            if (watch.Elapsed > timeout) throw new TimeoutException("Timed out waiting for isolated fixture file: " + Path.GetFileName(path));
            Thread.Sleep(10);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void ExpectRefusal(Action action, string expectedCode)
    {
        try { action(); }
        catch (ContractError error) when (error.Code == expectedCode) { return; }
        throw new InvalidOperationException("Expected isolated process claim refusal: " + expectedCode);
    }

    private static string OtherDecimal(string value) => value == "0" ? "1" : "0";
    private static string Id() => Guid.NewGuid().ToString("D");
    private static string NewDirectory(string parent, string prefix) =>
        Directory.CreateDirectory(Path.Combine(parent, prefix + "-" + Guid.NewGuid().ToString("N"))).FullName;
}
