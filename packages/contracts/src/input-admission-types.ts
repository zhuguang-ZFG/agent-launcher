import type { ContentRef } from "./context.ts";
import type { WorkMode } from "./modes.ts";
import type { DigestReference, ImmutableReference, Sha256, Uuid } from "./operations.ts";

export interface InputCapabilities {
    immediate: boolean;
    queue: boolean;
    steer: boolean;
}

export interface P1InputCapabilities {
    immediate: true;
    queue: false;
    steer: false;
}

export interface DraftReference {
    draftId: Uuid;
    draftRevision: number;
}

export interface SubmissionAssociation {
    sessionId: Uuid;
    draftId: Uuid;
    draftRevision: number;
    submittedContentDigest: Sha256;
    operationId: Uuid;
}

export interface InputOrigin {
    entryId: Uuid;
    enqueueOperationId: Uuid;
}

export interface InputEntryRequest {
    sessionId: Uuid;
    admissionEpoch: number;
    mode: "queue" | "steer";
    targetAttemptId?: Uuid;
    payloadRef: DigestReference;
    submittedContentDigest: Sha256;
    draftRef?: DraftReference;
    projectRef: ImmutableReference;
    targetRef: ImmutableReference;
    modelBindingRef: ImmutableReference;
    promptSnapshotRef: ImmutableReference;
    sourceRefs: Array<ContentRef>;
}

export interface SessionInputEntry {
    entryId: Uuid;
    enqueueOperationId: Uuid;
    sessionId: Uuid;
    admissionEpoch: number;
    acceptedSequence: number;
    mode: "queue" | "steer";
    targetAttemptId?: Uuid;
    payloadRef: DigestReference;
    submittedContentDigest: Sha256;
    draftRef?: DraftReference;
    projectRef: ImmutableReference;
    targetRef: ImmutableReference;
    modelBindingRef: ImmutableReference;
    promptSnapshotRef: ImmutableReference;
    sourceRefs: Array<ContentRef>;
    entryRevision: number;
    state: "queued" | "consuming" | "consumed" | "withdrawn" | "cancelled" | "needs-review";
    promptOperationId?: Uuid;
    workMode?: WorkMode;
    modeBindingRef?: ImmutableReference;
}

export interface WithdrawInputRequest {
    entryId: Uuid;
    expectedEntryRevision: number;
}
