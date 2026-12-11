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
