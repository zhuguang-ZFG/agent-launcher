import type { ImmutableReference, Sha256, UtcTimestamp, Uuid } from "./operations.ts";

export interface DataRootIdentity {
    schemaVersion: 1;
    rootId: Uuid;
    canonicalPath: string;
    volumeIdentity: string;
    realPathIdentity: string;
}

export type BackupSourceLocator = {
    kind: "catalog";
    backupId: Uuid;
} | {
    kind: "external";
    manifestPath: string;
};

export interface BackupScope {
    rootId: Uuid;
    selectedDomains: Array<string>;
    selectedProjectIds: Array<Uuid>;
    sourceInclusion: Array<string>;
    externalReferencePolicy: "reference-only" | "include-selected";
}

export interface BackupPreviewRequest {
    scope: BackupScope;
    target: {
        path: string;
    };
}

export interface RestorePreviewRequest {
    source: BackupSourceLocator;
    target: {
        path: string;
    };
    externalRefMapping: Array<{
        externalRefId: Uuid;
        targetPath: string | null;
    }>;
}

export type DataTargetIdentity = {
    kind: "empty-directory";
    canonicalPath: string;
    volumeIdentity: string;
    realPathIdentity: string;
    expectedEmpty: true;
} | {
    kind: "owned-staging";
    canonicalPath: string;
    volumeIdentity: string;
    realPathIdentity: string;
    ownerOperationId: Uuid;
    expectedRevision: number;
} | {
    kind: "pending";
    canonicalPath: string;
    ancestorVolumeIdentity: string;
    ancestorRealPathIdentity: string;
    relativePath: string;
    expectedAbsent: true;
};

export interface RestoreSourceSnapshot {
    locator: BackupSourceLocator;
    manifestPathIdentity: {
        canonicalPath: string;
        volumeIdentity: string;
        realPathIdentity: string;
    };
    backupId: Uuid;
    backupManifestHash: Sha256;
    fileManifestDigest: Sha256;
    files: Array<{
        relativePath: string;
        realPathIdentity: string;
        hash: Sha256;
        size: number;
    }>;
    scope: BackupScope;
    excludedScopes: Array<string>;
    currentReadAuthorization: ImmutableReference;
}

export interface HostAuthorityDescriptor {
    authorityId: Uuid;
    machineIdentity: string;
    authorityEpoch: Uuid;
    bootIdentity: string;
    coordinatorProcessIdentity: ProcessIdentity;
    coordinationStoreIdentity: string;
    resourceNamespaceVersion: number;
    protocolVersion: 1;
    endpoint: string;
    state: "starting" | "ready" | "draining" | "recovery-required";
}

export interface ProcessIdentity {
    pid: number;
    startedAt: UtcTimestamp;
    executableDigest: Sha256;
}

/** One egress destination the deployment is configured to reach. */
export interface DeploymentDestination {
    providerId: string;
    endpointIdentity: string;
}

/**
 * Host-provisioned deployment configuration persisted in the workspace store:
 * egress destinations, budget bound, pricing version, the isolated agent
 * directory, and the project root. Machine-local: restore does not carry it
 * to a new root.
 */
export type DeploymentModelApi = "openai-responses" | "openai-completions" | "anthropic-messages" | "google-generative-ai";

/** Model endpoint descriptor for product prompt-path assembly (no secret material). */
export interface DeploymentModelConfig {
    providerId: string;
    modelId: string;
    baseUrl: string;
    api: DeploymentModelApi;
    /** Optional Host credential reference resolved over the authenticated root
     *  control pipe at assembly time; the secret itself is never persisted here.
     *  When present, credentialBindingRevision must name the expected revision. */
    credentialRef?: Uuid;
    credentialBindingRevision?: number;
}

export interface DeploymentConfig {
    egressDestinations: DeploymentDestination[];
    budgetLimitTokens: number;
    pricingVersion: string;
    agentDir: string;
    /** The actual project root the Pi agent runs in. Pi transcripts stay in
     *  the fixed <dataRoot>/sessions directory (data-lifecycle §87), so the
     *  project root must be disjoint from it. */
    projectRoot: string;
    /** When present, the bootstrap prompt path may assemble a product workspace.
     *  The model destination's endpointIdentity must equal model.baseUrl exactly. */
    model?: DeploymentModelConfig;
}

export interface RootOwnerBinding {
    rootId: Uuid;
    restoreGeneration: Uuid;
    ownerId: Uuid;
    ownerEpoch: Uuid;
    userSid: string;
    hostAuthorityId: Uuid;
    authorityEpoch: Uuid;
    rootClaimId: Uuid;
    /** Windows AuthenticationId of the authenticated process that claimed this root. */
    ownerLogonSessionId?: string;
    /** Host product informational version; absent on legacy bindings. */
    productVersion?: string;
}

export interface SharedResourceClaim {
    claimId: Uuid;
    hostAuthorityId: Uuid;
    authorityEpoch: Uuid;
    resourceKind: string;
    resourceIdentity: string;
    rootId: Uuid;
    restoreGeneration: Uuid;
    operationId: Uuid;
    ownerSid: string;
    fencingToken: number;
    state: "held" | "unknown" | "released";
}

export interface OwnerDescriptor {
    ownerId: Uuid;
    dataRoot: DataRootIdentity;
    userSid: string;
    logonSessionId: string;
    bootIdentity: string;
    processIdentity: ProcessIdentity;
    ownerEpoch: Uuid;
    restoreGeneration: Uuid;
    hostAuthorityId: Uuid;
    authorityEpoch: Uuid;
    hostClaimId: Uuid;
    protocolVersion: 1;
    productVersion: string;
    endpoint: string;
    state: "starting" | "ready" | "draining" | "recovery-required";
}

export interface ProtectedConfigurationPreimageRef {
    schemaVersion: 1;
    kind: "protected-configuration-preimage";
    id: Uuid;
    sourceIdentityDigest: Sha256;
    originalBytesDigest: Sha256;
    byteLength: number;
    ownerPrincipalRef: Uuid;
    protectionBindingRef: Uuid;
    credentialBindingRefs: Array<Uuid>;
}
