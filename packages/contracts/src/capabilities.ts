import type { Sha256 } from "./operations.ts";

export interface ApiContractRef {
    id: string;
    apiVersion: string;
    schemaId: string;
    schemaDigest: Sha256;
}

export interface BootstrapHello {
    bootstrapVersion: 1;
    protocolMajors: Array<number>;
    requiredContracts: Array<ApiContractRef>;
    optionalContracts: Array<ApiContractRef>;
    productVersion: string;
    piVersion: string;
    hostVersion: string;
    runtimeManifestDigest: Sha256;
    extensionManifestDigests: Array<Sha256>;
}

export interface BootstrapAgreement {
    bootstrapVersion: 1;
    protocolVersion: 1;
    contracts: Array<ApiContractRef>;
    clientHelloDigest: Sha256;
    hostHelloDigest: Sha256;
    negotiationDigest: Sha256;
}

export interface ExtensionManifest {
    schemaVersion: 1;
    id: string;
    version: string;
    digest: Sha256;
    platform: Array<"win32" | "darwin" | "linux">;
    hostApiRange: string;
    entry: string;
    capabilities: Array<string>;
    permissions: Array<string>;
    configSchema: {
        schemaId: string;
        digest: Sha256;
    };
    requiredContracts: Array<ApiContractRef>;
    optionalContracts: Array<ApiContractRef>;
    migrations?: Array<{
        fromVersion: string;
        toVersion: string;
        contract: ApiContractRef;
    }>;
}

export type CapabilityDescriptor = {
    id: string;
    state: "available";
    contract: ApiContractRef;
} | {
    id: string;
    state: "not-implemented" | "unsupported" | "unavailable";
    reasonCode: string;
};

export interface ModelCapability {
    id: string;
    version: string;
    providerId: string;
    modelId: string;
    digest: Sha256;
    state: "declared" | "unverified" | "available" | "unavailable";
    features: Array<string>;
}

export interface ToolCapability {
    id: string;
    version: string;
    schemaDigest: Sha256;
    permissionScopes: Array<string>;
    state: "implemented" | "not-implemented" | "unsupported";
}
