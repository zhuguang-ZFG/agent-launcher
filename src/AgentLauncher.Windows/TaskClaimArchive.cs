using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

/// <summary>Immutable, bounded claim segments. Only the head published in the ledger grants authority.</summary>
public sealed class TaskClaimArchive
{
    public const int MaxSegmentClaims = 200;
    public const int MaxSegmentBytes = 128 * 1024;
    private readonly string directory;
    private TaskClaimArchiveHead? validatedHead;

    public TaskClaimArchive(string stateRoot) => directory = Path.Combine(Path.GetFullPath(stateRoot), "claim-history");

    public void RequireLedger(bool exists)
    {
        if (!exists && Directory.Exists(directory) && Directory.EnumerateFiles(directory).Any())
            throw new InvalidDataException("控制账本缺失但仍有领取归档，已停止启动与回收。请核对原账本及备份；不能建立空账本。");
    }

    public void Validate(Ledger ledger)
    {
        LedgerMigration.Accept(ledger);
        ValidateAuthority(ledger.TaskClaimArchive, ledger.TaskClaims);
    }

    public TaskReservationClaim? FindByEntry(Ledger ledger, Guid entryId) => Find(ledger, claim => claim.EntryId == entryId);
    public TaskReservationClaim? FindByAttempt(Ledger ledger, Guid attemptId) => Find(ledger, claim => claim.AttemptId == attemptId);

    private TaskReservationClaim? Find(Ledger ledger, Func<TaskReservationClaim, bool> matches)
    {
        TaskReservationClaim? found = null;
        Visit(ledger, claim => { if (matches(claim)) found = claim; });
        return found;
    }

    // Validate the entire chain before exposing even a hot claim or reporting absence.
    public void Visit(Ledger ledger, Action<TaskReservationClaim> visitor)
    {
        Validate(ledger);
        foreach (var claim in ledger.TaskClaims) visitor(claim);
        foreach (var segment in ReadChain(ledger.TaskClaimArchive))
            foreach (var claim in segment.Claims) visitor(claim);
    }

    public TaskClaimUpdate PrepareReservation(Ledger ledger, TaskReservationClaim? additional)
    {
        Validate(ledger);
        if (additional is not null)
        {
            if (additional.EntryId == Guid.Empty || additional.AttemptId == Guid.Empty)
                throw new InvalidDataException("队列领取身份缺失，未预约。");
            var reused = false;
            Visit(ledger, claim => reused |= claim.EntryId == additional.EntryId || claim.AttemptId == additional.AttemptId);
            if (reused) throw new IOException("队列项或尝试已领取，不能重新预约；请核对原记录。");
        }
        var claims = ledger.TaskClaims.ToList();
        var head = ledger.TaskClaimArchive;
        if (additional is not null && claims.Count >= LedgerMigration.MaxTaskClaims)
        {
            // Prefer proved terminal records, then missing history. Never remove a live control entry or its hot claim.
            var entries = ledger.Entries.ToDictionary(entry => entry.Plan.Id);
            var retired = claims.Where(claim => entries.TryGetValue(claim.AttemptId, out var entry) && Store.IsTerminal(entry))
                .Concat(claims.Where(claim => !entries.ContainsKey(claim.AttemptId))).Take(MaxSegmentClaims).ToArray();
            if (retired.Length == 0) throw new IOException("活动领取记录已达容量上限，已保留全部占用；请先核对并结束原尝试。");
            long count;
            try { count = checked((head?.Count ?? 0) + retired.Length); }
            catch (OverflowException error) { throw new InvalidDataException("领取归档累计数量超出边界。", error); }
            head = Publish(new Segment(1, head, count, retired));
            var retiredIds = retired.Select(claim => claim.EntryId).ToHashSet();
            claims.RemoveAll(claim => retiredIds.Contains(claim.EntryId));
        }
        if (additional is not null) claims.Add(additional);
        return new TaskClaimUpdate(this, ledger, head, claims);
    }

    internal void ValidateAuthority(TaskClaimArchiveHead? head, IReadOnlyCollection<TaskReservationClaim> hot)
    {
        if (hot.Count > LedgerMigration.MaxTaskClaims) throw InvalidArchive();
        var hotEntries = new HashSet<Guid>(); var hotAttempts = new HashSet<Guid>();
        foreach (var claim in hot)
            if (claim is null || claim.EntryId == Guid.Empty || claim.AttemptId == Guid.Empty || !hotEntries.Add(claim.EntryId) || !hotAttempts.Add(claim.AttemptId)) throw InvalidArchive();
        var cursor = head; var knownTail = false;
        while (cursor is not null)
        {
            if (cursor == validatedHead) knownTail = true;
            var segment = ReadSegment(cursor);
            var entries = segment.Claims.Select(claim => claim.EntryId).ToHashSet();
            var attempts = segment.Claims.Select(claim => claim.AttemptId).ToHashSet();
            if (entries.Overlaps(hotEntries) || attempts.Overlaps(hotAttempts)) throw InvalidArchive();
            // One cached head proves uniqueness only for its immutable tail. Every file is still re-read and hashed
            // on every lookup. New segments compare against that tail without rebuilding a lifetime-sized identity index.
            if (!knownTail)
                foreach (var older in ReadChain(segment.Previous))
                    foreach (var claim in older.Claims)
                        if (entries.Contains(claim.EntryId) || attempts.Contains(claim.AttemptId)) throw InvalidArchive();
            cursor = segment.Previous;
        }
        validatedHead = head;
    }

    private IEnumerable<Segment> ReadChain(TaskClaimArchiveHead? head)
    {
        while (head is not null)
        {
            var segment = ReadSegment(head);
            yield return segment;
            head = segment.Previous;
        }
    }

    private Segment ReadSegment(TaskClaimArchiveHead head)
    {
        ValidateHead(head);
        byte[] bytes;
        using (var stream = new FileStream(Path.Combine(directory, head.Hash + ".json"), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        {
            if (stream.Length is <= 0 or > MaxSegmentBytes) throw InvalidArchive();
            bytes = new byte[checked((int)stream.Length)]; stream.ReadExactly(bytes);
        }
        if (Convert.ToHexString(SHA256.HashData(bytes)) != head.Hash) throw InvalidArchive();
        var segment = JsonSerializer.Deserialize<Segment>(bytes, Store.Json) ?? throw InvalidArchive();
        if (segment.SchemaVersion != 1 || segment.Claims is null || segment.Claims.Length is < 1 or > MaxSegmentClaims
            || segment.Count != head.Count || segment.Claims.Any(claim => claim is null || claim.EntryId == Guid.Empty || claim.AttemptId == Guid.Empty)
            || segment.Claims.Select(claim => claim.EntryId).Distinct().Count() != segment.Claims.Length
            || segment.Claims.Select(claim => claim.AttemptId).Distinct().Count() != segment.Claims.Length) throw InvalidArchive();
        if (segment.Previous is { } previous) ValidateHead(previous);
        // Strict decrease both binds cumulative totals and makes cycles impossible without an unbounded visited set.
        var priorCount = segment.Previous?.Count ?? 0;
        if (priorCount >= head.Count || head.Count - priorCount != segment.Claims.Length) throw InvalidArchive();
        return segment;
    }

    private TaskClaimArchiveHead Publish(Segment segment)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(segment, Store.Json);
        if (bytes.Length > MaxSegmentBytes) throw InvalidArchive();
        var head = new TaskClaimArchiveHead(Convert.ToHexString(SHA256.HashData(bytes)), segment.Count);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, head.Hash + ".json");
        if (!File.Exists(path))
        {
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                { stream.Write(bytes); stream.Flush(true); }
                File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        _ = ReadSegment(head);
        return head;
    }

    private static void ValidateHead(TaskClaimArchiveHead head)
    {
        if (head.Count <= 0 || head.Hash is null || head.Hash.Length != 64 || head.Hash.Any(ch => ch is not (>= '0' and <= '9' or >= 'A' and <= 'F'))) throw InvalidArchive();
    }
    private static InvalidDataException InvalidArchive() => new("领取归档缺失、损坏或身份冲突，已停止新增预约；请核对原账本和归档，不能删除证据后重放任务。");
    private sealed record Segment([property:JsonRequired] int SchemaVersion, [property:JsonRequired] TaskClaimArchiveHead? Previous,
        [property:JsonRequired] long Count, [property:JsonRequired] TaskReservationClaim[] Claims);
}

/// <summary>A prepared publication changes the head and hot claims together with the caller's reservation save.</summary>
public sealed class TaskClaimUpdate
{
    private readonly TaskClaimArchive archive;
    private readonly Ledger ledger;
    private readonly TaskClaimArchiveHead? previousHead;
    private readonly List<TaskReservationClaim> previousClaims;
    private readonly TaskReservationClaim[] previousSnapshot;
    private readonly List<TaskReservationClaim> nextClaims;
    private bool committed;
    public TaskClaimArchiveHead? Head { get; }
    public IReadOnlyList<TaskReservationClaim> Claims { get; }

    internal TaskClaimUpdate(TaskClaimArchive archive, Ledger ledger, TaskClaimArchiveHead? head, List<TaskReservationClaim> claims)
    {
        this.archive = archive; this.ledger = ledger; Head = head; nextClaims = claims; Claims = claims.AsReadOnly();
        previousHead = ledger.TaskClaimArchive; previousClaims = ledger.TaskClaims; previousSnapshot = [.. previousClaims];
    }

    public void Commit(Action save)
    {
        if (committed || ledger.TaskClaimArchive != previousHead || !ReferenceEquals(ledger.TaskClaims, previousClaims) || !previousSnapshot.SequenceEqual(previousClaims))
            throw new IOException("领取账本已变化，请重新核对预约。");
        archive.ValidateAuthority(Head, nextClaims);
        committed = true;
        ledger.TaskClaimArchive = Head; ledger.TaskClaims = nextClaims;
        try { save(); }
        catch { ledger.TaskClaimArchive = previousHead; ledger.TaskClaims = previousClaims; throw; }
    }
}
