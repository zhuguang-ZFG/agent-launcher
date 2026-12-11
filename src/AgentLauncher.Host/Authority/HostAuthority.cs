using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentLauncher.Core;
using AgentLauncher.Host.Processes;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Host.Terminals;
using AgentLauncher.Host.Transport;
using AgentLauncher.Windows;

namespace AgentLauncher.Host.Authority;

internal sealed record RootDrainResult(string? FenceError, TerminalTarget[] Stopped, TerminalTarget[] Unresolved,
    string[] StoppedProcesses, string[] UnresolvedProcesses, string? ProcessRecordError);

internal sealed partial class HostAuthority : IDisposable
{
    private const string LockFile = ".chipdeck-authority.lock";
    private const int RecordVersion = 17;
    private const string RecordFile = ".chipdeck-authority.json";
    private readonly object sync = new();
    private readonly DirectoryLease directory;
    private readonly FileStream ownershipLock;
    private readonly DirectoryLease.FileIdentity lockIdentity;
    private readonly ContractRegistry registry;
    private readonly string productVersion;
    private readonly Dictionary<string, RootOwner> owners = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RootOwnerBinding> admittedRoots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ProcessEvidence> rootOwnerProcesses = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ExternalRootProcessCustody> externalProcesses = new(StringComparer.Ordinal);
    private readonly Dictionary<RootOwnerBinding, List<ConPtySession>> terminalsByRoot = [];
    private readonly Dictionary<string, RootProcess> liveProcesses = new(StringComparer.Ordinal);
    private RootProcessClaim[] processClaims = [];
    private SharedResourceClaim[] resourceClaims = [];
    private DeviceTopologyClaim[] deviceTopology = [];
    private VolumeReservation[] volumeReservations = [];
    private ProductInstallRegistration[] productInstallRegistrations = [];
    private RetentionPin[] retentionPins = [];
    private DecommissionIntent? decommissionIntent;
    private UpgradeIntent? upgradeIntent;
    private readonly VolumeAdmissionPolicy? volumePolicy;
    private CoordinatorServiceProcessProof? coordinatorProcessProof;
    private ProcessEvidence? recordedProcessOverride;
    private bool serviceRestart;
    private bool serviceRestartTest;
    private ProvisioningAdministratorProof? resumeAdministrator;
    private ProvisioningAdministratorProof? decommissionAdministrator;
    private Action? verifyDecommissionCustody;
    private bool decommissioning;
    private Action? verifyResumeCustody;
    private byte[] publishedRecord;
    private AuthorityPipeServer? readOnlyQueryServer;
    private bool rootAdmissionStarted;
    private bool faulted;
    private bool disposed;

    private sealed record AuthorityRecord(
        int SchemaVersion, HostAuthorityDescriptor Descriptor, ProcessEvidence Process,
        string ProductVersion, RootOwnerBinding[] Roots, SharedResourceClaim[] ResourceClaims, VolumeReservation[] VolumeReservations,
        RootProcessClaim[] ProcessClaims, DeviceTopologyClaim[] DeviceTopology, LegacyAttemptRecord[] LegacyAttempts,
        bool RootAdmissionStarted, string LockIdentity, string CoordinationKind, RootDrainIntent[] RootDrainIntents,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RootRecoveryIntent? RootRecoveryIntent = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MachineProvisioningIntent? MachineProvisioningIntent = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ProductInstallRegistration[]? ProductInstallRegistrations = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RetentionPin[]? RetentionPins = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DecommissionIntent? DecommissionIntent = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] UpgradeIntent? UpgradeIntent = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RootOwnerProcessBinding[]? RootOwnerProcesses = null);

    private sealed record EmptyRecovery(ReadOnlyMemory<byte> Record, NativeIdentity.ExitWitness Exit);

    private HostAuthority(DirectoryLease directory, FileStream ownershipLock, DirectoryLease.FileIdentity lockIdentity,
        ContractRegistry registry, string productVersion, HostAuthorityDescriptor descriptor, ProcessEvidence process, VolumeAdmissionPolicy? volumePolicy)
    {
        this.directory = directory;
        this.ownershipLock = ownershipLock;
        this.lockIdentity = lockIdentity;
        this.registry = registry;
        this.productVersion = productVersion;
        Descriptor = descriptor;
        Process = process;
        this.volumePolicy = volumePolicy;
        publishedRecord = RecordBytes([], resourceClaims, volumeReservations);
    }

    // A resumed provisioning writer keeps the frozen provisioner identity in the
    // record while the live, admin-authorized process writes. The original
    // descriptor is retained unchanged; only custody of the original lock moves.
    private HostAuthority(DirectoryLease directory, FileStream ownershipLock, DirectoryLease.FileIdentity lockIdentity,
        ContractRegistry registry, string productVersion, HostAuthorityDescriptor descriptor, ProcessEvidence process,
        MachineProvisioningIntent intent, ProcessEvidence recordedProcess,
        ProvisioningAdministratorProof? administrator, Action verifyCustody)
    {
        this.directory = directory;
        this.ownershipLock = ownershipLock;
        this.lockIdentity = lockIdentity;
        this.registry = registry;
        this.productVersion = productVersion;
        Descriptor = descriptor;
        Process = process;
        recordedProcessOverride = recordedProcess;
        machineProvisioningIntent = intent;
        resumeAdministrator = administrator;
        verifyResumeCustody = verifyCustody;
        publishedRecord = RecordBytes([], resourceClaims, volumeReservations);
    }

    // A service restart keeps the original authority identity, descriptor and
    // historical process evidence while the live service process holds the same
    // fixed store lock. Root/claim state is hydrated by the caller before any
    // verification or client admission.
    private HostAuthority(DirectoryLease directory, FileStream ownershipLock, DirectoryLease.FileIdentity lockIdentity,
        ContractRegistry registry, string productVersion, HostAuthorityDescriptor descriptor, ProcessEvidence process,
        MachineProvisioningIntent intent, ProcessEvidence recordedProcess, CoordinatorServiceProcessProof? proof, bool test)
    {
        this.directory = directory;
        this.ownershipLock = ownershipLock;
        this.lockIdentity = lockIdentity;
        this.registry = registry;
        this.productVersion = productVersion;
        Descriptor = descriptor;
        Process = process;
        recordedProcessOverride = recordedProcess;
        machineProvisioningIntent = intent;
        coordinatorProcessProof = proof;
        serviceRestart = true;
        serviceRestartTest = test;
        publishedRecord = RecordBytes([], resourceClaims, volumeReservations);
    }

    private ProcessEvidence RecordedProcess => recordedProcessOverride ?? Process;

    internal HostAuthorityDescriptor Descriptor { get; private set; }
    internal ContractRegistry Registry => registry;
    internal ProcessEvidence Process { get; }
    internal bool ExecutionAvailable => false;
    internal bool IsFixedStore() => StringComparer.OrdinalIgnoreCase.Equals(directory.Path,
        FixedCoordinationStore.ResolvePath());

    internal static HostAuthority OpenFixed(ContractRegistry registry, string productVersion, VolumeAdmissionPolicy? volumePolicy = null) =>
        Open(FixedCoordinationStore.OpenVerified(), registry, productVersion, volumePolicy);

    internal static async Task<AuthorityDescription> DiscoverFixedAsync(ContractRegistry registry, string productVersion,
        ProcessEvidence trustedServer, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var directory = FixedCoordinationStore.OpenVerified();
        return await DiscoverAsync(directory, registry, productVersion, trustedServer, timeout, cancellationToken).ConfigureAwait(false);
    }

    // The caller retains the verified store lease for the whole exchange. The record is not a source of trust in the process image.
    internal static async Task<AuthorityDescription> DiscoverAsync(DirectoryLease directory, ContractRegistry registry,
        string productVersion, ProcessEvidence trustedServer, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var original = directory.Read(RecordFile) ?? throw new ContractError("HostAuthorityUnavailable");
        var record = ValidatePrevious(original, directory, registry, productVersion);
        if (record.Process != trustedServer || record.Descriptor.MachineIdentity != Environment.MachineName ||
            record.Descriptor.Endpoint != EndpointFor(directory)) throw new ContractError("OwnerIdentityMismatch");
        var description = await AuthorityPipeClient.DescribeAsync(record.Descriptor, trustedServer, timeout, cancellationToken).ConfigureAwait(false);
        var current = directory.Read(RecordFile);
        if (current is null || !current.AsSpan().SequenceEqual(original)) throw new ContractError("OwnerEpochStale");
        return description;
    }

    internal static HostAuthority Open(string coordinationDirectory, ContractRegistry registry, string productVersion,
        VolumeAdmissionPolicy? volumePolicy = null) => Open(DirectoryLease.Open(coordinationDirectory), registry, productVersion, volumePolicy);

    internal static HostAuthority RecoverEmpty(string coordinationDirectory, ContractRegistry registry, string productVersion,
        ReadOnlyMemory<byte> expectedRecord, NativeIdentity.ExitWitness originalExit, VolumeAdmissionPolicy? volumePolicy = null) =>
        Open(DirectoryLease.Open(coordinationDirectory), registry, productVersion, volumePolicy, new(expectedRecord, originalExit));

    private static HostAuthority Open(DirectoryLease directory, ContractRegistry registry, string productVersion,
        VolumeAdmissionPolicy? volumePolicy, EmptyRecovery? recovery = null)
    {
        FileStream? ownershipLock = null;
        try
        {
            ArgumentNullException.ThrowIfNull(registry);
            RequireText(productVersion, 128);
            ownershipLock = directory.OpenExclusive(LockFile, out var createdLock, existingOnly: recovery is not null);
            if (ownershipLock.Length != 0) throw Recovery();
            var lockIdentity = directory.GetOwnershipLockIdentity(ownershipLock, LockFile);
            var previous = directory.Read(RecordFile);
            AuthorityRecord? original = null;
            if (previous is not null)
            {
                original = ValidatePrevious(previous, directory, registry, productVersion);
                // A free OS lock is not evidence that the original coordinator exited or released any claims.
                if (recovery is null || original.LockIdentity != lockIdentity.Key || !previous.AsSpan().SequenceEqual(recovery.Record.Span) ||
                    original.RootAdmissionStarted || original.Roots.Length != 0 || original.ResourceClaims.Length != 0 ||
                    original.VolumeReservations.Length != 0 ||
                    original.ProcessClaims.Length != 0 || original.DeviceTopology.Length != 0 || original.LegacyAttempts.Length != 0 ||
                    original.RootRecoveryIntent is not null || original.MachineProvisioningIntent is not null ||
                    original.CoordinationKind != "isolated") throw Recovery();
                recovery.Exit.RequireExited(original.Process);
                RequirePristine(directory, LockFile, RecordFile);
            }
            else
            {
                if (!createdLock) throw Recovery();
                RequirePristine(directory, LockFile);
            }
            var process = NativeIdentity.Current();
            ValidateProcess(process, registry);
            NativeIdentity.Verify(process);
            if (original is not null && original.Process.UserSid != process.UserSid) throw Recovery();
            var endpoint = EndpointFor(directory);
            var descriptor = new HostAuthorityDescriptor(
                original?.Descriptor.AuthorityId ?? Guid.NewGuid().ToString("D"), Environment.MachineName, Guid.NewGuid().ToString("D"),
                process.BootIdentity, process.Identity, directory.IdentityKey, 1, 1, endpoint, "starting");
            AuthorityJson.Validate(registry, "HostAuthorityDescriptor", descriptor);
            var authority = new HostAuthority(directory, ownershipLock, lockIdentity, registry, productVersion, descriptor, process, volumePolicy);
            if (previous is null) RequirePristine(directory, LockFile);
            directory.Publish(RecordFile, authority.publishedRecord, previous);
            authority.VerifyCurrent();
            return authority;
        }
        catch (Exception error)
        {
            ownershipLock?.Dispose();
            directory.Dispose();
            if (error is OutOfMemoryException) throw;
            throw OwnershipError(error);
        }
    }

    internal RootOwner ClaimRoot(string rootDirectory) => ClaimRoot(rootDirectory, null);

    internal RootOwner ClaimLegacyRoot(LegacyEnrollmentPermit permit) => ClaimRoot(permit.RootPath, null, null, permit);

    internal void CompleteLegacyEnrollment(RootOwnerBinding binding, LegacyEnrollmentPermit permit)
    {
        lock (sync) RequireBoundOwner(binding).CompleteLegacyEnrollment(this, permit);
    }

    // Internal deterministic crash checkpoint; no public configuration or IPC can supply it.
    internal RootOwner ClaimRoot(string rootDirectory, Action<RootOwnerBinding>? afterClaimPersisted,
        Action? afterRootIntent = null, LegacyEnrollmentPermit? enrollment = null)
    {
        lock (sync)
        {
            RequireUsable();
            VerifyAuthorityOrFault();
            DirectoryLease? root = DirectoryLease.Open(rootDirectory);
            RootOwner? prepared = null;
            var retained = false;
            var rootProcessAdded = false;
            try
            {
                enrollment?.VerifyPreparation(this, root);
                if (root.IdentityKey == directory.IdentityKey) throw Recovery();
                if (owners.TryGetValue(root.IdentityKey, out var existing))
                {
                    if (enrollment is not null) throw Recovery();
                    VerifyRoot(existing);
                    root.Verify();
                    return existing;
                }

                var preparedDirectory = root;
                root = null; // Prepare owns the directory on both success and failure.
                prepared = RootOwner.Prepare(preparedDirectory, registry, Descriptor, Process, productVersion, FenceRootRecovery, enrollment);
                rootOwnerProcesses.Add(prepared.Binding.RootId, Process);
                rootProcessAdded = true;
                enrollment?.Bind(prepared.Binding);
                afterRootIntent?.Invoke();
                var nextRecord = RecordBytes(owners.Values.Select(owner => owner.Binding).Append(prepared.Binding).ToArray(), resourceClaims, volumeReservations);
                VerifyAuthorityOrFault();
                owners.Add(prepared.IdentityKey, prepared);
                retained = true;
                try
                {
                    // Keep the prepared owner and its lock even if either commit is uncertain.
                    directory.Publish(RecordFile, nextRecord);
                    publishedRecord = nextRecord;
                    afterClaimPersisted?.Invoke(prepared.Binding);
                    prepared.Publish();
                    VerifyCurrent();
                    prepared.VerifyPublished();
                    return prepared;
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
            finally
            {
                root?.Dispose();
                if (!retained)
                {
                    if (rootProcessAdded && prepared is not null) rootOwnerProcesses.Remove(prepared.Binding.RootId);
                    prepared?.Dispose();
                }
        }
    }
    }

    private void FenceRootRecovery()
    {
        // A crash can leave the root intent without a matching machine binding. Fence before writing that intent.
        if (rootAdmissionStarted) return;
        rootAdmissionStarted = true;
        PublishProcessClaims(processClaims);
    }

    internal void VerifyDiscovery()
    {
        lock (sync)
        {
            RequireUsable();
            VerifyAuthorityOrFault();
        }
    }

    // One same-user read-only pipe per surviving authority. It exposes only describe
    // and the persisted root-drain tuple query; it never accepts root/terminal commands.
    internal void EnsureReadOnlyQueryServer()
    {
        lock (sync)
        {
            RequireUsable();
            if (readOnlyQueryServer is not null) return;
            readOnlyQueryServer = new AuthorityPipeServer(this, [Process], allowSameUserReadOnly: true);
        }
    }

    // The service records only the binding and its data-root fencing claim. It
    // reopens the root read-only to verify the supplied physical identity, but
    // never creates, writes or mutates anything under the user's root; the
    // authenticated client prepared the root under its own token.
    internal RootAdmissionOutcome AdmitRoot(RootAdmissionRequest request, ProcessEvidence client)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (sync)
        {
            RequireRootAdmissionWriter(client);
            ValidateRootAdmissionRequest(request, client);
            var physicalIdentity = VerifyPhysicalRoot(request);
            if (admittedRoots.TryGetValue(request.Owner.RootId, out var existing))
            {
                var prior = resourceClaims.SingleOrDefault(claim => claim.ClaimId == existing.RootClaimId);
                if (existing != request.Owner || prior is null || prior.ResourceIdentity != physicalIdentity ||
                    prior.RootId != existing.RootId || prior.RestoreGeneration != existing.RestoreGeneration)
                    throw new ContractError("OperationConflict");
                if (prior.State != "held") throw new ContractError("OwnerRecoveryRequired");
                if (!rootOwnerProcesses.TryGetValue(existing.RootId, out var priorProcess) || priorProcess != client)
                    throw new ContractError("OwnerIdentityMismatch");
                return new(existing, ProvisioningRecordDigest());
            }
            if (admittedRoots.Values.Any(binding => binding.OwnerId == request.Owner.OwnerId ||
                    binding.RootClaimId == request.Owner.RootClaimId))
                throw new ContractError("OperationConflict");
            var physical = resourceClaims.FirstOrDefault(claim => claim.ResourceKind == "data-root" &&
                StringComparer.Ordinal.Equals(claim.ResourceIdentity, physicalIdentity));
            if (physical is not null)
                throw new ContractError(physical.State == "held" ? "OperationConflict" : "OwnerRecoveryRequired");

            var token = resourceClaims.Length == 0 ? 1 : resourceClaims.Max(claim => claim.FencingToken) + 1;
            if (token > 9_007_199_254_740_991) throw Recovery();
            var claim = new SharedResourceClaim(request.Owner.RootClaimId, request.Owner.HostAuthorityId,
                request.Owner.AuthorityEpoch, "data-root", physicalIdentity, request.Owner.RootId,
                request.Owner.RestoreGeneration, request.OperationId, request.Owner.UserSid, token,
                "resource-reservation", "held");
            AuthorityJson.Validate(registry, "SharedResourceClaim", claim);
            var nextRootBindings = owners.Values.Select(owner => owner.Binding).Concat(admittedRoots.Values)
                .Append(request.Owner).ToDictionary(binding => binding.RootId, StringComparer.Ordinal);
            var nextRoots = nextRootBindings.Values.ToArray();
            var nextOwnerProcesses = rootOwnerProcesses.Append(new KeyValuePair<string, ProcessEvidence>(
                request.Owner.RootId, client)).ToArray();
            var nextClaims = resourceClaims.Append(claim).ToArray();
            rootAdmissionStarted = true;
            try
            {
                var bytes = RecordBytes(nextRoots, nextClaims, volumeReservations,
                    ownerProcesses: nextOwnerProcesses.Select(item => new RootOwnerProcessBinding(
                        nextRootBindings[item.Key], item.Value)).ToArray());
                _ = ValidatePrevious(bytes, directory, registry, productVersion);
                directory.Publish(RecordFile, bytes);
                publishedRecord = bytes;
                rootOwnerProcesses.Add(request.Owner.RootId, client);
                admittedRoots.Add(request.Owner.RootId, request.Owner);
                resourceClaims = nextClaims;
                VerifyCurrent();
                return new(request.Owner, ProvisioningRecordDigest());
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

    internal void EnsureRootAdmissionQueryServerForTest()
    {
        lock (sync)
        {
            RequireUsable();
            if (readOnlyQueryServer is not null) return;
            readOnlyQueryServer = new AuthorityPipeServer(this, [Process], allowSameUserReadOnly: true,
                rootAdmit: (peer, request) => AdmitRoot(request, peer),
                rootProcessRegister: (peer, request) => RegisterExternalRootProcess(peer, request.Claim, request.JobHandle),
                rootProcessCommand: DispatchExternalRootProcessCommand);
        }
    }

    private void RequireRootAdmissionWriter(ProcessEvidence client)
    {
        if (disposed) throw new ContractError("OwnerEpochStale");
        if (faulted) throw Recovery();
        if (machineProvisioningIntent is { } intent)
        {
            if (intent.SchemaVersion != 2 || intent.Phase != "provisioned" || intent.ProvisionedReceipt is null ||
                intent.FrozenPlan.Policy.ClientSids.Length != 1 ||
                !StringComparer.OrdinalIgnoreCase.Equals(client.UserSid, intent.FrozenPlan.Policy.ClientSids[0]))
                throw new ContractError("OwnerIdentityMismatch");
            VerifyAuthorityOrFault();
            _ = VerifyFixedCoordinatorServiceCore();
        }
        else
        {
            RequireUsable();
            VerifyAuthorityOrFault();
            if (!StringComparer.OrdinalIgnoreCase.Equals(client.UserSid, Process.UserSid))
                throw new ContractError("OwnerIdentityMismatch");
        }
        NativeIdentity.Verify(client);
    }

    private void ValidateRootAdmissionRequest(RootAdmissionRequest request, ProcessEvidence client)
    {
        try { AuthorityJson.Validate(registry, "RootOwnerBinding", request.Owner); }
        catch (ContractError) { throw new ContractError("InvalidInput"); }
        if (!StringComparer.OrdinalIgnoreCase.Equals(request.Owner.UserSid, client.UserSid) ||
            request.Owner.OwnerLogonSessionId != client.LogonSessionId ||
            request.Owner.HostAuthorityId != Descriptor.AuthorityId ||
            request.Owner.AuthorityEpoch != Descriptor.AuthorityEpoch)
            throw new ContractError("OwnerIdentityMismatch");
        if (!GuidText(request.OperationId))
            throw new ContractError("InvalidInput", "operation");
        if (!ValidRootPath(request.RootPath))
            throw new ContractError("InvalidInput", "path");
        if (!ValidPhysicalIdentity(request.PhysicalIdentity))
            throw new ContractError("InvalidInput", "physical");
        if (!ValidPhysicalIdentity(request.LockIdentity))
            throw new ContractError("InvalidInput", "lock");
    }

    private static string VerifyPhysicalRoot(RootAdmissionRequest request)
    {
        try
        {
            using var lease = DirectoryLease.Open(request.RootPath);
            if (!StringComparer.OrdinalIgnoreCase.Equals(lease.IdentityKey, request.PhysicalIdentity))
                throw new ContractError("InvalidInput", "physical");
            return lease.IdentityKey;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            throw new ContractError("InvalidInput", "physical");
        }
    }

    private bool ValidRootPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 1024 || path.Contains('\0') ||
            !Path.IsPathFullyQualified(path) ||
            !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(path), path))
            return false;
        var coordination = directory.Path.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return !path.StartsWith(coordination, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ValidPhysicalIdentity(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 256) return false;
        var separator = value.IndexOf('|');
        if (separator < 3 || value.IndexOf('|', separator + 1) >= 0) return false;
        var volume = value[..separator];
        var identity = value[(separator + 1)..];
        if (!volume.StartsWith(@"\\?\volume{", StringComparison.OrdinalIgnoreCase) || !volume.EndsWith('\\') ||
            volume.Length < 14 || !Guid.TryParse(volume[11..^2], out var guid) || guid == Guid.Empty)
            return false;
        return identity.StartsWith("fileid128:", StringComparison.Ordinal) && identity.Length == 42 &&
            identity[10..].All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
    }

    // Internal reservation only; this cannot make the Host executable or dispatch a process.
    internal SharedResourceClaim[] HoldResources(RootOwnerBinding binding, string operationId, bool agentSlot, string? projectDirectory,
        IReadOnlyList<DeviceClaimIdentity>? devices = null)
    {
        lock (sync)
        {
            var owner = RequireBoundOwner(binding);
            RequireOrdinaryOperation(binding, operationId);
            using var project = projectDirectory is null ? null : DirectoryLease.Open(projectDirectory);
            var next = SharedResourceClaims.Plan(resourceClaims, binding, operationId, agentSlot, project?.IdentityKey, devices, out var endpoints);
            project?.Verify();
            if (ReferenceEquals(next, resourceClaims))
            {
                if (endpoints.Length != 0 && !deviceTopology.Any(prior => prior.RootId == binding.RootId && prior.OperationId == operationId &&
                    prior.Endpoints.SequenceEqual(endpoints))) throw new ContractError("OperationConflict");
                return next.Where(claim => claim.BelongsTo(binding, operationId)).ToArray();
            }
            RequireAdmission(owner);

            var added = next[resourceClaims.Length..];
            foreach (var claim in added) AuthorityJson.Validate(registry, "SharedResourceClaim", claim);
            DeviceTopologyClaim[] nextTopology = endpoints.Length == 0 ? deviceTopology : [.. deviceTopology, new(binding.RootId, operationId, endpoints)];
            var bytes = RecordBytes(owners.Values.Select(owner => owner.Binding).ToArray(), next, volumeReservations, topology: nextTopology);
            try
            {
                directory.Publish(RecordFile, bytes);
                publishedRecord = bytes;
                resourceClaims = next;
                deviceTopology = nextTopology;
                VerifyCurrent();
                project?.Verify();
                return added;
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

    // Only for bounded, synchronous adapter submission. No I/O wait or effect completion under the admission lock.
    internal void SubmitDeviceCommand(RootOwnerBinding binding, DeviceSubmission submission,
        Func<DeviceClaimIdentity> observeCurrent, Action submit)
    {
        lock (sync)
        {
            RequireAdmission(RequireBoundOwner(binding));
            var endpoint = submission.Endpoint;
            if (!deviceTopology.Any(topology => topology.RootId == binding.RootId && topology.OperationId == submission.OperationId &&
                    topology.Endpoints.Contains(endpoint)) ||
                !OwnsClaim("device", endpoint.DeviceIdentity, submission.DeviceClaimId, submission.DeviceFencingToken) ||
                !OwnsClaim("dut", endpoint.DutId, submission.DutClaimId, submission.DutFencingToken))
                throw new ContractError("OperationConflict");
            if (observeCurrent() != endpoint) throw new ContractError("PreviewStale");
            submit();
        }

        bool OwnsClaim(string kind, string identity, string claimId, long token) => resourceClaims.Any(claim =>
            claim.BelongsTo(binding, submission.OperationId) && claim.AuthorityEpoch == binding.AuthorityEpoch &&
            claim.HostAuthorityId == binding.HostAuthorityId && claim.ResourceKind == kind && claim.ResourceIdentity == identity &&
            claim.ClaimId == claimId && claim.FencingToken == token && claim.State == "held");
    }

    // A trusted adapter queries or closes only these original endpoints, outside the admission lock.
    internal DeviceSubmission[] FenceDeviceBatch(RootOwnerBinding binding, string operationId)
    {
        lock (sync)
        {
            RequireBoundOwner(binding);
            var (endpoints, claims) = DeviceBatch(binding, operationId);
            if (claims[0].State == "released") return [];
            if (claims[0].State == "held") PublishDeviceBatch(claims, "unknown");
            return endpoints;
        }
    }

    // The caller supplies positive closure facts from its original adapter, never a UI assertion.
    internal void SettleDeviceBatch(RootOwnerBinding binding, string operationId, IReadOnlyList<DeviceSubmission> confirmedClosed)
    {
        lock (sync)
        {
            RequireBoundOwner(binding);
            var (endpoints, claims) = DeviceBatch(binding, operationId);
            if (claims[0].State == "held") throw new ContractError("RecoveryConflict");
            if (confirmedClosed.Count != endpoints.Length || !new HashSet<DeviceSubmission>(confirmedClosed).SetEquals(endpoints))
                throw new ContractError("EvidenceIncomplete");
            if (claims[0].State != "released") PublishDeviceBatch(claims, "released");
        }
    }

    private (DeviceSubmission[] Endpoints, SharedResourceClaim[] Claims) DeviceBatch(RootOwnerBinding binding, string operationId)
    {
        var topology = deviceTopology.SingleOrDefault(item => item.RootId == binding.RootId && item.OperationId == operationId)
            ?? throw new ContractError("OperationConflict");
        var claims = resourceClaims.Where(claim => claim.BelongsTo(binding, operationId) &&
            claim.AuthorityEpoch == binding.AuthorityEpoch && claim.HostAuthorityId == binding.HostAuthorityId &&
            claim.ResourceKind is "device" or "dut").ToArray();
        if (claims.Length == 0 || claims.Any(claim => claim.State != claims[0].State)) throw Recovery();
        var byIdentity = claims.ToDictionary(claim => (claim.ResourceKind, claim.ResourceIdentity));
        var endpoints = new DeviceSubmission[topology.Endpoints.Length];
        for (var index = 0; index < endpoints.Length; index++)
        {
            var endpoint = topology.Endpoints[index];
            if (!byIdentity.TryGetValue(("device", endpoint.DeviceIdentity), out var device) ||
                !byIdentity.TryGetValue(("dut", endpoint.DutId), out var dut)) throw Recovery();
            endpoints[index] = new(operationId, endpoint, device.ClaimId, device.FencingToken, dut.ClaimId, dut.FencingToken);
        }
        return (endpoints, claims);
    }

    private void PublishDeviceBatch(SharedResourceClaim[] batch, string state)
    {
        var ids = batch.Select(claim => claim.ClaimId).ToHashSet(StringComparer.Ordinal);
        PublishProcessClaims(processClaims, resourceClaims.Select(claim => ids.Contains(claim.ClaimId)
            ? claim with { State = state } : claim).ToArray());
    }

    internal VolumeReservation ReserveVolume(RootOwnerBinding binding, string operationId, string directoryPath,
        string purpose, long estimatedBytes, long maxBytes, DateTimeOffset expiresAt)
    {
        lock (sync)
        {
            var owner = RequireBoundOwner(binding);
            RequireOrdinaryOperation(binding, operationId);
            if (volumePolicy is not { } policy) throw new ContractError("StorageUnavailable");
            AuthorityJson.Validate(registry, "Uuid", operationId);
            if (string.IsNullOrWhiteSpace(purpose) || purpose.Length > 128 || estimatedBytes < 1 || maxBytes < estimatedBytes ||
                maxBytes > VolumeReservation.MaximumBytes) throw new ContractError("InvalidInput");
            using var target = DirectoryLease.Open(directoryPath);
            foreach (var prior in volumeReservations)
            {
                if (!prior.BelongsTo(binding, operationId)) continue;
                if (prior.VolumeIdentity != target.VolumeIdentity || prior.Purpose != purpose || prior.EstimatedBytes != estimatedBytes ||
                    prior.MaxBytes != maxBytes || prior.ExpiresAt != expiresAt) throw new ContractError("StorageReservationConflict");
                target.Verify();
                return prior;
            }

            RequireAdmission(owner);
            if (expiresAt <= DateTimeOffset.UtcNow) throw new ContractError("InvalidInput");
            if (!Native.GetDiskFreeSpaceEx(target.Path, out var free, out _, out var totalFree))
                throw new ContractError("StorageUnavailable");
            target.Verify();
            policy.RequireCapacity(Math.Min(free, totalFree), volumeReservations, target.VolumeIdentity, maxBytes);
            var reservation = new VolumeReservation(Guid.NewGuid().ToString("D"), binding.RootId, binding.RestoreGeneration,
                operationId, binding.HostAuthorityId, binding.AuthorityEpoch, target.VolumeIdentity, purpose, estimatedBytes, maxBytes, 0,
                expiresAt.ToUniversalTime(), "held");
            VolumeReservation[] next = [.. volumeReservations, reservation];
            var bytes = RecordBytes(owners.Values.Select(owner => owner.Binding).ToArray(), resourceClaims, next);
            try
            {
                directory.Publish(RecordFile, bytes);
                publishedRecord = bytes;
                volumeReservations = next;
                VerifyCurrent();
                target.Verify();
                return reservation;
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

    internal OwnerDescriptor BeginRootDrain(RootOwnerBinding binding)
    {
        lock (sync)
        {
            var owner = RequireBoundOwner(binding, verifyRoot: false);
            try { return owner.BeginDrain(registry); }
            catch (Exception error) when (error is not OutOfMemoryException) { throw OwnershipError(error); }
        }
    }

    internal RootProcessClaim PrepareRootProcess(RootOwnerBinding binding, string operationId, CommandSpec command, string cwd,
        IReadOnlyList<Job> ancestors, string executableDigest, ChildStdio? stdio = null,
        IReadOnlyList<string>? executionResourceClaimIds = null, bool workspaceWriter = false)
    {
        lock (sync)
        {
            RequireAdmission(RequireBoundOwner(binding));
            RequireOrdinaryOperation(binding, operationId);
            RequireNewProcessOperation(binding, operationId);
            if (workspaceWriter && processClaims.Any(claim => claim.Owner == binding && claim.WorkspaceWriter && claim.State == "registered"))
                throw new ContractError("ResourceBusy", "A workspace writer is already registered for the root.");
            var claimIds = RequireExecutionResources(binding, operationId, executionResourceClaimIds);
            var process = RootProcess.Prepare(binding, Process, operationId, command, cwd, ancestors, executableDigest, stdio, claimIds, workspaceWriter);
            try { liveProcesses.Add(process.Claim.ClaimId, process); }
            catch { process.Dispose(); throw; }
            try { PublishProcessClaims([.. processClaims, process.Claim]); }
            catch
            {
                // Never resumed; retain any uncertain on-disk publication, not a live unclaimed child.
                process.Stop(System.Diagnostics.Stopwatch.GetTimestamp(), TimeSpan.FromSeconds(2));
                liveProcesses.Remove(process.Claim.ClaimId);
                process.Dispose();
                throw;
            }
            return process.Claim;
        }
    }

    internal string RootPath(RootOwnerBinding binding)
    {
        lock (sync) return RequireBoundOwner(binding).Descriptor.DataRoot.CanonicalPath;
    }

    // Test-only: model a registered claim whose live handle vanished with a prior Host.
    internal void ForgetLiveProcessForTest(string claimId)
    {
        lock (sync)
        {
            if (liveProcesses.Remove(claimId, out var process)) process.Dispose();
        }
    }

    // Startup failure stops only the process registered for that attempt, not the whole root.
    internal void StopRootProcess(RootOwnerBinding binding, string claimId)
    {
        RootProcess process;
        lock (sync)
        {
            if (disposed) throw new ContractError("OwnerEpochStale");
            if (!liveProcesses.TryGetValue(claimId, out process!))
            {
                if (processClaims.Any(claim => claim.ClaimId == claimId && claim.Owner == binding && claim.State == "stopped")) return;
                throw new ContractError("OperationConflict");
            }
            if (process.Claim.Owner != binding) throw new ContractError("OperationConflict");
        }
        process.Stop(System.Diagnostics.Stopwatch.GetTimestamp(), TimeSpan.FromSeconds(2));
        if (RecordStoppedProcesses(binding, [process.Claim.ClaimId]) is { } error) throw new ContractError(error);
    }

    internal void ResumeRootProcess(RootOwnerBinding binding, string claimId)
    {
        lock (sync)
        {
            RequireAdmission(RequireBoundOwner(binding));
            if (!liveProcesses.TryGetValue(claimId, out var process) || process.Claim.Owner != binding)
                throw new ContractError("OperationConflict");
            process.Resume();
        }
    }

    internal void ConfirmWorkspaceStartup(RootProcessClaim claim)
    {
        lock (sync) RequireWorkspaceStartup(claim);
    }

    internal TerminalControlState ConfirmTerminalAttachment(RootProcessClaim claim, ConPtySession session)
    {
        lock (sync)
        {
            RequireWorkspaceStartup(claim);
            if (!terminalsByRoot.TryGetValue(claim.Owner, out var terminals) || !terminals.Contains(session))
                throw new ContractError("TerminalTargetStale");
            return session.SnapshotForAttachment(claim.Owner);
        }
    }

    private void RequireWorkspaceStartup(RootProcessClaim claim)
    {
        RequireAdmission(RequireBoundOwner(claim.Owner));
        if (!claim.WorkspaceWriter || !liveProcesses.TryGetValue(claim.ClaimId, out var process) || process.Claim != claim)
            throw new ContractError("OperationConflict");
        NativeIdentity.Verify(claim.Process);
    }

    internal RootDrainResult DrainRoot(RootOwnerBinding binding)
    {
        ConPtySession[] pending;
        RootProcess[] processes;
        string? fenceError = null;
        lock (sync)
        {
            // Only a binding previously owned by this process can address existing effects.
            if (disposed || !owners.Values.Any(owner => owner.Binding == binding)) throw new ContractError("OwnerEpochStale");
            try { BeginRootDrain(binding); }
            catch (ContractError error) { fenceError = error.Code; }
            pending = terminalsByRoot.TryGetValue(binding, out var terminals) ? terminals.ToArray() : [];
            processes = liveProcesses.Values.Where(process => process.Claim.Owner == binding).ToArray();
        }

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var stoppedProcesses = new List<RootProcess>(processes.Length);
        var unresolvedProcesses = new List<string>();
        foreach (var process in processes)
        {
            try
            {
                process.Stop(started, TimeSpan.FromSeconds(2));
                stoppedProcesses.Add(process);
            }
            catch (Exception error) when (error is ContractError or IOException or System.ComponentModel.Win32Exception or ObjectDisposedException)
            {
                unresolvedProcesses.Add(process.Claim.ClaimId);
            }
        }

        var stopped = new List<TerminalTarget>(pending.Length);
        var unresolved = new List<TerminalTarget>();
        foreach (var session in pending)
        {
            try
            {
                session.StopOwned();
                stopped.Add(session.Target);
            }
            catch (Exception error) when (error is ContractError or IOException or System.ComponentModel.Win32Exception or ObjectDisposedException)
            {
                unresolved.Add(session.Target);
            }
        }
        var processRecordError = RecordStoppedProcesses(binding,
            [.. stoppedProcesses.Select(process => process.Claim.ClaimId), .. stopped.Select(target => target.ProcessClaimId)]);
        return new(fenceError, stopped.ToArray(), unresolved.ToArray(), stoppedProcesses.Select(process => process.Claim.ClaimId).ToArray(),
            unresolvedProcesses.ToArray(), processRecordError);
    }

    private string? RecordStoppedProcesses(RootOwnerBinding binding, IReadOnlyList<string> stopped)
    {
        if (stopped.Count == 0) return null;
        List<ConPtySession>? retired = null;
        lock (sync)
        {
            var settled = processClaims.Where(claim => claim.Owner == binding && claim.State == "registered" && stopped.Contains(claim.ClaimId)).ToArray();
            if (settled.Length == 0) return null;
            try
            {
                // A root-local metadata fault cannot invalidate proof that its exact owned leaf is empty.
                RequireBoundOwner(binding, verifyRoot: false);
                var ids = settled.Select(claim => claim.ClaimId).ToHashSet(StringComparer.Ordinal);
                var released = settled.SelectMany(claim => claim.ExecutionResourceClaimIds).ToHashSet(StringComparer.Ordinal);
                var nextResources = released.Count == 0 ? resourceClaims : resourceClaims.Select(claim => released.Contains(claim.ClaimId)
                    ? claim with { State = "released" } : claim).ToArray();
                var nextAttempts = legacyAttempts.Select(attempt => attempt.ProcessClaimId is { } id && ids.Contains(id)
                    ? attempt with { Phase = "stopped", ExitCode = liveProcesses.TryGetValue(id, out var live) ? live.Observe().ExitCode : attempt.ExitCode }
                    : attempt).ToArray();
                nextResources = ReleaseStoppedLegacyProjects(nextResources, nextAttempts);
                PublishProcessClaims(processClaims.Select(claim => ids.Contains(claim.ClaimId)
                    ? claim with { State = "stopped" } : claim).ToArray(), nextResources, nextAttempts);
                foreach (var id in ids)
                    if (liveProcesses.Remove(id, out var process)) process.Dispose();
                if (terminalsByRoot.TryGetValue(binding, out var terminals))
                {
                    for (var index = terminals.Count - 1; index >= 0; index--)
                    {
                        var session = terminals[index];
                        if (!ids.Contains(session.Target.ProcessClaimId)) continue;
                        (retired ??= []).Add(session);
                        terminals.RemoveAt(index);
                    }
                    if (terminals.Count == 0) terminalsByRoot.Remove(binding);
                }
            }
            catch (ContractError error) { return error.Code; }
        }
        if (retired is not null)
            foreach (var session in retired) session.ReleaseAfterDrain();
        return null;
    }

    private void PublishProcessClaims(RootProcessClaim[] next, SharedResourceClaim[]? resources = null, LegacyAttemptRecord[]? attempts = null,
        RootDrainIntent[]? drains = null)
    {
        try
        {
            resources ??= resourceClaims;
            attempts ??= legacyAttempts;
            var bytes = RecordBytes(owners.Values.Select(owner => owner.Binding).ToArray(), resources, volumeReservations, next,
                attempts: attempts, drains: drains);
            directory.Publish(RecordFile, bytes);
            publishedRecord = bytes;
            VerifyCurrent();
            processClaims = next;
            resourceClaims = resources;
            legacyAttempts = attempts;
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

    private void RequireNewProcessOperation(RootOwnerBinding binding, string operationId)
    {
        AuthorityJson.Validate(registry, "Uuid", operationId);
        if (processClaims.Any(claim => claim.Owner == binding && claim.OperationId == operationId))
            throw new ContractError("OperationConflict");
    }

    private ImmutableArray<string> RequireExecutionResources(RootOwnerBinding binding, string operationId, IReadOnlyList<string>? ids)
    {
        var claimIds = ids?.ToImmutableArray() ?? ImmutableArray<string>.Empty;
        if (claimIds.Distinct(StringComparer.Ordinal).Count() != claimIds.Length ||
            // Legacy attempts retain the shared project through their authority records.
            claimIds.Any(id => legacyAttempts.Any(attempt => attempt.Plan.Shared && attempt.ExecutionResourceClaimIds.Contains(id, StringComparer.Ordinal)) &&
                resourceClaims.Any(resource => resource.ClaimId == id && resource.ResourceKind == "project")) ||
            claimIds.Any(id => !resourceClaims.Any(held => held.ClaimId == id && held.BelongsTo(binding, operationId) &&
                held.State == "held" && IsProcessResource(held)))) throw new ContractError("OperationConflict");
        return claimIds;
    }

    private static bool IsProcessResource(SharedResourceClaim claim) => claim.ResourceKind is "agent-slot" or "project";

    internal ConPtySession PrepareTerminal(RootOwnerBinding binding, string operationId, string terminalId, long generation,
        WriterLease writer, CommandSpec command, string cwd, IReadOnlyList<Job> ancestors, string digest,
        short columns, short rows, IReadOnlyList<string>? executionResourceClaimIds = null)
    {
        lock (sync)
        {
            RequireAdmission(RequireBoundOwner(binding));
            RequireOrdinaryOperation(binding, operationId);
            RequireNewProcessOperation(binding, operationId);
            var target = new TerminalTarget(binding.RootId, binding.RestoreGeneration, terminalId, generation, Guid.NewGuid().ToString("D"));
            AuthorityJson.Validate(registry, "TerminalTarget", target);
            AuthorityJson.Validate(registry, "WriterLease", writer);
            if (processClaims.Any(claim => claim.Terminal is { } existing && existing.RootId == target.RootId &&
                existing.TerminalId == target.TerminalId && (claim.State == "registered" || existing.TerminalGeneration >= target.TerminalGeneration)))
                throw new ContractError("TerminalTargetStale");
            var resources = RequireExecutionResources(binding, operationId, executionResourceClaimIds);
            var terminal = ConPtyHost.CreateWithCountedInput(columns, rows);
            HostedProcess? process = null;
            try
            {
                process = HostedProcess.Prepare(command, cwd, ancestors, digest, terminal, claimId: target.ProcessClaimId);
                var session = new ConPtySession(this, binding, registry, process, terminal, target, writer);
                var claim = RootProcess.Identify(process, binding, Process, operationId, resources, false, target);
                PublishProcessClaims([.. processClaims, claim]);
                if (!terminalsByRoot.TryGetValue(binding, out var terminals)) terminalsByRoot.Add(binding, terminals = []);
                terminals.Add(session);
                return session;
            }
            catch
            {
                try { process?.Dispose(); } // The session cannot have resumed.
                finally { terminal.Dispose(); }
                throw;
            }
        }
    }

    internal string? RecordStoppedTerminal(RootOwnerBinding binding, ConPtySession session) =>
        RecordStoppedProcesses(binding, [session.Target.ProcessClaimId]);

    internal void Validate(RootOwnerBinding binding)
    {
        lock (sync) RequireBoundOwner(binding);
    }

    internal T AdmitTerminalInput<T>(RootOwnerBinding binding, Func<T> write)
    {
        lock (sync)
        {
            RequireAdmission(RequireBoundOwner(binding));
            return write();
        }
    }

    private RootOwner RequireBoundOwner(RootOwnerBinding binding, bool verifyRoot = true)
    {
        RequireUsable();
        if (binding is null) throw new ContractError("OwnerEpochStale");
        try { AuthorityJson.Validate(registry, "RootOwnerBinding", binding); }
        catch (ContractError) { throw new ContractError("OwnerEpochStale"); }
        var owner = owners.Values.FirstOrDefault(candidate => candidate.Binding == binding);
        if (owner is null) throw new ContractError("OwnerEpochStale");
        VerifyAuthorityOrFault();
        if (verifyRoot) VerifyRoot(owner);
        return owner;
    }

    private static void RequireAdmission(RootOwner owner)
    {
        if (owner.LegacyEnrollmentPending) throw new ContractError("OwnerRecoveryRequired", "The original legacy writer handoff is incomplete.");
        if (owner.DrainRequested) throw new ContractError("ResourceBusy", "The root is draining.");
    }

    public void Dispose()
    {
        AuthorityPipeServer? queryServer = null;
        try
        {
            lock (sync)
            {
                if (disposed) return;
                disposed = true;
                queryServer = readOnlyQueryServer;
                readOnlyQueryServer = null;
                try
                {
                    foreach (var process in liveProcesses.Values) process.Dispose();
                    foreach (var process in externalProcesses.Values) process.Dispose();
                    foreach (var terminal in terminalsByRoot.Values.SelectMany(sessions => sessions)) terminal.ReleaseCustody();
                    foreach (var project in legacyProjects.Values) project.Dispose();
                    foreach (var owner in owners.Values) owner.Dispose();
                }
                finally
                {
                    try { coordinatorProcessProof?.Dispose(); }
                    finally
                    {
                        try { resumeAdministrator?.Dispose(); }
                        finally
                        {
                            try { provisioningRegistrationProof?.Dispose(); }
                            finally
                            {
                                try { provisioningPayloadStageProof?.Dispose(); }
                                finally
                                {
                                    try { ownershipLock.Dispose(); }
                                    finally { directory.Dispose(); }
                                }
                            }
                        }
                    }
                }
            }
        }
        finally
        {
            // The serving loop can be waiting to enter QueryRootDrainStatus; never join it under sync.
            queryServer?.Dispose();
        }
    }

    private void RequireUsable()
    {
        if (disposed) throw new ContractError("OwnerEpochStale");
        if (faulted) throw Recovery();
        if (machineProvisioningIntent is not null) throw Recovery();
    }

    private void VerifyAuthorityOrFault()
    {
        try { VerifyCurrent(); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            faulted = true;
            throw OwnershipError(error);
        }
    }

    private void VerifyCurrent()
    {
        if (directory.GetOwnershipLockIdentity(ownershipLock, LockFile) != lockIdentity) throw Recovery();
        if (decommissioning)
        {
            verifyDecommissionCustody?.Invoke();
            decommissionAdministrator?.VerifyStillValid();
        }
        else if (!serviceRestartTest)
        {
            NativeIdentity.Verify(Process);
            verifyResumeCustody?.Invoke();
            coordinatorProcessProof?.VerifyStillValid();
            provisioningRegistrationProof?.VerifyStillValid();
            provisioningPayloadStageProof?.VerifyStillValid();
        }
        var actual = directory.Read(RecordFile);
        if (actual is null || !actual.AsSpan().SequenceEqual(publishedRecord)) throw Recovery();
    }

    private static void VerifyRoot(RootOwner owner)
    {
        try { owner.VerifyPublished(); }
        catch (Exception error) when (error is not OutOfMemoryException) { throw OwnershipError(error); }
    }

    private byte[] RecordBytes(RootOwnerBinding[] roots, SharedResourceClaim[] claims, VolumeReservation[] reservations,
        RootProcessClaim[]? processes = null, DeviceTopologyClaim[]? topology = null, LegacyAttemptRecord[]? attempts = null,
        RootDrainIntent[]? drains = null, ProductInstallRegistration[]? installs = null, RetentionPin[]? pins = null,
        DecommissionIntent? decommission = null, UpgradeIntent? upgrade = null, RootOwnerProcessBinding[]? ownerProcesses = null)
    {
        var allRoots = roots.Concat(admittedRoots.Values.Where(binding =>
            roots.All(root => root.RootId != binding.RootId))).ToArray();
        foreach (var binding in allRoots) AuthorityJson.Validate(registry, "RootOwnerBinding", binding);
        ownerProcesses ??= rootOwnerProcesses.Select(pair => new RootOwnerProcessBinding(
            allRoots.Single(binding => binding.RootId == pair.Key), pair.Value)).ToArray();
        ValidateRootOwnerProcesses(ownerProcesses, allRoots, Descriptor, registry);
        ValidateLegacyAttempts(attempts ?? legacyAttempts, allRoots.ToDictionary(root => root.RootId, StringComparer.Ordinal),
            claims, processes ?? processClaims, reservations);
        installs ??= productInstallRegistrations;
        pins ??= retentionPins;
        AuthorityLifecycleLedger.Validate(installs, pins);
        decommission ??= decommissionIntent;
        upgrade ??= upgradeIntent;
        ValidateDecommission(decommission, machineProvisioningIntent, Descriptor, lockIdentity.Key, installs, pins, upgrade);
        ValidateUpgrade(upgrade, machineProvisioningIntent, Descriptor, lockIdentity.Key);
        var kind = machineProvisioningIntent is null
            ? decommission?.Phase == "committed" ? "retired" : "isolated"
            : "provisioning";
        var record = new AuthorityRecord(RecordVersion, Descriptor, RecordedProcess, productVersion, allRoots, claims, reservations,
            processes ?? processClaims, topology ?? deviceTopology, attempts ?? legacyAttempts, rootAdmissionStarted, lockIdentity.Key,
            kind, drains ?? rootDrainIntents, rootRecoveryIntent,
            machineProvisioningIntent, installs.Length == 0 ? null : installs, pins.Length == 0 ? null : pins, decommission,
            upgrade, ownerProcesses.Length == 0 ? null : ownerProcesses);
        ValidateRootDrainIntents(record, registry);
        return AuthorityJson.Bytes(record);
    }

    private static string EndpointFor(DirectoryLease directory) => "ChipDeck-Authority-" + Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(directory.IdentityKey))).ToLowerInvariant();

    private static AuthorityRecord ValidatePrevious(byte[] bytes, DirectoryLease directory,
        ContractRegistry registry, string productVersion)
    {
        var json = ReadMetadata(bytes);
        if (!json.TryGetProperty("schemaVersion", out var schemaVersion) || schemaVersion.ValueKind != JsonValueKind.Number ||
            !schemaVersion.TryGetInt32(out var version) || version is < 16 or > RecordVersion)
            throw new ContractError("OwnerVersionConflict");
        if (!json.TryGetProperty("rootAdmissionStarted", out var admission) ||
            admission.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Recovery();
        var descriptorJson = RequiredObject(json, "descriptor");
        RequireVersion(descriptorJson, "protocolVersion");
        RequireVersion(descriptorJson, "resourceNamespaceVersion");
        var previous = AuthorityJson.Read<AuthorityRecord>(bytes);
        if (previous.ProductVersion != productVersion) throw new ContractError("OwnerVersionConflict");
        AuthorityJson.Validate(registry, "HostAuthorityDescriptor", previous.Descriptor);
        ValidateProcess(previous.Process, registry);
        AuthorityLifecycleLedger.Validate(previous.ProductInstallRegistrations, previous.RetentionPins);
        ValidateUpgrade(previous.UpgradeIntent, previous.MachineProvisioningIntent, previous.Descriptor, previous.LockIdentity);
        if (previous.Roots is null || previous.ResourceClaims is null || previous.VolumeReservations is null || previous.ProcessClaims is null ||
            previous.DeviceTopology is null || previous.LegacyAttempts is null || previous.RootDrainIntents is null ||
            previous.Descriptor.CoordinatorProcessIdentity != previous.Process.Identity ||
            previous.Descriptor.BootIdentity != previous.Process.BootIdentity ||
            previous.Descriptor.CoordinationStoreIdentity != directory.IdentityKey) throw Recovery();
        if (!previous.RootAdmissionStarted && (previous.Roots.Length != 0 || previous.ResourceClaims.Length != 0 ||
            previous.VolumeReservations.Length != 0 || previous.ProcessClaims.Length != 0 || previous.DeviceTopology.Length != 0 || previous.LegacyAttempts.Length != 0)) throw Recovery();
        var rootIds = new HashSet<string>(StringComparer.Ordinal);
        var ownerIds = new HashSet<string>(StringComparer.Ordinal);
        var claimIds = new HashSet<string>(StringComparer.Ordinal);
        var rootClaimIds = new HashSet<string>(StringComparer.Ordinal);
        var rootUserSid = previous.MachineProvisioningIntent is { } provisioning &&
            provisioning.FrozenPlan.Policy.ClientSids.Length == 1 &&
            provisioning.Phase is "service-owned" or "provisioned"
            ? provisioning.FrozenPlan.Policy.ClientSids[0] : previous.Process.UserSid;
        foreach (var binding in previous.Roots)
        {
            AuthorityJson.Validate(registry, "RootOwnerBinding", binding);
            if (binding.HostAuthorityId != previous.Descriptor.AuthorityId ||
                binding.AuthorityEpoch != previous.Descriptor.AuthorityEpoch ||
                !StringComparer.OrdinalIgnoreCase.Equals(binding.UserSid, rootUserSid) || !rootIds.Add(binding.RootId) ||
                !ownerIds.Add(binding.OwnerId) || !rootClaimIds.Add(binding.RootClaimId)) throw Recovery();
        }
        ValidateRootOwnerProcesses(previous.RootOwnerProcesses ?? [], previous.Roots, previous.Descriptor, registry);
        var byRoot = previous.Roots.ToDictionary(binding => binding.RootId, StringComparer.Ordinal);
        var rootReservations = new HashSet<string>(StringComparer.Ordinal);
        long lastToken = 0;
        foreach (var claim in previous.ResourceClaims)
        {
            AuthorityJson.Validate(registry, "SharedResourceClaim", claim);
            if (claim.HostAuthorityId != previous.Descriptor.AuthorityId || claim.AuthorityEpoch != previous.Descriptor.AuthorityEpoch ||
                !byRoot.TryGetValue(claim.RootId, out var binding) || claim.RestoreGeneration != binding.RestoreGeneration ||
                claim.OwnerSid != binding.UserSid || claim.ClaimClass is not ("resource-reservation" or "execution") ||
                claim.FencingToken <= lastToken || !claimIds.Add(claim.ClaimId)) throw Recovery();
            if (claim.ResourceKind == "data-root" && (claim.ClaimId != binding.RootClaimId || claim.ClaimClass != "resource-reservation" ||
                claim.State is not ("held" or "unknown") || !rootReservations.Add(binding.RootId))) throw Recovery();
            lastToken = claim.FencingToken;
        }
        foreach (var binding in previous.Roots)
            if (!rootReservations.Contains(binding.RootId) && !claimIds.Add(binding.RootClaimId)) throw Recovery();
        var topologyKeys = new HashSet<(string RootId, string OperationId)>();
        var resourcesByOperation = previous.ResourceClaims.ToLookup(claim => (claim.RootId, claim.OperationId));
        foreach (var topology in previous.DeviceTopology)
        {
            if (topology is null || topology.Endpoints is not { Length: > 0 and <= 16 } ||
                !topologyKeys.Add((topology.RootId, topology.OperationId))) throw Recovery();
            var claims = resourcesByOperation[(topology.RootId, topology.OperationId)]
                .Where(claim => claim.ResourceKind is "device" or "dut").ToArray();
            if (claims.Length == 0 || claims.Any(claim => claim.State != claims[0].State)) throw Recovery();
            var devices = claims.Where(claim => claim.ResourceKind == "device").Select(claim => claim.ResourceIdentity).ToHashSet(StringComparer.Ordinal);
            var duts = claims.Where(claim => claim.ResourceKind == "dut").Select(claim => claim.ResourceIdentity).ToHashSet(StringComparer.Ordinal);
            if (topology.Endpoints.Any(endpoint => endpoint is null || !SharedResourceClaims.ValidGenerations(endpoint) ||
                    !devices.Remove(endpoint.DeviceIdentity)) || devices.Count != 0 ||
                topology.Endpoints.GroupBy(endpoint => endpoint.DutId).Any(group => group.Any(endpoint => endpoint.DutGeneration != group.First().DutGeneration)) ||
                !duts.SetEquals(topology.Endpoints.Select(endpoint => endpoint.DutId))) throw Recovery();
        }
        if (previous.ResourceClaims.Any(claim => (claim.ResourceKind is "device" or "dut") &&
            !topologyKeys.Contains((claim.RootId, claim.OperationId)))) throw Recovery();
        var operations = new HashSet<(string RootId, string OperationId)>();
        foreach (var reservation in previous.VolumeReservations)
        {
            AuthorityJson.Validate(registry, "Uuid", reservation.Id);
            AuthorityJson.Validate(registry, "Uuid", reservation.OperationId);
            if (reservation.HostAuthorityId != previous.Descriptor.AuthorityId || reservation.AuthorityEpoch != previous.Descriptor.AuthorityEpoch ||
                !byRoot.TryGetValue(reservation.RootId, out var binding) || reservation.RestoreGeneration != binding.RestoreGeneration ||
                !claimIds.Add(reservation.Id) || !operations.Add((reservation.RootId, reservation.OperationId)) ||
                string.IsNullOrEmpty(reservation.VolumeIdentity) || string.IsNullOrWhiteSpace(reservation.Purpose) || reservation.Purpose.Length > 128 ||
                reservation.EstimatedBytes < 1 || reservation.MaxBytes < reservation.EstimatedBytes || reservation.MaxBytes > VolumeReservation.MaximumBytes ||
                reservation.ConsumedBytes < 0 || reservation.ConsumedBytes > reservation.MaxBytes ||
                reservation.State is not ("held" or "unknown" or "released")) throw Recovery();
        }
        operations.Clear();
        var resourcesById = previous.ResourceClaims.ToDictionary(claim => claim.ClaimId, StringComparer.Ordinal);
        var processResources = new HashSet<string>(StringComparer.Ordinal);
        var workspaceRoots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var claim in previous.ProcessClaims)
        {
            if (claim is null || claim.Owner is null || !byRoot.TryGetValue(claim.Owner.RootId, out var binding) || claim.Owner != binding ||
                !claimIds.Add(claim.ClaimId) || !operations.Add((claim.Owner.RootId, claim.OperationId)) ||
                claim.State is not ("registered" or "stopped") ||
                (claim.WorkspaceWriter && claim.State == "registered" && !workspaceRoots.Add(binding.RootId))) throw Recovery();
            AuthorityJson.Validate(registry, "Uuid", claim.ClaimId);
            AuthorityJson.Validate(registry, "Uuid", claim.OperationId);
            ValidateProcess(claim.Process, registry);
            var ownerLogonSessionId = binding.OwnerLogonSessionId ?? previous.Process.LogonSessionId;
            if (claim.Process.UserSid != binding.UserSid || claim.Process.BootIdentity != previous.Process.BootIdentity ||
                claim.Process.LogonSessionId != ownerLogonSessionId) throw Recovery();
            if (claim.RootOwnerProcess is { } ownerProcess)
            {
                if (claim.ExternalStage is not ("not-started" or "resume-intent" or "resume-reported" or "stop-intent" or "stopped") ||
                    !(previous.RootOwnerProcesses ?? []).Any(entry => entry.Owner == binding && entry.Process == ownerProcess) ||
                    (claim.State == "stopped") != (claim.ExternalStage == "stopped"))
                    throw Recovery();
                ValidateProcess(ownerProcess, registry);
            }
            else if (claim.ExternalStage is not null) throw Recovery();
            if (claim.Terminal is { } terminal)
            {
                AuthorityJson.Validate(registry, "TerminalTarget", terminal);
                if (terminal.RootId != binding.RootId || terminal.RestoreGeneration != binding.RestoreGeneration ||
                    terminal.ProcessClaimId != claim.ClaimId || claim.WorkspaceWriter) throw Recovery();
            }
            if (claim.ExecutionResourceClaimIds.IsDefault || claim.ExecutionResourceClaimIds.Any(id => id is null || !processResources.Add(id) ||
                !resourcesById.TryGetValue(id, out var resource) || !IsProcessResource(resource) ||
                !resource.BelongsTo(binding, claim.OperationId) || resource.State != (claim.State == "stopped" ? "released" : "held"))) throw Recovery();
        }
        ValidateRootDrainIntents(previous, registry);
        ValidateLegacyAttempts(previous.LegacyAttempts, byRoot, previous.ResourceClaims, previous.ProcessClaims, previous.VolumeReservations);
        ValidateRollback(previous.RootRecoveryIntent, byRoot, previous);
        ValidateProvisioning(previous, directory, registry);
        return previous;
    }

    internal static void ValidateProcess(ProcessEvidence process, ContractRegistry registry)
    {
        if (process is null) throw Recovery();
        AuthorityJson.Validate(registry, "ProcessIdentity", process.Identity);
        RequireText(process.UserSid, 512);
        RequireText(process.LogonSessionId, 512);
        RequireText(process.BootIdentity, 512);
        if (!long.TryParse(process.CreationFileTime, NumberStyles.None, CultureInfo.InvariantCulture, out var fileTime) ||
            fileTime <= 0 || fileTime.ToString(CultureInfo.InvariantCulture) != process.CreationFileTime)
            throw Recovery();
        if (DateTime.FromFileTimeUtc(fileTime).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture) !=
            process.Identity.StartedAt) throw Recovery();
    }

    private static void ValidateRootOwnerProcesses(RootOwnerProcessBinding[] hosts, RootOwnerBinding[] roots,
        HostAuthorityDescriptor descriptor, ContractRegistry registry)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var host in hosts)
        {
            if (host is null || host.Owner is null || host.Process is null ||
                !seen.Add(host.Owner.RootId) || !roots.Any(binding => binding == host.Owner)) throw Recovery();
            ValidateProcess(host.Process, registry);
            if (host.Owner.HostAuthorityId != descriptor.AuthorityId || host.Owner.AuthorityEpoch != descriptor.AuthorityEpoch ||
                host.Process.UserSid != host.Owner.UserSid || host.Process.BootIdentity != descriptor.BootIdentity ||
                host.Owner.OwnerLogonSessionId is not { } session || host.Process.LogonSessionId != session)
                throw Recovery();
        }
    }

    internal static void RequirePristine(DirectoryLease directory, params string[] allowedFiles)
    {
        directory.Verify();
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory.Path))
            if (!allowedFiles.Contains(Path.GetFileName(entry), StringComparer.Ordinal)) throw Recovery();
        directory.Verify();
    }

    internal static JsonElement ReadMetadata(byte[] bytes)
    {
        if (bytes.Length > AuthorityJson.MaxBytes) throw Recovery();
        return WireJson.Parse(bytes);
    }

    internal static JsonElement RequiredObject(JsonElement json, string field)
    {
        if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty(field, out var value) ||
            value.ValueKind != JsonValueKind.Object) throw Recovery();
        return value;
    }

    internal static void RequireVersion(JsonElement json, string field, int expected = 1)
    {
        if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty(field, out var value) ||
            value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var version)) throw Recovery();
        if (version != expected) throw new ContractError("OwnerVersionConflict");
    }

    private static void RequireText(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.EnumerateRunes().Count() > maxLength) throw Recovery();
    }

    internal static ContractError Recovery() => new("OwnerRecoveryRequired");

    internal static ContractError OwnershipError(Exception error) => error is ContractError contract &&
        contract.Code is "ResourceBusy" or "OwnerWriterActive" or "OwnerVersionConflict" or "OwnerRecoveryRequired" or "OwnerEpochStale"
        ? contract : Recovery();
}
