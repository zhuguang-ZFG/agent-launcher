using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using AgentLauncher.Core;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Host.Transport;
using AgentLauncher.Windows;

namespace AgentLauncher.Host.Tests;

internal static class LegacyDrainChecks
{
    internal static void Run(string scratch, string executable, Dictionary<string, object?> evidence) =>
        RunAsync(scratch, executable, evidence, false).GetAwaiter().GetResult();

    internal static void RunFence(string scratch, string executable, Dictionary<string, object?> evidence) =>
        RunAsync(scratch, executable, evidence, true).GetAwaiter().GetResult();

    private static async Task RunAsync(string scratch, string executable, Dictionary<string, object?> evidence, bool fenceMode)
    {
        var rootPath = NewRoot(fenceMode ? "AgentLauncher-tests-legacy-fence-client" : "AgentLauncher-tests-legacy-drain");
        using var root = DirectoryLease.Open(rootPath);
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = rootPath,
            RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("monitor");
        start.Environment["AGENT_LAUNCHER_TEST_ROOT"] = rootPath;
        using var monitor = Process.Start(start) ?? throw new InvalidOperationException("Could not launch the isolated legacy Monitor.");
        _ = monitor.Handle;
        var stdout = monitor.StandardOutput.ReadToEndAsync();
        var stderr = monitor.StandardError.ReadToEndAsync();
        try
        {
            var identity = NativeIdentity.Inspect(monitor.Id);
            var pipeName = PipeName(identity, rootPath);
            var status = await Exchange(new Request("status", Guid.NewGuid()));
            Require(status.Ok && status.Epoch is { Length: > 0 }, "The actual legacy Monitor did not return an epoch.");
            var target = new LegacyDrainTarget(rootPath, root.IdentityKey, identity, Guid.NewGuid(), status.Epoch!);
            await Refuse(target, "EvidenceIncomplete");
            if (fenceMode)
            {
                evidence["phase"] = "reply-retention-and-refusals";
                var rejected = await Exchange(new Request("fence-dispatch-for-cutover", target.FenceId, Epoch: Guid.NewGuid().ToString("N")));
                Require(!rejected.Ok && rejected.Epoch == target.MonitorEpoch, "A rejected fence must identify its actual Monitor epoch.");
                await Refuse(target with { MonitorEpoch = Guid.NewGuid().ToString("N") }, "OwnerEpochStale", fence: true);
                await Refuse(target with { RootIdentity = "different-root" }, "OwnerIdentityMismatch", fence: true);
                await Refuse(target with { FenceId = Guid.Empty }, "OwnerIdentityMismatch", fence: true);
                using (var cancelled = new CancellationTokenSource())
                {
                    cancelled.Cancel();
                    try
                    {
                        await LegacyDrainClient.FenceAsync(target, cancelled.Token);
                        throw new InvalidOperationException("A pre-cancelled fence request was sent.");
                    }
                    catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { }
                }
                await RefuseWrongPeer(fence: true);
                var ledgerPath = Path.Combine(rootPath, "control.json");
                evidence["phase"] = "publication-failure";
                var before = root.Read("control.json") ?? throw new InvalidOperationException("Missing initial legacy ledger.");
                using (File.Open(ledgerPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                    await Refuse(target, "EvidenceIncomplete", fence: true);
                Require(root.Read("control.json") is { } unchanged && unchanged.AsSpan().SequenceEqual(before),
                    "Failed fence publication changed the original ledger.");

                // Lose the actual acknowledgement after the same original request has committed; do not read it.
                evidence["phase"] = "reply-loss";
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                using (var lostReply = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
                {
                    await lostReply.ConnectAsync(timeout.Token);
                    Require(NativeIdentity.PipePeer(lostReply, serverSide: false) == identity, "Wrong peer for reply-loss fixture.");
                    await AuthorityPipeFrame.WriteAsync(lostReply,
                        JsonSerializer.SerializeToUtf8Bytes(new Request("fence-dispatch-for-cutover", target.FenceId, Epoch: target.MonitorEpoch)), timeout.Token);
                    while (true)
                    {
                        // Observe this legacy writer through its own per-file lock while it is replacing the record.
                        var ledger = Store.Read<Ledger>(ledgerPath) ?? throw new InvalidOperationException("Lost original legacy ledger.");
                        if (ledger.SchemaVersion == LedgerMigration.DispatchFencedSchemaVersion && ledger.DispatchFenceId == target.FenceId) break;
                        await Task.Delay(10, timeout.Token);
                    }
                }
                var committed = root.Read("control.json")!;
                evidence["phase"] = "explicit-replay";
                var installed = await LegacyDrainClient.FenceAsync(target);
                Require(installed == new LegacyDispatchFence(root.IdentityKey, identity, target.FenceId, target.MonitorEpoch),
                    "The fence acknowledgement was not bound to its exact target.");
                evidence["phase"] = "post-dispatch-cancellation";
                var barrier = Path.Combine(rootPath, $"fence-reply-{target.FenceId:N}");
                File.WriteAllText(barrier + ".arm", "arm");
                using (var cancellation = new CancellationTokenSource())
                {
                    var pending = LegacyDrainClient.FenceAsync(target, cancellation.Token);
                    try
                    {
                        using var waiting = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        while (!File.Exists(barrier + ".ready")) await Task.Delay(10, waiting.Token);
                        cancellation.Cancel();
                        try
                        {
                            await pending;
                            throw new InvalidOperationException("Post-dispatch cancellation was reported as an acknowledged fence.");
                        }
                        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                    }
                    finally
                    {
                        cancellation.Cancel();
                        File.WriteAllText(barrier + ".release", "release");
                        File.Delete(barrier + ".arm");
                        try { await pending; } catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                    }
                }
                Require(await LegacyDrainClient.FenceAsync(target) == installed, "An explicit retry changed the fence identity.");
                await Refuse(target with { FenceId = Guid.NewGuid() }, "EvidenceIncomplete", fence: true);
                using (File.Open(ledgerPath, FileMode.Open, FileAccess.Read, FileShare.None))
                    await Refuse(target, "EvidenceIncomplete", fence: true);
                Require(await LegacyDrainClient.FenceAsync(target) == installed, "The original fence did not recover after read access was restored.");
                var scope = ApplicationDataDirectory.IpcScope(identity.UserSid, rootPath);
                evidence["phase"] = "fence-with-live-job-member";
                using (var job = new Job(@"Local\AgentLauncher-" + scope + "-cpu", openOnly: true))
                using (var suspended = new ProtectedProcess(new(executable, ["monitor"], "exe"), rootPath, [job], createNoWindow: true))
                {
                    Require(await LegacyDrainClient.FenceAsync(target) == installed, "A held process prevented fence acknowledgement.");
                    await Refuse(target, "EvidenceIncomplete");
                    suspended.AbortBeforeResume();
                    using var drainedDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    while (job.Members().Length != 0) await Task.Delay(10, drainedDeadline.Token);
                }
                // The fence request's normal refresh observed an unknown member. Observation itself must not clear that state.
                evidence["phase"] = "ordinary-refresh-before-drain";
                _ = await Exchange(new Request("status", Guid.NewGuid()));
                var drained = await LegacyDrainClient.ObserveAsync(target);
                Require(drained.FenceId == installed.FenceId && drained.Monitor == identity, "Separate drain evidence lost its original binding.");
                Require(root.Read("control.json") is { } current && current.AsSpan().SequenceEqual(committed),
                    "Fence retry, denial or read-only drain rewrote the original fence.");
                evidence["authenticatedReplyRetained"] = true;
                evidence["replyLossRecoveredWithOriginalFence"] = true;
                evidence["postDispatchCancellationPreservedFence"] = true;
                evidence["wrongPeerReceivedBytes"] = 0;
                evidence["unreadableLedgerRefused"] = true;
                evidence["fenceDoesNotProveDrain"] = true;
                evidence["ledgerUnchangedOnReplay"] = true;
                evidence["monitorPid"] = identity.Identity.Pid;
                evidence["fenceId"] = target.FenceId;
                evidence["phase"] = "complete";
                return;
            }
            var fence = await Exchange(new Request("fence-dispatch-for-cutover", target.FenceId, Epoch: target.MonitorEpoch));
            Require(fence.Ok && fence.Epoch == target.MonitorEpoch, "The isolated Monitor did not durably fence its ledger.");
            var original = root.Read("control.json") ?? throw new InvalidOperationException("The legacy ledger was not created.");

            await Refuse(target with { FenceId = Guid.NewGuid() }, "EvidenceIncomplete");
            await Refuse(target with { MonitorEpoch = Guid.NewGuid().ToString("N") }, "OwnerEpochStale");
            await Refuse(target with { RootIdentity = "different-root" }, "OwnerIdentityMismatch");
            await RefuseWrongPeer(fence: false);

            var observed = await LegacyDrainClient.ObserveAsync(target);
            Require(observed == new LegacyDrainObservation(root.IdentityKey, identity, target.FenceId, target.MonitorEpoch),
                "Drain evidence was not bound to the original Monitor, root and fence.");
            Require(root.Read("control.json") is { } after && after.AsSpan().SequenceEqual(original),
                "The read-only observation changed the legacy ledger.");
            evidence["legacyRootIdentity"] = observed.RootIdentity;
            evidence["monitorPid"] = identity.Identity.Pid;
            evidence["wrongPeerReceivedBytes"] = 0;
            evidence["ledgerUnchanged"] = true;

            async Task RefuseWrongPeer(bool fence)
            {
                var wrongPath = NewRoot(fence ? "wrong-fence-peer" : "wrong-drain-peer");
                using var wrong = DirectoryLease.Open(wrongPath);
                using var other = new NamedPipeServerStream(PipeName(identity, wrongPath), PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var accepted = other.WaitForConnectionAsync(deadline.Token);
                await Refuse(target with { ScopeRoot = wrongPath, RootIdentity = wrong.IdentityKey }, "OwnerIdentityMismatch", fence);
                await accepted;
                Require(await other.ReadAsync(new byte[1], deadline.Token) == 0, "The unexpected peer received request bytes.");
            }

            async Task<Response> Exchange(Request request)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.ConnectAsync(timeout.Token);
                Require(NativeIdentity.PipePeer(pipe, serverSide: false) == identity, "An unexpected process opened the isolated Monitor pipe.");
                await AuthorityPipeFrame.WriteAsync(pipe, JsonSerializer.SerializeToUtf8Bytes(request), timeout.Token);
                var bytes = await AuthorityPipeFrame.ReadAsync(pipe, timeout.Token);
                if (fenceMode && request.Operation == "fence-dispatch-for-cutover")
                {
                    using var probe = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
                    try
                    {
                        _ = await pipe.ReadAsync(new byte[1], probe.Token);
                        throw new InvalidOperationException("Legacy fence reply disconnected before authenticated client completion.");
                    }
                    catch (OperationCanceledException) when (probe.IsCancellationRequested) { }
                    Require(NativeIdentity.PipePeer(pipe, serverSide: false) == identity, "Fence reply lost the original OS peer.");
                }
                return JsonSerializer.Deserialize<Response>(bytes) ?? throw new InvalidOperationException("No legacy response.");
            }
        }
        finally
        {
            if (!monitor.HasExited) monitor.Kill();
            Require(monitor.WaitForExit(5000), "The isolated legacy Monitor did not exit.");
            File.WriteAllText(Path.Combine(rootPath, "fixture-monitor.stdout.log"), await stdout);
            File.WriteAllText(Path.Combine(rootPath, "fixture-monitor.stderr.log"), await stderr);
        }

        string NewRoot(string name) => Directory.CreateDirectory(Path.Combine(scratch, name)).FullName;
    }

    private static string PipeName(ProcessEvidence identity, string scopeRoot) =>
        "AgentLauncher-" + ApplicationDataDirectory.IpcScope(identity.UserSid, scopeRoot);

    private static async Task Refuse(LegacyDrainTarget target, string code, bool fence = false)
    {
        try
        {
            if (fence) await LegacyDrainClient.FenceAsync(target);
            else await LegacyDrainClient.ObserveAsync(target);
        }
        catch (ContractError error) when (error.Code == code) { return; }
        throw new InvalidOperationException("Expected legacy observation refusal: " + code);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
