using System.Text.Json.Serialization;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Host.Transport;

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

// Store discovery only: the caller learns the tuple and the exact owning Host process.
// Receipts intentionally stay out of this type and come from the authenticated pipe.
internal sealed record RootDrainTarget(RootOwnerBinding Owner, string WorkspaceClaimId,
    HostAuthorityDescriptor Descriptor, ProcessEvidence Process);

internal static class RootDrainStatus
{
    internal static RootDrainStatusResult Observe(string operationId, string? coordinationDirectory,
        ContractRegistry registry, string productVersion)
    {
        if (!OperatingSystem.IsWindows())
            return Unavailable(operationId, "PlatformNotSupported");
        if (string.IsNullOrWhiteSpace(coordinationDirectory))
            return Unavailable(operationId, "CoordinationStoreRequired");
        return ObserveAtHost(coordinationDirectory, operationId, registry, productVersion);
    }

    // Isolated native-test seam; no fixed-store read and no direct receipt read.
    internal static RootDrainStatusResult ObserveAt(string coordinationDirectory, string operationId,
        ContractRegistry registry, string productVersion) =>
        ObserveAtHost(coordinationDirectory, operationId, registry, productVersion);

    internal static RootDrainStatusResult ObserveAtHost(string coordinationDirectory, string operationId,
        ContractRegistry registry, string productVersion)
    {
        try
        {
            var target = HostAuthority.ReadRootDrainTarget(coordinationDirectory, registry, productVersion, operationId);
            var queryDescriptor = target.Descriptor with
            {
                Endpoint = AuthorityPipeServer.QueryEndpoint(target.Descriptor.Endpoint),
            };
            return AuthorityPipeClient.QueryRootStatusAsync(queryDescriptor, target.Process, target.Owner,
                target.WorkspaceClaimId, operationId, TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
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
        catch (Exception error) when (error is IOException or TimeoutException or UnauthorizedAccessException or
            System.ComponentModel.Win32Exception or OperationCanceledException or ObjectDisposedException)
        {
            return Unavailable(operationId, "HostAuthorityUnavailable");
        }
    }

    private static RootDrainStatusResult Unavailable(string operationId, string error) =>
        new(1, operationId, "unavailable", null, null, null, null, error);
}
