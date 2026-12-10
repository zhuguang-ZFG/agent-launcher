using System.Text.Json;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Authority;

internal sealed record RootClaimArguments(string OperationId, string Root);

// DiscoveryRecordDigest is the pre-claim service record snapshot used to prove
// readiness; the claim itself advances the service record, so it is not the
// digest of the post-claim record.
internal sealed record RootClaimResult(int SchemaVersion, string State, string OperationId,
    OwnerDescriptor Owner, RootOwnerBinding Binding, string DiscoveryRecordDigest, bool AuthorityReady,
    bool ExecutionAvailable);

// Bounded refusal: only the exact contract code crosses the process boundary.
internal sealed record RootClaimRefusal(int SchemaVersion, string State, string OperationId, string Error);

internal readonly record struct RootClaimOutcome(int ExitCode, string Json);

// User-facing root claim. Options, the canonical operation ID and the existing
// absolute root are checked before discovery or any root write. A ready
// discovery is then handed to the authenticated coordinator client, which
// persists the service-owned binding before it publishes the local owner files.
// This type never writes the coordination record and adds no retry or fallback.
internal static class AuthorityRootClaim
{
    private static readonly TimeSpan AdmissionTimeout = TimeSpan.FromSeconds(2);

    internal static bool TryParse(IReadOnlyList<string> arguments, out RootClaimArguments? parsed, out string error)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        parsed = null;
        error = "";
        string? operationId = null, root = null;
        var acceptRoot = false;
        for (var index = 0; index < arguments.Count; index++)
        {
            switch (arguments[index])
            {
                case "--operation-id" when operationId is null && index + 1 < arguments.Count:
                    operationId = arguments[++index];
                    break;
                case "--root" when root is null && index + 1 < arguments.Count:
                    root = arguments[++index];
                    break;
                case "--accept-root" when !acceptRoot:
                    acceptRoot = true;
                    break;
                default:
                    error = "未知、重复或缺少取值的选项：" + arguments[index];
                    return false;
            }
        }
        if (!acceptRoot)
        {
            error = "claim-root 需要显式 --accept-root，确认仅以当前用户认领该根目录。";
            return false;
        }
        if (!AuthorityApply.IsCanonicalOperationId(operationId))
        {
            error = "操作 ID 必须是非空、小写的标准 UUID。";
            return false;
        }
        if (root is null)
        {
            error = "claim-root 需要 --root <已存在的绝对目录>。";
            return false;
        }
        if (!Path.IsPathFullyQualified(root))
        {
            error = "根目录必须是绝对路径。";
            return false;
        }
        if (!Directory.Exists(root))
        {
            error = "根目录必须已存在且为目录；claim-root 不会创建根目录。";
            return false;
        }
        parsed = new(operationId!, Path.GetFullPath(root));
        return true;
    }

    // Discovery is passed in only after AuthorityDiscovery.Observe has verified
    // the fixed service. A merely provisioned state is not enough: readiness and
    // the connectable descriptor must be present, otherwise the discovery JSON
    // is returned unchanged and the root stays untouched.
    internal static RootClaimOutcome Claim(RootClaimArguments arguments, AuthorityDiscoveryResult discovery,
        ContractRegistry registry, string productVersion)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(discovery);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentException.ThrowIfNullOrWhiteSpace(productVersion);
        if (discovery.State != "provisioned" || !discovery.AuthorityReady ||
            discovery.OperationId != arguments.OperationId ||
            discovery.Authority is not { } authority || discovery.Server is not { } server ||
            discovery.RecordDigest is not { } recordDigest)
            return new(4, JsonSerializer.Serialize(discovery, AuthorityJson.Options));
        try
        {
            using var owner = new CoordinatorClient(authority, server, registry, productVersion, AdmissionTimeout)
                .ClaimRootAsync(arguments.Root).GetAwaiter().GetResult();
            owner.VerifyPublished();
            // Serialize under the open owner, then dispose without another read.
            var json = JsonSerializer.Serialize(new RootClaimResult(1, "claimed", arguments.OperationId,
                owner.Descriptor, owner.Binding, recordDigest, true, false), AuthorityJson.Options);
            return new(0, json);
        }
        catch (ContractError error)
        {
            return new(4, JsonSerializer.Serialize(
                new RootClaimRefusal(1, "refused", arguments.OperationId, error.Code), AuthorityJson.Options));
        }
    }
}
