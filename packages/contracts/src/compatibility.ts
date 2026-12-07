import { createHash } from "node:crypto";
import { canonicalize, ContractError } from "./json.ts";
import { validateContract } from "./index.ts";
import type { ApiContractRef, BootstrapHello, BootstrapAgreement } from "./capabilities.ts";
import type { CommandEnvelope } from "./operations.ts";

function digest(value: unknown): string {
    return createHash("sha256").update(canonicalize(value), "utf8").digest("hex");
}

function key(ref: ApiContractRef): string {
    return JSON.stringify([ref.id, ref.apiVersion, ref.schemaId, ref.schemaDigest]);
}

function compareOrdinal(left: string, right: string): number {
    return left < right ? -1 : left > right ? 1 : 0;
}

export function negotiateContracts(clientHello: BootstrapHello, hostHello: BootstrapHello): BootstrapAgreement {
    const client = validateContract("BootstrapHello", clientHello);
    const host = validateContract("BootstrapHello", hostHello);
    if (!client.protocolMajors.includes(1) || !host.protocolMajors.includes(1)) {
        throw new ContractError("CapabilityNegotiationFailed", "Missing supported protocol major");
    }

    const clientRefs = [...client.requiredContracts, ...client.optionalContracts];
    const clientKeys = new Set(clientRefs.map(key));
    const hostKeys = new Set([...host.requiredContracts, ...host.optionalContracts].map(key));
    const missing = [
        ...client.requiredContracts.filter(ref => !hostKeys.has(key(ref))),
        ...host.requiredContracts.filter(ref => !clientKeys.has(key(ref))),
    ].map(ref => ref.id + "@" + ref.apiVersion);
    if (missing.length) throw new ContractError("CapabilityNegotiationFailed", "Missing contracts " + [...new Set(missing)].sort().join(", "));
    const contracts = clientRefs.filter(ref => hostKeys.has(key(ref)))
        .sort((left, right) => compareOrdinal(left.id, right.id) || compareOrdinal(left.apiVersion, right.apiVersion));
    const agreed = {
        bootstrapVersion: 1 as const, protocolVersion: 1 as const, contracts,
        clientHelloDigest: digest(client), hostHelloDigest: digest(host),
    };
    return validateContract("BootstrapAgreement", { ...agreed, negotiationDigest: digest(agreed) });
}

export function verifyNegotiation(client: BootstrapHello, host: BootstrapHello, agreement: BootstrapAgreement): void {
    const expected = negotiateContracts(client, host);
    if (canonicalize(validateContract("BootstrapAgreement", agreement)) !== canonicalize(expected)) {
        throw new ContractError("CapabilityNegotiationFailed");
    }
}

export function checkNegotiatedCommand(envelope: CommandEnvelope, agreement: BootstrapAgreement): void {
    if (envelope.protocolVersion !== agreement.protocolVersion || envelope.negotiationDigest !== agreement.negotiationDigest) {
        throw new ContractError("CapabilityNegotiationFailed");
    }
}

/** Compare the exact status and cancel contracts frozen by in-flight operations. */
export function verifyUpgradeContracts(frozen: readonly ApiContractRef[], supported: readonly ApiContractRef[]): void {
    const available = new Set(supported.map(ref => key(validateContract("ApiContractRef", ref))));
    const missing = frozen.filter(ref => !available.has(key(validateContract("ApiContractRef", ref))));
    if (missing.length) throw new ContractError("CapabilityNegotiationFailed");
}

export type { ApiContractRef, BootstrapHello, BootstrapAgreement } from "./capabilities.ts";

