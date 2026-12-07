using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;
using AgentLauncher.Core;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Processes;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Windows;

namespace AgentLauncher.Host.Tests;

internal static class LegacyBatchAdmissionChecks
{
    internal static void RunAuthority(string scratch, string schemas, string node, bool shared, Dictionary<string, object?> evidence)
    {
        var directory = Directory.CreateDirectory(Path.Combine(scratch, "legacy-batch-" + Guid.NewGuid().ToString("N"))).FullName;
        var coordinator = Directory.CreateDirectory(Path.Combine(directory, "coordinator")).FullName;
        var rootPath = Directory.CreateDirectory(Path.Combine(directory, "root")).FullName;
        var batchId = Guid.NewGuid();
        var bridgeId = Guid.NewGuid();
        var first = Plan("one", null);
        var second = Plan("two", shared ? first.Cwd : null);
        using var authority = HostAuthority.Open(coordinator, ContractRegistry.Load(schemas), "0.1.0-alpha.1");
        var owner = authority.ClaimRoot(rootPath);
        var executableDigest = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(node)));
        var batch = new[] { new LegacyAttemptLaunch(first, executableDigest), new LegacyAttemptLaunch(second, executableDigest) };
        var snapshots = authority.HoldLegacyBatch(owner.Binding, bridgeId, batch);
        var heldFirst = snapshots.Single(snapshot => snapshot.Attempt.AttemptId == first.Id);
        var heldSecond = snapshots.Single(snapshot => snapshot.Attempt.AttemptId == second.Id);
        if (heldFirst.Attempt == heldSecond.Attempt || heldFirst.Resources.Single(resource => resource.ResourceKind == "agent-slot").ClaimId ==
            heldSecond.Resources.Single(resource => resource.ResourceKind == "agent-slot").ClaimId)
            throw new InvalidOperationException("Each batch member requires a distinct machine slot.");
        var projectOne = heldFirst.Resources.Single(resource => resource.ResourceKind == "project");
        var projectTwo = heldSecond.Resources.Single(resource => resource.ResourceKind == "project");
        if (shared != (projectOne.ClaimId == projectTwo.ClaimId))
            throw new InvalidOperationException("Project sharing must match the explicitly shared frozen batch.");
        evidence["first"] = heldFirst;
        evidence["second"] = heldSecond;
        var record = Path.Combine(coordinator, ".chipdeck-authority.json");
        var before = File.ReadAllBytes(record);
        var replay = authority.HoldLegacyBatch(owner.Binding, bridgeId, batch.Reverse().ToArray());
        Require(File.ReadAllBytes(record).AsSpan().SequenceEqual(before), "Reordered batch replay changed the original machine record.");
        Require(replay.All(snapshot => snapshots.Any(original => SameResources(original, snapshot))), "Replay allocated new resources.");
        Expect(() => authority.HoldLegacyBatch(owner.Binding, bridgeId, [batch[0]]), "OperationConflict", "InvalidInput");
        Expect(() => authority.HoldLegacyBatch(owner.Binding, bridgeId, [batch[0], new(second with { Name = "changed" }, executableDigest)]), "OperationConflict");
        Require(File.ReadAllBytes(record).AsSpan().SequenceEqual(before), "Subset or divergent replay changed batch occupancy.");
        var other = authority.ClaimRoot(Directory.CreateDirectory(Path.Combine(directory, "other-root")).FullName);
        before = File.ReadAllBytes(record);
        Expect(() => authority.HoldResources(other.Binding, Guid.NewGuid().ToString("D"), true, first.Cwd), "ResourceBusy");
        Require(File.ReadAllBytes(record).AsSpan().SequenceEqual(before), "Another root partially consumed a slot on project conflict.");
        if (shared)
        {
            using var ancestor = HostedProcess.CreateCustodyJob(@"Local\ChipDeck-Batch-Provenance-" + Guid.NewGuid().ToString("N"));
            var originalMembers = ancestor.Members();
            Expect(() => authority.PrepareRootProcess(owner.Binding, batchId.ToString("D"),
                new(node, ["-e", "setInterval(()=>{},1000)"], "exe"), first.Cwd, [ancestor], executableDigest,
                executionResourceClaimIds: [projectOne.ClaimId]), "OperationConflict");
            Require(ancestor.Members().SequenceEqual(originalMembers) && File.ReadAllBytes(record).AsSpan().SequenceEqual(before),
                "Generic process attachment consumed a frozen shared project or created a child.");
            evidence["genericProcessCannotUseSharedProject"] = true;
        }
        evidence["replayPreservedBytes"] = true;
        evidence["otherRootExcluded"] = true;

        LaunchItem Plan(string name, string? sharedDirectory)
        {
            var project = sharedDirectory ?? Directory.CreateDirectory(Path.Combine(directory, name)).FullName;
            if (sharedDirectory is null) Directory.CreateDirectory(Path.Combine(project, ".git"));
            return new LaunchItem(Guid.NewGuid(), batchId, 1, name, project, PhysicalDirectory.Workspace(project), shared,
                new(node, ["-e", "setInterval(()=>{},1000)"], "exe"), 0, PlanningBytes: 0, ResourceMode: ResourcePolicy.UnlimitedMode);
        }
    }

    internal static void RunCapacity(string scratch, string schemas, string node, Dictionary<string, object?> evidence)
    {
        var directory = Directory.CreateDirectory(Path.Combine(scratch, "legacy-batch-capacity-" + Guid.NewGuid().ToString("N"))).FullName;
        var coordinator = Directory.CreateDirectory(Path.Combine(directory, "coordinator")).FullName;
        using var authority = HostAuthority.Open(coordinator, ContractRegistry.Load(schemas), "0.1.0-alpha.1");
        var owner = authority.ClaimRoot(Directory.CreateDirectory(Path.Combine(directory, "root")).FullName);
        var other = authority.ClaimRoot(Directory.CreateDirectory(Path.Combine(directory, "other-root")).FullName);
        for (var i = 0; i < 15; i++) authority.HoldResources(other.Binding, Guid.NewGuid().ToString("D"), true, null);
        var batchId = Guid.NewGuid();
        var digest = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(node)));
        var batch = Enumerable.Range(0, 2).Select(index =>
        {
            var project = Directory.CreateDirectory(Path.Combine(directory, "project-" + index)).FullName;
            Directory.CreateDirectory(Path.Combine(project, ".git"));
            var plan = new LaunchItem(Guid.NewGuid(), batchId, index + 1, "capacity member", project, PhysicalDirectory.Workspace(project), false,
                new(node, ["-e", "setInterval(()=>{},1000)"], "exe"), 0, PlanningBytes: 0, ResourceMode: ResourcePolicy.UnlimitedMode);
            return new LegacyAttemptLaunch(plan, digest);
        }).ToArray();
        var record = Path.Combine(coordinator, ".chipdeck-authority.json");
        var before = File.ReadAllBytes(record);
        Expect(() => authority.HoldLegacyBatch(owner.Binding, Guid.NewGuid(), batch), "ResourceBusy");
        Require(File.ReadAllBytes(record).AsSpan().SequenceEqual(before), "Batch capacity refusal committed a partial slot/project hold.");
        evidence["occupiedSlots"] = 15;
        evidence["requestedSlots"] = 2;
        evidence["originalRecordUnchanged"] = true;
    }

    internal static void RunMonitor(string scratch, string schemas, string worker, string node, string scenario,
        Dictionary<string, object?> evidence) => RunMonitorAsync(scratch, schemas, worker, node, scenario, evidence).GetAwaiter().GetResult();

    private static async Task RunMonitorAsync(string scratch, string schemas, string worker, string node, string scenario,
        Dictionary<string, object?> evidence)
    {
        var directory = Directory.CreateDirectory(Path.Combine(scratch, "legacy-batch-monitor-" + scenario + "-" + Guid.NewGuid().ToString("N"))).FullName;
        var coordinator = Directory.CreateDirectory(Path.Combine(directory, "coordinator")).FullName;
        var dataRoot = Directory.CreateDirectory(Path.Combine(directory, "data")).FullName;
        var shared = scenario != "independent";
        var projects = Enumerable.Range(0, shared ? 1 : 2).Select(index =>
        {
            var project = Directory.CreateDirectory(Path.Combine(directory, "project-" + index)).FullName;
            Directory.CreateDirectory(Path.Combine(project, ".git"));
            return project;
        }).ToArray();
        var script = Path.Combine(directory, "fixture.cjs");
        File.WriteAllText(script, "const fs=require('node:fs'),cp=require('node:child_process');" +
            "fs.appendFileSync(process.argv[2],'once\\n');" +
            "const c=cp.spawn(process.execPath,['-e','setInterval(()=>{},1000)'],{stdio:'ignore'});" +
            "fs.writeFileSync(process.argv[3]+'.pending',String(c.pid));" +
            "fs.renameSync(process.argv[3]+'.pending',process.argv[3]);setInterval(()=>{},1000);");
        var counters = Enumerable.Range(0, 2).Select(index => Path.Combine(directory, "counter-" + index)).ToArray();
        var descendants = Enumerable.Range(0, 2).Select(index => Path.Combine(directory, "child-" + index)).ToArray();
        var batchId = Guid.NewGuid();
        var plans = Enumerable.Range(0, 2).Select(index => new LaunchItem(Guid.NewGuid(), batchId, index + 1, "batch member " + index,
            projects[shared ? 0 : index], PhysicalDirectory.Workspace(projects[shared ? 0 : index]), shared,
            new(node, [script, counters[index], descendants[index]], "exe"), 0, PlanningBytes: 0, ResourceMode: ResourcePolicy.UnlimitedMode)).ToArray();
        var nodeDigest = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(node)));
        using var authority = HostAuthority.Open(coordinator, ContractRegistry.Load(schemas), "0.1.0-alpha.1");
        var dropped = 0;
        var launch = new LegacyBridgeLaunch(worker, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(worker))), plans[0], nodeDigest,
            new Dictionary<string, string>())
        {
            Batch = plans.Select(plan => new LegacyAttemptLaunch(plan, nodeDigest)).ToArray(),
            DropHostReply = (request, _) => Task.FromResult(scenario == "reply-loss" && request.Name == "legacy.resume" &&
                request.Attempt.AttemptId == plans[0].Id && Interlocked.Increment(ref dropped) == 1)
        };
        using var session = await LegacyMonitorSession.StartFreshAsync(authority, dataRoot, launch);
        var record = Path.Combine(coordinator, ".chipdeck-authority.json");
        var ledger = Path.Combine(dataRoot, "control.json");
        if (scenario == "ledger-failure")
        {
            var original = File.ReadAllBytes(ledger);
            using (File.Open(ledger, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Require(!(await Send(new("reserve", Guid.NewGuid(), Items: plans))).Ok, "Locked old ledger reported published batch success.");
                Require(File.ReadAllBytes(ledger).AsSpan().SequenceEqual(original), "Locked ledger changed.");
                foreach (var plan in plans)
                    Require(authority.QueryLegacyAttempt(session.Binding, session.BridgeId, Key(plan)) is { DurablePhase: "held", Process: null },
                        "Old ledger failure lost part of the original Host batch.");
                Require(counters.All(path => !File.Exists(path)), "Old publication failure executed a member.");
            }
            evidence["wholeHostBatchRetainedAfterLedgerFailure"] = true;
        }
        var reserved = await Send(new("reserve", Guid.NewGuid(), Items: plans));
        Require(reserved.Ok, "Actual Monitor failed complete frozen batch reservation: " + reserved.Message);
        var held = plans.Select(plan => authority.QueryLegacyAttempt(session.Binding, session.BridgeId, Key(plan))).ToArray();
        Require(held.Select(snapshot => snapshot.Resources.Single(resource => resource.ResourceKind == "agent-slot").ClaimId).Distinct().Count() == 2,
            "Batch members did not each consume one machine slot.");
        if (shared) Require(held.Select(snapshot => snapshot.Resources.Single(resource => resource.ResourceKind == "project").ClaimId).Distinct().Count() == 1,
            "Explicit shared batch did not retain one project claim.");
        var originalRecord = File.ReadAllBytes(record);
        Require((await Send(new("reserve", Guid.NewGuid(), Items: plans.Reverse().ToArray()))).Ok &&
            File.ReadAllBytes(record).AsSpan().SequenceEqual(originalRecord), "Reordered Monitor replay changed claims.");
        Require(!(await Send(new("reserve", Guid.NewGuid(), Items: [plans[0]]))).Ok, "Partial batch reservation was accepted.");
        Require(!(await Send(new("reserve", Guid.NewGuid(), Items: [plans[0], plans[1] with { Name = "altered" }]))).Ok,
            "Altered member entered the frozen batch.");
        Require(!(await Send(Control("begin", 0) with { Epoch = Guid.NewGuid().ToString("N") })).Ok &&
            File.ReadAllBytes(record).AsSpan().SequenceEqual(originalRecord), "Stale batch epoch changed machine occupancy.");
        var other = authority.ClaimRoot(Directory.CreateDirectory(Path.Combine(directory, "other-root")).FullName);
        Expect(() => authority.HoldResources(other.Binding, Guid.NewGuid().ToString("D"), true, plans[0].Cwd), "ResourceBusy");
        if (scenario == "held-sibling")
        {
            var created = await Send(Control("begin", 0));
            Require(created.Ok && created.HostAttempt is { Process: not null }, "First member was not registered.");
            using var firstParent = Process.GetProcessById(created.HostAttempt!.Process!.Pid); _ = firstParent.Handle;
            Require((await Send(Control("resume", 0))).Ok, "First member did not resume.");
            await Until(() => File.Exists(counters[0]) && File.Exists(descendants[0]));
            using var firstChild = Process.GetProcessById(int.Parse(File.ReadAllText(descendants[0]))); _ = firstChild.Handle;
            Require((await Send(Control("stop-local", 0))).HostAttempt is { DurablePhase: "stopped", JobEmpty: true }, "First member did not settle.");
            Require(firstParent.WaitForExit(2000) && firstChild.WaitForExit(2000), "First member retained its child tree.");
            Require((await Send(Control("attempt", 1))).HostAttempt is { DurablePhase: "held", Process: null }, "Second member lost its original reservation.");
            Expect(() => authority.HoldResources(other.Binding, Guid.NewGuid().ToString("D"), true, plans[0].Cwd), "ResourceBusy");
            Require(!File.Exists(counters[1]), "Held sibling ran unexpectedly.");
            var secondCreated = await Send(Control("begin", 1));
            Require(secondCreated.Ok && secondCreated.HostAttempt is { DurablePhase: "registered", Process: not null }, "Held sibling could not use its retained project.");
            using var secondParent = Process.GetProcessById(secondCreated.HostAttempt!.Process!.Pid); _ = secondParent.Handle;
            Require((await Send(Control("stop-local", 1))).HostAttempt is { DurablePhase: "stopped", JobEmpty: true }, "Unresumed last member did not settle.");
            Require(secondParent.WaitForExit(2000), "Unresumed member did not drain.");
            evidence["reacquiredAfterHeldMemberStopped"] = authority.HoldResources(other.Binding, Guid.NewGuid().ToString("D"), true, plans[0].Cwd);
            evidence["heldSiblingProtectedProject"] = true;
            evidence["effectCounts"] = new[] { 1, 0 };
            return;
        }
        var parents = new List<Process>();
        var children = new List<Process>();
        var jobs = new List<Job>();
        try
        {
            var scope = ApplicationDataDirectory.IpcScope(session.Monitor.UserSid, dataRoot);
            using var rootJob = new Job(@"Local\AgentLauncher-" + scope + "-cpu", openOnly: true);
            for (var index = 0; index < 2; index++)
            {
                var created = await Send(Control("begin", index));
                Require(created.Ok && created.HostAttempt is { DurablePhase: "registered", Process: not null },
                    "Batch member did not register suspended: " + created.Message);
                var parent = Process.GetProcessById(created.HostAttempt!.Process!.Pid); _ = parent.Handle; parents.Add(parent);
                var itemJob = new Job(@"Local\AgentLauncher-" + scope + "-" + plans[index].Id.ToString("N"), openOnly: true); jobs.Add(itemJob);
                Require(rootJob.Members().Contains(parent.Id) && itemJob.Members().Contains(parent.Id), "Batch child lost original Job ancestors.");
                Require(!File.Exists(counters[index]), "Batch member ran before its original resume.");
            }
            if (scenario == "drain")
            {
                authority.BeginRootDrain(session.Binding);
                for (var index = 0; index < 2; index++) Require(!(await Send(Control("resume", index))).Ok, "Root drain allowed batch resume.");
            }
            else
            {
                for (var index = 0; index < 2; index++)
                {
                    var resumed = await Send(Control("resume", index));
                    Require(scenario == "reply-loss" && index == 0 ? !resumed.Ok : resumed.Ok, "Resume reply did not reflect actual submission.");
                    await Until(() => File.Exists(counters[index]) && File.Exists(descendants[index]));
                    var child = Process.GetProcessById(int.Parse(File.ReadAllText(descendants[index]))); _ = child.Handle; children.Add(child);
                    Require((await Send(Control("attempt", index))).HostAttempt is { DurablePhase: "running", ResumeState: "resumed" },
                        "Per-member query did not reconcile original resume.");
                    Require(!(await Send(Control("resume", index))).Ok && File.ReadAllLines(counters[index]).Length == 1,
                        "Repeated member resume duplicated execution.");
                }
            }
            var status = await Send(new("status", Guid.NewGuid()));
            Require(status.Ok && status.Entries is not null && plans.All(plan => status.Entries.Any(entry => entry.Plan.Id == plan.Id)), "Status lost a batch member.");
            Require((await Send(Control("stop-local", 0))).HostAttempt is { DurablePhase: "stopped", JobEmpty: true }, "First batch stop did not settle.");
            Require(parents[0].WaitForExit(2000) && jobs[0].Members().Length == 0, "First batch Job did not drain.");
            Require(!parents[1].HasExited && jobs[1].Members().Contains(parents[1].Id), "First member stop killed its sibling.");
            if (shared) Expect(() => authority.HoldResources(other.Binding, Guid.NewGuid().ToString("D"), true, plans[0].Cwd), "ResourceBusy");
            if (scenario == "stop-failure")
            {
                var before = File.ReadAllBytes(record);
                using (File.Open(record, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    Require(!(await Send(Control("stop-local", 1))).Ok, "Failed last-member publication claimed durable stop.");
                    Require(parents[1].WaitForExit(2000) && jobs[1].Members().Length == 0, "Publication failure prevented last-member drain.");
                    Require(File.ReadAllBytes(record).AsSpan().SequenceEqual(before), "Failed shared release altered durable occupancy.");
                }
                evidence["lastStopFailureRetainedOriginalClaims"] = true;
            }
            else
            {
                Require((await Send(Control("stop-local", 1))).HostAttempt is { DurablePhase: "stopped", JobEmpty: true }, "Last batch stop did not settle.");
                Require(parents[1].WaitForExit(2000) && jobs[1].Members().Length == 0, "Last member retained descendants.");
                var reacquired = authority.HoldResources(other.Binding, Guid.NewGuid().ToString("D"), true, plans[0].Cwd);
                Require(reacquired.All(claim => claim.FencingToken > held.SelectMany(snapshot => snapshot.Resources).Max(resource => resource.FencingToken)),
                    "Last-member release did not permit newer fenced project acquisition.");
                evidence["reacquiredAfterLastMember"] = reacquired;
            }
            NativeIdentity.Verify(session.Monitor);
            evidence["members"] = held;
            evidence["effectCounts"] = counters.Select(path => File.Exists(path) ? File.ReadAllLines(path).Length : 0).ToArray();
            evidence["lostReplies"] = dropped;
            evidence["firstStopPreservedSibling"] = true;
        }
        finally
        {
            foreach (var job in jobs) job.Dispose();
            foreach (var child in children) child.Dispose();
            foreach (var parent in parents) parent.Dispose();
        }

        LegacyAttemptKey Key(LaunchItem plan) => new(plan.Id, LaunchPlanDigest.Compute(plan));
        Request Control(string operation, int index) => new(operation, Guid.NewGuid(), Attempt: plans[index].Id, Epoch: session.MonitorEpoch,
            Digest: LaunchPlanDigest.Compute(plans[index]));
        async Task<Response> Send(Request request)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            using var pipe = new NamedPipeClientStream(".", "AgentLauncher-" + ApplicationDataDirectory.IpcScope(session.Monitor.UserSid, dataRoot),
                PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(timeout.Token);
            Require(NativeIdentity.PipePeer(pipe, false) == session.Monitor, "Batch control connected to an unrelated Monitor.");
            await LegacyAdmissionWire.WriteAsync(pipe, JsonSerializer.SerializeToUtf8Bytes(request), timeout.Token);
            return JsonSerializer.Deserialize<Response>(await LegacyAdmissionWire.ReadAsync(pipe, timeout.Token)) ?? throw new IOException("Missing batch reply.");
        }
    }

    private static bool SameResources(LegacyAttemptSnapshot first, LegacyAttemptSnapshot second) => first.Attempt == second.Attempt &&
        first.Resources.OrderBy(resource => resource.ClaimId, StringComparer.Ordinal).SequenceEqual(second.Resources.OrderBy(resource => resource.ClaimId, StringComparer.Ordinal));
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static void Expect(Action action, params string[] codes)
    {
        try { action(); }
        catch (ContractError error) when (codes.Contains(error.Code, StringComparer.Ordinal)) { return; }
        throw new InvalidOperationException("Expected refusal: " + string.Join('/', codes));
    }
    private static async Task Until(Func<bool> condition)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition())
        {
            if (deadline.Elapsed > TimeSpan.FromSeconds(6)) throw new TimeoutException("Batch fixture did not produce its expected evidence.");
            await Task.Delay(20);
        }
    }
}
