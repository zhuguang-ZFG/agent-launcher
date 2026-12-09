using System.Text.Json.Serialization;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Authority;

// The bounded projection a surviving app may read after the writer pipe is gone.
// It proves the record's operation/claim and carries durable child/writer receipts;
// it is not a claim that sessions or the root completed their settlement.
internal sealed record RootDrainStatusResult(int SchemaVersion, string OperationId, string State, string? DrainState,
    string? WorkspaceClaimId, RootChildStop? ChildStop, RootWriterStop? WriterStop, string? Error)
{
    [JsonIgnore]
    internal int ExitCode => State == "found" ? 0 : 4;
}

internal static class RootDrainStatus
{
    internal static RootDrainStatusResult Observe(string operationId, ContractRegistry registry, string productVersion)
    {
        if (!OperatingSystem.IsWindows())
            return new(1, operationId, "unavailable", null, null, null, null, "PlatformNotSupported");
        var store = FixedCoordinationStore.ObserveForPlan();
        if (store.State != "present" || store.ErrorCode is not null || store.Path is null)
            return new(1, operationId, "unavailable", null, null, null, null, store.ErrorCode ?? "HostAuthorityUnavailable");
        return ObserveAt(store.Path, operationId, registry, productVersion);
    }

    // Isolated native-test seam. Production callers use the fixed store above.
    internal static RootDrainStatusResult ObserveAt(string coordinationDirectory, string operationId,
        ContractRegistry registry, string productVersion)
    {
        try
        {
            var intent = HostAuthority.InspectRootDrainOperation(coordinationDirectory, registry, productVersion, operationId);
            return new(1, operationId, "found", intent.State, intent.WorkspaceClaimId, intent.ChildStop, intent.WriterStop, null);
        }
        catch (ContractError error)
        {
            var state = error.Code switch
            {
                "OperationConflict" => "absent",
                "OwnerRecoveryRequired" => "recovery-required",
                _ => "unavailable",
            };
            return new(1, operationId, state, null, null, null, null, error.Code);
        }
    }
}
