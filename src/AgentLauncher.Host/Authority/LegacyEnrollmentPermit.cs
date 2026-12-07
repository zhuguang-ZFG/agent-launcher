using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AgentLauncher.Core;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Host.Transport;
using AgentLauncher.Windows;

namespace AgentLauncher.Host.Authority;

// A live retained capability, never reconstructed from JSON, a PID, or a same-name Job after exit.
internal sealed class LegacyEnrollmentPermit : IDisposable
{
    private static readonly JsonSerializerOptions LedgerJson = new() { Converters = { new JsonStringEnumConverter() } };
    private readonly HostAuthority authority;
    private readonly DirectoryLease directory;
    private readonly NativeIdentity.LegacyProcessWitness process;
    private FileStream? pinnedLedger;
    private readonly byte[] originalLedger;
    private byte[]? committedLedger;
    private Job? originalJob;
    private RootOwnerBinding? binding;
    private bool completed;
    private bool disposed;
    private bool archiveVerified;
    private DirectoryLease? archiveDirectory;
    private readonly List<FileStream> archiveFiles = [];
    private sealed record ArchiveSegment([property:JsonRequired] int SchemaVersion, [property:JsonRequired] TaskClaimArchiveHead? Previous,
        [property:JsonRequired] long Count, [property:JsonRequired] TaskReservationClaim[] Claims);
    internal LegacyDrainTarget Target { get; }
    internal LegacyCutoverOffer Offer { get; }
    internal string RootPath => Target.ScopeRoot;
    internal string RootIdentity => directory.IdentityKey;

    private LegacyEnrollmentPermit(HostAuthority authority, LegacyDrainTarget target, DirectoryLease directory,
        NativeIdentity.LegacyProcessWitness process, Job job, LegacyCutoverOffer offer, FileStream pinnedLedger, byte[] originalLedger)
    {
        this.authority = authority; Target = target; this.directory = directory; this.process = process;
        originalJob = job; Offer = offer; this.pinnedLedger = pinnedLedger; this.originalLedger = originalLedger;
    }

    internal static async Task<LegacyEnrollmentPermit> PrepareAsync(HostAuthority authority, LegacyDrainTarget target, CancellationToken ct)
    {
        authority.VerifyDiscovery();
        if (target.Monitor.UserSid != authority.Process.UserSid || target.Monitor.BootIdentity != authority.Process.BootIdentity ||
            target.Monitor.LogonSessionId != authority.Process.LogonSessionId) throw new ContractError("OwnerIdentityMismatch");
        var directory = DirectoryLease.Open(target.ScopeRoot);
        NativeIdentity.LegacyProcessWitness? process = null; Job? job = null; FileStream? ledger = null;
        try
        {
            if (directory.IdentityKey != target.RootIdentity) throw new ContractError("OwnerIdentityMismatch");
            RequireNoHostMetadata(directory, []);
            process = NativeIdentity.LegacyProcessWitness.Capture(target.Monitor);
            await LegacyDrainClient.FenceAsync(target, ct).ConfigureAwait(false);
            await LegacyDrainClient.ObserveAsync(target, ct).ConfigureAwait(false);
            byte[]? original = null;
            var offer = await LegacyDrainClient.OfferAsync(target, value =>
            {
                process.RequireLive();
                job = process.DuplicateJob(value.RootJobHandle);
                if (job.Members().Length != 0) throw HostAuthority.Recovery();
                ledger = directory.RetainReadOnlyFile("control.json");
                original = ReadLedger(ledger);
                if (Hash(original) != value.LedgerSha256) throw HostAuthority.Recovery();
                var parsed = ReadModel(original);
                if (parsed.SchemaVersion != 7 || parsed.DispatchFenceId != target.FenceId || parsed.HostEnrollment is not null ||
                    parsed.Pools.Count != 0 || parsed.Entries.Any(entry => !ControlEntryStates.IsTerminal(entry))) throw HostAuthority.Recovery();
                directory.Verify();
            }, ct).ConfigureAwait(false);
            return new(authority, target, directory, process, job!, offer, ledger!, original!);
        }
        catch
        {
            ledger?.Dispose(); job?.Dispose(); process?.Dispose(); directory.Dispose(); throw;
        }
    }

    internal void VerifyPreparation(HostAuthority expected, DirectoryLease selected, params string[] allowedMetadata)
    {
        if (disposed || completed || !archiveVerified || !ReferenceEquals(authority, expected) || selected.IdentityKey != RootIdentity) throw HostAuthority.Recovery();
        directory.Verify(); selected.Verify(); process.RequireLive();
        if (originalJob is null || originalJob.Members().Length != 0 || pinnedLedger is null || !ReadLedger(pinnedLedger).AsSpan().SequenceEqual(originalLedger))
            throw HostAuthority.Recovery();
        using var current = directory.RetainReadOnlyFile("control.json");
        if (!ReadLedger(current).AsSpan().SequenceEqual(originalLedger)) throw HostAuthority.Recovery();
        RequireNoHostMetadata(selected, allowedMetadata);
    }

    internal void VerifyContents(DirectoryLease selected, params string[] allowedMetadata) =>
        VerifyPreparation(authority, selected, allowedMetadata);

    internal void Bind(RootOwnerBinding owner)
    {
        if (binding is not null) throw HostAuthority.Recovery();
        binding = owner;
    }

    internal void RequireNewAttempts(IReadOnlyCollection<Guid> attemptIds)
    {
        if (attemptIds.Count == 0) throw new ContractError("InvalidInput");
        var old = ReadModel(originalLedger);
        if (old.Entries.Any(entry => attemptIds.Contains(entry.Plan.Id))) throw new ContractError("OperationConflict");
        var entries = old.TaskClaims.Select(claim => claim.EntryId).ToHashSet();
        var attempts = old.TaskClaims.Select(claim => claim.AttemptId).ToHashSet();
        var head = old.TaskClaimArchive;
        if (head is not null)
        {
            var path = Path.Combine(directory.Path, "claim-history");
            archiveDirectory = DirectoryLease.Open(path);
            if (!archiveDirectory.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) throw HostAuthority.Recovery();
        }
        while (head is not null)
        {
            if (head.Count <= 0 || !LegacyAdmissionJson.Digest(head.Hash, true)) throw HostAuthority.Recovery();
            var file = archiveDirectory!.RetainReadOnlyFile(head.Hash + ".json"); archiveFiles.Add(file);
            if (file.Length > TaskClaimArchive.MaxSegmentBytes) throw HostAuthority.Recovery();
            var bytes = ReadLedger(file);
            if (Convert.ToHexString(SHA256.HashData(bytes)) != head.Hash) throw HostAuthority.Recovery();
            var segment = JsonSerializer.Deserialize<ArchiveSegment>(bytes, LedgerJson) ?? throw HostAuthority.Recovery();
            if (segment.SchemaVersion != 1 || segment.Count != head.Count || segment.Claims is not { Length: > 0 and <= TaskClaimArchive.MaxSegmentClaims } ||
                segment.Count - (segment.Previous?.Count ?? 0) != segment.Claims.Length ||
                segment.Claims.Any(claim => claim is null || claim.EntryId == Guid.Empty || claim.AttemptId == Guid.Empty ||
                    !entries.Add(claim.EntryId) || !attempts.Add(claim.AttemptId))) throw HostAuthority.Recovery();
            head = segment.Previous;
        }
        if (attemptIds.Any(attempts.Contains)) throw new ContractError("OperationConflict");
        archiveDirectory?.Verify(); archiveVerified = true;
    }

    internal async Task RetireAsync(LegacyRootEnrollment enrollment, CancellationToken ct)
    {
        if (binding is null || enrollment.Owner != HostAuthority.LegacyOwner(binding) || enrollment.PriorLedgerSha256 != Offer.LedgerSha256 ||
            enrollment.PriorMonitor != HostAuthority.LegacyProcess(Target.Monitor) || enrollment.PriorMonitorEpoch != Target.MonitorEpoch ||
            enrollment.ScopeRoot != Target.ScopeRoot || enrollment.RootIdentity != RootIdentity || enrollment.FenceId != Target.FenceId)
            throw HostAuthority.Recovery();
        process.RequireLive(); directory.Verify();
        pinnedLedger?.Dispose(); pinnedLedger = null; // Original Monitor is the sole writer of the v7 -> v8 handoff.
        await LegacyDrainClient.RetireDrainedAsync(Target, enrollment, final =>
        {
            if (final.RootJobHandle != Offer.RootJobHandle) throw HostAuthority.Recovery();
            pinnedLedger = directory.RetainReadOnlyFile("control.json");
            committedLedger = ReadLedger(pinnedLedger);
            if (Hash(committedLedger) != final.LedgerSha256) throw HostAuthority.Recovery();
            var model = ReadModel(committedLedger);
            if (model.SchemaVersion != 8 || model.HostEnrollment != enrollment || model.DispatchFenceId != Target.FenceId)
                throw HostAuthority.Recovery();
            var before = JsonNode.Parse(originalLedger)!.AsObject();
            var after = JsonNode.Parse(committedLedger)!.AsObject();
            before.Remove("SchemaVersion"); after.Remove("SchemaVersion"); after.Remove("HostEnrollment");
            if (!JsonNode.DeepEquals(before, after)) throw HostAuthority.Recovery();
        }, ct).ConfigureAwait(false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        while (!process.HasExited) await Task.Delay(10, deadline.Token).ConfigureAwait(false);
        process.RequireExited();
        if (originalJob is null || originalJob.Members().Length != 0) throw HostAuthority.Recovery();
    }

    internal void Complete(HostAuthority expected, RootOwnerBinding owner)
    {
        if (disposed || completed || !ReferenceEquals(authority, expected) || binding != owner || committedLedger is null || pinnedLedger is null)
            throw HostAuthority.Recovery();
        process.RequireExited(); directory.Verify();
        if (originalJob is null || originalJob.Members().Length != 0 || !ReadLedger(pinnedLedger).AsSpan().SequenceEqual(committedLedger))
            throw HostAuthority.Recovery();
        using var current = directory.RetainReadOnlyFile("control.json");
        if (!ReadLedger(current).AsSpan().SequenceEqual(committedLedger)) throw HostAuthority.Recovery();
        completed = true;
    }

    internal Job TakeOriginalJob()
    {
        if (!completed || disposed || originalJob is null) throw HostAuthority.Recovery();
        var job = originalJob; originalJob = null;
        pinnedLedger?.Dispose(); pinnedLedger = null;
        return job;
    }

    private static byte[] ReadLedger(FileStream file)
    {
        if (file.Length is < 1 or > 8 * 1024 * 1024) throw HostAuthority.Recovery();
        file.Position = 0; var bytes = new byte[checked((int)file.Length)]; file.ReadExactly(bytes); return bytes;
    }
    private static Ledger ReadModel(byte[] bytes) => LedgerMigration.Accept(JsonSerializer.Deserialize<Ledger>(bytes, LedgerJson) ?? throw HostAuthority.Recovery());
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static void RequireNoHostMetadata(DirectoryLease root, IReadOnlyList<string> allowed)
    {
        root.Verify();
        foreach (var path in Directory.EnumerateFileSystemEntries(root.Path))
        {
            var name = Path.GetFileName(path);
            if (name.StartsWith(".chipdeck-", StringComparison.OrdinalIgnoreCase) && !allowed.Contains(name, StringComparer.Ordinal))
                throw HostAuthority.Recovery();
        }
        root.Verify();
    }
    public void Dispose()
    {
        if (disposed) return; disposed = true;
        pinnedLedger?.Dispose(); originalJob?.Dispose();
        foreach (var file in archiveFiles) file.Dispose();
        archiveDirectory?.Dispose(); process.Dispose(); directory.Dispose();
    }
}
