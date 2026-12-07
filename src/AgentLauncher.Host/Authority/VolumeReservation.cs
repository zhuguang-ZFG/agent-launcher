using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Authority;

internal sealed record VolumeReservation(
    string Id, string RootId, string RestoreGeneration, string OperationId, string HostAuthorityId, string AuthorityEpoch,
    string VolumeIdentity, string Purpose, long EstimatedBytes, long MaxBytes, long ConsumedBytes, DateTimeOffset ExpiresAt, string State)
{
    internal const long MaximumBytes = 9_007_199_254_740_991;

    internal bool BelongsTo(RootOwnerBinding binding, string operationId) =>
        RootId == binding.RootId && RestoreGeneration == binding.RestoreGeneration && OperationId == operationId;
}

internal readonly record struct VolumeAdmissionPolicy(ulong LowWaterBytes, ulong ControlReserveBytes)
{
    internal void RequireCapacity(ulong freeBytes, ReadOnlySpan<VolumeReservation> reservations, string volumeIdentity, long requestedBytes)
    {
        Subtract(LowWaterBytes);
        Subtract(ControlReserveBytes);
        foreach (var reservation in reservations)
        {
            // Expiration is not positive evidence that a producer stopped writing.
            if (reservation.VolumeIdentity == volumeIdentity && reservation.State != "released")
                Subtract((ulong)(reservation.MaxBytes - reservation.ConsumedBytes));
        }
        Subtract((ulong)requestedBytes);

        void Subtract(ulong bytes)
        {
            if (bytes > freeBytes) throw new ContractError("StorageCapacityExceeded");
            freeBytes -= bytes;
        }
    }
}
