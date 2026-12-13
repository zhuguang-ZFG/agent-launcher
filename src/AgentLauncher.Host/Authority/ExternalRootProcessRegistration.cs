using AgentLauncher.Host.Processes;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Windows;
using AgentLauncher.Host.Transport;

namespace AgentLauncher.Host.Authority;

internal sealed partial class HostAuthority
{
    internal void AuthorizeExternalRootProcessRegistration(ProcessEvidence peer, RootOwnerBinding owner)
    {
        lock (sync) RequireRootOwnerPeer(owner, peer);
    }

    internal RootProcessClaim RegisterExternalRootProcess(ProcessEvidence peer, RootProcessClaim requested, long sourceJobHandle)
    {
        lock (sync)
        {
            RequireRootOwnerPeer(requested.Owner, peer);
            AuthorityJson.Validate(registry, "Uuid", requested.ClaimId);
            AuthorityJson.Validate(registry, "Uuid", requested.OperationId);
            if (requested.RootOwnerProcess != peer || requested.State != "registered" ||
                requested.ExternalStage != "not-started" || requested.Terminal is not null)
                throw new ContractError("OwnerIdentityMismatch");

            var existing = processClaims.SingleOrDefault(claim => claim.ClaimId == requested.ClaimId);
            if (existing is not null)
            {
                if (existing.Owner != requested.Owner || existing.OperationId != requested.OperationId ||
                    existing.Process != requested.Process || existing.RootOwnerProcess != peer ||
                    existing.WorkspaceWriter != requested.WorkspaceWriter || existing.Terminal != requested.Terminal ||
                    existing.State != "registered" ||
                    !existing.ExecutionResourceClaimIds.SequenceEqual(requested.ExecutionResourceClaimIds))
                    throw new ContractError("OperationConflict");
                if (externalProcesses.ContainsKey(existing.ClaimId)) return existing;
                var reacquired = ExternalRootProcessCustody.Capture(peer, Process, requested, sourceJobHandle);
                try { externalProcesses.Add(existing.ClaimId, reacquired); }
                catch { reacquired.Dispose(); throw; }
                return existing;
            }
            RequireExternalProcessAdmission(requested.Owner);
            RequireOrdinaryOperation(requested.Owner, requested.OperationId);
            RequireNewProcessOperation(requested.Owner, requested.OperationId);
            if (requested.WorkspaceWriter && processClaims.Any(claim => claim.Owner == requested.Owner &&
                    claim.WorkspaceWriter && claim.State == "registered"))
                throw new ContractError("ResourceBusy");
            var resources = RequireExecutionResources(requested.Owner, requested.OperationId,
                requested.ExecutionResourceClaimIds);
            if (!resources.SequenceEqual(requested.ExecutionResourceClaimIds))
                throw new ContractError("OperationConflict");

            var custody = ExternalRootProcessCustody.Capture(peer, Process, requested, sourceJobHandle);
            var retained = false;
            try
            {
                externalProcesses.Add(requested.ClaimId, custody);
                retained = true;
                PublishExternalProcessClaims([.. processClaims, requested], resourceClaims);
                return requested;
            }
            catch
            {
                if (retained) externalProcesses.Remove(requested.ClaimId);
                custody.Dispose();
                throw;
            }
        }
    }

    internal bool ForgetExternalRootProcessCustodyForTest(string claimId)
    {
        lock (sync)
        {
            if (!externalProcesses.Remove(claimId, out var custody)) return false;
            custody.Dispose();
            return true;
        }
    }

    internal RootProcessClaim BeginExternalRootProcessResume(ProcessEvidence peer, RootOwnerBinding owner,
        string claimId, string operationId)
    {
        lock (sync)
        {
            RequireRootOwnerPeer(owner, peer);
            var claim = RequireExternalProcess(owner, claimId, operationId);
            if (!externalProcesses.ContainsKey(claimId)) throw Recovery();
            if (claim.ExternalStage is "resume-intent" or "resume-reported") return claim;
            if (claim.ExternalStage != "not-started" || claim.State != "registered")
                throw new ContractError("OperationConflict");
            RequireExternalProcessAdmission(owner);
            var next = processClaims.Select(value => value.ClaimId == claimId
                ? value with { ExternalStage = "resume-intent" } : value).ToArray();
            PublishExternalProcessClaims(next, resourceClaims);
            return next.Single(value => value.ClaimId == claimId);
        }
    }

    internal RootProcessClaim CompleteExternalRootProcessResume(ProcessEvidence peer, RootOwnerBinding owner,
        string claimId, string operationId)
    {
        lock (sync)
        {
            RequireRootOwnerPeer(owner, peer);
            var claim = RequireExternalProcess(owner, claimId, operationId);
            if (claim.ExternalStage == "resume-reported") return claim;
            if (claim.ExternalStage != "resume-intent" || claim.State != "registered" ||
                !externalProcesses.ContainsKey(claimId))
                throw new ContractError("OperationConflict");
            var next = processClaims.Select(value => value.ClaimId == claimId
                ? value with { ExternalStage = "resume-reported" } : value).ToArray();
            PublishExternalProcessClaims(next, resourceClaims);
            return next.Single(value => value.ClaimId == claimId);
        }
    }

    internal RootProcessClaim QueryExternalRootProcess(ProcessEvidence peer, RootOwnerBinding owner,
        string claimId, string operationId)
    {
        lock (sync)
        {
            RequireRootOwnerPeer(owner, peer);
            return RequireExternalProcess(owner, claimId, operationId);
        }
    }

    internal RootProcessClaim ConfirmExternalWorkspaceStartup(ProcessEvidence peer, RootOwnerBinding owner,
        string claimId, string operationId)
    {
        lock (sync)
        {
            RequireRootOwnerPeer(owner, peer);
            var claim = RequireExternalProcess(owner, claimId, operationId);
            if (claim.State != "registered" || claim.ExternalStage != "resume-reported" ||
                !claim.WorkspaceWriter)
                throw new ContractError("OperationConflict");
            if (!externalProcesses.ContainsKey(claimId))
                throw HostAuthority.Recovery();
            RequireExternalProcessAdmission(owner);
            NativeIdentity.Verify(peer);
            NativeIdentity.Verify(claim.Process);
            if (claim.RootOwnerProcess is not null) NativeIdentity.Verify(claim.RootOwnerProcess);
            return claim;
        }
    }

    internal RootDrainIntent BeginExternalRootDrainOperation(ProcessEvidence peer, RootOwnerBinding owner,
        string workspaceClaimId, string operationId)
    {
        lock (sync)
        {
            RequireRootOwnerPeer(owner, peer);
            AuthorityJson.Validate(registry, "Uuid", workspaceClaimId);
            AuthorityJson.Validate(registry, "Uuid", operationId);
            var existing = rootDrainIntents.SingleOrDefault(intent => intent.Owner == owner);
            if (existing is not null)
            {
                if (existing.OperationId != operationId || existing.WorkspaceClaimId != workspaceClaimId)
                    throw new ContractError("OperationConflict");
                return CopyDrain(existing);
            }
            if (rootDrainAttempts.ContainsKey(owner)) throw Recovery();
            RequireExternalProcessAdmission(owner);
            var workspace = processClaims.SingleOrDefault(claim => claim.ClaimId == workspaceClaimId && claim.Owner == owner);
            if (workspace is null || workspace.RootOwnerProcess != peer || !workspace.WorkspaceWriter ||
                workspace.State != "registered") throw new ContractError("OperationConflict");
            if (processClaims.Any(claim => claim.Owner == owner && claim.State == "registered" &&
                    (claim.ExternalStage is "resume-intent" or "stop-intent")))
                throw new ContractError("ResourceBusy");
            RequireUnusedDrainOperation(operationId);
            var pending = processClaims.Where(claim => claim.Owner == owner && claim.State == "registered").ToArray();
            if (pending.Any(claim => claim.RootOwnerProcess != peer || !externalProcesses.ContainsKey(claim.ClaimId)))
                throw Recovery();
            var intent = new RootDrainIntent(1, owner, operationId, workspaceClaimId, "draining",
                pending.Select(claim => claim.ClaimId).Order(StringComparer.Ordinal).ToArray(),
                pending.Where(claim => claim.Terminal is not null).Select(claim => claim.Terminal!)
                    .OrderBy(target => target.TerminalId, StringComparer.Ordinal).ThenBy(target => target.TerminalGeneration)
                    .ThenBy(target => target.ProcessClaimId, StringComparer.Ordinal).ToArray(),
                resourceClaims.Where(claim => claim.RootId == owner.RootId && (claim.State is "held" or "unknown"))
                    .Select(claim => claim.ClaimId).Order(StringComparer.Ordinal).ToArray());
            _ = RootPipeResponseBytes(new(1, new string('0', 64), operationId, intent, null));
            var next = rootDrainIntents.Append(intent).ToArray();
            rootDrainAttempts.Add(owner, operationId);
            PublishExternalProcessClaims(processClaims, resourceClaims, next);
            return CopyDrain(intent);
        }
    }

    internal RootDrainIntent QueryExternalRootDrainOperation(ProcessEvidence peer, RootOwnerBinding owner,
        string workspaceClaimId, string operationId)
    {
        lock (sync)
        {
            RequireRootOwnerPeer(owner, peer);
            AuthorityJson.Validate(registry, "Uuid", workspaceClaimId);
            AuthorityJson.Validate(registry, "Uuid", operationId);
            var intent = rootDrainIntents.SingleOrDefault(value => value.Owner == owner &&
                value.WorkspaceClaimId == workspaceClaimId && value.OperationId == operationId)
                ?? throw new ContractError("OperationConflict");
            return CopyDrain(intent);
        }
    }

    private RootProcessCommandOutcome DispatchExternalRootProcessCommand(ProcessEvidence peer,
        RootProcessCommandRequest request) => request.Name switch
    {
        "root.process.beginResume" => new(Claim: BeginExternalRootProcessResume(peer, request.Owner,
            request.ClaimId, request.OperationId)),
        "root.process.completeResume" => new(Claim: CompleteExternalRootProcessResume(peer, request.Owner,
            request.ClaimId, request.OperationId)),
        "root.process.query" => new(Claim: QueryExternalRootProcess(peer, request.Owner,
            request.ClaimId, request.OperationId)),
        "root.process.confirmWorkspaceStartup" => new(Claim: ConfirmExternalWorkspaceStartup(peer, request.Owner,
            request.ClaimId, request.OperationId)),
        "root.process.stop" => new(Claim: StopExternalRootProcess(peer, request.Owner,
            request.ClaimId, request.OperationId)),
        "root.process.beginDrain" => new(Drain: BeginExternalRootDrainOperation(peer, request.Owner,
            request.ClaimId, request.OperationId)),
        "root.process.queryDrain" => new(Drain: QueryExternalRootDrainOperation(peer, request.Owner,
            request.ClaimId, request.OperationId)),
        _ => throw new ContractError("InvalidContract")
    };

    internal RootProcessClaim StopExternalRootProcess(ProcessEvidence peer, RootOwnerBinding owner,
        string claimId, string operationId)
    {
        ExternalRootProcessCustody custody;
        RootProcessClaim claim;
        lock (sync)
        {
            RequireRootOwnerPeer(owner, peer);
            claim = RequireExternalProcess(owner, claimId, operationId);
            if (claim.State == "stopped") return claim;
            if (!externalProcesses.TryGetValue(claimId, out custody!)) throw Recovery();
            var drain = rootDrainIntents.SingleOrDefault(intent => intent.Owner == owner);
            if (drain is not null && !drain.ProcessClaimIds.Contains(claimId, StringComparer.Ordinal))
                throw new ContractError("OperationConflict");

            if (claim.ExternalStage != "stop-intent")
            {
                var stopping = processClaims.Select(value => value.ClaimId == claimId
                    ? value with { ExternalStage = "stop-intent" } : value).ToArray();
                PublishExternalProcessClaims(stopping, resourceClaims);
                claim = stopping.Single(value => value.ClaimId == claimId);
            }
        }

        custody.Stop(System.Diagnostics.Stopwatch.GetTimestamp(), TimeSpan.FromSeconds(2));
        lock (sync)
        {
            RequireRootOwnerPeer(owner, peer);
            var current = RequireExternalProcess(owner, claimId, operationId);
            if (current.State == "stopped") return current;
            if (current.ExternalStage != "stop-intent" ||
                !externalProcesses.TryGetValue(claimId, out var retained) || !ReferenceEquals(retained, custody))
                throw Recovery();
            var released = current.ExecutionResourceClaimIds.ToHashSet(StringComparer.Ordinal);
            var resources = released.Count == 0 ? resourceClaims : resourceClaims.Select(resource => released.Contains(resource.ClaimId)
                ? resource with { State = "released" } : resource).ToArray();
            var stopped = processClaims.Select(value => value.ClaimId == claimId
                ? value with { State = "stopped", ExternalStage = "stopped" } : value).ToArray();
            PublishExternalProcessClaims(stopped, resources);
            externalProcesses.Remove(claimId);
            custody.Dispose();
            return stopped.Single(value => value.ClaimId == claimId);
        }
    }

    private RootProcessClaim RequireExternalProcess(RootOwnerBinding owner, string claimId, string operationId)
    {
        AuthorityJson.Validate(registry, "Uuid", claimId);
        AuthorityJson.Validate(registry, "Uuid", operationId);
        var claim = processClaims.SingleOrDefault(value => value.ClaimId == claimId && value.Owner == owner)
            ?? throw new ContractError("OperationConflict");
        if (claim.RootOwnerProcess is null || claim.OperationId != operationId)
            throw new ContractError("OperationConflict");
        return claim;
    }

    private void RequireRootOwnerPeer(RootOwnerBinding owner, ProcessEvidence peer)
    {
        try { AuthorityJson.Validate(registry, "RootOwnerBinding", owner); }
        catch (ContractError) { throw new ContractError("OwnerEpochStale"); }
        RequireRootAdmissionWriter(peer);
        if (owner.HostAuthorityId != Descriptor.AuthorityId || owner.AuthorityEpoch != Descriptor.AuthorityEpoch)
            throw new ContractError("OwnerEpochStale");
        if (admittedRoots.TryGetValue(owner.RootId, out var admitted))
        {
            if (admitted != owner || !rootOwnerProcesses.TryGetValue(owner.RootId, out var exactPeer) || exactPeer != peer)
                throw new ContractError("OwnerIdentityMismatch");
        }
        else if (!owners.Values.Any(candidate => candidate.Binding == owner) || peer != Process)
            throw new ContractError("OwnerIdentityMismatch");
        NativeIdentity.Verify(peer);
    }

    private void RequireExternalProcessAdmission(RootOwnerBinding owner)
    {
        if (rootDrainIntents.Any(intent => intent.Owner == owner) || rootDrainAttempts.ContainsKey(owner))
            throw new ContractError("ResourceBusy");
        if (owners.Values.FirstOrDefault(candidate => candidate.Binding == owner) is { } local && local.DrainRequested)
            throw new ContractError("ResourceBusy");
    }

    private void PublishExternalProcessClaims(RootProcessClaim[] next, SharedResourceClaim[] resources,
        RootDrainIntent[]? drains = null)
    {
        try
        {
            var bytes = RecordBytes(owners.Values.Select(value => value.Binding).ToArray(), resources,
                volumeReservations, next, attempts: legacyAttempts, drains: drains ?? rootDrainIntents);
            _ = ValidatePrevious(bytes, directory, registry, productVersion);
            directory.Publish(RecordFile, bytes, publishedRecord);
            publishedRecord = bytes;
            VerifyCurrent();
            processClaims = next;
            resourceClaims = resources;
            if (drains is not null) rootDrainIntents = drains;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            faulted = true;
            throw OwnershipError(error);
        }
        catch
        {
            faulted = true;
            throw;
        }
    }
}
