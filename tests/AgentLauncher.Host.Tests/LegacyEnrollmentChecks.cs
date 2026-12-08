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

internal static class LegacyEnrollmentChecks
{
    internal static void Run(string scratch, string schemas, string worker, string node, string scenario,
        Dictionary<string, object?> evidence) => RunAsync(scratch, schemas, worker, node, scenario, evidence).GetAwaiter().GetResult();

    private static async Task RunAsync(string scratch, string schemas, string worker, string node, string scenario,
        Dictionary<string, object?> evidence)
    {
        var directory = Directory.CreateDirectory(Path.Combine(scratch, "legacy-enrollment-" + scenario + "-" + Guid.NewGuid().ToString("N"))).FullName;
        var rootPath = Directory.CreateDirectory(Path.Combine(directory, "data")).FullName;
        var project = Directory.CreateDirectory(Path.Combine(directory, "project")).FullName;
        var coordinator = Directory.CreateDirectory(Path.Combine(directory, "coordinator")).FullName;
        var ledgerPath = Path.Combine(rootPath, "control.json");
        var sentinel = Path.Combine(rootPath, "preserved-user-data.txt");
        File.WriteAllText(sentinel, "历史配置：不得清空、重建或迁移为执行权。");
        var sentinelBefore = File.ReadAllBytes(sentinel);
        var counter = Path.Combine(project, "counter.txt");
        var script = Path.Combine(project, "agent.cjs");
        File.WriteAllText(script, "require('fs').appendFileSync(process.argv[2],'once\\n');setInterval(()=>{},1000);");
        var plan = new LaunchItem(Guid.NewGuid(), Guid.NewGuid(), 1, "enrolled attempt", project,
            PhysicalDirectory.Workspace(project), false, new(node, [script, counter], "exe"), 0,
            PlanningBytes: 0, ResourceMode: ResourcePolicy.UnlimitedMode);
        var historyPlan = plan with { Id = Guid.NewGuid(), BatchId = Guid.NewGuid(), Name = "retained revoked history", Shared = true, AgentId = "chipdeck" };
        // A retained queue claim may outlive its pruned display row. It is synthetic fixture history,
        // distinct from the actual reservation/revocation performed below.
        var retainedClaim = new TaskReservationClaim(Guid.NewGuid(), Guid.NewGuid());
        var archivedClaim = new TaskReservationClaim(Guid.NewGuid(), Guid.NewGuid());
        var archiveBytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            SchemaVersion = 1, Previous = (TaskClaimArchiveHead?)null, Count = 1L, Claims = new[] { archivedClaim }
        }, Store.Json);
        var archiveHash = Convert.ToHexString(SHA256.HashData(archiveBytes));
        var archiveDirectory = Directory.CreateDirectory(Path.Combine(rootPath, "claim-history")).FullName;
        var archivePath = Path.Combine(archiveDirectory, archiveHash + ".json");
        File.WriteAllBytes(archivePath, archiveBytes);
        if (scenario == "archived-collision") plan = plan with { Id = archivedClaim.AttemptId };
        var retainedEntries = new List<ControlEntry>();
        if (scenario == "large-status")
            for (var index = 0; index < 700; index++)
            {
                var retainedPlan = historyPlan with { Id = Guid.NewGuid(), BatchId = Guid.NewGuid() };
                retainedEntries.Add(new ControlEntry { Plan = retainedPlan, State = "Revoked",
                    Digest = LaunchPlanDigest.Compute(retainedPlan), Detail = new string('h', 2000) });
            }
        File.WriteAllBytes(ledgerPath, JsonSerializer.SerializeToUtf8Bytes(new Ledger
        {
            BootId = Store.BootId(), Entries = retainedEntries, TaskClaims = [retainedClaim], TaskClaimArchive = new(archiveHash, 1)
        }, Store.Json));
        var start = new ProcessStartInfo(worker) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = rootPath };
        start.ArgumentList.Add("monitor");
        start.Environment["AGENT_LAUNCHER_TEST_ROOT"] = rootPath;
        start.Environment["AGENT_LAUNCHER_FAKE_SAMPLE"] = "1";
        using var monitor = Process.Start(start) ?? throw new IOException("Could not launch legacy enrollment fixture.");
        _ = monitor.Handle;
        var stdout = monitor.StandardOutput.ReadToEndAsync();
        var stderr = monitor.StandardError.ReadToEndAsync();
        FileStream? blockedLedger = null;
        try
        {
            using var root = DirectoryLease.Open(rootPath);
            var originalMonitor = NativeIdentity.Inspect(monitor.Id);
            var status = await Exchange(originalMonitor, new("status", Guid.NewGuid()));
            Require(status.Ok && status.Epoch is not null, "Original Monitor did not become available.");
            using var originalRootJob = new Job(@"Local\AgentLauncher-" +
                ApplicationDataDirectory.IpcScope(originalMonitor.UserSid, rootPath) + "-cpu", openOnly: true);
            var reserved = await Exchange(originalMonitor, new("reserve", Guid.NewGuid(), Items: [historyPlan]));
            Require(reserved.Ok, "Could not create genuine legacy history: " + reserved.Message);
            if (scenario != "pending")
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
            var launch = new LegacyBridgeLaunch(worker, Hash(worker), plan, Hash(node), new Dictionary<string, string>())
            {
                EnrollmentCheckpoint = (phase, binding, _) =>
                {
                    if (phase == "claimed")
                    {
                        var machine = File.ReadAllBytes(Path.Combine(coordinator, ".chipdeck-authority.json"));
                        var denied = false;
                        try { authority.HoldResources(binding, Guid.NewGuid().ToString("D"), true, project); }
                        catch (ContractError error) when (error.Code is "OwnerRecoveryRequired" or "ResourceBusy") { denied = true; }
                        Require(denied && File.ReadAllBytes(Path.Combine(coordinator, ".chipdeck-authority.json")).AsSpan().SequenceEqual(machine),
                            "Pending enrollment admitted execution or mutated occupancy.");
                        pendingChecked = true;
                        if (scenario == "publication-failure") blockedLedger = File.Open(ledgerPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    }
                    if (phase == "retired" && scenario == "interrupted") throw new IOException("fixture enrollment interrupted after retirement");
                    return Task.CompletedTask;
                }
            };
            evidence["scope"] = "actual same-SID isolated Monitor and revoked reservation; synthetic retained queue claim; no production migration or cross-SID";
            evidence["originalMonitor"] = originalMonitor;
            evidence["originalLedgerSha256"] = Hash(ledgerPath);
            if (scenario is "pending" or "stale" or "archived-collision" or "publication-failure" or "interrupted")
            {
                var refused = false;
                try
                {
                    using var unexpected = await LegacyMonitorSession.StartDrainedAsync(authority,
                        scenario == "stale" ? target with { MonitorEpoch = Guid.NewGuid().ToString("N") } : target, launch);
                }
                catch (Exception error) when (error is ContractError or IOException)
                {
                    refused = true;
                    evidence["refusal"] = error.Message;
                }
                Require(refused && !File.Exists(counter), "Unsafe existing-root enrollment executed an Agent.");
                if (scenario != "interrupted")
                {
                    if (scenario != "publication-failure") Require(!monitor.HasExited, "Rejected preparation retired the original Monitor.");
                    Require(File.ReadAllBytes(ledgerPath).AsSpan().SequenceEqual(before), "Failed handoff changed original ledger bytes.");
                    if (scenario == "publication-failure") await RefuseFallback();
                }
                else
                {
                    Require(monitor.HasExited && ReadLedger().SchemaVersion == 8, "Interrupted handoff lost its durable enrollment.");
                    await RefuseFallback();
                    Require(JsonSerializer.SerializeToUtf8Bytes(ReadLedger().Entries, Store.Json).AsSpan().SequenceEqual(historyBytes),
                        "Interrupted handoff changed historical attempts.");
                    Require(ReadLedger().TaskClaims.SequenceEqual(history.TaskClaims), "Interrupted handoff lost retained queue claims.");
                }
                evidence["pendingAdmissionChecked"] = pendingChecked;
                return;
            }
            using var session = await LegacyMonitorSession.StartDrainedAsync(authority, target, launch);
            Require(pendingChecked && monitor.HasExited, "New writer started before pending admission or original exit proof.");
            Require(originalRootJob.Members().Contains(session.Monitor.Identity.Pid), "Enrolled Monitor lost the original root Job.");
            Require(ReadLedger().SchemaVersion == 8 && ReadLedger().DispatchFenceId == target.FenceId,
                "Enrollment discarded the original fence or schema boundary.");
            Require(JsonSerializer.SerializeToUtf8Bytes(ReadLedger().Entries, Store.Json).AsSpan().SequenceEqual(historyBytes),
                "Enrollment changed original history.");
            var hold = await Exchange(session.Monitor, new("reserve", Guid.NewGuid(), Items: [plan]));
            Require(hold.Ok && hold.HostAttempt is { DurablePhase: "held" }, "Enrolled root could not reserve through Host: " + hold.Message);
            var digest = LaunchPlanDigest.Compute(plan);
            Request Control(string operation) => new(operation, Guid.NewGuid(), Attempt: plan.Id, Epoch: session.MonitorEpoch, Digest: digest);
            if (scenario == "large-status")
            {
                Require(historyBytes.Length > Ipc.FrameLimit, "Large-history fixture did not exceed one IPC frame.");
                var currentStatus = await Exchange(session.Monitor, new("status", Guid.NewGuid()));
                Require(currentStatus.Ok && !currentStatus.More && currentStatus.Entries?.Length == history.Entries.Count + 1 &&
                    currentStatus.Entries.Select(entry => entry.Plan.Id).ToHashSet().SetEquals(history.Entries.Select(entry => entry.Plan.Id).Append(plan.Id)),
                    "Enrolled status lost retained history after a Host reservation.");
                var currentAttempt = await Exchange(session.Monitor, Control("query"));
                Require(currentAttempt.Ok && currentAttempt.HostAttempt is { DurablePhase: "held" },
                    "Current Host attempt could not be queried beside paged historical status.");
                Require(JsonSerializer.Serialize(currentAttempt.HostAttempt, Store.Json) == JsonSerializer.Serialize(hold.HostAttempt, Store.Json),
                    "Status pagination changed the original Host attempt or its resource bindings.");
                evidence["retainedHistoryBytes"] = historyBytes.Length;
                evidence["statusEntryCount"] = currentStatus.Entries!.Length;
            }
            var created = await Exchange(session.Monitor, Control("begin"));
            Require(created.Ok && !File.Exists(counter), "Enrolled attempt did not remain suspended.");
            Require(created.HostAttempt?.Process is { } process && originalRootJob.Members().Contains(process.Pid),
                "Enrolled Agent lost the original root Job ancestry.");
            Require((await Exchange(session.Monitor, Control("resume"))).Ok, "Enrolled attempt was not resumed by Host.");
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                while (!File.Exists(counter)) await Task.Delay(10, timeout.Token);
            var stopped = await Exchange(session.Monitor, Control("stop-local"));
            Require(stopped.Ok && stopped.HostAttempt is { DurablePhase: "stopped", JobEmpty: true }, "Enrolled attempt was not settled.");
            var after = ReadLedger();
            Require(JsonSerializer.SerializeToUtf8Bytes(after.Entries.Where(entry => entry.Plan.Id != plan.Id).ToArray(), Store.Json)
                .AsSpan().SequenceEqual(historyBytes), "New attempt projected into or pruned old history.");
            Require(after.DispatchFenceId == target.FenceId && File.ReadAllLines(counter).Length == 1,
                "Enrolled execution removed the old fence or duplicated side effects.");
            Require(after.TaskClaims.SequenceEqual(history.TaskClaims) && after.TaskClaimArchive == history.TaskClaimArchive,
                "Enrollment lost retained queue authority or archive binding.");
            Require(File.ReadAllBytes(archivePath).AsSpan().SequenceEqual(archiveBytes), "Enrollment changed immutable claim history.");
            await RefuseFallback();
            Require(File.ReadAllBytes(sentinel).AsSpan().SequenceEqual(sentinelBefore), "Enrollment changed unrelated data.");
            evidence["pendingAdmissionChecked"] = true;
            evidence["historyPreserved"] = true;
            evidence["effectCount"] = 1;
            evidence["stopped"] = stopped.HostAttempt;

            Ledger ReadLedger() => JsonSerializer.Deserialize<Ledger>(File.ReadAllBytes(ledgerPath), Store.Json) ?? throw new IOException("Missing ledger.");
            async Task<Response> Exchange(ProcessEvidence peer, Request request)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                using var pipe = new NamedPipeClientStream(".", "AgentLauncher-" + ApplicationDataDirectory.IpcScope(peer.UserSid, rootPath),
                    PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.ConnectAsync(timeout.Token);
                Require(NativeIdentity.PipePeer(pipe, false) == peer, "Wrong enrollment fixture peer.");
                await AuthorityPipeFrame.WriteAsync(pipe, JsonSerializer.SerializeToUtf8Bytes(request), timeout.Token);
                return await Ipc.ReadResponseAsync(pipe, timeout.Token);
            }
            async Task RefuseFallback()
            {
                using var fallback = Process.Start(start) ?? throw new IOException("Missing fallback fixture.");
                var output = fallback.StandardOutput.ReadToEndAsync(); var error = fallback.StandardError.ReadToEndAsync();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await fallback.WaitForExitAsync(timeout.Token);
                await Task.WhenAll(output, error);
                Require(fallback.ExitCode != 0, "Ordinary Monitor bypassed an enrolled root.");
            }
        }
        finally
        {
            blockedLedger?.Dispose();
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
}
