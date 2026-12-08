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

internal static class LegacySharedJoinChecks
{
    internal static void RunContracts(Dictionary<string, object?> evidence)
    {
        var owner = new LegacyBridgeOwner(Id(), Id(), Id(), Id(), "S-1-5-21-fixture", Id(), Id(), Id());
        var peer = new LegacyBridgeProcess(1, "2026-12-06T00:00:00Z", new string('a', 64), "1", owner.UserSid, "1", Id());
        var primary = Members(2);
        var holder = Guid.NewGuid();
        var batches = new[] { new LegacySharedBatch(Guid.NewGuid(), holder, Members(2)), new LegacySharedBatch(Guid.NewGuid(), holder, Members(2)) };
        var bridge = Guid.NewGuid();
        var bootstrap = new LegacyBridgeBootstrap(5, "monitor", bridge, @"D:\fixture", "physical-fixture", owner, "fixture", peer,
            primary[0].Attempt, new string('a', 64)) { Batch = primary, SharedBatches = batches };
        Require(LegacyAdmissionJson.ValidBootstrapEnrollment(bootstrap), "Valid v5 catalog was refused.");
        var decoded = LegacyAdmissionJson.Read<LegacyBridgeBootstrap>(LegacyAdmissionJson.Bytes(bootstrap));
        Require(LegacyAdmissionJson.SharedBatchesEqual(decoded.SharedBatches, batches), "Catalog wire roundtrip changed member content.");
        var enrollment = new LegacyRootEnrollment(1, Guid.NewGuid(), Guid.NewGuid(), bootstrap.ScopeRoot, bootstrap.RootIdentity, peer,
            Guid.NewGuid().ToString("N"), new string('a', 64), bridge, owner, primary[0].Attempt) { Batch = primary, SharedBatches = batches };
        var enrolled = bootstrap with { ProtocolVersion = 6, Enrollment = enrollment };
        Require(LegacyAdmissionJson.ValidBootstrapEnrollment(enrolled) && enrollment == LegacyAdmissionJson.Read<LegacyRootEnrollment>(LegacyAdmissionJson.Bytes(enrollment)),
            "Enrolled catalog did not compare by content.");
        Require(!LegacyAdmissionJson.ValidBootstrapEnrollment(enrolled with { SharedBatches = [batches[1], batches[0]] }), "Changed enrollment catalog order was accepted.");
        Require(!LegacyAdmissionJson.ValidBootstrapEnrollment(bootstrap with { ProtocolVersion = 3 }) &&
            LegacyAdmissionJson.ValidBootstrapEnrollment(bootstrap with { ProtocolVersion = 3, SharedBatches = null }), "v3 catalog semantics changed.");
        Require(!LegacyAdmissionJson.ValidBootstrapEnrollment(bootstrap with { SharedBatches = [batches[0], batches[0]] }), "Duplicate batch identity was accepted.");
        Require(!LegacyAdmissionJson.ValidBootstrapEnrollment(bootstrap with { SharedBatches = [batches[0] with { Members = primary }] }), "Duplicate member identity was accepted.");
        Require(!LegacyAdmissionJson.ValidBootstrapEnrollment(bootstrap with { SharedBatches =
            [batches[0] with { Members = Members(8) }, batches[1] with { Members = Members(8) }] }), "Catalog exceeded the existing total bound.");
        var frozen = LegacyAdmissionJson.FreezeSharedBatches(batches)!;
        frozen[0].Members[0] = new(new(Guid.NewGuid(), new string('B', 64)), new string('b', 64));
        Require(!LegacyAdmissionJson.SharedBatchesEqual(frozen, batches) && LegacyAdmissionJson.ValidBootstrapEnrollment(bootstrap), "Freezing retained mutable member arrays.");
        var proof = new LegacySharedProjectJoin(holder, new(Id(), "project", "physical-fixture", 1));
        Require(LegacyAdmissionJson.ValidSharedProjectJoin(proof) && !LegacyAdmissionJson.ValidSharedProjectJoin(proof with { Project = proof.Project with { FencingToken = 0 } }),
            "Join proof validation allowed an invalid fence.");
        evidence["catalogBatches"] = 3; evidence["protocolVersions"] = new[] { 3, 5, 6 };
        evidence["contentEqualityAndIndependentArrays"] = true;
        static string Id() => Guid.NewGuid().ToString("D");
        static LegacyBatchMember[] Members(int count) => Enumerable.Range(0, count).Select(_ =>
            new LegacyBatchMember(new(Guid.NewGuid(), Convert.ToHexString(RandomNumberGenerator.GetBytes(32))), new string('a', 64))).ToArray();
    }

    internal static void RunAuthority(string scratch, string schemas, string node, Dictionary<string, object?> evidence)
    {
        var directory = NewDirectory(scratch, "shared-join-authority");
        var coordinator = NewDirectory(directory, "coordinator");
        var project = Project(directory, "project");
        var nestedProject = Directory.CreateDirectory(Path.Combine(project, "nested")).FullName;
        var executableDigest = Hash(node);
        using var authority = HostAuthority.Open(coordinator, ContractRegistry.Load(schemas), "0.1.0-alpha.1");
        var owner = authority.ClaimRoot(NewDirectory(directory, "root"));
        var foreign = authority.ClaimRoot(NewDirectory(directory, "foreign"));
        var bridge = Guid.NewGuid();
        var first = Batch(project);
        var otherProject = Project(directory, "other-primary-project");
        first[1] = first[1] with { Attempt = first[1].Attempt with { Cwd = otherProject, Workspace = PhysicalDirectory.Workspace(otherProject) } };
        var second = Batch(nestedProject);
        var third = Batch(project);
        authority.RegisterLegacyBatchCatalog(owner.Binding, bridge, first,
            [new(first[0].Attempt.BatchId, second), new(first[0].Attempt.BatchId, third)]);
        var original = authority.HoldLegacyBatch(owner.Binding, bridge, first);
        var proof = new LegacySharedProjectJoin(first[0].Attempt.BatchId, ProjectReference(original[0]));
        var record = Path.Combine(coordinator, ".chipdeck-authority.json");
        var refused = new List<string>();
        Deny("ordinary reserve", () => authority.HoldLegacyBatch(owner.Binding, bridge, second));
        Deny("wrong token", () => Join(second, proof with { Project = proof.Project with { FencingToken = proof.Project.FencingToken + 1 } }));
        Deny("wrong claim", () => Join(second, proof with { Project = proof.Project with { ClaimId = Guid.NewGuid().ToString("D") } }));
        Deny("wrong identity", () => Join(second, proof with { Project = proof.Project with { ResourceIdentity = "different-physical-project" } }));
        Deny("wrong holder", () => Join(second, proof with { HolderBatchId = Guid.NewGuid() }));
        Deny("foreign root", () => authority.JoinLegacySharedBatch(foreign.Binding, bridge, second, proof));
        Deny("foreign bridge", () => authority.JoinLegacySharedBatch(owner.Binding, Guid.NewGuid(), second, proof));
        Deny("partial set", () => Join([second[0]], proof));
        Deny("unshared member", () => Join([second[0], second[1] with { Attempt = second[1].Attempt with { Shared = false } }], proof));
        Deny("other original physical project", () => Join(second, proof with { Project = ProjectReference(original[1]) }));
        var held = Join(second, proof);
        Require(held.All(snapshot => ProjectReference(snapshot) == proof.Project), "Join allocated another project claim.");
        Require(original.Concat(held).Select(SlotReference).Select(value => value.ClaimId).Distinct().Count() == 4,
            "Joined members reused a machine slot.");
        var committed = File.ReadAllBytes(record);
        _ = Join(second.Reverse().ToArray(), proof);
        _ = authority.HoldLegacyBatch(owner.Binding, bridge, first.Reverse().ToArray());
        Unchanged(committed, record, "Full-set replay changed authority bytes.");
        Deny("ordinary replay of joined batch", () => authority.HoldLegacyBatch(owner.Binding, bridge, second));
        Deny("changed replay", () => Join([second[0], second[1] with { Attempt = second[1].Attempt with { Name = "changed" } }], proof));

        var exclusiveProject = Project(directory, "exclusive");
        var exclusiveOwner = authority.ClaimRoot(NewDirectory(directory, "exclusive-root"));
        var exclusiveBridge = Guid.NewGuid();
        var exclusiveBatch = Batch(exclusiveProject).Select((value, index) => value with
        {
            Attempt = value.Attempt with { Shared = false, Cwd = index == 0 ? exclusiveProject : Project(directory, "exclusive-other"),
                Workspace = PhysicalDirectory.Workspace(index == 0 ? exclusiveProject : Path.Combine(directory, "exclusive-other")) }
        }).ToArray();
        var exclusive = authority.HoldLegacyBatch(exclusiveOwner.Binding, exclusiveBridge, exclusiveBatch);
        var exclusiveProof = new LegacySharedProjectJoin(exclusiveBatch[0].Attempt.BatchId, ProjectReference(exclusive[0]));
        Deny("exclusive target", () => authority.JoinLegacySharedBatch(exclusiveOwner.Binding, exclusiveBridge, Batch(exclusiveProject), exclusiveProof));
        Deny("exclusive catalog", () => authority.RegisterLegacyBatchCatalog(exclusiveOwner.Binding, exclusiveBridge, exclusiveBatch,
            [new(exclusiveBatch[0].Attempt.BatchId, Batch(exclusiveProject))]));
        for (var index = 0; index < 9; index++) authority.HoldResources(foreign.Binding, Guid.NewGuid().ToString("D"), true, null);
        Deny("capacity", () => Join(third, proof), "ResourceBusy");
        var drainCoordinator = NewDirectory(directory, "drain-coordinator");
        using var drainingAuthority = HostAuthority.Open(drainCoordinator, ContractRegistry.Load(schemas), "0.1.0-alpha.1");
        var drainOwner = drainingAuthority.ClaimRoot(NewDirectory(directory, "drain-root"));
        var drainBridge = Guid.NewGuid();
        var drainProject = Project(directory, "drain-project");
        var drainPrimary = Batch(drainProject); var drainJoined = Batch(drainProject); var drainPending = Batch(drainProject);
        drainingAuthority.RegisterLegacyBatchCatalog(drainOwner.Binding, drainBridge, drainPrimary,
            [new(drainPrimary[0].Attempt.BatchId, drainJoined), new(drainPrimary[0].Attempt.BatchId, drainPending)]);
        var drainHeld = drainingAuthority.HoldLegacyBatch(drainOwner.Binding, drainBridge, drainPrimary);
        var drainProof = new LegacySharedProjectJoin(drainPrimary[0].Attempt.BatchId, ProjectReference(drainHeld[0]));
        _ = drainingAuthority.JoinLegacySharedBatch(drainOwner.Binding, drainBridge, drainJoined, drainProof);
        drainingAuthority.BeginRootDrain(drainOwner.Binding);
        var drainRecord = Path.Combine(drainCoordinator, ".chipdeck-authority.json");
        var drained = File.ReadAllBytes(drainRecord);
        Expect(() => drainingAuthority.JoinLegacySharedBatch(drainOwner.Binding, drainBridge, drainPending, drainProof), "OwnerRecoveryRequired", "ResourceBusy");
        _ = drainingAuthority.JoinLegacySharedBatch(drainOwner.Binding, drainBridge, drainJoined.Reverse().ToArray(), drainProof);
        Unchanged(drained, drainRecord, "New join or committed replay after drain changed occupancy.");
        Require(authority.QueryLegacyAttempt(owner.Binding, bridge, Key(second[0].Attempt)).DurablePhase == "held",
            "Drain lost a committed joining reservation.");
        evidence["deniedUnchanged"] = refused;
        evidence["sharedReference"] = proof;
        evidence["distinctSlots"] = 4;
        evidence["capacityBeforeJoin"] = 15;
        evidence["drainSlotsOccupied"] = 4;
        evidence["drainRefusedNewJoinAndReplayedCommittedUnchanged"] = true;

        LegacyAttemptLaunch[] Batch(string cwd)
        {
            var batchId = Guid.NewGuid();
            return Enumerable.Range(0, 2).Select(index => new LegacyAttemptLaunch(new LaunchItem(Guid.NewGuid(), batchId, index + 1,
                "authority join member", cwd, PhysicalDirectory.Workspace(cwd), true,
                new(node, ["-e", "setInterval(()=>{},1000)"], "exe"), 0, PlanningBytes: 0, ResourceMode: ResourcePolicy.UnlimitedMode), executableDigest)).ToArray();
        }
        LegacyAttemptSnapshot[] Join(LegacyAttemptLaunch[] batch, LegacySharedProjectJoin join) =>
            authority.JoinLegacySharedBatch(owner.Binding, bridge, batch, join);
        void Deny(string name, Action action, params string[] expected)
        {
            var before = File.ReadAllBytes(record);
            Expect(action, expected.Length == 0 ? ["OperationConflict", "InvalidInput", "ResourceBusy", "EvidenceIncomplete"] : expected);
            Unchanged(before, record, name + " changed original bytes.");
            refused.Add(name);
        }
    }

    internal static void RunMonitor(string scratch, string schemas, string worker, string node, string scenario,
        Dictionary<string, object?> evidence) => RunMonitorAsync(scratch, schemas, worker, node, scenario, evidence).GetAwaiter().GetResult();

    private static async Task RunMonitorAsync(string scratch, string schemas, string worker, string node, string scenario,
        Dictionary<string, object?> evidence)
    {
        var directory = NewDirectory(scratch, "shared-join-monitor-" + scenario);
        var coordinator = NewDirectory(directory, "coordinator");
        var dataRoot = NewDirectory(directory, "data");
        var project = Project(directory, "project");
        var nestedProject = Directory.CreateDirectory(Path.Combine(project, "nested")).FullName;
        var ledgerPath = Path.Combine(dataRoot, "control.json");
        var sentinel = Path.Combine(dataRoot, "retained.txt");
        var script = Path.Combine(directory, "agent.cjs");
        File.WriteAllText(script, "const fs=require('node:fs'),cp=require('node:child_process');fs.appendFileSync(process.argv[2],'once\\n');" +
            "const child=cp.spawn(process.execPath,['-e','setInterval(()=>{},1000)'],{stdio:'ignore'});" +
            "fs.writeFileSync(process.argv[3]+'.pending',String(child.pid));fs.renameSync(process.argv[3]+'.pending',process.argv[3]);setInterval(()=>{},1000);");
        var counters = Enumerable.Range(0, 8).Select(index => Path.Combine(directory, "counter-" + index)).ToArray();
        var descendants = Enumerable.Range(0, 8).Select(index => Path.Combine(directory, "child-" + index)).ToArray();
        var batchIds = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
        var plans = Enumerable.Range(0, 8).Select(index => new LaunchItem(Guid.NewGuid(), batchIds[index / 2], index % 2 + 1,
            "explicit joined member " + index, index >= 4 ? nestedProject : project, PhysicalDirectory.Workspace(index >= 4 ? nestedProject : project), true,
            new(node, [script, counters[index], descendants[index]], "exe"), 0, PlanningBytes: 0, ResourceMode: ResourcePolicy.UnlimitedMode)
            { AgentId = "chipdeck" }).ToArray();
        var nodeDigest = Hash(node);
        var dropped = 0;
        var dropArmed = false;
        var launch = new LegacyBridgeLaunch(worker, Hash(worker), plans[0], nodeDigest, new Dictionary<string, string>())
        {
            Batch = Launches(0),
            SharedBatches = [new(batchIds[0], Launches(1)), new(batchIds[0], Launches(2)), new(batchIds[0], Launches(3))],
            DropHostReply = (request, _) => Task.FromResult(scenario == "fresh" && Volatile.Read(ref dropArmed) &&
                request.Name == "legacy.joinSharedBatch" && request.Plans?.Any(plan => plan.Id == plans[2].Id) == true &&
                Interlocked.Increment(ref dropped) == 1)
        };
        using var authority = HostAuthority.Open(coordinator, ContractRegistry.Load(schemas), "0.1.0-alpha.1");
        Process? originalMonitor = null;
        Task<string>? originalOutput = null, originalError = null;
        byte[]? historyBytes = null;
        Guid? fence = null;
        Job? originalRootJob = null;
        var parents = new Dictionary<int, Process>();
        var children = new Dictionary<int, Process>();
        var jobs = new Dictionary<int, Job>();
        LegacyMonitorSession? session = null;
        try
        {
            if (scenario == "enrolled")
            {
                File.WriteAllText(sentinel, "保留原历史与用户数据");
                var start = new ProcessStartInfo(worker) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                    RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = dataRoot };
                start.ArgumentList.Add("monitor"); start.Environment["AGENT_LAUNCHER_TEST_ROOT"] = dataRoot;
                start.Environment["AGENT_LAUNCHER_FAKE_SAMPLE"] = "1";
                originalMonitor = Process.Start(start) ?? throw new IOException("Missing original Monitor.");
                _ = originalMonitor.Handle;
                originalOutput = originalMonitor.StandardOutput.ReadToEndAsync(); originalError = originalMonitor.StandardError.ReadToEndAsync();
                var originalPeer = NativeIdentity.Inspect(originalMonitor.Id);
                var status = await Exchange(dataRoot, originalPeer, new("status", Guid.NewGuid()));
                Require(status.Ok && status.Epoch is not null, "Original Monitor did not start.");
                // The original Monitor creates the root Job but only launched children join it; custody is proven by the
                // retained handle still accepting the replacement Monitor and its processes after the original exits.
                originalRootJob = new Job(@"Local\AgentLauncher-" + ApplicationDataDirectory.IpcScope(originalPeer.UserSid, dataRoot) + "-cpu", openOnly: true);
                var history = plans[0] with { Id = Guid.NewGuid(), BatchId = Guid.NewGuid(), Name = "revoked original history" };
                Require((await Exchange(dataRoot, originalPeer, new("reserve", Guid.NewGuid(), Items: [history]))).Ok, "Could not reserve original history.");
                Require((await Exchange(dataRoot, originalPeer, new("stop-local", Guid.NewGuid(), Attempt: history.Id, Epoch: status.Epoch,
                    Digest: LaunchPlanDigest.Compute(history)))).Ok, "Could not revoke original history.");
                using var rootLease = DirectoryLease.Open(dataRoot);
                var target = new LegacyDrainTarget(dataRoot, rootLease.IdentityKey, originalPeer, Guid.NewGuid(), status.Epoch!);
                await LegacyDrainClient.FenceAsync(target); fence = target.FenceId;
                historyBytes = JsonSerializer.SerializeToUtf8Bytes(ReadLedger().Entries, Store.Json);
                session = await LegacyMonitorSession.StartDrainedAsync(authority, target, launch);
                Require(originalMonitor.WaitForExit(2000), "Original Monitor did not retire.");
            }
            else session = await LegacyMonitorSession.StartFreshAsync(authority, dataRoot, launch);
            Require(session.Attempts.Length == 8, "The bridge catalog did not include all four batches.");
            var marker = LegacyAdmissionJson.Read<LegacyBridgeMarker>(File.ReadAllBytes(Path.Combine(dataRoot, LegacyAdmissionBootstrap.MarkerFile)));
            Require(marker.ProtocolVersion == (scenario == "enrolled" ? 6 : 5) && marker.SharedBatches?.Length == 3,
                "The bootstrap did not retain the complete explicit sharing catalog.");
            if (originalRootJob is not null) Require(originalRootJob.Members().Contains(session.Monitor.Identity.Pid), "New Monitor lost the retained original Job.");
            Require((await Send(new("reserve", Guid.NewGuid(), Items: plans[..2]))).Ok, "Primary reservation failed.");
            var proof = new LegacySharedProjectJoin(batchIds[0], ProjectReference(Query(0)));
            await Start(0, true); await Start(1, true);
            var record = Path.Combine(coordinator, ".chipdeck-authority.json");
            var denied = new List<string>();
            await Deny("missing join", new("reserve", Guid.NewGuid(), Items: plans[2..4]));
            await Deny("partial set", new("reserve", Guid.NewGuid(), Items: [plans[2]], SharedProjectJoin: proof));
            await Deny("changed set", new("reserve", Guid.NewGuid(), Items: [plans[2], plans[3] with { Name = "changed" }], SharedProjectJoin: proof));
            await Deny("stale token", new("reserve", Guid.NewGuid(), Items: plans[2..4], SharedProjectJoin:
                proof with { Project = proof.Project with { FencingToken = proof.Project.FencingToken + 1 } }));
            await Deny("wrong holder", new("reserve", Guid.NewGuid(), Items: plans[2..4], SharedProjectJoin: proof with { HolderBatchId = batchIds[1] }));
            await Deny("extraneous proof", Control("query", 0) with { SharedProjectJoin = proof });
            var joinRequest = new Request("reserve", Guid.NewGuid(), Items: plans[2..4], SharedProjectJoin: proof);
            if (scenario == "ledger-failure")
            {
                var before = File.ReadAllBytes(ledgerPath);
                using (File.Open(ledgerPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    Require(!(await Send(joinRequest)).Ok, "Locked old ledger reported join success.");
                    Unchanged(before, ledgerPath, "Failed join publication changed old ledger.");
                    Require(Query(2) is { DurablePhase: "held", Process: null } && Query(3) is { DurablePhase: "held", Process: null },
                        "Failed projection lost part of the committed join.");
                    Require(!(await Send(Control("begin", 2))).Ok && !(await Send(Control("resume", 3))).Ok,
                        "Pending full projection allowed execution.");
                    Require(!File.Exists(counters[2]) && !File.Exists(counters[3]), "Failed projection executed joined members.");
                }
                evidence["completeJoinRetainedAfterLedgerFailure"] = true;
            }
            else
            {
                dropArmed = scenario == "fresh";
                var reply = await Send(joinRequest);
                Require(scenario == "fresh" ? !reply.Ok : reply.Ok, "Join reply did not match committed reply-loss scenario: " + reply.Message);
                if (scenario == "fresh") Require(Query(2).DurablePhase == "held" && Query(3).DurablePhase == "held", "Lost join reply lost original reservation.");
            }
            var committedJoin = File.ReadAllBytes(record);
            var replay = await Send(joinRequest with { RequestId = Guid.NewGuid(), Items = plans[2..4].Reverse().ToArray() });
            Require(replay.Ok, "Exact join replay did not reconcile projection: " + replay.Message);
            Unchanged(committedJoin, record, "Join replay acquired resources twice.");
            Require((await Send(new("reserve", Guid.NewGuid(), Items: plans[..2].Reverse().ToArray()))).Ok, "Primary replay failed after join.");
            Unchanged(committedJoin, record, "Primary replay changed joined claims.");
            await Stop(0); await Stop(1);
            Require(Query(2).DurablePhase == "held" && Query(3).DurablePhase == "held", "Original batch stop settled uncreated joined members.");
            var outsider = authority.ClaimRoot(NewDirectory(directory, "outsider"));
            Expect(() => authority.HoldResources(outsider.Binding, Guid.NewGuid().ToString("D"), true, project), "ResourceBusy");
            Require((await Send(new("reserve", Guid.NewGuid(), Items: plans[4..6], SharedProjectJoin: proof))).Ok,
                "A third batch could not join the still-held original project.");
            var all = Enumerable.Range(0, 6).Select(Query).ToArray();
            Require(all.All(snapshot => ProjectReference(snapshot) == proof.Project) && all.Select(SlotReference).Select(value => value.ClaimId).Distinct().Count() == 6,
                "Cross-batch claims lost project provenance or independent slots.");
            await Start(2, true); await Start(4, true); await Start(5, true);
            await Stop(2); await Stop(4); await Stop(5);
            Require(Query(3) is { DurablePhase: "held", Process: null }, "Last uncreated member lost its hold.");
            Expect(() => authority.HoldResources(outsider.Binding, Guid.NewGuid().ToString("D"), true, project), "ResourceBusy");
            await Start(3, false); await Stop(3);
            var reacquired = authority.HoldResources(outsider.Binding, Guid.NewGuid().ToString("D"), true, project);
            Require(reacquired.Single(claim => claim.ResourceKind == "project").FencingToken > proof.Project.FencingToken,
                "Final cross-batch stop did not allow a newer project owner.");
            var beforeStale = File.ReadAllBytes(record);
            Expect(() => authority.JoinLegacySharedBatch(session.Binding, session.BridgeId,
                Launches(3), proof), "OperationConflict", "ResourceBusy", "EvidenceIncomplete");
            Unchanged(beforeStale, record, "Released original token joined reacquired project.");
            await Deny("released original project", new("reserve", Guid.NewGuid(), Items: plans[6..8], SharedProjectJoin: proof));
            Require((await Send(joinRequest with { RequestId = Guid.NewGuid(), Items = plans[2..4].Reverse().ToArray() })).Ok,
                "Committed stopped join could not be replayed after project reacquisition.");
            Unchanged(beforeStale, record, "Stopped join replay changed released or newer resources.");
            if (historyBytes is not null)
            {
                var ledger = ReadLedger();
                Require(JsonSerializer.SerializeToUtf8Bytes(ledger.Entries.Where(entry => !plans.Any(plan => plan.Id == entry.Plan.Id)).ToArray(), Store.Json)
                    .AsSpan().SequenceEqual(historyBytes), "Cross-batch projection changed enrolled history.");
                Require(ledger.DispatchFenceId == fence && File.ReadAllText(sentinel) == "保留原历史与用户数据" &&
                    LegacyAdmissionJson.SharedBatchesEqual(ledger.HostEnrollment?.SharedBatches, marker.SharedBatches), "Enrollment catalog/history fence changed.");
                evidence["enrolledHistoryPreserved"] = true;
            }
            NativeIdentity.Verify(session.Monitor);
            var counts = counters.Select(path => File.Exists(path) ? File.ReadAllLines(path).Length : 0).ToArray();
            Require(counts.SequenceEqual(new[] { 1, 1, 1, 0, 1, 1, 0, 0 }), "Cross-batch execution duplicated or resumed a held member.");
            evidence["admittedBatches"] = 3; evidence["catalogBatches"] = 4; evidence["members"] = all; evidence["effectCounts"] = counts;
            evidence["deniedUnchanged"] = denied; evidence["droppedJoinReplies"] = scenario == "fresh" ? 1 : 0;
            evidence["lastUncreatedMemberHeldProject"] = true; evidence["reacquired"] = reacquired;

            LegacyAttemptSnapshot Query(int index) => authority.QueryLegacyAttempt(session.Binding, session.BridgeId, Key(plans[index]));
            Request Control(string operation, int index) => new(operation, Guid.NewGuid(), Attempt: plans[index].Id,
                Epoch: session.MonitorEpoch, Digest: LaunchPlanDigest.Compute(plans[index]));
            Task<Response> Send(Request request) => Exchange(dataRoot, session.Monitor, request);
            async Task Deny(string name, Request request)
            {
                var before = File.ReadAllBytes(record);
                Require(!(await Send(request)).Ok, "Unexpected acceptance: " + name);
                Unchanged(before, record, "Refused request changed authority: " + name); denied.Add(name);
            }
            async Task Start(int index, bool resume)
            {
                var created = await Send(Control("begin", index));
                Require(created.Ok && created.HostAttempt is { Process: not null, DurablePhase: "registered" }, "Could not create joined member: " + created.Message);
                var process = Process.GetProcessById(created.HostAttempt!.Process!.Pid); _ = process.Handle; parents.Add(index, process);
                var scope = ApplicationDataDirectory.IpcScope(session.Monitor.UserSid, dataRoot);
                var job = new Job(@"Local\AgentLauncher-" + scope + "-" + plans[index].Id.ToString("N"), openOnly: true); jobs.Add(index, job);
                using var rootJob = new Job(@"Local\AgentLauncher-" + scope + "-cpu", openOnly: true);
                Require(job.Members().Contains(process.Id) && rootJob.Members().Contains(process.Id) &&
                    jobs.Where(pair => pair.Key != index).All(pair => !pair.Value.Members().Contains(process.Id)), "Joined member Job ancestry was not independent.");
                if (originalRootJob is not null) Require(originalRootJob.Members().Contains(process.Id), "Joined member lost retained original Job custody.");
                Require(!File.Exists(counters[index]), "Joined member executed before resume.");
                if (!resume) return;
                Require((await Send(Control("resume", index))).Ok, "Joined member did not resume.");
                await Until(() => File.Exists(descendants[index]));
                var child = Process.GetProcessById(int.Parse(File.ReadAllText(descendants[index]))); _ = child.Handle; children.Add(index, child);
                Require(job.Members().Contains(child.Id), "Joined descendant escaped its original Job.");
                Require(!(await Send(Control("resume", index))).Ok && File.ReadAllLines(counters[index]).Length == 1, "Joined member resume was replayed.");
            }
            async Task Stop(int index)
            {
                var stopped = await Send(Control("stop-local", index));
                Require(stopped.Ok && stopped.HostAttempt is { DurablePhase: "stopped", JobEmpty: true } && parents[index].WaitForExit(2000) &&
                    jobs[index].Members().Length == 0 && (!children.TryGetValue(index, out var child) || child.WaitForExit(2000)),
                    "Cross-batch stop did not drain its original tree: " + stopped.Message);
                foreach (var sibling in parents.Where(pair => pair.Key != index && Query(pair.Key).DurablePhase != "stopped"))
                    Require(!sibling.Value.HasExited, "Cross-batch stop terminated another member.");
            }
        }
        finally
        {
            try { session?.Dispose(); }
            finally
            {
                foreach (var job in jobs.Values) job.Dispose();
                foreach (var child in children.Values) child.Dispose();
                foreach (var parent in parents.Values) parent.Dispose();
                originalRootJob?.Dispose();
                if (originalMonitor is not null)
                {
                    if (!originalMonitor.HasExited) originalMonitor.Kill();
                    Require(originalMonitor.WaitForExit(5000), "Original test Monitor did not exit.");
                    File.WriteAllText(Path.Combine(directory, "original.stdout.log"), await originalOutput!);
                    File.WriteAllText(Path.Combine(directory, "original.stderr.log"), await originalError!);
                    originalMonitor.Dispose();
                }
            }
        }
        LegacyAttemptLaunch[] Launches(int batch) => plans[(batch * 2)..(batch * 2 + 2)].Select(plan => new LegacyAttemptLaunch(plan, nodeDigest)).ToArray();
        Ledger ReadLedger() => JsonSerializer.Deserialize<Ledger>(File.ReadAllBytes(ledgerPath), Store.Json) ?? throw new IOException("Missing old ledger.");
    }

    private static async Task<Response> Exchange(string root, ProcessEvidence peer, Request request)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var pipe = new NamedPipeClientStream(".", "AgentLauncher-" + ApplicationDataDirectory.IpcScope(peer.UserSid, root),
            PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(deadline.Token);
        Require(NativeIdentity.PipePeer(pipe, false) == peer, "Cross-batch test connected to the wrong Monitor.");
        await AuthorityPipeFrame.WriteAsync(pipe, JsonSerializer.SerializeToUtf8Bytes(request), deadline.Token);
        return await Ipc.ReadResponseAsync(pipe, deadline.Token);
    }
    private static LegacyAttemptKey Key(LaunchItem plan) => new(plan.Id, LaunchPlanDigest.Compute(plan));
    private static LegacyResourceReference ProjectReference(LegacyAttemptSnapshot snapshot) => snapshot.Resources.Single(resource => resource.ResourceKind == "project");
    private static LegacyResourceReference SlotReference(LegacyAttemptSnapshot snapshot) => snapshot.Resources.Single(resource => resource.ResourceKind == "agent-slot");
    private static string Hash(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
    private static string NewDirectory(string root, string name) => Directory.CreateDirectory(Path.Combine(root, name + "-" + Guid.NewGuid().ToString("N"))).FullName;
    private static string Project(string root, string name)
    {
        var path = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        Directory.CreateDirectory(Path.Combine(path, ".git")); return path;
    }
    private static void Unchanged(byte[] before, string path, string message) => Require(File.ReadAllBytes(path).AsSpan().SequenceEqual(before), message);
    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private static void Expect(Action action, params string[] codes)
    {
        try { action(); }
        catch (ContractError error) when (codes.Contains(error.Code, StringComparer.Ordinal)) { return; }
        throw new InvalidOperationException("Expected refusal: " + string.Join('/', codes));
    }
    private static async Task Until(Func<bool> completed)
    {
        var started = Stopwatch.StartNew();
        while (!completed())
        {
            if (started.Elapsed > TimeSpan.FromSeconds(6)) throw new TimeoutException("Cross-batch process did not publish evidence.");
            await Task.Delay(20);
        }
    }
}
