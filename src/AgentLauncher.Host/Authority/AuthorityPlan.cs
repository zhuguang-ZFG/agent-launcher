using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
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
    ImmutableArray<PlanBlocker> Blockers);
internal sealed record AuthorityPlanResult(int SchemaVersion, string PlanDigest, AuthorityPlan Plan,
    bool AuthorityReady, bool ExecutionAvailable);

internal static class AuthorityPlanning
{
    internal const string ServiceName = "ChipDeck.Coordinator.v1";
    internal const string AccountName = @"NT SERVICE\ChipDeck.Coordinator.v1";

    internal static AuthorityPlanResult Observe(string action)
    {
        var store = FixedCoordinationStore.ObserveForPlan();
        var service = CoordinatorServiceInspection.Observe();
        var payload = CoordinatorPayloadInspection.Observe();
        string? machineGuid = null;
        string? callerSid = null;
        try
        {
            if (!OperatingSystem.IsWindows()) return Create(action, new(Environment.MachineName, null), null,
                new("unavailable", null, [], null, null, "HostAuthorityUnavailable", "unsupported-platform", null),
                new ServiceObservation("unavailable", "PlatformNotSupported"),
                new PayloadObservation("EvidenceIncomplete", null, null, Path.Combine(AppContext.BaseDirectory, "coordinator-payload"),
                    Path.Combine(AppContext.BaseDirectory, "coordinator-payload", "payload-manifest.json"), "admin-reviewed-digest", 0, 0,
                    "UnsupportedPlatform", "Authority planning requires Windows."));
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var cryptography = machine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography", writable: false);
            machineGuid = cryptography?.GetValue("MachineGuid", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
            using var caller = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
            callerSid = caller.User?.Value;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        return Create(action, new(Environment.MachineName, machineGuid), callerSid, store, service, payload);
    }

    // Pure assembly seam for fixture checks. Production inputs come only from the fixed OS observers above.
    internal static AuthorityPlanResult Create(string action, MachinePlanIdentity machine, string? callerSid,
        FixedCoordinationStore.PlanObservation store, ServiceObservation service, PayloadObservation payload)
    {
        if (action is not ("provision" or "service-upgrade" or "repair" or "decommission"))
            throw new ArgumentException("Unknown authority action.", nameof(action));
        var blockers = ImmutableArray.CreateBuilder<PlanBlocker>();
        if (string.IsNullOrWhiteSpace(machine.MachineName) || !Guid.TryParse(machine.MachineGuid, out _))
            blockers.Add(new("EvidenceIncomplete", "machine", "无法读取机器身份。"));
        if (callerSid is null || !IsAccountSid(callerSid))
            blockers.Add(new("EvidenceIncomplete", "client-policy", "无法核验计划调用者的实际 Windows SID。"));

        var absenceProved = store.State == "absent" && store.ErrorCode is null && store.Path is not null &&
            store.ParentIdentity is not null && store.Anchors.Length > 0 && store.TargetIdentity is null &&
            store.Anchors[^1].IdentityKey == store.ParentIdentity &&
            store.Anchors.All(anchor => !string.IsNullOrEmpty(anchor.IdentityKey) && IsDigest(anchor.SecurityDescriptorDigest));
        if (store.State == "present")
            blockers.Add(new("RecoveryRequired", "coordination-store", "已有目录的原预置记录尚未核验；禁止按空环境接管。"));
        else if (!absenceProved)
            blockers.Add(new(store.ErrorCode ?? "EvidenceIncomplete", "coordination-store", "尚未证明固定目录及物理祖先的预期不存在状态。"));
        var serviceAbsent = service.State == "absent" && service.Error == "Win32:1060" && service.ServiceName == ServiceName;
        if (!serviceAbsent)
            blockers.Add(new(service.State is "stopped" or "running" or "marked-for-delete" ? "RecoveryRequired" : "HostAuthorityUnavailable",
                "scm", "固定服务非空或无法完整观测；不能创建另一份预置身份。"));
        if (payload.State != "Observed" || !IsDigest(payload.PayloadDigest) || !IsDigest(payload.ManifestDigest))
            blockers.Add(new("EvidenceIncomplete", "target-payload", payload.Detail));
        if (action != "provision")
            blockers.Add(new("EvidenceIncomplete", "original-provisioning", "该动作需要沿原 HostAuthority 核验预置身份、版本、claims 和持久阶段；此子步骤尚未交付。"));

        var imagePath = store.Path is not null && IsDigest(payload.PayloadDigest)
            ? "\"" + Path.Combine(store.Path, "bin", payload.PayloadDigest!, "AgentLauncher.Host.exe") + "\" authority serve" : null;
        var policy = new CoordinatorPolicy(ServiceName, AccountName, ServiceSid(ServiceName), 0x10, 3, 2,
            "restricted", "automatic",
            "coordinator-acl-v1", callerSid is not null && IsAccountSid(callerSid) ? [callerSid] : [],
            "admin-reviewed-digest", "static-closure-only", imagePath);
        var plan = new AuthorityPlan(1, action, blockers.Count == 0 ? "reviewable" : "blocked", machine, store, service, payload,
            new(absenceProved && serviceAbsent,
                null, null, null, null), policy, WireJson.Digest(AuthorityJson.Bytes(policy)),
            ["apply: Windows 管理员 token", "apply: 固定目录与 payload 的管理员写权限", "apply: SCM 创建和配置固定服务权限"],
            action == "provision"
                ? ["在固定位置排他新建受保护目录", "在原 HostAuthority 和同一锁内登记预置操作", "部署精确自包含 payload",
                    "配置固定虚拟账户、受限 service SID 和自动启动", "沿原记录交接并核验服务就绪"] : [],
            blockers.ToImmutable());
        return new(1, WireJson.Digest(AuthorityJson.Bytes(plan)), plan, false, false);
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
}
