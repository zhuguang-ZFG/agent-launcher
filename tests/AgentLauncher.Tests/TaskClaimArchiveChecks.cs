using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class TaskClaimArchiveChecks
{
    public static void Run(Action<string, Action> test, string temp)
    {
        test("UX12 claim schema 5 requires an explicit archive head and keeps schema 3 claims mandatory", () =>
        {
            var current = LedgerMigration.Accept(JsonSerializer.Deserialize<Ledger>("{\"SchemaVersion\":5,\"TaskClaims\":[],\"TaskClaimArchive\":null}")!);
            Assert(current.SchemaVersion == LedgerMigration.CurrentSchemaVersion, "explicit empty archive did not migrate");
            Reject(() => LedgerMigration.Accept(JsonSerializer.Deserialize<Ledger>("{\"SchemaVersion\":5,\"TaskClaims\":[]}")!));
            Reject(() => LedgerMigration.Accept(JsonSerializer.Deserialize<Ledger>("{\"SchemaVersion\":4}")!));
            Assert(LedgerMigration.Accept(JsonSerializer.Deserialize<Ledger>("{\"SchemaVersion\":2}")!).TaskClaims.Count == 0, "legacy empty claims rejected");
        });
        test("UX12 more than 1200 claims survive restart with bounded hot state and live occupancy", () =>
        {
            var root = Path.Combine(temp, "claims-long-use"); var archive = Archive(root); var ledger = FullLedger();
            var first = ledger.TaskClaims[1]; var active = ledger.Entries.Single(); var path = Path.Combine(root, "control.json");
            for (var i = 0; i < 205; i++) Commit(archive, ledger, new(Guid.NewGuid(), Guid.NewGuid()), () => Store.Save(path, ledger));
            Assert(ledger.TaskClaims.Count <= LedgerMigration.MaxTaskClaims && ledger.Entries.Single() == active && active.State == "Running", "capacity migration changed active authority");
            Assert(ledger.TaskClaims.Any(claim => claim.AttemptId == active.Plan.Id), "active claim was unnecessarily archived");
            ledger = LedgerMigration.Accept(Store.Read<Ledger>(path)!); archive = Archive(root);
            Assert(Find(archive, "FindByEntry", ledger, first.EntryId) == first && Find(archive, "FindByAttempt", ledger, first.AttemptId) == first, "restart lost archived exact-once identities");
            Assert(Directory.GetFiles(Path.Combine(root, "claim-history"), "*.json").All(file => new FileInfo(file).Length <= 128 * 1024), "segment exceeded its bounded read size");
            Assert(JsonSerializer.SerializeToUtf8Bytes(ledger, Store.Json).Length < 200000, "hot ledger grows with lifetime claims");
        });
        test("UX12 claim publication is durable before head and failed ledger save rolls back", () =>
        {
            var root = Path.Combine(temp, "claims-publication"); var archive = Archive(root); var ledger = FullLedger();
            var before = JsonSerializer.Serialize(ledger, Store.Json); var path = Path.Combine(root, "control.json"); Store.Save(path, ledger);
            var claim = new TaskReservationClaim(Guid.NewGuid(), Guid.NewGuid());
            var prepared = Invoke(archive, "PrepareReservation", ledger, claim)!;
            Assert(JsonSerializer.Serialize(ledger, Store.Json) == before, "preparing segment published authority too early");
            Assert(Directory.GetFiles(Path.Combine(root, "claim-history"), "*.json").Length > 0, "segment was not durable before head publication");
            Reject(() => Invoke(prepared, "Commit", (Action)(() => throw new IOException("injected ledger save failure"))));
            Assert(JsonSerializer.Serialize(ledger, Store.Json) == before && JsonSerializer.Serialize(Store.Read<Ledger>(path), Store.Json) == before, "failed save altered retained authority");
            Assert(Find(archive, "FindByEntry", ledger, claim.EntryId) is null, "orphan segment became authority");
            Commit(archive, ledger, claim, () => Store.Save(path, ledger));
            Assert(Find(Archive(root), "FindByEntry", Store.Read<Ledger>(path)!, claim.EntryId) == claim, "new head did not survive restart");
        });
        test("UX12 missing or damaged archived claim fails even for a hot lookup", () =>
        {
            foreach (var damage in new[] { "missing", "hash", "oversized" })
            {
                var root = Path.Combine(temp, "claims-" + damage); var archive = Archive(root); var ledger = FullLedger();
                var next = new TaskReservationClaim(Guid.NewGuid(), Guid.NewGuid()); Commit(archive, ledger, next, () => { });
                var segment = Directory.GetFiles(Path.Combine(root, "claim-history"), "*.json").Single();
                if (damage == "missing") File.Delete(segment);
                else if (damage == "hash") File.AppendAllText(segment, " ");
                else File.WriteAllBytes(segment, new byte[128 * 1024 + 1]);
                Reject(() => Find(archive, "FindByEntry", ledger, next.EntryId));
                Reject(() => Invoke(archive, "PrepareReservation", ledger, new TaskReservationClaim(Guid.NewGuid(), Guid.NewGuid())));
            }
        });
        test("UX12 archived entry and attempt identities cannot be reused or reversed", () =>
        {
            var archive = Archive(Path.Combine(temp, "claims-reuse")); var ledger = FullLedger(); var old = ledger.TaskClaims[1];
            Commit(archive, ledger, new(Guid.NewGuid(), Guid.NewGuid()), () => { });
            Reject(() => Invoke(archive, "PrepareReservation", ledger, new TaskReservationClaim(old.EntryId, Guid.NewGuid())));
            Reject(() => Invoke(archive, "PrepareReservation", ledger, new TaskReservationClaim(Guid.NewGuid(), old.AttemptId)));
            Reject(() => Invoke(archive, "PrepareReservation", ledger, old));
        });
        test("UX12 claim archives with no ledger refuse fresh authority while valid ledger ignores orphans", () =>
        {
            var root = Path.Combine(temp, "claims-lost-ledger"); var archive = Archive(root); var ledger = FullLedger();
            Commit(archive, ledger, new(Guid.NewGuid(), Guid.NewGuid()), () => { });
            Reject(() => Invoke(archive, "RequireLedger", false));
            Invoke(archive, "RequireLedger", true);
            Assert(Find(archive, "FindByEntry", new Ledger(), Guid.NewGuid()) is null, "orphan files were adopted by a valid empty ledger");
        });
        test("UX12 complete chain validation rejects cross-segment duplicate identities and invalid counts", () =>
        {
            foreach (var damage in new[] { "entry", "attempt", "count", "cycle" })
            {
                var root = Path.Combine(temp, "claims-chain-" + damage); var archive = Archive(root); Directory.CreateDirectory(Path.Combine(root, "claim-history"));
                var old = new TaskReservationClaim(Guid.NewGuid(), Guid.NewGuid());
                object Head(object segment, long count)
                {
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(segment, Store.Json); var hash = Convert.ToHexString(SHA256.HashData(bytes));
                    File.WriteAllBytes(Path.Combine(root, "claim-history", hash + ".json"), bytes); return new { Hash = hash, Count = count };
                }
                var previous = Head(new { SchemaVersion = 1, Previous = (object?)null, Count = 1L, Claims = new[] { old } }, 1);
                var priorLedger = JsonSerializer.Deserialize<Ledger>(JsonSerializer.Serialize(new { SchemaVersion = 5, TaskClaims = Array.Empty<TaskReservationClaim>(), TaskClaimArchive = previous }, Store.Json), Store.Json)!;
                Assert(Find(archive, "FindByEntry", priorLedger, old.EntryId) == old, "valid archive tail was not readable");
                var next = new TaskReservationClaim(damage == "entry" ? old.EntryId : Guid.NewGuid(), damage == "attempt" ? old.AttemptId : Guid.NewGuid());
                var head = Head(new { SchemaVersion = 1, Previous = previous, Count = damage == "count" ? 3L : 2L, Claims = new[] { next } }, damage == "cycle" ? 1 : 2);
                var ledger = JsonSerializer.Deserialize<Ledger>(JsonSerializer.Serialize(new { SchemaVersion = 5, TaskClaims = Array.Empty<TaskReservationClaim>(), TaskClaimArchive = head }, Store.Json), Store.Json)!;
                Reject(() => Find(archive, "FindByEntry", ledger, Guid.NewGuid()));
            }
        });
        test("UX12 10400 archived claims revalidate hashes without repeating lifetime duplicate comparisons", () =>
        {
            var root = Path.Combine(temp, "claims-long-history-performance"); var directory = Path.Combine(root, "claim-history"); Directory.CreateDirectory(directory);
            object? head = null; TaskReservationClaim? first = null; string? oldest = null;
            for (var index = 0; index < 52; index++)
            {
                var claims = Enumerable.Range(0, 200).Select(_ => new TaskReservationClaim(Guid.NewGuid(), Guid.NewGuid())).ToArray(); first ??= claims[0];
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new { SchemaVersion = 1, Previous = head, Count = (index + 1L) * 200, Claims = claims }, Store.Json);
                var hash = Convert.ToHexString(SHA256.HashData(bytes)); var path = Path.Combine(directory, hash + ".json"); File.WriteAllBytes(path, bytes); oldest ??= path;
                head = new { Hash = hash, Count = (index + 1L) * 200 };
            }
            var ledger = JsonSerializer.Deserialize<Ledger>(JsonSerializer.Serialize(new { SchemaVersion = 5, TaskClaims = Array.Empty<TaskReservationClaim>(), TaskClaimArchive = head }, Store.Json), Store.Json)!;
            var archive = Archive(root); var watch = Stopwatch.StartNew();
            Assert(Find(archive, "FindByEntry", ledger, first!.EntryId) == first, "long chain lost oldest identity"); var initialMs = watch.Elapsed.TotalMilliseconds;
            watch.Restart();
            for (var index = 0; index < 8; index++) Assert(Find(archive, "FindByAttempt", ledger, first.AttemptId) == first, "repeat lookup lost identity");
            var repeatMs = watch.Elapsed.TotalMilliseconds;
            File.WriteAllText(Path.Combine(root, "timing.json"), JsonSerializer.Serialize(new { Claims = 10400, Segments = 52, InitialMs = initialMs, EightLookupsMs = repeatMs }, Store.Json));
            Console.WriteLine($"CLAIM-TIMING 10400 claims / 52 segments: initial {initialMs:F1} ms; eight verified lookups {repeatMs:F1} ms");
            File.AppendAllText(oldest!, " ");
            Reject(() => Find(archive, "FindByEntry", ledger, first.EntryId));
        });
    }

    public static void RunWorker(Action<string, Action> test, string temp)
    {
#if INTEGRATION_TESTS
        TestIsolation.Require();
        var monitorType = Assembly.LoadFrom(Store.WorkerPath.Replace(".exe", ".dll", StringComparison.OrdinalIgnoreCase)).GetType("AgentLauncher.Worker.Monitor", true)!;
        IDisposable Monitor(Ledger ledger, string root)
        {
            Directory.CreateDirectory(root);
            var monitor = (IDisposable)Activator.CreateInstance(monitorType, true)!;
            Set(monitor, "ledger", ledger); Set(monitor, "ledgerPath", Path.Combine(root, "control.json"));
            Set(monitor, "sample", new MemorySnapshot(16 * ResourcePolicy.GiB, 12 * ResourcePolicy.GiB, 32 * ResourcePolicy.GiB, 24 * ResourcePolicy.GiB, 5, DateTimeOffset.UtcNow));
            return monitor;
        }
        test("UX12 Worker replay and generic reserve retain archived claim authority after restart", () =>
        {
            var root = Path.Combine(temp, "claims-worker-replay"); var ledger = FullLedger(); var old = ledger.TaskClaims[1];
            Commit(Archive(root), ledger, new(Guid.NewGuid(), Guid.NewGuid()), () => Store.Save(Path.Combine(root, "control.json"), ledger));
            ledger = Store.Read<Ledger>(Path.Combine(root, "control.json"))!;
            using var monitor = Monitor(ledger, root);
            var plan = ledger.Entries.Single().Plan with { Id = old.AttemptId };
            foreach (var attempt in new[] { old.AttemptId, Guid.NewGuid() })
            {
                var replay = plan with { Id = attempt }; var request = new Request("reserve-task", Guid.NewGuid(), [replay], TaskEntryId: old.EntryId);
                Reject(() => Invoke(monitor, "ReplayTaskClaim", request, new[] { replay }));
            }
            var message = "";
            try { Invoke(monitor, "HandleRequest", new Request("reserve", Guid.NewGuid(), [plan])); }
            catch (IOException error) { message = error.Message; }
            Assert(message.Contains("领取"), "generic reservation did not consult archived AttemptId ownership: " + message);
            Assert(ledger.Entries.Count == 1 && ledger.Entries[0].State == "Running", "replay changed live occupancy");
        });
        test("UX12 Worker enforces task attempt capacity before reserving authority", () =>
        {
            var root = Path.Combine(temp, "claims-worker-task-capacity"); Directory.CreateDirectory(root);
            var command = new CommandSpec(Environment.ProcessPath!, [], "exe"); var book = new TaskBook();
            var task = TaskBookOps.Create(book, "capacity", root, "chipdeck", new AgentProfile(), "", [], "shared", null, 0);
            var queued = TaskBookOps.Enqueue(book, task.Id, command, AgentProbe.Fingerprint(command));
            queued.Resource.Mode = "practical"; // Retained capped queue fixture, independent of new-launch defaults.
            for (var i = 0; i < TaskSchema.MaxAttempts; i++) book.Attempts.Add(new() { TaskId = task.Id, TaskRevision = task.Revision, AttemptId = Guid.NewGuid(), BatchId = Guid.NewGuid(), State = "Failed", At = DateTimeOffset.UtcNow, WorkspaceKey = "capacity", ProgramFingerprint = queued.ProgramFingerprint });
            Store.Save(Store.FilePath("tasks.json"), book); var before = File.ReadAllBytes(Store.FilePath("tasks.json"));
            var ledger = new Ledger(); using var monitor = Monitor(ledger, root);
            var plan = new LaunchItem(Guid.NewGuid(), Guid.NewGuid(), 1, task.Name, root, PhysicalDirectory.Workspace(root), true, command, ResourcePolicy.AgentBudget, SourceSlotId: task.Id, AgentId: "chipdeck");
            var policy = ResourcePolicy.SnapshotFor(queued.Resource, 16 * ResourcePolicy.GiB, 32 * ResourcePolicy.GiB);
            var request = new Request("reserve-task", Guid.NewGuid(), [plan], TaskEntryId: queued.Id, Policy: policy, PolicyHash: ResourcePolicy.PolicyHash(policy), PlanDigest: ResourcePolicy.PlanDigest([plan]));
            var message = "";
            try { Invoke(monitor, "BindTaskAuthority", request, new[] { plan }); }
            catch (InvalidDataException error) { message = error.Message; }
            Assert(message == TaskBookOps.AttemptCapacityMessage, "Worker did not enforce authoritative attempt capacity: " + message);
            Assert(ledger.Entries.Count == 0 && ledger.TaskClaims.Count == 0 && before.SequenceEqual(File.ReadAllBytes(Store.FilePath("tasks.json"))), "capacity refusal changed authority");
            Store.Save(Store.FilePath("tasks.json"), new TaskBook());
        });
        test("UX12 Worker crosses claim capacity atomically and disk failure preserves the original reservation authority", () =>
        {
            var root = Path.Combine(temp, "claims-worker-publication"); var cwd = Path.Combine(root, "new"); var activePath = Path.Combine(root, "active");
            Directory.CreateDirectory(cwd); Directory.CreateDirectory(activePath);
            var command = new CommandSpec(Environment.ProcessPath!, [], "exe"); var book = new TaskBook();
            var task = TaskBookOps.Create(book, "claim publication", cwd, "chipdeck", new AgentProfile(), "", [], "shared", null, 0);
            var queued = TaskBookOps.Enqueue(book, task.Id, command, AgentProbe.Fingerprint(command));
            queued.Resource.Mode = "practical"; // Match the retained capped plan used to exercise publication/replay.
            Store.Save(Store.FilePath("tasks.json"), book);
            var ledger = FullLedger(); var active = ledger.Entries.Single();
            active.Plan = active.Plan with { Cwd = activePath, Workspace = PhysicalDirectory.Workspace(activePath), Command = command }; active.Digest = Store.Digest(active.Plan);
            var first = ledger.TaskClaims[1]; var path = Path.Combine(root, "control.json"); Store.Save(path, ledger);
            using var monitor = Monitor(ledger, root);
            Set(monitor, "configurationPath", Path.Combine(root, "configuration.json"));
            Set(monitor, "sampleOverride", (Func<MemorySnapshot>)(() => new(16 * ResourcePolicy.GiB, 12 * ResourcePolicy.GiB, 32 * ResourcePolicy.GiB, 24 * ResourcePolicy.GiB, 5, DateTimeOffset.UtcNow)));
            var plan = new LaunchItem(Guid.NewGuid(), Guid.NewGuid(), 1, task.Name, cwd, PhysicalDirectory.Workspace(cwd), true, command, ResourcePolicy.AgentBudget, SourceSlotId: task.Id, AgentId: "chipdeck");
            var policy = ResourcePolicy.SnapshotFor(queued.Resource, 16 * ResourcePolicy.GiB, 32 * ResourcePolicy.GiB);
            var request = new Request("reserve-task", Guid.NewGuid(), [plan], TaskEntryId: queued.Id, Policy: policy, PolicyHash: ResourcePolicy.PolicyHash(policy), PlanDigest: ResourcePolicy.PlanDigest([plan]));
            var bytes = File.ReadAllBytes(path); var before = JsonSerializer.Serialize(ledger, Store.Json);
            using (var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                Reject(() => Invoke(monitor, "HandleRequest", request));
            Assert(JsonSerializer.Serialize(ledger, Store.Json) == before && bytes.SequenceEqual(File.ReadAllBytes(path)), "disk failure dropped hot claims or published the new reservation");
            var accepted = (Response)Invoke(monitor, "HandleRequest", request)!;
            Assert(accepted.Ok && ledger.TaskClaims.Count < LedgerMigration.MaxTaskClaims && ledger.Entries.Count == 2 && active.State == "Running", "reservation did not cross the old lifetime cap");
            Assert(Find(Archive(root), "FindByEntry", ledger, first.EntryId) == first, "reservation lost the archived claim");
            using var restarted = Monitor(Store.Read<Ledger>(path)!, root);
            var replay = (Response)Invoke(restarted, "HandleRequest", request)!;
            Assert(replay.Ok && replay.Entries is [var original] && original.Plan.Id == plan.Id, "exact replay after restart created another attempt");
            queued.Id = first.EntryId;
            var taskPath = Store.FilePath("tasks.json"); Store.Save(taskPath, book);
            var snapshotFingerprint = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(taskPath)));
            var taskStore = new TaskStore(taskPath); var afterRemoval = taskStore.Update(book.Revision, saved => saved.Queue.Clear());
            var restored = taskStore.RestoreSnapshot(snapshotFingerprint, afterRemoval.Revision);
            Assert(restored.Queue.Single().Id == first.EntryId, "old task snapshot fixture did not restore queue intent");
            var oldIntent = plan with { Id = Guid.NewGuid() };
            Reject(() => Invoke(restarted, "HandleRequest", request with { Items = [oldIntent], TaskEntryId = first.EntryId, PlanDigest = ResourcePolicy.PlanDigest([oldIntent]) }));
            Store.Save(Store.FilePath("tasks.json"), new TaskBook());
        });
        test("UX12 Worker refuses missing ledger with archive segments and recovery sees archived unknown claims", () =>
        {
            var root = Path.Combine(temp, "claims-worker-lost"); var ledger = FullLedger(); var old = ledger.TaskClaims[1];
            Commit(Archive(root), ledger, new(Guid.NewGuid(), Guid.NewGuid()), () => { });
            using var monitor = Monitor(new Ledger(), root); Invoke(monitor, "LoadLedger");
            Assert((bool)monitorType.GetField("ledgerBroken", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(monitor)!, "archive-only state was treated as fresh");
            var recoveryLedger = FullLedger(); old = recoveryLedger.TaskClaims[1];
            Commit(Archive(Store.Root), recoveryLedger, new(Guid.NewGuid(), Guid.NewGuid()), () => Store.Save(Store.FilePath("control.json"), recoveryLedger));
            var recovery = TaskRecoveryReader.Inspect(Guid.NewGuid(), old.EntryId);
            Assert(recovery.Claim == old && !recovery.CanReplaceIntent, "archived unknown claim became replaceable queue intent");
            var taskBook = new TaskBook(); var task = TaskBookOps.Create(taskBook, "archived intent", root, "chipdeck", new AgentProfile(), "", [], "shared", null, 0);
            var queued = TaskBookOps.Enqueue(taskBook, task.Id, new CommandSpec(Environment.ProcessPath!, [], "exe"), new string('A', 64)); queued.Id = old.EntryId;
            Store.Save(Store.FilePath("tasks.json"), taskBook);
            var history = TaskHistoryReader.Load(new TaskStore(Store.FilePath("tasks.json")), null);
            Assert(history.Items.Length <= 501 && history.Notice.Contains("未展开"), "claim-only history was not bounded or hid truncation");
            var selectedHistory = TaskHistoryReader.Load(new TaskStore(Store.FilePath("tasks.json")), task.Id);
            Assert(selectedHistory.Items.Any(item => item.AttemptId == old.AttemptId), "selected task lost its archived queue intent behind the global display limit");
        });
#endif
    }

    private static Ledger FullLedger()
    {
        var claims = Enumerable.Range(0, LedgerMigration.MaxTaskClaims).Select(_ => new TaskReservationClaim(Guid.NewGuid(), Guid.NewGuid())).ToList();
        var plan = new LaunchItem(claims[0].AttemptId, Guid.NewGuid(), 1, "active", "C:\\", new("C:\\", "active-workspace"), false, new("fixture.exe", [], "exe"), ResourcePolicy.AgentBudget);
        return new Ledger { TaskClaims = claims, Entries = [new() { Plan = plan, Digest = Store.Digest(plan), State = "Running" }] };
    }
    private static object Archive(string root)
    {
        var type = typeof(Store).Assembly.GetType("AgentLauncher.Windows.TaskClaimArchive");
        Assert(type is not null, "immutable task claim archive service is missing");
        return Activator.CreateInstance(type!, root)!;
    }
    private static TaskReservationClaim? Find(object archive, string method, Ledger ledger, Guid id) => (TaskReservationClaim?)Invoke(archive, method, ledger, id);
    private static void Commit(object archive, Ledger ledger, TaskReservationClaim claim, Action save) => Invoke(Invoke(archive, "PrepareReservation", ledger, claim)!, "Commit", save);
    private static object? Invoke(object instance, string name, params object[] args)
    {
        try { return (instance.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) ?? throw new Exception("Missing claim archive operation: " + name)).Invoke(instance, args); }
        catch (TargetInvocationException error) when (error.InnerException is not null) { ExceptionDispatchInfo.Capture(error.InnerException).Throw(); throw; }
    }
    private static void Set(object instance, string field, object value) => instance.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(instance, value);
    private static void Reject(Action action)
    {
        try { action(); } catch (Exception error) when (error is IOException or InvalidDataException or JsonException) { return; }
        throw new Exception("unsafe claim authority was accepted");
    }
    private static void Assert(bool value, string message) { if (!value) throw new Exception(message); }
}
