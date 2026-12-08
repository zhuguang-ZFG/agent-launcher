using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentLauncher.Host.Processes;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Authority;

// One intent inside the machine record. It does not release the root barrier or restore the old ledger.
internal sealed record RecoveryResourceCustody(
    string ClaimId, string RootId, string ResourceKind, string ResourceIdentity, long FencingToken);

internal sealed record RootRecoveryIntent(
    string OperationId, string RequestDigest, string RootId, string RestoreGeneration, string RootClaimId,
    string OwnerEpoch, string AuthorityEpoch, string PhysicalRootIdentity, string Phase, string PackageManifestDigest,
    int LedgerSchemaVersion, string OriginalLedgerDigest, string EnrolledLedgerDigest, string OwnerDigest,
    string[] ExecutionClaimIds, string[] ExecutionPhases, RecoveryResourceCustody[] ResourceCustody);

internal sealed partial class HostAuthority
{
    private RootRecoveryIntent? rootRecoveryIntent;

    // Close new admission and persist recovery-required. A held resource reservation stays held and is referenced.
    // An unsettled execution claim is referenced too, and this slice never enters rollback-commit-intent or legacy-only.
    internal RootRecoveryIntent PrepareLegacyRollback(RootOwnerBinding binding, string operationId,
        string packageManifestDigest, int ledgerSchemaVersion, ReadOnlyMemory<byte> originalLedger, ReadOnlyMemory<byte> enrolledLedger)
    {
        lock (sync)
        {
            var owner = RequireBoundOwner(binding);
            if (rootDrainAttempts.ContainsKey(binding) || rootDrainAttempts.ContainsValue(operationId) ||
                rootDrainIntents.Any(intent => intent.Owner == binding || intent.OperationId == operationId))
                throw new ContractError("OperationConflict");
            if (!Guid.TryParseExact(operationId, "D", out var parsed) || parsed == Guid.Empty || parsed.ToString("D") != operationId)
                throw new ContractError("InvalidInput");
            if (!IsSha256(packageManifestDigest) || ledgerSchemaVersion != 6 ||
                originalLedger.Length is 0 or > AuthorityJson.MaxBytes || enrolledLedger.Length is 0 or > AuthorityJson.MaxBytes ||
                ReadLedgerSchema(originalLedger.Span) != ledgerSchemaVersion) throw new ContractError("InvalidInput");
            owner.BeginDrain(registry);
            var nextClaims = WithRootReservation(owner, binding, operationId);
            var execution = ExpectedExecution(binding, nextClaims, processClaims, legacyAttempts);
            if (UnrecordedExecution(binding, execution.Ids)) throw Recovery();
            var custody = ExpectedResourceCustody(binding, nextClaims);
            var draft = new RootRecoveryIntent(operationId, "", binding.RootId, binding.RestoreGeneration, binding.RootClaimId,
                binding.OwnerEpoch, binding.AuthorityEpoch, owner.IdentityKey, "recovery-required", packageManifestDigest, ledgerSchemaVersion,
                Convert.ToHexStringLower(SHA256.HashData(originalLedger.Span)), Convert.ToHexStringLower(SHA256.HashData(enrolledLedger.Span)),
                owner.PublishedOwnerDigest(), execution.Ids, execution.Phases, custody);
            var candidate = draft with { RequestDigest = RecoveryRequestDigest(draft) };
            if (rootRecoveryIntent is not null) return SameIntent(rootRecoveryIntent, candidate) ? rootRecoveryIntent : throw Recovery();
            if (FixedCoordinationStore.Diagnose().Error is null) throw Recovery();
            var priorIntent = rootRecoveryIntent;
            var priorClaims = resourceClaims;
            rootRecoveryIntent = candidate;
            resourceClaims = nextClaims;
            byte[] bytes;
            try { bytes = RecordBytes(owners.Values.Select(item => item.Binding).ToArray(), resourceClaims, volumeReservations); }
            catch { rootRecoveryIntent = priorIntent; resourceClaims = priorClaims; throw; }
            try { directory.Publish(RecordFile, bytes); }
            catch { rootRecoveryIntent = priorIntent; resourceClaims = priorClaims; throw; }
            publishedRecord = bytes;
            VerifyCurrent();
            return candidate;
        }
    }

    internal static RootRecoveryIntent InspectLegacyRollback(string coordinationDirectory, ContractRegistry registry, string productVersion)
    {
        ArgumentNullException.ThrowIfNull(registry);
        using var directory = DirectoryLease.Open(coordinationDirectory);
        var bytes = directory.Read(RecordFile) ?? throw Recovery();
        return ValidatePrevious(bytes, directory, registry, productVersion).RootRecoveryIntent ?? throw Recovery();
    }

    internal static RootRecoveryIntent RecoverLegacyRollback(string coordinationDirectory, ContractRegistry registry, string productVersion,
        string operationId, string requestDigest)
    {
        var intent = InspectLegacyRollback(coordinationDirectory, registry, productVersion);
        if (intent.OperationId != operationId || intent.RequestDigest != requestDigest || intent.Phase != "recovery-required") throw Recovery();
        var again = InspectLegacyRollback(coordinationDirectory, registry, productVersion);
        return SameIntent(intent, again) ? intent : throw Recovery();
    }

    internal static string RecoveryRequestDigest(RootRecoveryIntent intent) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n',
            intent.OperationId, intent.RootId, intent.RestoreGeneration, intent.RootClaimId, intent.OwnerEpoch, intent.AuthorityEpoch,
            intent.PhysicalRootIdentity, intent.PackageManifestDigest, intent.LedgerSchemaVersion.ToString(), intent.OriginalLedgerDigest,
            intent.EnrolledLedgerDigest, intent.OwnerDigest, intent.Phase, string.Join(',', intent.ExecutionClaimIds),
            string.Join(',', intent.ExecutionPhases), CustodyText(intent.ResourceCustody)))));

    private bool UnrecordedExecution(RootOwnerBinding binding, string[] ids)
    {
        var recorded = new HashSet<string>(ids, StringComparer.Ordinal);
        return liveProcesses.Values.Any(process => process.Claim.Owner == binding && !recorded.Contains(process.Claim.ClaimId)) ||
            terminalsByRoot.TryGetValue(binding, out var terminals) && terminals.Any(session => !recorded.Contains(session.Target.ProcessClaimId));
    }

    private static (string[] Ids, string[] Phases) ExpectedExecution(RootOwnerBinding binding, SharedResourceClaim[] resources,
        RootProcessClaim[] processes, LegacyAttemptRecord[] attempts)
    {
        var phases = new SortedDictionary<string, string>(StringComparer.Ordinal);
        void Add(string id, string phase)
        {
            if (phases.TryGetValue(id, out var existing) && existing != phase) throw Recovery();
            phases[id] = phase;
        }
        foreach (var claim in resources)
            if (claim.RootId == binding.RootId && claim.ClaimClass == "execution" && claim.State is "held" or "unknown") Add(claim.ClaimId, claim.State);
        foreach (var claim in processes)
            if (claim.Owner == binding && claim.State != "stopped") Add(claim.ClaimId, claim.State);
        foreach (var attempt in attempts)
            if (attempt.Owner == binding && attempt.Phase != "stopped") Add(attempt.AttemptId.ToString("D"), attempt.Phase);
        return (phases.Keys.ToArray(), phases.Values.ToArray());
    }

    private SharedResourceClaim[] WithRootReservation(RootOwner owner, RootOwnerBinding binding, string operationId)
    {
        var existing = resourceClaims.FirstOrDefault(claim => claim.RootId == binding.RootId && claim.ClaimId == binding.RootClaimId);
        if (existing is not null)
        {
            if (existing.ResourceKind != "data-root" || existing.ResourceIdentity != owner.IdentityKey ||
                existing.ClaimClass != "resource-reservation" || existing.State is not ("held" or "unknown") || existing.FencingToken < 1)
                throw Recovery();
            return resourceClaims;
        }
        if (resourceClaims.Any(claim => claim.RootId == binding.RootId && claim.ResourceKind == "data-root")) throw Recovery();
        var token = resourceClaims.Length == 0 ? 0 : resourceClaims[^1].FencingToken;
        if (token >= 9007199254740991) throw Recovery();
        var claim = new SharedResourceClaim(binding.RootClaimId, binding.HostAuthorityId, binding.AuthorityEpoch, "data-root",
            owner.IdentityKey, binding.RootId, binding.RestoreGeneration, operationId, binding.UserSid, token + 1,
            "resource-reservation", "held");
        AuthorityJson.Validate(registry, "SharedResourceClaim", claim);
        var next = new SharedResourceClaim[resourceClaims.Length + 1];
        resourceClaims.CopyTo(next, 0);
        next[^1] = claim;
        return next;
    }

    private static RecoveryResourceCustody[] ExpectedResourceCustody(RootOwnerBinding binding, SharedResourceClaim[] resources) =>
        resources.Where(claim => claim.RootId == binding.RootId && claim.ClaimClass == "resource-reservation" && claim.State is "held" or "unknown")
            .OrderBy(claim => claim.ClaimId, StringComparer.Ordinal)
            .Select(claim => new RecoveryResourceCustody(claim.ClaimId, claim.RootId, claim.ResourceKind, claim.ResourceIdentity, claim.FencingToken))
            .ToArray();

    private static string CustodyText(RecoveryResourceCustody[] custody)
    {
        if (custody is null || custody.Any(item => item is null || item.ResourceIdentity is null)) throw Recovery();
        return string.Join('\n', custody.Select(item => string.Join('\n', item.ClaimId, item.RootId, item.ResourceKind,
            item.ResourceIdentity.Length.ToString(), item.ResourceIdentity, item.FencingToken.ToString())));
    }

    private static bool SameIntent(RootRecoveryIntent left, RootRecoveryIntent right) =>
        left.OperationId == right.OperationId && left.RequestDigest == right.RequestDigest && left.RootId == right.RootId &&
        left.RestoreGeneration == right.RestoreGeneration && left.RootClaimId == right.RootClaimId && left.OwnerEpoch == right.OwnerEpoch &&
        left.AuthorityEpoch == right.AuthorityEpoch && left.PhysicalRootIdentity == right.PhysicalRootIdentity && left.Phase == right.Phase &&
        left.PackageManifestDigest == right.PackageManifestDigest && left.LedgerSchemaVersion == right.LedgerSchemaVersion &&
        left.OriginalLedgerDigest == right.OriginalLedgerDigest && left.EnrolledLedgerDigest == right.EnrolledLedgerDigest &&
        left.OwnerDigest == right.OwnerDigest && left.ExecutionClaimIds.SequenceEqual(right.ExecutionClaimIds) &&
        left.ExecutionPhases.SequenceEqual(right.ExecutionPhases) && left.ResourceCustody.SequenceEqual(right.ResourceCustody);

    private static void ValidateRollback(RootRecoveryIntent? intent, Dictionary<string, RootOwnerBinding> byRoot, AuthorityRecord record)
    {
        if (intent is null) return;
        if (intent.ExecutionClaimIds is null || intent.ExecutionPhases is null || intent.ResourceCustody is null ||
            !Guid.TryParseExact(intent.OperationId, "D", out var operation) || operation == Guid.Empty || operation.ToString("D") != intent.OperationId ||
            !byRoot.TryGetValue(intent.RootId, out var binding) || binding.RestoreGeneration != intent.RestoreGeneration ||
            binding.RootClaimId != intent.RootClaimId || binding.OwnerEpoch != intent.OwnerEpoch || binding.AuthorityEpoch != intent.AuthorityEpoch ||
            intent.Phase != "recovery-required" || intent.LedgerSchemaVersion != 6 || intent.PhysicalRootIdentity.Length == 0 ||
            !IsSha256(intent.PackageManifestDigest) || !IsSha256(intent.OriginalLedgerDigest) || !IsSha256(intent.EnrolledLedgerDigest) ||
            !IsSha256(intent.OwnerDigest) || !IsSha256(intent.RequestDigest) || intent.RequestDigest != RecoveryRequestDigest(intent) ||
            intent.ExecutionClaimIds.Length != intent.ExecutionClaimIds.Distinct(StringComparer.Ordinal).Count() ||
            intent.ExecutionPhases.Length != intent.ExecutionClaimIds.Length ||
            intent.ExecutionClaimIds.Any(id => !GuidText(id)) || intent.ExecutionPhases.Any(phase => string.IsNullOrEmpty(phase)) ||
            !CustodyMatches(intent, binding, record.ResourceClaims) || !ExecutionMatches(intent, binding, record))
            throw Recovery();
    }

    private static bool ExecutionMatches(RootRecoveryIntent intent, RootOwnerBinding binding, AuthorityRecord record)
    {
        var expected = ExpectedExecution(binding, record.ResourceClaims, record.ProcessClaims, record.LegacyAttempts);
        return intent.ExecutionClaimIds.SequenceEqual(expected.Ids) && intent.ExecutionPhases.SequenceEqual(expected.Phases);
    }

    private static bool CustodyMatches(RootRecoveryIntent intent, RootOwnerBinding binding, SharedResourceClaim[] resources)
    {
        if (intent.ResourceCustody.Any(item => item is null || item.RootId != binding.RootId || item.FencingToken < 1 ||
            string.IsNullOrEmpty(item.ResourceKind) || string.IsNullOrEmpty(item.ResourceIdentity) || !GuidText(item.ClaimId))) return false;
        var root = intent.ResourceCustody.Where(item => item.ClaimId == intent.RootClaimId).ToArray();
        if (root.Length != 1 || root[0].ResourceKind != "data-root" || root[0].ResourceIdentity != intent.PhysicalRootIdentity) return false;
        return intent.ResourceCustody.Length == intent.ResourceCustody.Select(item => item.ClaimId).Distinct(StringComparer.Ordinal).Count() &&
            intent.ResourceCustody.SequenceEqual(ExpectedResourceCustody(binding, resources));
    }

    private static bool GuidText(string value) =>
        Guid.TryParseExact(value, "D", out var parsed) && parsed != Guid.Empty && parsed.ToString("D") == value;

    private static bool IsSha256(string value) =>
        value is { Length: 64 } && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static int ReadLedgerSchema(ReadOnlySpan<byte> bytes)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes.ToArray());
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new ContractError("InvalidInput");
            if (!document.RootElement.TryGetProperty("SchemaVersion", out var schema) &&
                !document.RootElement.TryGetProperty("schemaVersion", out schema)) throw new ContractError("InvalidInput");
            if (schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var version)) throw new ContractError("InvalidInput");
            return version;
        }
        catch (JsonException) { throw new ContractError("InvalidInput"); }
    }
}
