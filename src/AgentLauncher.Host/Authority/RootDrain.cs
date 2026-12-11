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

// A persisted receipt for the writer stop substage; writer-stopped is a Host-scope fact, never proof of stopRootAndExit.
internal sealed record RootWriterStop(int SchemaVersion, string State, string WriterClaimId, bool ParentExited, int? ExitCode,
    bool JobEmpty, string? FenceError, string? ProcessRecordError);

// An authenticated live-writer readiness acknowledgement. It is never persisted and proves no process has stopped.
internal sealed record RootWriterReady(int SchemaVersion, string State, string WriterClaimId);

// The workspace F07 coordinator's reply to the single public root.stop command. A live outcome
// can still report the writer unresolved: the Host stops its own writer only after the drain
// pipe closes, so completion must come from the Host's durable writer-stop receipt.
internal sealed record RootStopOutcome(string OperationId, bool Complete, RootChildStop? ChildStop,
    RootWriterStop? WriterStop, bool WriterReady, string[] Reconciled, string[] Unresolved, string[] Errors);

// An admission barrier and frozen ownership set, never a claim that execution or output has finished.
internal sealed record RootDrainIntent(int SchemaVersion, RootOwnerBinding Owner, string OperationId, string WorkspaceClaimId,
    string State, string[] ProcessClaimIds, TerminalTarget[] TerminalTargets, string[] ResourceClaimIds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RootChildStop? ChildStop = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RootWriterStop? WriterStop = null);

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

    internal void ValidateOperationId(string operationId) => AuthorityJson.Validate(registry, "Uuid", operationId);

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
            if (processClaims.Any(claim => claim.Owner == workspace.Owner && claim.State == "registered" &&
                    (claim.ExternalStage is "resume-intent" or "stop-intent")))
                throw new ContractError("ResourceBusy");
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

    // Read-only surviving-Host query. The writer may already be gone; the durable tuple
    // owner + workspace claim + operation is the authority, not a live process handle.
    internal RootDrainStatusResult QueryRootDrainStatus(RootOwnerBinding owner, string workspaceClaimId, string operationId)
    {
        lock (sync)
        {
            RequireUsable();
            AuthorityJson.Validate(registry, "RootOwnerBinding", owner);
            AuthorityJson.Validate(registry, "Uuid", workspaceClaimId);
            AuthorityJson.Validate(registry, "Uuid", operationId);
            if (owner.UserSid != Process.UserSid || NativeIdentity.Current().UserSid != owner.UserSid)
                throw new ContractError("OwnerIdentityMismatch");
            var intent = rootDrainIntents.SingleOrDefault(value => value.Owner == owner &&
                value.WorkspaceClaimId == workspaceClaimId && value.OperationId == operationId)
                ?? throw new ContractError("OperationConflict");
            VerifyCurrent();
            var copy = CopyDrain(intent);
            return new(1, operationId, "found", copy.State, copy.WorkspaceClaimId, copy.ChildStop, copy.WriterStop, null);
        }
    }

    // Read-only store discovery for the caller: returns only the tuple and pinned Host,
    // never the durable child/writer receipts. The receipt must come from the Host pipe.
    internal static RootDrainTarget ReadRootDrainTarget(string coordinationDirectory, ContractRegistry registry,
        string productVersion, string operationId)
    {
        AuthorityJson.Validate(registry, "Uuid", operationId);
        using var directory = DirectoryLease.Open(coordinationDirectory);
        var bytes = directory.Read(RecordFile) ?? throw Recovery();
        var record = ValidatePrevious(bytes, directory, registry, productVersion);
        var matches = record.RootDrainIntents.Where(value => value.OperationId == operationId).ToArray();
        if (matches.Length == 0) throw new ContractError("OperationConflict");
        if (matches.Length != 1) throw Recovery();
        var intent = matches[0];
        if (NativeIdentity.Current().UserSid != intent.Owner.UserSid || record.Process.UserSid != intent.Owner.UserSid)
            throw new ContractError("OwnerIdentityMismatch");
        var again = directory.Read(RecordFile);
        if (again is null || !again.AsSpan().SequenceEqual(bytes)) throw Recovery();
        return new(intent.Owner, intent.WorkspaceClaimId, record.Descriptor, record.Process);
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

    // The live writer authenticates the original tuple after settlement. This is an acknowledgement,
    // not a receipt: the Host stops the writer only after the peer has consumed it and closed.
    internal RootWriterReady ReadyRootDrainWriter(RootProcessClaim workspace, string operationId)
    {
        lock (sync)
        {
            if (workspace is null) throw new ContractError("OperationConflict");
            _ = RequireBoundOwner(workspace.Owner);
            AuthorityJson.Validate(registry, "Uuid", operationId);
            var intent = rootDrainIntents.SingleOrDefault(value => value.Owner == workspace.Owner) ??
                throw new ContractError("OperationConflict");
            RequireOriginalDrain(intent, workspace, operationId);
            if (intent.WriterStop is not null) throw new ContractError("OperationConflict");
            RequireRootControlWorkspace(workspace);
            RequireCompleteChildStop(intent);
            // A refused admission fence is returned to the live writer and no stop follows.
            _ = BeginRootDrain(workspace.Owner);
            return new RootWriterReady(1, "writer-ready", workspace.ClaimId);
        }
    }

    internal RootWriterStop StopRootDrainWriter(RootProcessClaim workspace, string operationId)
    {
        RootProcess writer;
        string? fenceError = null;
        lock (sync)
        {
            // The original tuple addresses exactly one frozen operation; a persisted receipt replays
            // byte-identically even though the stopped writer's live handle is already gone.
            if (workspace is null) throw new ContractError("OperationConflict");
            _ = RequireBoundOwner(workspace.Owner);
            AuthorityJson.Validate(registry, "Uuid", operationId);
            var existing = rootDrainIntents.SingleOrDefault(intent => intent.Owner == workspace.Owner) ??
                throw new ContractError("OperationConflict");
            RequireOriginalDrain(existing, workspace, operationId);
            if (existing.WriterStop is not null) return CopyWriterStop(existing.WriterStop);
            // The exact registered live writer claim is the only stop target.
            RequireRootControlWorkspace(workspace);
            RequireCompleteChildStop(existing);
            writer = liveProcesses[workspace.ClaimId];
            // The admission fence is re-affirmed exactly as DrainRoot does; a refusal is captured and never releases it.
            try { BeginRootDrain(workspace.Owner); }
            catch (ContractError error) { fenceError = error.Code; }
        }

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        (bool ParentExited, int? ExitCode, bool JobEmpty) observed = (false, null, false);
        try
        {
            writer.Stop(started, TimeSpan.FromSeconds(2));
            observed = writer.Observe();
        }
        catch (Exception error) when (error is ContractError or IOException or System.ComponentModel.Win32Exception or ObjectDisposedException)
        {
            // Not confirmed stopped; the receipt keeps the writer unresolved and settlement is never claimed.
        }

        RootWriterStop outcome;
        lock (sync)
        {
            var binding = workspace.Owner;
            if (disposed || !owners.Values.Any(owner => owner.Binding == binding)) throw new ContractError("OwnerEpochStale");
            var current = rootDrainIntents.SingleOrDefault(intent => intent.Owner == binding) ??
                throw new ContractError("OperationConflict");
            RequireOriginalDrain(current, workspace, operationId);
            if (current.WriterStop is not null) return CopyWriterStop(current.WriterStop);
            // Re-resolve the exact registered entry without an alive check: the leaf was just stopped and a
            // concurrent replacement must never be mistaken for it.
            if (workspace.State != "registered" || !processClaims.Contains(workspace) ||
                !liveProcesses.TryGetValue(workspace.ClaimId, out var live) || !ReferenceEquals(live, writer))
                throw new ContractError("OperationConflict");
            var receipt = new RootWriterStop(1,
                observed.ParentExited && observed.JobEmpty && observed.ExitCode is not null && fenceError is null
                    ? "writer-stopped" : "writer-unresolved",
                workspace.ClaimId, observed.ParentExited, observed.ExitCode, observed.JobEmpty, fenceError, null);
            // Preflight the complete wire response before the record publication.
            _ = RootWriterResponseBytes(new(1, new string('0', 64), operationId, receipt, null));
            try
            {
                RootDrainIntent[] nextDrains;
                if (observed.ParentExited && observed.JobEmpty && observed.ExitCode is not null)
                {
                    // A root-local metadata fault cannot invalidate proof that its exact owned leaf is empty.
                    RequireBoundOwner(binding, verifyRoot: false);
                    var ids = new HashSet<string>(StringComparer.Ordinal) { workspace.ClaimId };
                    var released = workspace.ExecutionResourceClaimIds.ToHashSet(StringComparer.Ordinal);
                    var nextResources = released.Count == 0 ? resourceClaims : resourceClaims.Select(claim => released.Contains(claim.ClaimId)
                        ? claim with { State = "released" } : claim).ToArray();
                    var nextAttempts = legacyAttempts.Select(attempt => attempt.ProcessClaimId == workspace.ClaimId
                        ? attempt with { Phase = "stopped", ExitCode = observed.ExitCode }
                        : attempt).ToArray();
                    nextResources = ReleaseStoppedLegacyProjects(nextResources, nextAttempts);
                    var nextProcesses = processClaims.Select(claim => claim.Owner == binding && ids.Contains(claim.ClaimId)
                        ? claim with { State = "stopped" } : claim).ToArray();
                    nextDrains = rootDrainIntents.Select(intent => ReferenceEquals(intent, current)
                        ? intent with { WriterStop = receipt } : intent).ToArray();
                    PublishProcessClaims(nextProcesses, nextResources, nextAttempts, nextDrains);
                    if (liveProcesses.Remove(workspace.ClaimId, out var stopped)) stopped.Dispose();
                }
                else
                {
                    // An unconfirmed writer keeps its registered claim; only the receipt is persisted.
                    nextDrains = rootDrainIntents.Select(intent => ReferenceEquals(intent, current)
                        ? intent with { WriterStop = receipt } : intent).ToArray();
                    PublishProcessClaims(processClaims, resourceClaims, legacyAttempts, nextDrains);
                }
                outcome = receipt;
            }
            catch (ContractError error)
            {
                // A publication failure has already faulted this authority; it is never replayed or reported durable.
                if (faulted) throw;
                // Otherwise the stopped writer is known, but the record cannot carry the settlement yet.
                var errored = receipt with { State = "writer-unresolved", ProcessRecordError = error.Code };
                var nextDrains = rootDrainIntents.Select(intent => ReferenceEquals(intent, current)
                    ? intent with { WriterStop = errored } : intent).ToArray();
                PublishProcessClaims(processClaims, resourceClaims, legacyAttempts, nextDrains);
                outcome = errored;
            }
        }
        return CopyWriterStop(outcome);
    }

    internal RootWriterStop QueryRootDrainWriter(RootProcessClaim workspace, string operationId)
    {
        lock (sync)
        {
            // Read-only: returns the persisted receipt byte-for-byte or refuses; it never stops or records.
            if (workspace is null) throw new ContractError("OperationConflict");
            _ = RequireBoundOwner(workspace.Owner);
            AuthorityJson.Validate(registry, "Uuid", operationId);
            var intent = rootDrainIntents.SingleOrDefault(value => value.Owner == workspace.Owner) ??
                throw new ContractError("OperationConflict");
            RequireOriginalDrain(intent, workspace, operationId);
            return CopyWriterStop(intent.WriterStop ?? throw new ContractError("OperationConflict"));
        }
    }

    // Read-only recovery inspection of the writer-stop receipt; it neither stops nor records anything.
    internal static RootWriterStop InspectRootDrainWriter(string coordinationDirectory, ContractRegistry registry, string productVersion,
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
        var receipt = intent.WriterStop ?? throw new ContractError("OperationConflict");
        var again = directory.Read(RecordFile);
        if (again is null || !again.AsSpan().SequenceEqual(bytes)) throw Recovery();
        return CopyWriterStop(receipt);
    }

    private static void RequireCompleteChildStop(RootDrainIntent intent)
    {
        if (intent.ChildStop is not { State: "children-stopped" } child ||
            child.UnresolvedProcessClaimIds.Length != 0 || child.ProcessRecordError is not null)
            throw new ContractError("OperationConflict");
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
        ResourceClaimIds = [.. intent.ResourceClaimIds], ChildStop = intent.ChildStop is null ? null : CopyChildStop(intent.ChildStop),
        WriterStop = intent.WriterStop is null ? null : CopyWriterStop(intent.WriterStop)
    };

    private static RootChildStop CopyChildStop(RootChildStop child) => child with
    {
        StoppedProcessClaimIds = [.. child.StoppedProcessClaimIds], UnresolvedProcessClaimIds = [.. child.UnresolvedProcessClaimIds],
        StoppedTerminalTargets = [.. child.StoppedTerminalTargets], UnresolvedTerminalTargets = [.. child.UnresolvedTerminalTargets]
    };

    private static RootWriterStop CopyWriterStop(RootWriterStop writer) => writer with { };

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

    internal static byte[] RootWriterResponseBytes(RootWriterPipeResponse response)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(response, AuthorityJson.Options);
        if (bytes.Length > WireJson.MaxFrameBytes) throw new ContractError("FrameTooLarge");
        return bytes;
    }

    internal static byte[] RootWriterReadyResponseBytes(RootWriterReadyPipeResponse response)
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
            if (intent.WriterStop is { } writerStop)
            {
                // A writer receipt exists only under a complete child receipt and only for the frozen writer claim.
                if (intent.ChildStop is not { } writerChild || writerChild.State != "children-stopped" ||
                    writerChild.UnresolvedProcessClaimIds.Length != 0 || writerChild.ProcessRecordError is not null ||
                    writerStop.SchemaVersion != 1 || writerStop.State is not ("writer-stopped" or "writer-unresolved")) throw Recovery();
                AuthorityJson.Validate(registry, "Uuid", writerStop.WriterClaimId);
                if (writerStop.WriterClaimId != intent.WorkspaceClaimId ||
                    !processes.TryGetValue(writerStop.WriterClaimId, out var writerClaim) || !writerClaim.WorkspaceWriter) throw Recovery();
                foreach (var code in new[] { writerStop.FenceError, writerStop.ProcessRecordError })
                {
                    if (code is null) continue;
                    try { AuthorityJson.Validate(registry, "OperationErrorCode", code); }
                    catch (ContractError) { throw Recovery(); }
                }
                if (writerStop.ParentExited != writerStop.ExitCode.HasValue) throw Recovery();
                var settledWriter = writerStop.ParentExited && writerStop.JobEmpty && writerStop.ExitCode is not null &&
                    writerStop.FenceError is null && writerStop.ProcessRecordError is null;
                if ((writerStop.State == "writer-stopped") != settledWriter) throw Recovery();
                if (writerStop.ProcessRecordError is not null && writerClaim.State != "registered") throw Recovery();
                if (writerClaim.State == "stopped" && writerStop.ProcessRecordError is null &&
                    !(writerStop.ParentExited && writerStop.JobEmpty)) throw Recovery();
            }
        }

        static bool SortedUnique(string[] values) => values.All(value => value is not null) &&
            values.Distinct(StringComparer.Ordinal).Count() == values.Length && values.SequenceEqual(values.Order(StringComparer.Ordinal));
    }
}
