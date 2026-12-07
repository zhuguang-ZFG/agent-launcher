using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json.Serialization;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Authority;

// Result of one bounded apply/resume invocation. It describes only persisted
// stages this helper could reach or observe; it never asserts deployment
// readiness, authority admission or execution availability.
internal sealed record AuthorityApplyResult(int SchemaVersion, string OperationId, string PlanDigest, string State,
    string? Phase, long? Revision, string ServiceState, CoordinatorServiceStartResult? Start, string? Error,
    string? Detail, ImmutableArray<PlanBlocker> Blockers, AuthorityStatusResult? Original,
    bool AuthorityReady = false, bool ExecutionAvailable = false)
{
    [JsonIgnore]
    internal int ExitCode => State switch
    {
        "start-requested" or "handoff-pending" => 0,
        "observed" => Original?.ExitCode ?? 0,
        "invalid-plan" => 2,
        _ => 4,
    };
}

internal static class AuthorityApply
{
    // The administrator helper continues only the original persisted operation:
    // it never creates a new OperationId, resets claims, changes the plan, or
    // replays an unknown side effect. The original administrator proof is
    // thread-affine, so apply and resume run synchronously on the caller thread.
    internal static AuthorityApplyResult Apply(AuthorityPlanResult frozenPlan, string operationId, string planDigest,
        ContractRegistry registry, string productVersion)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentException.ThrowIfNullOrWhiteSpace(productVersion);
        if (!IsCanonicalOperationId(operationId) || !IsSha256(planDigest))
            return Invalid(operationId ?? "", planDigest ?? "", "操作 ID 或计划摘要无效。");
        if (frozenPlan is null || frozenPlan.PlanDigest != planDigest || frozenPlan.Plan is null ||
            WireJson.Digest(AuthorityJson.Bytes(frozenPlan.Plan)) != planDigest)
            return Invalid(operationId, planDigest, "计划文件与其摘要或规范内容不一致。");

        var store = FixedCoordinationStore.ObserveForPlan();
        if (store.State == "present") return ObserveOriginal(operationId, planDigest, registry, productVersion);
        if (store.State != "absent")
            return Failure(operationId, planDigest, "unavailable", "HostAuthorityUnavailable", null, null, null,
                "固定机器存储无法完整观察；未执行任何写入。", ImmutableArray<PlanBlocker>.Empty);

        HostAuthority? authority = null;
        CoordinatorServiceStartLease? startup = null;
        try
        {
            authority = HostAuthority.CreateFixedProvisioning(frozenPlan, operationId, registry, productVersion);
            var intent = authority.BeginPayloadStaging(operationId, planDigest);
            var proof = ProvisioningPayloadStageProof.Create(intent);
            try { intent = authority.CompletePayloadStaging(operationId, planDigest, proof); }
            catch { proof.Dispose(); throw; }
            intent = authority.BeginScmCreation(operationId, planDigest);
            var install = CoordinatorServiceScmWriter.Install(intent.FrozenPlan.TargetPayload.PayloadDigest!);
            if (install.State != "created-stopped" || install.Proof is not { IsNative: true } registration)
                return Abort(authority, InstallFailure(operationId, planDigest, install, "scm-create-intent", 4));
            try { authority.CompleteScmRegistration(operationId, planDigest, registration); }
            catch { registration.Dispose(); throw; }
            startup = authority.PrepareFixedCoordinatorServiceStart(operationId, planDigest);
            authority = null;
            CoordinatorServiceStartResult start;
            try { start = startup.Start(); }
            finally { startup.Dispose(); startup = null; }
            var service = ObserveServiceSettled();
            var requested = start.State == "start-requested";
            return new(1, operationId, planDigest, requested ? "start-requested" : "RecoveryRequired",
                "handoff-pending", 6, service.State, start, requested ? null : start.Error ?? "ServiceStartOutcomeUnknown",
                requested
                    ? "固定服务启动请求已沿原创建句柄只发出一次；原记录停留在 handoff-pending，由固定服务继续写入预置回执。"
                    : "固定服务启动结果未知或失败；禁止重放，须以原操作查询和修复。",
                ImmutableArray<PlanBlocker>.Empty, null);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            startup?.Dispose();
            authority?.Dispose();
            return FailureFrom(error, operationId, planDigest, registry, productVersion);
        }
    }

    internal static AuthorityApplyResult Resume(string operationId, string planDigest, ContractRegistry registry,
        string productVersion)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentException.ThrowIfNullOrWhiteSpace(productVersion);
        if (!IsCanonicalOperationId(operationId) || !IsSha256(planDigest))
            return Invalid(operationId ?? "", planDigest ?? "", "操作 ID 或计划摘要无效。");
        MachineProvisioningIntent original;
        try { original = HostAuthority.InspectFixedProvisioning(registry, productVersion, operationId); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            var observed = ObserveOriginal(operationId, planDigest, registry, productVersion);
            return observed.Original is { State: "not-provisioned" }
                ? Failure(operationId, planDigest, "RecoveryRequired", "RecoveryRequired", null, null, null,
                    "没有可恢复的原机器预置记录；首次部署请使用 authority apply。", ImmutableArray<PlanBlocker>.Empty)
                : observed;
        }
        if (original.PlanDigest != planDigest)
            return Failure(operationId, planDigest, "RecoveryRequired", "RecoveryRequired", original.Phase,
                original.Revision, null, "原记录绑定了另一份冻结计划摘要；禁止按新计划恢复。", ImmutableArray<PlanBlocker>.Empty);
        if (original.Phase is "handoff-pending" or "service-owned" or "provisioned")
            return ObserveOriginal(operationId, planDigest, registry, productVersion);
        if (original.SchemaVersion != 2 || original.Phase is not ("intent-recorded" or "payload-staging-intent" or
            "payload-staged" or "scm-create-intent" or "service-configured"))
            return Failure(operationId, planDigest, "RecoveryRequired", "RecoveryRequired", original.Phase,
                original.Revision, null, "原记录的持久阶段或 schema 无法由管理员 helper 继续。", ImmutableArray<PlanBlocker>.Empty);

        HostAuthority? authority = null;
        try
        {
            authority = HostAuthority.ResumeFixedProvisioning(registry, productVersion, operationId, planDigest);
            return original.Phase is "intent-recorded" or "payload-staging-intent"
                ? ContinueStaging(authority, original)
                : ContinueFromStoredPayload(authority, original);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            authority?.Dispose();
            return FailureFrom(error, operationId, planDigest, registry, productVersion);
        }
    }

    // rev1: start staging under the same request. rev2: a crash during staging
    // may have left partial bin/target objects; the stager refuses to adopt them
    // because no receipt was ever committed, so this path only succeeds when the
    // original staging can still prove an absent bin.
    private static AuthorityApplyResult ContinueStaging(HostAuthority authority, MachineProvisioningIntent original)
    {
        var blocked = ServiceMustBeAbsent(original);
        if (blocked is not null) return Abort(authority, blocked);
        var intent = original;
        if (original.Phase == "intent-recorded") intent = authority.BeginPayloadStaging(original.OperationId, original.PlanDigest);
        var proof = ProvisioningPayloadStageProof.Create(intent);
        try { intent = authority.CompletePayloadStaging(original.OperationId, original.PlanDigest, proof); }
        catch { proof.Dispose(); throw; }
        intent = authority.BeginScmCreation(original.OperationId, original.PlanDigest);
        var install = CoordinatorServiceScmWriter.Install(intent.FrozenPlan.TargetPayload.PayloadDigest!);
        if (install.State != "created-stopped" || install.Proof is not { IsNative: true } registration)
            return Abort(authority, InstallFailure(original.OperationId, original.PlanDigest, install, "scm-create-intent", 4));
        try { authority.CompleteScmRegistration(original.OperationId, original.PlanDigest, registration); }
        catch { registration.Dispose(); throw; }
        var pending = authority.PrepareProvisioningHandoff(original.OperationId, original.PlanDigest);
        return Handoff(original.OperationId, original.PlanDigest, pending, "stopped",
            "原锁已释放；固定服务将在下次 SCM 启动时沿同一记录接管。恢复路径不重放原创建句柄启动。");
    }

    // rev3-rev5: no staging or creation custody survives the original process.
    // The persisted payload must re-prove every content and identity binding,
    // and the SCM object must be provably absent (rev3/rev4) or exactly the
    // frozen stopped configuration (rev5) before the handoff advances.
    private static AuthorityApplyResult ContinueFromStoredPayload(HostAuthority authority, MachineProvisioningIntent original)
    {
        ProvisioningPayloadStager.RevalidateStoredPayload(original);
        var payloadDigest = original.PayloadStage!.PayloadDigest;
        MachineProvisioningIntent intent = original;
        if (original.Phase == "payload-staged")
        {
            var blocked = ServiceMustBeAbsent(original);
            if (blocked is not null) return Abort(authority, blocked);
            intent = authority.BeginScmCreation(original.OperationId, original.PlanDigest);
        }
        if (original.Phase is "payload-staged" or "scm-create-intent")
        {
            var blocked = ServiceMustBeAbsent(intent);
            if (blocked is not null) return Abort(authority, blocked);
            var install = CoordinatorServiceScmWriter.Install(payloadDigest);
            if (install.State != "created-stopped" || install.Proof is not { IsNative: true } registration)
                return Abort(authority, InstallFailure(original.OperationId, original.PlanDigest, install, "scm-create-intent", 4));
            try { intent = authority.CompleteScmRegistration(original.OperationId, original.PlanDigest, registration); }
            catch { registration.Dispose(); throw; }
        }
        else
        {
            var service = CoordinatorServiceInspection.Observe();
            var spec = CoordinatorServiceInstallation.BuildSpec(payloadDigest);
            if (service.State != "stopped" || service.CurrentState != 1 ||
                !CoordinatorServiceScmWriter.MatchesFixedServiceConfiguration(service, spec))
                return Abort(authority, Failure(original.OperationId, original.PlanDigest, "RecoveryRequired",
                    "RecoveryRequired", original.Phase, original.Revision, service.State,
                    "固定服务当前状态或配置与原冻结策略不一致；未继续交接。", ImmutableArray<PlanBlocker>.Empty));
        }
        var pending = authority.PrepareProvisioningHandoff(original.OperationId, original.PlanDigest);
        return Handoff(original.OperationId, original.PlanDigest, pending, "stopped",
            "原记录已重新核验 payload 内容与物理身份、SCM 配置并推进到 handoff-pending；固定服务在下次 SCM 启动时接管。");
    }

    private static AuthorityApplyResult Handoff(string operationId, string planDigest, MachineProvisioningIntent pending,
        string serviceState, string detail) =>
        new(1, operationId, planDigest, "handoff-pending", pending.Phase, pending.Revision, serviceState, null, null,
            detail, ImmutableArray<PlanBlocker>.Empty, null);

    private static AuthorityApplyResult? ServiceMustBeAbsent(MachineProvisioningIntent intent)
    {
        var service = CoordinatorServiceInspection.Observe();
        return service.State == "absent" && service.Error == "Win32:1060"
            ? null
            : Failure(intent.OperationId, intent.PlanDigest, "RecoveryRequired", "RecoveryRequired", intent.Phase,
                intent.Revision, service.State, "固定服务非空；在 scm-create-intent 之后发现的既有服务不会被自动接管。",
                ImmutableArray<PlanBlocker>.Empty);
    }

    private static AuthorityApplyResult ObserveOriginal(string operationId, string planDigest, ContractRegistry registry,
        string productVersion)
    {
        AuthorityStatusResult status;
        try { status = AuthorityStatus.Observe(operationId, registry, productVersion); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return Failure(operationId, planDigest, "unavailable", "HostAuthorityUnavailable", null, null, null,
                "原机器预置状态当前不可观察。", ImmutableArray<PlanBlocker>.Empty);
        }
        if (status.Provisioning is { } provisioning && provisioning.PlanDigest != planDigest)
            return Failure(operationId, planDigest, "RecoveryRequired", "RecoveryRequired", provisioning.Phase,
                provisioning.Revision, status.ServiceState, "同一操作 ID 已绑定另一份冻结计划；禁止按新计划重放。",
                status.Blockers, status);
        return new(1, operationId, planDigest, "observed", status.Provisioning?.Phase, status.Provisioning?.Revision,
            status.ServiceState, null, status.Error, "原操作已存在；该调用只查询原回执，不重放任何部署步骤。",
            status.Blockers, status);
    }

    private static AuthorityApplyResult InstallFailure(string operationId, string planDigest,
        CoordinatorServiceInstallResult install, string phase, long revision)
    {
        var recovery = install.CreatedServiceMayRemain || install.State is "already-exists" or "marked-for-delete";
        return Failure(operationId, planDigest, recovery ? "RecoveryRequired" : "failed", install.Error ?? install.State,
            phase, revision, null,
            "固定服务创建未完成（阶段：" + (install.FailedStage ?? "CreateService") + "；状态：" + install.State + "）。" +
            (recovery ? "服务可能已存在，不会被自动接管；须沿原记录修复。" : "原记录停留在当前持久阶段。"),
            ImmutableArray<PlanBlocker>.Empty);
    }

    private static AuthorityApplyResult FailureFrom(Exception error, string operationId, string planDigest,
        ContractRegistry registry, string productVersion)
    {
        var code = error is ContractError contract ? contract.Code : "ApplyFailed";
        var state = code switch
        {
            "ResourceBusy" => "busy",
            "OwnerRecoveryRequired" => "RecoveryRequired",
            "HostAuthorityUnavailable" => "unavailable",
            _ => "failed",
        };
        var detail = code switch
        {
            "AccessDenied" => "apply/resume 需要已提权的管理员 token；该入口不会自行请求 UAC。",
            "ResourceBusy" => "另一个原写入者仍持有固定协调锁；未取得任何新状态。",
            "OwnerRecoveryRequired" => "原记录、计划摘要、存储或锁身份无法完整核验，或当前副作用未知；按原操作查询处理。",
            _ => "操作在持久阶段中断；已回执记录不会被自动重放。",
        };
        string? phase = null;
        long? revision = null;
        try
        {
            var current = HostAuthority.InspectFixedProvisioning(registry, productVersion, operationId);
            phase = current.Phase;
            revision = current.Revision;
        }
        catch (Exception inspectError) when (inspectError is not OutOfMemoryException) { }
        return Failure(operationId, planDigest, state, code, phase, revision, null,
            detail + " (" + error.Message + ")", ImmutableArray<PlanBlocker>.Empty);
    }

    private static AuthorityApplyResult Abort(HostAuthority authority, AuthorityApplyResult failure)
    {
        try { authority.Dispose(); }
        catch (Exception error) when (error is not OutOfMemoryException) { }
        return failure;
    }

    private static AuthorityApplyResult Failure(string operationId, string planDigest, string state, string? error,
        string? phase, long? revision, string? serviceState, string detail, ImmutableArray<PlanBlocker> blockers,
        AuthorityStatusResult? original = null) =>
        new(1, operationId, planDigest, state, phase, revision, serviceState ?? "unavailable", null, error, detail,
            blockers.IsDefault ? ImmutableArray<PlanBlocker>.Empty : blockers, original);

    private static AuthorityApplyResult Invalid(string operationId, string planDigest, string detail) =>
        new(1, operationId, planDigest, "invalid-plan", null, null, "unavailable", null, "InvalidRequest", detail,
            ImmutableArray<PlanBlocker>.Empty, null);

    private static ServiceObservation ObserveServiceSettled()
    {
        var deadline = Stopwatch.StartNew();
        var observed = CoordinatorServiceInspection.Observe();
        while (observed.State is "start-pending" or "stop-pending" && deadline.Elapsed < TimeSpan.FromSeconds(10))
        {
            Thread.Sleep(250);
            observed = CoordinatorServiceInspection.Observe();
        }
        return observed;
    }

    internal static bool IsCanonicalOperationId(string? value) =>
        value is { Length: 36 } && Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty && id.ToString("D") == value;

    internal static bool IsSha256(string? value) => value is { Length: 64 } &&
        value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
}
