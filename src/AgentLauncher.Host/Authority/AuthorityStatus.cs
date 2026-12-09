using System.Collections.Immutable;
using System.Text.Json.Serialization;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Host.Transport;

namespace AgentLauncher.Host.Authority;

internal sealed record AuthorityStatusProvisioning(string ProvisioningId, string PlanDigest, string RequestDigest,
    long Revision, string Phase, string AuthorityId, string AuthorityEpoch);
internal sealed record AuthorityStatusReceipt(int SchemaVersion, string ProvisioningId, string OperationId,
    string PlanDigest, string PayloadDigest, string ServiceConfigurationDigest, string PublishedAt, string HealthState);
internal sealed record AuthorityStatusUpgrade(string OperationId, string PlanDigest, long Revision, string Phase,
    string OriginalPayloadDigest, string TargetPayloadDigest, string ScmState);

internal sealed record AuthorityStatusResult(int SchemaVersion, string OperationId, string State,
    AuthorityStatusProvisioning? Provisioning, AuthorityStatusReceipt? ProvisionedReceipt, string ServiceState,
    string CurrentHealth, ImmutableArray<PlanBlocker> Blockers, string? Error, bool AuthorityReady, bool ExecutionAvailable,
    AuthorityStatusUpgrade? Upgrade = null)
{
    [JsonIgnore]
    internal int ExitCode => State is "RecoveryRequired" or "unavailable" ? 4 : 0;
}

internal static class AuthorityStatus
{
    internal static AuthorityStatusResult Observe(string operationId, ContractRegistry registry, string productVersion,
        Action<HostAuthorityDescriptor, ProcessEvidence, string>? verified = null)
    {
        ValidateOperationId(operationId);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentException.ThrowIfNullOrWhiteSpace(productVersion);
        if (!OperatingSystem.IsWindows())
            return Create(operationId, new("unavailable", null, [], null, null, "HostAuthorityUnavailable", null, null),
                new("unavailable", "PlatformNotSupported"));

        var store = FixedCoordinationStore.ObserveForPlan();
        var service = CoordinatorServiceInspection.Observe();
        if (store.State == "absent")
            return CreateStableAbsence(operationId, store, service,
                FixedCoordinationStore.ObserveForPlan(), CoordinatorServiceInspection.Observe());
        MachineProvisioningIntent? original = null;
        HostAuthority.ProvisioningStatusTarget? target = null;
        if (store.State == "present" && store.ErrorCode is null)
        {
            try
            {
                var decommission = HostAuthority.ReadFixedDecommission(operationId, registry, productVersion);
                if (decommission is not null) return AuthorityDecommissionApply.Status(operationId, decommission);
            }
            catch (ContractError error) when (error.Code != "OperationConflict")
            {
                return Create(operationId, store, service, observationError: error.Code);
            }
            catch (ContractError) { }
            try { original = HostAuthority.InspectFixedProvisioning(registry, productVersion, operationId); }
            catch (ContractError error) when (error.Code == "OwnerWriterActive")
            {
                return ObserveLiveProvisioning(operationId, registry, productVersion, store, service, verified) ??
                    Create(operationId, store, service, observationError: error.Code);
            }
            catch (ContractError error) { return Create(operationId, store, service, observationError: error.Code); }
            try { target = HostAuthority.ReadFixedProvisioningTarget(registry, productVersion, operationId); }
            catch (ContractError error) { return Create(operationId, store, service, observationError: error.Code); }
            if (!AuthorityJson.Bytes(original).AsSpan().SequenceEqual(AuthorityJson.Bytes(target.Intent)))
                return Create(operationId, store, service, observationError: "OwnerRecoveryRequired");
            original = target.Intent;
        }
        var result = Create(operationId, store, service, original, upgrade: target?.Upgrade);
        if (target is not { Intent.ProvisionedReceipt: not null } || result.CurrentHealth != "identity-unverified") return result;

        // A receipt records a past publication. Only independent OS-derived proof
        // plus the live writer's own verified query, bound to that exact receipt
        // and a stable original reread, can describe the service as currently
        // verified. The live writer holds LockFile exclusively, so status never
        // retains or weakens the lock to get this answer.
        return ObserveVerifiedProvisioning(result, target, store, service,
            () => HostAuthority.ReadFixedProvisioningTarget(registry, productVersion, operationId).Intent, verified);
    }

    // The fixed service holds LockFile with share mode 0 for its lifetime. A
    // direct inspection therefore fails with a sharing violation while the
    // writer is alive, and elevation cannot bypass that sharing conflict. Read
    // the stable record without the lock, require it to describe the currently
    // observed service process, then authenticate that live process. Failure
    // returns null so the caller preserves the original inspection error.
    private static AuthorityStatusResult? ObserveLiveProvisioning(string operationId, ContractRegistry registry,
        string productVersion, FixedCoordinationStore.PlanObservation store, ServiceObservation service,
        Action<HostAuthorityDescriptor, ProcessEvidence, string>? verified)
    {
        if (service.State != "running" || service.CurrentState != 4 || service.ProcessId is not > 0) return null;
        HostAuthority.ProvisioningStatusTarget target;
        try { target = HostAuthority.ReadFixedProvisioningTarget(registry, productVersion, operationId); }
        catch (Exception error) when (error is not OutOfMemoryException) { return null; }
        if (target.Intent.Phase != "provisioned" || target.Intent.ProvisionedReceipt is null ||
            target.Process.UserSid != AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName)) return null;
        var result = Create(operationId, store, service, target.Intent, upgrade: target.Upgrade);
        return ObserveVerifiedProvisioning(result, target, store, service,
            () => HostAuthority.ReadFixedProvisioningTarget(registry, productVersion, operationId).Intent, verified);
    }

    private static AuthorityStatusResult ObserveVerifiedProvisioning(AuthorityStatusResult result,
        HostAuthority.ProvisioningStatusTarget target, FixedCoordinationStore.PlanObservation store, ServiceObservation service,
        Func<MachineProvisioningIntent> stableReread, Action<HostAuthorityDescriptor, ProcessEvidence, string>? verified)
    {
        var original = target.Intent;
        result = result with { Upgrade = MapUpgrade(target.Upgrade) };
        if (original.ProvisionedReceipt is null || result.CurrentHealth != "identity-unverified") return result;
        try
        {
            using var proof = CoordinatorServiceProcessProof.Observe();
            proof.VerifyStillValid();
            var upgrade = target.Upgrade;
            var effectivePayload = upgrade?.Phase switch
            {
                "handoff-pending" or "new-started" or "committed" => upgrade.TargetPayloadDigest,
                "rollback-started" or "rolled-back" => upgrade.OriginalPayloadDigest,
                _ => target.Intent.ProvisionedReceipt?.PayloadDigest,
            };
            var effectiveImage = upgrade?.Phase switch
            {
                "handoff-pending" or "new-started" or "committed" => upgrade.TargetImagePath,
                "rollback-started" or "rolled-back" => upgrade.OriginalImagePath,
                _ => original.FrozenPlan.Policy.ImagePath,
            };
            if (original.ProvisionedReceipt is not { } receipt ||
                proof.ServiceSid != AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName) ||
                proof.ProcessEvidence.Identity.Pid != service.ProcessId ||
                proof.ProcessEvidence.UserSid != receipt.ServiceProcess.UserSid ||
                effectivePayload == receipt.PayloadDigest &&
                    proof.ProcessEvidence.Identity.ExecutableDigest != receipt.ServiceProcess.Identity.ExecutableDigest ||
                proof.ServiceObservation?.ImagePath != effectiveImage ||
                Path.GetFileName(Path.GetDirectoryName(proof.ImagePath)) != effectivePayload)
                throw HostAuthority.Recovery();
            MachineProvisioningIntent again;
            try { again = stableReread(); }
            catch (ContractError error) { return Create(original.OperationId, store, service, observationError: error.Code); }
            if (!AuthorityJson.Bytes(original).AsSpan().SequenceEqual(AuthorityJson.Bytes(again)))
                return Create(original.OperationId, store, service, observationError: "OwnerRecoveryRequired");

            // The receipt only records a past publication. Ask the live writer,
            // whose reply is guarded by VerifyFixedCoordinatorService, so a fault
            // after a post-rename rev 8 publication cannot be certified as ready.
            var query = target.Descriptor with
            {
                Endpoint = AuthorityPipeServer.QueryEndpoint(target.Descriptor.Endpoint),
                CoordinatorProcessIdentity = proof.ProcessEvidence.Identity,
                BootIdentity = proof.ProcessEvidence.BootIdentity
            };
            var reply = AuthorityPipeClient.QueryProvisioningStatusAsync(query, proof.ProcessEvidence, original.OperationId,
                target.RecordDigest, TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            if (!reply.Ready || reply.OperationId != original.OperationId || reply.Phase != original.Phase ||
                reply.Revision != original.Revision || reply.RecordDigest != target.RecordDigest)
                throw HostAuthority.Recovery();
            proof.VerifyStillValid();
            verified?.Invoke(target.Descriptor, proof.ProcessEvidence, target.RecordDigest);
            return VerifiedProvisioned(result);
        }
        catch (ContractError error)
        {
            var recovery = error.Code == "OwnerRecoveryRequired";
            var code = recovery ? "RecoveryRequired" : "HostAuthorityUnavailable";
            return result with
            {
                State = recovery ? "RecoveryRequired" : "unavailable", CurrentHealth = "identity-unverified", Error = code,
                Blockers = [new(code, "service-process", "当前固定服务进程无法与原预置回执、受保护 payload 及写入器实时验证一起核验。")],
                Upgrade = MapUpgrade(target.Upgrade),
            };
        }
    }

    private static AuthorityStatusUpgrade? MapUpgrade(UpgradeIntent? intent) => intent is null ? null :
        new(intent.OperationId, intent.PlanDigest, intent.Revision, intent.Phase,
            intent.OriginalPayloadDigest, intent.TargetPayloadDigest, intent.ScmState);

    // Only the independently verified service-process branch above may turn a
    // provisioned receipt into an authority-ready status. Execution stays closed
    // until the service itself owns root admission and persisted fencing.
    internal static AuthorityStatusResult VerifiedProvisioned(AuthorityStatusResult observed)
    {
        ArgumentNullException.ThrowIfNull(observed);
        if (observed.CurrentHealth != "identity-unverified")
            throw new ContractError("InvalidContract");
        return observed with
        {
            State = "provisioned",
            CurrentHealth = "running-identity-verified",
            Blockers = [],
            Error = null,
            AuthorityReady = true,
            ExecutionAvailable = false,
        };
    }

    // Neither observer owns a lock spanning the directory and SCM. Confirm both
    // observations before describing a clean installation; detected changes
    // require a fresh read and never become a not-provisioned result.
    internal static AuthorityStatusResult CreateStableAbsence(string operationId,
        FixedCoordinationStore.PlanObservation store, ServiceObservation service,
        FixedCoordinationStore.PlanObservation confirmedStore, ServiceObservation confirmedService)
    {
        var initial = Create(operationId, store, service);
        var confirmed = Create(operationId, confirmedStore, confirmedService);
        if (!WireJson.Canonicalize(AuthorityJson.Bytes(store)).AsSpan().SequenceEqual(
                WireJson.Canonicalize(AuthorityJson.Bytes(confirmedStore))) ||
            !WireJson.Canonicalize(AuthorityJson.Bytes(service)).AsSpan().SequenceEqual(
                WireJson.Canonicalize(AuthorityJson.Bytes(confirmedService))))
            return new(1, operationId, "unavailable", null, null, confirmedService.State, "unavailable",
                [new("HostAuthorityUnavailable", "fixed-observations", "固定目录或服务在查询期间发生变化，请重新查询原操作。")],
                "HostAuthorityUnavailable", false, false);
        return initial.State == "not-provisioned" && confirmed.State == "not-provisioned" ? confirmed : initial;
    }

    // Pure result assembly. Candidate original-record data is supplied only after
    // the production observer's same-record, fixed-store, and original-lock checks.
    internal static AuthorityStatusResult Create(string operationId, FixedCoordinationStore.PlanObservation store,
        ServiceObservation service, MachineProvisioningIntent? validatedIntent = null, string? observationError = null,
        UpgradeIntent? upgrade = null)
    {
        ValidateOperationId(operationId);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(service);
        if (!StoreObserved(store))
            return Failure("unavailable", "HostAuthorityUnavailable", "coordination-store", "固定机器存储及其物理祖先尚未完整核验。");
        if (observationError is not null)
            return observationError == "OwnerRecoveryRequired"
                ? Failure("RecoveryRequired", "RecoveryRequired", "original-record", "原机器预置记录、操作或协调锁身份无法完整核验。")
                : Failure("unavailable", "HostAuthorityUnavailable", "original-record", "原机器预置记录当前不可读；未取得可信状态。");
        if (service.ServiceName != CoordinatorServiceInspection.ServiceName)
            return Failure("RecoveryRequired", "RecoveryRequired", "scm", "服务观察不属于固定 Coordinator 服务。");
        var serviceAbsent = service == new ServiceObservation("absent", "Win32:1060", service.Detail);
        if (store.State == "absent")
            return serviceAbsent && validatedIntent is null
                ? Success("not-provisioned", "not-provisioned")
                : Failure(service.State is "running" or "stopped" or "marked-for-delete" ? "RecoveryRequired" : "unavailable",
                    service.State is "running" or "stopped" or "marked-for-delete" ? "RecoveryRequired" : "HostAuthorityUnavailable",
                    "scm", "固定机器存储未预置，但固定服务非空或尚未证明不存在。");
        if (validatedIntent is null || validatedIntent.OperationId != operationId || validatedIntent.StoreIdentity != store.TargetIdentity)
            return Failure("RecoveryRequired", "RecoveryRequired", "original-record", "已有固定机器存储缺少匹配操作与物理身份的可信原记录。");

        var original = validatedIntent;
        var provisioning = new AuthorityStatusProvisioning(original.ProvisioningId, original.PlanDigest, original.RequestDigest,
            original.Revision, original.Phase, original.AuthorityId, original.AuthorityEpoch);
        var receipt = original.ProvisionedReceipt is { } published
            ? new AuthorityStatusReceipt(published.SchemaVersion, published.ProvisioningId, published.OperationId,
                published.PlanDigest, published.PayloadDigest, published.ServiceConfigurationDigest, published.PublishedAt, published.HealthState)
            : null;
        if (serviceAbsent || service.State is "absent" or "marked-for-delete")
            return Failure("RecoveryRequired", "RecoveryRequired", "scm", "原机器预置记录仍存在，但固定服务不存在或正在删除。", provisioning, receipt);
        if (service.State is not ("stopped" or "running") || service.Error is not null)
            return Failure("unavailable", "HostAuthorityUnavailable", "scm", "固定服务当前状态不可完整观测。", provisioning, receipt);
        var effectivePolicy = upgrade?.Phase switch
        {
            "handoff-pending" or "new-started" or "committed" => original.FrozenPlan.Policy with { ImagePath = upgrade.TargetImagePath },
            "rollback-started" or "rolled-back" => original.FrozenPlan.Policy with { ImagePath = upgrade.OriginalImagePath },
            _ => original.FrozenPlan.Policy,
        };
        if (original.Phase is not ("service-configured" or "handoff-pending" or "service-owned" or "provisioned") ||
            !MatchesFrozenService(service, effectivePolicy))
            return Failure("RecoveryRequired", "RecoveryRequired", "scm", "固定服务与原记录持久阶段或冻结服务策略不一致。", provisioning, receipt);
        if (original.Phase == "provisioned")
            return service.State == "running" && service.CurrentState == 4 && service.ProcessId is > 0
                ? Failure("unavailable", "HostAuthorityUnavailable", "service-process", "原回执尚未绑定当前服务进程证明。",
                    provisioning, receipt, "identity-unverified")
                : Failure("RecoveryRequired", "RecoveryRequired", "scm", "原预置回执已发布，但固定服务当前没有运行。", provisioning, receipt);
        if (original.Phase == "service-owned" && service.State != "running")
            return Failure("RecoveryRequired", "RecoveryRequired", "scm", "原记录已交接，但服务写者当前没有运行。", provisioning, receipt);
        return Success(original.Phase, "not-ready", provisioning, receipt);

        AuthorityStatusResult Success(string state, string health, AuthorityStatusProvisioning? intent = null,
            AuthorityStatusReceipt? publishedReceipt = null) =>
            new(1, operationId, state, intent, publishedReceipt, service.State, health, [], null, false, false,
                MapUpgrade(upgrade));
        AuthorityStatusResult Failure(string state, string code, string subject, string detail,
            AuthorityStatusProvisioning? intent = null, AuthorityStatusReceipt? publishedReceipt = null, string health = "unavailable") =>
            new(1, operationId, state, intent, publishedReceipt, service.State, health, [new(code, subject, detail)], code, false, false,
                MapUpgrade(upgrade));
    }

    private static bool StoreObserved(FixedCoordinationStore.PlanObservation store) =>
        store.State is "absent" or "present" && store.ErrorCode is null && !string.IsNullOrEmpty(store.Path) &&
        !store.Anchors.IsDefaultOrEmpty && !string.IsNullOrEmpty(store.ParentIdentity) &&
        store.Anchors[^1].IdentityKey == store.ParentIdentity && store.Anchors.All(anchor =>
            !string.IsNullOrEmpty(anchor.IdentityKey) && IsDigest(anchor.SecurityDescriptorDigest)) &&
        (store.State == "absent" ? store.TargetIdentity is null && store.SecurityDescriptorDigest is null :
            !string.IsNullOrEmpty(store.TargetIdentity) && IsDigest(store.SecurityDescriptorDigest));

    private static bool MatchesFrozenService(ServiceObservation service, CoordinatorPolicy policy)
    {
        if (policy.ImagePath is null || policy.ServiceName != CoordinatorServiceInspection.ServiceName ||
            policy.AccountName != AuthorityPlanning.AccountName ||
            service.State == "stopped" && service.CurrentState != 1 || service.State == "running" && service.CurrentState != 4)
            return false;
        var spec = new InstallationSpec(policy.ServiceName, policy.AccountName, policy.ServiceSid, policy.ExpectedServiceType,
            policy.ExpectedStartType, 1, policy.ImagePath);
        return CoordinatorServiceScmWriter.MatchesFixedServiceConfiguration(service, spec);
    }

    private static bool IsDigest(string? value) => value is { Length: 64 } && value.All(character =>
        character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static void ValidateOperationId(string operationId)
    {
        if (!Guid.TryParseExact(operationId, "D", out var id) || id == Guid.Empty || id.ToString("D") != operationId)
            throw new ArgumentException("A canonical nonempty lowercase UUID operation ID is required.", nameof(operationId));
    }
}
