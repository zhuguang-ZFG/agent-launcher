using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Authority;

internal sealed record CoordinatorServiceStartResult(string State, string? Error, uint? NativeError,
    bool StartAttempted, bool AuthorityReady = false, bool ExecutionAvailable = false);

// Owns the original created SCM object and staged payload across helper lock
// release. Starting is a single attempt; readiness belongs to the service proof
// and original authority receipt, never to StartService's return value.
internal sealed class CoordinatorServiceStartLease : IDisposable
{
    private readonly object sync = new();
    private readonly CoordinatorServiceRegistrationProof registration;
    private readonly IDisposable payload;
    private readonly Action verifyHandoff;
    private readonly Action verifyPayload;
    private bool consumed;
    private bool starting;
    private bool disposed;

    private CoordinatorServiceStartLease(CoordinatorServiceRegistrationProof registration, IDisposable payload,
        Action verifyHandoff, Action verifyPayload, bool native)
    {
        this.registration = registration;
        this.payload = payload;
        this.verifyHandoff = verifyHandoff;
        this.verifyPayload = verifyPayload;
        IsNative = native;
    }

    internal bool IsNative { get; }

    internal static CoordinatorServiceStartLease RetainForHandoff(MachineProvisioningIntent intent,
        ContractRegistry registry, string productVersion, CoordinatorServiceRegistrationProof registration,
        ProvisioningPayloadStageProof payload)
    {
        ArgumentNullException.ThrowIfNull(intent);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentException.ThrowIfNullOrWhiteSpace(productVersion);
        if (!registration.IsNative || !payload.IsNative || intent is not
            { SchemaVersion: 2, Phase: "handoff-pending", Revision: 6, HandoffNonce: not null, PayloadStage: not null } ||
            intent.PayloadStage != payload.Receipt || intent.ServiceConfigurationDigest != registration.ConfigurationDigest ||
            intent.PayloadStage.PayloadDigest != registration.PayloadDigest ||
            intent.ProvisionerProcess != NativeIdentity.Current()) throw Recovery();
        registration.VerifyStillValid();
        payload.VerifyStillValid();
        var frozenBytes = WireJson.Canonicalize(AuthorityJson.Bytes(intent));
        var original = AuthorityJson.Read<MachineProvisioningIntent>(frozenBytes);
        return new(registration, payload, () =>
        {
            using var administrator = ProvisioningAdministratorProof.Capture();
            if (NativeIdentity.Current() != original.ProvisionerProcess) throw Recovery();
            var current = HostAuthority.InspectFixedProvisioning(registry, productVersion, original.OperationId);
            if (!WireJson.Canonicalize(AuthorityJson.Bytes(current)).AsSpan().SequenceEqual(frozenBytes)) throw Recovery();
            administrator.VerifyStillValid();
        }, payload.VerifyStillValid, true);
    }

    // Fixture lifecycle only: a fake registration cannot obtain native custody
    // or reach the fixed production handoff path.
    internal static CoordinatorServiceStartLease CreateForTest(CoordinatorServiceRegistrationProof registration,
        IDisposable payload, Action verifyHandoff, Action verifyPayload)
    {
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(verifyHandoff);
        ArgumentNullException.ThrowIfNull(verifyPayload);
        if (registration.IsNative) throw Recovery();
        return new(registration, payload, verifyHandoff, verifyPayload, false);
    }

    internal CoordinatorServiceStartResult Start()
    {
        lock (sync)
        {
            if (disposed || consumed) throw Recovery();
            // Refusal, exceptions and uncertain SCM results consume this lease.
            // A later recovery must query the original persisted operation.
            consumed = true;
            verifyHandoff();
            verifyPayload();
            starting = true;
            try { return registration.StartCreatedServiceOnce(this); }
            finally { starting = false; }
        }
    }

    internal void VerifyStartupCustody(CoordinatorServiceRegistrationProof candidate)
    {
        lock (sync)
        {
            if (disposed || !starting || !ReferenceEquals(candidate, registration)) throw Recovery();
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            try { registration.Dispose(); }
            finally { payload.Dispose(); }
        }
    }

    private static ContractError Recovery() => new("OwnerRecoveryRequired",
        "The original fixed service handoff and retained startup custody are required.");
}
