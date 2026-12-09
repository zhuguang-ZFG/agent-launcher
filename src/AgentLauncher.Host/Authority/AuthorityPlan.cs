using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Serialization;
using AgentLauncher.Host.Protocol;
using Microsoft.Win32;

namespace AgentLauncher.Host.Authority;

internal sealed record PlanBlocker(string Code, string Subject, string Detail);
internal sealed record MachinePlanIdentity(string MachineName, string? MachineGuid);
internal sealed record ProvisioningPrecondition(bool ExpectedAbsent, string? ProvisioningId, long? Revision,
    string? RecordDigest, string? CurrentPayloadDigest);
internal sealed record CoordinatorPolicy(string ServiceName, string AccountName, string ServiceSid,
    uint ExpectedServiceType, uint ExpectedSidType, uint ExpectedStartType, string SidType, string StartType,
    string AclPolicyVersion, ImmutableArray<string> ClientSids,
    string PayloadTrustKind, string PayloadValidation, string? ImagePath);
internal sealed record AuthorityPlan(int SchemaVersion, string Action, string State, MachinePlanIdentity Machine,
    FixedCoordinationStore.PlanObservation CoordinationStore, ServiceObservation Service,
    PayloadObservation TargetPayload, ProvisioningPrecondition Precondition, CoordinatorPolicy Policy,
    string PolicyDigest, ImmutableArray<string> RequiredPermissions, ImmutableArray<string> Changes,
    ImmutableArray<PlanBlocker> Blockers,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AuthorityLifecycleInventory? Lifecycle = null);
internal sealed record AuthorityPlanResult(int SchemaVersion, string PlanDigest, AuthorityPlan Plan,
    bool AuthorityReady, bool ExecutionAvailable);

internal static class AuthorityPlanning
{
    internal const string ServiceName = "ChipDeck.Coordinator.v1";
    internal const string AccountName = @"NT SERVICE\ChipDeck.Coordinator.v1";

    internal static AuthorityPlanResult Observe(string action, ContractRegistry registry, string productVersion)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentException.ThrowIfNullOrWhiteSpace(productVersion);
        var store = FixedCoordinationStore.ObserveForPlan();
        var service = CoordinatorServiceInspection.Observe();
        var payload = CoordinatorPayloadInspection.Observe();
        string? machineGuid = null;
        string? callerSid = null;
        AuthorityLifecycleInventory? lifecycle = null;
        string? lifecycleError = null;
        if (action != "provision")
        {
            try { lifecycle = HostAuthority.ReadFixedLifecycleInventory(registry, productVersion); }
            catch (ContractError error) { lifecycleError = error.Code; }
            catch (Exception error) when (error is not OutOfMemoryException) { lifecycleError = "HostAuthorityUnavailable"; }
        }
        try
        {
            if (!OperatingSystem.IsWindows()) return Create(action, new(Environment.MachineName, null), null,
                new("unavailable", null, [], null, null, "HostAuthorityUnavailable", "unsupported-platform", null),
                new ServiceObservation("unavailable", "PlatformNotSupported"),
                new PayloadObservation("EvidenceIncomplete", null, null, Path.Combine(AppContext.BaseDirectory, "coordinator-payload"),
                    Path.Combine(AppContext.BaseDirectory, "coordinator-payload", "payload-manifest.json"), "admin-reviewed-digest", 0, 0,
                    "UnsupportedPlatform", "Authority planning requires Windows."), lifecycle, lifecycleError);
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var cryptography = machine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography", writable: false);
            machineGuid = cryptography?.GetValue("MachineGuid", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
            using var caller = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
            callerSid = caller.User?.Value;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        return Create(action, new(Environment.MachineName, machineGuid), callerSid, store, service, payload, lifecycle, lifecycleError);
    }

    // Pure assembly seam for fixture checks. Production inputs come only from the fixed OS observers above.
    internal static AuthorityPlanResult Create(string action, MachinePlanIdentity machine, string? callerSid,
        FixedCoordinationStore.PlanObservation store, ServiceObservation service, PayloadObservation payload,
        AuthorityLifecycleInventory? lifecycle = null, string? lifecycleError = null)
    {
        if (action is not ("provision" or "service-upgrade" or "repair" or "decommission"))
            throw new ArgumentException("Unknown authority action.", nameof(action));
        var blockers = ImmutableArray.CreateBuilder<PlanBlocker>();
        if (string.IsNullOrWhiteSpace(machine.MachineName) || !Guid.TryParse(machine.MachineGuid, out _))
            blockers.Add(new("EvidenceIncomplete", "machine", "无法读取机器身份。"));
        if (callerSid is null || !IsAccountSid(callerSid))
            blockers.Add(new("EvidenceIncomplete", "client-policy", "无法核验计划调用者的实际 Windows SID。"));

        var provision = action == "provision";
        var absenceProved = provision && store.State == "absent" && store.ErrorCode is null && store.Path is not null &&
            store.ParentIdentity is not null && store.Anchors.Length > 0 && store.TargetIdentity is null &&
            store.Anchors[^1].IdentityKey == store.ParentIdentity &&
            store.Anchors.All(anchor => !string.IsNullOrEmpty(anchor.IdentityKey) && IsDigest(anchor.SecurityDescriptorDigest));
        var serviceAbsent = provision && service.State == "absent" && service.Error == "Win32:1060" &&
            service.ServiceName == ServiceName;
        if (provision)
        {
            if (store.State == "present")
                blockers.Add(new("RecoveryRequired", "coordination-store", "已有目录的原预置记录尚未核验；禁止按空环境接管。"));
            else if (!absenceProved)
                blockers.Add(new(store.ErrorCode ?? "EvidenceIncomplete", "coordination-store", "尚未证明固定目录及物理祖先的预期不存在状态。"));
            if (!serviceAbsent)
                blockers.Add(new(service.State is "stopped" or "running" or "marked-for-delete" ? "RecoveryRequired" : "HostAuthorityUnavailable",
                    "scm", "固定服务非空或无法完整观测；不能创建另一份预置身份。"));
            if (payload.State != "Observed" || !IsDigest(payload.PayloadDigest) || !IsDigest(payload.ManifestDigest))
                blockers.Add(new("EvidenceIncomplete", "target-payload", payload.Detail));
        }
        else if (lifecycle is null)
        {
            blockers.Add(new(lifecycleError ?? "EvidenceIncomplete", "original-provisioning",
                "无法读取原 HostAuthority 预置记录；退役计划必须只读核对原 provisioningId、authority/epoch、SCM、payload 与 claims。"));
        }
        else
        {
            ValidateLifecycleInventory(action, machine, store, service, payload, lifecycle, blockers);
        }

        var imagePath = provision || action == "service-upgrade"
            ? store.Path is not null && IsDigest(payload.PayloadDigest)
                ? "\"" + Path.Combine(store.Path, "bin", payload.PayloadDigest!, "AgentLauncher.Host.exe") + "\" authority serve"
                : null
            : lifecycle?.ImagePath;
        var policy = new CoordinatorPolicy(
            lifecycle?.ServiceName ?? ServiceName, lifecycle?.AccountName ?? AccountName,
            lifecycle?.ServiceSid ?? ServiceSid(ServiceName), 0x10, 3, 2, "restricted", "automatic",
            "coordinator-acl-v1",
            lifecycle?.ClientSids.ToImmutableArray() ?? (callerSid is not null && IsAccountSid(callerSid) ? [callerSid] : []),
            "admin-reviewed-digest", "static-closure-only", imagePath);
        var plan = new AuthorityPlan(1, action, blockers.Count == 0 ? "reviewable" : "blocked", machine, store, service, payload,
            new(absenceProved && serviceAbsent, lifecycle?.ProvisioningId, lifecycle?.Revision,
                lifecycle?.RecordDigest, lifecycle?.PayloadDigest), policy, WireJson.Digest(AuthorityJson.Bytes(policy)),
            ["apply: Windows 管理员 token", "apply: 固定目录与 payload 的管理员写权限", "apply: SCM 创建和配置固定服务权限"],
            action switch
            {
                "provision" => ["在固定位置排他新建受保护目录", "在原 HostAuthority 和同一锁内登记预置操作", "部署精确自包含 payload",
                    "配置固定虚拟账户、受限 service SID 和自动启动", "沿原记录交接并核验服务就绪"],
                "repair" => ["核对原 OperationId、原计划摘要、原 revision 与持久阶段",
                    "在管理员 token 下沿原记录继续已知安全的 staging/SCM/handoff 阶段",
                    "不新建操作、不重置 claim、不改计划、不清理原 record/roots/claims"],
                "service-upgrade" => ["冻结原 provisioningId、authority/epoch、SCM 配置与旧 payload 清单摘要",
                    "冻结目标 payload、协议/资源记录兼容范围与全部受影响根/claims",
                    "在原记录写入升级 OperationId/requestDigest/阶段并关闭新机器准入",
                    "按原操作排空受影响活动操作，held/unknown 保持受阻",
                    "沿同一锁 handoff；健康失败时恢复旧 payload 与原记录"],
                "decommission" => ["冻结原 authority/epoch、SCM、payload、存储摘要与根登记代次",
                    "只读盘点全部根、执行/资源 claim、备份 pin、安装实例和恢复意图",
                    "逐项确认保留根与未来显式 rebind，禁止删除用户正文或外部工程",
                    "写入退役 intent 并关闭全部新准入", "服务退出后沿同一锁移除 SCM、清理 payload 并提交退役 tombstone"],
                _ => [],
            },
            blockers.ToImmutable(), lifecycle);
        return new(1, WireJson.Digest(AuthorityJson.Bytes(plan)), plan, false, false);
    }

    private static void ValidateLifecycleInventory(string action, MachinePlanIdentity machine,
        FixedCoordinationStore.PlanObservation store, ServiceObservation service, PayloadObservation payload,
        AuthorityLifecycleInventory lifecycle, ImmutableArray<PlanBlocker>.Builder blockers)
    {
        if (lifecycle.SchemaVersion != 1 || !Guid.TryParse(lifecycle.MachineGuid, out _) ||
            !Guid.TryParse(lifecycle.ProvisioningId, out _) || !Guid.TryParse(lifecycle.OperationId, out _) ||
            !Guid.TryParse(lifecycle.AuthorityId, out _) || !Guid.TryParse(lifecycle.AuthorityEpoch, out _) ||
            !IsDigest(lifecycle.PlanDigest) || !IsDigest(lifecycle.RequestDigest) || !IsDigest(lifecycle.RecordDigest))
            blockers.Add(new("EvidenceIncomplete", "original-provisioning", "原预置记录字段不完整或不可解析。"));
        if (lifecycle.MachineName != machine.MachineName || lifecycle.MachineGuid != machine.MachineGuid)
            blockers.Add(new("OwnerIdentityMismatch", "machine", "原预置记录绑定了另一台机器。"));
        if (store.State != "present" || store.TargetIdentity is null || store.TargetIdentity != lifecycle.StoreIdentity)
            blockers.Add(new("RecoveryRequired", "coordination-store", "固定目录缺失或物理身份与原预置记录不一致。"));
        if (service.State is not ("running" or "stopped") || service.ServiceName != lifecycle.ServiceName)
            blockers.Add(new("RecoveryRequired", "scm", "固定服务状态或名称与原预置记录不一致。"));
        if (lifecycle.ServiceName != ServiceName || lifecycle.AccountName != AccountName ||
            lifecycle.ServiceSid != AuthorityPlanning.ServiceSid(ServiceName))
            blockers.Add(new("OwnerIdentityMismatch", "service-policy", "原预置记录绑定了另一份固定服务策略。"));
        var provisioned = lifecycle.Phase == "provisioned" && IsDigest(lifecycle.PayloadDigest) &&
            IsDigest(lifecycle.ServiceConfigurationDigest);
        if (action is "service-upgrade" or "decommission" && !provisioned)
            blockers.Add(new("RecoveryRequired", "original-provisioning", "原预置记录尚未到达 provisioned 回执阶段。"));
        if (action == "repair")
        {
            if (lifecycle.Phase is not ("intent-recorded" or "payload-staging-intent" or "payload-staged" or
                "scm-create-intent" or "service-configured"))
                blockers.Add(new("RecoveryRequired", "original-provisioning",
                    "原记录阶段不在已知安全恢复集合内；repair 不能越过 handoff 后的服务所有权。"));
            if (service.State == "running")
                blockers.Add(new("RecoveryRequired", "scm-writer",
                    "固定服务仍在运行；管理员 repair 不得与活服务竞争原记录写者。"));
            return;
        }
        if (action == "service-upgrade")
        {
            if (payload.State != "Observed" || !IsDigest(payload.PayloadDigest) || !IsDigest(payload.ManifestDigest))
                blockers.Add(new("EvidenceIncomplete", "target-payload", payload.Detail));
            else if (payload.PayloadDigest == lifecycle.PayloadDigest)
                blockers.Add(new("EvidenceIncomplete", "target-payload", "目标 payload 与原 payload 摘要相同，不构成升级计划。"));
            else if (payload.ProtocolVersion != lifecycle.ProtocolVersion ||
                payload.ResourceNamespaceVersion != lifecycle.ResourceNamespaceVersion)
                blockers.Add(new("EvidenceIncomplete", "protocol-compatibility",
                    "目标 payload 的协议或资源命名空间版本与原 HostAuthority 记录不兼容。"));
            if (lifecycle.ImagePath is null || !SameImagePath(service.ImagePath, lifecycle.ImagePath))
                blockers.Add(new("RecoveryRequired", "scm", "固定服务的实际映像路径与原记录不一致；不能作为升级回退基线。"));
            foreach (var claim in lifecycle.Claims)
            {
                if (claim.State is "released" or "exited" or "stopped" or "expired" or "completed" or "cancelled") continue;
                blockers.Add(new(claim.State is "held" or "running" ? "ClaimHeld" : "ClaimUnknown",
                    claim.Kind + ":" + claim.Id, "升级 handoff 前必须排空或取得该 claim 的原操作终态。"));
            }
            if (lifecycle.RootAdmissionStarted)
                blockers.Add(new("RecoveryRequired", "root-admission", "根准入已开始；升级前必须按原阶段完成准入关闭或恢复。"));
            if (lifecycle.RootRecoveryOperationId is not null)
                blockers.Add(new("RecoveryRequired", "root-recovery", "仍有 RootRecoveryIntent；升级不能越过原恢复操作。"));
            return;
        }
        if (action != "decommission")
        {
            blockers.Add(new("EvidenceIncomplete", "original-provisioning", "该动作需要独立的修复事务实现；不得复用退役或预置路径。"));
            return;
        }
        if (lifecycle.Roots.Length > 0)
            blockers.Add(new("OwnerBusy", "roots", "仍有 RootOwner 登记；必须先逐项保留并标记未来显式 rebind。"));
        foreach (var claim in lifecycle.Claims)
        {
            if (claim.State is "released" or "exited" or "stopped" or "expired" or "completed" or "cancelled") continue;
            blockers.Add(new(claim.State is "held" or "running" ? "ClaimHeld" : "ClaimUnknown",
                claim.Kind + ":" + claim.Id, "退役 apply 前必须取得该 claim 的终态或原操作回执。"));
        }
        if (lifecycle.LegacyAttemptIds.Length > 0)
            blockers.Add(new("ClaimUnknown", "legacy-attempts", "仍有历史准入尝试记录；退役前必须核对原操作终态。"));
        if (lifecycle.RootAdmissionStarted)
            blockers.Add(new("RecoveryRequired", "root-admission", "根准入已开始；退役前必须先完成原准入或恢复。"));
        if (lifecycle.RootRecoveryOperationId is not null)
            blockers.Add(new("RecoveryRequired", "root-recovery", "仍有 RootRecoveryIntent；退役不能越过原恢复操作。"));
        foreach (var install in lifecycle.ProductInstalls)
        {
            if (install.InstallState == "committed") continue;
            blockers.Add(new(install.InstallState is "active" or "pending" ? "OwnerBusy" : "ClaimUnknown",
                "install:" + install.InstallId,
                "安装登记仍为 " + install.InstallState + "；退役前必须完成原安装/卸载操作并撤销登记。"));
        }
        foreach (var pin in lifecycle.RetentionPins)
            blockers.Add(new("ClaimHeld", "retention-pin:" + pin.Id,
                "仍有未决 RetentionPin；必须先核对其依赖终态并按释放条件结算。"));
    }

    internal static string ServiceSid(string name)
    {
        // Windows service SID: SHA-1 of the uppercase UTF-16 service name, as five little-endian DWORDs.
        var hash = SHA1.HashData(Encoding.Unicode.GetBytes(name.ToUpperInvariant()));
        return "S-1-5-80-" + string.Join("-", Enumerable.Range(0, 5).Select(index =>
            System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(hash.AsSpan(index * 4, 4)).ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }

    private static bool IsAccountSid(string value)
    {
        try { _ = new SecurityIdentifier(value); return true; }
        catch (ArgumentException) { return false; }
    }

    private static bool IsDigest(string? value) => value is { Length: 64 } && value.All(character =>
        character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool SameImagePath(string? actual, string expected)
    {
        var actualPath = ImagePathArgument(actual);
        var expectedPath = ImagePathArgument(expected);
        if (actualPath is null || expectedPath is null) return false;
        try
        {
            return Path.IsPathFullyQualified(actualPath) &&
                string.Equals(Path.GetFullPath(actualPath), Path.GetFullPath(expectedPath), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static string? ImagePathArgument(string? value)
    {
        if (value is null) return null;
        var text = value.Trim();
        if (text.Length == 0) return null;
        if (text[0] == '"')
        {
            var end = text.IndexOf('"', 1);
            return end <= 1 ? null : text[1..end];
        }
        var space = text.IndexOf(' ');
        return space < 0 ? text : text[..space];
    }
}
