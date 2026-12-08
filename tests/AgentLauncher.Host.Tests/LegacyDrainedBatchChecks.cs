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

internal static class LegacyDrainedBatchChecks
{
    internal static void Run(string scratch, string schemas, string worker, string node, string scenario,
        Dictionary<string, object?> evidence) => RunAsync(scratch, schemas, worker, node, scenario, evidence).GetAwaiter().GetResult();

    private static async Task RunAsync(string scratch, string schemas, string worker, string node, string scenario,
        Dictionary<string, object?> evidence)
    {
        var directory = Directory.CreateDirectory(Path.Combine(scratch, "legacy-drained-batch-" + scenario + "-" + Guid.NewGuid().ToString("N"))).FullName;
        var rootPath = Directory.CreateDirectory(Path.Combine(directory, "data")).FullName;
        var project = Directory.CreateDirectory(Path.Combine(directory, "project")).FullName;
        Directory.CreateDirectory(Path.Combine(project, ".git"));
        var coordinator = Directory.CreateDirectory(Path.Combine(directory, "coordinator")).FullName;
        var ledgerPath = Path.Combine(rootPath, "control.json");
        var sentinel = Path.Combine(rootPath, "preserved-user-data.txt");
        File.WriteAllText(sentinel, "历史配置：不得清空、重建或迁移为执行权。");
        var sentinelBefore = File.ReadAllBytes(sentinel);
        var script = Path.Combine(project, "agent.cjs");
        File.WriteAllText(script, "require('fs').appendFileSync(process.argv[2],'once\\n');setInterval(()=>{},1000);");
        var counters = new[] { Path.Combine(directory, "counter-0.txt"), Path.Combine(directory, "counter-1.txt") };
        var batchId = Guid.NewGuid();
        var plans = Enumerable.Range(0, 2).Select(index => new LaunchItem(Guid.NewGuid(), batchId, index + 1,
            "enrolled batch member " + index, project, PhysicalDirectory.Workspace(project), true,
            new(node, [script, counters[index]], "exe"), 0, PlanningBytes: 0, ResourceMode: ResourcePolicy.UnlimitedMode)
            { AgentId = "chipdeck" }).ToArray();
        var historyPlan = new LaunchItem(Guid.NewGuid(), batchId, 1, "retained revoked history", project,
            PhysicalDirectory.Workspace(project), true, new(node, [script, Path.Combine(directory, "counter-history.txt")], "exe"), 0,
            PlanningBytes: 0, ResourceMode: ResourcePolicy.UnlimitedMode) { AgentId = "chipdeck" };
        var retainedClaim = new TaskReservationClaim(Guid.NewGuid(), scenario == "claim-member" ? plans[0].Id : Guid.NewGuid());
        var archivedClaim = new TaskReservationClaim(Guid.NewGuid(), scenario == "archived-member" ? plans[0].Id : Guid.NewGuid());
        var archiveBytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            SchemaVersion = 1, Previous = (TaskClaimArchiveHead?)null, Count = 1L, Claims = new[] { archivedClaim }
        }, Store.Json);
        var archiveHash = Convert.ToHexString(SHA256.HashData(archiveBytes));
        var archivePath = Path.Combine(Directory.CreateDirectory(Path.Combine(rootPath, "claim-history")).FullName, archiveHash + ".json");
        File.WriteAllBytes(archivePath, archiveBytes);
        File.WriteAllBytes(ledgerPath, JsonSerializer.SerializeToUtf8Bytes(new Ledger
        {
            BootId = Store.BootId(), Entries = [], TaskClaims = [retainedClaim], TaskClaimArchive = new(archiveHash, 1)
        }, Store.Json));
        var start = new ProcessStartInfo(worker) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = rootPath };
        start.ArgumentList.Add("monitor");
        start.Environment["AGENT_LAUNCHER_TEST_ROOT"] = rootPath;
        start.Environment["AGENT_LAUNCHER_FAKE_SAMPLE"] = "1";
        using var monitor = Process.Start(start) ?? throw new IOException("Could not launch legacy batch enrollment fixture.");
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
            var reservedHistory = await Exchange(originalMonitor, new("reserve", Guid.NewGuid(),
                Items: [scenario == "pending-member" ? plans[0] : historyPlan]));
            Require(reservedHistory.Ok, "Could not create genuine legacy history: " + reservedHistory.Message);
            if (scenario != "pending-member")
            {
                var revoked = await Exchange(originalMonitor, new("stop-local", Guid.NewGuid(), Attempt: historyPlan.Id,
                    Epoch: status.Epoch, Digest: LaunchPlanDigest.Compute(historyPlan)));
                Require(revoked.Ok, "Could not revoke the original pending attempt: " + revoked.Message);
                var observed = await Exchange(originalMonitor, new("status", Guid.NewGuid()));
                Require(observed.Entries?.Single(entry => entry.Plan.Id == historyPlan.Id).State == "Revoked",
                    "Fixture did not preserve terminal history.");
            }
            var target = new LegacyDrainTarget(rootPath, root.IdentityKey, originalMonitor, Guid.NewGuid(), status.Epoch!);
            await LegacyDrainClient.FenceAsync(target);
            var before = File.ReadAllBytes(ledgerPath);
            var history = ReadLedger();
            var historyBytes = JsonSerializer.SerializeToUtf8Bytes(history.Entries, Store.Json);
            using var authority = HostAuthority.Open(coordinator, ContractRegistry.Load(schemas), "0.1.0-alpha.1");
            var pendingChecked = false;
            var nodeDigest = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(node)));
            var launchAttempt = scenario == "settled-member" ? historyPlan : plans[0];
            var launchBatch = scenario == "settled-member"
                ? new[] { new LegacyAttemptLaunch(historyPlan, nodeDigest), new LegacyAttemptLaunch(plans[1], nodeDigest) }
                : new[] { new LegacyAttemptLaunch(plans[0], nodeDigest), new LegacyAttemptLaunch(plans[1], nodeDigest) };
            var launch = new LegacyBridgeLaunch(worker, Hash(worker), launchAttempt, nodeDigest, new Dictionary<string, string>())
            {
                Batch = launchBatch,
                EnrollmentCheckpoint = (phase, binding, _) =>
                {
                    if (phase == "claimed")
                    {
                        var machine = File.ReadAllBytes(Path.Combine(coordinator, ".chipdeck-authority.json"));
                        var denied = false;
                        try { authority.HoldResources(binding, Guid.NewGuid().ToString("D"), true, project); }
                        catch (ContractError error) when (error.Code is "OwnerRecoveryRequired" or "ResourceBusy") { denied = true; }
                        Require(denied && File.ReadAllBytes(Path.Combine(coordinator, ".chipdeck-authority.json")).AsSpan().SequenceEqual(machine),
                            "Pending batch enrollment admitted execution or mutated occupancy.");
                        pendingChecked = true;
                    }
                    if (phase == "retired" && scenario == "interrupted") throw new IOException("fixture batch enrollment interrupted after retirement");
                    return Task.CompletedTask;
                }
            };
            evidence["scope"] = "actual same-SID isolated Monitor, revoked reservation and bounded lease; synthetic retained claim; frozen shared batch; no production migration or cross-SID";
            evidence["originalMonitor"] = originalMonitor;
            evidence["originalLedgerSha256"] = Hash(ledgerPath);
            if (scenario is "pending-member" or "archived-member" or "settled-member" or "claim-member")
            {
                var refused = false;
                try
                {
                    using var unexpected = await LegacyMonitorSession.StartDrainedAsync(authority, target, launch);
                }
                catch (Exception error) when (error is ContractError or IOException)
                {
                    refused = true;
                    evidence["refusal"] = error.Message;
                    if (scenario is "settled-member" or "claim-member")
                        Require(error is ContractError { Code: "OperationConflict" }, "Attempt collision used an unexpected refusal.");
                }
                Require(refused && !File.Exists(counters[0]) && !File.Exists(counters[1]),
                    "Unsafe populated-root batch enrollment executed an Agent.");
                Require(!monitor.HasExited, "Rejected batch preparation retired the original Monitor.");
                Require(File.ReadAllBytes(ledgerPath).AsSpan().SequenceEqual(before), "Failed batch handoff changed original ledger bytes.");
                // Refusal happens before any Host ownership intent: the original Monitor stays the sole writer, so an ordinary
                // singleton restart is not a bypass yet and must not be treated as one.
                Require(!File.Exists(Path.Combine(rootPath, LegacyAdmissionBootstrap.MarkerFile)) && ReadLedger().HostEnrollment is null,
                    "Rejected batch preparation published a Host ownership marker.");
                if (scenario is "settled-member" or "claim-member")
                {
                    // Both collision branches run before ClaimLegacyRoot, so the "claimed" checkpoint must never be reached.
                    Require(!pendingChecked, "Attempt collision was detected after Host ownership intent.");
                    evidence["collisionBranch"] = scenario == "settled-member" ? "settled-ledger-entry" : "retained-task-claim";
                }
                evidence["pendingAdmissionChecked"] = pendingChecked;
                return;
            }
            if (scenario == "interrupted")
            {
                var refused = false;
                try
                {
                    using var unexpected = await LegacyMonitorSession.StartDrainedAsync(authority, target, launch);
                }
                catch (Exception error) when (error is ContractError or IOException)
                {
                    refused = true;
                    evidence["refusal"] = error.Message;
                }
                Require(refused && monitor.HasExited && ReadLedger().SchemaVersion == 8,
                    "Interrupted batch handoff lost its durable enrollment.");
                var enrolled = ReadLedger();
                Require(enrolled.HostEnrollment is { Batch: not null } enrollment &&
                    enrollment.Batch.Select(member => member.Attempt.AttemptId).ToHashSet().SetEquals(plans.Select(plan => plan.Id)),
                    "Interrupted batch handoff lost the frozen member list.");
                Require(!File.Exists(counters[0]) && !File.Exists(counters[1]), "Interrupted batch handoff executed a member.");
                await RefuseFallback();
                Require(JsonSerializer.SerializeToUtf8Bytes(ReadLedger().Entries, Store.Json).AsSpan().SequenceEqual(historyBytes),
                    "Interrupted batch handoff changed historical attempts.");
                Require(ReadLedger().TaskClaims.SequenceEqual(history.TaskClaims), "Interrupted batch handoff lost retained queue claims.");
                evidence["pendingAdmissionChecked"] = pendingChecked;
                return;
            }
            using var session = await LegacyMonitorSession.StartDrainedAsync(authority, target, launch);
            Require(pendingChecked && monitor.HasExited, "New batch writer started before pending admission or original exit proof.");
            Require(originalRootJob.Members().Contains(session.Monitor.Identity.Pid), "Enrolled batch Monitor lost the original root Job.");
            var enrolledLedger = ReadLedger();
            Require(enrolledLedger.SchemaVersion == 8 && enrolledLedger.DispatchFenceId == target.FenceId,
                "Batch enrollment discarded the original fence or schema boundary.");
            Require(enrolledLedger.HostEnrollment is { Batch: not null } frozen &&
                frozen.Batch.Select(member => member.Attempt.AttemptId).ToHashSet().SetEquals(plans.Select(plan => plan.Id)) &&
                frozen.Batch.All(member => member.ExecutableDigest == nodeDigest),
                "Enrollment did not retain the exact frozen batch.");
            Require(JsonSerializer.SerializeToUtf8Bytes(enrolledLedger.Entries, Store.Json).AsSpan().SequenceEqual(historyBytes),
                "Batch enrollment changed original history.");
            var reserved = await Exchange(session.Monitor, new("reserve", Guid.NewGuid(), Items: plans));
            Require(reserved.Ok, "Enrolled root could not reserve the frozen batch: " + reserved.Message);
            var held = plans.Select(plan => authority.QueryLegacyAttempt(session.Binding, session.BridgeId,
                new LegacyAttemptKey(plan.Id, LaunchPlanDigest.Compute(plan)))).ToArray();
            Require(held.Select(snapshot => snapshot.Resources.Single(resource => resource.ResourceKind == "agent-slot").ClaimId)
                .Distinct().Count() == 2, "Batch members did not each consume a distinct machine slot.");
            Require(held.Select(snapshot => snapshot.Resources.Single(resource => resource.ResourceKind == "project").ClaimId)
                .Distinct().Count() == 1, "Explicit shared batch did not retain one physical project claim.");
            var record = Path.Combine(coordinator, ".chipdeck-authority.json");
            var originalRecord = File.ReadAllBytes(record);
            var replay = await Exchange(session.Monitor, new("reserve", Guid.NewGuid(), Items: plans.Reverse().ToArray()));
            Require(replay.Ok && File.ReadAllBytes(record).AsSpan().SequenceEqual(originalRecord), "Reordered batch replay changed claims.");
            Require(!(await Exchange(session.Monitor, new("reserve", Guid.NewGuid(), Items: [plans[0]]))).Ok,
                "Partial batch reservation was accepted.");
            Require(!(await Exchange(session.Monitor, new("reserve", Guid.NewGuid(), Items: [plans[0], plans[1] with { Name = "altered" }]))).Ok,
                "Altered member entered the frozen batch.");
            var other = authority.ClaimRoot(Directory.CreateDirectory(Path.Combine(directory, "other-root")).FullName);
            var otherBatchId = Guid.NewGuid();
            var otherPlans = Enumerable.Range(0, 2).Select(index => new LaunchItem(Guid.NewGuid(), otherBatchId, index + 1,
                "other batch member " + index, project, PhysicalDirectory.Workspace(project), true,
                new(node, [script, Path.Combine(directory, "other-counter-" + index + ".txt")], "exe"), 0,
                PlanningBytes: 0, ResourceMode: ResourcePolicy.UnlimitedMode)).ToArray();
            var machineBeforeJoins = File.ReadAllBytes(record);
            Expect(() => authority.HoldLegacyBatch(other.Binding, Guid.NewGuid(),
                otherPlans.Select(plan => new LegacyAttemptLaunch(plan, nodeDigest)).ToArray()), "ResourceBusy");
            Expect(() => authority.HoldResources(other.Binding, Guid.NewGuid().ToString("D"), true, project), "ResourceBusy");
            Require(File.ReadAllBytes(record).AsSpan().SequenceEqual(machineBeforeJoins),
                "Cross-batch shared join committed partial occupancy.");
            evidence["crossBatchSharedJoinRefused"] = true;
            var parents = new List<Process>();
            var jobs = new List<Job>();
            try
            {
                var scope = ApplicationDataDirectory.IpcScope(session.Monitor.UserSid, rootPath);
                using var rootJob = new Job(@"Local\AgentLauncher-" + scope + "-cpu", openOnly: true);
                for (var index = 0; index < 2; index++)
                {
                    var created = await Exchange(session.Monitor, Control("begin", index));
                    Require(created.Ok && created.HostAttempt is { DurablePhase: "registered", Process: not null },
                        "Enrolled batch member did not register suspended: " + created.Message);
                    var parent = Process.GetProcessById(created.HostAttempt!.Process!.Pid); _ = parent.Handle; parents.Add(parent);
                    var itemJob = new Job(@"Local\AgentLauncher-" + scope + "-" + plans[index].Id.ToString("N"), openOnly: true); jobs.Add(itemJob);
                    Require(rootJob.Members().Contains(parent.Id) && itemJob.Members().Contains(parent.Id),
                        "Enrolled batch child lost original Job ancestors.");
                    Require(!File.Exists(counters[index]), "Enrolled batch member ran before its original resume.");
                }
                for (var index = 0; index < 2; index++)
                {
                    Require((await Exchange(session.Monitor, Control("resume", index))).Ok, "Enrolled batch member did not resume.");
                    using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                        while (!File.Exists(counters[index])) await Task.Delay(10, timeout.Token);
                    Require(!(await Exchange(session.Monitor, Control("resume", index))).Ok && File.ReadAllLines(counters[index]).Length == 1,
                        "Repeated batch resume duplicated execution.");
                }
                var stoppedFirst = await Exchange(session.Monitor, Control("stop-local", 0));
                Require(stoppedFirst.Ok && stoppedFirst.HostAttempt is { DurablePhase: "stopped", JobEmpty: true },
                    "First enrolled batch member did not settle.");
                Require(parents[0].WaitForExit(2000) && jobs[0].Members().Length == 0, "First enrolled member retained its Job tree.");
                Require(!parents[1].HasExited && jobs[1].Members().Contains(parents[1].Id), "First enrolled stop killed its sibling.");
                Expect(() => authority.HoldResources(other.Binding, Guid.NewGuid().ToString("D"), true, project), "ResourceBusy");
                var stoppedLast = await Exchange(session.Monitor, Control("stop-local", 1));
                Require(stoppedLast.Ok && stoppedLast.HostAttempt is { DurablePhase: "stopped", JobEmpty: true },
                    "Last enrolled batch member did not settle.");
                Require(parents[1].WaitForExit(2000) && jobs[1].Members().Length == 0, "Last enrolled member retained descendants.");
                var reacquired = authority.HoldResources(other.Binding, Guid.NewGuid().ToString("D"), true, project);
                Require(reacquired.All(claim => claim.FencingToken > held.SelectMany(snapshot => snapshot.Resources).Max(resource => resource.FencingToken)),
                    "Last-member release did not permit newer fenced project acquisition.");
                evidence["reacquiredAfterLastMember"] = reacquired;
            }
            finally
            {
                foreach (var job in jobs) job.Dispose();
                foreach (var parent in parents) parent.Dispose();
            }
            var after = ReadLedger();
            Require(JsonSerializer.SerializeToUtf8Bytes(after.Entries.Where(entry => !plans.Any(plan => plan.Id == entry.Plan.Id)).ToArray(), Store.Json)
                .AsSpan().SequenceEqual(historyBytes), "Batch projection into old history was not additive.");
            Require(after.DispatchFenceId == target.FenceId && counters.All(path => File.ReadAllLines(path).Length == 1),
                "Enrolled batch execution removed the old fence or duplicated side effects.");
            Require(after.TaskClaims.SequenceEqual(history.TaskClaims) && after.TaskClaimArchive == history.TaskClaimArchive,
                "Batch enrollment lost retained queue authority or archive binding.");
            Require(File.ReadAllBytes(archivePath).AsSpan().SequenceEqual(archiveBytes), "Batch enrollment changed immutable claim history.");
            await RefuseFallback();
            Require(File.ReadAllBytes(sentinel).AsSpan().SequenceEqual(sentinelBefore), "Batch enrollment changed unrelated data.");
            evidence["batchHistoryPreserved"] = true;
            evidence["effectCounts"] = counters.Select(path => File.ReadAllLines(path).Length).ToArray();
            evidence["held"] = held;

            Ledger ReadLedger() => JsonSerializer.Deserialize<Ledger>(File.ReadAllBytes(ledgerPath), Store.Json) ?? throw new IOException("Missing ledger.");
            Request Control(string operation, int index) => new(operation, Guid.NewGuid(), Attempt: plans[index].Id, Epoch: session.MonitorEpoch,
                Digest: LaunchPlanDigest.Compute(plans[index]));
            async Task RefuseFallback()
            {
                using var fallback = Process.Start(start) ?? throw new IOException("Missing fallback fixture.");
                var output = fallback.StandardOutput.ReadToEndAsync(); var error = fallback.StandardError.ReadToEndAsync();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await fallback.WaitForExitAsync(timeout.Token);
                await Task.WhenAll(output, error);
                Require(fallback.ExitCode != 0, "Ordinary Monitor bypassed a batch-enrolled root.");
            }
            async Task<Response> Exchange(ProcessEvidence peer, Request request)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                using var pipe = new NamedPipeClientStream(".", "AgentLauncher-" + ApplicationDataDirectory.IpcScope(peer.UserSid, rootPath),
                    PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.ConnectAsync(timeout.Token);
                Require(NativeIdentity.PipePeer(pipe, false) == peer, "Wrong batch enrollment fixture peer.");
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
            Require(File.ReadAllBytes(archivePath).AsSpan().SequenceEqual(archiveBytes), "Failure changed immutable claim history.");
        }
    }

    private static string Hash(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private static void Expect(Action action, params string[] codes)
    {
        try { action(); }
        catch (ContractError error) when (codes.Contains(error.Code, StringComparer.Ordinal)) { return; }
        throw new InvalidOperationException("Expected refusal: " + string.Join('/', codes));
    }
}
