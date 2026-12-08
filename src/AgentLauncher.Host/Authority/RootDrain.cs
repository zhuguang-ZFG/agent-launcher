using System.Text.Json;
using AgentLauncher.Host.Processes;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Host.Transport;

namespace AgentLauncher.Host.Authority;

// An admission barrier and frozen ownership set, never a claim that execution or output has finished.
internal sealed record RootDrainIntent(int SchemaVersion, RootOwnerBinding Owner, string OperationId, string WorkspaceClaimId,
    string State, string[] ProcessClaimIds, TerminalTarget[] TerminalTargets, string[] ResourceClaimIds);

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
    { ProcessClaimIds = [.. intent.ProcessClaimIds], TerminalTargets = [.. intent.TerminalTargets], ResourceClaimIds = [.. intent.ResourceClaimIds] };

    internal static byte[] RootPipeResponseBytes(RootPipeResponse response)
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
        }

        static bool SortedUnique(string[] values) => values.All(value => value is not null) &&
            values.Distinct(StringComparer.Ordinal).Count() == values.Length && values.SequenceEqual(values.Order(StringComparer.Ordinal));
    }
}
