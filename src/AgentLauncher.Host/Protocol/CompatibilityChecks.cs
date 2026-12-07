using System.Collections.Immutable;
using System.Text.Json;

namespace AgentLauncher.Host.Protocol;

public static class CompatibilityChecks
{
    public static BootstrapAgreement Negotiate(ContractRegistry registry, JsonElement clientHello, JsonElement hostHello)
    {
        var clientJson = registry.Validate("BootstrapHello", clientHello);
        var hostJson = registry.Validate("BootstrapHello", hostHello);
        var client = Contracts.Read<BootstrapHello>(clientJson);
        var host = Contracts.Read<BootstrapHello>(hostJson);
        if (!client.ProtocolMajors.Contains(1) || !host.ProtocolMajors.Contains(1))
            throw new ContractError("CapabilityNegotiationFailed", "Protocol major 1 is required");

        var clientContracts = client.RequiredContracts.Concat(client.OptionalContracts).ToHashSet();
        var hostContracts = host.RequiredContracts.Concat(host.OptionalContracts).ToHashSet();
        var missing = client.RequiredContracts.Where(contract => !hostContracts.Contains(contract))
            .Concat(host.RequiredContracts.Where(contract => !clientContracts.Contains(contract)))
            .Select(contract => $"{contract.Id}@{contract.ApiVersion}").Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (missing.Length != 0)
            throw new ContractError("CapabilityNegotiationFailed", $"Missing contracts {string.Join(", ", missing)}");

        var contracts = clientContracts.Intersect(hostContracts).OrderBy(contract => contract.Id, StringComparer.Ordinal)
            .ThenBy(contract => contract.ApiVersion, StringComparer.Ordinal).ToImmutableArray();
        var clientHelloDigest = Digest(clientJson);
        var hostHelloDigest = Digest(hostJson);
        var projection = Contracts.ToJson(new { bootstrapVersion = 1, protocolVersion = 1, contracts, clientHelloDigest, hostHelloDigest });
        var agreement = new BootstrapAgreement(1, 1, contracts, clientHelloDigest, hostHelloDigest, Digest(projection));
        registry.Validate("BootstrapAgreement", Contracts.ToJson(agreement));
        return agreement;
    }

    public static void VerifyAgreement(ContractRegistry registry, JsonElement clientHello, JsonElement hostHello, JsonElement agreement)
    {
        var expected = Contracts.ToJson(Negotiate(registry, clientHello, hostHello));
        var verified = registry.Validate("BootstrapAgreement", agreement);
        if (!WireJson.CanonicalizeValue(expected).AsSpan().SequenceEqual(WireJson.CanonicalizeValue(verified)))
            throw new ContractError("CapabilityNegotiationFailed");
    }

    public static void VerifyUpgrade(ContractRegistry registry, IEnumerable<ApiContractRef> frozen, IEnumerable<ApiContractRef> supported)
    {
        var available = supported.Select(ValidateReference).ToHashSet();
        var missing = frozen.Select(ValidateReference).ToArray().Except(available);
        if (missing.Any())
            throw new ContractError("CapabilityNegotiationFailed");

        ApiContractRef ValidateReference(ApiContractRef reference)
        {
            registry.Validate("ApiContractRef", Contracts.ToJson(reference));
            return reference;
        }
    }

    private static string Digest(JsonElement value) => WireJson.Hash(WireJson.CanonicalizeValue(value));
}
