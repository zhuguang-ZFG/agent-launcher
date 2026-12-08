using System.Text.Json;
using System.Text.Json.Serialization;
using AgentLauncher.Host.Processes;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Host.Terminals;
using AgentLauncher.Host.Transport;

namespace AgentLauncher.Host.Authority;

// A persisted receipt for the non-writer stop substage; never a claim that the writer or session has finished.
internal sealed record RootChildStop(int SchemaVersion, string State, string[] StoppedProcessClaimIds,
    string[] UnresolvedProcessClaimIds, TerminalTarget[] StoppedTerminalTargets, TerminalTarget[] UnresolvedTerminalTargets,
    string? ProcessRecordError);

// An admission barrier and frozen ownership set, never a claim that execution or output has finished.
internal sealed record RootDrainIntent(int SchemaVersion, RootOwnerBinding Owner, string OperationId, string WorkspaceClaimId,
    string State, string[] ProcessClaimIds, TerminalTarget[] TerminalTargets, string[] ResourceClaimIds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RootChildStop? ChildStop = null);

internal sealed partial class HostAuthority
{
    private RootDrainIntent[] rootDrainIntents = [];
    // Failed publication still consumes this lifecycle admission in the live Host.
    // This guard is never returned as a durable intent or used to recover execution.
    private readonly Dictionary<RootOwnerBinding, string> rootDrainAttempts = [];

    internal void ConfirmRootControlAttachment(RootProcessClaim workspace)
    {
        lock (sync) RequireRootControlWorkspace(workspace);
    }

    internal RootDrainIntent BeginRootDrainOperation(RootProcessClaim workspace, string operationId)
    {
        lock (sync)
        {
            var owner = RequireRootControlWorkspace(workspace);
            AuthorityJson.Validate(registry, "Uuid", operationId);
            var existing = rootDrainIntents.SingleOrDefault(intent => intent.Owner == workspace.Owner);
            if (existing is not null)
            {
                RequireOriginalDrain(existing, workspace, operationId);
                return CopyDrain(existing);
            }
            // A failed prior publication or an older drain cannot be claimed by a new operation.
            if (owner.DrainRequested) throw Recovery();
            RequireUnusedDrainOperation(operationId);
            var pending = processClaims.Where(claim => claim.Owner == workspace.Owner && claim.State == "registered").ToArray();
            var intent = new RootDrainIntent(1, workspace.Owner, operationId, workspace.ClaimId, "draining",
                pending.Select(claim => claim.ClaimId).Order(StringComparer.Ordinal).ToArray(),
                pending.Where(claim => claim.Terminal is not null).Select(claim => claim.Terminal!)
                    .OrderBy(target => target.TerminalId, StringComparer.Ordinal).ThenBy(target => target.TerminalGeneration)
                    .ThenBy(target => target.ProcessClaimId, StringComparer.Ordinal).ToArray(),
                resourceClaims.Where(claim => claim.RootId == workspace.Owner.RootId && claim.State is "held" or "unknown")
                    .Select(claim => claim.ClaimId).Order(StringComparer.Ordinal).ToArray());
            // Nothing can enter under sync between this bounded preflight and the fence/frozen-set commit.
            // Check both the complete wire response and the smaller existing authority record limit.
            _ = RootPipeResponseBytes(new(1, new string('0', 64), operationId, intent, null));
            var next = rootDrainIntents.Append(intent).ToArray();
            var bytes = RecordBytes(owners.Values.Select(value => value.Binding).ToArray(), resourceClaims, volumeReservations, drains: next);
            rootDrainAttempts.Add(workspace.Owner, operationId);
            try { owner.BeginDrain(registry); }
            catch (Exception error) when (error is not OutOfMemoryException) { throw OwnershipError(error); }
            try
            {
                directory.Publish(RecordFile, bytes, publishedRecord);
                publishedRecord = bytes;
                rootDrainIntents = next;
                VerifyCurrent();
                return CopyDrain(intent);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // Keep the root's monotonic fence. A publication that might have reached disk is
                // observed only through the original record, never retried with another ID.
                throw OwnershipError(error);
            }
        }
    }

    internal RootDrainIntent QueryRootDrainOperation(RootProcessClaim workspace, string operationId)
    {
        lock (sync)
        {
            RequireRootControlWorkspace(workspace);
            AuthorityJson.Validate(registry, "Uuid", operationId);
            var intent = rootDrainIntents.SingleOrDefault(value => value.Owner == workspace.Owner)
                ?? throw new ContractError("OperationConflict");
            RequireOriginalDrain(intent, workspace, operationId);
            return CopyDrain(intent);
        }
    }

    // Read-only recovery inspection. It neither acquires execution custody nor changes the old fence.
    internal static RootDrainIntent InspectRootDrainOperation(string coordinationDirectory, ContractRegistry registry, string productVersion,
        RootOwnerBinding owner, string workspaceClaimId, string operationId)
    {
        AuthorityJson.Validate(registry, "RootOwnerBinding", owner);
        AuthorityJson.Validate(registry, "Uuid", workspaceClaimId);
        AuthorityJson.Validate(registry, "Uuid", operationId);
        using var directory = DirectoryLease.Open(coordinationDirectory);
        var bytes = directory.Read(RecordFile) ?? throw Recovery();
        var record = ValidatePrevious(bytes, directory, registry, productVersion);
        if (NativeIdentity.Current().UserSid != owner.UserSid || record.Process.UserSid != owner.UserSid)
            throw new ContractError("OwnerIdentityMismatch");
        var intent = record.RootDrainIntents.SingleOrDefault(value => value.Owner == owner && value.OperationId == operationId &&
            value.WorkspaceClaimId == workspaceClaimId) ?? throw new ContractError("OperationConflict");
        var again = directory.Read(RecordFile);
        if (again is null || !again.AsSpan().SequenceEqual(bytes)) throw Recovery();
        return CopyDrain(intent);
    }

    internal RootChildStop StopRootDrainChildren(RootProcessClaim workspace, string operationId)
    {
        RootProcess[] processes;
        ConPtySession[] sessions;
        lock (sync)
        {
            RequireRootControlWorkspace(workspace);
            AuthorityJson.Validate(registry, "Uuid", operationId);
            var existing = rootDrainIntents.SingleOrDefault(intent => intent.Owner == workspace.Owner) ??
                throw new ContractError("OperationConflict");
            RequireOriginalDrain(existing, workspace, operationId);
            if (existing.ChildStop is not null) return CopyChildStop(existing.ChildStop);
            var frozen = FrozenNonWriterClaims(existing).ToHashSet(StringComparer.Ordinal);
            processes = liveProcesses.Values.Where(process => process.Claim.Owner == workspace.Owner &&
                frozen.Contains(process.Claim.ClaimId) && process.Claim.State == "registered").ToArray();
            sessions = terminalsByRoot.TryGetValue(workspace.Owner, out var terminals)
                ? terminals.Where(session => frozen.Contains(session.Target.ProcessClaimId)).ToArray() : [];
        }

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var stoppedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var process in processes)
        {
            try
            {
                process.Stop(started, TimeSpan.FromSeconds(2));
                stoppedIds.Add(process.Claim.ClaimId);
            }
            catch (Exception error) when (error is ContractError or IOException or System.ComponentModel.Win32Exception or ObjectDisposedException)
            {
                // Not confirmed stopped; the receipt keeps it unresolved and settlement is never claimed.
            }
        }
        foreach (var session in sessions)
        {
            // Terminal claims are owned by their session, not liveProcesses; stop them independently.
            try { session.StopOwned(); stoppedIds.Add(session.Target.ProcessClaimId); }
            catch (Exception error) when (error is ContractError or IOException or System.ComponentModel.Win32Exception or ObjectDisposedException)
            {
                // A claim whose terminal could not be closed is not authoritatively stopped.
                stoppedIds.Remove(session.Target.ProcessClaimId);
            }
        }

        RootChildStop outcome;
        List<ConPtySession>? retired = null;
        lock (sync)
        {
            RequireRootControlWorkspace(workspace);
            var binding = workspace.Owner;
            var current = rootDrainIntents.SingleOrDefault(intent => intent.Owner == binding) ??
                throw new ContractError("OperationConflict");
            RequireOriginalDrain(current, workspace, operationId);
            if (current.ChildStop is not null) return CopyChildStop(current.ChildStop);
            var frozen = FrozenNonWriterClaims(current);
            var stopped = frozen.Where(id => stoppedIds.Contains(id) || ProcessState(binding, id) == "stopped")
                .Order(StringComparer.Ordinal).ToArray();
            var settledSet = stopped.ToHashSet(StringComparer.Ordinal);
            var unresolved = frozen.Where(id => !settledSet.Contains(id)).Order(StringComparer.Ordinal).ToArray();
            var receipt = new RootChildStop(1, unresolved.Length == 0 ? "children-stopped" : "children-unresolved",
                stopped, unresolved,
                current.TerminalTargets.Where(target => settledSet.Contains(target.ProcessClaimId)).ToArray(),
                current.TerminalTargets.Where(target => !settledSet.Contains(target.ProcessClaimId)).ToArray(), null);
            // Preflight the complete wire response before the record publication.
            _ = RootChildResponseBytes(new(1, new string('0', 64), operationId, receipt, null));
            try
            {
                // A root-local metadata fault cannot invalidate proof that its exact owned leaf is empty.
                RequireBoundOwner(binding, verifyRoot: false);
                var halted = processClaims.Where(claim => claim.Owner == binding && claim.State == "registered" &&
                    settledSet.Contains(claim.ClaimId)).ToArray();
                var ids = halted.Select(claim => claim.ClaimId).ToHashSet(StringComparer.Ordinal);
                var released = halted.SelectMany(claim => claim.ExecutionResourceClaimIds).ToHashSet(StringComparer.Ordinal);
                var nextResources = released.Count == 0 ? resourceClaims : resourceClaims.Select(claim => released.Contains(claim.ClaimId)
                    ? claim with { State = "released" } : claim).ToArray();
                var nextAttempts = legacyAttempts.Select(attempt => attempt.ProcessClaimId is { } id && ids.Contains(id)
                    ? attempt with { Phase = "stopped", ExitCode = liveProcesses.TryGetValue(id, out var live) ? live.Observe().ExitCode : attempt.ExitCode }
                    : attempt).ToArray();
                nextResources = ReleaseStoppedLegacyProjects(nextResources, nextAttempts);
                var nextProcesses = processClaims.Select(claim => ids.Contains(claim.ClaimId)
                    ? claim with { State = "stopped" } : claim).ToArray();
                var nextDrains = rootDrainIntents.Select(intent => ReferenceEquals(intent, current)
                    ? intent with { ChildStop = receipt } : intent).ToArray();
                PublishProcessClaims(nextProcesses, nextResources, nextAttempts, nextDrains);
                foreach (var id in ids)
                    if (liveProcesses.Remove(id, out var process)) process.Dispose();
                if (terminalsByRoot.TryGetValue(binding, out var terminals))
                {
                    for (var index = terminals.Count - 1; index >= 0; index--)
                    {
                        var session = terminals[index];
                        if (!settledSet.Contains(session.Target.ProcessClaimId)) continue;
                        (retired ??= []).Add(session);
                        terminals.RemoveAt(index);
                    }
                    if (terminals.Count == 0) terminalsByRoot.Remove(binding);
                }
                outcome = receipt;
            }
            catch (ContractError error)
            {
                // A publication failure has already faulted this authority; it is never replayed or reported durable.
                if (faulted) throw;
                // Otherwise the stopped leaves are known, but the record cannot carry them yet.
                var errored = receipt with { State = "children-unresolved", ProcessRecordError = error.Code };
                var nextDrains = rootDrainIntents.Select(intent => ReferenceEquals(intent, current)
                    ? intent with { ChildStop = errored } : intent).ToArray();
                PublishProcessClaims(processClaims, resourceClaims, legacyAttempts, nextDrains);
                outcome = errored;
            }
        }
        if (retired is not null)
            foreach (var session in retired) session.ReleaseAfterDrain();
        return CopyChildStop(outcome);
    }

    internal RootChildStop QueryRootDrainChildren(RootProcessClaim workspace, string operationId)
    {
        lock (sync)
        {
            RequireRootControlWorkspace(workspace);
            AuthorityJson.Validate(registry, "Uuid", operationId);
            var intent = rootDrainIntents.SingleOrDefault(value => value.Owner == workspace.Owner) ??
                throw new ContractError("OperationConflict");
            RequireOriginalDrain(intent, workspace, operationId);
            return CopyChildStop(intent.ChildStop ?? throw new ContractError("OperationConflict"));
        }
    }

    // Read-only recovery inspection of the child-stop receipt; it neither stops nor records anything.
    internal static RootChildStop InspectRootDrainChildren(string coordinationDirectory, ContractRegistry registry, string productVersion,
        RootOwnerBinding owner, string workspaceClaimId, string operationId)
    {
        AuthorityJson.Validate(registry, "RootOwnerBinding", owner);
        AuthorityJson.Validate(registry, "Uuid", workspaceClaimId);
        AuthorityJson.Validate(registry, "Uuid", operationId);
        using var directory = DirectoryLease.Open(coordinationDirectory);
        var bytes = directory.Read(RecordFile) ?? throw Recovery();
        var record = ValidatePrevious(bytes, directory, registry, productVersion);
        if (NativeIdentity.Current().UserSid != owner.UserSid || record.Process.UserSid != owner.UserSid)
            throw new ContractError("OwnerIdentityMismatch");
        var intent = record.RootDrainIntents.SingleOrDefault(value => value.Owner == owner && value.OperationId == operationId &&
            value.WorkspaceClaimId == workspaceClaimId) ?? throw new ContractError("OperationConflict");
        var receipt = intent.ChildStop ?? throw new ContractError("OperationConflict");
        var again = directory.Read(RecordFile);
        if (again is null || !again.AsSpan().SequenceEqual(bytes)) throw Recovery();
        return CopyChildStop(receipt);
    }

    private RootOwner RequireRootControlWorkspace(RootProcessClaim workspace)
    {
        if (workspace is null) throw new ContractError("OperationConflict");
        var owner = RequireBoundOwner(workspace.Owner);
        if (!workspace.WorkspaceWriter || workspace.State != "registered" ||
            !processClaims.Contains(workspace) || !liveProcesses.TryGetValue(workspace.ClaimId, out var process) || process.Claim != workspace)
            throw new ContractError("OperationConflict");
        NativeIdentity.Verify(workspace.Process);
        return owner;
    }

    private void RequireUnusedDrainOperation(string operationId)
    {
        if (rootDrainAttempts.ContainsValue(operationId) || rootDrainIntents.Any(value => value.OperationId == operationId) ||
            processClaims.Any(value => value.OperationId == operationId) || resourceClaims.Any(value => value.OperationId == operationId) ||
            volumeReservations.Any(value => value.OperationId == operationId) ||
            legacyAttempts.Any(value => value.AttemptId.ToString("D") == operationId || value.Plan.BatchId.ToString("D") == operationId) ||
            rootRecoveryIntent?.OperationId == operationId || machineProvisioningIntent?.OperationId == operationId)
            throw new ContractError("OperationConflict");
    }

    private static void RequireOriginalDrain(RootDrainIntent intent, RootProcessClaim workspace, string operationId)
    {
        if (intent.OperationId != operationId || intent.Owner != workspace.Owner || intent.WorkspaceClaimId != workspace.ClaimId)
            throw new ContractError("OperationConflict");
    }

    private static RootDrainIntent CopyDrain(RootDrainIntent intent) => intent with
    {
        ProcessClaimIds = [.. intent.ProcessClaimIds], TerminalTargets = [.. intent.TerminalTargets],
        ResourceClaimIds = [.. intent.ResourceClaimIds], ChildStop = intent.ChildStop is null ? null : CopyChildStop(intent.ChildStop)
    };

    private static RootChildStop CopyChildStop(RootChildStop child) => child with
    {
        StoppedProcessClaimIds = [.. child.StoppedProcessClaimIds], UnresolvedProcessClaimIds = [.. child.UnresolvedProcessClaimIds],
        StoppedTerminalTargets = [.. child.StoppedTerminalTargets], UnresolvedTerminalTargets = [.. child.UnresolvedTerminalTargets]
    };

    private static string[] FrozenNonWriterClaims(RootDrainIntent intent) =>
        intent.ProcessClaimIds.Where(id => id != intent.WorkspaceClaimId).ToArray();

    private string? ProcessState(RootOwnerBinding owner, string claimId) =>
        processClaims.SingleOrDefault(claim => claim.Owner == owner && claim.ClaimId == claimId)?.State;

    internal static byte[] RootPipeResponseBytes(RootPipeResponse response)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(response, AuthorityJson.Options);
        if (bytes.Length > WireJson.MaxFrameBytes) throw new ContractError("FrameTooLarge");
        return bytes;
    }

    internal static byte[] RootChildResponseBytes(RootChildPipeResponse response)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(response, AuthorityJson.Options);
        if (bytes.Length > WireJson.MaxFrameBytes) throw new ContractError("FrameTooLarge");
        return bytes;
    }

    private static void ValidateRootDrainIntents(AuthorityRecord record, ContractRegistry registry)
    {
        var roots = new HashSet<string>(StringComparer.Ordinal);
        var operations = new HashSet<string>(StringComparer.Ordinal);
        foreach (var intent in record.RootDrainIntents)
        {
            if (intent is null || intent.SchemaVersion != 1 || intent.State != "draining" || !record.Roots.Contains(intent.Owner) ||
                !roots.Add(intent.Owner.RootId) || !operations.Add(intent.OperationId) ||
                intent.ProcessClaimIds is null || intent.TerminalTargets is null || intent.ResourceClaimIds is null)
                throw Recovery();
            AuthorityJson.Validate(registry, "Uuid", intent.OperationId);
            AuthorityJson.Validate(registry, "Uuid", intent.WorkspaceClaimId);
            if (!SortedUnique(intent.ProcessClaimIds) || !SortedUnique(intent.ResourceClaimIds) ||
                !intent.ProcessClaimIds.Contains(intent.WorkspaceClaimId, StringComparer.Ordinal)) throw Recovery();
            var processes = record.ProcessClaims.Where(value => value.Owner == intent.Owner).ToDictionary(value => value.ClaimId, StringComparer.Ordinal);
            if (!processes.TryGetValue(intent.WorkspaceClaimId, out var writer) || !writer.WorkspaceWriter ||
                intent.ProcessClaimIds.Any(id => !processes.ContainsKey(id)) ||
                record.ProcessClaims.Any(value => value.Owner == intent.Owner && value.State == "registered" &&
                    !intent.ProcessClaimIds.Contains(value.ClaimId, StringComparer.Ordinal))) throw Recovery();
            var expectedTerminals = intent.ProcessClaimIds.Select(id => processes[id]).Where(value => value.Terminal is not null)
                .Select(value => value.Terminal!).OrderBy(target => target.TerminalId, StringComparer.Ordinal)
                .ThenBy(target => target.TerminalGeneration).ThenBy(target => target.ProcessClaimId, StringComparer.Ordinal).ToArray();
            if (!intent.TerminalTargets.SequenceEqual(expectedTerminals) || intent.ResourceClaimIds.Any(id =>
                !record.ResourceClaims.Any(value => value.ClaimId == id && value.RootId == intent.Owner.RootId)) ||
                record.ResourceClaims.Any(value => value.RootId == intent.Owner.RootId && value.State is "held" or "unknown" &&
                    !intent.ResourceClaimIds.Contains(value.ClaimId, StringComparer.Ordinal)) ||
                record.ProcessClaims.Any(value => value.OperationId == intent.OperationId) ||
                record.ResourceClaims.Any(value => value.OperationId == intent.OperationId) ||
                record.VolumeReservations.Any(value => value.OperationId == intent.OperationId) ||
                record.LegacyAttempts.Any(value => value.AttemptId.ToString("D") == intent.OperationId || value.Plan.BatchId.ToString("D") == intent.OperationId) ||
                record.RootRecoveryIntent?.OperationId == intent.OperationId || record.MachineProvisioningIntent?.OperationId == intent.OperationId)
                throw Recovery();
            if (intent.ChildStop is { } child)
            {
                if (child.SchemaVersion != 1 || child.StoppedProcessClaimIds is null || child.UnresolvedProcessClaimIds is null ||
                    child.StoppedTerminalTargets is null || child.UnresolvedTerminalTargets is null ||
                    child.State is not ("children-stopped" or "children-unresolved")) throw Recovery();
                var frozen = FrozenNonWriterClaims(intent);
                if (!SortedUnique(child.StoppedProcessClaimIds) || !SortedUnique(child.UnresolvedProcessClaimIds) ||
                    child.StoppedProcessClaimIds.Any(id => !frozen.Contains(id, StringComparer.Ordinal)) ||
                    child.UnresolvedProcessClaimIds.Any(id => !frozen.Contains(id, StringComparer.Ordinal)) ||
                    child.StoppedProcessClaimIds.Intersect(child.UnresolvedProcessClaimIds, StringComparer.Ordinal).Any() ||
                    !child.StoppedProcessClaimIds.Concat(child.UnresolvedProcessClaimIds).Order(StringComparer.Ordinal)
                        .SequenceEqual(frozen.Order(StringComparer.Ordinal))) throw Recovery();
                var stoppedTerminals = intent.TerminalTargets.Where(target =>
                    child.StoppedProcessClaimIds.Contains(target.ProcessClaimId, StringComparer.Ordinal)).ToArray();
                var unresolvedTerminals = intent.TerminalTargets.Where(target =>
                    child.UnresolvedProcessClaimIds.Contains(target.ProcessClaimId, StringComparer.Ordinal)).ToArray();
                if (!child.StoppedTerminalTargets.SequenceEqual(stoppedTerminals) ||
                    !child.UnresolvedTerminalTargets.SequenceEqual(unresolvedTerminals)) throw Recovery();
                if (child.ProcessRecordError is not null)
                {
                    try { AuthorityJson.Validate(registry, "OperationErrorCode", child.ProcessRecordError); }
                    catch (ContractError) { throw Recovery(); }
                }
                var complete = child.UnresolvedProcessClaimIds.Length == 0 && child.ProcessRecordError is null;
                if ((child.State == "children-stopped") != complete) throw Recovery();
                if (child.ProcessRecordError is null && child.StoppedProcessClaimIds.Any(id => processes[id].State != "stopped"))
                    throw Recovery();
            }
        }

        static bool SortedUnique(string[] values) => values.All(value => value is not null) &&
            values.Distinct(StringComparer.Ordinal).Count() == values.Length && values.SequenceEqual(values.Order(StringComparer.Ordinal));
    }
}
