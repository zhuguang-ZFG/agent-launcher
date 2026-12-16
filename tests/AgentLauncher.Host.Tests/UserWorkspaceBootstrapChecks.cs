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

internal static class UserWorkspaceBootstrapChecks
{
    private const string ProductVersion = "0.1.0-alpha.1";
    private const string AuthorityFile = ".chipdeck-authority.json";
    private static readonly TimeSpan PipeTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ChildTimeout = TimeSpan.FromSeconds(20);
    private static readonly JsonSerializerOptions Json = AuthorityJson.Options;

    private sealed record HostStart(HostAuthorityDescriptor Authority, ProcessEvidence Server, string RootPath,
        string NodePath, string NodeDigest, string WorkspaceRuntime, string ManifestDigest, string StateDirectory);
    private sealed record HostReady(RootOwnerBinding Owner, ProcessEvidence HostProcess, string RootPath, string? Error);
    private sealed record HostCommand(int Sequence, string Name, string? OperationId = null, string? ManifestDigest = null);
    private sealed record HostResult(int Sequence, string? Error, RootProcessClaim? Claim = null,
        bool? LedgerExists = null, string? LedgerDigest = null, bool? ProcessExited = null, int? ProcessExitCode = null,
        bool? StopObserved = null, string? StopState = null, string? DrainError = null, string? QueryDrainState = null,
        string? QueryDrainError = null, int? DrainProcessClaimCount = null, string? DrainProcessClaimId = null,
        bool? QueryDrainMatches = null, string? PriorLedgerDigest = null);
    private sealed record PeerAttempt(HostAuthorityDescriptor Authority, ProcessEvidence Server, RootProcessClaim Claim);

    internal static IReadOnlyList<OwnershipCheckResult> Run(string scratch, string schemaDirectory, string nodePath,
        string workspaceRuntime, string manifestDigest)
    {
        var parent = Path.GetFullPath(scratch);
        var registry = ContractRegistry.Load(schemaDirectory);
        var nodeDigest = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(nodePath)));
        var results = new List<OwnershipCheckResult>();

        Check("F06 authenticated user-Host workspace bootstrap binds, refuses bad input, and drains only the owned writer", evidence =>
        {
            CheckNestedControlsAsync().GetAwaiter().GetResult();
            evidence["executorCallbackDuringPrompt"] = true;
            evidence["promptDelayMs"] = 4300;
            var run = NewDirectory(parent, "user-workspace-bootstrap");
            var coordinatorPath = NewDirectory(run, "authority");
            var rootPath = NewDirectory(run, "root");
            using var authority = HostAuthority.Open(coordinatorPath, registry, ProductVersion);
            authority.EnsureRootAdmissionQueryServerForTest();
            var descriptor = authority.Descriptor;
            var server = authority.Process;
            using var jobs = new FixtureJobs();

            var host = StartHost(new HostStart(descriptor, server, rootPath, nodePath, nodeDigest, workspaceRuntime,
                manifestDigest, NewDirectory(run, "host")));
            var hostExitAttempted = false;
            try
            {
                var ready = ReadReady(host);
                Require(ready.Error is null, "User Host setup failed: " + ready.Error);
                Require(ready.HostProcess.Identity.Pid != NativeIdentity.Current().Identity.Pid,
                    "The RootOwner host did not run in a separate OS process.");
                Require(ready.Owner.UserSid == NativeIdentity.Current().UserSid,
                    "The authenticated host claimed the root under a different SID than the test harness.");
                evidence["coordinatorPid"] = NativeIdentity.Current().Identity.Pid;
                evidence["rootOwnerHostPid"] = ready.HostProcess.Identity.Pid;
                evidence["rootOwnerDifferentFromCoordinator"] = true;

                var recordPath = Path.Combine(coordinatorPath, AuthorityFile);
                var beforeMissing = File.ReadAllBytes(recordPath);
                HashSet<string> priorClaimIds;
                using (var record = JsonDocument.Parse(beforeMissing))
                    priorClaimIds = ReadProcessClaims(record).Select(claim => claim.ClaimId)
                        .ToHashSet(StringComparer.Ordinal);
                var missingLedger = Send(host, "open-create-false");
                Require(missingLedger.Error == "HostAuthorityUnavailable",
                    "create=false over a missing ledger did not refuse with HostAuthorityUnavailable.");
                Require(missingLedger.LedgerExists == false, "A create=false refusal created workspace.sqlite.");
                var afterMissing = File.ReadAllBytes(recordPath);
                using (var record = JsonDocument.Parse(afterMissing))
                {
                    var failedClaims = ReadProcessClaims(record)
                        .Where(claim => !priorClaimIds.Contains(claim.ClaimId)).ToArray();
                    Require(failedClaims.Length == 1,
                        "A create=false refusal did not leave exactly one durably recorded failed-start claim.");
                    var failedClaim = failedClaims[0];
                    Require(failedClaim.Owner == ready.Owner && failedClaim.RootOwnerProcess == ready.HostProcess &&
                        failedClaim.WorkspaceWriter && failedClaim.State == "stopped" && failedClaim.ExternalStage == "stopped",
                        "The missing-ledger writer was not stopped under the exact authenticated RootOwner custody.");
                    Require(IsProcessExited(failedClaim.Process.Identity.Pid),
                        "The missing-ledger writer process remained live after startup refusal.");
                }
                Require(!afterMissing.AsSpan().SequenceEqual(beforeMissing),
                    "The authority record did not durably record cleanup of the failed missing-ledger writer.");
                evidence["missingLedgerCreateFalseRefused"] = missingLedger.Error;
                evidence["missingLedgerClaimStopped"] = true;
                evidence["missingLedgerClaimProcessExited"] = true;

                var beforeBadDigest = File.ReadAllBytes(recordPath);
                var badDigest = Send(host, "open-create-true", manifestDigest: new string('0', 64));
                Require(badDigest.Error == "OwnerIdentityMismatch",
                    "A wrong manifest digest did not refuse with OwnerIdentityMismatch.");
                Require(badDigest.LedgerExists == false, "A wrong manifest digest started a workspace writer and created a ledger.");
                Require(badDigest.Claim is null, "A wrong manifest digest produced a process claim.");
                Require(File.ReadAllBytes(recordPath).AsSpan().SequenceEqual(beforeBadDigest),
                    "A wrong manifest digest before creation changed the authority record.");
                evidence["wrongManifestDigestRefused"] = badDigest.Error;
                evidence["wrongManifestDigestNoLedger"] = true;
                evidence["wrongManifestDigestAuthorityRecordUnchanged"] = true;

                var opened = Send(host, "open-create-true-keep");
                var claim = opened.Claim ?? throw new InvalidOperationException("Successful bootstrap returned no claim: " + opened.Error);
                Require(opened.Error is null, "Successful bootstrap returned an error: " + opened.Error);
                Require(claim.Owner == ready.Owner, "The workspace writer was not bound to the authenticated host root owner.");
                Require(claim.WorkspaceWriter, "The workspace bootstrap claim was not marked as the workspace writer.");
                Require(claim.State == "registered" && claim.ExternalStage == "resume-reported",
                    "The authenticated workspace writer was not durably registered after its private ACK.");
                Require(opened.ProcessExited == false, "The workspace writer exited before startup confirmation returned.");
                Require(claim.RootOwnerProcess == ready.HostProcess,
                    "The registered workspace claim did not record the separate host process as RootOwnerProcess.");
                Require(claim.Process.Identity.Pid != server.Identity.Pid && claim.Process.Identity.Pid != ready.HostProcess.Identity.Pid,
                    "The workspace writer did not run as a distinct OS process.");
                Require(opened.LedgerExists == true, "Successful bootstrap did not create workspace.sqlite.");
                using (var record = JsonDocument.Parse(File.ReadAllBytes(recordPath)))
                {
                    var recorded = ReadProcessClaims(record).Single(entry => entry.ClaimId == claim.ClaimId);
                    Require(recorded.Owner == ready.Owner && recorded.RootOwnerProcess == ready.HostProcess &&
                        recorded.State == "registered" && recorded.WorkspaceWriter && recorded.ExternalStage == "resume-reported",
                        "The durable authority record did not retain the authenticated workspace writer claim.");
                }
                evidence["workspaceWriterPid"] = claim.Process.Identity.Pid;
                evidence["workspaceClaimId"] = claim.ClaimId;
                evidence["workspaceWriterResumeReported"] = true;
                evidence["workspaceLedgerCreated"] = true;

                var beforePeer = File.ReadAllBytes(recordPath);
                var peerState = Path.Combine(NewDirectory(run, "peer"), "peer.json");
                WriteJsonAtomic(peerState, new PeerAttempt(descriptor, server, claim));
                int peerExitCode;
                using (var peer = Process.Start(NewTestProcessStartInfo("--user-workspace-peer-child", peerState))
                    ?? throw new InvalidOperationException("Could not start the foreign workspace peer child."))
                {
                    if (!peer.WaitForExit((int)ChildTimeout.TotalMilliseconds))
                    {
                        try { peer.Kill(entireProcessTree: true); } catch { }
                        throw new TimeoutException("The foreign workspace peer child did not exit.");
                    }
                    peerExitCode = peer.ExitCode;
                }
                Require(File.ReadAllBytes(recordPath).AsSpan().SequenceEqual(beforePeer),
                    "The rejected foreign same-SID confirmation changed the authority record bytes.");
                Require(peerExitCode == 0,
                    "A different same-SID process was not rejected as OwnerIdentityMismatch for workspace startup confirmation.");
                evidence["foreignSameSidPeerConfirmationRejected"] = true;
                evidence["foreignPeerAuthorityRecordByteIdentical"] = true;

                var reopened = Send(host, "open-create-false-keep");
                var reopenedClaim = reopened.Claim ?? throw new InvalidOperationException("Reopen returned no claim: " + reopened.Error);
                Require(reopened.Error is null, "Reopen create=false failed: " + reopened.Error);
                Require(reopened.LedgerExists == true && reopened.ProcessExited == false,
                    "Reopen create=false did not preserve the ledger and a live writer.");
                Require(reopened.PriorLedgerDigest is not null,
                    "Replacing the first writer did not capture its stopped ledger digest before reopening.");
                Require(reopenedClaim.ClaimId != claim.ClaimId, "Reopen reused the previous process claim id.");
                Require(reopenedClaim.Owner == ready.Owner && reopenedClaim.WorkspaceWriter &&
                    reopenedClaim.State == "registered" && reopenedClaim.ExternalStage == "resume-reported",
                    "Reopen lost the authenticated owner/workspace-writer binding.");
                using (var record = JsonDocument.Parse(File.ReadAllBytes(recordPath)))
                {
                    var priorWriter = ReadProcessClaims(record).Single(entry => entry.ClaimId == claim.ClaimId);
                    Require(priorWriter.State == "stopped" && priorWriter.ExternalStage == "stopped" &&
                        priorWriter.RootOwnerProcess == ready.HostProcess,
                        "Replacing the first workspace writer did not durably stop its exact RootOwner-owned claim.");
                    Require(IsProcessExited(priorWriter.Process.Identity.Pid),
                        "The first workspace writer remained live after replacement.");
                }
                evidence["reopenClaimId"] = reopenedClaim.ClaimId;
                evidence["reopenReusedLedger"] = true;
                evidence["replacedWriterStopped"] = true;

                var disposed = Send(host, "dispose-current");
                Require(disposed.Error is null, "Dispose failed: " + disposed.Error);
                Require(disposed.Claim?.ClaimId == reopenedClaim.ClaimId &&
                    disposed.ProcessExited == true && disposed.StopObserved == true,
                    "Dispose did not produce the exact durably stopped claim and exited process.");
                Require(disposed.LedgerExists == true && disposed.LedgerDigest is not null &&
                    disposed.LedgerDigest == reopened.PriorLedgerDigest,
                    "Reopen create=false changed the stopped ledger bytes.");
                using (var record = JsonDocument.Parse(File.ReadAllBytes(recordPath)))
                {
                    var recorded = ReadProcessClaims(record).Single(entry => entry.ClaimId == reopenedClaim.ClaimId);
                    Require(recorded.Owner == ready.Owner && recorded.RootOwnerProcess == ready.HostProcess &&
                        recorded.State == "stopped" && recorded.ExternalStage == "stopped",
                        "Disposed workspace writer was not durably stopped under its exact RootOwner custody.");
                }
                evidence["disposeStoppedWriter"] = true;

                var beforeDrain = File.ReadAllBytes(recordPath);
                var drainRace = Send(host, "open-create-false-drain-callback");
                Require(drainRace.Error == "ResourceBusy",
                    "Drain during afterAcknowledged callback did not produce ResourceBusy startup refusal.");
                Require(drainRace.ProcessExited == true && drainRace.StopObserved == true,
                    "Drain-race refusal did not leave the writer stopped with no live child.");
                Require(drainRace.DrainError is null, "The drain callback itself failed.");
                Require(drainRace.QueryDrainError is null && drainRace.QueryDrainMatches == true &&
                    drainRace.QueryDrainState == "draining" && drainRace.DrainProcessClaimCount == 1 &&
                    drainRace.DrainProcessClaimId == drainRace.Claim?.ClaimId,
                    "The independently queried drain intent differed from the persisted startup-race intent.");
                using (var record = JsonDocument.Parse(File.ReadAllBytes(recordPath)))
                {
                    var drainClaim = drainRace.Claim ?? throw new InvalidOperationException("Drain-race case returned no claim.");
                    var recorded = ReadProcessClaims(record).Single(entry => entry.ClaimId == drainClaim.ClaimId);
                    Require(recorded.Owner == ready.Owner && recorded.RootOwnerProcess == ready.HostProcess &&
                        recorded.State == "stopped" && recorded.ExternalStage == "stopped",
                        "Drain-race writer claim was not durably stopped under exact RootOwner custody.");
                }
                Require(!File.ReadAllBytes(recordPath).AsSpan().SequenceEqual(beforeDrain),
                    "Drain-race case unexpectedly left the authority record byte-identical (drain should be durably recorded).");
                evidence["drainCallbackRefused"] = drainRace.Error;
                evidence["drainIntentPersisted"] = true;

                hostExitAttempted = true;
                FinishHost(host);
            }
            finally
            {
                if (!hostExitAttempted)
                {
                    try { FinishHost(host); }
                    catch { /* Best-effort cleanup preserves the original test failure. */ }
                }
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

    private static async Task CheckNestedControlsAsync()
    {
        using var timeout = new CancellationTokenSource(ChildTimeout);
        var token = timeout.Token;
        var name = "chipdeck-test-" + Guid.NewGuid().ToString("N");
        using var host = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var child = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(host.WaitForConnectionAsync(token), child.ConnectAsync(token));
        var exchange = new WorkspaceControlExchange(host, host);
        async Task<string> ReadId(string expected)
        {
            var frame = WireJson.Parse(await AuthorityPipeFrame.ReadAsync(child, token));
            Require(frame.GetProperty("command").GetProperty("name").GetString() == expected, "Unexpected concurrent command");
            return frame.GetProperty("controlId").GetString()!;
        }
        Task Respond(string controlId, int result) => AuthorityPipeFrame.WriteAsync(child,
            AuthorityJson.Bytes(new { controlId, reply = new { result } }), token);
        var prompt = exchange.SendAsync(new { name = "session.prompt" });
        var promptId = await ReadId("session.prompt");
        var queued = exchange.SendAsync(new { name = "session.list" });
        // A model turn can outlive the four-second ordinary control deadline.
        await Task.Delay(4300, token);
        for (var i = 0; i < 2; i++)
        {
            var callback = exchange.SendAsync(new { name = "executor.internal" });
            var callbackId = await ReadId("executor.internal");
            Require(callbackId != promptId, "Callback reused the prompt id");
            await Respond(callbackId, i);
            Require((await callback).GetProperty("result").GetInt32() == i && !prompt.IsCompleted && !queued.IsCompleted,
                "Executor callback waited on the prompt or released another command");
        }
        await Respond(promptId, 3);
        Require((await prompt).GetProperty("result").GetInt32() == 3, "Prompt received a callback response");
        var list = WireJson.Parse(await AuthorityPipeFrame.ReadAsync(child, token));
        Require(list.GetProperty("name").GetString() == "session.list", "Exclusive command lost its original frame");
        await AuthorityPipeFrame.WriteAsync(child, AuthorityJson.Bytes(new { result = 4 }), token);
        Require((await queued).GetProperty("result").GetInt32() == 4, "Exclusive command received a callback response");
        var mismatch = exchange.SendAsync(new { name = "session.prompt" });
        _ = await ReadId("session.prompt");
        await Respond(promptId, 3);
        try { await mismatch; throw new InvalidOperationException("Accepted a stale reply"); }
        catch (IOException) { }
    }

    internal static int RunHostChild(string statePath)
    {
        HostStart? start = null;
        RootOwner? owner = null;
        CoordinatorClient? coordinator = null;
        WorkspaceBootstrap? current = null;
        RootProcessClaim? currentClaim = null;
        Process? currentProcess = null;
        try
        {
            start = JsonSerializer.Deserialize<HostStart>(File.ReadAllBytes(statePath), Json)
                ?? throw new InvalidOperationException("Host start request is invalid.");
            var registry = ContractRegistry.LoadEmbedded();
            coordinator = new CoordinatorClient(start.Authority, start.Server, registry, ProductVersion, PipeTimeout);
            owner = coordinator.ClaimRootAsync(start.RootPath).GetAwaiter().GetResult();
            var hostEvidence = NativeIdentity.Current();
            WriteJsonAtomic(ReadyPath(statePath), new HostReady(owner.Binding, hostEvidence, start.RootPath, null));
            using var jobs = new FixtureJobs();

            for (var sequence = 1; sequence <= 64; sequence++)
            {
                var requestPath = RequestPath(statePath, sequence);
                WaitForFile(requestPath, ChildTimeout);
                var request = JsonSerializer.Deserialize<HostCommand>(File.ReadAllBytes(requestPath), Json)
                    ?? throw new InvalidOperationException("Host control command is invalid.");
                File.Delete(requestPath);
                if (request.Sequence != sequence) throw new InvalidOperationException("Host control sequence changed.");
                HostResult result;
                try
                {
                    switch (request.Name)
                    {
                        case "open-create-false":
                            result = RunOpen(sequence, coordinator, owner, start, jobs.Jobs, false, null);
                            break;
                        case "open-create-true":
                            result = RunOpen(sequence, coordinator, owner, start, jobs.Jobs, true, request.ManifestDigest);
                            break;
                        case "open-create-true-keep":
                            result = KeepOpen(sequence, coordinator, owner, start, jobs.Jobs, ref current, ref currentClaim, ref currentProcess, true);
                            break;
                        case "open-create-false-keep":
                            result = KeepOpen(sequence, coordinator, owner, start, jobs.Jobs, ref current, ref currentClaim, ref currentProcess, false);
                            break;
                        case "open-create-false-drain-callback":
                            result = RunDrainRace(sequence, coordinator, owner, start, jobs.Jobs);
                            break;
                        case "dispose-current":
                            result = DisposeCurrent(sequence, start.RootPath, ref current, ref currentClaim, ref currentProcess);
                            break;
                        case "exit":
                            result = new HostResult(sequence, null);
                            WriteJsonAtomic(ResultPath(statePath, sequence), result);
                            return 0;
                        default:
                            throw new InvalidOperationException("Unknown host control command: " + request.Name);
                    }
                }
                catch (ContractError error)
                {
                    result = new HostResult(sequence, error.Code);
                }
                WriteJsonAtomic(ResultPath(statePath, sequence), result);
            }
            return 2;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            File.WriteAllText(ErrorPath(statePath), error is ContractError contract ? contract.Code : error.ToString());
            return 1;
        }
        finally
        {
            try { current?.Dispose(); } catch { }
            try { currentProcess?.Dispose(); } catch { }
            try { owner?.Dispose(); } catch { }
        }
    }

    private static HostResult RunOpen(int sequence, CoordinatorClient coordinator, RootOwner owner, HostStart start,
        IReadOnlyList<Job> jobs, bool create, string? manifestDigestOverride)
    {
        var ledgerPath = Path.Combine(start.RootPath, "workspace.sqlite");
        var digest = manifestDigestOverride ?? start.ManifestDigest;
        try
        {
            using var bootstrap = WorkspaceBootstrap.BindAsync(coordinator, owner, Id(), start.NodePath, start.NodeDigest,
                start.WorkspaceRuntime, digest, jobs, create).GetAwaiter().GetResult();
            var claim = bootstrap.Claim;
            using var process = Process.GetProcessById(claim.Process.Identity.Pid);
            _ = process.Handle;
            bootstrap.Dispose();
            var exited = process.WaitForExit((int)ChildTimeout.TotalMilliseconds);
            var stop = QueryStopped(coordinator, claim);
            return new HostResult(sequence, null, stop ?? claim,
                File.Exists(ledgerPath), exited ? HashFileIfExists(ledgerPath) : null, exited, exited ? process.ExitCode : null,
                stop is not null, stop?.State);
        }
        catch (ContractError error)
        {
            return new HostResult(sequence, error.Code, null,
                File.Exists(ledgerPath), HashFileIfExists(ledgerPath),
                null, null, null, null);
        }
    }

    private static HostResult KeepOpen(int sequence, CoordinatorClient coordinator, RootOwner owner, HostStart start,
        IReadOnlyList<Job> jobs, ref WorkspaceBootstrap? current, ref RootProcessClaim? currentClaim, ref Process? currentProcess,
        bool create = true)
    {
        var replacingWriter = current is not null;
        DisposeCurrentState(ref current, ref currentClaim, ref currentProcess);
        var ledgerPath = Path.Combine(start.RootPath, "workspace.sqlite");
        var priorLedgerDigest = replacingWriter ? HashFileIfExists(ledgerPath) : null;
        try
        {
            current = WorkspaceBootstrap.BindAsync(coordinator, owner, Id(), start.NodePath, start.NodeDigest,
                start.WorkspaceRuntime, start.ManifestDigest, jobs, create).GetAwaiter().GetResult();
            currentClaim = current.Claim;
            // Real child must handle both correlated frames but refuse pre-attachment work.
            foreach (var name in new[] { "session.prompt", "executor.internal" })
            {
                try
                {
                    current.ExchangeControlAsync(new { name }).GetAwaiter().GetResult();
                    throw new InvalidOperationException("Accepted pre-attachment work");
                }
                catch (ContractError error) when (error.Code == "HostAuthorityUnavailable") { }
            }
            currentProcess = Process.GetProcessById(currentClaim.Process.Identity.Pid);
            _ = currentProcess.Handle;
            // SQLite remains exclusively owned by this live writer; inspect bytes only after its exit.
            return new HostResult(sequence, null, currentClaim, File.Exists(ledgerPath), null,
                currentProcess.HasExited, currentProcess.HasExited ? currentProcess.ExitCode : null,
                PriorLedgerDigest: priorLedgerDigest);
        }
        catch (ContractError error)
        {
            return new HostResult(sequence, error.Code, null, File.Exists(ledgerPath), HashFileIfExists(ledgerPath));
        }
    }

    private static HostResult RunDrainRace(int sequence, CoordinatorClient coordinator, RootOwner owner, HostStart start,
        IReadOnlyList<Job> jobs)
    {
        var ledgerPath = Path.Combine(start.RootPath, "workspace.sqlite");
        RootProcessClaim? observed = null;
        Process? observedProcess = null;
        string? drainError = null;
        RootDrainIntent? drainIntent = null;
        RootDrainIntent? queriedDrainIntent = null;
        string? queryDrainError = null;
        try
        {
            // Reopen the existing stopped ledger so this race reaches the post-ACK admission recheck.
            using var bootstrap = WorkspaceBootstrap.BindAsync(coordinator, owner, Id(), start.NodePath, start.NodeDigest,
                start.WorkspaceRuntime, start.ManifestDigest, jobs, false, claim =>
                {
                    observed = claim;
                    observedProcess = Process.GetProcessById(claim.Process.Identity.Pid);
                    _ = observedProcess.Handle;
                    try
                    {
                        drainIntent = coordinator.BeginRootDrainAsync(owner, claim, Id()).GetAwaiter().GetResult();
                    }
                    catch (ContractError error) { drainError = error.Code; throw; }
                }).GetAwaiter().GetResult();
            // Unexpected success: dispose to avoid leaking the child, without reading its live ledger.
            return new HostResult(sequence, "UnexpectedSuccess", bootstrap.Claim, File.Exists(ledgerPath));
        }
        catch (ContractError error)
        {
            bool? exited = null;
            int? exitCode = null;
            RootProcessClaim? stopped = null;
            if (observed is not null)
            {
                exited = observedProcess!.WaitForExit((int)ChildTimeout.TotalMilliseconds);
                if (exited == true) exitCode = observedProcess.ExitCode;
                stopped = QueryStopped(coordinator, observed);
                if (drainIntent is not null)
                {
                    try { queriedDrainIntent = coordinator.QueryRootDrainAsync(owner.Binding, observed, drainIntent.OperationId).GetAwaiter().GetResult(); }
                    catch (ContractError queryError) { queryDrainError = queryError.Code; }
                }
            }
            return new HostResult(sequence, error.Code, observed, File.Exists(ledgerPath), HashFileIfExists(ledgerPath),
                exited, exitCode, stopped is not null, stopped?.State, drainError, queriedDrainIntent?.State,
                queryDrainError, drainIntent?.ProcessClaimIds.Length, drainIntent?.ProcessClaimIds.FirstOrDefault(),
                drainIntent is not null && queriedDrainIntent is not null && SameDrainIntent(drainIntent, queriedDrainIntent));
        }
        finally { observedProcess?.Dispose(); }
    }

    private static bool SameDrainIntent(RootDrainIntent left, RootDrainIntent right) =>
        left.Owner == right.Owner && left.OperationId == right.OperationId && left.WorkspaceClaimId == right.WorkspaceClaimId &&
        left.State == right.State && left.ProcessClaimIds.SequenceEqual(right.ProcessClaimIds) &&
        left.TerminalTargets.SequenceEqual(right.TerminalTargets) && left.ResourceClaimIds.SequenceEqual(right.ResourceClaimIds);

    private static bool IsProcessExited(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.WaitForExit((int)ChildTimeout.TotalMilliseconds);
        }
        catch (ArgumentException) { return true; }
    }

    private static RootProcessClaim? QueryStopped(CoordinatorClient coordinator, RootProcessClaim claim)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < ChildTimeout)
        {
            try
            {
                var queried = coordinator.QueryRootProcessAsync(claim).GetAwaiter().GetResult();
                if (string.Equals(queried.State, "stopped", StringComparison.Ordinal)) return queried;
            }
            catch (ContractError) { }
            Thread.Sleep(25);
        }
        return null;
    }

    private static HostResult DisposeCurrent(int sequence, string rootPath, ref WorkspaceBootstrap? current, ref RootProcessClaim? currentClaim,
        ref Process? currentProcess)
    {
        if (current is null || currentClaim is null) return new HostResult(sequence, "OperationConflict");
        var claim = currentClaim;
        try
        {
            current.Dispose();
            current = null;
            var exited = currentProcess?.WaitForExit((int)ChildTimeout.TotalMilliseconds) ?? false;
            var exitCode = exited ? currentProcess?.ExitCode : null;
            currentProcess?.Dispose();
            currentProcess = null;
            currentClaim = null;
            var ledgerPath = Path.Combine(rootPath, "workspace.sqlite");
            return new HostResult(sequence, null, claim, File.Exists(ledgerPath),
                exited ? HashFileIfExists(ledgerPath) : null, exited, exitCode, true, "stopped");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return new HostResult(sequence, error is ContractError contract ? contract.Code : error.ToString(), claim);
        }
    }

    private static void DisposeCurrentState(ref WorkspaceBootstrap? current, ref RootProcessClaim? currentClaim, ref Process? currentProcess)
    {
        current?.Dispose();
        if (currentProcess is not null)
            Require(currentProcess.WaitForExit((int)ChildTimeout.TotalMilliseconds),
                "The prior workspace writer did not exit before ledger inspection and replacement.");
        currentProcess?.Dispose();
        current = null;
        currentClaim = null;
        currentProcess = null;
    }

    internal static int RunPeerChild(string statePath)
    {
        try
        {
            var attempt = JsonSerializer.Deserialize<PeerAttempt>(File.ReadAllBytes(statePath), Json)
                ?? throw new InvalidOperationException("Peer attempt is invalid.");
            var current = NativeIdentity.Current();
            Require(current.UserSid == attempt.Claim.Owner.UserSid && current != attempt.Claim.RootOwnerProcess,
                "The peer child must share the admitted SID but not be the RootOwner process.");
            var confirm = ConfirmExternalWorkspaceStartupAsync(attempt, attempt.Claim).GetAwaiter().GetResult();
            Require(confirm.Error == "OwnerIdentityMismatch" && confirm.Claim is null,
                "A different same-SID process was not rejected as OwnerIdentityMismatch for workspace startup confirmation.");
            return 0;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Console.Error.WriteLine(error.ToString());
            return 1;
        }
    }

    private static Task<RootProcessResponse> ConfirmExternalWorkspaceStartupAsync(PeerAttempt attempt, RootProcessClaim claim) =>
        ExchangeExternalProcessCommandAsync(attempt.Authority, attempt.Server, "root.process.confirmWorkspaceStartup", claim);

    private static async Task<RootProcessResponse> ExchangeExternalProcessCommandAsync(HostAuthorityDescriptor authority,
        ProcessEvidence server, string name, RootProcessClaim claim)
    {
        var expected = authority with { Endpoint = AuthorityPipeServer.QueryEndpoint(authority.Endpoint) };
        using var deadline = new CancellationTokenSource(PipeTimeout);
        var options = PipeOptions.Asynchronous;
        using var pipe = new NamedPipeClientStream(".", expected.Endpoint, PipeDirection.InOut, options);
        NativeIdentity.Verify(server);
        await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false);
        Require(NativeIdentity.PipePeer(pipe, serverSide: false) == server,
            "The workspace peer command connected to another authority process.");
        var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var request = AuthorityJson.Bytes(new RootProcessCommandRequest(1, name, nonce,
            expected.AuthorityId, expected.AuthorityEpoch, claim.Owner, claim.ClaimId, claim.OperationId));
        await AuthorityPipeFrame.WriteAsync(pipe, request, deadline.Token).ConfigureAwait(false);
        var bytes = await AuthorityPipeFrame.ReadAsync(pipe, deadline.Token).ConfigureAwait(false);
        Require(NativeIdentity.PipePeer(pipe, serverSide: false) == server,
            "The workspace peer command response came from another authority process.");
        NativeIdentity.Verify(server);
        var response = AuthorityJson.Read<RootProcessResponse>(bytes);
        Require(response.ProtocolVersion == 1 && response.Nonce == nonce && response.ClaimId == claim.ClaimId &&
            response.OperationId == claim.OperationId,
            "The workspace peer command response did not preserve authenticated request identity.");
        return response;
    }

    private static RunningHost StartHost(HostStart start)
    {
        WriteJsonAtomic(StatePath(start.StateDirectory), start);
        var process = Process.Start(NewTestProcessStartInfo("--user-workspace-host-child", StatePath(start.StateDirectory)))
            ?? throw new InvalidOperationException("Could not start the isolated user-Host workspace process.");
        return new RunningHost(process, StatePath(start.StateDirectory));
    }

    private static HostReady ReadReady(RunningHost host)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            if (File.Exists(ErrorPath(host.StatePath)))
                throw new InvalidOperationException("User Host setup failed: " + File.ReadAllText(ErrorPath(host.StatePath)));
            if (File.Exists(ReadyPath(host.StatePath)))
                return JsonSerializer.Deserialize<HostReady>(File.ReadAllBytes(ReadyPath(host.StatePath)), Json)
                    ?? throw new InvalidOperationException("The user Host emitted no ready state.");
            if (host.Process.HasExited || watch.Elapsed > ChildTimeout)
                throw new TimeoutException("The isolated user Host did not publish its ready state.");
            Thread.Sleep(10);
        }
    }

    private static HostResult Send(RunningHost host, string name, string? manifestDigest = null)
    {
        var directory = Path.GetDirectoryName(host.StatePath)!;
        var sequence = Directory.GetFiles(directory, "request-*.json").Length +
            Directory.GetFiles(directory, "result-*.json").Length + 1;
        WriteJsonAtomic(RequestPath(host.StatePath, sequence), new HostCommand(sequence, name, null, manifestDigest));
        WaitForFile(ResultPath(host.StatePath, sequence), ChildTimeout);
        return JsonSerializer.Deserialize<HostResult>(File.ReadAllBytes(ResultPath(host.StatePath, sequence)), Json)
            ?? throw new InvalidOperationException("The user Host emitted no control result.");
    }

    private static void FinishHost(RunningHost host)
    {
        var process = host.Process;
        try
        {
            Exception? exitError = null;
            if (process.HasExited)
                exitError = new InvalidOperationException("The isolated user Host exited before its normal exit request.");
            else
            {
                try
                {
                    var result = Send(host, "exit");
                    if (result.Error is not null)
                        exitError = new InvalidOperationException("The isolated user Host rejected its exit request: " + result.Error);
                }
                catch (Exception error) when (error is not OutOfMemoryException) { exitError = error; }
            }

            if (!process.WaitForExit((int)ChildTimeout.TotalMilliseconds))
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                if (!process.WaitForExit((int)ChildTimeout.TotalMilliseconds))
                    throw new TimeoutException("The isolated user Host did not exit after shutdown was requested.", exitError);
            }
            if (process.ExitCode != 0)
                throw new InvalidOperationException("The isolated user Host exited with code " + process.ExitCode + ".", exitError);
            if (exitError is not null)
                throw new InvalidOperationException("The isolated user Host did not acknowledge its normal exit request.", exitError);
        }
        finally
        {
            process.Dispose();
        }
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
            start.ArgumentList.Add(typeof(UserWorkspaceBootstrapChecks).Assembly.Location);
        foreach (var argument in args) start.ArgumentList.Add(argument);
        return start;
    }

    private static RootProcessClaim[] ReadProcessClaims(JsonDocument record)
    {
        if (!record.RootElement.TryGetProperty("processClaims", out var claims)) return [];
        return claims.Deserialize<RootProcessClaim[]>(Json) ?? [];
    }

    private static string StatePath(string directory) => Path.Combine(directory, "start.json");
    private static string ReadyPath(string statePath) => Path.ChangeExtension(statePath, ".ready.json");
    private static string ErrorPath(string statePath) => Path.ChangeExtension(statePath, ".error.txt");
    private static string RequestPath(string statePath, int sequence) => Path.Combine(Path.GetDirectoryName(statePath)!, $"request-{sequence:D3}.json");
    private static string ResultPath(string statePath, int sequence) => Path.Combine(Path.GetDirectoryName(statePath)!, $"result-{sequence:D3}.json");

    private static void WriteJsonAtomic<T>(string path, T value)
    {
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(value, Json));
        File.Move(temp, path, overwrite: true);
    }

    private static void WaitForFile(string path, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (!File.Exists(path))
        {
            if (watch.Elapsed > timeout) throw new TimeoutException("Timed out waiting for isolated fixture file: " + Path.GetFileName(path));
            Thread.Sleep(10);
        }
    }

    private static string? HashFileIfExists(string path)
    {
        if (!File.Exists(path)) return null;
        return Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static string Id() => Guid.NewGuid().ToString("D");

    private static string NewDirectory(string parent, string prefix) =>
        Directory.CreateDirectory(Path.Combine(parent, prefix + "-" + Guid.NewGuid().ToString("N"))).FullName;

    private sealed record RunningHost(Process Process, string StatePath);

    private sealed class FixtureJobs : IDisposable
    {
        internal FixtureJobs()
        {
            Root = HostedProcess.CreateCustodyJob(@"Local\ChipDeck-UserWorkspaceTests-Root-" + Guid.NewGuid().ToString("N"));
            Leaf = HostedProcess.CreateCustodyJob(@"Local\ChipDeck-UserWorkspaceTests-Leaf-" + Guid.NewGuid().ToString("N"));
            Jobs = [Root, Leaf];
        }

        internal Job Root { get; }
        internal Job Leaf { get; }
        internal IReadOnlyList<Job> Jobs { get; }

        public void Dispose()
        {
            try { Leaf.Dispose(); } finally { Root.Dispose(); }
        }
    }
}
