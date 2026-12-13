using System.Text.Json;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Processes;

internal sealed record HostStartArguments(string OperationId, string Root, string Node, string NodeDigest,
    string RuntimePath, string ManifestDigest, string? CredentialId, string? CredentialProvider, int? CredentialBindingRevision);

/// <summary>
/// Production `start` verb: validates the caller-supplied product inputs, refuses
/// execution until the fixed coordination store verifies, then holds one bound
/// workspace (HostSessionRuntime) for the lifetime of this process. The coordination
/// directory is never caller-supplied; it always resolves to the fixed store path.
/// </summary>
internal static class HostStart
{
    internal static bool TryParse(IReadOnlyList<string> arguments, out HostStartArguments? parsed, out string error)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        parsed = null;
        error = "";
        string? operationId = null, root = null, node = null, nodeDigest = null, runtime = null, manifestDigest = null;
        string? credentialId = null, credentialProvider = null, credentialRevisionRaw = null;
        var failure = "";
        for (var index = 0; index < arguments.Count; index++)
        {
            var option = arguments[index];
            string? value = null;
            var known = option is "--operation-id" or "--root" or "--node" or "--node-digest" or "--runtime" or "--manifest-digest"
                or "--credential-id" or "--credential-provider" or "--credential-revision";
            if (known && index + 1 < arguments.Count) value = arguments[++index];
            else if (known) failure = $"{option} 缺少取值。";
            switch (option)
            {
                case "--operation-id" when operationId is null: operationId = value; break;
                case "--root" when root is null: root = value; break;
                case "--node" when node is null: node = value; break;
                case "--node-digest" when nodeDigest is null: nodeDigest = value; break;
                case "--runtime" when runtime is null: runtime = value; break;
                case "--manifest-digest" when manifestDigest is null: manifestDigest = value; break;
                case "--credential-id" when credentialId is null: credentialId = value; break;
                case "--credential-provider" when credentialProvider is null: credentialProvider = value; break;
                case "--credential-revision" when credentialRevisionRaw is null: credentialRevisionRaw = value; break;
                default: failure = $"未知、重复或缺少取值的选项：{option}。"; break;
            }
            if (failure.Length > 0) { error = failure; return false; }
        }
        if (!AuthorityApply.IsCanonicalOperationId(operationId))
        { error = "--operation-id 必须是非空、小写的标准 UUID。"; return false; }
        if (root is null || !Path.IsPathFullyQualified(root) || !Directory.Exists(root))
        { error = "--root 必须是已存在的绝对目录。"; return false; }
        if (node is null || !Path.IsPathFullyQualified(node) || !File.Exists(node))
        { error = "--node 必须是已存在的文件绝对路径。"; return false; }
        if (!AuthorityApply.IsSha256(nodeDigest))
        { error = "--node-digest 必须是 64 位小写 SHA-256。"; return false; }
        if (runtime is null || !Path.IsPathFullyQualified(runtime) || !Directory.Exists(runtime))
        { error = "--runtime 必须是已存在的绝对目录。"; return false; }
        if (!AuthorityApply.IsSha256(manifestDigest))
        { error = "--manifest-digest 必须是 64 位小写 SHA-256。"; return false; }
        int? credentialBindingRevision = null;
        if (credentialId is not null || credentialProvider is not null || credentialRevisionRaw is not null)
        {
            if (credentialId is null || credentialProvider is null || credentialRevisionRaw is null)
            { error = "--credential-id/--credential-provider/--credential-revision 必须同时提供。"; return false; }
            if (!AuthorityApply.IsCanonicalOperationId(credentialId))
            { error = "--credential-id 必须是非空、小写的标准 UUID。"; return false; }
            if (credentialProvider.Length is < 1 or > 1024)
            { error = "--credential-provider 长度须为 1..1024。"; return false; }
            if (credentialRevisionRaw.Any(character => !char.IsDigit(character)) ||
                !int.TryParse(credentialRevisionRaw, out var parsedRevision) || parsedRevision < 1)
            { error = "--credential-revision 必须是正整数。"; return false; }
            credentialBindingRevision = parsedRevision;
        }
        parsed = new(operationId!, Path.GetFullPath(root), Path.GetFullPath(node), nodeDigest!,
            Path.GetFullPath(runtime), manifestDigest!, credentialId, credentialProvider, credentialBindingRevision);
        return true;
    }

    private static int RefuseAtGate(FixedCoordinationStore.Diagnostic store)
    {
        Console.Error.WriteLine($"{store.Error}: The fixed machine coordination store is unavailable ({store.Detail}); execution cannot start.");
        return 4;
    }

    internal static int Run(IReadOnlyList<string> arguments, string productVersion)
    {
        // Bare `start` keeps the legacy launch-refusal contract (exit 4 at the
        // gate); binding requires the full product argument set below.
        if (arguments.Count == 0)
        {
            var bareStore = FixedCoordinationStore.Diagnose();
            if (bareStore.Error is not null) return RefuseAtGate(bareStore);
            Console.Error.WriteLine("--operation-id 必须是非空、小写的标准 UUID。");
            return 2;
        }
        if (!TryParse(arguments, out var parsed, out var error))
        {
            Console.Error.WriteLine(error);
            return 2;
        }
        var store = FixedCoordinationStore.Diagnose();
        if (store.Error is not null) return RefuseAtGate(store);
        try
        {
            using var runtime = HostSessionRuntime.StartNewRootAsync(FixedCoordinationStore.ResolvePath(),
                parsed!.Root, parsed.OperationId, parsed.Node, parsed.NodeDigest, parsed.RuntimePath,
                parsed.ManifestDigest, ContractRegistry.LoadEmbedded(), productVersion,
                credentialBinding: parsed.CredentialId is null ? null :
                    new HostCredentialBinding(parsed.CredentialId, parsed.CredentialProvider!, parsed.CredentialBindingRevision!.Value))
                .GetAwaiter().GetResult();
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                state = "started",
                operationId = parsed.OperationId,
                root = parsed.Root,
                claimId = runtime.Claim.ClaimId,
            }, AuthorityJson.Options));
            var stop = new ManualResetEventSlim();
            ConsoleCancelEventHandler handler = (_, cancel) => { cancel.Cancel = true; stop.Set(); };
            Console.CancelKeyPress += handler;
            try { stop.Wait(); }
            finally { Console.CancelKeyPress -= handler; stop.Dispose(); }
            return 0;
        }
        catch (ContractError contract)
        {
            Console.Error.WriteLine($"{contract.Code}: {contract.Message}");
            return 4;
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            Console.Error.WriteLine($"HostAuthorityUnavailable: {failure.GetType().Name}");
            return 4;
        }
    }
}
