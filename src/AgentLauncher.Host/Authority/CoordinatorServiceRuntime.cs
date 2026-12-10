using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Authority;

internal static class CoordinatorServiceRuntime
{
    internal static int Run(string productVersion) => CoordinatorServiceDispatcher.Run(cancellationToken =>
        Activate(productVersion, cancellationToken), retained => ((HostAuthority)retained).VerifyFixedCoordinatorService());

    private static IDisposable Activate(string productVersion, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CoordinatorServiceProcessProof? proof = null;
        HostAuthority? authority = null;
        try
        {
            proof = CoordinatorServiceProcessProof.ObserveServiceSelf();
            cancellationToken.ThrowIfCancellationRequested();
            var registry = ContractRegistry.LoadEmbedded();
            authority = HostAuthority.AcquireFixedCoordinatorServiceHandoff(registry, productVersion, proof,
                out var needsCompletion);
            proof = null; // The original authority now retains the sealed native proof.
            cancellationToken.ThrowIfCancellationRequested();
            if (needsCompletion) authority.CompleteFixedCoordinatorServiceHandoff();
            cancellationToken.ThrowIfCancellationRequested();
            authority.AdvanceFixedUpgradeFromService();
            cancellationToken.ThrowIfCancellationRequested();
            authority.EnsureFixedProvisioningQueryServer();
            cancellationToken.ThrowIfCancellationRequested();
            authority.CompleteFixedUpgrade();
            cancellationToken.ThrowIfCancellationRequested();
            var retained = authority;
            authority = null;
            return retained;
        }
        catch (ContractError) when (cancellationToken.IsCancellationRequested)
        {
            // SCM STOP_PENDING makes an in-flight running-process proof fail.
            // Treat that ordinary stop as cancellation; cleanup still runs below.
            throw new OperationCanceledException(cancellationToken);
        }
        finally
        {
            authority?.Dispose();
            proof?.Dispose();
        }
    }
}
