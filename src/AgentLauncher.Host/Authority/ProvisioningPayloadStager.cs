using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Text.Json;
using AgentLauncher.Host.Protocol;
using Microsoft.Win32.SafeHandles;

namespace AgentLauncher.Host.Authority;

internal sealed class ProvisioningPayloadStageProof : IDisposable
{
    private readonly ProvisioningPayloadStager.RetainedStage stage;
    private bool disposed;
    private ProvisioningPayloadStageProof(ProvisioningPayloadStager.RetainedStage stage, bool native) =>
        (this.stage, IsNative) = (stage, native);
    internal ProvisioningPayloadStageReceipt Receipt => stage.Receipt;
    internal bool IsNative { get; }
    internal static ProvisioningPayloadStageProof Create(MachineProvisioningIntent intent) =>
        new(ProvisioningPayloadStager.CreateRetainedStage(intent), true);
    internal static ProvisioningPayloadStageProof CreateForTest(string source, string store, string provisioningId,
        string operationId, string planDigest, SecurityIdentifier owner, Action? afterSourcePinned = null,
        Action<string>? afterFileCopied = null) => new(ProvisioningPayloadStager.CreateRetainedStageForTest(
            source, store, provisioningId, operationId, planDigest, owner, afterSourcePinned, afterFileCopied), false);
    internal void VerifyStillValid()
    {
        if (disposed) throw new ContractError("OwnerRecoveryRequired", "The retained payload stage proof is closed.");
        stage.VerifyStillValid();
    }
    public void Dispose() { if (disposed) return; disposed = true; stage.Dispose(); }
}

// Copies only a frozen admin-reviewed payload into the fixed ProgramData trust
// anchor. It never starts SCM or removes an artifact after a partial write.
internal static class ProvisioningPayloadStager
{
    private const string ManifestName = "payload-manifest.json";
    private const uint FileGenericRead = 0x80000000;
    private const uint FileReadControl = 0x00020000;
    private const uint FileReadAttributes = 0x00000080;
    private const uint FileShareRead = 0x00000001;
    private const uint OpenExisting = 3;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint FileAttributeDirectory = 0x10;
    private const uint FileAttributeReparsePoint = 0x400;
    private const uint MaxFiles = 5000;
    private const long MaxFileBytes = 256L * 1024 * 1024;
    private const long MaxTotalBytes = 1024L * 1024 * 1024;
    private static readonly SecurityIdentifier AdministratorsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);

    internal static ProvisioningPayloadStageProof Stage(MachineProvisioningIntent intent) => ProvisioningPayloadStageProof.Create(intent);

    internal static RetainedStage CreateRetainedStage(MachineProvisioningIntent intent)
    {
        if (intent is not { SchemaVersion: 2, Phase: "payload-staging-intent", Revision: 2 } || string.IsNullOrWhiteSpace(intent.StoreIdentity))
            throw Recovery("The original durable payload-staging intent is required before any machine payload creation.");
        var frozenPlan = intent.FrozenPlan;
        var provisioningId = intent.ProvisioningId;
        var operationId = intent.OperationId;
        var planDigest = intent.PlanDigest;
        ValidateRequest(frozenPlan, provisioningId, operationId, planDigest);
        var storePath = FixedCoordinationStore.ResolvePath();
        if (!StringComparer.OrdinalIgnoreCase.Equals(frozenPlan.CoordinationStore.Path, storePath)) throw Recovery("The frozen plan is not bound to the fixed ProgramData store.");
        var serviceSid = new SecurityIdentifier(AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName));
        var ancestors = OpenProgramDataAnchors(storePath);
        DirectoryLease? store = null;
        try
        {
            store = DirectoryLease.OpenFixed(storePath, serviceSid, ancestors.Leases);
            if (store.IdentityKey != intent.StoreIdentity)
                throw Recovery("The retained machine store no longer matches the original provisioning intent.");
            if (frozenPlan.CoordinationStore.TargetIdentity is { } plannedStore && plannedStore != store.IdentityKey)
                throw Recovery("The fixed coordination store identity changed after the plan was frozen.");
            return StageIntoNewBin(store, frozenPlan, provisioningId, operationId, planDigest, serviceSid, AdministratorsSid);
        }
        catch { store?.Dispose(); ancestors.Dispose(); throw; }
    }

    internal sealed record UpgradePayloadStage(string BinDirectoryIdentity, string TargetDirectoryIdentity,
        string RawManifestDigest, long FileCount, long TotalBytes);

    // Stages one content-addressed upgrade payload under the original bin. An
    // existing target is adopted only after reopening it through the verified
    // bin, checking its protected descriptor and reproducing the exact manifest
    // closure. A crash between copy and record publication therefore resumes
    // without deleting or rewriting a partially observed target.
    internal static UpgradePayloadStage StageUpgradePayload(UpgradeIntent intent, string sourcePayload)
    {
        ArgumentNullException.ThrowIfNull(intent);
        var storePath = FixedCoordinationStore.ResolvePath();
        var serviceSid = new SecurityIdentifier(AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName));
        var ancestors = OpenProgramDataAnchors(storePath);
        DirectoryLease? store = null;
        DirectoryLease? bin = null;
        try
        {
            store = DirectoryLease.OpenFixed(storePath, serviceSid, ancestors.Leases);
            if (store.IdentityKey != intent.StoreIdentity) throw Recovery("The fixed store identity changed before the upgrade payload stage.");
            bin = store.ReopenPayloadChild("bin", serviceSid, AdministratorsSid);
            if (bin.IdentityKey != intent.BinDirectoryIdentity)
                throw Recovery("The payload bin identity changed before the upgrade payload stage.");
            var existing = bin.TryReopenPayloadChild(intent.TargetPayloadDigest, serviceSid, AdministratorsSid);
            if (existing is not null)
            {
                using (existing)
                {
                    if (intent.TargetDirectoryIdentity.Length != 0 &&
                        existing.IdentityKey != intent.TargetDirectoryIdentity)
                        throw Recovery("The existing upgrade payload directory identity changed.");
                    var observed = CoordinatorPayloadInspection.InspectAt(existing.Path);
                    if (observed.State != "Observed" || observed.PayloadDigest != intent.TargetPayloadDigest ||
                        observed.ManifestDigest != intent.TargetManifestDigest ||
                        observed.FileCount != intent.FileCount || observed.TotalBytes != intent.TotalBytes)
                        throw Recovery("The existing upgrade payload does not reproduce the frozen target closure.");
                    return new(bin.IdentityKey, existing.IdentityKey, observed.ManifestDigest!, observed.FileCount,
                        observed.TotalBytes);
                }
            }
            var source = CoordinatorPayloadInspection.InspectAt(sourcePayload);
            if (source.State != "Observed" || source.PayloadDigest != intent.TargetPayloadDigest ||
                source.ManifestDigest != intent.TargetManifestDigest ||
                source.FileCount != intent.FileCount || source.TotalBytes != intent.TotalBytes)
                throw Recovery("The upgrade source payload differs from the frozen target closure.");
            var stage = StageIntoExistingBin(sourcePayload, store.IdentityKey, bin, intent.OperationId,
                intent.OperationId, intent.PlanDigest, source, serviceSid, AdministratorsSid, null, null, store);
            bin = null;
            store = null;
            try
            {
                return new(stage.Receipt.BinDirectoryIdentity, stage.Receipt.TargetDirectoryIdentity,
                    stage.Receipt.RawManifestDigest, stage.Receipt.FileCount, stage.Receipt.TotalBytes);
            }
            finally { stage.Dispose(); }
        }
        finally
        {
            bin?.Dispose();
            store?.Dispose();
            ancestors.Dispose();
        }
    }

    // Re-proves a persisted payload stage after the original staging writer
    // exited. The original receipt retains no handles, so content, manifest
    // hash, directory identities, per-file identities and the sealed closure
    // digest are all re-derived from the fixed store; any drift refuses any
    // further step of this operation. It never creates, replaces or re-ACLs.
    internal static void RevalidateStoredPayload(MachineProvisioningIntent intent) =>
        RevalidateStoredPayloadCore(intent, FixedCoordinationStore.ResolvePath(), AdministratorsSid, fixture: false);

    // Isolated revalidation fixture; accepts only a non-fixed store and an
    // explicit fixture owner and never proves administrator or production trust.
    internal static void RevalidateStoredPayloadForTest(MachineProvisioningIntent intent, string fixtureStore,
        SecurityIdentifier fixtureOwner)
    {
        if (StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(fixtureStore), FixedCoordinationStore.ResolvePath()))
            throw Recovery("The revalidation fixture cannot claim the fixed production store.");
        RevalidateStoredPayloadCore(intent, fixtureStore, fixtureOwner, fixture: true);
    }

    private static void RevalidateStoredPayloadCore(MachineProvisioningIntent intent, string storePath,
        SecurityIdentifier owner, bool fixture)
    {
        if (intent is not { SchemaVersion: 2, PayloadStage: { } receipt } ||
            intent.Phase is not ("payload-staged" or "scm-create-intent" or "service-configured"))
            throw Recovery("A persisted payload stage of the original operation is required for revalidation.");
        HostAuthority.ValidatePayloadStageReceipt(intent, receipt);
        ValidateRequest(intent.FrozenPlan, intent.ProvisioningId, intent.OperationId, intent.PlanDigest);
        if (!StringComparer.OrdinalIgnoreCase.Equals(intent.FrozenPlan.CoordinationStore.Path, storePath))
            throw Recovery("The persisted payload stage is not bound to this store path.");
        var serviceSid = new SecurityIdentifier(AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName));
        AnchorSet? ancestors = null;
        DirectoryLease? store = null;
        DirectoryLease? bin = null;
        DirectoryLease? target = null;
        try
        {
            if (fixture) store = DirectoryLease.Open(storePath);
            else
            {
                ancestors = OpenProgramDataAnchors(storePath);
                store = DirectoryLease.OpenFixed(storePath, serviceSid, ancestors.Leases);
            }
            if (store.IdentityKey != intent.StoreIdentity)
                throw Recovery("The retained store identity no longer matches the original payload stage.");
            bin = store.ReopenPayloadChild("bin", fixture ? serviceSid : null, fixture ? owner : null);
            if (bin.IdentityKey != receipt.BinDirectoryIdentity)
                throw Recovery("The payload bin identity changed after the original staging receipt.");
            target = bin.ReopenPayloadChild(receipt.PayloadDigest);
            if (target.IdentityKey != receipt.TargetDirectoryIdentity)
                throw Recovery("The target payload directory identity changed after the original staging receipt.");
            var observed = CoordinatorPayloadInspection.InspectAt(target.Path);
            if (observed.State != "Observed" || observed.PayloadDigest != receipt.PayloadDigest ||
                observed.ManifestDigest != receipt.RawManifestDigest || observed.FileCount != receipt.FileCount ||
                observed.TotalBytes != receipt.TotalBytes)
                throw Recovery("The stored payload bytes no longer reproduce the frozen manifest.");
            VerifyStoredClosure(target, receipt);
        }
        finally
        {
            target?.Dispose();
            bin?.Dispose();
            store?.Dispose();
            ancestors?.Dispose();
        }
    }

    private static void VerifyStoredClosure(DirectoryLease target, ProvisioningPayloadStageReceipt receipt)
    {
        var directories = new Dictionary<string, DirectoryLease>(StringComparer.OrdinalIgnoreCase) { [""] = target };
        try
        {
            var files = Directory.EnumerateFiles(target.Path, "*", SearchOption.AllDirectories)
                .Select(path => Path.GetRelativePath(target.Path, path).Replace('\\', '/'))
                .Where(relative => !relative.Equals(ManifestName, StringComparison.OrdinalIgnoreCase))
                .OrderBy(relative => relative, StringComparer.Ordinal).ToArray();
            if (files.Length != receipt.FileCount)
                throw Recovery("The stored payload file count differs from its original closure.");
            var closure = new List<object>();
            long total = 0;
            foreach (var relative in files)
            {
                var (parent, leaf) = OpenPayloadParent(target, relative, directories);
                using var stream = parent.RetainReadOnlyFile(leaf);
                var identity = parent.GetPayloadFileIdentity(stream.SafeFileHandle, leaf);
                var length = stream.Length;
                total = checked(total + length);
                closure.Add(new { path = relative, length, sha256 = Convert.ToHexStringLower(SHA256.HashData(stream)), fileIdentity = identity });
            }
            using var manifest = target.RetainReadOnlyFile(ManifestName);
            var manifestIdentity = target.GetPayloadFileIdentity(manifest.SafeFileHandle, ManifestName);
            var manifestHash = Convert.ToHexStringLower(SHA256.HashData(manifest));
            var payloadTotal = total;
            total = checked(total + manifest.Length);
            if (manifestIdentity != receipt.ManifestFileIdentity || manifestHash != receipt.RawManifestDigest ||
                payloadTotal != receipt.TotalBytes || total > MaxTotalBytes)
                throw Recovery("The stored manifest identity or total bytes differ from the original receipt.");
            if (WireJson.Digest(AuthorityJson.Bytes(closure)) != receipt.ClosureDigest)
                throw Recovery("The stored payload file identities no longer reproduce the original closure digest.");
        }
        finally
        {
            foreach (var lease in directories.Values)
                if (!ReferenceEquals(lease, target)) lease.Dispose();
        }
    }

    private static (DirectoryLease Parent, string Leaf) OpenPayloadParent(DirectoryLease root, string relative,
        Dictionary<string, DirectoryLease> directories)
    {
        var segments = relative.Split('/');
        var key = "";
        var current = root;
        foreach (var segment in segments[..^1])
        {
            if (!IsSafeSegment(segment)) throw Recovery("A manifest path contains an unsafe component.");
            key = key.Length == 0 ? segment : key + "/" + segment;
            if (!directories.TryGetValue(key, out var child))
            {
                child = current.ReopenPayloadChild(segment);
                directories.Add(key, child);
            }
            current = child;
        }
        return (current, segments[^1]);
    }

    // Native mechanics fixture only. The root and owner are explicit temporary
    // test identities; this result cannot be treated as a production receipt.
    internal static ProvisioningPayloadStageReceipt StageForTest(string sourcePayload, string fixedFixtureStore,
        string provisioningId, string operationId, string planDigest, SecurityIdentifier fixtureOwner,
        Action? afterSourcePinned = null, Action<string>? afterFileCopied = null)
    {
        using var proof = ProvisioningPayloadStageProof.CreateForTest(sourcePayload, fixedFixtureStore, provisioningId,
            operationId, planDigest, fixtureOwner, afterSourcePinned, afterFileCopied);
        proof.VerifyStillValid();
        return proof.Receipt;
    }

    internal static RetainedStage CreateRetainedStageForTest(string sourcePayload, string fixedFixtureStore,
        string provisioningId, string operationId, string planDigest, SecurityIdentifier fixtureOwner,
        Action? afterSourcePinned = null, Action<string>? afterFileCopied = null)
    {
        if (!Guid.TryParseExact(provisioningId, "D", out _) || !Guid.TryParseExact(operationId, "D", out _) || !IsDigest(planDigest))
            throw Recovery("The synthetic operation identity is invalid.");
        var serviceSid = new SecurityIdentifier(AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName));
        var observation = CoordinatorPayloadInspection.InspectAt(sourcePayload);
        if (observation.State != "Observed" || observation.PayloadDigest is null || observation.ManifestDigest is null)
            throw Recovery("The synthetic source payload did not pass complete static inspection.");
        return StageForTestCore(sourcePayload, fixedFixtureStore, provisioningId, operationId, planDigest,
            observation, serviceSid, fixtureOwner, afterSourcePinned, afterFileCopied);
    }

    private static RetainedStage StageForTestCore(string sourcePayload, string fixtureStore,
        string provisioningId, string operationId, string planDigest, PayloadObservation observed,
        SecurityIdentifier serviceSid, SecurityIdentifier fixtureOwner,
        Action? afterSourcePinned, Action<string>? afterFileCopied)
    {
        if (!Directory.Exists(fixtureStore)) Directory.CreateDirectory(fixtureStore);
        var storeParent = DirectoryLease.Open(fixtureStore);
        try
        {
            var bin = storeParent.CreateExpectedAbsentPayloadDirectoryForTest("bin", serviceSid, fixtureOwner);
            try
            {
                return StageIntoExistingBin(sourcePayload, storeParent.IdentityKey, bin, provisioningId, operationId, planDigest,
                    observed, serviceSid, fixtureOwner, afterSourcePinned, afterFileCopied, storeParent);
            }
            catch { bin.Dispose(); throw; }
        }
        catch { storeParent.Dispose(); throw; }
    }

    private static RetainedStage StageIntoNewBin(DirectoryLease store, AuthorityPlan plan,
        string provisioningId, string operationId, string planDigest, SecurityIdentifier serviceSid, SecurityIdentifier owner)
    {
        // Existing bin is never silently adopted. A previous interrupted operation
        // must first prove ownership through its durable HostAuthority checkpoint.
        var bin = store.CreateExpectedAbsentPayloadDirectory("bin", serviceSid);
        try
        {
            return StageIntoExistingBin(plan.TargetPayload.PayloadDirectory, store.IdentityKey, bin, provisioningId,
                operationId, planDigest, plan.TargetPayload, serviceSid, owner, null, null, store);
        }
        catch { bin.Dispose(); throw; }
    }

    private static RetainedStage StageIntoExistingBin(string sourcePayload, string storeIdentity,
        DirectoryLease bin, string provisioningId, string operationId, string planDigest, PayloadObservation planned,
        SecurityIdentifier serviceSid, SecurityIdentifier owner, Action? afterSourcePinned, Action<string>? afterFileCopied, DirectoryLease store)
    {
        var current = CoordinatorPayloadInspection.InspectAt(sourcePayload);
        if (!SameObservation(planned, current)) throw Recovery("The source payload differs from the frozen plan.");
        using var source = PinnedPayload.Open(sourcePayload, current);
        afterSourcePinned?.Invoke();
        var afterPin = CoordinatorPayloadInspection.InspectAt(sourcePayload);
        if (!SameObservation(current, afterPin)) throw Recovery("The source payload changed while its files were pinned.");

        var targetRoot = bin.CreateExpectedAbsentPayloadDirectory(current.PayloadDigest!, serviceSid);
        var targetDirectories = new Dictionary<string, DirectoryLease>(StringComparer.OrdinalIgnoreCase) { [""] = targetRoot };
        var ownsDirectories = new List<DirectoryLease>();
        var targetFiles = new List<RetainedStageFile>();
        var closure = new List<object>();
        var transferred = false;
        try
        {
            foreach (var item in source.Files.Where(item => item.RelativePath != ManifestName).OrderBy(item => item.RelativePath, StringComparer.Ordinal))
            {
                if (item.Length > MaxFileBytes || item.Length > MaxTotalBytes) throw Recovery("A source payload file exceeds its copy bound.");
                var parent = EnsureTargetParent(targetRoot, item.RelativePath, serviceSid, targetDirectories, ownsDirectories);
                long length;
                string digest;
                string identity;
                using (var destination = parent.CreateExpectedAbsentPayloadFile(Path.GetFileName(item.RelativePath)))
                {
                    (length, digest) = CopyAndHash(item.Handle, destination, MaxTotalBytes);
                    if (length != item.Length || digest != item.Sha256) throw Recovery("A source file changed or no longer matches its manifest during copy.");
                    identity = parent.GetPayloadFileIdentity(destination, Path.GetFileName(item.RelativePath));
                }
                var retained = parent.RetainReadOnlyFile(Path.GetFileName(item.RelativePath));
                if (parent.GetPayloadFileIdentity(retained.SafeFileHandle, Path.GetFileName(item.RelativePath)) != identity)
                    throw Recovery("The staged file identity changed while switching to a retained read-only handle.");
                targetFiles.Add(new(parent, Path.GetFileName(item.RelativePath), retained, item.RelativePath,
                    length, digest, identity));
                closure.Add(new { path = item.RelativePath, length, sha256 = digest, fileIdentity = identity });
                afterFileCopied?.Invoke(item.RelativePath);
            }

            var sourceManifest = source.Files.Single(item => item.RelativePath == ManifestName);
            long manifestLength;
            string manifestSha;
            string manifestIdentity;
            using (var targetManifest = targetRoot.CreateExpectedAbsentPayloadFile(ManifestName))
            {
                (manifestLength, manifestSha) = CopyAndHash(sourceManifest.Handle, targetManifest, 1024 * 1024);
                if (manifestLength != source.ManifestBytes.LongLength || manifestSha != Convert.ToHexStringLower(SHA256.HashData(source.ManifestBytes)))
                    throw Recovery("The copied payload manifest differs from the pinned source bytes.");
                manifestIdentity = targetRoot.GetPayloadFileIdentity(targetManifest, ManifestName);
            }
            var retainedManifest = targetRoot.RetainReadOnlyFile(ManifestName);
            if (targetRoot.GetPayloadFileIdentity(retainedManifest.SafeFileHandle, ManifestName) != manifestIdentity)
                throw Recovery("The staged manifest identity changed before verification.");
            targetFiles.Add(new(targetRoot, ManifestName, retainedManifest, ManifestName, manifestLength,
                manifestSha, manifestIdentity));
            var sourceAfterCopy = CoordinatorPayloadInspection.InspectAt(sourcePayload);
            if (!SameObservation(current, sourceAfterCopy)) throw Recovery("The source payload closure changed during staging.");

            foreach (var directory in targetDirectories.Values.Concat(ownsDirectories)) directory.Verify();
            bin.Verify();
            targetRoot.Verify();
            source.Verify();
            var verified = CoordinatorPayloadInspection.InspectAt(targetRoot.Path);
            if (verified.State != "Observed" || verified.PayloadDigest != current.PayloadDigest ||
                verified.ManifestDigest != current.ManifestDigest || verified.FileCount != current.FileCount ||
                verified.TotalBytes != current.TotalBytes)
                throw Recovery("The staged payload closure did not reproduce the frozen manifest and file hashes.");
            var closureDigest = WireJson.Digest(AuthorityJson.Bytes(closure));
            var receipt = new ProvisioningPayloadStageReceipt(1, provisioningId, operationId, planDigest,
                current.PayloadDigest!, current.ManifestDigest!, WireJson.Hash(WireJson.Canonicalize(source.ManifestBytes)),
                storeIdentity, bin.IdentityKey, targetRoot.IdentityKey, manifestIdentity, closureDigest,
                current.FileCount, current.TotalBytes);
            var stage = new RetainedStage(receipt, targetRoot.Path, store, bin, targetRoot, ownsDirectories, targetFiles);
            stage.VerifyStillValid();
            transferred = true;
            return stage;
        }
        catch (ContractError) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException or InvalidOperationException)
        {
            throw Recovery("Payload staging stopped with the created objects retained (" + error.GetType().Name + ").");
        }
        finally
        {
            if (!transferred)
            {
                for (var index = targetFiles.Count - 1; index >= 0; index--) targetFiles[index].Stream.Dispose();
                for (var index = ownsDirectories.Count - 1; index >= 0; index--) ownsDirectories[index].Dispose();
                targetRoot.Dispose();
                bin.Dispose();
            }
        }
    }

    private static DirectoryLease EnsureTargetParent(DirectoryLease root, string relative,
        SecurityIdentifier serviceSid, Dictionary<string, DirectoryLease> directories, List<DirectoryLease> owned)
    {
        var segments = relative.Split('/');
        if (segments.Length <= 1) return root;
        var key = "";
        var current = root;
        foreach (var segment in segments[..^1])
        {
            if (!IsSafeSegment(segment)) throw Recovery("A manifest path contains an unsafe component.");
            key = key.Length == 0 ? segment : key + "/" + segment;
            if (!directories.TryGetValue(key, out var child))
            {
                child = current.CreateExpectedAbsentPayloadSubdirectory(segment);
                directories.Add(key, child);
                owned.Add(child);
            }
            current = child;
        }
        _ = serviceSid;
        return current;
    }

    private static (long Length, string Sha256) CopyAndHash(SafeFileHandle source, SafeFileHandle destination, long maxBytes)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        long total = 0;
        while (true)
        {
            var read = RandomAccess.Read(source, buffer, total);
            if (read == 0) break;
            total = checked(total + read);
            if (total > maxBytes) throw Recovery("Payload copy exceeded its size limit.");
            hash.AppendData(buffer, 0, read);
            RandomAccess.Write(destination, buffer.AsSpan(0, read), total - read);
        }
        RandomAccess.FlushToDisk(destination);
        return (total, Convert.ToHexStringLower(hash.GetHashAndReset()));
    }

    private static void ValidateRequest(AuthorityPlan plan, string provisioningId, string operationId, string planDigest)
    {
        if (plan is null || plan.Action != "provision" || plan.State != "reviewable" || plan.Blockers.Length != 0 ||
            !Guid.TryParseExact(provisioningId, "D", out _) || !Guid.TryParseExact(operationId, "D", out _) ||
            !IsDigest(planDigest) || !IsDigest(plan.TargetPayload.PayloadDigest) ||
            plan.TargetPayload.TrustKind != "admin-reviewed-digest" || plan.TargetPayload.State != "Observed" ||
            planDigest != WireJson.Digest(AuthorityJson.Bytes(plan)))
            throw Recovery("The provisioning operation and frozen payload plan are invalid or inconsistent.");
    }

    private static bool SameObservation(PayloadObservation left, PayloadObservation right) =>
        left.State == "Observed" && right.State == "Observed" && left.PayloadDigest == right.PayloadDigest &&
        left.ManifestDigest == right.ManifestDigest && left.FileCount == right.FileCount && left.TotalBytes == right.TotalBytes &&
        StringComparer.OrdinalIgnoreCase.Equals(left.PayloadDirectory, right.PayloadDirectory);

    private static bool IsDigest(string? value) => value is { Length: 64 } && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool IsSafeSegment(string segment) => segment.Length > 0 && segment is not ("." or "..") && !segment.EndsWith('.') &&
        !segment.EndsWith(' ') && !segment.Contains(':') && segment.All(character => !char.IsControl(character));
    private static ContractError Recovery(string message) => new("OwnerRecoveryRequired", message);

    private static AnchorSet OpenProgramDataAnchors(string storePath)
    {
        var programData = Path.GetDirectoryName(storePath) ?? throw Recovery("The ProgramData parent is unavailable.");
        var leases = new List<DirectoryLease>();
        try
        {
            var current = programData[..3];
            leases.Add(DirectoryLease.OpenForPlan(current, true));
            foreach (var segment in programData[3..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, segment);
                leases.Add(DirectoryLease.OpenForPlan(current, true));
            }
            return new(leases);
        }
        catch { for (var index = leases.Count - 1; index >= 0; index--) leases[index].Dispose(); throw; }
    }

    private sealed class AnchorSet(List<DirectoryLease> leases) : IDisposable
    {
        internal DirectoryLease[] Leases => leases.ToArray();
        public void Dispose() { for (var index = leases.Count - 1; index >= 0; index--) leases[index].Dispose(); }
    }

    private sealed record PinnedFile(string RelativePath, SafeFileHandle Handle, long Length, string Sha256);

    private sealed class PinnedPayload : IDisposable
    {
        private readonly List<DirectoryLease> directories;
        internal IReadOnlyList<PinnedFile> Files { get; }
        internal byte[] ManifestBytes { get; }
        private PinnedPayload(List<DirectoryLease> directories, List<PinnedFile> files, byte[] manifestBytes) =>
            (this.directories, Files, ManifestBytes) = (directories, files, manifestBytes);

        internal static PinnedPayload Open(string root, PayloadObservation expected)
        {
            var directories = new List<DirectoryLease>();
            var files = new List<PinnedFile>();
            try
            {
                directories.Add(DirectoryLease.OpenForPlan(root, false));
                long totalBytes = 0;
                Retain(root, root, directories, files, ref totalBytes, 0);
                if (files.Count < 2 || files.Count > MaxFiles + 1L) throw Recovery("The pinned source closure is outside its bound.");
                var manifest = files.Single(file => file.RelativePath == ManifestName);
                if (manifest.Length > 1024 * 1024) throw Recovery("The source manifest exceeds its bound.");
                var bytes = ReadHandle(manifest.Handle, checked((int)manifest.Length));
                var rawDigest = Convert.ToHexStringLower(SHA256.HashData(bytes));
                if (rawDigest != expected.ManifestDigest || WireJson.Digest(bytes) != expected.PayloadDigest)
                    throw Recovery("The pinned source manifest differs from the frozen plan.");
                var manifestEntries = ParseManifestEntries(bytes);
                var payloadFiles = files.Where(file => file.RelativePath != ManifestName).ToDictionary(file => file.RelativePath, StringComparer.OrdinalIgnoreCase);
                if (manifestEntries.Count != payloadFiles.Count || manifestEntries.Any(pair => !payloadFiles.TryGetValue(pair.Key, out var file) ||
                    file.Length != pair.Value.Length || file.Sha256 != pair.Value.Sha256))
                    throw Recovery("Pinned source files do not exactly match the manifest closure.");
                foreach (var directory in directories) directory.Verify();
                return new(directories, files, bytes);
            }
            catch
            {
                foreach (var file in files) file.Handle.Dispose();
                for (var index = directories.Count - 1; index >= 0; index--) directories[index].Dispose();
                throw;
            }
        }

        internal void Verify()
        {
            foreach (var directory in directories) directory.Verify();
            foreach (var file in Files)
                if (!GetFileInformationByHandle(file.Handle, out var info) || info.Links != 1 ||
                    (info.Attributes & (FileAttributeDirectory | FileAttributeReparsePoint)) != 0)
                    throw Recovery("A pinned source object changed identity or link state.");
        }

        public void Dispose()
        {
            foreach (var file in Files) file.Handle.Dispose();
            for (var index = directories.Count - 1; index >= 0; index--) directories[index].Dispose();
        }

        private static void Retain(string root, string directory, List<DirectoryLease> directories, List<PinnedFile> files,
            ref long totalBytes, int depth)
        {
            if (depth > 64 || directories.Count > 5000) throw Recovery("The source payload directory tree exceeds its depth or count bound.");
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory).Order(StringComparer.Ordinal))
            {
                var attrs = File.GetAttributes(entry);
                if ((attrs & FileAttributes.ReparsePoint) != 0) throw Recovery("The source payload contains a reparse point.");
                if ((attrs & FileAttributes.Directory) != 0)
                {
                    if (directories.Count >= 5000 || depth >= 64) throw Recovery("The source payload directory tree exceeds its depth or count bound.");
                    directories.Add(DirectoryLease.OpenForPlan(entry, false));
                    Retain(root, entry, directories, files, ref totalBytes, depth + 1);
                    continue;
                }
                var relative = Path.GetRelativePath(root, entry).Replace('\\', '/');
                if (!IsSafePath(relative)) throw Recovery("The source closure contains an unsafe path.");
                var handle = CreateFile(entry, FileGenericRead | FileReadControl | FileReadAttributes,
                    FileShareRead, IntPtr.Zero, OpenExisting, OpenReparsePoint, IntPtr.Zero);
                if (handle.IsInvalid) { var error = Marshal.GetLastWin32Error(); handle.Dispose(); throw new Win32Exception(error); }
                if (GetFileType(handle) != 1 || !GetFileInformationByHandle(handle, out var info) || info.Links != 1 ||
                    (info.Attributes & (FileAttributeDirectory | FileAttributeReparsePoint)) != 0)
                { handle.Dispose(); throw Recovery("A source payload file is not regular, single-link, and non-reparse."); }
                var length = ((long)info.SizeHigh << 32) | info.SizeLow;
                if (length < 0 || length > MaxFileBytes || files.Count >= MaxFiles + 1 || length > MaxTotalBytes - totalBytes)
                { handle.Dispose(); throw Recovery("The source payload exceeds file, aggregate size, or count bounds before hashing."); }
                totalBytes += length;
                var fileDigest = HashHandle(handle, length);
                files.Add(new(relative, handle, length, fileDigest));
            }
        }
    }

    private static Dictionary<string, (long Length, string Sha256)> ParseManifestEntries(byte[] manifest)
    {
        using var document = JsonDocument.Parse(WireJson.Parse(manifest).GetRawText());
        var files = document.RootElement.GetProperty("files");
        var result = new Dictionary<string, (long, string)>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in files.EnumerateArray())
        {
            var path = item.GetProperty("path").GetString() ?? "";
            var length = item.GetProperty("length").GetInt64();
            var digest = item.GetProperty("sha256").GetString() ?? "";
            if (!IsSafePath(path) || length < 0 || length > MaxFileBytes || !IsDigest(digest) || !result.TryAdd(path, (length, digest)))
                throw Recovery("The source manifest contains an invalid or colliding path entry.");
        }
        return result;
    }

    private static bool IsSafePath(string value) => value.Length > 0 && !value.StartsWith('/') && !value.Contains('\\') &&
        !value.Contains(':') && value.Split('/').All(IsSafeSegment);

    internal sealed class RetainedStage
    {
        private readonly string targetPath;
        private readonly DirectoryLease store, bin, target;
        private readonly List<DirectoryLease> directories;
        private readonly List<RetainedStageFile> files;
        private bool disposed;
        internal ProvisioningPayloadStageReceipt Receipt { get; }
        internal RetainedStage(ProvisioningPayloadStageReceipt receipt, string targetPath, DirectoryLease store,
            DirectoryLease bin, DirectoryLease target, List<DirectoryLease> directories, List<RetainedStageFile> files) =>
            (Receipt, this.targetPath, this.store, this.bin, this.target, this.directories, this.files) =
            (receipt, targetPath, store, bin, target, directories, files);

        internal void VerifyStillValid()
        {
            if (disposed) throw Recovery("The retained staged payload handles are closed.");
            store.Verify();
            bin.Verify();
            target.Verify();
            foreach (var directory in directories) directory.Verify();
            if (store.IdentityKey != Receipt.StoreIdentity || bin.IdentityKey != Receipt.BinDirectoryIdentity ||
                target.IdentityKey != Receipt.TargetDirectoryIdentity) throw Recovery("A retained stage directory changed identity.");
            foreach (var file in files)
            {
                if (!GetFileInformationByHandle(file.Stream.SafeFileHandle, out var info) || info.Links != 1 ||
                    (info.Attributes & (FileAttributeDirectory | FileAttributeReparsePoint)) != 0)
                    throw Recovery("A retained target file changed type or link count.");
                if (file.Parent.GetPayloadFileIdentity(file.Stream.SafeFileHandle, file.Leaf) != file.Identity ||
                    HashHandle(file.Stream.SafeFileHandle, file.Length) != file.Sha256)
                    throw Recovery("A retained target file changed physical identity, ACL, or content hash.");
            }
            var manifest = files.Single(file => file.RelativePath == ManifestName);
            if (manifest.Identity != Receipt.ManifestFileIdentity ||
                HashHandle(manifest.Stream.SafeFileHandle, manifest.Length) != Receipt.RawManifestDigest)
                throw Recovery("The retained manifest changed identity.");
            var closure = files.Where(file => file.RelativePath != ManifestName).OrderBy(file => file.RelativePath, StringComparer.Ordinal)
                .Select(file => new { path = file.RelativePath, length = file.Length, sha256 = file.Sha256, fileIdentity = file.Identity }).ToArray();
            if (WireJson.Digest(AuthorityJson.Bytes(closure)) != Receipt.ClosureDigest)
                throw Recovery("The retained payload closure differs from the frozen stage receipt.");
            var observed = CoordinatorPayloadInspection.InspectAt(targetPath);
            if (observed.State != "Observed" || observed.PayloadDigest != Receipt.PayloadDigest ||
                observed.ManifestDigest != Receipt.RawManifestDigest || observed.FileCount != Receipt.FileCount ||
                observed.TotalBytes != Receipt.TotalBytes || observed.PayloadDigest != Receipt.CanonicalManifestDigest)
                throw Recovery("The retained staged closure or exact manifest changed.");
        }

        internal void Dispose()
        {
            if (disposed) return;
            disposed = true;
            for (var index = files.Count - 1; index >= 0; index--) files[index].Stream.Dispose();
            for (var index = directories.Count - 1; index >= 0; index--) directories[index].Dispose();
            target.Dispose();
            bin.Dispose();
            store.Dispose();
        }
    }

    internal sealed record RetainedStageFile(DirectoryLease Parent, string Leaf, FileStream Stream,
        string RelativePath, long Length, string Sha256, string Identity);

    private static string HashHandle(SafeFileHandle handle, long expectedLength)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        long total = 0;
        while (true)
        {
            var read = RandomAccess.Read(handle, buffer, total);
            if (read == 0) break;
            total += read;
            hash.AppendData(buffer, 0, read);
        }
        if (total != expectedLength) throw Recovery("A pinned source file length changed while hashing.");
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static byte[] ReadHandle(SafeFileHandle handle, int length)
    {
        var bytes = new byte[length];
        var offset = 0;
        while (offset < bytes.Length)
        {
            var read = RandomAccess.Read(handle, bytes.AsSpan(offset), offset);
            if (read == 0) throw Recovery("A pinned source file ended before its retained length.");
            offset += read;
        }
        return bytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfo { internal uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh, VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow; }
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfo info);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint GetFileType(SafeFileHandle handle);
}
