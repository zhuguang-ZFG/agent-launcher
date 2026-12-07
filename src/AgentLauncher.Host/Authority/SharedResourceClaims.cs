using AgentLauncher.Core;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Authority;

internal sealed record SharedResourceClaim(
    string ClaimId, string HostAuthorityId, string AuthorityEpoch, string ResourceKind, string ResourceIdentity,
    string RootId, string RestoreGeneration, string OperationId, string OwnerSid, long FencingToken, string ClaimClass, string State)
{
    internal bool BelongsTo(RootOwnerBinding owner, string operationId) =>
        RootId == owner.RootId && RestoreGeneration == owner.RestoreGeneration && OwnerSid == owner.UserSid && OperationId == operationId;
}

// Resolved Host topology, never a client-supplied or display identity.
internal sealed record DeviceClaimIdentity(string DeviceIdentity, string DutId, long DeviceGeneration, long DutGeneration);
internal sealed record DeviceTopologyClaim(string RootId, string OperationId, DeviceClaimIdentity[] Endpoints);
internal sealed record DeviceSubmission(string OperationId, DeviceClaimIdentity Endpoint,
    string DeviceClaimId, long DeviceFencingToken, string DutClaimId, long DutFencingToken);

internal static class SharedResourceClaims
{
    private const string Slot = "agent-slot";
    private const string Project = "project";
    private const string Device = "device";
    private const string Dut = "dut";
    private const long MaximumToken = 9_007_199_254_740_991;

    internal static bool ValidGenerations(DeviceClaimIdentity endpoint) =>
        endpoint.DeviceGeneration is >= 0 and <= MaximumToken && endpoint.DutGeneration is >= 0 and <= MaximumToken;

    internal static SharedResourceClaim[] Plan(SharedResourceClaim[] current, RootOwnerBinding owner, string operationId,
        bool agentSlot, string? projectIdentity, IReadOnlyList<DeviceClaimIdentity>? devices, out DeviceClaimIdentity[] endpoints)
    {
        if (!Guid.TryParseExact(operationId, "D", out var id) || id == Guid.Empty || id.ToString("D") != operationId ||
            (!agentSlot && projectIdentity is null && (devices is null || devices.Count == 0))) throw new ContractError("InvalidInput");
        var requested = new HashSet<(string Kind, string Identity)>();
        if (agentSlot) requested.Add((Slot, "machine"));
        if (projectIdentity is not null) requested.Add((Project, projectIdentity));
        endpoints = [];
        if (devices is not null)
        {
            if (devices.Count > 16) throw new ContractError("InvalidInput");
            var topology = new Dictionary<string, DeviceClaimIdentity>(StringComparer.Ordinal);
            var generations = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var device in devices)
            {
                if (device is null || string.IsNullOrWhiteSpace(device.DeviceIdentity) || device.DeviceIdentity.Length > 512 ||
                    device.DeviceIdentity.Trim() != device.DeviceIdentity || !Guid.TryParseExact(device.DutId, "D", out var dut) ||
                    dut == Guid.Empty || dut.ToString("D") != device.DutId || !ValidGenerations(device)) throw new ContractError("InvalidInput");
                if (topology.TryGetValue(device.DeviceIdentity, out var previous) && previous != device ||
                    generations.TryGetValue(device.DutId, out var generation) && generation != device.DutGeneration)
                    throw new ContractError("InvalidInput");
                topology[device.DeviceIdentity] = device;
                generations[device.DutId] = device.DutGeneration;
                requested.Add((Device, device.DeviceIdentity));
                requested.Add((Dut, device.DutId));
            }
            if (topology.Count != 0)
                endpoints = topology.Values.OrderBy(endpoint => endpoint.DeviceIdentity, StringComparer.Ordinal).ToArray();
        }

        var matched = 0;
        var slots = 0;
        var conflict = false;
        foreach (var claim in current)
        {
            if (claim.BelongsTo(owner, operationId))
            {
                if (!requested.Contains((claim.ResourceKind, claim.ResourceIdentity))) throw new ContractError("OperationConflict");
                matched++;
            }
            if (claim.State == "released") continue;
            if (claim.ResourceKind == Slot) slots++;
            else if (requested.Contains((claim.ResourceKind, claim.ResourceIdentity))) conflict = true;
        }

        if (matched > 0)
        {
            if (matched != requested.Count) throw new ContractError("OperationConflict");
            return current;
        }
        if ((agentSlot && slots >= ResourcePolicy.MaxConcurrentAgents) || conflict) throw new ContractError("ResourceBusy");
        var token = current.Length == 0 ? 0 : current[^1].FencingToken;
        if (token > MaximumToken - requested.Count) throw HostAuthority.Recovery();
        var next = new SharedResourceClaim[current.Length + requested.Count];
        current.CopyTo(next, 0);
        var index = current.Length;
        foreach (var resource in requested.OrderBy(resource => resource.Kind, StringComparer.Ordinal).ThenBy(resource => resource.Identity, StringComparer.Ordinal))
            next[index++] = Claim(resource.Kind, resource.Identity);
        return next;

        SharedResourceClaim Claim(string kind, string identity) => new(Guid.NewGuid().ToString("D"), owner.HostAuthorityId,
            owner.AuthorityEpoch, kind, identity, owner.RootId, owner.RestoreGeneration, operationId, owner.UserSid, ++token,
            "resource-reservation", "held");
    }
}
