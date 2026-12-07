import type { EventCursor, ImmutableReference, Sha256, UtcTimestamp, Uuid } from "./operations.ts";
import type { SnapshotPageReference } from "./session-types.ts";

export interface StartupReport {
    productManifestHash: Sha256;
    state: "checking" | "ready" | "limited" | "repairRequired";
    dataRoot: string;
    dataRootWritable: boolean;
    components: Array<{
        id: string;
        version?: string;
        state: "available" | "missing" | "incompatible" | "failed";
        diagnosticId?: Uuid;
        repairAction?: string;
    }>;
    capabilities: Array<{
        id: string;
        available: boolean;
        reasonCode?: string;
    }>;
}

export interface KnowledgeCitation {
    sourceId: Uuid;
    version: string;
    chunkId: Uuid;
    pageOrLine: string;
    range: {
        start: number;
        end: number;
    };
    hash: Sha256;
    confidence: number;
}

export interface PromptSnapshot {
    templateIds: Array<Uuid>;
    versions: Array<string>;
    hashes: Array<Sha256>;
    variablesDigest: Sha256;
    sourceRefs: Array<ImmutableReference>;
    effectiveHash: Sha256;
}

export interface DeviceLease {
    id: Uuid;
    deviceIdentity: string;
    dutId: Uuid;
    fixtureId: Uuid;
    hostEpoch: Uuid;
    deviceGeneration: number;
    dutGeneration: number;
    fencingToken: number;
    ownerAttempt: Uuid;
    purpose: string;
    acquiredAt: UtcTimestamp;
    state: "held" | "unknown" | "released";
}

export interface MeasurementSession {
    id: Uuid;
    deviceLease: DeviceLease;
    captureConfig: ImmutableReference;
    firmwareArtifact: ImmutableReference;
    clockDomain: string;
    state: "arming" | "running" | "stopping" | "stopped" | "failed" | "interrupted";
}

export interface IndexGeneration {
    id: Uuid;
    embeddingIdentity: string;
    dimension: number;
    normalization: string;
    extractorVersion: string;
    chunkerVersion: string;
    sourceSnapshot: ImmutableReference;
    manifestHash: Sha256;
    state: "building" | "ready" | "failed" | "retired";
}

export interface ScopeRevocation {
    scopeId: Uuid;
    epoch: number;
    revokedSources: Array<Uuid>;
    revokedCapabilities: Array<string>;
}

export interface TaskRunNode {
    taskId: Uuid;
    runId: Uuid;
    parentRunId: Uuid | null;
    spawnOperationId: Uuid;
    sessionId?: Uuid;
    attemptId?: Uuid;
    runtimeClaimId?: Uuid;
    childRunIds: Array<Uuid>;
    operationIds: Array<Uuid>;
    checkpointRefs: Array<ImmutableReference>;
    permissionScopeRefs: Array<ImmutableReference>;
    budgetScopeRefs: Array<ImmutableReference>;
    admissionState: "open" | "closed";
    cancelEpoch: number;
}

export interface TaskRunTree {
    treeId: Uuid;
    rootTaskId: Uuid;
    rootRunId: Uuid;
    rootOperationId: Uuid;
    revision: number;
    cursor: EventCursor;
    nodes: {
        items: Array<TaskRunNode>;
        nextPage?: SnapshotPageReference;
    };
}
