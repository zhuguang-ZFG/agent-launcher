using System.Security.Cryptography;
using System.Text.Json;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public sealed record TaskHistoryArchive(int SchemaVersion, DateTimeOffset At, TaskCard[] Tasks, TaskRun[] Attempts, ControlEntry[] Evidence);

public sealed partial class TaskStore
{
    private string HistoryPath(Guid id) => Path.Combine(path + ".history", id.ToString("N") + ".json");

    public IReadOnlyList<TaskHistoryArchive> ReadHistoryArchives(TaskBook book) => EnumerateHistoryArchives(book).ToArray();

    private IEnumerable<TaskHistoryArchive> EnumerateHistoryArchives(TaskBook book)
    {
        foreach (var reference in book.HistoryArchives)
        {
            var bytes = ReadBoundedBytes(HistoryPath(reference.Id));
            if (Convert.ToHexString(SHA256.HashData(bytes)) != reference.Sha256) throw new InvalidDataException("任务历史归档指纹不匹配，保留全部记录并停止派发。");
            var archive = JsonSerializer.Deserialize<TaskHistoryArchive>(bytes, Store.Json) ?? throw new InvalidDataException("任务历史归档为空。");
            if (archive.SchemaVersion is not (1 or 2) || archive.Tasks is null || archive.Attempts is null || archive.Evidence is null || archive.Attempts.Length != reference.Count
                || (archive.SchemaVersion == 2 && archive.Tasks.Length != reference.TaskCount) || archive.Tasks.Any(task => task is null) || archive.Tasks.Select(task => task.Id).Distinct().Count() != archive.Tasks.Length
                || archive.Attempts.Any(run => run is null || !run.Terminal) || archive.Attempts.Select(run => run.AttemptId).Distinct().Count() != archive.Attempts.Length
                || archive.Evidence.Any(entry => entry?.Plan is null) || archive.Evidence.Select(entry => entry.Plan.Id).Distinct().Count() != archive.Evidence.Length || archive.Evidence.Length != archive.Attempts.Length)
                throw new InvalidDataException("任务历史归档结构无效。");
            foreach (var task in archive.Tasks) task.Validate();
            foreach (var run in archive.Attempts)
            {
                var evidence = archive.Evidence.SingleOrDefault(entry => entry?.Plan?.Id == run.AttemptId);
                if (evidence is null || evidence.Digest != Store.Digest(evidence.Plan) || !Store.IsTerminal(evidence) || !AttemptIdentity.Matches(run, evidence))
                    throw new InvalidDataException("任务历史归档的退出与身份记录无法核对。");
            }
            yield return archive;
        }
    }

    private void ValidateHistory(TaskBook book)
    {
        var ids = book.Attempts.Select(run => run.AttemptId).ToHashSet();
        foreach (var archive in EnumerateHistoryArchives(book))
            foreach (var run in archive.Attempts)
                if (!ids.Add(run.AttemptId)) throw new InvalidDataException("活动与归档尝试身份重复，请核对任务文件。");
    }

    public static bool NeedsMaintenance(TaskBook book, int additionalTasks = 0) =>
        book.Attempts.Count >= TaskSchema.MaxAttempts - 100 || book.Tasks.Count + additionalTasks >= TaskSchema.MaxStoredTasks - 100
        || book.Tasks.Count(task => !task.Archived) + additionalTasks >= TaskSchema.MaxTasks - ResourcePolicy.MaxSlots;

    /// <summary>Bounded automatic maintenance; no eligible evidence means no write or revision change.</summary>
    public TaskBook MaintainCapacity(long expectedRevision, Func<Guid, ControlEntry?> readEvidence, Func<TaskCard, bool> canArchiveTask) =>
        UpdateCore(expectedRevision, book => ArchiveHistoryCore(book, readEvidence, canArchiveTask, false));

    /// <summary>Write and verify immutable evidence before removing old rows. Never edits control claims or occupancy.</summary>
    public TaskBook ArchiveHistory(long expectedRevision, Func<Guid, ControlEntry?> readEvidence, Func<TaskCard, bool>? canArchiveTask = null) =>
        UpdateCore(expectedRevision, book => ArchiveHistoryCore(book, readEvidence, canArchiveTask, true));

    private bool ArchiveHistoryCore(TaskBook book, Func<Guid, ControlEntry?> readEvidence, Func<TaskCard, bool>? canArchiveTask, bool requireCandidates)
    {
        var retained = book.Attempts.GroupBy(run => run.TaskId).Select(group => group.Last().AttemptId).ToHashSet();
        retained.UnionWith(book.Attempts.Where(run => run.State == "Completed").GroupBy(run => run.TaskId).Select(group => group.Last().AttemptId));
        var referenced = book.Queue.Where(entry => entry.ResumeOf.HasValue).Select(entry => entry.ResumeOf!.Value)
            .Concat(book.Attempts.Where(run => !run.Terminal && run.ResumeOf.HasValue).Select(run => run.ResumeOf!.Value)).ToHashSet();
        retained.UnionWith(referenced);
        var candidates = new List<(TaskRun Run, ControlEntry Evidence)>();
        var removedCards = new List<TaskCard>();
        const int maxArchiveBytes = 8 * 1024 * 1024;
        var archiveAt = DateTimeOffset.UtcNow;
        var archiveBytes = (long)JsonSerializer.SerializeToUtf8Bytes(new TaskHistoryArchive(2, archiveAt, [], [], []), Store.Json).Length;
        var archivedTaskIds = new HashSet<Guid>();
        var tasksById = book.Tasks.ToDictionary(task => task.Id);
        var taskSizes = new Dictionary<Guid, int>();
        var attemptSizes = new Dictionary<Guid, int>();
        bool TryAddGroup(IReadOnlyList<(TaskRun Run, ControlEntry Evidence)> group, TaskCard? removeCard = null)
        {
            var newTaskIds = group.Select(item => item.Run.TaskId).Concat(removeCard is null ? [] : new[] { removeCard.Id })
                .Where(id => !archivedTaskIds.Contains(id) && tasksById.ContainsKey(id)).Distinct().ToArray();
            long additional = 0;
            foreach (var id in newTaskIds)
            {
                if (!taskSizes.TryGetValue(id, out var size)) taskSizes[id] = size = JsonSerializer.SerializeToUtf8Bytes(tasksById[id], Store.Json).Length;
                additional += size;
            }
            foreach (var item in group)
            {
                if (!attemptSizes.TryGetValue(item.Run.AttemptId, out var size))
                    attemptSizes[item.Run.AttemptId] = size = JsonSerializer.SerializeToUtf8Bytes(item.Run, Store.Json).Length + JsonSerializer.SerializeToUtf8Bytes(item.Evidence, Store.Json).Length;
                additional += size;
            }
            // Store.Json uses compact JSON. Each populated array also needs a comma between elements.
            additional += newTaskIds.Length == 0 ? 0 : newTaskIds.Length - (archivedTaskIds.Count == 0 ? 1 : 0);
            additional += group.Count == 0 ? 0 : 2L * (group.Count - (candidates.Count == 0 ? 1 : 0));
            if (archiveBytes + additional > maxArchiveBytes) return false;
            archiveBytes += additional; archivedTaskIds.UnionWith(newTaskIds); candidates.AddRange(group);
            if (removeCard is not null) removedCards.Add(removeCard);
            return true;
        }
        bool Verified(TaskRun run, out ControlEntry? evidence)
        {
            evidence = readEvidence(run.AttemptId);
            return evidence is not null && Store.IsTerminal(evidence) && evidence.Digest == Store.Digest(evidence.Plan) && AttemptIdentity.Matches(run, evidence);
        }
        // Only completed or explicitly archived cards can leave the working set. Keep dependencies and
        // every review, running, unknown or resume-parent identity available to the scheduler.
        if (canArchiveTask is not null)
        {
            var dependencies = book.Tasks.SelectMany(task => task.DependsOn).Concat(book.Queue.SelectMany(entry => entry.DependsOn)).ToHashSet();
            foreach (var task in book.Tasks.OrderBy(task => task.UpdatedAt))
            {
                var runs = book.Attempts.Where(run => run.TaskId == task.Id).ToArray();
                var last = runs.LastOrDefault();
                // Completion covers the accepted card version. Subsequent edits represent new unfinished work.
                // Old cards without an acceptance stamp qualify only when untouched since their matching launch.
                var completedVersion = last?.State == "Completed" && (last.CompletedTaskRevision == task.Revision && last.CompletedTaskUpdatedAt == task.UpdatedAt
                    || last.CompletedTaskRevision is null && last.CompletedTaskUpdatedAt is null && last.TaskRevision == task.Revision && task.UpdatedAt <= last.At);
                if (!task.Archived && !completedVersion || dependencies.Contains(task.Id)
                    || book.Queue.Any(entry => entry.TaskId == task.Id) || runs.Any(run => run.State is not ("Completed" or "Failed" or "Cancelled") || referenced.Contains(run.AttemptId))
                    || runs.Length + candidates.Count > 200 || !canArchiveTask(task)) continue;
                var verified = new List<(TaskRun Run, ControlEntry Evidence)>();
                foreach (var run in runs)
                {
                    if (!Verified(run, out var evidence)) break;
                    verified.Add((run, evidence!));
                }
                if (verified.Count != runs.Length) continue;
                if (!TryAddGroup(verified, task)) continue;
                if (removedCards.Count >= 32) break;
            }
        }
        var ids = candidates.Select(item => item.Run.AttemptId).ToHashSet();
        foreach (var run in book.Attempts.Where(run => (run.State is "Completed" or "Failed" or "Cancelled") && !retained.Contains(run.AttemptId) && !ids.Contains(run.AttemptId)))
        {
            if (candidates.Count >= 200) break;
            if (!Verified(run, out var evidence)) continue;
            if (TryAddGroup([(run, evidence!)])) ids.Add(run.AttemptId);
        }
        if (candidates.Count == 0 && removedCards.Count == 0)
        {
            if (requireCandidates) throw new InvalidDataException("没有可安全迁移的历史。验收中、依赖、续接引用及无法证明已退出的记录会保留；请先核对历史与诊断。");
            return false;
        }
        var taskIds = candidates.Select(item => item.Run.TaskId).Concat(removedCards.Select(task => task.Id)).ToHashSet();
        var archive = new TaskHistoryArchive(2, archiveAt, book.Tasks.Where(task => taskIds.Contains(task.Id)).Select(task => task.Copy()).ToArray(),
            candidates.Select(item => item.Run.Copy()).ToArray(), candidates.Select(item => item.Evidence).ToArray());
        var bytes = JsonSerializer.SerializeToUtf8Bytes(archive, Store.Json);
        if (bytes.Length > maxArchiveBytes || bytes.Length != archiveBytes) throw new InvalidDataException("历史归档大小核对失败，未修改活动记录。");
        var reference = new TaskHistoryReference(Guid.NewGuid(), Convert.ToHexString(SHA256.HashData(bytes)), candidates.Count, archive.Tasks.Length);
        var archivePath = HistoryPath(reference.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(archivePath)!);
        using (var stream = new FileStream(archivePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough))
        { stream.Write(bytes); stream.Flush(true); }
        // A crash before the active-book update leaves an extra archive, never lost evidence.
        _ = ReadHistoryArchives(new TaskBook { HistoryArchives = [reference] });
        book.HistoryArchives.Add(reference);
        book.Attempts.RemoveAll(run => ids.Contains(run.AttemptId));
        var removedIds = removedCards.Select(task => task.Id).ToHashSet();
        book.Tasks.RemoveAll(task => removedIds.Contains(task.Id));
        book.LastDispatchTaskIds?.RemoveAll(id => removedIds.Contains(id));
        return true;
    }
}
