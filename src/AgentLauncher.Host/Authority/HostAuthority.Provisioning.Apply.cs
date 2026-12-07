using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Authority;

// Internal orchestration outcome, never a durable receipt or a public CLI schema.
// OriginalPhase is populated only by a validated read, not inferred after a fault.
internal sealed record ProvisioningApplyResult(string OperationId, string PlanDigest, string State,
    string? OriginalPhase = null, string? FailedStage = null, string? Error = null, uint? NativeError = null,
    bool OutcomeUnknown = false, bool QueryOnly = false, bool CleanupFailed = false,
    bool AuthorityReady = false, bool ExecutionAvailable = false);

internal interface IProvisioningApplyBackend
{
    MachineProvisioningIntent? ReadOriginal(AuthorityPlanResult plan, string operationId);
    IProvisioningApplySession Create(AuthorityPlanResult plan, string operationId);
}

internal interface IProvisioningApplySession : IDisposable
{
    void BeginPayloadStaging();
    void StagePayload();
    void CommitPayloadStaging();
    void BeginScmCreation();
    CoordinatorServiceInstallResult RegisterService();
    void CommitScmRegistration();
    void PrepareHandoff();
    CoordinatorServiceStartResult StartService();
}

internal sealed partial class HostAuthority
{
    // The existing authority apply entry uses this single pipeline. No arbitrary
    // path/backend, elevation request, repair or service-start replay is accepted.
    internal static ProvisioningApplyResult ApplyFixedProvisioning(AuthorityPlanResult frozenPlan, string operationId,
        string acceptedPlanDigest, ContractRegistry registry, string productVersion)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentException.ThrowIfNullOrWhiteSpace(productVersion);
        return RunProvisioningApply(frozenPlan, operationId, acceptedPlanDigest, new FixedApplyBackend(registry, productVersion));
    }

    // A synthetic session exercises ordering/fault custody only; it cannot issue
    // the native proofs required by any of the fixed-store publication methods.
    internal static ProvisioningApplyResult ApplyProvisioningForTest(AuthorityPlanResult frozenPlan, string operationId,
        string acceptedPlanDigest, IProvisioningApplyBackend fixture) =>
        RunProvisioningApply(frozenPlan, operationId, acceptedPlanDigest, fixture);

    private static ProvisioningApplyResult RunProvisioningApply(AuthorityPlanResult frozenPlan, string operationId,
        string acceptedPlanDigest, IProvisioningApplyBackend backend)
    {
        var stage = "validate-request";
        var mutationAttempted = false;
        IProvisioningApplySession? session = null;
        ProvisioningApplyResult? outcome = null;
        try
        {
            ValidateFrozenProvisioningPlan(frozenPlan);
            if (!GuidText(operationId) || acceptedPlanDigest != frozenPlan.PlanDigest) throw Recovery();
            ArgumentNullException.ThrowIfNull(backend);
            // Freeze the complete accepted request before observation or effects.
            var plan = AuthorityJson.Read<AuthorityPlanResult>(AuthorityJson.Bytes(frozenPlan));
            stage = "read-original";
            var original = backend.ReadOriginal(plan, operationId);
            if (original is not null)
            {
                if (original.SchemaVersion != 2 || original.OperationId != operationId || original.PlanDigest != plan.PlanDigest ||
                    !SameCanonical(original.FrozenPlan, plan.Plan) || original.Phase is not ("intent-recorded" or
                        "payload-staging-intent" or "payload-staged" or "scm-create-intent" or "service-configured" or
                        "handoff-pending" or "service-owned" or "provisioned")) throw Recovery();
                // Repeated apply never repairs, stages, adopts or restarts anything.
                // Even a final receipt alone does not prove current service health.
                outcome = new(operationId, plan.PlanDigest, "original-operation-observed", original.Phase, QueryOnly: true);
            }
            else
            {
                stage = "create-original";
                mutationAttempted = true; // Creation can leave a directory before it returns a record/writer.
                session = backend.Create(plan, operationId);
                stage = "begin-payload";
                session.BeginPayloadStaging();
                stage = "stage-payload";
                session.StagePayload();
                stage = "commit-payload";
                session.CommitPayloadStaging();
                stage = "begin-scm";
                session.BeginScmCreation();
                stage = "register-service";
                var installed = session.RegisterService();
                if (installed.State != "created-stopped" || installed.Error is not null || installed.FailedStage is not null ||
                    installed.NativeError is not (null or 0) || installed.TerminalFailClosed || !installed.CreatedServiceMayRemain)
                    outcome = Failed("OwnerRecoveryRequired", installed.NativeError);
                else
                {
                    stage = "commit-scm";
                    session.CommitScmRegistration();
                    stage = "prepare-handoff";
                    session.PrepareHandoff();
                    stage = "start-service";
                    var start = session.StartService();
                    outcome = start is { State: "start-requested", Error: null, NativeError: null or 0, StartAttempted: true,
                        AuthorityReady: false, ExecutionAvailable: false }
                        ? new(operationId, plan.PlanDigest, "start-requested")
                        : Failed(start.Error == "ServiceStartOutcomeUnknown" ? "HostCommandOutcomeUnknown" : "OwnerRecoveryRequired", start.NativeError);
                }
            }
        }
        catch (Exception error) when (!IsFatalApplyError(error))
        {
            var code = error is ContractError { Code: "OwnerRecoveryRequired" or "HostAuthorityUnavailable" or "AccessDenied" } known
                ? known.Code : "HostCommandOutcomeUnknown";
            outcome = Failed(code);
        }
        finally
        {
            try { session?.Dispose(); }
            catch (Exception error) when (!IsFatalApplyError(error))
            {
                // Never replace an in-flight fatal error with an ordinary close
                // error. A returned outcome must expose cleanup failure, without
                // erasing the primary failed step or attempting cleanup twice.
                if (outcome is not null)
                    outcome = outcome.State == "recovery-required" ? outcome with { CleanupFailed = true } :
                        Failed("HostCommandOutcomeUnknown") with { FailedStage = "cleanup", CleanupFailed = true };
            }
        }
        return outcome!; // Every normal path assigns an outcome; fatal faults propagate.

        ProvisioningApplyResult Failed(string error, uint? nativeError = null) => new(
            GuidText(operationId) ? operationId : string.Empty,
            frozenPlan is not null && IsSha256(frozenPlan.PlanDigest) ? frozenPlan.PlanDigest : string.Empty,
            "recovery-required", FailedStage: stage, Error: error, NativeError: nativeError, OutcomeUnknown: mutationAttempted);
    }

    private static bool IsFatalApplyError(Exception error) => error is OutOfMemoryException or StackOverflowException or AccessViolationException;

    private sealed class FixedApplyBackend(ContractRegistry registry, string productVersion) : IProvisioningApplyBackend
    {
        public MachineProvisioningIntent? ReadOriginal(AuthorityPlanResult plan, string operationId)
        {
            // Reject isolated fixture paths even in an elevated process.
            if (!StringComparer.OrdinalIgnoreCase.Equals(plan.Plan.CoordinationStore.Path, FixedCoordinationStore.ResolvePath()))
                throw Recovery();
            using var administrator = ProvisioningAdministratorProof.Capture();
            VerifyProvisioningMachine(plan.Plan);
            if (plan.Plan.Policy.ClientSids[0] != NativeIdentity.Current().UserSid) throw Recovery();
            administrator.VerifyStillValid();
            var store = FixedCoordinationStore.ObserveForPlan();
            if (store.State == "present" && store.ErrorCode is null)
                return InspectFixedProvisioning(registry, productVersion, operationId);
            // A stale/unavailable observation cannot fall through to creation.
            if (store.State != "absent" || store.ErrorCode is not null || !SameCanonical(store, plan.Plan.CoordinationStore) ||
                !SameCanonical(CoordinatorServiceInspection.Observe(), plan.Plan.Service)) throw Recovery();
            administrator.VerifyStillValid();
            return null;
        }

        public IProvisioningApplySession Create(AuthorityPlanResult plan, string operationId)
        {
            var administrator = ProvisioningAdministratorProof.Capture();
            HostAuthority? authority = null;
            try
            {
                authority = CreateFixedProvisioning(plan, operationId, registry, productVersion);
                administrator.VerifyStillValid();
                return new FixedApplySession(authority, administrator, operationId, plan.PlanDigest);
            }
            catch (Exception error)
            {
                try
                {
                    try { authority?.Dispose(); }
                    finally { administrator.Dispose(); }
                }
                catch (Exception cleanup) when (IsFatalApplyError(error) && !IsFatalApplyError(cleanup)) { }
                throw;
            }
        }
    }

    private sealed class FixedApplySession(HostAuthority authority, ProvisioningAdministratorProof administrator,
        string operationId, string planDigest) : IProvisioningApplySession
    {
        private MachineProvisioningIntent? stagingIntent;
        private ProvisioningPayloadStageProof? pendingPayload;
        private CoordinatorServiceRegistrationProof? pendingRegistration;
        private CoordinatorServiceStartLease? startup;
        private bool disposed;

        public void BeginPayloadStaging()
        {
            Verify();
            stagingIntent = authority.BeginPayloadStaging(operationId, planDigest);
        }

        public void StagePayload()
        {
            Verify();
            if (pendingPayload is not null) throw Recovery();
            pendingPayload = ProvisioningPayloadStager.Stage(stagingIntent ?? throw Recovery());
        }

        public void CommitPayloadStaging()
        {
            Verify();
            authority.CompletePayloadStaging(operationId, planDigest, pendingPayload ?? throw Recovery());
            pendingPayload = null; // Successful publication/revalidation transferred custody to the authority.
        }

        public void BeginScmCreation() { Verify(); authority.BeginScmCreation(operationId, planDigest); }

        public CoordinatorServiceInstallResult RegisterService()
        {
            Verify();
            if (pendingRegistration is not null) throw Recovery();
            var installed = CoordinatorServiceScmWriter.Install((stagingIntent ?? throw Recovery()).FrozenPlan.TargetPayload.PayloadDigest!);
            pendingRegistration = installed.Proof; // Retain even an inconsistent result until cleanup.
            return installed;
        }

        public void CommitScmRegistration()
        {
            Verify();
            authority.CompleteScmRegistration(operationId, planDigest, pendingRegistration ?? throw Recovery());
            pendingRegistration = null;
        }

        public void PrepareHandoff()
        {
            Verify();
            startup = authority.PrepareFixedCoordinatorServiceStart(operationId, planDigest);
        }

        public CoordinatorServiceStartResult StartService() { Verify(); return (startup ?? throw Recovery()).Start(); }

        private void Verify()
        {
            if (disposed) throw Recovery();
            administrator.VerifyStillValid();
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            // Close every retained handle, including proofs whose publication
            // failed. Never delete/reopen a service, payload, original record or lock.
            try { startup?.Dispose(); }
            finally
            {
                try { pendingRegistration?.Dispose(); }
                finally
                {
                    try { pendingPayload?.Dispose(); }
                    finally
                    {
                        try { authority.Dispose(); }
                        finally { administrator.Dispose(); }
                    }
                }
            }
        }
    }
}
