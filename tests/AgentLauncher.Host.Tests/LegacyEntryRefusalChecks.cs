using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentLauncher.Core;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Processes;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Host.Transport;
using AgentLauncher.Windows;

namespace AgentLauncher.Host.Tests;

internal static class LegacyEntryRefusalChecks
{
    internal static void Run(string scratch, string schemas, string worker, string node, string scenario,
        Dictionary<string, object?> evidence) => RunAsync(scratch, schemas, worker, node, scenario, evidence).GetAwaiter().GetResult();

    private static async Task RunAsync(string scratch, string schemas, string worker, string node, string scenario,
        Dictionary<string, object?> evidence)
    {
        Require(scenario is "enrolled-root" or "rollback-before-reserve" or "rollback-after-monitor-exit" or "host-exit-rollback",
            "Unknown legacy entry scenario.");
        var directory = Directory.CreateDirectory(Path.Combine(scratch, "legacy-entry-refusal-" + scenario + "-" + Guid.NewGuid().ToString("N"))).FullName;
        var rootPath = Directory.CreateDirectory(Path.Combine(directory, "data")).FullName;
        var project = Directory.CreateDirectory(Path.Combine(directory, "project")).FullName;
        Directory.CreateDirectory(Path.Combine(project, ".git"));
        var coordinator = Directory.CreateDirectory(Path.Combine(directory, "coordinator")).FullName;
        var ledgerPath = Path.Combine(rootPath, "control.json");
        var pidPath = Path.Combine(rootPath, "monitor-pid.json");
        var custodyPath = Path.Combine(rootPath, "custody.json");
        var sentinel = Path.Combine(rootPath, "preserved-user-data.txt");
        File.WriteAllText(sentinel, "历史配置：不得清空、重建或迁移为执行权。");
        var sentinelBefore = File.ReadAllBytes(sentinel);
        var counter = Path.Combine(project, "counter.txt");
        var script = Path.Combine(project, "agent.cjs");
        File.WriteAllText(script, "require('fs').appendFileSync(process.argv[2],'once\\n');");
        var plan = new LaunchItem(Guid.NewGuid(), Guid.NewGuid(), 1, "actually run legacy attempt", project,
            PhysicalDirectory.Workspace(project), false, new(node, [script, counter], "exe"), 0,
            PlanningBytes: 0, ResourceMode: ResourcePolicy.UnlimitedMode) { AgentId = "chipdeck" };
        File.WriteAllBytes(ledgerPath, JsonSerializer.SerializeToUtf8Bytes(new Ledger
        {
            BootId = Store.BootId(), Entries = [], TaskClaims = []
        }, Store.Json));
        var start = new ProcessStartInfo(worker) { UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = rootPath };
        start.ArgumentList.Add("monitor");
        start.Environment["AGENT_LAUNCHER_TEST_ROOT"] = rootPath;
        start.Environment["AGENT_LAUNCHER_FAKE_SAMPLE"] = "1";
        using var monitor = Process.Start(start) ?? throw new IOException("Could not launch the legacy entry fixture.");
        _ = monitor.Handle;
        var stdout = monitor.StandardOutput.ReadToEndAsync();
        var stderr = monitor.StandardError.ReadToEndAsync();
        try
        {
            using var root = DirectoryLease.Open(rootPath);
            var originalMonitor = NativeIdentity.Inspect(monitor.Id);
            var status = await Exchange(originalMonitor, new("status", Guid.NewGuid()));
            Require(status.Ok && status.Epoch is not null, "Original Monitor did not become available.");
            using var originalRootJob = new Job(@"Local\AgentLauncher-" +
                ApplicationDataDirectory.IpcScope(originalMonitor.UserSid, rootPath) + "-cpu", openOnly: true);
            var reserved = await Exchange(originalMonitor, new("reserve", Guid.NewGuid(), Items: [plan]));
            Require(reserved.Ok, "Could not reserve the legacy attempt: " + reserved.Message);
            // The plain Monitor only grants creation; the real run entry creates, resumes and settles the attempt.
            var runner = new ProcessStartInfo(worker) { UseShellExecute = false, CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = rootPath };
            runner.ArgumentList.Add("run");
            runner.ArgumentList.Add(plan.Id.ToString("D"));
            runner.Environment["AGENT_LAUNCHER_TEST_ROOT"] = rootPath;
            using var run = Process.Start(runner) ?? throw new IOException("Could not launch the actual legacy run fixture.");
            _ = run.Handle;
            var runOut = run.StandardOutput.ReadToEndAsync();
            var runErr = run.StandardError.ReadToEndAsync();
            using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30))) await run.WaitForExitAsync(deadline.Token);
            await Task.WhenAll(runOut, runErr);
            Require(run.ExitCode == 0, "Actual legacy run failed: " + runErr.Result);
            ControlEntry? settled = null;
            var waited = Stopwatch.StartNew();
            while (settled is null)
            {
                var entries = (await Exchange(originalMonitor, new("status", Guid.NewGuid()))).Entries ?? [];
                var entry = entries.SingleOrDefault(candidate => candidate.Plan.Id == plan.Id);
                if (entry is not null && Store.IsTerminal(entry)) settled = entry;
                else if (waited.Elapsed >= TimeSpan.FromSeconds(15)) break;
                else await Task.Delay(100);
            }
            Require(settled is not null, "Actual legacy run did not settle into terminal history.");
            Require(File.ReadAllLines(counter).Length == 1, "Actual legacy run did not produce exactly one effect.");
            Require(File.Exists(custodyPath), "Actual legacy run did not leave Job custody evidence.");
            var custodyBefore = File.ReadAllBytes(custodyPath);
            var originalLedger = File.ReadAllBytes(ledgerPath);
            Require(JsonSerializer.Deserialize<Ledger>(originalLedger, Store.Json)?.SchemaVersion == 6,
                "Actual legacy run did not leave the expected pre-fence ledger.");
            var target = new LegacyDrainTarget(rootPath, root.IdentityKey, originalMonitor, Guid.NewGuid(), status.Epoch!);
            await LegacyDrainClient.FenceAsync(target);
            using var authority = HostAuthority.Open(coordinator, ContractRegistry.Load(schemas), "0.1.0-alpha.1");
            var enrollPlan = plan with { Id = Guid.NewGuid(), BatchId = Guid.NewGuid(), Name = "enrolled after actual run" };
            var nodeDigest = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(node)));
            var launch = new LegacyBridgeLaunch(worker, Hash(worker), enrollPlan, nodeDigest, new Dictionary<string, string>());
            using var session = await LegacyMonitorSession.StartDrainedAsync(authority, target, launch);
            Require(monitor.HasExited, "Original Monitor did not retire at enrollment.");
            evidence["scope"] = "actual same-SID legacy run entry then real Host enrollment; ordinary entries and privileged operations refused on the enrolled root while custody written by the actual run stays byte-identical; no production migration or cross-SID";
            evidence["positiveControl"] = new Dictionary<string, object?>
            {
                ["runExitCode"] = run.ExitCode, ["settledState"] = settled!.State,
                ["effectCount"] = File.ReadAllLines(counter).Length
            };
            var bridged = await Exchange(session.Monitor, new("status", Guid.NewGuid()));
            Require(bridged.Ok, "Enrolled Monitor refused a status query.");
            var retained = bridged.Entries?.SingleOrDefault(entry => entry.Plan.Id == plan.Id);
            Require(retained is not null && Store.IsTerminal(retained), "Enrollment lost the actually-run legacy history.");
            if (scenario == "rollback-after-monitor-exit")
            {
                await ProveRollbackAfterMonitorExit(session, worker, rootPath, ledgerPath, pidPath, custodyPath, counter, sentinel, sentinelBefore,
                    originalLedger, Path.Combine(coordinator, ".chipdeck-authority.json"), session.Binding.RootId, evidence);
                return;
            }
            if (scenario == "host-exit-rollback")
            {
                await ProveHostExitRollback(session, authority, worker, node, rootPath, project, script, counter, ledgerPath, originalLedger,
                    sentinel, sentinelBefore, evidence);
                return;
            }
            if (scenario == "rollback-before-reserve")
            {
                evidence["scope"] = "actual same-SID legacy task settles, enrolls, then its original v6 ledger is restored before new admission; current Worker only, not old-package rollback";
                var enrolledLedger = File.ReadAllBytes(ledgerPath);
                var machinePath = Path.Combine(coordinator, ".chipdeck-authority.json");
                var machineBefore = File.ReadAllBytes(machinePath);
                var pidBefore = File.ReadAllBytes(pidPath);
                try
                {
                    ReplaceLedger(originalLedger);
                    var denied = await Exchange(session.Monitor, new("reserve", Guid.NewGuid(), Items: [enrollPlan]));
                    var machineUnchanged = File.ReadAllBytes(machinePath).AsSpan().SequenceEqual(machineBefore);
                    evidence["rollbackAdmission"] = new Dictionary<string, object?>
                    {
                        ["ok"] = denied.Ok, ["message"] = denied.Message,
                        ["machineUnchanged"] = machineUnchanged, ["effectCount"] = File.ReadAllLines(counter).Length
                    };
                    Require(!denied.Ok && denied.Message.Contains("OwnerEpochStale", StringComparison.Ordinal),
                        "Restored legacy ledger did not reject new admission with OwnerEpochStale: " + denied.Message);
                    Require(machineUnchanged, "Restored legacy ledger acquired Host claims before refusing admission.");
                    Require(File.ReadAllBytes(ledgerPath).AsSpan().SequenceEqual(originalLedger), "Refusal overwrote the restored legacy ledger.");
                    Require(File.ReadAllBytes(pidPath).AsSpan().SequenceEqual(pidBefore), "Refusal rewrote the enrolled Monitor identity.");
                    Require(File.ReadAllBytes(custodyPath).AsSpan().SequenceEqual(custodyBefore), "Refusal changed original custody.");
                    Require(File.ReadAllLines(counter).Length == 1, "Refusal executed another Agent.");
                    Require(File.ReadAllBytes(sentinel).AsSpan().SequenceEqual(sentinelBefore), "Refusal changed unrelated data.");
                }
                finally { ReplaceLedger(enrolledLedger); }
                Require((await Exchange(session.Monitor, new("status", Guid.NewGuid()))).Ok, "Restoring exact enrolled bytes did not restore Monitor health.");
                var recovered = await Exchange(session.Monitor, new("reserve", Guid.NewGuid(), Items: [enrollPlan]));
                Require(recovered.Ok, "Restoring exact enrolled bytes did not allow the original reservation: " + recovered.Message);
                Require(File.ReadAllLines(counter).Length == 1, "Recovery reservation executed an Agent before begin/resume.");
                evidence["recovery"] = new Dictionary<string, object?> { ["reservationOk"] = recovered.Ok, ["effectCount"] = 1 };
                return;

                void ReplaceLedger(byte[] bytes)
                {
                    var pending = ledgerPath + ".fixture-pending";
                    var backup = ledgerPath + ".fixture-backup";
                    try
                    {
                        File.WriteAllBytes(pending, bytes);
                        File.Replace(pending, ledgerPath, backup);
                    }
                    finally
                    {
                        if (File.Exists(pending)) File.Delete(pending);
                        if (File.Exists(backup)) File.Delete(backup);
                    }
                }
            }
            var retire = await Exchange(session.Monitor, new("retire-for-upgrade", Guid.NewGuid()));
            var release = await Exchange(session.Monitor, new("release-lost-jobs", Guid.NewGuid(),
                Release: new OperatorRelease("Gone", "fixture dead parent", true)));
            var reattach = await Exchange(session.Monitor, new("reattach-begin", Guid.NewGuid(), Attempt: enrollPlan.Id));
            Require(!retire.Ok && !release.Ok && !reattach.Ok, "Privileged legacy operation bypassed Host admission.");
            Require(File.ReadAllBytes(custodyPath).AsSpan().SequenceEqual(custodyBefore), "Privileged legacy operation changed enrolled-root custody.");
            evidence["privilegedRefusals"] = new object?[]
            {
                new Dictionary<string, object?> { ["operation"] = "retire-for-upgrade", ["message"] = retire.Message },
                new Dictionary<string, object?> { ["operation"] = "release-lost-jobs", ["message"] = release.Message },
                new Dictionary<string, object?> { ["operation"] = "reattach-begin", ["message"] = reattach.Message },
            };
            var ledgerBeforeSweep = File.ReadAllBytes(ledgerPath);
            Require(File.Exists(pidPath), "Enrolled root lost its Monitor identity record.");
            var pidBeforeSweep = File.ReadAllBytes(pidPath);
            var ordinaryRefusals = new List<object?>();
            var poolName = @"Local\AgentLauncher-entry-" + Guid.NewGuid().ToString("N");
            var poolReady = Path.Combine(directory, "pool-ready");
            var poolRelease = Path.Combine(directory, "pool-release");
            string[][] entryArguments =
            [
                ["monitor"],
                ["run", plan.Id.ToString("D")],
                ["pane", plan.Id.ToString("D")],
                ["pane", plan.Id.ToString("D"), "reattach"],
                ["embedded-pane", Guid.NewGuid().ToString("D")],
                ["terminal-host", Guid.NewGuid().ToString("D"), "start"],
                ["terminal-host", Guid.NewGuid().ToString("D"), "reattach"],
                ["pool-host", poolName, poolName + "-item", poolReady, poolRelease, "1", "268435456", "134217728"],
                ["pool-items", poolName, poolReady, poolRelease, "268435456", poolName + "-item2", "134217728"],
                ["job-custody"],
                ["root-anchor"],
            ];
            foreach (var argv in entryArguments)
            {
                var sweepStart = new ProcessStartInfo(worker) { UseShellExecute = false, CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                    RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = rootPath };
                foreach (var argument in argv) sweepStart.ArgumentList.Add(argument);
                sweepStart.Environment["AGENT_LAUNCHER_TEST_ROOT"] = rootPath;
                using var child = Process.Start(sweepStart) ?? throw new IOException("Could not launch the legacy entry fixture.");
                _ = child.Handle;
                var output = child.StandardOutput.ReadToEndAsync();
                var error = child.StandardError.ReadToEndAsync();
                try
                {
                    await RequireNaturalExit(child, "Ordinary legacy entry " + argv[0]);
                    await Task.WhenAll(output, error);
                    Require(child.ExitCode == 1 && error.Result.Contains(
                        "Host-owned legacy root requires its original private admission bootstrap; occupancy remains unresolved.", StringComparison.Ordinal),
                        "Ordinary entry did not report the admission refusal: " + string.Join(' ', argv) + ": " + error.Result);
                    ordinaryRefusals.Add(new Dictionary<string, object?>
                    {
                        ["argv"] = argv, ["exitCode"] = child.ExitCode, ["naturalExit"] = true, ["stderr"] = error.Result
                    });
                }
                finally { await Cleanup(child, output, error); }
            }
            evidence["ordinaryRefusals"] = ordinaryRefusals;
            Require(!File.Exists(poolReady) && !File.Exists(poolRelease), "Refused pool entry reached its helper side effects.");
            Require(File.ReadAllBytes(ledgerPath).AsSpan().SequenceEqual(ledgerBeforeSweep), "Ordinary entry attempts changed the enrolled ledger.");
            Require(File.ReadAllBytes(pidPath).AsSpan().SequenceEqual(pidBeforeSweep), "Ordinary entry attempts rewrote the Monitor identity record.");
            Require(File.ReadAllBytes(custodyPath).AsSpan().SequenceEqual(custodyBefore), "Ordinary entry attempts changed enrolled-root custody.");
            var monitorAlive = false;
            try { using var live = Process.GetProcessById(session.Monitor.Identity.Pid); monitorAlive = !live.HasExited; }
            catch (ArgumentException) { }
            Require(monitorAlive, "Ordinary entry attempts terminated the enrolled Monitor.");
            Require((await Exchange(session.Monitor, new("status", Guid.NewGuid()))).Ok, "Enrolled Monitor stopped serving after ordinary entry refusals.");
            Require(File.ReadAllLines(counter).Length == 1, "Ordinary entry attempts executed the legacy Agent again.");
            Require(File.ReadAllBytes(sentinel).AsSpan().SequenceEqual(sentinelBefore), "Ordinary entry attempts changed unrelated legacy data.");
            var bridgeStart = new ProcessStartInfo(worker) { UseShellExecute = false, CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = rootPath };
            bridgeStart.ArgumentList.Add("monitor-bridged");
            bridgeStart.Environment["AGENT_LAUNCHER_TEST_ROOT"] = rootPath;
            using var bridge = Process.Start(bridgeStart) ?? throw new IOException("Could not launch the private bridge fixture.");
            _ = bridge.Handle;
            bridge.StandardInput.Close();
            var bridgeOut = bridge.StandardOutput.ReadToEndAsync();
            var bridgeErr = bridge.StandardError.ReadToEndAsync();
            try
            {
                await RequireNaturalExit(bridge, "Private bridge with missing bootstrap/EOF");
                await Task.WhenAll(bridgeOut, bridgeErr);
                Require(bridge.ExitCode == 1 && !string.IsNullOrWhiteSpace(bridgeErr.Result),
                    "Private bridge did not reject missing bootstrap/EOF.");
            }
            finally { await Cleanup(bridge, bridgeOut, bridgeErr); }
            Require(File.ReadAllBytes(ledgerPath).AsSpan().SequenceEqual(ledgerBeforeSweep), "Private bridge bootstrap changed the enrolled ledger.");
            Require(File.ReadAllBytes(custodyPath).AsSpan().SequenceEqual(custodyBefore), "Private bridge bootstrap changed enrolled-root custody.");
            Require(File.ReadAllLines(counter).Length == 1, "Private bridge bootstrap executed the legacy Agent.");
            evidence["bridgeRefusal"] = new Dictionary<string, object?>
            {
                ["exitCode"] = bridge.ExitCode, ["naturalExit"] = true, ["missingBootstrapEof"] = true,
                ["stdout"] = bridgeOut.Result, ["stderr"] = bridgeErr.Result
            };
            evidence["invariants"] = new Dictionary<string, object?>
            {
                ["ledgerUnchanged"] = true, ["monitorPidUnchanged"] = true, ["custodyUnchanged"] = true,
                ["monitorAlive"] = true, ["effectCount"] = 1, ["sentinelUnchanged"] = true
            };

            async Task<Response> Exchange(ProcessEvidence peer, Request request)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                using var pipe = new NamedPipeClientStream(".", "AgentLauncher-" + ApplicationDataDirectory.IpcScope(peer.UserSid, rootPath),
                    PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.ConnectAsync(timeout.Token);
                Require(NativeIdentity.PipePeer(pipe, false) == peer, "Wrong legacy entry fixture peer.");
                await AuthorityPipeFrame.WriteAsync(pipe, JsonSerializer.SerializeToUtf8Bytes(request), timeout.Token);
                return await Ipc.ReadResponseAsync(pipe, timeout.Token);
            }
        }
        finally
        {
            if (!monitor.HasExited) monitor.Kill();
            Require(monitor.WaitForExit(5000), "Original fixture Monitor did not exit.");
            File.WriteAllText(Path.Combine(directory, "old-monitor.stdout.log"), await stdout);
            File.WriteAllText(Path.Combine(directory, "old-monitor.stderr.log"), await stderr);
            Require(File.ReadAllBytes(sentinel).AsSpan().SequenceEqual(sentinelBefore), "Failure changed unrelated legacy data.");
        }
    }

    private static async Task ProveRollbackAfterMonitorExit(LegacyMonitorSession session, string worker, string rootPath,
        string ledgerPath, string pidPath, string custodyPath, string counter, string sentinel, byte[] sentinelBefore,
        byte[] originalLedger, string machinePath, string rootId, Dictionary<string, object?> evidence)
    {
        evidence["scope"] = "after the bridge exits, this Host process seals the enrolled ledger and monitor identity; a supported Worker and a test-built Worker that ignores ownership file names both fail to install schema 6 or execute, while the Host process is still alive";
        var enrolledLedger = File.ReadAllBytes(ledgerPath);
        var machineBefore = File.ReadAllBytes(machinePath);
        var pidBefore = File.ReadAllBytes(pidPath);
        var custodyBefore = File.ReadAllBytes(custodyPath);
        var marker = Path.Combine(rootPath, LegacyAdmissionBootstrap.MarkerFile);
        var rootJson = Path.Combine(rootPath, ".chipdeck-root.json");
        var ownerJson = Path.Combine(rootPath, ".chipdeck-owner.json");
        var lockFile = Path.Combine(rootPath, ".chipdeck-root.lock");
        Require(File.Exists(marker) && File.Exists(rootJson) && File.Exists(ownerJson) && File.Exists(lockFile),
            "Enrolled root did not publish the ownership files this rollback attacks.");
        var snapshots = new Dictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase)
        {
            [marker] = File.ReadAllBytes(marker),
            [rootJson] = File.ReadAllBytes(rootJson),
            [ownerJson] = File.ReadAllBytes(ownerJson),
            [ledgerPath] = enrolledLedger,
            [pidPath] = pidBefore,
        };
        try
        {
            using (var bridge = Process.GetProcessById(session.Monitor.Identity.Pid))
            {
                Require(!bridge.HasExited, "Bridge Monitor was already gone before the rollback.");
                bridge.Kill(entireProcessTree: true);
                Require(bridge.WaitForExit(5000), "Bridge Monitor did not exit.");
            }
            session.WaitForRollbackSeal(TimeSpan.FromSeconds(5));
            var attacks = new Dictionary<string, object?>
            {
                ["marker"] = TryDelete(marker),
                ["rootIdentity"] = TryDelete(rootJson),
                ["owner"] = TryDelete(ownerJson),
                ["lock"] = TryDelete(lockFile),
                ["ledger"] = TryReplace(ledgerPath, originalLedger),
                ["pid"] = TryReplace(pidPath, Encoding.UTF8.GetBytes("{\"rolled\":true}")),
            };
            Require(Denied(attacks["ledger"]), "Enrolled ledger was replaced after the bridge exited (" + attacks["ledger"] + ").");
            Require(Denied(attacks["pid"]), "Enrolled monitor identity was replaced after the bridge exited (" + attacks["pid"] + ").");
            Require(File.ReadAllBytes(ledgerPath).AsSpan().SequenceEqual(enrolledLedger), "Sealed ledger bytes changed.");
            Require(File.ReadAllBytes(pidPath).AsSpan().SequenceEqual(pidBefore), "Sealed monitor identity changed.");
            Require(File.Exists(lockFile), "Host released the exclusive root lock while the authority was still alive.");
            evidence["rollback"] = attacks;
            evidence["ledgerSchema"] = JsonSerializer.Deserialize<Ledger>(File.ReadAllBytes(ledgerPath), Store.Json)?.SchemaVersion;
            var monitorRefusal = await ExpectAdmissionRefusal(worker, rootPath, ["monitor"], unaware: false);
            var runRefusal = await ExpectAdmissionRefusal(worker, rootPath, ["run", Guid.NewGuid().ToString("D")], unaware: false);
            var unaware = await ExpectAdmissionRefusal(worker, rootPath, ["monitor"], unaware: true);
            var machineUnchanged = File.ReadAllBytes(machinePath).AsSpan().SequenceEqual(machineBefore);
            evidence["whileLocked"] = new Dictionary<string, object?>
            {
                ["monitor"] = monitorRefusal, ["run"] = runRefusal, ["unaware"] = unaware,
                ["machineUnchanged"] = machineUnchanged, ["effectCount"] = File.ReadAllLines(counter).Length
            };
            Require(unaware["exitCode"] as int? == 1, "Unaware package did not exit after the seal.");
            Require(File.ReadAllBytes(ledgerPath).AsSpan().SequenceEqual(enrolledLedger), "Unaware package replaced the sealed ledger.");
            Require(File.ReadAllBytes(pidPath).AsSpan().SequenceEqual(pidBefore), "Unaware package rewrote the Monitor identity.");
            Require(machineUnchanged, "Rolled-back legacy entry changed the Host authority record.");
            Require(File.ReadAllBytes(pidPath).AsSpan().SequenceEqual(pidBefore), "Rolled-back legacy entry rewrote the Monitor identity.");
            Require(File.ReadAllBytes(custodyPath).AsSpan().SequenceEqual(custodyBefore), "Rolled-back legacy entry changed original custody.");
            Require(File.ReadAllLines(counter).Length == 1, "Rolled-back legacy entry executed another Agent.");
            Require(File.ReadAllBytes(sentinel).AsSpan().SequenceEqual(sentinelBefore), "Rolled-back legacy entry changed unrelated data.");
        }
        finally { RestoreSnapshots(new Dictionary<string, byte[]?> { [marker] = snapshots[marker], [rootJson] = snapshots[rootJson], [ownerJson] = snapshots[ownerJson] }); }

        Require(File.ReadAllBytes(ledgerPath).AsSpan().SequenceEqual(enrolledLedger), "Enrolled ledger was not restored before drain.");
        session.Dispose();
        var afterDrain = await ExpectAdmissionRefusal(worker, rootPath, ["monitor"]);
        var authorityText = Encoding.UTF8.GetString(File.ReadAllBytes(machinePath));
        evidence["afterDrain"] = new Dictionary<string, object?>
        {
            ["monitor"] = afterDrain, ["rootStillRecorded"] = authorityText.Contains(rootId, StringComparison.Ordinal),
            ["effectCount"] = File.ReadAllLines(counter).Length, ["lockRetained"] = File.Exists(lockFile)
        };
        Require(authorityText.Contains(rootId, StringComparison.Ordinal), "Draining the exited bridge dropped the root claim.");
        Require(File.Exists(lockFile), "Draining the exited bridge deleted the root lock.");
        Require(File.ReadAllLines(counter).Length == 1, "Drain recovery executed another Agent.");
        Require(File.ReadAllBytes(sentinel).AsSpan().SequenceEqual(sentinelBefore), "Drain recovery changed unrelated data.");
    }

    private static bool Denied(object? result) => result is "IOException" or "UnauthorizedAccessException";

    // Store.Save replaces an existing file. File.Move reports access denied; File.Replace reports sharing violation.
    private static string TryReplace(string path, byte[] bytes)
    {
        var pending = path + ".fixture-pending";
        var backup = path + ".fixture-bak";
        try
        {
            File.WriteAllBytes(pending, bytes);
            if (File.Exists(path)) File.Replace(pending, path, backup);
            else File.Move(pending, path);
            return File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes) ? "replaced" : "mismatch";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return error.GetType().Name;
        }
        finally
        {
            if (File.Exists(pending)) File.Delete(pending);
            if (File.Exists(backup)) File.Delete(backup);
        }
    }

    private static async Task ProveHostExitRollback(LegacyMonitorSession session, HostAuthority authority, string worker, string node,
        string rootPath, string project, string script, string counter, string ledgerPath, byte[] originalLedger,
        string sentinel, byte[] sentinelBefore, Dictionary<string, object?> evidence)
    {
        evidence["scope"] = "after this Host process releases the root lock and the ownership files are removed, restoring the pre-enrollment schema 6 ledger lets the supported Worker execute again; fixed coordination store is absent, so this rollback stays open";
        session.Dispose();
        authority.Dispose();
        string[] ownership =
        [
            Path.Combine(rootPath, LegacyAdmissionBootstrap.MarkerFile),
            Path.Combine(rootPath, ".chipdeck-root.json"),
            Path.Combine(rootPath, ".chipdeck-owner.json"),
            Path.Combine(rootPath, ".chipdeck-root.lock"),
        ];
        var removed = ownership.Select(TryDelete).ToArray();
        Require(removed.All(result => result == "deleted"), "Host exit left an ownership file that still blocks ordinary execution: " + string.Join(',', removed));
        Require(TryReplace(ledgerPath, originalLedger) == "replaced", "Host exit did not accept the pre-enrollment ledger.");
        var plan = new LaunchItem(Guid.NewGuid(), Guid.NewGuid(), 1, "execute after host exit", project,
            PhysicalDirectory.Workspace(project), false, new(node, [script, counter], "exe"), 0,
            PlanningBytes: 0, ResourceMode: ResourcePolicy.UnlimitedMode) { AgentId = "chipdeck" };
        var start = new ProcessStartInfo(worker)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = rootPath,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.ArgumentList.Add("monitor");
        start.Environment["AGENT_LAUNCHER_TEST_ROOT"] = rootPath;
        using var monitor = Process.Start(start) ?? throw new IOException("Could not launch the post-exit monitor.");
        _ = monitor.Handle;
        var stdout = monitor.StandardOutput.ReadToEndAsync();
        var stderr = monitor.StandardError.ReadToEndAsync();
        try
        {
            var identity = NativeIdentity.Inspect(monitor.Id);
            Response? reserved = null;
            var waited = Stopwatch.StartNew();
            while (reserved is null && waited.Elapsed < TimeSpan.FromSeconds(15))
            {
                try
                {
                    var status = await ExchangeReleased(identity, rootPath, new("status", Guid.NewGuid()));
                    if (status.Ok) reserved = await ExchangeReleased(identity, rootPath, new("reserve", Guid.NewGuid(), Items: [plan]));
                    else await Task.Delay(100);
                }
                catch (Exception error) when (error is IOException or TimeoutException or OperationCanceledException)
                {
                    await Task.Delay(100);
                }
            }
            Require(reserved is { Ok: true }, "Restored schema 6 root did not accept a reservation after Host exit: " + reserved?.Message);
            var runner = new ProcessStartInfo(worker)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = rootPath,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            runner.ArgumentList.Add("run");
            runner.ArgumentList.Add(plan.Id.ToString("D"));
            runner.Environment["AGENT_LAUNCHER_TEST_ROOT"] = rootPath;
            using var run = Process.Start(runner) ?? throw new IOException("Could not launch the post-exit run.");
            _ = run.Handle;
            var runOut = run.StandardOutput.ReadToEndAsync();
            var runErr = run.StandardError.ReadToEndAsync();
            using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30))) await run.WaitForExitAsync(deadline.Token);
            await Task.WhenAll(runOut, runErr);
            Require(run.ExitCode == 0, "Restored schema 6 run failed: " + runErr.Result);
            var settled = Stopwatch.StartNew();
            while (File.ReadAllLines(counter).Length < 2)
            {
                if (settled.Elapsed >= TimeSpan.FromSeconds(15)) break;
                await Task.Delay(100);
            }
            Require(File.ReadAllLines(counter).Length == 2, "Host exit rollback did not execute the restored root exactly once more.");
            evidence["openHole"] = new Dictionary<string, object?>
            {
                ["ownershipRemoved"] = removed, ["runExitCode"] = run.ExitCode, ["effectCount"] = 2,
                ["fixedStoreRequired"] = true
            };
        }
        finally
        {
            if (!monitor.HasExited) monitor.Kill(entireProcessTree: true);
            Require(monitor.WaitForExit(5000), "Post-exit monitor did not exit.");
            await Task.WhenAll(stdout, stderr);
            Require(File.ReadAllBytes(sentinel).AsSpan().SequenceEqual(sentinelBefore), "Host exit rollback changed unrelated data.");
        }
    }

    private static async Task<Response> ExchangeReleased(ProcessEvidence peer, string rootPath, Request request)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var pipe = new NamedPipeClientStream(".", "AgentLauncher-" + ApplicationDataDirectory.IpcScope(peer.UserSid, rootPath),
            PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(timeout.Token);
        Require(NativeIdentity.PipePeer(pipe, false) == peer, "Wrong post-exit monitor.");
        await AuthorityPipeFrame.WriteAsync(pipe, JsonSerializer.SerializeToUtf8Bytes(request), timeout.Token);
        return await Ipc.ReadResponseAsync(pipe, timeout.Token);
    }

    private static string TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return File.Exists(path) ? "still-present" : "deleted";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return File.Exists(path) ? error.GetType().Name : "deleted";
        }
    }

    private static void RestoreSnapshots(Dictionary<string, byte[]?> snapshots)
    {
        foreach (var pair in snapshots)
        {
            if (pair.Value is null)
            {
                if (File.Exists(pair.Key)) File.Delete(pair.Key);
                continue;
            }
            var pending = pair.Key + ".fixture-pending";
            File.WriteAllBytes(pending, pair.Value);
            File.Move(pending, pair.Key, true);
        }
    }

    private static async Task<Dictionary<string, object?>> ExpectAdmissionRefusal(string worker, string rootPath, string[] argv, bool unaware = false)
    {
        var start = new ProcessStartInfo(worker)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = rootPath,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var argument in argv) start.ArgumentList.Add(argument);
        start.Environment["AGENT_LAUNCHER_TEST_ROOT"] = rootPath;
        if (unaware) start.Environment["AGENT_LAUNCHER_ASSUME_UNAWARE_PACKAGE"] = "1";
        using var child = Process.Start(start) ?? throw new IOException("Could not launch the rolled-back legacy entry.");
        _ = child.Handle;
        var output = child.StandardOutput.ReadToEndAsync();
        var error = child.StandardError.ReadToEndAsync();
        try
        {
            await RequireNaturalExit(child, "Rolled-back legacy entry " + argv[0]);
            await Task.WhenAll(output, error);
            if (!unaware) Require(error.Result.Contains(
                "Host-owned legacy root requires its original private admission bootstrap; occupancy remains unresolved.", StringComparison.Ordinal),
                "Rolled-back legacy entry did not report the admission refusal: " + string.Join(' ', argv) + ": " + error.Result);
            Require(child.ExitCode == 1, "Rolled-back legacy entry did not exit 1: " + string.Join(' ', argv) + ": " + error.Result);
            return new Dictionary<string, object?> { ["argv"] = argv, ["exitCode"] = child.ExitCode, ["naturalExit"] = true, ["stderr"] = error.Result };
        }
        finally { await Cleanup(child, output, error); }
    }

    private static async Task RequireNaturalExit(Process child, string label)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await child.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { throw new InvalidOperationException(label + " did not exit naturally before the deadline."); }
    }

    private static async Task Cleanup(Process child, Task<string> output, Task<string> error)
    {
        if (!child.HasExited) child.Kill();
        Require(child.WaitForExit(5000), "Fixture process did not exit during cleanup.");
        await Task.WhenAll(output, error);
    }

    private static string Hash(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
}
