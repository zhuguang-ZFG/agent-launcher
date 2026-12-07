using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class TaskDailyFixChecks
{
    public static void Run(Action<string, Action> test, string temp)
    {
        TaskStoreBoundsChecks.Run(test, temp);
        var command = new CommandSpec(Path.Combine(Environment.SystemDirectory, "cmd.exe"), [], "exe");
        var fingerprint = new string('A', 64);
        TaskCard Create(TaskBook book) => TaskBookOps.Create(book, "日常任务", temp, "chipdeck", new AgentProfile { Executable = command.Executable }, "", [], "isolated", null, 0);
        test("UX11 ordinary isolated tasks request a worktree while prepared and shared tasks reuse their directory", () =>
        {
            var book = new TaskBook(); var task = Create(book); var entry = TaskBookOps.Enqueue(book, task.Id, command, fingerprint);
            Assert(TaskBookOps.RequiresIsolatedWorkspace(entry), "single ordinary isolated task still uses source");
            entry.DirectoryMode = "prepared"; Assert(!TaskBookOps.RequiresIsolatedWorkspace(entry), "prepared task would create another workspace");
            entry.DirectoryMode = "shared"; Assert(!TaskBookOps.RequiresIsolatedWorkspace(entry), "shared task would isolate");
        });
        test("UX11 attempts freeze actual worktree path independently of later task edits", () =>
        {
            var book = new TaskBook(); var task = Create(book); var entry = TaskBookOps.Enqueue(book, task.Id, command, fingerprint);
            var priorRevision = task.Revision;
            var actual = Path.Combine(temp, "isolated-task");
            var run = TaskBookOps.StartRun(book, entry, Guid.NewGuid(), Guid.NewGuid(), "actual-workspace", workspacePath: actual);
            Assert(task.Project == actual && task.DirectoryMode == "prepared" && task.QuickLaunch is null, "ordinary task did not bind prepared directory");
            Assert(task.Revision > priorRevision && run.TaskRevision == priorRevision, "prepared binding did not invalidate stale editor while preserving frozen run revision");
            Reject(() => TaskBookOps.Edit(book, task.Id, draft => draft.Project = temp, priorRevision));
            TaskBookOps.FinishRun(book, run.AttemptId, "Review", "finished");
            var again = TaskBookOps.Enqueue(book, task.Id, command, fingerprint);
            Assert(again.Project == actual && !TaskBookOps.RequiresIsolatedWorkspace(again), "subsequent run lost bound workspace");
            TaskBookOps.Edit(book, task.Id, draft => draft.Project = Path.Combine(temp, "other-project"));
            Assert(run.WorkspacePath == actual && book.Copy().Attempts.Single().WorkspacePath == actual, "actual attempt path was lost");
        });
        test("UX12 attempt capacity fails before consuming queue or appending a run", () =>
        {
            var book = new TaskBook(); var task = Create(book); var entry = TaskBookOps.Enqueue(book, task.Id, command, fingerprint);
            for (var i = 0; i < TaskSchema.MaxAttempts; i++) book.Attempts.Add(new TaskRun { AttemptId = Guid.NewGuid(), TaskId = task.Id, State = "Completed" });
            Reject(() => TaskBookOps.EnsureAttemptCapacity(book));
            Reject(() => TaskBookOps.StartRun(book, entry, Guid.NewGuid(), Guid.NewGuid(), "workspace"));
            Assert(book.Attempts.Count == TaskSchema.MaxAttempts && book.Queue.Single().Id == entry.Id, "capacity error consumed intent");
        });
        test("UX17 quick task attempts retain original slot provenance after edits and copies", () =>
        {
            var slot = new Slot { Enabled = true, AgentId = "chipdeck", Profiles = new() { ["chipdeck"] = new AgentProfile { Executable = command.Executable } } };
            var book = new TaskBook();
            var task = TaskBookOps.Create(book, "快速任务", temp, "chipdeck", new AgentProfile { Executable = command.Executable }, "", Array.Empty<string>(), "shared", null, 0);
            task.QuickLaunch = new QuickLaunchSource(new string('a', 64), slot.Id, 1, "workspace", temp, false);
            TaskBookOps.Enqueue(book, task.Id, command, fingerprint);
            var run = TaskBookOps.StartRun(book, book.Queue.Single(), Guid.NewGuid(), Guid.NewGuid(), "workspace", workspacePath: temp);
            TaskBookOps.Edit(book, task.Id, card => card.Project = Path.Combine(temp, "another-project"));
            Assert(run.TaskId != slot.Id && book.Tasks.Single().QuickLaunch is null && book.Copy().Attempts.Single().SourceSlotId == slot.Id, "edited task lost original slot provenance");
        });
        test("UX12 immutable history migration preserves last completed resume parents unknown occupancy and original backup", () =>
        {
            var path = Path.Combine(temp, "daily-history", "tasks.json"); var store = new TaskStore(path); var book = new TaskBook(); var task = Create(book);
            var evidence = new Dictionary<Guid, ControlEntry>();
            TaskRun Add(string state, bool verified = true)
            {
                var plan = new LaunchItem(Guid.NewGuid(), Guid.NewGuid(), 1, task.Name, temp, new WorkspaceIdentity(temp, "history-workspace"), false, command, ResourcePolicy.AgentBudget, SourceSlotId: task.Id);
                var run = new TaskRun { TaskId = task.Id, TaskRevision = task.Revision, AttemptId = plan.Id, BatchId = plan.BatchId, At = DateTimeOffset.UtcNow, State = state, WorkspaceKey = plan.Workspace.Key, WorkspacePath = temp, ProgramFingerprint = fingerprint };
                book.Attempts.Add(run);
                if (verified) evidence[run.AttemptId] = new ControlEntry { Plan = plan, Digest = Store.Digest(plan), State = "Settled" };
                return run;
            }
            var migrated = Add("Failed"); var completed = Add("Completed"); var unknown = Add("Failed", false); var reviewing = Add("Review");
            var parent = Add("Failed"); parent.SessionRef = "continue-me";
            var latest = Add("Failed");
            TaskBookOps.Enqueue(book, task.Id, command, fingerprint, parent.AttemptId, parent.SessionRef);
            Store.Save(path, book); var original = File.ReadAllBytes(path);
            var next = store.ArchiveHistory(book.Revision, id => evidence.GetValueOrDefault(id));
            Assert(next.Attempts.Select(run => run.AttemptId).ToHashSet().SetEquals(new[] { completed, unknown, reviewing, parent, latest }.Select(run => run.AttemptId)), "protected evidence was removed");
            Assert(next.Queue.Single().ResumeOf == parent.AttemptId && next.HistoryArchives.Single().Count == 1, "resume reference or archive index changed");
            var archive = store.ReadHistoryArchives(next).Single();
            Assert(archive.Attempts.Single().AttemptId == migrated.AttemptId && archive.Evidence.Single().Digest == evidence[migrated.AttemptId].Digest && original.SequenceEqual(File.ReadAllBytes(path + ".bak")), "durable evidence or prior backup lost");
            Assert(store.Load().Attempts.Count + archive.Attempts.Length == book.Attempts.Count, "history count changed after reload");
            Assert(Directory.GetFiles(store.SnapshotDirectory).Any(file => original.SequenceEqual(File.ReadAllBytes(file))), "pre-save immutable task snapshot missing");
            Reject(() => store.ArchiveHistory(book.Revision, id => evidence.GetValueOrDefault(id)));
            var archivePath = Path.Combine(path + ".history", next.HistoryArchives.Single().Id.ToString("N") + ".json");
            File.AppendAllText(archivePath, " ");
            Reject(() => store.Load());
            Reject(() => store.Update(next.Revision, saved => saved.MaxRunning = 2));
        });
        test("UX12 missing proof prevents history migration without changing active evidence", () =>
        {
            var path = Path.Combine(temp, "daily-history-unknown", "tasks.json"); var store = new TaskStore(path); var book = new TaskBook(); var task = Create(book);
            for (var i = 0; i < 3; i++) book.Attempts.Add(new TaskRun { AttemptId = Guid.NewGuid(), TaskId = task.Id, State = "Failed" });
            Store.Save(path, book); var before = File.ReadAllBytes(path);
            Reject(() => store.ArchiveHistory(book.Revision, _ => null));
            Assert(before.SequenceEqual(File.ReadAllBytes(path)) && !Directory.Exists(path + ".history"), "unverified evidence was migrated");
        });
        test("UX12 maintenance removes verified completed cards while keeping unknown review dependencies and resume references", () =>
        {
            var path = Path.Combine(temp, "maintenance-cards", "tasks.json"); var store = new TaskStore(path); var book = new TaskBook();
            var evidence = new Dictionary<Guid, ControlEntry>();
            TaskCard Add(string state, bool verified = true)
            {
                var card = Create(book);
                var plan = new LaunchItem(Guid.NewGuid(), Guid.NewGuid(), 1, card.Name, temp, new WorkspaceIdentity(temp, "maintenance-workspace"), false, command, ResourcePolicy.AgentBudget, SourceSlotId: card.Id);
                book.Attempts.Add(new TaskRun { TaskId = card.Id, TaskRevision = card.Revision, AttemptId = plan.Id, BatchId = plan.BatchId, State = state, At = DateTimeOffset.UtcNow, WorkspaceKey = plan.Workspace.Key, ProgramFingerprint = fingerprint });
                if (verified) evidence[plan.Id] = new ControlEntry { Plan = plan, Digest = Store.Digest(plan), State = "Settled" };
                return card;
            }
            var completed = Add("Completed"); var unknown = Add("Completed", false); var review = Add("Review");
            var dependency = Add("Completed"); var dependent = Create(book); dependent.DependsOn.Add(dependency.Id);
            var resume = Add("Completed"); var parent = book.Attempts.Last(); parent.SessionRef = "saved-session";
            TaskBookOps.Enqueue(book, resume.Id, command, fingerprint, parent.AttemptId, parent.SessionRef);
            var live = Add("Running"); var denied = Add("Completed");
            var edited = Add("Completed"); TaskBookOps.Edit(book, edited.Id, card => card.Description = "尚未执行的新要求");
            book.LastDispatchTaskIds = [completed.Id, resume.Id]; Store.Save(path, book);
            var next = store.MaintainCapacity(book.Revision, id => evidence.GetValueOrDefault(id), card => card.Id != denied.Id);
            Assert(!next.Tasks.Any(card => card.Id == completed.Id) && new[] { unknown, review, dependency, dependent, resume, live, denied, edited }.All(card => next.Tasks.Any(retained => retained.Id == card.Id)), "maintenance removed protected task identity");
            var archive = store.ReadHistoryArchives(next).Single();
            Assert(archive.Tasks.Single().Id == completed.Id && archive.Attempts.Single().TaskId == completed.Id && archive.Evidence.Single().Digest == evidence[archive.Attempts.Single().AttemptId].Digest, "removed card lacks durable exact evidence");
            Assert(next.LastDispatchTaskIds!.SequenceEqual([resume.Id]) && next.Queue.Single().ResumeOf == parent.AttemptId, "dispatch scope or resume authority was lost");
            var before = File.ReadAllBytes(path); var unchanged = store.MaintainCapacity(next.Revision, id => evidence.GetValueOrDefault(id), card => card.Id != denied.Id);
            Assert(unchanged.Revision == next.Revision && before.SequenceEqual(File.ReadAllBytes(path)), "no eligible maintenance wrote a new revision");
        });
        test("UX12 completion stamps the accepted card version and later edits prevent automatic archival", () =>
        {
            var path = Path.Combine(temp, "maintenance-accepted-version", "tasks.json"); var store = new TaskStore(path); var book = new TaskBook(); var task = Create(book);
            var plan = new LaunchItem(Guid.NewGuid(), Guid.NewGuid(), 1, task.Name, temp, new WorkspaceIdentity(temp, "accepted-version"), false, command, ResourcePolicy.AgentBudget, SourceSlotId: task.Id);
            var run = new TaskRun { TaskId = task.Id, TaskRevision = task.Revision, AttemptId = plan.Id, BatchId = plan.BatchId, State = "Review", At = DateTimeOffset.UtcNow, WorkspaceKey = plan.Workspace.Key, ProgramFingerprint = fingerprint };
            book.Attempts.Add(run);
            TaskBookOps.Edit(book, task.Id, card => { card.DirectoryMode = "prepared"; card.Description = "验收前的更新"; });
            task = book.Tasks.Single(); TaskBookOps.Complete(book, task.Id);
            Assert(run.CompletedTaskRevision == task.Revision && run.CompletedTaskUpdatedAt == task.UpdatedAt && book.Copy().Attempts.Single().CompletedTaskUpdatedAt == task.UpdatedAt, "completion did not capture the accepted version");
            var accepted = book.Copy();
            TaskBookOps.Edit(book, task.Id, card => card.Description = "完成后的新工作"); Store.Save(path, book);
            var evidence = new ControlEntry { Plan = plan, Digest = Store.Digest(plan), State = "Settled" };
            var kept = store.MaintainCapacity(book.Revision, _ => evidence, _ => true);
            Assert(kept.Tasks.Count == 1 && kept.Attempts.Count == 1 && kept.HistoryArchives.Count == 0, "post-completion edit was hidden as finished history");
            Store.Save(path, accepted);
            var archived = store.MaintainCapacity(accepted.Revision, _ => evidence, _ => true);
            Assert(archived.Tasks.Count == 0 && store.ReadHistoryArchives(archived).Single().Tasks.Single().Description == "验收前的更新", "accepted prepared task could not be safely archived");
        });
        test("UX12 card-only immutable archive releases the 1200 card lifetime boundary in bounded batches", () =>
        {
            var path = Path.Combine(temp, "maintenance-card-lifetime", "tasks.json"); var store = new TaskStore(path); var book = new TaskBook();
            for (var i = 0; i < TaskSchema.MaxStoredTasks; i++)
            {
                var card = Create(book); card.Archived = true; card.Description = "保留历史内容 " + i;
            }
            Store.Save(path, book); var originalIds = book.Tasks.Select(card => card.Id).ToHashSet();
            var next = store.MaintainCapacity(book.Revision, _ => null, _ => true);
            Assert(next.Tasks.Count == TaskSchema.MaxStoredTasks - 32 && next.HistoryArchives.Single() is { Count: 0, TaskCount: 32 }, "maintenance was not bounded or failed to release card-only history");
            var history = store.ReadHistoryArchives(next).Single();
            Assert(history.Attempts.Length == 0 && history.Evidence.Length == 0 && history.Tasks.All(card => card.Archived && card.Description.StartsWith("保留历史内容", StringComparison.Ordinal)), "card-only history lost content or invented attempts");
            Assert(originalIds.SetEquals(next.Tasks.Select(card => card.Id).Concat(history.Tasks.Select(card => card.Id))), "card identities were deleted");
            next = store.Update(next.Revision, value => Create(value));
            Assert(store.Load().Tasks.Count == TaskSchema.MaxStoredTasks - 31, "history still imposes a lifetime card cliff");
        });
        test("UX12 automatic attempt maintenance reclaims capacity and retains unverified identities", () =>
        {
            var path = Path.Combine(temp, "maintenance-attempts", "tasks.json"); var store = new TaskStore(path); var book = new TaskBook(); var task = Create(book);
            var evidence = new Dictionary<Guid, ControlEntry>();
            for (var i = 0; i < TaskSchema.MaxAttempts; i++)
            {
                var plan = new LaunchItem(Guid.NewGuid(), Guid.NewGuid(), 1, task.Name, temp, new WorkspaceIdentity(temp, "attempt-capacity"), false, command, ResourcePolicy.AgentBudget, SourceSlotId: task.Id);
                book.Attempts.Add(new TaskRun { TaskId = task.Id, TaskRevision = task.Revision, AttemptId = plan.Id, BatchId = plan.BatchId, State = "Failed", At = DateTimeOffset.UtcNow, WorkspaceKey = plan.Workspace.Key, ProgramFingerprint = fingerprint });
                if (i != 0) evidence[plan.Id] = new ControlEntry { Plan = plan, Digest = Store.Digest(plan), State = "Settled" };
            }
            var unknown = book.Attempts[0].AttemptId; var last = book.Attempts[^1].AttemptId;
            Store.Save(path, book);
            var next = store.MaintainCapacity(book.Revision, id => evidence.GetValueOrDefault(id), _ => true);
            Assert(next.Attempts.Count == 800 && next.Attempts.Any(run => run.AttemptId == unknown) && next.Attempts.Any(run => run.AttemptId == last), "maintenance discarded unknown/latest identity or failed bounded reclamation");
            TaskBookOps.EnsureAttemptCapacity(next);
            Assert(store.ReadHistoryArchives(next).Single().Attempts.Length + next.Attempts.Count == TaskSchema.MaxAttempts, "attempt history lost evidence");
        });
        test("UX12 byte-aware history batches preserve whole cards and make progress with legal large commands", () =>
        {
            var path = Path.Combine(temp, "maintenance-large-command", "tasks.json"); var store = new TaskStore(path); var book = new TaskBook();
            var evidence = new Dictionary<Guid, ControlEntry>();
            var largeArguments = new[] { new string('文', 22000) };
            for (var i = 0; i < 28; i++)
            {
                var task = Create(book); task.Profile.Arguments = [.. largeArguments]; task.Description = new string('述', 8000);
                var plan = new LaunchItem(Guid.NewGuid(), Guid.NewGuid(), 1, task.Name, temp, new WorkspaceIdentity(temp, "large-command"), false,
                    command with { Arguments = [.. largeArguments] }, ResourcePolicy.AgentBudget, SourceSlotId: task.Id);
                book.Attempts.Add(new TaskRun { TaskId = task.Id, TaskRevision = task.Revision, AttemptId = plan.Id, BatchId = plan.BatchId, State = "Completed", At = DateTimeOffset.UtcNow, WorkspaceKey = plan.Workspace.Key, ProgramFingerprint = fingerprint });
                evidence[plan.Id] = new ControlEntry { Plan = plan, Digest = Store.Digest(plan), State = "Settled" };
            }
            Store.Save(path, book);
            var full = new TaskHistoryArchive(2, DateTimeOffset.UtcNow, book.Tasks.ToArray(), book.Attempts.ToArray(), evidence.Values.ToArray());
            Assert(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(full, Store.Json).Length > 8 * 1024 * 1024 && new FileInfo(path).Length < 8 * 1024 * 1024, "fixture does not exceed archive bytes while keeping the active book valid");
            var next = store.MaintainCapacity(book.Revision, id => evidence.GetValueOrDefault(id), _ => true);
            var first = store.ReadHistoryArchives(next).Single();
            Assert(first.Tasks.Length > 0 && first.Tasks.Length < 28 && first.Tasks.Length == first.Attempts.Length && first.Attempts.Length == first.Evidence.Length, "byte limit prevented progress or split a task evidence group");
            Assert(first.Tasks.All(task => first.Attempts.Count(run => run.TaskId == task.Id) == 1 && !next.Tasks.Any(active => active.Id == task.Id))
                && next.Tasks.All(task => next.Attempts.Count(run => run.TaskId == task.Id) == 1), "partial card removal lost live history");
            next = store.MaintainCapacity(next.Revision, id => evidence.GetValueOrDefault(id), _ => true);
            var archives = store.ReadHistoryArchives(next);
            Assert(next.Tasks.Count == 0 && next.Attempts.Count == 0 && archives.Sum(archive => archive.Attempts.Length) == 28
                && archives.SelectMany(archive => archive.Attempts).Select(run => run.AttemptId).ToHashSet().SetEquals(evidence.Keys), "successive byte batches failed to preserve all identities");
            Assert(Directory.EnumerateFiles(path + ".history", "*.json").All(file => new FileInfo(file).Length <= 8 * 1024 * 1024)
                && archives.SelectMany(archive => archive.Evidence).All(entry => entry.Plan.Command.Arguments.SequenceEqual(largeArguments) && entry.Digest == Store.Digest(entry.Plan)), "archive exceeded bound or changed command evidence");
        });
        test("UX12 an oversized whole-card archive drains older attempts first without removing its card", () =>
        {
            var path = Path.Combine(temp, "maintenance-large-card", "tasks.json"); var store = new TaskStore(path); var book = new TaskBook(); var task = Create(book);
            task.Archived = true; var evidence = new Dictionary<Guid, ControlEntry>();
            for (var i = 0; i < 70; i++)
            {
                var plan = new LaunchItem(Guid.NewGuid(), Guid.NewGuid(), 1, task.Name, temp, new WorkspaceIdentity(temp, "large-card"), false,
                    command with { Arguments = [new string('文', 22000)] }, ResourcePolicy.AgentBudget, SourceSlotId: task.Id);
                book.Attempts.Add(new TaskRun { TaskId = task.Id, TaskRevision = task.Revision, AttemptId = plan.Id, BatchId = plan.BatchId, State = "Failed", At = DateTimeOffset.UtcNow, WorkspaceKey = plan.Workspace.Key, ProgramFingerprint = fingerprint });
                evidence[plan.Id] = new ControlEntry { Plan = plan, Digest = Store.Digest(plan), State = "Settled" };
            }
            var latest = book.Attempts[^1].AttemptId; Store.Save(path, book);
            var next = store.MaintainCapacity(book.Revision, id => evidence.GetValueOrDefault(id), _ => true);
            Assert(next.Tasks.Single().Id == task.Id && next.Attempts.Count is > 0 and < 70 && next.Attempts.Any(run => run.AttemptId == latest), "oversized group removed its card partially or failed to archive older evidence");
            next = store.MaintainCapacity(next.Revision, id => evidence.GetValueOrDefault(id), _ => true);
            Assert(next.Tasks.Count == 0 && next.Attempts.Count == 0 && store.ReadHistoryArchives(next).SelectMany(archive => archive.Attempts).Select(run => run.AttemptId).ToHashSet().SetEquals(evidence.Keys), "smaller remaining whole-card group lost evidence or failed to progress");
        });
        test("UX12 legacy queue resource renewal creates new intent while preserving exact command session order and saved policy", () =>
        {
            var book = new TaskBook(); Assert(book.MaxRunning == 4, "new queue default is not four");
            var task = Create(book); var old = TaskBookOps.Enqueue(book, task.Id, command with { Arguments = ["literal value", "中文"] }, fingerprint);
            old.Resource = new ResourceSettings { Mode = "practical", CpuRate = 3500, JobMemoryLimit = ResourcePolicy.GiB, PlanningBytes = ResourcePolicy.GiB };
            old.Deferred = true; old.Detail = "legacy limit";
            var previous = new TaskRun { TaskId = task.Id, AttemptId = Guid.NewGuid(), State = "Failed", SessionRef = "registered-session" };
            book.Attempts.Add(previous); old.ResumeOf = previous.AttemptId; old.SessionRef = previous.SessionRef;
            var replacement = TaskBookOps.RenewQueueResource(book, old.Id, new ResourceSettings { CpuRate = 0 });
            Assert(replacement.Id != old.Id && replacement.Sequence == old.Sequence && replacement.TaskRevision == old.TaskRevision && replacement.Command.Arguments.SequenceEqual(old.Command.Arguments)
                && replacement.ProgramFingerprint == old.ProgramFingerprint && replacement.ResumeOf == previous.AttemptId && replacement.SessionRef == previous.SessionRef && replacement.Deferred && replacement.Detail == "" && replacement.Resource.Mode == ResourcePolicy.UnlimitedMode && replacement.Resource.CpuRate == 0, "renewal changed frozen command/order or reused execution identity");
            Assert(old.Resource.Mode == "practical" && old.Resource.CpuRate == 3500 && book.Attempts.Count == 1, "renewal mutated old snapshot or invented a run");
            book.Attempts.Add(new TaskRun { TaskId = task.Id, AttemptId = Guid.NewGuid(), State = "Running" });
            Reject(() => TaskBookOps.RenewQueueResource(book, replacement.Id, new ResourceSettings()));
            Assert(book.Queue.Single().Id == replacement.Id, "running renewal consumed queue intent");
        });
        test("UX12 immutable snapshots retain successive versions and damaged primary during explicit recovery", () =>
        {
            var path = Path.Combine(temp, "daily-snapshots", "tasks.json"); var store = new TaskStore(path); var book = new TaskBook(); Create(book);
            Store.Save(path, book); var first = File.ReadAllBytes(path);
            Directory.CreateDirectory(store.SnapshotDirectory);
            var interruptedPath = Path.Combine(store.SnapshotDirectory, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(first)) + ".json");
            File.WriteAllText(interruptedPath, "partial snapshot");
            var next = store.Update(book.Revision, value => value.Tasks[0].Description = "second version"); var second = File.ReadAllBytes(path);
            Assert(Directory.GetFiles(store.SnapshotDirectory, "*.incomplete-*").Any(file => File.ReadAllText(file) == "partial snapshot") && File.ReadAllBytes(interruptedPath).SequenceEqual(first), "interrupted snapshot blocked save or lost original partial evidence");
            _ = store.Update(next.Revision, value => value.Tasks[0].Description = "third version");
            var snapshots = Directory.GetFiles(store.SnapshotDirectory).Select(File.ReadAllBytes).ToArray();
            Assert(snapshots.Any(bytes => bytes.SequenceEqual(first)) && snapshots.Any(bytes => bytes.SequenceEqual(second)), "successive saves lost a historical version");
            File.WriteAllText(path, "{broken primary evidence"); var damaged = File.ReadAllBytes(path);
            var restored = store.RestoreBackup(store.BackupFingerprint());
            Assert(restored.Tasks[0].Description == "second version" && Directory.GetFiles(store.SnapshotDirectory).Any(file => File.ReadAllBytes(file).SequenceEqual(damaged)), "recovery lost damaged source or selected backup");
            var backup = File.ReadAllBytes(path + ".bak");
            var firstFingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(first));
            Reject(() => store.RestoreSnapshot(firstFingerprint, restored.Revision - 1));
            var fromSnapshot = store.RestoreSnapshot(firstFingerprint, restored.Revision);
            Assert(fromSnapshot.Tasks[0].Description == "" && backup.SequenceEqual(File.ReadAllBytes(path + ".bak")), "snapshot recovery replaced backup or wrong content");
            File.Delete(path); File.Delete(path + ".bak");
            Reject(() => store.Load());
            var missingRestored = store.RestoreSnapshot(firstFingerprint);
            Assert(missingRestored.Tasks.Count == 1 && store.Load().Tasks.Count == 1, "snapshot-only recovery failed");
        });
    }

    private static void Assert(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static void Reject(Action action)
    {
        try { action(); } catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException) { return; }
        throw new Exception("unsafe operation was accepted");
    }
}
