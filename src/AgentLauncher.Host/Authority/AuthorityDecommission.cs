using System.Collections.Immutable;
using System.Security.Principal;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Authority;

internal sealed record DecommissionEffectResult(bool Succeeded, string State, string? Error)
{
    internal static DecommissionEffectResult Ok(string state) => new(true, state, null);
    internal static DecommissionEffectResult Failed(string state, string? error) => new(false, state, error);
}

internal interface IDecommissionEffects
{
    DecommissionEffectResult StopService(string payloadDigest);
    DecommissionEffectResult DeleteService(string payloadDigest);
    DecommissionEffectResult DeletePayload(string storePath, string payloadDigest, string binIdentity,
        string targetIdentity);
}

internal sealed class NativeDecommissionEffects : IDecommissionEffects
{
    public DecommissionEffectResult StopService(string payloadDigest)
    {
        var result = CoordinatorServiceScmRetirement.Stop(payloadDigest);
        return result.Succeeded
            ? DecommissionEffectResult.Ok(result.State is "absent" ? "absent" : "stopped")
            : DecommissionEffectResult.Failed(result.State, result.Error ?? "service-stop-failed");
    }

    public DecommissionEffectResult DeleteService(string payloadDigest)
    {
        var result = CoordinatorServiceScmRetirement.Delete(payloadDigest);
        return result.Succeeded
            ? DecommissionEffectResult.Ok(result.State switch
            {
                "absent" => "absent",
                "marked-for-delete" => "marked-for-delete",
                _ => "removed",
            })
            : DecommissionEffectResult.Failed(result.State, result.Error ?? "service-delete-failed");
    }

    public DecommissionEffectResult DeletePayload(string storePath, string payloadDigest, string binIdentity,
        string targetIdentity)
    {
        try
        {
            using var store = FixedCoordinationStore.OpenVerified();
            if (!StringComparer.OrdinalIgnoreCase.Equals(store.Path, storePath))
                return DecommissionEffectResult.Failed("identity-mismatch", "The fixed store path changed.");
            var bin = store.TryReopenPayloadChild("bin", null, new SecurityIdentifier("S-1-5-32-544"));
            if (bin is null) return DecommissionEffectResult.Ok("absent");
            using (bin)
            {
                if (bin.IdentityKey != binIdentity)
                    return DecommissionEffectResult.Failed("identity-mismatch", "The fixed bin identity changed.");
                using var target = bin.TryReopenPayloadChild(payloadDigest, null, new SecurityIdentifier("S-1-5-32-544"));
                if (target is null) return DecommissionEffectResult.Ok("absent");
                if (target.IdentityKey != targetIdentity)
                    return DecommissionEffectResult.Failed("identity-mismatch", "The installed payload identity changed.");
                bin.DeletePayloadChild(payloadDigest, targetIdentity);
            }
            return DecommissionEffectResult.Ok("removed");
        }
        catch (ContractError error)
        {
            return DecommissionEffectResult.Failed("payload-delete-failed", error.Code);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return DecommissionEffectResult.Failed("payload-delete-failed", error.GetType().Name);
        }
    }
}

internal static class AuthorityDecommissionApply
{
    internal static AuthorityApplyResult Apply(AuthorityPlanResult frozenPlan, string operationId, string planDigest,
        ContractRegistry registry, string productVersion, IDecommissionEffects? effects = null)
    {
        ArgumentNullException.ThrowIfNull(frozenPlan);
        effects ??= new NativeDecommissionEffects();
        if (frozenPlan.Plan.Action != "decommission" || frozenPlan.Plan.State != "reviewable" ||
            frozenPlan.PlanDigest != planDigest || frozenPlan.Plan.Lifecycle is not { } lifecycle ||
            lifecycle.PayloadDigest is not { } payloadDigest)
            return Invalid(operationId, planDigest, "退役计划未通过只读前置检查。");
        try
        {
            HostAuthority.ValidateDecommissionPlan(frozenPlan, operationId, planDigest);
            var existing = HostAuthority.ReadFixedDecommission(operationId, registry, productVersion);
            if (existing is null)
                HostAuthority.VerifyDecommissionPlanSnapshot(frozenPlan, registry, productVersion);
            else if (existing.Intent.PlanDigest != planDigest)
                throw new ContractError("OwnerRecoveryRequired");
        }
        catch (ContractError error)
        {
            return Invalid(operationId, planDigest, "冻结计划与原记录或摘要不一致（" + error.Code + "）。");
        }
        var stopped = effects.StopService(payloadDigest);
        if (!stopped.Succeeded)
            return Failure(operationId, planDigest, null, null, stopped.State, stopped.Error,
                "固定服务未能安全停止；未写入退役 intent。", []);
        HostAuthority? authority = null;
        try
        {
            authority = HostAuthority.ResumeFixedDecommission(frozenPlan, operationId, planDigest, registry, productVersion);
            return Continue(authority, operationId, planDigest, stopped.State, effects);
        }
        catch (ContractError error)
        {
            return Failure(operationId, planDigest, null, null, stopped.State, error.Code, OwnerDetail(error), []);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return Failure(operationId, planDigest, null, null, stopped.State, "HostAuthorityUnavailable",
                "退役记录无法在固定锁内继续（" + error.GetType().Name + "）。", []);
        }
        finally { authority?.Dispose(); }
    }

    // Transaction fixture. Native effects and the fixed-store writer are never
    // constructed; the caller must provide an isolated plan and record.
    internal static AuthorityApplyResult ApplyForTest(string coordinationDirectory, AuthorityPlanResult frozenPlan,
        string operationId, string planDigest, ContractRegistry registry, string productVersion,
        IDecommissionEffects effects, Action verifyExited)
    {
        ArgumentNullException.ThrowIfNull(effects);
        ArgumentNullException.ThrowIfNull(verifyExited);
        if (frozenPlan.Plan.Action != "decommission" || frozenPlan.Plan.State != "reviewable" ||
            frozenPlan.PlanDigest != planDigest || frozenPlan.Plan.Lifecycle is not { } lifecycle ||
            lifecycle.PayloadDigest is not { } payloadDigest)
            return Invalid(operationId, planDigest, "退役计划未通过只读前置检查。");
        try
        {
            HostAuthority.ValidateDecommissionPlan(frozenPlan, operationId, planDigest);
            var existing = HostAuthority.ReadDecommission(coordinationDirectory, operationId, registry, productVersion);
            if (existing is null)
                HostAuthority.VerifyDecommissionPlanSnapshot(coordinationDirectory, frozenPlan, registry, productVersion);
            else if (existing.Intent.PlanDigest != planDigest)
                throw new ContractError("OwnerRecoveryRequired");
        }
        catch (ContractError error)
        {
            return Invalid(operationId, planDigest, "冻结计划与原记录或摘要不一致（" + error.Code + "）。");
        }
        var stopped = effects.StopService(payloadDigest);
        if (!stopped.Succeeded)
            return Failure(operationId, planDigest, null, null, stopped.State, stopped.Error,
                "固定服务未能安全停止；未写入退役 intent。", []);
        HostAuthority? authority = null;
        try
        {
            authority = HostAuthority.ResumeDecommissionForTest(coordinationDirectory, frozenPlan, operationId,
                planDigest, registry, productVersion, verifyExited);
            return Continue(authority, operationId, planDigest, stopped.State, effects);
        }
        catch (ContractError error)
        {
            return Failure(operationId, planDigest, null, null, stopped.State, error.Code, OwnerDetail(error), []);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return Failure(operationId, planDigest, null, null, stopped.State, "HostAuthorityUnavailable",
                "退役记录无法在隔离锁内继续（" + error.GetType().Name + "）。", []);
        }
        finally { authority?.Dispose(); }
    }

    internal static AuthorityApplyResult Resume(string operationId, string planDigest, ContractRegistry registry,
        string productVersion, IDecommissionEffects? effects = null)
    {
        effects ??= new NativeDecommissionEffects();
        HostAuthority.DecommissionStatusTarget? target;
        try { target = HostAuthority.ReadFixedDecommission(operationId, registry, productVersion); }
        catch (ContractError error)
        {
            return Failure(operationId, planDigest, null, null, "unavailable", error.Code,
                "没有可恢复的退役 tombstone，或原记录无法完整核验。", []);
        }
        if (target is null || target.Intent.PlanDigest != planDigest)
            return Failure(operationId, planDigest, null, null, "unavailable", "OperationConflict",
                "原记录没有匹配的退役 intent；禁止按新计划恢复。", []);
        var stopped = target.Intent.Phase == "committed"
            ? DecommissionEffectResult.Ok(target.Intent.ScmState)
            : effects.StopService(target.Intent.PayloadDigest);
        if (!stopped.Succeeded)
            return Failure(operationId, planDigest, target.Intent.Phase, target.Intent.Revision, stopped.State,
                stopped.Error, "固定服务未能安全停止；未推进退役阶段。", []);
        HostAuthority? authority = null;
        try
        {
            authority = HostAuthority.ResumeFixedDecommission(operationId, planDigest, registry, productVersion);
            return Continue(authority, operationId, planDigest, stopped.State, effects);
        }
        catch (ContractError error)
        {
            return Failure(operationId, planDigest, target.Intent.Phase, target.Intent.Revision, stopped.State,
                error.Code, OwnerDetail(error), []);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return Failure(operationId, planDigest, target.Intent.Phase, target.Intent.Revision, stopped.State,
                "HostAuthorityUnavailable", "退役记录无法在固定锁内继续（" + error.GetType().Name + "）。", []);
        }
        finally { authority?.Dispose(); }
    }

    internal static AuthorityApplyResult ResumeForTest(string coordinationDirectory, string operationId,
        string planDigest, ContractRegistry registry, string productVersion, IDecommissionEffects effects,
        Action verifyExited)
    {
        ArgumentNullException.ThrowIfNull(effects);
        ArgumentNullException.ThrowIfNull(verifyExited);
        HostAuthority.DecommissionStatusTarget? target;
        try { target = HostAuthority.ReadDecommission(coordinationDirectory, operationId, registry, productVersion); }
        catch (ContractError error)
        {
            return Failure(operationId, planDigest, null, null, "unavailable", error.Code,
                "没有可恢复的退役 tombstone，或原记录无法完整核验。", []);
        }
        if (target is null || target.Intent.PlanDigest != planDigest)
            return Failure(operationId, planDigest, null, null, "unavailable", "OperationConflict",
                "原记录没有匹配的退役 intent；禁止按新计划恢复。", []);
        var stopped = target.Intent.Phase == "committed"
            ? DecommissionEffectResult.Ok(target.Intent.ScmState)
            : effects.StopService(target.Intent.PayloadDigest);
        if (!stopped.Succeeded)
            return Failure(operationId, planDigest, target.Intent.Phase, target.Intent.Revision, stopped.State,
                stopped.Error, "固定服务未能安全停止；未推进退役阶段。", []);
        HostAuthority? authority = null;
        try
        {
            authority = HostAuthority.ResumeDecommissionOperationForTest(coordinationDirectory, operationId,
                planDigest, registry, productVersion, verifyExited);
            return Continue(authority, operationId, planDigest, stopped.State, effects);
        }
        catch (ContractError error)
        {
            return Failure(operationId, planDigest, target.Intent.Phase, target.Intent.Revision, stopped.State,
                error.Code, OwnerDetail(error), []);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return Failure(operationId, planDigest, target.Intent.Phase, target.Intent.Revision, stopped.State,
                "HostAuthorityUnavailable", "退役记录无法在隔离锁内继续（" + error.GetType().Name + "）。", []);
        }
        finally { authority?.Dispose(); }
    }

    internal static AuthorityStatusResult Status(string operationId, HostAuthority.DecommissionStatusTarget target)
    {
        var intent = target.Intent;
        var complete = intent.Phase == "committed";
        return new AuthorityStatusResult(1, operationId, complete ? "retired" : "RecoveryRequired", null, null,
            intent.ScmState, complete ? "retired" : "retirement-incomplete",
            complete
                ? ImmutableArray<PlanBlocker>.Empty
                : [new("RecoveryRequired", "decommission", "退役事务尚未提交；按原操作继续。")],
            complete ? null : "OwnerRecoveryRequired", false, false);
    }

    private static AuthorityApplyResult Continue(HostAuthority authority, string operationId, string planDigest,
        string scmState, IDecommissionEffects effects)
    {
        var current = authority.Decommission ?? authority.BeginDecommission(operationId, planDigest, scmState);
        while (true)
        {
            switch (current.Phase)
            {
                case "committed":
                    return new(1, operationId, planDigest, "retired", current.Phase, current.Revision,
                        current.ScmState, null, null, "退役 tombstone 已持久化；固定服务、payload 与新准入均已关闭。",
                        ImmutableArray<PlanBlocker>.Empty, null);
                case "intent-recorded":
                    current = authority.AdvanceDecommission("scm-retiring", current.ScmState, "present");
                    break;
                case "scm-retiring":
                {
                    var deleted = effects.DeleteService(current.PayloadDigest);
                    if (!deleted.Succeeded)
                        return Failure(operationId, planDigest, current.Phase, current.Revision, deleted.State, deleted.Error,
                            "SCM 删除未完成；退役 intent 保留，可在同一操作下恢复。", []);
                    current = authority.AdvanceDecommission("scm-retired", deleted.State, "present");
                    break;
                }
                case "scm-retired":
                {
                    if (current.PreviousPayloadDigest is { } previousDigest &&
                        current.PreviousTargetDirectoryIdentity is { } previousIdentity)
                    {
                        var previous = effects.DeletePayload(authority.StorePath,
                            previousDigest, current.BinDirectoryIdentity, previousIdentity);
                        if (!previous.Succeeded)
                            return Failure(operationId, planDigest, current.Phase, current.Revision, current.ScmState,
                                previous.Error, "被升级替换的旧 payload 清理未完成；SCM 已退休，可在同一操作下恢复。", []);
                    }
                    var removed = effects.DeletePayload(authority.StorePath,
                        current.PayloadDigest, current.BinDirectoryIdentity, current.TargetDirectoryIdentity);
                    if (!removed.Succeeded)
                        return Failure(operationId, planDigest, current.Phase, current.Revision, current.ScmState, removed.Error,
                            "payload 清理未完成；SCM 已退休，可在同一操作下恢复。", []);
                    current = authority.AdvanceDecommission("payload-removed", current.ScmState, removed.State);
                    break;
                }
                case "payload-removed":
                    current = authority.CommitDecommission();
                    break;
                default:
                    return Failure(operationId, planDigest, current.Phase, current.Revision, current.ScmState,
                        "OwnerRecoveryRequired", "退役记录阶段未知。", []);
            }
        }
    }

    private static AuthorityApplyResult Invalid(string operationId, string planDigest, string detail) =>
        Failure(operationId, planDigest, null, null, "unavailable", "InvalidPlan", detail, []);

    private static AuthorityApplyResult Failure(string operationId, string planDigest, string? phase, long? revision,
        string serviceState, string? error, string detail, ImmutableArray<PlanBlocker> blockers) =>
        new(1, operationId, planDigest, "RecoveryRequired", phase, revision, serviceState, null, error, detail,
            blockers, null);

    private static string OwnerDetail(ContractError error) => error.Code switch
    {
        "AccessDenied" => "退役 apply/resume 需要已授权管理员 token；该入口不会自行请求 UAC。",
        "ResourceBusy" => "固定服务的原写者仍持有协调锁；未写入任何新状态。",
        "OwnerRecoveryRequired" => "原记录、计划摘要、存储或锁身份无法完整核验；按原操作查询处理。",
        _ => "退役操作在持久阶段中断；已回执记录不会被自动重放。",
    };
}
