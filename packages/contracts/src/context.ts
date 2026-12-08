import type { DraftReference, InputOrigin } from "./input-admission-types.ts";
import type { DigestReference, ImmutableReference, Sha256, Uuid } from "./operations.ts";

export interface ContentRef {
    artifactId: Uuid;
    digest: Sha256;
    mimeType: string;
    byteLength: number;
    sourceId: Uuid;
    sourceRevision: string;
    range?: {
        page?: number;
        startLine?: number;
        endLine?: number;
    };
    derivedFrom?: {
        artifactId: Uuid;
        digest: Sha256;
        transformDigest: Sha256;
    };
}

export interface PromptRequest {
    sessionId: Uuid;
    expectedSessionRevision: number;
    text: string;
    attachments: Array<ContentRef>;
    contextSelectionIds: Array<Uuid>;
    modelBindingRevision: number;
    submittedContentDigest: Sha256;
    draftRef?: DraftReference;
}

export interface PromptSubmission {
    sessionId: Uuid;
    expectedSessionRevision: number;
    text: string;
    attachments: Array<ContentRef>;
    contextSelectionIds: Array<Uuid>;
    modelBindingRevision: number;
    submittedContentDigest: Sha256;
    draftRef?: DraftReference;
    contextSnapshotId: Uuid;
    contextDigest: Sha256;
    inputOrigin?: InputOrigin;
    modeBindingRef?: ImmutableReference;
    modeRevision?: number;
}

export interface ContextSnapshot {
    id: Uuid;
    parentContextId?: Uuid;
    sessionId: Uuid;
    sessionRevision: number;
    piCheckpointRef: Uuid;
    modelCapabilityDigest: Sha256;
    promptSnapshotDigest: Sha256;
    messageManifestDigest: Sha256;
    toolSchemaDigest: Sha256;
    sourceRefs: Array<ContentRef>;
    memoryRecallSnapshotRefs?: Array<DigestReference>;
    compaction?: {
        parentContextId: Uuid;
        summaryDigest: Sha256;
        methodVersion: string;
    };
    tokenBudget: {
        inputEstimate: number;
        exact: boolean;
        reservedOutput: number;
        safetyMargin: number;
        contextLimit?: number;
    };
    egressDecisionId: Uuid;
    digest: Sha256;
}

export interface EgressPolicy {
    id: Uuid;
    revision: number;
    projectId: Uuid;
    mode: "local-only" | "allowed-destinations";
    destinations: Array<{
        providerId: string;
        endpointIdentity: string;
        purposes: Array<"chat" | "embedding" | "ocr" | "rerank" | "evaluation" | "research" | "model-auth" | "model-catalog" | "model-health">;
    }>;
    allowedSourceScopes: Array<string>;
    permissionEpoch: number;
}
