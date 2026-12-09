using System.Collections.Immutable;
using System.Security.Principal;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Authority;

internal sealed record UpgradeEffectResult(bool Succeeded, string State, string? Error)
{
    internal static UpgradeEffectResult Ok(string state) => new(true, state, null);
    internal static UpgradeEffectResult Failed(string state, string? error) => new(false, state, error);
}

internal interface IUpgradeEffects
{
    UpgradeEffectResult StopService(string payloadDigest);
    UpgradeEffectResult StagePayload(UpgradeIntent intent, out ProvisioningPayloadStager.UpgradePayloadStage? stage);
    UpgradeEffectResult ConfigureService(string storePath, string payloadDigest, string imagePath);
    UpgradeEffectResult StartService();
    UpgradeEffectResult VerifyHealth(string operationId, string expectedPayloadDigest);
    UpgradeEffectResult DeletePayload(string storePath, string payloadDigest, string binIdentity,
        string targetIdentity);
}

internal sealed class NativeUpgradeEffects : IUpgradeEffects
{
    private readonly ContractRegistry registry;
    private readonly string productVersion;

    internal NativeUpgradeEffects(ContractRegistry registry, string productVersion)
    {
        this.registry = registry;
        this.productVersion = productVersion;
    }

    public UpgradeEffectResult StopService(string payloadDigest)
    {
        var result = CoordinatorServiceScmRetirement.Stop(payloadDigest);
        return result.Succeeded
            ? UpgradeEffectResult.Ok(result.State is "absent" ? "absent" : "stopped")
            : UpgradeEffectResult.Failed(result.State, result.Error ?? "service-stop-failed");
    }

    public UpgradeEffectResult StagePayload(UpgradeIntent intent,
        out ProvisioningPayloadStager.UpgradePayloadStage? stage)
    {
        stage = null;
        try
        {
            stage = ProvisioningPayloadStager.StageUpgradePayload(intent,
                Path.Combine(AppContext.BaseDirectory, "coordinator-payload"));
            return UpgradeEffectResult.Ok("staged");
        }
        catch (ContractError error)
        {
            return UpgradeEffectResult.Failed("stage-failed", error.Code);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return UpgradeEffectResult.Failed("stage-failed", error.GetType().Name);
        }
    }

    public UpgradeEffectResult ConfigureService(string storePath, string payloadDigest, string imagePath)
    {
        var result = CoordinatorServiceScmUpgrade.Configure(storePath, payloadDigest, imagePath);
        return result.Succeeded
            ? UpgradeEffectResult.Ok(result.State)
            : UpgradeEffectResult.Failed(result.State, result.Error ?? "service-configure-failed");
    }

    public UpgradeEffectResult StartService()
    {
        var result = CoordinatorServiceScmUpgrade.Start();
        return result.Succeeded
            ? UpgradeEffectResult.Ok(result.State)
            : UpgradeEffectResult.Failed(result.State, result.Error ?? "service-start-failed");
    }

    public UpgradeEffectResult VerifyHealth(string operationId, string expectedPayloadDigest)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var observed = AuthorityManifestDiscovery.TryObserve(operationId, registry, productVersion);
            if (observed is { State: "provisioned", AuthorityReady: true, PayloadDigest: var digest } &&
                digest == expectedPayloadDigest)
                return UpgradeEffectResult.Ok("healthy");
            Thread.Sleep(100);
        }
        return UpgradeEffectResult.Failed("health-timeout", "AuthorityUnavailable");
    }

    public UpgradeEffectResult DeletePayload(string storePath, string payloadDigest, string binIdentity,
        string targetIdentity)
    {
        try
        {
            using var store = FixedCoordinationStore.OpenVerified();
            if (!StringComparer.OrdinalIgnoreCase.Equals(store.Path, storePath))
                return UpgradeEffectResult.Failed("identity-mismatch", "The fixed store path changed.");
            var bin = store.TryReopenPayloadChild("bin", null, new SecurityIdentifier("S-1-5-32-544"));
            if (bin is null) return UpgradeEffectResult.Ok("absent");
            using (bin)
            {
                if (bin.IdentityKey != binIdentity)
                    return UpgradeEffectResult.Failed("identity-mismatch", "The fixed bin identity changed.");
                using var target = bin.TryReopenPayloadChild(payloadDigest, null, new SecurityIdentifier("S-1-5-32-544"));
                if (target is null) return UpgradeEffectResult.Ok("absent");
                if (target.IdentityKey != targetIdentity)
                    return UpgradeEffectResult.Failed("identity-mismatch", "The installed payload identity changed.");
                bin.DeletePayloadChild(payloadDigest, targetIdentity);
            }
            return UpgradeEffectResult.Ok("removed");
        }
        catch (ContractError error)
        {
            return UpgradeEffectResult.Failed("payload-delete-failed", error.Code);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return UpgradeEffectResult.Failed("payload-delete-failed", error.GetType().Name);
        }
    }
}

internal static class AuthorityUpgradeApply
{
    internal static AuthorityApplyResult Apply(AuthorityPlanResult frozenPlan, string operationId, string planDigest,
        ContractRegistry registry, string productVersion, IUpgradeEffects? effects = null)
    {
        ArgumentNullException.ThrowIfNull(frozenPlan);
        effects ??= new NativeUpgradeEffects(registry, productVersion);
        try { HostAuthority.ValidateUpgradePlan(frozenPlan, operationId, planDigest); }
        catch (ContractError error) { return Invalid(operationId, planDigest, error.Message); }
        var lifecycle = frozenPlan.Plan.Lifecycle!;
        var originalPayload = lifecycle.PayloadDigest ?? throw new ContractError("InvalidRequest");
        try
        {
            var existing = HostAuthority.ReadFixedUpgrade(operationId, registry, productVersion);
            if (existing is not null)
            {
                if (existing.Intent.PlanDigest != planDigest) return Invalid(operationId, planDigest, "原记录绑定了另一份升级计划。");
                return Resume(operationId, planDigest, registry, productVersion, effects);
            }
        }
        catch (ContractError error) when (error.Code == "OperationConflict")
        {
            return Invalid(operationId, planDigest, "固定记录绑定了另一项升级操作。");
        }
        var stopped = effects.StopService(originalPayload);
        if (!stopped.Succeeded)
            return Failure(operationId, planDigest, null, null, stopped.State, stopped.Error,
                "固定服务未能安全停止；未写入升级 intent。", []);
        HostAuthority? authority = null;
        try
        {
            authority = HostAuthority.ResumeFixedUpgrade(frozenPlan, operationId, planDigest, registry, productVersion);
            return Continue(authority, operationId, planDigest, registry, productVersion, effects);
        }
        catch (ContractError error)
        {
            return Failure(operationId, planDigest, null, null, stopped.State, error.Code, OwnerDetail(error), []);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return Failure(operationId, planDigest, null, null, stopped.State, "HostAuthorityUnavailable",
                "升级记录无法在固定锁内继续（" + error.GetType().Name + "）。", []);
        }
        finally { authority?.Dispose(); }
    }

    internal static AuthorityApplyResult ApplyForTest(string coordinationDirectory, AuthorityPlanResult frozenPlan,
        string operationId, string planDigest, ContractRegistry registry, string productVersion,
        IUpgradeEffects effects, Action verifyExited)
    {
        ArgumentNullException.ThrowIfNull(effects);
        ArgumentNullException.ThrowIfNull(verifyExited);
        try { HostAuthority.ValidateUpgradePlan(frozenPlan, operationId, planDigest); }
        catch (ContractError error) { return Invalid(operationId, planDigest, error.Message); }
        var lifecycle = frozenPlan.Plan.Lifecycle!;
        var originalPayload = lifecycle.PayloadDigest ?? throw new ContractError("InvalidRequest");
        var existing = HostAuthority.ReadUpgrade(coordinationDirectory, operationId, registry, productVersion);
        if (existing is not null) return ResumeForTest(coordinationDirectory, operationId, planDigest, registry,
            productVersion, effects, verifyExited);
        var stopped = effects.StopService(originalPayload);
        if (!stopped.Succeeded)
            return Failure(operationId, planDigest, null, null, stopped.State, stopped.Error,
                "固定服务未能安全停止；未写入升级 intent。", []);
        HostAuthority? authority = null;
        try
        {
            authority = HostAuthority.ResumeUpgradeForTest(coordinationDirectory, frozenPlan, operationId, planDigest,
                registry, productVersion, verifyExited);
            return Continue(authority, operationId, planDigest, registry, productVersion, effects,
                coordinationDirectory);
        }
        catch (ContractError error)
        {
            return Failure(operationId, planDigest, null, null, stopped.State, error.Code, OwnerDetail(error), []);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return Failure(operationId, planDigest, null, null, stopped.State, "HostAuthorityUnavailable",
                "升级记录无法在隔离锁内继续（" + error.GetType().Name + "）。", []);
        }
        finally { authority?.Dispose(); }
    }

    internal static AuthorityApplyResult Resume(string operationId, string planDigest, ContractRegistry registry,
        string productVersion, IUpgradeEffects? effects = null)
    {
        effects ??= new NativeUpgradeEffects(registry, productVersion);
        HostAuthority.UpgradeStatusTarget? target;
        try { target = HostAuthority.ReadFixedUpgrade(operationId, registry, productVersion); }
        catch (ContractError error)
        {
            return Failure(operationId, planDigest, null, null, "unavailable", error.Code,
                "没有可恢复的升级 intent，或原记录无法完整核验。", []);
        }
        if (target is null || target.Intent.PlanDigest != planDigest)
            return Failure(operationId, planDigest, null, null, "unavailable", "OperationConflict",
                "原记录没有匹配的升级 intent；禁止按新计划恢复。", []);
        if (target.Intent.Phase == "committed")
        {
            var health = effects.VerifyHealth(target.Provisioning.OperationId, target.Intent.TargetPayloadDigest);
            return health.Succeeded
                ? Observed(operationId, planDigest, target.Intent, health.State)
                : Failure(operationId, planDigest, target.Intent.Phase, target.Intent.Revision, "unavailable",
                    health.Error, "升级记录已提交但目标服务当前不健康。", []);
        }
        var stop = target.Intent.Phase switch
        {
            "intent-recorded" or "payload-staged" or "scm-configured" or "handoff-pending" or "new-started"
                => effects.StopService(target.Intent.TargetPayloadDigest),
            "rollback-started" => effects.StopService(target.Intent.TargetPayloadDigest),
            _ => UpgradeEffectResult.Ok(target.Intent.ScmState),
        };
        if (!stop.Succeeded)
            return Failure(operationId, planDigest, target.Intent.Phase, target.Intent.Revision, stop.State, stop.Error,
                "原升级阶段的服务状态无法安全停止。", []);
        HostAuthority? authority = null;
        try
        {
            authority = HostAuthority.ResumeFixedUpgrade(operationId, planDigest, registry, productVersion,
                () => { });
            return Continue(authority, operationId, planDigest, registry, productVersion, effects);
        }
        catch (ContractError error)
        {
            return Failure(operationId, planDigest, target.Intent.Phase, target.Intent.Revision, "unavailable",
                error.Code, OwnerDetail(error), []);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return Failure(operationId, planDigest, target.Intent.Phase, target.Intent.Revision, "unavailable",
                "HostAuthorityUnavailable", "升级记录无法在固定锁内继续（" + error.GetType().Name + "）。", []);
        }
        finally { authority?.Dispose(); }
    }

    internal static AuthorityApplyResult ResumeForTest(string coordinationDirectory, string operationId,
        string planDigest, ContractRegistry registry, string productVersion, IUpgradeEffects effects,
        Action verifyExited)
    {
        ArgumentNullException.ThrowIfNull(effects);
        ArgumentNullException.ThrowIfNull(verifyExited);
        var target = HostAuthority.ReadUpgrade(coordinationDirectory, operationId, registry, productVersion);
        if (target is null || target.Intent.PlanDigest != planDigest)
            return Failure(operationId, planDigest, null, null, "unavailable", "OperationConflict",
                "原记录没有匹配的升级 intent；禁止按新计划恢复。", []);
        if (target.Intent.Phase == "committed")
        {
            var health = effects.VerifyHealth(target.Provisioning.OperationId, target.Intent.TargetPayloadDigest);
            return health.Succeeded
                ? Observed(operationId, planDigest, target.Intent, health.State)
                : Failure(operationId, planDigest, target.Intent.Phase, target.Intent.Revision, "unavailable",
                    health.Error, "升级记录已提交但目标服务当前不健康。", []);
        }
        var stop = target.Intent.Phase is "rollback-started" or "rolled-back"
            ? UpgradeEffectResult.Ok(target.Intent.ScmState)
            : effects.StopService(target.Intent.TargetPayloadDigest);
        if (!stop.Succeeded)
            return Failure(operationId, planDigest, target.Intent.Phase, target.Intent.Revision, stop.State, stop.Error,
                "原升级阶段的服务状态无法安全停止。", []);
        HostAuthority? authority = null;
        try
        {
            authority = HostAuthority.ResumeUpgradeForTest(coordinationDirectory, null, operationId, planDigest,
                registry, productVersion, verifyExited);
            return Continue(authority, operationId, planDigest, registry, productVersion, effects,
                coordinationDirectory);
        }
        catch (ContractError error)
        {
            return Failure(operationId, planDigest, target.Intent.Phase, target.Intent.Revision, "unavailable",
                error.Code, OwnerDetail(error), []);
        }
        finally { authority?.Dispose(); }
    }

    private static AuthorityApplyResult Continue(HostAuthority authority, string operationId, string planDigest,
        ContractRegistry registry, string productVersion, IUpgradeEffects effects, string? testDirectory = null)
    {
        var phase = authority.Upgrade?.Phase ?? throw new ContractError("OwnerRecoveryRequired");
        if (phase == "rolled-back")
            return new(1, operationId, planDigest, "rolled-back", "rolled-back", authority.Upgrade!.Revision, "stopped",
                null, "UpgradeRolledBack", "升级已回退到原 payload；原记录保留回退阶段。",
                ImmutableArray<PlanBlocker>.Empty, null);
        if (phase == "rollback-started")
            return ContinueRollback(authority, operationId, planDigest, effects,
                UpgradeEffectResult.Ok("rollback-started"), authority.Upgrade!.TargetPayloadDigest);
        if (phase == "intent-recorded" || phase == "payload-staged")
        {
            var currentIntent = authority.Upgrade!;
            if (phase == "payload-staged" && currentIntent.TargetDirectoryIdentity.Length != 0)
            {
                // The staged identities were already published.
            }
            else
            {
                var staged = effects.StagePayload(currentIntent, out var target);
                if (!staged.Succeeded || target is null)
                    return Rollback(authority, operationId, planDigest, registry, productVersion, effects, staged);
                if (phase == "intent-recorded") authority.BeginUpgradeTargetStaging(currentIntent);
                authority.CompleteUpgradeTargetStaging(target.BinDirectoryIdentity, target.TargetDirectoryIdentity,
                    target.RawManifestDigest, target.FileCount, target.TotalBytes);
                phase = "payload-staged";
            }
            var intent = authority.Upgrade!;
            var configured = effects.ConfigureService(authority.StorePath, intent.TargetPayloadDigest,
                intent.TargetImagePath);
            if (!configured.Succeeded)
                return Rollback(authority, operationId, planDigest, registry, productVersion, effects, configured);
            authority.CompleteUpgradeScmConfiguration(HashHex(intent.TargetImagePath));
            phase = "scm-configured";
        }
        if (phase == "scm-configured")
            authority.PrepareUpgradeHandoff();
        var current = authority.Upgrade!;
        var targetPayload = current.TargetPayloadDigest;
        var originalOperation = authority.ProvisioningIntent.OperationId;
        var storePath = authority.StorePath;
        authority.Dispose();
        var started = effects.StartService();
        if (!started.Succeeded)
            return RollbackStore(storePath, operationId, planDigest, registry, productVersion, effects,
                UpgradeEffectResult.Failed(started.State, started.Error), targetPayload, testDirectory);
        var health = effects.VerifyHealth(originalOperation, targetPayload);
        if (!health.Succeeded)
            return RollbackStore(storePath, operationId, planDigest, registry, productVersion, effects, health,
                targetPayload, testDirectory);
        return new(1, operationId, planDigest, "started", current.Phase, current.Revision, "running", null, null,
            "目标服务已启动并通过受保护清单、SCM 进程和认证查询绑定；提交阶段由服务沿同一条记录完成。",
            ImmutableArray<PlanBlocker>.Empty, null);
    }

    private static AuthorityApplyResult Rollback(HostAuthority authority, string operationId, string planDigest,
        ContractRegistry registry, string productVersion, IUpgradeEffects effects, UpgradeEffectResult failure)
    {
        var storePath = authority.StorePath;
        var targetPayload = authority.Upgrade?.TargetPayloadDigest;
        try
        {
            authority.BeginUpgradeRollback();
            return ContinueRollback(authority, operationId, planDigest, effects, failure, targetPayload);
        }
        finally { authority.Dispose(); }
    }

    private static AuthorityApplyResult RollbackStore(string storePath, string operationId, string planDigest,
        ContractRegistry registry, string productVersion, IUpgradeEffects effects, UpgradeEffectResult failure,
        string targetPayload, string? testDirectory)
    {
        try
        {
            var stop = effects.StopService(targetPayload);
            if (!stop.Succeeded)
                return Failure(operationId, planDigest, "new-started", null, stop.State, stop.Error,
                    "升级失败后目标服务无法停止；回退未开始。", []);
            using var authority = testDirectory is null
                ? HostAuthority.ResumeFixedUpgrade(operationId, planDigest, registry, productVersion, () => { })
                : HostAuthority.ResumeUpgradeForTest(testDirectory, null, operationId, planDigest, registry,
                    productVersion, () => { });
            authority.BeginUpgradeRollback();
            return ContinueRollback(authority, operationId, planDigest, effects, failure, targetPayload);
        }
        catch (ContractError error)
        {
            return Failure(operationId, planDigest, "rollback-started", null, "unavailable", error.Code,
                OwnerDetail(error), []);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return Failure(operationId, planDigest, "rollback-started", null, "unavailable",
                "HostAuthorityUnavailable", "升级回退无法在固定锁内继续（" + error.GetType().Name + "）。", []);
        }
    }

    private static AuthorityApplyResult ContinueRollback(HostAuthority authority, string operationId, string planDigest,
        IUpgradeEffects effects, UpgradeEffectResult failure, string? targetPayload)
    {
        var intent = authority.Upgrade ?? throw new ContractError("OwnerRecoveryRequired");
        var originalOperation = authority.ProvisioningIntent.OperationId;
        authority.RestoreUpgradeManifest();
        if (authority.IsFixedStore() && intent.TargetDirectoryIdentity.Length != 0 && targetPayload is not null)
        {
            var deleted = effects.DeletePayload(authority.StorePath, targetPayload, intent.BinDirectoryIdentity,
                intent.TargetDirectoryIdentity);
            if (!deleted.Succeeded)
                return Failure(operationId, planDigest, "rollback-started", intent.Revision, deleted.State,
                    deleted.Error, "目标 payload 清理未完成；回退保持可恢复。", []);
        }
        var restored = effects.ConfigureService(authority.StorePath, intent.OriginalPayloadDigest,
            intent.OriginalImagePath);
        var originalPayload = intent.OriginalPayloadDigest;
        authority.Dispose();
        if (!restored.Succeeded)
            return Failure(operationId, planDigest, "rollback-started", intent.Revision, restored.State, restored.Error,
                "旧服务配置未能恢复；升级仍停留在回退阶段。", []);
        var started = effects.StartService();
        if (!started.Succeeded)
            return Failure(operationId, planDigest, "rollback-started", intent.Revision, started.State, started.Error,
                "旧服务未能启动；升级仍停留在回退阶段。", []);
        var health = effects.VerifyHealth(originalOperation, originalPayload);
        if (!health.Succeeded)
            return Failure(operationId, planDigest, "rollback-started", intent.Revision, "unavailable", health.Error,
                "旧服务启动后未通过健康绑定；升级仍停留在回退阶段。", []);
        return new(1, operationId, planDigest, "rolled-back", "rolled-back", 8, "stopped", null, "UpgradeRolledBack",
            "升级失败已回退到原 payload 与服务配置；回退完成由旧服务沿同一记录提交。",
            ImmutableArray<PlanBlocker>.Empty, null);
    }

    private static AuthorityApplyResult Observed(string operationId, string planDigest, UpgradeIntent intent,
        string serviceState) => new(1, operationId, planDigest, "observed", intent.Phase, intent.Revision,
        serviceState, null, null, "升级记录已提交；该调用只查询原操作，不重放任何 SCM 或 payload 步骤。",
        ImmutableArray<PlanBlocker>.Empty, null);

    private static string HashHex(string value) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(value)));

    private static string OwnerDetail(ContractError error) => error.Code switch
    {
        "AccessDenied" => "apply/resume 需要已提权的管理员 token；该入口不会自行请求 UAC。",
        "ResourceBusy" => "另一个原写入者仍持有固定协调锁；未取得任何新状态。",
        _ => "原记录、计划摘要、存储或锁身份无法完整核验，或当前副作用未知；按原操作查询处理。",
    };

    private static AuthorityApplyResult Failure(string operationId, string planDigest, string? phase, long? revision,
        string serviceState, string? error, string detail, ImmutableArray<PlanBlocker> blockers) =>
        new(1, operationId, planDigest, "RecoveryRequired", phase, revision, serviceState, null, error, detail,
            blockers.IsDefault ? ImmutableArray<PlanBlocker>.Empty : blockers, null);

    private static AuthorityApplyResult Invalid(string operationId, string planDigest, string detail) =>
        new(1, operationId, planDigest, "invalid-plan", null, null, "unavailable", null, "InvalidRequest", detail,
            ImmutableArray<PlanBlocker>.Empty, null);
}
