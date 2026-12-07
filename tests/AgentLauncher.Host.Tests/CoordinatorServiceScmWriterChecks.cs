using System.Security.AccessControl;
using System.Text.Json;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Tests;

internal static class CoordinatorServiceScmWriterChecks
{
    private const string Digest = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    internal static IReadOnlyList<OwnershipCheckResult> Run(string scratch)
    {
        var results = new List<OwnershipCheckResult>();
        Check("F06 SCM writer creates fixed stopped service in protected configuration order", evidence =>
        {
            var backend = new FakeBackend();
            var result = CoordinatorServiceScmWriter.Install(Digest, backend);
            using var proof = result.Proof;
            var spec = backend.CreatedSpec ?? throw new InvalidOperationException("The fixed service was not created.");
            Require(result.State == "created-stopped" && result.CreatedServiceMayRemain, "A verified stopped service was not reported as installed.");
            Require(backend.Calls.SequenceEqual(new[] { "create", "enable-restore", "security", "restore-restore", "service-sid", "observe-handle" }),
                "The SCM writer did not enable/restore SeRestorePrivilege and verify through the retained service handle.");
            Require(spec.ServiceName == "ChipDeck.Coordinator.v1" && spec.AccountName == @"NT SERVICE\ChipDeck.Coordinator.v1" &&
                spec.ServiceSidType == 3 && spec.ServiceType == 0x10 && spec.StartType == 2 && spec.ErrorControl == 1 &&
                spec.ImagePath.EndsWith("\\bin\\" + Digest + "\\AgentLauncher.Host.exe\" authority serve", StringComparison.Ordinal),
                "The SCM writer accepted or created a nonfixed service configuration.");
            Require(backend.SecurityDescriptor == CoordinatorServiceInstallation.ServiceSecurityDescriptorSddl,
                "The exact protected SYSTEM/Administrators descriptor was not applied.");
            Require(proof is not null && !proof.IsNative && proof.PayloadDigest == Digest &&
                backend.StartCalls == 0 && backend.DeleteCalls == 0 && backend.Handle?.Disposed == false &&
                backend.PrivilegeLease?.Disposed == true,
                "The writer started/deleted the service, lost its retained handle, or issued a native proof for a fixture.");
            evidence["calls"] = backend.Calls;
            evidence["spec"] = spec;
            evidence["serviceStarted"] = false;
            evidence["serviceDeleted"] = false;
        });

        Check("F06 SCM writer preserves existing and marked-for-delete services without repair", evidence =>
        {
            foreach (var (nativeError, expectedState) in new[] { (1073u, "already-exists"), (1072u, "marked-for-delete") })
            {
                var backend = new FakeBackend { CreateResult = ScmMutationCall.Failure(nativeError) };
                var result = CoordinatorServiceScmWriter.Install(Digest, backend);
                Require(result.State == expectedState && !result.CreatedServiceMayRemain && backend.Calls.SequenceEqual(new[] { "create" }) &&
                    result.Proof is null && backend.StartCalls == 0 && backend.DeleteCalls == 0,
                    $"SCM error {nativeError} triggered a repair, start, or delete.");
            }
            evidence["existingOrDeletingServiceMutated"] = false;
        });

        Check("F06 SCM writer reports partial registration for same-operation recovery without deleting", evidence =>
        {
            foreach (var (fakeStage, resultStage, terminal) in new[]
            {
                ("security", "set-service-security", false),
                ("service-sid", "set-service-sid-type", false),
                ("verify-service", "verify-service", false),
                ("enable-restore", "enable-se-restore-privilege", false),
                ("restore-privilege", "restore-se-restore-privilege", false),
                ("restore-revert", "restore-se-restore-privilege", true),
            })
            {
                var backend = new FakeBackend { FailStage = fakeStage };
                var result = CoordinatorServiceScmWriter.Install(Digest, backend);
                Require(result.State == "recovery-required" && result.CreatedServiceMayRemain && result.FailedStage == resultStage,
                    $"Partial failure at {fakeStage} did not retain explicit recovery-required state at {resultStage}.");
                Require(result.Proof is null, $"A partial registration at {fakeStage} issued a proof.");
                Require(result.TerminalFailClosed == terminal,
                    $"Partial failure at {fakeStage} returned the wrong terminal fail-closed state.");
                Require(backend.DeleteCalls == 0 && backend.StartCalls == 0 && backend.Handle?.Disposed == true,
                    $"Partial failure at {fakeStage} was compensated by deleting or starting the service.");
                if (fakeStage == "enable-restore")
                {
                    Require(result.NativeError == 1300, "ERROR_NOT_ALL_ASSIGNED lost its native error 1300.");
                    Require(backend.Calls.SequenceEqual(new[] { "create", "enable-restore" }),
                        "The writer continued SCM mutation when SeRestorePrivilege could not be enabled.");
                }
                if (fakeStage is "restore-privilege" or "restore-revert")
                    Require(!backend.Calls.Contains("service-sid"),
                        "The writer continued SCM mutation after privilege restoration failed.");
            }
            evidence["failedStages"] = new[]
            {
                "enable-se-restore-privilege", "set-service-security", "restore-se-restore-privilege",
                "set-service-sid-type", "verify-service", "terminal-fail-closed",
            };
            evidence["automaticDelete"] = false;
            evidence["serviceStart"] = false;
        });

        Check("F06 SCM writer rejects non-Windows and nonadministrator callers before mutation", evidence =>
        {
            var nonWindows = new FakeBackend { Windows = false };
            var platform = CoordinatorServiceScmWriter.Install(Digest, nonWindows);
            var nonAdmin = new FakeBackend { Administrator = false };
            var privilege = CoordinatorServiceScmWriter.Install(Digest, nonAdmin);
            Require(platform.State == "platform-not-supported" && nonWindows.Calls.Count == 0 &&
                privilege.State == "access-denied" && nonAdmin.Calls.Count == 0,
                "The writer attempted mutation outside Windows or a confirmed administrator token.");
            evidence["nonWindowsState"] = platform.State;
            evidence["nonAdminState"] = privilege.State;
        });

        Check("F06 SCM writer rejects existing thread impersonation before every SCM mutation", evidence =>
        {
            var backend = new FakeBackend { ExistingThreadImpersonation = true };
            var result = CoordinatorServiceScmWriter.Install(Digest, backend);
            Require(result.State == "access-denied" && result.Error == "ExistingThreadImpersonation" &&
                result.NativeError == 170 && result.FailedStage == "verify-thread-impersonation" &&
                !result.CreatedServiceMayRemain && backend.Calls.Count == 0,
                "A pre-existing impersonation token reached CreateService or lost its refusal identity.");
            evidence["result"] = result;
            evidence["backendCalls"] = backend.Calls;
        });

        Check("F06 SCM writer maps create access denial before creating any service", evidence =>
        {
            var backend = new FakeBackend { CreateResult = ScmMutationCall.Failure(5) };
            var result = CoordinatorServiceScmWriter.Install(Digest, backend);
            Require(result.State == "access-denied" && !result.CreatedServiceMayRemain &&
                result.NativeError == 5 && result.FailedStage == "CreateService" && backend.Calls.SequenceEqual(new[] { "create" }),
                "SCM create access denial lost its native result or continued mutating.");
            evidence["result"] = result;
            evidence["calls"] = backend.Calls;
        });

        Check("F06 SCM writer rejects invalid digest before touching SCM", evidence =>
        {
            var backend = new FakeBackend();
            var result = CoordinatorServiceScmWriter.Install("../" + Digest[..61], backend);
            Require(result.State == "invalid-plan" && backend.Calls.Count == 0,
                "An invalid payload digest reached the SCM backend.");
            evidence["invalidDigestState"] = result.State;
            evidence["backendCalls"] = backend.Calls;
        });

        Check("F06 SCM writer readback rejects changed display name load group or dependencies", evidence =>
        {
            foreach (var drift in new[] { "display-name", "load-order-group", "dependencies" })
            {
                var backend = new FakeBackend { ReadbackDrift = drift };
                var result = CoordinatorServiceScmWriter.Install(Digest, backend);
                Require(result.State == "recovery-required" && result.FailedStage == "verify-service" &&
                    backend.Calls.Contains("observe-handle"), $"Readback drift {drift} was accepted.");
            }
            evidence["rejectedReadbackDrift"] = new[] { "display-name", "load-order-group", "dependencies" };
        });

        Check("F06 SCM registration proof retains exact handle verifies drift and disposes without serialization", evidence =>
        {
            var proofType = typeof(CoordinatorServiceRegistrationProof);
            Require(proofType.IsSealed && proofType.GetConstructors(System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic).All(constructor => constructor.IsPrivate),
                "Registration proof can be inherited or constructed from supplied observation data.");
            var backend = new FakeBackend();
            var result = CoordinatorServiceScmWriter.Install(Digest, backend);
            var proof = result.Proof ?? throw new InvalidOperationException("A successful registration did not return its proof.");
            try
            {
                Require(!proof.IsNative && proof.PayloadDigest == Digest && proof.ConfigurationDigest.Length == 64 &&
                    backend.Handle is { Disposed: false }, "The fixture proof lost its native boundary, payload digest or handle.");
                var digest = proof.ConfigurationDigest;
                proof.VerifyStillValid();
                Require(proof.ConfigurationDigest == digest && backend.Calls.Count(call => call == "observe-handle") == 2,
                    "Verification did not re-query the original service handle.");
                using var serialized = JsonDocument.Parse(JsonSerializer.Serialize(result));
                Require(!serialized.RootElement.EnumerateObject().Any(property => property.Name.Equals("proof", StringComparison.OrdinalIgnoreCase)),
                    "A retained handle proof leaked into serialized operation data.");
                foreach (var drift in new[] { "display-name", "load-order-group", "dependencies", "tag-id", "wait-hint", "security-digest" })
                {
                    backend.ReadbackDrift = drift;
                    ExpectRefusal(proof.VerifyStillValid);
                    Require(backend.Handle is { Disposed: false }, "A failed observation silently released original registration custody.");
                }
            }
            finally { proof.Dispose(); }
            proof.Dispose();
            Require(backend.Handle is { Disposed: true, DisposeCalls: 1 }, "Proof disposal did not release the exact handle once.");
            ExpectRefusal(proof.VerifyStillValid);
            evidence["fixtureProofIsNative"] = proof.IsNative;
            evidence["handleDisposeCalls"] = backend.Handle!.DisposeCalls;
            evidence["refusedReadbackDriftDimensions"] = 6;
        });

        Check("F06 service start lease requires sealed native custody and original handoff", evidence =>
        {
            var lease = typeof(HostAuthority).Assembly.GetType("AgentLauncher.Host.Authority.CoordinatorServiceStartLease");
            Require(lease is { IsSealed: true }, "A sealed post-handoff service start lease is missing.");
            Require(lease!.GetConstructors(System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic).All(constructor => constructor.IsPrivate),
                "A service start lease can be constructed from unverified observations.");
            Require(typeof(HostAuthority).GetMethod("PrepareFixedCoordinatorServiceStart",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic) is not null,
                "The original authority has no durable handoff-to-start transition.");
            evidence["nativeServiceStarted"] = false;
        });

        Check("F06 service start uses original created handle after verified handoff without declaring readiness", evidence =>
        {
            var backend = new FakeBackend();
            var proof = CoordinatorServiceScmWriter.Install(Digest, backend).Proof!;
            var payload = new FakePayload();
            using var startup = CoordinatorServiceStartLease.CreateForTest(proof, payload,
                () => backend.Calls.Add("handoff-verified"), () => backend.Calls.Add("payload-verified"));
            backend.Calls.Clear();
            var result = startup.Start();
            Require(backend.Calls.SequenceEqual(new[] { "handoff-verified", "payload-verified", "observe-handle", "start-created-handle" }),
                "Startup did not revalidate handoff, payload and stopped service before using its original handle.");
            Require(!startup.IsNative && result.State == "start-requested" && result.StartAttempted &&
                !result.AuthorityReady && !result.ExecutionAvailable && backend.StartCalls == 1 && backend.DeleteCalls == 0,
                "Startup issued a native fixture proof, admitted execution or treated an SCM request as readiness.");
            ExpectRefusal(() => startup.Start());
            ExpectRefusal(proof.VerifyStillValid);
            Require(backend.Handle is { Disposed: false } && payload.DisposeCalls == 0, "Startup dropped custody before disposal.");
            evidence["result"] = result;
            evidence["calls"] = backend.Calls;
        });

        Check("F06 service start refuses unpublished handoff or changed payload before SCM and consumes custody", evidence =>
        {
            foreach (var failingBoundary in new[] { "handoff", "payload" })
            {
                var backend = new FakeBackend();
                var proof = CoordinatorServiceScmWriter.Install(Digest, backend).Proof!;
                var payload = new FakePayload();
                using var startup = CoordinatorServiceStartLease.CreateForTest(proof, payload,
                    () => Verify("handoff"), () => Verify("payload"));
                backend.Calls.Clear();
                ExpectRefusal(() => startup.Start());
                ExpectRefusal(() => startup.Start());
                Require(backend.StartCalls == 0 && !backend.Calls.Contains("observe-handle"),
                    "An unpublished handoff or changed payload reached SCM, or the consumed lease was replayed.");
                void Verify(string boundary)
                {
                    if (boundary == failingBoundary) throw new ContractError("OwnerRecoveryRequired");
                }
            }
            evidence["refusedBoundaries"] = new[] { "handoff", "payload" };
        });

        Check("F06 service start rejects changed stopped configuration before its only native attempt", evidence =>
        {
            foreach (var drift in new[] { "display-name", "dependencies", "security-digest" })
            {
                var backend = new FakeBackend();
                var proof = CoordinatorServiceScmWriter.Install(Digest, backend).Proof!;
                using var startup = CoordinatorServiceStartLease.CreateForTest(proof, new FakePayload(), () => { }, () => { });
                backend.ReadbackDrift = drift;
                ExpectRefusal(() => startup.Start());
                ExpectRefusal(() => startup.Start());
                Require(backend.StartCalls == 0 && backend.Handle is { Disposed: false },
                    "Changed stopped configuration was started or released its original custody.");
            }
            evidence["refusedDimensions"] = 3;
        });

        Check("F06 service start preserves native errors and never retries or adopts an already running service", evidence =>
        {
            foreach (var error in new[] { 5u, 1053u, 1056u, 1072u })
            {
                var backend = new FakeBackend { StartResult = ScmMutationCall.Failure(error) };
                var proof = CoordinatorServiceScmWriter.Install(Digest, backend).Proof!;
                using var startup = CoordinatorServiceStartLease.CreateForTest(proof, new FakePayload(), () => { }, () => { });
                var result = startup.Start();
                Require(result.State == "recovery-required" && result.NativeError == error && result.StartAttempted &&
                    !result.AuthorityReady && !result.ExecutionAvailable, "An SCM error was lost or reported as readiness.");
                ExpectRefusal(() => startup.Start());
                Require(backend.StartCalls == 1 && backend.DeleteCalls == 0, "A failed SCM start was retried or compensated.");
            }
            evidence["nativeErrors"] = new[] { 5, 1053, 1056, 1072 };
        });

        Check("F06 service start treats backend exceptions as unknown and keeps the original operation closed", evidence =>
        {
            var backend = new FakeBackend { ThrowOnStart = true };
            var proof = CoordinatorServiceScmWriter.Install(Digest, backend).Proof!;
            using var startup = CoordinatorServiceStartLease.CreateForTest(proof, new FakePayload(), () => { }, () => { });
            var result = startup.Start();
            Require(result.State == "recovery-required" && result.Error == "ServiceStartOutcomeUnknown" &&
                result.NativeError is null && result.StartAttempted && !result.AuthorityReady,
                "An uncertain startup outcome was reported as zero execution or readiness.");
            ExpectRefusal(() => startup.Start());
            Require(backend.StartCalls == 1 && !JsonSerializer.Serialize(result).Contains("fixture-private-path", StringComparison.Ordinal),
                "Unknown startup was repeated or exposed backend exception details.");
            evidence["result"] = result;
        });

        Check("F06 concurrent service start callers issue exactly one SCM request", evidence =>
        {
            var backend = new FakeBackend();
            var proof = CoordinatorServiceScmWriter.Install(Digest, backend).Proof!;
            using var startup = CoordinatorServiceStartLease.CreateForTest(proof, new FakePayload(), () => { }, () => { });
            var callers = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            {
                try { return startup.Start().StartAttempted; }
                catch (ContractError error) when (error.Code == "OwnerRecoveryRequired") { return false; }
            })).ToArray();
            Task.WaitAll(callers);
            Require(callers.Count(caller => caller.Result) == 1 && backend.StartCalls == 1,
                "Concurrent callers repeated a service start request.");
            evidence["callers"] = callers.Length;
            evidence["startCalls"] = backend.StartCalls;
        });

        Check("F06 abandoned service startup closes retained payload and SCM handle without start or delete", evidence =>
        {
            var backend = new FakeBackend();
            var proof = CoordinatorServiceScmWriter.Install(Digest, backend).Proof!;
            var payload = new FakePayload();
            var startup = CoordinatorServiceStartLease.CreateForTest(proof, payload, () => { }, () => { });
            startup.Dispose();
            startup.Dispose();
            ExpectRefusal(() => startup.Start());
            Require(backend.StartCalls == 0 && backend.DeleteCalls == 0 &&
                backend.Handle is { Disposed: true, DisposeCalls: 1 } && payload.DisposeCalls == 1,
                "Abandoned startup started/deleted a service or failed to release both retained proofs exactly once.");
            evidence["handleDisposeCalls"] = backend.Handle!.DisposeCalls;
            evidence["payloadDisposeCalls"] = payload.DisposeCalls;
        });

        Check("F06 created service start rejects direct calls outside active startup custody", evidence =>
        {
            var backend = new FakeBackend();
            var proof = CoordinatorServiceScmWriter.Install(Digest, backend).Proof!;
            using var startup = CoordinatorServiceStartLease.CreateForTest(proof, new FakePayload(), () => { }, () => { });
            ExpectRefusal(() => proof.StartCreatedServiceOnce(startup));
            Require(backend.StartCalls == 0, "A direct registration-proof call bypassed handoff verification.");
            Require(startup.Start().StartAttempted && backend.StartCalls == 1, "A rejected direct call consumed valid startup custody.");
            ExpectRefusal(() => proof.StartCreatedServiceOnce(startup));
            Require(backend.StartCalls == 1, "A direct call repeated a completed startup.");
            evidence["startCalls"] = backend.StartCalls;
        });

        Check("F06 service start refuses lost administrator context or new thread impersonation before SCM", evidence =>
        {
            foreach (var changed in new[] { "administrator", "thread-token" })
            {
                var backend = new FakeBackend();
                var proof = CoordinatorServiceScmWriter.Install(Digest, backend).Proof!;
                using var startup = CoordinatorServiceStartLease.CreateForTest(proof, new FakePayload(), () => { }, () => { });
                if (changed == "administrator") backend.Administrator = false;
                else backend.ExistingThreadImpersonation = true;
                ExpectRefusal(() => startup.Start());
                ExpectRefusal(() => startup.Start());
                Require(backend.StartCalls == 0 && backend.Handle is { Disposed: false },
                    "Startup used a changed authorization context or released original custody.");
            }
            evidence["refusedContexts"] = new[] { "administrator", "thread-token" };
        });

        return results;

        void Check(string name, Action<Dictionary<string, object?>> action)
        {
            var evidence = new Dictionary<string, object?> { ["syntheticSoftwareEvidence"] = true };
            try { action(evidence); results.Add(new(name, true, null, evidence)); }
            catch (Exception error) when (error is not OutOfMemoryException) { results.Add(new(name, false, error.ToString(), evidence)); }
        }
    }

    private sealed class FakeBackend : ICoordinatorServiceScmBackend, ICoordinatorServiceScmStartBackend
    {
        internal List<string> Calls { get; } = [];
        internal bool Windows { get; init; } = true;
        internal bool Administrator { get; set; } = true;
        internal bool ExistingThreadImpersonation { get; set; }
        internal string? FailStage { get; init; }
        internal string? ReadbackDrift { get; set; }
        internal ScmMutationCall CreateResult { get; init; } = ScmMutationCall.Success;
        internal ScmMutationCall StartResult { get; init; } = ScmMutationCall.Success;
        internal bool ThrowOnStart { get; init; }
        internal InstallationSpec? CreatedSpec { get; private set; }
        internal string? SecurityDescriptor { get; private set; }
        internal int StartCalls { get; private set; }
        internal int DeleteCalls { get; private set; }
        internal FakeScmHandle? Handle { get; private set; }
        internal FakePrivilegeLease? PrivilegeLease { get; private set; }
        bool ICoordinatorServiceScmBackend.IsWindows => Windows;
        bool ICoordinatorServiceScmBackend.HasAdministratorToken => Administrator;

        public ScmMutationCall RejectExistingThreadImpersonation() => ExistingThreadImpersonation
            ? ScmMutationCall.Failure(170)
            : ScmMutationCall.Success;

        public ScmServiceCreation CreateService(InstallationSpec spec)
        {
            Calls.Add("create");
            if (!CreateResult.Succeeded) return new(CreateResult, null);
            CreatedSpec = spec;
            Handle = new FakeScmHandle();
            return new(ScmMutationCall.Success, Handle);
        }

        public ScmMutationCall StartCreatedService(ICoordinatorServiceScmHandle handle)
        {
            Calls.Add("start-created-handle");
            Require(ReferenceEquals(handle, Handle) && Handle is { Disposed: false },
                "Startup reopened a service by name or lost the exact created handle.");
            StartCalls++;
            if (ThrowOnStart) throw new IOException("fixture-private-path");
            return StartResult;
        }

        public ScmPrivilegeActivation EnableRestorePrivilege()
        {
            Calls.Add("enable-restore");
            if (FailStage == "enable-restore") return new(ScmMutationCall.Failure(1300), null);
            PrivilegeLease = new FakePrivilegeLease();
            return new(ScmMutationCall.Success, PrivilegeLease);
        }

        public ScmMutationCall SetServiceSecurity(ICoordinatorServiceScmHandle handle, string sddl, uint securityInformation)
        {
            Calls.Add("security");
            Require(ReferenceEquals(handle, Handle) && Handle is { Disposed: false }, "The same live service handle was not retained during configuration.");
            Require(PrivilegeLease is { Disposed: false }, "SeRestorePrivilege was not enabled for owner/group security assignment.");
            Require(securityInformation == CoordinatorServiceScmWriter.ProtectedOwnerGroupDaclInformation &&
                (securityInformation & 0x80000000) != 0, "Protected DACL security information was not requested.");
            SecurityDescriptor = sddl;
            return FailStage == "security" ? ScmMutationCall.Failure(5) : ScmMutationCall.Success;
        }

        public ScmMutationCall RestorePrivilege(ICoordinatorServicePrivilegeLease lease)
        {
            Calls.Add("restore-restore");
            Require(ReferenceEquals(lease, PrivilegeLease) && PrivilegeLease is { Disposed: false },
                "The original SeRestorePrivilege state was not restored through its retained lease.");
            return FailStage switch
            {
                "restore-privilege" => ScmMutationCall.Failure(5),
                "restore-revert" => ScmMutationCall.Failure(5, terminalFailClosed: true),
                _ => ScmMutationCall.Success,
            };
        }

        public ScmMutationCall SetServiceSidType(ICoordinatorServiceScmHandle handle, uint serviceSidType)
        {
            Calls.Add("service-sid");
            Require(ReferenceEquals(handle, Handle) && Handle is { Disposed: false } && serviceSidType == 3,
                "The SID configuration did not use the same retained handle and fixed restricted value.");
            return FailStage == "service-sid" ? ScmMutationCall.Failure(5) : ScmMutationCall.Success;
        }

        public ServiceObservation ObserveService(ICoordinatorServiceScmHandle handle, InstallationSpec spec)
        {
            Calls.Add("observe-handle");
            Require(ReferenceEquals(handle, Handle) && Handle is { Disposed: false }, "The new service handle closed or was replaced before readback.");
            if (FailStage == "verify-service") return new("unavailable", "Win32:5");
            var descriptor = new RawSecurityDescriptor(CoordinatorServiceInstallation.ServiceSecurityDescriptorSddl);
            return new("stopped")
            {
                ServiceName = CoordinatorServiceInspection.ServiceName,
                AccountName = CreatedSpec!.AccountName,
                ServiceSidType = CreatedSpec.ServiceSidType,
                ImagePath = CreatedSpec.ImagePath,
                StartType = CreatedSpec.StartType,
                ServiceType = CreatedSpec.ServiceType,
                ErrorControl = CreatedSpec.ErrorControl,
                TagId = ReadbackDrift == "tag-id" ? 1u : 0u,
                DisplayName = ReadbackDrift == "display-name" ? "unexpected" : CreatedSpec.ServiceName,
                LoadOrderGroup = ReadbackDrift == "load-order-group" ? "unexpected" : null,
                Dependencies = ReadbackDrift == "dependencies" ? new[] { "Unexpected" } : [],
                CurrentState = 1,
                WaitHint = ReadbackDrift == "wait-hint" ? 1u : 0u,
                OwnerSid = descriptor.Owner!.Value,
                GroupSid = descriptor.Group!.Value,
                SecurityDescriptorSddl = CoordinatorServiceInstallation.ServiceSecurityDescriptorSddl,
                SecurityDescriptorDigest = ReadbackDrift == "security-digest" ? new string('b', 64) : new string('a', 64),
            };
        }
    }

    private sealed class FakePayload : IDisposable
    {
        internal int DisposeCalls { get; private set; }
        public void Dispose() => DisposeCalls++;
    }

    private sealed class FakeScmHandle : ICoordinatorServiceScmHandle
    {
        public bool Disposed { get; private set; }
        public int DisposeCalls { get; private set; }
        public void Dispose() { Disposed = true; DisposeCalls++; }
    }

    private sealed class FakePrivilegeLease : ICoordinatorServicePrivilegeLease
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void ExpectRefusal(Action action)
    {
        try { action(); }
        catch (ContractError error) when (error.Code == "OwnerRecoveryRequired") { return; }
        throw new InvalidOperationException("A changed or disposed service registration proof remained valid.");
    }
}
