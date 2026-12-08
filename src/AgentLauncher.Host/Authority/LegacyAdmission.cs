using System.Security.Cryptography;
using System.Text.Json.Serialization;
using AgentLauncher.Core;
using AgentLauncher.Host.Processes;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Windows;

namespace AgentLauncher.Host.Authority;

internal sealed record LegacyAttemptRecord(RootOwnerBinding Owner, Guid BridgeId, Guid AttemptId, string PlanDigest,
    LaunchItem Plan, string ExecutableDigest, string ProjectIdentity, string[] ExecutionResourceClaimIds,
    string Phase, string? ProcessClaimId, int? ExitCode, int BatchMemberCount)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LegacySharedProjectJoin? SharedProjectJoin { get; init; }
}

internal sealed partial class HostAuthority
{
    private LegacyAttemptRecord[] legacyAttempts = [];
    private readonly Dictionary<(string RootId, Guid AttemptId), DirectoryLease> legacyProjects = [];
    private readonly Dictionary<string, LegacyBatchCatalog> legacyCatalogs = new(StringComparer.Ordinal);

    private sealed record LegacyCatalogMember(LegacyBatchMember Identity, string ProjectIdentity);
    private sealed record LegacyCatalogBatch(Guid? HolderBatchId, Dictionary<Guid, LegacyCatalogMember> Members);
    private sealed record LegacyBatchCatalog(Guid BridgeId, Dictionary<Guid, LegacyCatalogBatch> Batches);

    internal static LegacyBridgeOwner LegacyOwner(RootOwnerBinding owner) => new(owner.RootId, owner.RestoreGeneration,
        owner.OwnerId, owner.OwnerEpoch, owner.UserSid, owner.HostAuthorityId, owner.AuthorityEpoch, owner.RootClaimId);
    internal static LegacyBridgeProcess LegacyProcess(ProcessEvidence process) => new(process.Identity.Pid, process.Identity.StartedAt,
        process.Identity.ExecutableDigest, process.CreationFileTime, process.UserSid, process.LogonSessionId, process.BootIdentity);

    internal LegacyAttemptSnapshot HoldLegacyAttempt(RootOwnerBinding binding, Guid bridgeId, LaunchItem plan,
        string planDigest, string executableDigest)
    {
        lock (sync)
        {
            var owner = RequireBoundOwner(binding);
            RequireLegacyPlan(plan, planDigest, executableDigest);
            if (plan.Shared) throw new ContractError("InvalidInput");
            if (bridgeId == Guid.Empty) throw new ContractError("InvalidInput");
            if (legacyCatalogs.ContainsKey(binding.RootId)) throw new ContractError("OperationConflict");
            var frozen = LaunchPlanDigest.Freeze(plan);
            var workspace = PhysicalDirectory.Workspace(frozen.Cwd);
            if (workspace.Key != frozen.Workspace.Key) throw new ContractError("OperationConflict");
            DirectoryLease? project = DirectoryLease.Open(workspace.Path);
            try
            {
                using var executable = new FileStream(frozen.Command.Executable, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (Convert.ToHexStringLower(SHA256.HashData(executable)) != executableDigest) throw new ContractError("OperationConflict");
                var sameRoot = legacyAttempts.Where(attempt => attempt.Owner.RootId == binding.RootId).ToArray();
                if (sameRoot.Length > 1) throw new ContractError("OperationConflict");
                var existing = sameRoot.SingleOrDefault();
                if (existing is not null)
                {
                    if (existing.BatchMemberCount != 1 || existing.Owner != binding || existing.BridgeId != bridgeId || existing.AttemptId != frozen.Id ||
                        existing.PlanDigest != planDigest || existing.ExecutableDigest != executableDigest || existing.ProjectIdentity != project.IdentityKey ||
                        LaunchPlanDigest.Compute(existing.Plan) != planDigest) throw new ContractError("OperationConflict");
                    if (!legacyProjects.TryGetValue((binding.RootId, frozen.Id), out var retained)) throw new ContractError("EvidenceIncomplete");
                    retained.Verify(); project.Verify();
                    return LegacySnapshot(existing);
                }
                RequireAdmission(owner);
                var operationId = frozen.Id.ToString("D");
                // A preexisting ordinary operation is not an enrollment permission, even when its shape matches.
                RequireUnusedLegacyOperations(binding, [frozen.Id]);
                var next = SharedResourceClaims.Plan(resourceClaims, binding, operationId, true, project.IdentityKey, null, out _);
                var added = next[resourceClaims.Length..];
                foreach (var claim in added) AuthorityJson.Validate(registry, "SharedResourceClaim", claim);
                var attempt = new LegacyAttemptRecord(binding, bridgeId, frozen.Id, planDigest, frozen, executableDigest, project.IdentityKey,
                    added.Select(claim => claim.ClaimId).ToArray(), "held", null, null, 1);
                LegacyAttemptRecord[] nextAttempts = [.. legacyAttempts, attempt];
                var bytes = RecordBytes(owners.Values.Select(root => root.Binding).ToArray(), next, volumeReservations, attempts: nextAttempts);
                project.Verify();
                try
                {
                    directory.Publish(RecordFile, bytes);
                    publishedRecord = bytes;
                    resourceClaims = next;
                    legacyAttempts = nextAttempts;
                    legacyProjects.Add((binding.RootId, frozen.Id), project);
                    project = null;
                    VerifyCurrent();
                    return LegacySnapshot(attempt);
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    faulted = true;
                    throw OwnershipError(error);
                }
                catch { faulted = true; throw; }
            }
            finally { project?.Dispose(); }
        }
    }

    internal void RegisterLegacyBatchCatalog(RootOwnerBinding binding, Guid bridgeId, IReadOnlyList<LegacyAttemptLaunch> primary,
        IReadOnlyList<LegacySharedBatchLaunch> sharedBatches)
    {
        var frozenPrimary = FreezeLegacyBatch(primary);
        var frozenShared = FreezeLegacySharedBatches(frozenPrimary, sharedBatches) ?? throw new ContractError("InvalidInput");
        var primaryId = frozenPrimary[0].Attempt.BatchId;
        var batches = new Dictionary<Guid, LegacyCatalogBatch> { [primaryId] = CatalogBatch(frozenPrimary, null) };
        var sharedProjects = frozenPrimary.Where(member => member.Attempt.Shared)
            .Select(member => batches[primaryId].Members[member.Attempt.Id].ProjectIdentity).ToHashSet(StringComparer.Ordinal);
        foreach (var batch in frozenShared)
        {
            var catalogBatch = CatalogBatch(batch.Members, batch.HolderBatchId);
            var project = catalogBatch.Members.Values.First().ProjectIdentity;
            if (!sharedProjects.Contains(project) || catalogBatch.Members.Values.Any(member => member.ProjectIdentity != project))
                throw new ContractError("OperationConflict");
            batches.Add(batch.Members[0].Attempt.BatchId, catalogBatch);
        }
        if (bridgeId == Guid.Empty || batches.ContainsKey(bridgeId) || batches.Values.Any(batch => batch.Members.ContainsKey(bridgeId)))
            throw new ContractError("OperationConflict");
        lock (sync)
        {
            RequireAdmission(RequireBoundOwner(binding));
            if (legacyCatalogs.Values.Any(catalog => catalog.BridgeId == bridgeId) ||
                legacyAttempts.Any(attempt => attempt.Owner.RootId == binding.RootId || attempt.BridgeId == bridgeId) ||
                !legacyCatalogs.TryAdd(binding.RootId, new(bridgeId, batches))) throw new ContractError("OperationConflict");
        }

        static LegacyCatalogBatch CatalogBatch(IReadOnlyList<LegacyAttemptLaunch> members, Guid? holder)
        {
            var byId = new Dictionary<Guid, LegacyCatalogMember>();
            foreach (var member in members)
            {
                using var project = OpenLegacyProject(member.Attempt);
                byId.Add(member.Attempt.Id, new(DescribeLegacyMember(member), project.IdentityKey));
            }
            return new(holder, byId);
        }
    }

    internal LegacyAttemptSnapshot[] HoldLegacyBatch(RootOwnerBinding binding, Guid bridgeId, IReadOnlyList<LegacyAttemptLaunch> batch) =>
        HoldLegacyBatchCore(binding, bridgeId, batch, null);

    internal LegacyAttemptSnapshot[] JoinLegacySharedBatch(RootOwnerBinding binding, Guid bridgeId, IReadOnlyList<LegacyAttemptLaunch> batch,
        LegacySharedProjectJoin join)
    {
        if (!LegacyAdmissionJson.ValidSharedProjectJoin(join)) throw new ContractError("OperationConflict");
        return HoldLegacyBatchCore(binding, bridgeId, batch, join);
    }

    private LegacyAttemptSnapshot[] HoldLegacyBatchCore(RootOwnerBinding binding, Guid bridgeId, IReadOnlyList<LegacyAttemptLaunch> batch,
        LegacySharedProjectJoin? join)
    {
        // Caller lists and argument arrays never remain the authorization source across a transaction.
        var frozen = FreezeLegacyBatch(batch);
        var batchId = frozen[0].Attempt.BatchId;
        var identities = frozen.ToDictionary(member => member.Attempt.Id, DescribeLegacyMember);
        lock (sync)
        {
            var owner = RequireBoundOwner(binding);
            if (bridgeId == Guid.Empty) throw new ContractError("InvalidInput");
            LegacyCatalogBatch? authorized = null;
            if (legacyCatalogs.TryGetValue(binding.RootId, out var catalog))
            {
                if (catalog.BridgeId != bridgeId || !catalog.Batches.TryGetValue(batchId, out authorized) ||
                    authorized.HolderBatchId != join?.HolderBatchId || authorized.Members.Count != frozen.Length ||
                    identities.Any(pair => !authorized.Members.TryGetValue(pair.Key, out var member) || member.Identity != pair.Value))
                    throw new ContractError("OperationConflict");
            }
            else if (join is not null) throw new ContractError("OperationConflict");

            var sameRoot = legacyAttempts.Where(value => value.Owner.RootId == binding.RootId).ToArray();
            var existing = sameRoot.Where(value => value.Plan.BatchId == batchId).ToArray();
            if (existing.Length == 0)
            {
                if (join is null && sameRoot.Length != 0) throw new ContractError("OperationConflict");
                RequireAdmission(owner);
                RequireUnusedLegacyOperations(binding, frozen.Select(item => item.Attempt.Id).Append(batchId));
            }
            var projects = new Dictionary<Guid, DirectoryLease>();
            var images = new List<FileStream>();
            try
            {
                foreach (var item in frozen)
                {
                    var project = OpenLegacyProject(item.Attempt);
                    projects.Add(item.Attempt.Id, project);
                    if (authorized is not null && authorized.Members[item.Attempt.Id].ProjectIdentity != project.IdentityKey)
                        throw new ContractError("OperationConflict");
                    var image = new FileStream(item.Attempt.Command.Executable, FileMode.Open, FileAccess.Read, FileShare.Read);
                    images.Add(image);
                    if (Convert.ToHexStringLower(SHA256.HashData(image)) != item.AgentExecutableSha256) throw new ContractError("OperationConflict");
                }
                if (existing.Length != 0)
                {
                    if (existing.Length != frozen.Length) throw new ContractError("OperationConflict");
                    foreach (var item in frozen)
                    {
                        var value = existing.SingleOrDefault(value => value.AttemptId == item.Attempt.Id);
                        if (value is null || value.Owner != binding || value.BridgeId != bridgeId || value.SharedProjectJoin != join ||
                            value.PlanDigest != identities[item.Attempt.Id].Attempt.PlanDigest ||
                            value.ExecutableDigest != item.AgentExecutableSha256 || value.ProjectIdentity != projects[item.Attempt.Id].IdentityKey ||
                            !legacyProjects.TryGetValue((binding.RootId, item.Attempt.Id), out var retained)) throw new ContractError("OperationConflict");
                        retained.Verify();
                    }
                    foreach (var project in projects.Values) project.Verify();
                    return frozen.Select(item => LegacySnapshot(existing.Single(value => value.AttemptId == item.Attempt.Id))).ToArray();
                }
                if (join is not null) RequireJoinableLegacyProject(binding, bridgeId, join, sameRoot, projects.Values);
                var next = resourceClaims;
                var references = new Dictionary<Guid, List<string>>();
                foreach (var item in frozen)
                {
                    next = SharedResourceClaims.Plan(next, binding, item.Attempt.Id.ToString("D"), true, null, null, out _);
                    AuthorityJson.Validate(registry, "SharedResourceClaim", next[^1]);
                    references.Add(item.Attempt.Id, [next[^1].ClaimId]);
                }
                if (join is not null)
                {
                    foreach (var reference in references.Values) reference.Add(join.Project.ClaimId);
                }
                else
                {
                    foreach (var group in frozen.GroupBy(item => projects[item.Attempt.Id].IdentityKey, StringComparer.Ordinal))
                    {
                        if (group.Count() > 1 && group.Any(item => !item.Attempt.Shared)) throw new ContractError("ResourceBusy");
                        if (next.Any(claim => claim.ResourceKind == "project" && claim.ResourceIdentity == group.Key && claim.State != "released"))
                            throw new ContractError("ResourceBusy");
                        var first = group.First();
                        var claim = new SharedResourceClaim(Guid.NewGuid().ToString("D"), binding.HostAuthorityId, binding.AuthorityEpoch, "project", group.Key,
                            binding.RootId, binding.RestoreGeneration, (first.Attempt.Shared ? batchId : first.Attempt.Id).ToString("D"),
                            binding.UserSid, checked(next[^1].FencingToken + 1), "resource-reservation", "held");
                        AuthorityJson.Validate(registry, "SharedResourceClaim", claim);
                        next = [.. next, claim];
                        foreach (var item in group) references[item.Attempt.Id].Add(claim.ClaimId);
                    }
                }
                var addedAttempts = frozen.Select(item => new LegacyAttemptRecord(binding, bridgeId, item.Attempt.Id, identities[item.Attempt.Id].Attempt.PlanDigest,
                    item.Attempt, item.AgentExecutableSha256, projects[item.Attempt.Id].IdentityKey, references[item.Attempt.Id].ToArray(), "held", null, null,
                    frozen.Length) { SharedProjectJoin = join }).ToArray();
                LegacyAttemptRecord[] nextAttempts = [.. legacyAttempts, .. addedAttempts];
                var bytes = RecordBytes(owners.Values.Select(root => root.Binding).ToArray(), next, volumeReservations, attempts: nextAttempts);
                foreach (var project in projects.Values) project.Verify();
                try
                {
                    directory.Publish(RecordFile, bytes);
                    publishedRecord = bytes; resourceClaims = next; legacyAttempts = nextAttempts;
                    foreach (var item in frozen) legacyProjects.Add((binding.RootId, item.Attempt.Id), projects[item.Attempt.Id]);
                    projects.Clear();
                    VerifyCurrent();
                    return addedAttempts.Select(LegacySnapshot).ToArray();
                }
                catch (Exception error) when (error is not OutOfMemoryException) { faulted = true; throw OwnershipError(error); }
                catch { faulted = true; throw; }
            }
            finally
            {
                foreach (var project in projects.Values) project.Dispose();
                foreach (var image in images) image.Dispose();
            }
        }
    }

    private void RequireUnusedLegacyOperations(RootOwnerBinding binding, IEnumerable<Guid> ids)
    {
        var operations = ids.Select(id => id.ToString("D")).ToHashSet(StringComparer.Ordinal);
        if (rootDrainAttempts.Values.Any(operations.Contains) || rootDrainIntents.Any(intent => operations.Contains(intent.OperationId)) ||
            resourceClaims.Any(claim => claim.RootId == binding.RootId && operations.Contains(claim.OperationId)) ||
            processClaims.Any(claim => claim.Owner.RootId == binding.RootId && operations.Contains(claim.OperationId)) ||
            volumeReservations.Any(reservation => reservation.RootId == binding.RootId && operations.Contains(reservation.OperationId)) ||
            legacyAttempts.Any(attempt => attempt.Owner.RootId == binding.RootId &&
                (operations.Contains(attempt.AttemptId.ToString("D")) || operations.Contains(attempt.Plan.BatchId.ToString("D")))))
            throw new ContractError("OperationConflict");
    }

    private void RequireOrdinaryOperation(RootOwnerBinding binding, string operationId)
    {
        if (rootDrainAttempts.ContainsValue(operationId) || rootDrainIntents.Any(intent => intent.OperationId == operationId) ||
            legacyAttempts.Any(attempt => attempt.Owner == binding && (attempt.AttemptId.ToString("D") == operationId ||
            attempt.BatchMemberCount > 1 && attempt.Plan.BatchId.ToString("D") == operationId)))
            throw new ContractError("OperationConflict");
    }

    private void RequireJoinableLegacyProject(RootOwnerBinding binding, Guid bridgeId, LegacySharedProjectJoin join,
        LegacyAttemptRecord[] sameRoot, IEnumerable<DirectoryLease> projects)
    {
        var claim = resourceClaims.SingleOrDefault(value => value.ClaimId == join.Project.ClaimId);
        var holders = sameRoot.Where(attempt => IsLegacyProjectHolder(attempt, binding, bridgeId, join.HolderBatchId, join.Project)).ToArray();
        if (claim is null || claim.State != "held" || ReferenceFor(claim) != join.Project ||
            !claim.BelongsTo(binding, join.HolderBatchId.ToString("D")) || holders.Length == 0 ||
            projects.Any(project => project.IdentityKey != claim.ResourceIdentity)) throw new ContractError("OperationConflict");
        foreach (var holder in holders)
        {
            if (!legacyProjects.TryGetValue((binding.RootId, holder.AttemptId), out var retained)) throw new ContractError("EvidenceIncomplete");
            retained.Verify();
        }
    }

    internal static DirectoryLease OpenLegacyProject(LaunchItem plan)
    {
        var workspace = PhysicalDirectory.Workspace(plan.Cwd);
        if (workspace.Key != plan.Workspace.Key) throw new ContractError("OperationConflict");
        return DirectoryLease.Open(workspace.Path);
    }

    internal static LegacyBatchMember DescribeLegacyMember(LegacyAttemptLaunch member) =>
        new(new(member.Attempt.Id, LaunchPlanDigest.Compute(member.Attempt)), member.AgentExecutableSha256);

    internal static LegacySharedBatch[]? DescribeLegacySharedBatches(IReadOnlyList<LegacySharedBatchLaunch>? batches) =>
        batches?.Select(batch => new LegacySharedBatch(batch.Members[0].Attempt.BatchId, batch.HolderBatchId,
            batch.Members.Select(DescribeLegacyMember).ToArray())).ToArray();

    internal static LegacySharedBatchLaunch[]? FreezeLegacySharedBatches(LegacyAttemptLaunch[]? primary,
        IReadOnlyList<LegacySharedBatchLaunch>? sharedBatches)
    {
        if (sharedBatches is null) return null;
        var supplied = sharedBatches.ToArray();
        if (primary is null || supplied.Length is < 1 or > ResourcePolicy.MaxConcurrentAgents || supplied.Any(batch => batch is null))
            throw new ContractError("InvalidInput");
        var frozen = supplied.Select(batch => new LegacySharedBatchLaunch(batch.HolderBatchId, FreezeLegacyBatch(batch.Members))).ToArray();
        var members = primary.Select(DescribeLegacyMember).ToArray();
        if (frozen.Any(batch => batch.HolderBatchId != primary[0].Attempt.BatchId || batch.Members.Any(member => !member.Attempt.Shared)) ||
            !LegacyAdmissionJson.ValidSharedBatches(members, DescribeLegacySharedBatches(frozen), members[0].Attempt))
            throw new ContractError("OperationConflict");
        return frozen;
    }

    internal static LegacyAttemptLaunch[] FreezeLegacyBatch(IReadOnlyList<LegacyAttemptLaunch> batch)
    {
        if (batch is null) throw new ContractError("InvalidInput");
        var supplied = batch.ToArray();
        if (supplied.Length is < 2 or > ResourcePolicy.MaxConcurrentAgents || supplied.Any(item => item is null || item.Attempt is null))
            throw new ContractError("InvalidInput");
        var frozen = supplied.Select(item => new LegacyAttemptLaunch(LaunchPlanDigest.Freeze(item.Attempt), item.AgentExecutableSha256)).ToArray();
        foreach (var item in frozen) RequireLegacyPlan(item.Attempt, LaunchPlanDigest.Compute(item.Attempt), item.AgentExecutableSha256);
        var batchId = frozen[0].Attempt.BatchId;
        if (frozen.Any(item => item.Attempt.BatchId != batchId || item.Attempt.Id == batchId) || frozen.Select(item => item.Attempt.Id).Distinct().Count() != frozen.Length)
            throw new ContractError("OperationConflict");
        return frozen;
    }

    internal LegacyAttemptSnapshot QueryLegacyAttempt(RootOwnerBinding binding, Guid bridgeId, LegacyAttemptKey attempt)
    {
        lock (sync)
        {
            return LegacySnapshot(RequireLegacyAttempt(binding, bridgeId, attempt));
        }
    }

    internal LegacyAttemptSnapshot CreateLegacyAttempt(RootOwnerBinding binding, Guid bridgeId, LegacyAttemptKey key,
        IReadOnlyList<Job> legacyJobs)
    {
        lock (sync)
        {
            var attempt = RequireLegacyAttempt(binding, bridgeId, key);
            RequireAdmission(RequireBoundOwner(binding));
            if (attempt.Phase != "held") throw new ContractError("OperationConflict");
            if (legacyJobs.Count != 2 || legacyJobs[1].Members().Length != 0) throw new ContractError("OperationConflict");
            if (!legacyProjects.TryGetValue((binding.RootId, key.AttemptId), out var project)) throw new ContractError("EvidenceIncomplete");
            project.Verify();
            if (PhysicalDirectory.Workspace(attempt.Plan.Cwd).Key != attempt.Plan.Workspace.Key) throw new ContractError("OperationConflict");
            RequireNewProcessOperation(binding, key.AttemptId.ToString("D"));
            var resources = RequireExecutionResources(binding, key.AttemptId.ToString("D"), ProcessResources(attempt, resourceClaims));
            var process = RootProcess.Prepare(binding, Process, key.AttemptId.ToString("D"), attempt.Plan.Command,
                attempt.Plan.Cwd, legacyJobs, attempt.ExecutableDigest, null, resources, false);
            try { liveProcesses.Add(process.Claim.ClaimId, process); }
            catch { process.Dispose(); throw; }
            var next = attempt with { Phase = "registered", ProcessClaimId = process.Claim.ClaimId };
            try
            {
                project.Verify();
                PublishProcessClaims([.. processClaims, process.Claim], attempts: ReplaceLegacyAttempt(next));
            }
            catch
            {
                // No resume happened. Preserve uncertain bytes and occupied resources, but never leave an unclaimed live child.
                process.Stop(System.Diagnostics.Stopwatch.GetTimestamp(), TimeSpan.FromSeconds(2));
                liveProcesses.Remove(process.Claim.ClaimId);
                process.Dispose();
                throw;
            }
            return LegacySnapshot(next);
        }
    }

    internal LegacyAttemptSnapshot ResumeLegacyAttempt(RootOwnerBinding binding, Guid bridgeId, LegacyAttemptKey key)
    {
        lock (sync)
        {
            var attempt = RequireLegacyAttempt(binding, bridgeId, key);
            RequireAdmission(RequireBoundOwner(binding));
            if (attempt.Phase != "registered" || attempt.ProcessClaimId is not { } id || !liveProcesses.TryGetValue(id, out var process))
                throw new ContractError("OperationConflict");
            if (!legacyProjects.TryGetValue((binding.RootId, key.AttemptId), out var project)) throw new ContractError("EvidenceIncomplete");
            project.Verify();
            var submitted = attempt with { Phase = "resume-requested" };
            PublishProcessClaims(processClaims, attempts: ReplaceLegacyAttempt(submitted));
            // Durable intent forbids retry even if the OS operation or its following commit is uncertain.
            process.Resume();
            var running = submitted with { Phase = "running" };
            PublishProcessClaims(processClaims, attempts: ReplaceLegacyAttempt(running));
            return LegacySnapshot(running);
        }
    }

    internal LegacyAttemptSnapshot StopLegacyAttempt(RootOwnerBinding binding, Guid bridgeId, LegacyAttemptKey key)
    {
        string id;
        lock (sync)
        {
            // The original owned handles still permit a targeted stop after a persistence fault.
            if (disposed) throw new ContractError("OwnerEpochStale");
            var attempt = FindLegacyAttempt(binding, bridgeId, key);
            if (attempt.Phase == "stopped") return LegacySnapshot(attempt);
            id = attempt.ProcessClaimId ?? throw new ContractError("EvidenceIncomplete");
        }
        StopRootProcess(binding, id);
        return QueryLegacyAttempt(binding, bridgeId, key);
    }

    private LegacyAttemptRecord RequireLegacyAttempt(RootOwnerBinding binding, Guid bridgeId, LegacyAttemptKey key)
    {
        RequireBoundOwner(binding);
        return FindLegacyAttempt(binding, bridgeId, key);
    }

    private LegacyAttemptRecord FindLegacyAttempt(RootOwnerBinding binding, Guid bridgeId, LegacyAttemptKey key)
    {
        if (!LegacyAdmissionJson.ValidAttempt(key) || bridgeId == Guid.Empty) throw new ContractError("InvalidInput");
        var attempt = legacyAttempts.SingleOrDefault(value => value.Owner.RootId == binding.RootId && value.AttemptId == key.AttemptId)
            ?? throw new ContractError("EvidenceIncomplete");
        if (attempt.Owner != binding || attempt.BridgeId != bridgeId || attempt.PlanDigest != key.PlanDigest) throw new ContractError("OperationConflict");
        return attempt;
    }

    private LegacyAttemptRecord[] ReplaceLegacyAttempt(LegacyAttemptRecord next) =>
        legacyAttempts.Select(attempt => attempt.Owner.RootId == next.Owner.RootId && attempt.AttemptId == next.AttemptId ? next : attempt).ToArray();

    private LegacyAttemptSnapshot LegacySnapshot(LegacyAttemptRecord attempt)
    {
        var resources = resourceClaims.Where(claim => attempt.ExecutionResourceClaimIds.Contains(claim.ClaimId, StringComparer.Ordinal)).ToArray();
        var stopped = attempt.Phase == "stopped";
        if (resources.Length != 2 || resources.Any(claim => !ValidLegacyResource(attempt, claim, legacyAttempts)))
            throw new ContractError("EvidenceIncomplete");
        var processClaim = attempt.ProcessClaimId is null ? null : processClaims.SingleOrDefault(value => value.ClaimId == attempt.ProcessClaimId);
        bool? exited = stopped ? true : null;
        bool? empty = stopped ? true : null;
        int? exitCode = attempt.ExitCode;
        if (attempt.ProcessClaimId is { } id && !stopped)
        {
            if (processClaim is null || !liveProcesses.TryGetValue(id, out var process)) throw new ContractError("EvidenceIncomplete");
            var observed = process.Observe();
            exited = observed.ParentExited; empty = observed.JobEmpty; exitCode = observed.ExitCode;
        }
        return new(new(attempt.AttemptId, attempt.PlanDigest), LegacyOwner(attempt.Owner), attempt.AttemptId.ToString("D"), attempt.Phase,
            resources.Select(ReferenceFor).ToArray(),
            attempt.ProcessClaimId, processClaim is null ? null : LegacyProcess(processClaim.Process),
            attempt.Phase switch { "running" => "resumed", "resume-requested" => "submitted", "stopped" => "stopped", _ => "not-submitted" },
            exited, exitCode, empty);
    }

    internal static void RequireLegacyPlan(LaunchItem plan, string digest, string executableDigest)
    {
        try { LegacyAdmissionJson.RequirePlan(plan); }
        catch (InvalidDataException) { throw new ContractError("InvalidInput"); }
        if (!LegacyAdmissionJson.Digest(digest, true) || !LegacyAdmissionJson.Digest(executableDigest) ||
            LaunchPlanDigest.Compute(plan) != digest || !Path.IsPathFullyQualified(plan.Cwd) ||
            !Path.IsPathFullyQualified(plan.Command.Executable) || !plan.Command.Executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            plan.Cwd.StartsWith("\\\\", StringComparison.Ordinal) || plan.Command.Executable.StartsWith("\\\\", StringComparison.Ordinal))
            throw new ContractError("OperationConflict");
    }

    private static string[] ProcessResources(LegacyAttemptRecord attempt, SharedResourceClaim[] resources) =>
        resources.Where(claim => attempt.ExecutionResourceClaimIds.Contains(claim.ClaimId, StringComparer.Ordinal) &&
            (!attempt.Plan.Shared || claim.ResourceKind == "agent-slot")).Select(claim => claim.ClaimId).ToArray();

    private static LegacyResourceReference ReferenceFor(SharedResourceClaim resource) =>
        new(resource.ClaimId, resource.ResourceKind, resource.ResourceIdentity, resource.FencingToken);

    private static bool IsLegacyProjectHolder(LegacyAttemptRecord attempt, RootOwnerBinding owner, Guid bridgeId,
        Guid holderBatchId, LegacyResourceReference project) => attempt.Owner == owner && attempt.BridgeId == bridgeId &&
        attempt.SharedProjectJoin is null && attempt.Plan.Shared && attempt.Plan.BatchId == holderBatchId &&
        attempt.ProjectIdentity == project.ResourceIdentity && attempt.ExecutionResourceClaimIds.Contains(project.ClaimId, StringComparer.Ordinal);

    private static bool ValidLegacyResource(LegacyAttemptRecord attempt, SharedResourceClaim claim, LegacyAttemptRecord[] attempts)
    {
        if (claim.HostAuthorityId != attempt.Owner.HostAuthorityId || claim.AuthorityEpoch != attempt.Owner.AuthorityEpoch) return false;
        if (claim.ResourceKind == "agent-slot")
            return claim.ResourceIdentity == "machine" && claim.BelongsTo(attempt.Owner, attempt.AttemptId.ToString("D")) &&
                claim.State == (attempt.Phase == "stopped" ? "released" : "held");
        if (claim.ResourceKind != "project" || claim.ResourceIdentity != attempt.ProjectIdentity) return false;
        var users = attempts.Where(value => value.ExecutionResourceClaimIds.Contains(claim.ClaimId, StringComparer.Ordinal)).ToArray();
        if (!attempt.Plan.Shared)
            return attempt.SharedProjectJoin is null && claim.BelongsTo(attempt.Owner, attempt.AttemptId.ToString("D")) &&
                users.Length == 1 && claim.State == (attempt.Phase == "stopped" ? "released" : "held");
        var holderBatchId = attempt.SharedProjectJoin?.HolderBatchId ?? attempt.Plan.BatchId;
        var expectedJoin = new LegacySharedProjectJoin(holderBatchId, ReferenceFor(claim));
        return claim.BelongsTo(attempt.Owner, holderBatchId.ToString("D")) &&
            users.Any(value => IsLegacyProjectHolder(value, attempt.Owner, attempt.BridgeId, holderBatchId, expectedJoin.Project)) &&
            users.All(value => value.Owner == attempt.Owner && value.BridgeId == attempt.BridgeId && value.Plan.Shared &&
                value.ProjectIdentity == attempt.ProjectIdentity && (value.Plan.BatchId == holderBatchId
                    ? value.SharedProjectJoin is null : value.SharedProjectJoin == expectedJoin)) &&
            claim.State == (users.All(value => value.Phase == "stopped") ? "released" : "held");
    }

    private static SharedResourceClaim[] ReleaseStoppedLegacyProjects(SharedResourceClaim[] resources, LegacyAttemptRecord[] attempts) =>
        resources.Select(claim => claim.ResourceKind == "project" && claim.State == "held" &&
            attempts.Any(attempt => attempt.Plan.Shared && attempt.ExecutionResourceClaimIds.Contains(claim.ClaimId, StringComparer.Ordinal)) &&
            attempts.Where(attempt => attempt.ExecutionResourceClaimIds.Contains(claim.ClaimId, StringComparer.Ordinal)).All(attempt => attempt.Phase == "stopped")
            ? claim with { State = "released" } : claim).ToArray();

    private static void ValidateLegacyAttempts(LegacyAttemptRecord[] attempts, IReadOnlyDictionary<string, RootOwnerBinding> roots,
        SharedResourceClaim[] resources, RootProcessClaim[] processes, VolumeReservation[] reservations)
    {
        var bridgeRoots = new Dictionary<Guid, string>();
        var attemptIds = new HashSet<(string RootId, Guid AttemptId)>();
        if (attempts.Any(attempt => attempt is null || attempt.Owner is null || attempt.Plan is null || attempt.ExecutionResourceClaimIds is null)) throw Recovery();
        foreach (var group in attempts.GroupBy(attempt => attempt.Owner.RootId, StringComparer.Ordinal))
            ValidateLegacyBatches(group, resources, processes, reservations);
        foreach (var attempt in attempts)
        {
            if (attempt is null || attempt.Owner is null || !roots.TryGetValue(attempt.Owner.RootId, out var owner) || owner != attempt.Owner ||
                attempt.BridgeId == Guid.Empty || bridgeRoots.TryGetValue(attempt.BridgeId, out var bridgeRoot) && bridgeRoot != owner.RootId ||
                !attemptIds.Add((owner.RootId, attempt.AttemptId)) || attempt.AttemptId == Guid.Empty || attempt.Plan is null || attempt.Plan.Id != attempt.AttemptId ||
                attempt.Phase is not ("held" or "registered" or "resume-requested" or "running" or "stopped") ||
                (attempt.Phase == "held" ? attempt.ProcessClaimId is not null : !LegacyAdmissionJson.Uuid(attempt.ProcessClaimId)) ||
                (attempt.Phase == "stopped" ? attempt.ExitCode is null : attempt.ExitCode is not null) ||
                string.IsNullOrWhiteSpace(attempt.ProjectIdentity) || attempt.ExecutionResourceClaimIds is not { Length: 2 } ||
                attempt.ExecutionResourceClaimIds.Any(id => !LegacyAdmissionJson.Uuid(id)) ||
                attempt.ExecutionResourceClaimIds.Distinct(StringComparer.Ordinal).Count() != 2) throw Recovery();
            bridgeRoots[attempt.BridgeId] = owner.RootId;
            RequireLegacyPlan(attempt.Plan, attempt.PlanDigest, attempt.ExecutableDigest);
            var claims = resources.Where(claim => attempt.ExecutionResourceClaimIds.Contains(claim.ClaimId, StringComparer.Ordinal)).ToArray();
            if (claims.Length != 2 || claims.Any(claim => !ValidLegacyResource(attempt, claim, attempts)) ||
                claims.Count(claim => claim.ResourceKind == "agent-slot") != 1 || claims.Count(claim => claim.ResourceKind == "project") != 1) throw Recovery();
            var linked = processes.Where(process => process.Owner.RootId == owner.RootId && process.OperationId == attempt.AttemptId.ToString("D")).ToArray();
            if (attempt.Phase == "held") { if (linked.Length != 0) throw Recovery(); }
            else if (linked.Length != 1 || linked[0].ClaimId != attempt.ProcessClaimId || linked[0].Owner != owner ||
                linked[0].State != (attempt.Phase == "stopped" ? "stopped" : "registered") || linked[0].WorkspaceWriter || linked[0].Terminal is not null ||
                linked[0].Process.Identity.ExecutableDigest != attempt.ExecutableDigest ||
                !linked[0].ExecutionResourceClaimIds.SequenceEqual(ProcessResources(attempt, resources))) throw Recovery();
        }
        var sharedProjects = attempts.Where(attempt => attempt.Plan.Shared).SelectMany(attempt => attempt.ExecutionResourceClaimIds)
            .Where(id => resources.Any(resource => resource.ClaimId == id && resource.ResourceKind == "project")).ToHashSet(StringComparer.Ordinal);
        if (processes.Any(process => process.ExecutionResourceClaimIds.Any(sharedProjects.Contains))) throw Recovery();
    }

    private static void ValidateLegacyBatches(IGrouping<string, LegacyAttemptRecord> root, SharedResourceClaim[] resources,
        RootProcessClaim[] processes, VolumeReservation[] reservations)
    {
        var attempts = root.ToArray();
        var primary = attempts.Where(attempt => attempt.SharedProjectJoin is null).Select(attempt => attempt.Plan.BatchId).Distinct().ToArray();
        if (attempts.Length > ResourcePolicy.MaxConcurrentAgents || attempts.Select(attempt => attempt.BridgeId).Distinct().Count() != 1 ||
            attempts.Select(attempt => attempt.PlanDigest).Distinct(StringComparer.Ordinal).Count() != attempts.Length || primary.Length != 1)
            throw Recovery();
        var batches = attempts.ToLookup(attempt => attempt.Plan.BatchId);
        if (attempts.Length > 1 && attempts.Any(attempt => batches.Contains(attempt.AttemptId) || attempt.AttemptId == attempt.BridgeId ||
            attempt.Plan.BatchId == attempt.BridgeId)) throw Recovery();
        foreach (var batch in batches)
        {
            var count = batch.Count();
            var join = batch.First().SharedProjectJoin;
            if (batch.Any(attempt => attempt.BatchMemberCount != count || attempt.SharedProjectJoin != join)) throw Recovery();
            if (batch.Key == primary[0])
            {
                if (join is not null || count == 1 && (attempts.Length != 1 || batch.First().Plan.Shared)) throw Recovery();
            }
            else if (count < 2 || !LegacyAdmissionJson.ValidSharedProjectJoin(join) || join!.HolderBatchId != primary[0] ||
                batch.Any(attempt => !attempt.Plan.Shared)) throw Recovery();
        }

        var batchOperations = attempts.Length == 1 ? new HashSet<string>(StringComparer.Ordinal) :
            batches.Select(batch => batch.Key.ToString("D")).ToHashSet(StringComparer.Ordinal);
        var operations = attempts.Select(attempt => attempt.AttemptId.ToString("D")).Concat(batchOperations).ToHashSet(StringComparer.Ordinal);
        var claimIds = attempts.SelectMany(attempt => attempt.ExecutionResourceClaimIds).ToHashSet(StringComparer.Ordinal);
        if (resources.Any(claim => claim.RootId == root.Key && operations.Contains(claim.OperationId) && !claimIds.Contains(claim.ClaimId)) ||
            processes.Any(process => process.Owner.RootId == root.Key && batchOperations.Contains(process.OperationId)) ||
            reservations.Any(reservation => reservation.RootId == root.Key && operations.Contains(reservation.OperationId))) throw Recovery();
    }
}
