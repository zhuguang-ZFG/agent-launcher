using System.Buffers.Binary;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Host.Transport;
using Microsoft.Win32;

namespace AgentLauncher.Host.Tests;

// Real TEMP directory/lock/record checks with the current user's owner SID.
// These checks do not claim an administrator-owned machine deployment or SCM success.
internal static class FixedProvisioningCreationChecks
{
    private const string ProductVersion = "0.1.0-alpha.1";
    private const string RecordFile = ".chipdeck-authority.json";
    private const string LockFile = ".chipdeck-authority.lock";
    private static readonly SecurityIdentifier ServiceSid = new(AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName));

    internal static IReadOnlyList<OwnershipCheckResult> Run(string scratch, string schemaDirectory)
    {
        var root = NewDirectory(ValidateScratch(scratch), "first-provisioning");
        var registry = ContractRegistry.Load(schemaDirectory);
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User ?? throw new InvalidOperationException("The fixture requires the current user SID.");
        var results = new List<OwnershipCheckResult>();

        Check("F06 first provisioning publish contains intent and never an isolated empty authority", evidence =>
        {
            var parentPath = NewDirectory(root, "first-record");
            var target = Path.Combine(parentPath, "store");
            var plan = FreezePlan(target);
            var operationId = Guid.NewGuid().ToString("D");
            using var parent = DirectoryLease.Open(parentPath);
            using var created = parent.CreateExpectedAbsentForTest("store", ServiceSid, owner);
            var creation = CreateInitialRecord(created, plan, operationId, registry);
            using var authority = creation.Authority;
            var first = JsonNode.Parse(creation.FirstRecord)!;
            Require(first["coordinationKind"]!.GetValue<string>() == "provisioning" &&
                first["machineProvisioningIntent"] is not null,
                "The first actual durable publication was an isolated empty authority rather than the provisioning intent.");
            var intent = first["machineProvisioningIntent"]!;
            Require(intent["schemaVersion"]!.GetValue<int>() == 2 && intent["revision"]!.GetValue<long>() == 1 &&
                intent["phase"]!.GetValue<string>() == "intent-recorded" && intent["operationId"]!.GetValue<string>() == operationId &&
                intent["planDigest"]!.GetValue<string>() == plan.PlanDigest && intent["handoffNonce"] is null,
                "The first record lost the original operation, frozen plan or initial phase.");
            Require(first["rootAdmissionStarted"]!.GetValue<bool>() == false &&
                first["roots"]!.AsArray().Count == 0 && first["resourceClaims"]!.AsArray().Count == 0 &&
                first["processClaims"]!.AsArray().Count == 0 && first["volumeReservations"]!.AsArray().Count == 0,
                "Initial provisioning acquired roots or resources.");
            Require(intent["storeIdentity"]!.GetValue<string>() == created.IdentityKey &&
                intent["lockIdentity"]!.GetValue<string>() == first["lockIdentity"]!.GetValue<string>() &&
                intent["authorityId"]!.GetValue<string>() == authority.Descriptor.AuthorityId &&
                intent["authorityEpoch"]!.GetValue<string>() == authority.Descriptor.AuthorityEpoch,
                "The first intent is not bound to its original directory, lock and authority.");
            Require(creation.FirstRecord.SequenceEqual(Record(target)), "The creation path published another record after its first intent.");
            Require(Directory.GetFileSystemEntries(target).Select(Path.GetFileName).Order(StringComparer.Ordinal)
                .SequenceEqual(new[] { RecordFile, LockFile }.Order(StringComparer.Ordinal)),
                "Initial provisioning created a second journal or unrelated durable file.");
            evidence["initialRecordDigest"] = Hash(creation.FirstRecord);
            evidence["operationId"] = operationId;
            evidence["firstPublishedPhase"] = "intent-recorded";
        });

        Check("F06 provisioning status reads a stable record while the service writer holds the lock", evidence =>
        {
            var parentPath = NewDirectory(root, "lock-free-read");
            var target = Path.Combine(parentPath, "store");
            var plan = FreezePlan(target);
            var operationId = Guid.NewGuid().ToString("D");
            using var parent = DirectoryLease.Open(parentPath);
            using var created = parent.CreateExpectedAbsentForTest("store", ServiceSid, owner);
            var creation = CreateInitialRecord(created, plan, operationId, registry);
            using var authority = creation.Authority;
            ExpectRefusal(() => HostAuthority.InspectProvisioning(target, registry, ProductVersion, operationId, plan.PlanDigest), "OwnerWriterActive");
            var read = HostAuthority.ReadProvisioningTarget(target, registry, ProductVersion, operationId);
            Require(read.Intent.OperationId == operationId && read.Intent.Phase == "intent-recorded" &&
                read.RecordDigest == Hash(creation.FirstRecord) && read.Process == authority.Process &&
                read.Descriptor.AuthorityId == authority.Descriptor.AuthorityId,
                "The lock-free read did not return the stable original record while the writer held the lock.");
            evidence["lockHeldByWriter"] = true;
            evidence["directInspectionRefused"] = true;
            evidence["recordDigest"] = read.RecordDigest;
        });

        Check("F06 provisioning status round-trips through the live writer query while it holds the lock", evidence =>
        {
            var parentPath = NewDirectory(root, "writer-query");
            var target = Path.Combine(parentPath, "store");
            var plan = FreezePlan(target);
            var operationId = Guid.NewGuid().ToString("D");
            using var parent = DirectoryLease.Open(parentPath);
            using var created = parent.CreateExpectedAbsentForTest("store", ServiceSid, owner);
            var creation = CreateInitialRecord(created, plan, operationId, registry);
            using var authority = creation.Authority;
            authority.EnsureProvisioningQueryServerForTest();
            var digest = Hash(creation.FirstRecord);
            var queryDescriptor = authority.Descriptor with
            { Endpoint = AuthorityPipeServer.QueryEndpoint(authority.Descriptor.Endpoint) };
            using (var raw = new NamedPipeClientStream(".", queryDescriptor.Endpoint, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                raw.Connect(2000);
                var header = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(header, AuthorityJson.MaxBytes + 1);
                raw.Write(header, 0, header.Length);
                raw.Flush();
                var closed = false;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try { closed = raw.ReadAsync(new byte[1], timeout.Token).AsTask().GetAwaiter().GetResult() == 0; }
                catch (OperationCanceledException) { }
                catch (IOException) { }
                Require(closed, "The provisioning query server accepted an oversized frame instead of refusing its header.");
            }
            var reply = AuthorityPipeClient.QueryProvisioningStatusAsync(queryDescriptor, authority.Process, operationId, digest,
                TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            Require(reply.OperationId == operationId && reply.Phase == "intent-recorded" && reply.Revision == 1 &&
                reply.RecordDigest == digest && !reply.Ready,
                "The live writer query did not return its retained record and non-ready phase.");
            var faulted = typeof(HostAuthority).GetField("faulted", BindingFlags.Instance | BindingFlags.NonPublic)!;
            faulted.SetValue(authority, true);
            var refused = false;
            try
            {
                AuthorityPipeClient.QueryProvisioningStatusAsync(queryDescriptor, authority.Process, operationId, digest,
                    TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            }
            catch (ContractError error) { refused = error.Code == "OwnerRecoveryRequired"; }
            Require(refused, "A faulted writer still answered the durable record as ready.");
            evidence["queryPhase"] = reply.Phase;
            evidence["queryRevision"] = reply.Revision;
            evidence["faultRefused"] = true;
        });

        Check("F06 first provisioning writer rejects root and resource admission without publication", evidence =>
        {
            var parentPath = NewDirectory(root, "admission");
            var target = Path.Combine(parentPath, "store");
            var plan = FreezePlan(target);
            using var parent = DirectoryLease.Open(parentPath);
            using var created = parent.CreateExpectedAbsentForTest("store", ServiceSid, owner);
            var creation = CreateInitialRecord(created, plan, Guid.NewGuid().ToString("D"), registry);
            using var authority = creation.Authority;
            var rootPath = NewDirectory(root, "blocked-root");
            ExpectRefusal(() => authority.ClaimRoot(rootPath));
            var foreign = new RootOwnerBinding(Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"),
                Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"), owner.Value,
                authority.Descriptor.AuthorityId, authority.Descriptor.AuthorityEpoch, Guid.NewGuid().ToString("D"));
            ExpectRefusal(() => authority.HoldResources(foreign, Guid.NewGuid().ToString("D"), true, null));
            Require(!Directory.EnumerateFileSystemEntries(rootPath).Any() && Record(target).SequenceEqual(creation.FirstRecord),
                "Rejected provisioning admission wrote root metadata or another authority record.");
            evidence["rootFilesCreated"] = 0;
        });

        Check("F06 first provisioning invalid frozen input leaves no lock or authority record", evidence =>
        {
            foreach (var change in new[] { "plan-digest", "operation-id", "client-sid" })
            {
                var parentPath = NewDirectory(root, "invalid-" + change);
                var target = Path.Combine(parentPath, "store");
                var plan = FreezePlan(target);
                var operationId = Guid.NewGuid().ToString("D");
                if (change == "plan-digest") plan = plan with { PlanDigest = new string('f', 64) };
                if (change == "operation-id") operationId = "not-an-operation-id";
                if (change == "client-sid")
                {
                    var changed = plan.Plan with { Policy = plan.Plan.Policy with { ClientSids = ["S-1-5-18"] } };
                    plan = plan with { Plan = changed, PlanDigest = WireJson.Digest(AuthorityJson.Bytes(changed)) };
                }
                using var parent = DirectoryLease.Open(parentPath);
                using var created = parent.CreateExpectedAbsentForTest("store", ServiceSid, owner);
                ExpectRefusal(() => { var creation = CreateInitialRecord(created, plan, operationId, registry); creation.Authority.Dispose(); });
                Require(Directory.Exists(target) && !Directory.EnumerateFileSystemEntries(target).Any(),
                    "An invalid initial request wrote a lock or an isolated authority before rejecting its frozen input.");
            }
            evidence["invalidInitialRequestsRefused"] = 3;
        });

        Check("F06 first provisioning collision retains created directory and unknown bytes", evidence =>
        {
            var parentPath = NewDirectory(root, "collision");
            var target = Path.Combine(parentPath, "store");
            var plan = FreezePlan(target);
            using var parent = DirectoryLease.Open(parentPath);
            using var created = parent.CreateExpectedAbsentForTest("store", ServiceSid, owner);
            var sentinel = Path.Combine(target, "unknown.bin");
            File.WriteAllText(sentinel, "do-not-delete-or-adopt");
            var expectedIdentity = created.IdentityKey;
            ExpectRefusal(() => { var creation = CreateInitialRecord(created, plan, Guid.NewGuid().ToString("D"), registry); creation.Authority.Dispose(); });
            using var retained = DirectoryLease.Open(target);
            Require(retained.IdentityKey == expectedIdentity && File.ReadAllText(sentinel) == "do-not-delete-or-adopt" &&
                !File.Exists(Path.Combine(target, RecordFile)), "An initialization failure removed or adopted the recovery directory.");
            evidence["retainedDirectoryIdentity"] = expectedIdentity;
            evidence["retainedUnknownBytes"] = true;
        });

        Check("F06 explicit provisioning parent transfer closes the whole original lease chain", evidence =>
        {
            var ancestorPath = NewDirectory(root, "ancestor");
            var parentPath = NewDirectory(ancestorPath, "parent");
            using var ancestor = DirectoryLease.Open(ancestorPath);
            using var parent = OpenIsolatedAnchored(parentPath, ancestor);
            using var child = parent.CreateExpectedAbsentForTest("store", ServiceSid, owner);
            TransferParent(child);
            child.Dispose();
            ExpectRefusal(parent.Verify);
            ExpectRefusal(ancestor.Verify);
            Require(Directory.Exists(Path.Combine(parentPath, "store")), "Disposing the transferred lease deleted its recovery directory.");
            evidence["parentAndAncestorClosed"] = true;
        });

        foreach (var failureStage in new[] { 1, 2 })
        {
            Check(failureStage == 1
                ? "F06 first provisioning prelock verifier fault retains empty directory and closes lease"
                : "F06 first provisioning prepublication verifier fault retains original lock and refuses recreation", evidence =>
            {
                var parentPath = NewDirectory(root, "verification-fault-" + failureStage);
                var target = Path.Combine(parentPath, "store");
                var plan = FreezePlan(target);
                using var parent = DirectoryLease.Open(parentPath);
                using var created = parent.CreateExpectedAbsentForTest("store", ServiceSid, owner);
                var expectedIdentity = created.IdentityKey;
                var verifications = 0;
                Action verifier = () =>
                {
                    NativeIdentity.Verify(NativeIdentity.Current());
                    if (++verifications == failureStage) throw new ContractError("HostAuthorityUnavailable", "Isolated first-record verifier fault.");
                };
                ExpectRefusal(() => InvokeInitialRecord(created, plan, Guid.NewGuid().ToString("D"), registry, verifier).Dispose());
                Require(verifications == failureStage && Directory.Exists(target) && !File.Exists(Path.Combine(target, RecordFile)),
                    "The injected verifier fault skipped its intended boundary, deleted the directory or published an authority record.");
                ExpectRefusal(created.Verify);
                using var retained = DirectoryLease.Open(target);
                Require(retained.IdentityKey == expectedIdentity, "The fault replaced the original created directory.");
                if (failureStage == 1)
                {
                    Require(!Directory.EnumerateFileSystemEntries(target).Any(), "A prelock verifier failure wrote metadata.");
                }
                else
                {
                    DirectoryLease.FileIdentity originalLock;
                    using (var held = retained.OpenExclusive(LockFile, out var createdLock, existingOnly: true))
                    {
                        Require(!createdLock && held.Length == 0, "A publication-boundary failure did not retain its original empty lock.");
                        originalLock = retained.GetOwnershipLockIdentity(held, LockFile);
                    }
                    var bytes = File.ReadAllBytes(Path.Combine(target, LockFile));
                    ExpectRefusal(() => HostAuthority.Open(target, registry, ProductVersion).Dispose());
                    using var heldAgain = retained.OpenExclusive(LockFile, out var recreated, existingOnly: true);
                    Require(!recreated && retained.GetOwnershipLockIdentity(heldAgain, LockFile) == originalLock &&
                        heldAgain.Length == bytes.Length && !File.Exists(Path.Combine(target, RecordFile)),
                        "An ordinary open recreated, adopted or rewrote the retained first-publication lock.");
                    evidence["retainedLockIdentity"] = originalLock.Key;
                }
                evidence["faultAtVerifierCall"] = failureStage;
                evidence["retainedDirectoryIdentity"] = expectedIdentity;
            });
        }

        Check("F06 first provisioning out of memory propagates after original handle cleanup", evidence =>
        {
            var parentPath = NewDirectory(root, "memory-fault");
            var target = Path.Combine(parentPath, "store");
            var plan = FreezePlan(target);
            using var parent = DirectoryLease.Open(parentPath);
            using var created = parent.CreateExpectedAbsentForTest("store", ServiceSid, owner);
            var calls = 0;
            try
            {
                InvokeInitialRecord(created, plan, Guid.NewGuid().ToString("D"), registry, () =>
                {
                    if (++calls == 2) throw new OutOfMemoryException("Isolated exception-boundary injection; no memory exhaustion.");
                }).Dispose();
                throw new InvalidOperationException("The initial kernel swallowed the out-of-memory exception.");
            }
            catch (OutOfMemoryException) { }
            Require(calls == 2 && Directory.Exists(target) && !File.Exists(Path.Combine(target, RecordFile)),
                "Out-of-memory handling published a record or deleted the recovery directory.");
            ExpectRefusal(created.Verify);
            using var retained = DirectoryLease.Open(target);
            using var originalLock = retained.OpenExclusive(LockFile, out var recreated, existingOnly: true);
            Require(!recreated && originalLock.Length == 0, "Out-of-memory cleanup leaked the original lock or recreated it.");
            evidence["exceptionInjectionOnly"] = true;
            evidence["originalLockReleasedAndRetained"] = true;
        });

        Check("F06 provisioning directory postcreate memory fault retains bytes and releases its handle", evidence =>
        {
            var parentPath = NewDirectory(root, "directory-memory-fault");
            var target = Path.Combine(parentPath, "store");
            var moved = Path.Combine(parentPath, "retained-store");
            using var parent = DirectoryLease.Open(parentPath);
            try
            {
                parent.CreateExpectedAbsentForTest("store", ServiceSid, owner, () =>
                {
                    File.WriteAllText(Path.Combine(target, "sentinel.txt"), "retained-directory-memory-fault");
                    throw new OutOfMemoryException("Isolated post-create exception injection; no memory exhaustion.");
                }).Dispose();
                throw new InvalidOperationException("Directory creation swallowed the out-of-memory exception.");
            }
            catch (OutOfMemoryException) { }
            Require(Directory.Exists(target) && File.ReadAllText(Path.Combine(target, "sentinel.txt")) ==
                "retained-directory-memory-fault", "Post-create memory failure deleted the directory or its evidence.");
            parent.Verify();
            // Both paths are fixed children of the validated isolated TEMP root.
            // A leaked native child handle denies this rename through its share mode.
            Directory.Move(target, moved);
            Require(File.ReadAllText(Path.Combine(moved, "sentinel.txt")) == "retained-directory-memory-fault",
                "Closing the failed child changed its recovery bytes.");
            evidence["exceptionInjectionOnly"] = true;
            evidence["retainedBytes"] = true;
            evidence["childHandleReleased"] = true;
        });

        Check("F06 fixed provisioning refuses a real nonadministrator before any machine write", evidence =>
        {
            Require(!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator),
                "This native rejection case requires a standard-user process and must not attempt administrator deployment.");
            var before = FixedCoordinationStore.ObserveForPlan();
            var plan = FreezePlan(Path.Combine(NewDirectory(root, "not-fixed"), "store"));
            ExpectRefusal(() => InvokeFixedFactory(plan, Guid.NewGuid().ToString("D"), registry), "AccessDenied");
            Require(AuthorityJson.Bytes(FixedCoordinationStore.ObserveForPlan()).SequenceEqual(AuthorityJson.Bytes(before)),
                "A nonadministrator changed the fixed machine directory or anchor observation.");
            evidence["realAdministratorToken"] = false;
            evidence["machineMutation"] = false;
        });

        Check("F06 fixed provisioning refuses an actual thread token without machine writes", evidence =>
        {
            var before = FixedCoordinationStore.ObserveForPlan();
            var plan = FreezePlan(Path.Combine(NewDirectory(root, "impersonated"), "store"));
            WindowsIdentity.RunImpersonated(identity.AccessToken,
                () => ExpectRefusal(() => InvokeFixedFactory(plan, Guid.NewGuid().ToString("D"), registry), "AccessDenied"));
            Require(AuthorityJson.Bytes(FixedCoordinationStore.ObserveForPlan()).SequenceEqual(AuthorityJson.Bytes(before)),
                "A thread-impersonating caller changed the fixed machine directory or anchor observation.");
            evidence["actualThreadImpersonation"] = true;
            evidence["machineMutation"] = false;
        });
        return results;

        void Check(string name, Action<Dictionary<string, object?>> action)
        {
            var evidence = new Dictionary<string, object?> { ["scope"] = "isolated-current-user-first-record-kernel",
                ["administratorDeploymentProof"] = false, ["nativeServiceStarted"] = false };
            Console.Error.WriteLine("START " + name);
            try { action(evidence); results.Add(new(name, true, null, evidence)); }
            catch (Exception error) when (error is not OutOfMemoryException) { results.Add(new(name, false, error.ToString(), evidence)); }
            Console.Error.WriteLine($"END {name} (passed={results[^1].Passed})");
        }
    }

    private static (HostAuthority Authority, byte[] FirstRecord) CreateInitialRecord(DirectoryLease created,
        AuthorityPlanResult plan, string operationId, ContractRegistry registry)
    {
        var process = NativeIdentity.Current();
        Action verifyWriter = () =>
        {
            NativeIdentity.Verify(process);
            Require(!File.Exists(Path.Combine(created.Path, RecordFile)),
                "An isolated authority record was published before verification of the first provisioning publication.");
        };
        var authority = InvokeInitialRecord(created, plan, operationId, registry, verifyWriter);
        return (authority, Record(created.Path));
    }

    private static HostAuthority InvokeInitialRecord(DirectoryLease created, AuthorityPlanResult plan, string operationId,
        ContractRegistry registry, Action verifyWriter)
    {
        var method = typeof(HostAuthority).GetMethod("CreateInitialProvisioningRecord", BindingFlags.Static | BindingFlags.NonPublic) ??
            throw new InvalidOperationException("The safe initial provisioning publication kernel is not available yet.");
        try { return (HostAuthority)method.Invoke(null, [created, plan, operationId, registry, ProductVersion, verifyWriter])!; }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
    }

    private static void TransferParent(DirectoryLease child)
    {
        var method = typeof(DirectoryLease).GetMethod("TransferProvisioningParentOwnership", BindingFlags.Instance | BindingFlags.NonPublic) ??
            throw new InvalidOperationException("The explicit provisioning parent ownership transfer is not available yet.");
        try { method.Invoke(child, null); }
        catch (TargetInvocationException error) when (error.InnerException is ContractError contract) { throw contract; }
    }

    private static DirectoryLease OpenIsolatedAnchored(string path, DirectoryLease ancestor)
    {
        var method = typeof(DirectoryLease).GetMethod("Open", BindingFlags.Static | BindingFlags.NonPublic, null,
            [typeof(string), typeof(bool), typeof(SecurityIdentifier), typeof(DirectoryLease[])], null)!;
        try { return (DirectoryLease)method.Invoke(null, [path, false, null, new[] { ancestor }])!; }
        catch (TargetInvocationException error) when (error.InnerException is ContractError contract) { throw contract; }
    }

    private static void InvokeFixedFactory(AuthorityPlanResult plan, string operationId, ContractRegistry registry)
    {
        var method = typeof(HostAuthority).GetMethod("CreateFixedProvisioning", BindingFlags.Static | BindingFlags.NonPublic) ??
            throw new InvalidOperationException("The fixed provisioning factory is not available yet.");
        try { ((HostAuthority)method.Invoke(null, [plan, operationId, registry, ProductVersion])!).Dispose(); }
        catch (TargetInvocationException error) when (error.InnerException is ContractError contract) { throw contract; }
    }

    private static AuthorityPlanResult FreezePlan(string target)
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var cryptography = machine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography", false);
        var payload = Path.Combine(Path.GetDirectoryName(target)!, "synthetic-payload-not-deployed");
        var plan = AuthorityPlanning.Create("provision", new(Environment.MachineName,
            cryptography?.GetValue("MachineGuid", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string),
            NativeIdentity.Current().UserSid, FixedCoordinationStore.ObserveForPlanAt(target),
            new ServiceObservation("absent", "Win32:1060"), new PayloadObservation("Observed", Hash(Encoding.UTF8.GetBytes("synthetic payload")),
                Hash(Encoding.UTF8.GetBytes("synthetic manifest")), payload, Path.Combine(payload, "payload-manifest.json"),
                "admin-reviewed-digest", 9, 1024, null, "Isolated first-record metadata fixture; no administrator or SCM proof."));
        Require(plan.Plan.State == "reviewable" && plan.Plan.Blockers.IsEmpty, "The TEMP fixture could not freeze an absent plan.");
        return plan;
    }

    private static byte[] Record(string directory) => File.ReadAllBytes(Path.Combine(directory, RecordFile));
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static string NewDirectory(string parent, string prefix) => Directory.CreateDirectory(Path.Combine(parent,
        prefix + "-" + Guid.NewGuid().ToString("N"))).FullName;
    private static string ValidateScratch(string path)
    {
        var physical = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        var temporary = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
        Require(Path.IsPathFullyQualified(path) && Directory.Exists(path) &&
            physical.StartsWith(temporary + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
            Path.GetRelativePath(temporary, physical).Split(Path.DirectorySeparatorChar)[0]
                .StartsWith("AgentLauncher-tests-", StringComparison.Ordinal), "Scratch must be an isolated AgentLauncher-tests directory under TEMP.");
        for (var ancestor = new DirectoryInfo(physical); ancestor is not null; ancestor = ancestor.Parent)
        {
            Require((ancestor.Attributes & FileAttributes.ReparsePoint) == 0, "Scratch cannot traverse a reparse point.");
            if (StringComparer.OrdinalIgnoreCase.Equals(ancestor.FullName.TrimEnd(Path.DirectorySeparatorChar), temporary)) break;
        }
        return physical;
    }
    private static void ExpectRefusal(Action action, string? expectedCode = null)
    {
        try { action(); }
        catch (ContractError error) when (expectedCode is null || error.Code == expectedCode) { return; }
        throw new InvalidOperationException("Expected an authority contract refusal" + (expectedCode is null ? "." : " with " + expectedCode + "."));
    }
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
