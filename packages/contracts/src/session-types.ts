import type { InputCapabilities, SessionInputEntry, SubmissionAssociation } from "./input-admission-types.ts";
import type { DigestReference, EventCursor, ImmutableReference, OperationReceipt, Sha256, ToolEventSource, UtcTimestamp, Uuid } from "./operations.ts";

export type Phase = "starting" | "idle" | "running" | "awaiting-approval" | "cancelling" | "interrupted" | "faulted" | "closed";

export interface ApprovalSummary {
    approvalId: Uuid;
    operationId: Uuid;
    intentDigest: Sha256;
    expiresAtUtc: UtcTimestamp;
    state: "pending" | "approved" | "rejected" | "expired" | "revoked" | "consumed";
}

export interface SnapshotPageReference {
    ref: Uuid;
    digest: Sha256;
    atCursor: EventCursor;
}

export interface SessionAttachRequest {
    /** Session to attach to; the server authenticates the caller's root separately. */
    sessionId: Uuid;
    /** Create the session when it does not exist yet; absent sessions otherwise fail. */
    create?: boolean;
    projectId?: Uuid;
    targetId?: Uuid;
}

export interface SessionAttachResult {
    sessionId: Uuid;
    created: boolean;
    snapshot: SessionSnapshot;
}

/** Minimal read-only existence/phase projection; safe for repeated probes. */
export interface SessionStateRequest {
    sessionId: Uuid;
}

export interface SessionState {
    sessionId: Uuid;
    revision: number;
    phase: Phase;
}

/** Read-only session enumeration request; it never creates a session. */
export interface SessionListRequest {
}

/** One stored session identity and its current phase. */
export interface SessionListItem {
    sessionId: Uuid;
    phase: Phase;
}

export interface SessionListResult {
    sessions: SessionListItem[];
}

/** Authenticated prompt submission bound to a frozen submission association. */
export interface SessionPromptRequest {
    sessionId: Uuid;
    operationId: Uuid;
    prompt: string;
    submission: SubmissionAssociation;
    modeBindingRef?: ImmutableReference;
    modeRevision?: number;
}

export interface SessionPromptResult {
    receipt: OperationReceipt;
    resumed: boolean;
}

/** Read-only snapshot query; it never creates a session or starts a turn. */
export interface SessionSnapshotRequest {
    sessionId: Uuid;
    /** Page size for every paged projection; the store accepts 1..64. */
    pageSize?: number;
}

export interface SessionSnapshot {
    sessionId: Uuid;
    attemptId?: Uuid;
    revision: number;
    phase: Phase;
    cursor: EventCursor;
    inputCapabilities: InputCapabilities;
    inputAccepting: boolean;
    admissionEpoch: number;
    inputEntries: {
        items: Array<SessionInputEntry>;
        nextPage?: SnapshotPageReference;
    };
    submissions: {
        items: Array<SubmissionAssociation>;
        nextPage?: SnapshotPageReference;
    };
    currentOperations: {
        items: Array<OperationReceipt>;
        nextPage?: SnapshotPageReference;
    };
    pendingApprovals: {
        items: Array<ApprovalSummary>;
        nextPage?: SnapshotPageReference;
    };
    terminalReceipts: {
        items: Array<OperationReceipt>;
        nextPage?: SnapshotPageReference;
    };
    contextSnapshotRef?: DigestReference;
    modeRevision?: number;
}

export type SessionEvent = {
    protocolVersion: 1;
    eventId: Uuid;
    streamId: Uuid;
    streamEpoch: Uuid;
    sessionId: Uuid;
    sequence: number;
    timestampUtc: UtcTimestamp;
    kind: "input-invalidated";
    payload: {
        revision: number;
        admissionEpoch: number;
    };
} | {
    protocolVersion: 1;
    eventId: Uuid;
    streamId: Uuid;
    streamEpoch: Uuid;
    sessionId: Uuid;
    attemptId?: Uuid;
    sequence: number;
    timestampUtc: UtcTimestamp;
    kind: "ready" | "state";
    payload: {
        revision: number;
        phase: Phase;
    };
} | {
    protocolVersion: 1;
    eventId: Uuid;
    streamId: Uuid;
    streamEpoch: Uuid;
    sessionId: Uuid;
    attemptId: Uuid;
    sequence: number;
    timestampUtc: UtcTimestamp;
    operationId: Uuid;
    kind: "accepted";
    payload: {
        receipt: OperationReceipt;
        submission?: SubmissionAssociation;
    };
} | {
    protocolVersion: 1;
    eventId: Uuid;
    streamId: Uuid;
    streamEpoch: Uuid;
    sessionId: Uuid;
    attemptId: Uuid;
    sequence: number;
    timestampUtc: UtcTimestamp;
    operationId: Uuid;
    kind: "text";
    payload: {
        parentPromptOperationId: Uuid;
        messageId: Uuid;
        text: string;
    };
} | {
    protocolVersion: 1;
    eventId: Uuid;
    streamId: Uuid;
    streamEpoch: Uuid;
    sessionId: Uuid;
    attemptId: Uuid;
    sequence: number;
    timestampUtc: UtcTimestamp;
    operationId: Uuid;
    kind: "tool-candidate";
    payload: {
        parentPromptOperationId: Uuid;
        candidateArtifactRef: ImmutableReference;
    };
} | {
    protocolVersion: 1;
    eventId: Uuid;
    streamId: Uuid;
    streamEpoch: Uuid;
    sessionId: Uuid;
    attemptId: Uuid;
    sequence: number;
    timestampUtc: UtcTimestamp;
    operationId: Uuid;
    kind: "model-terminal";
    payload: {
        parentPromptOperationId: Uuid;
        completionRef: ImmutableReference;
    };
} | {
    protocolVersion: 1;
    eventId: Uuid;
    streamId: Uuid;
    streamEpoch: Uuid;
    sessionId: Uuid;
    attemptId: Uuid;
    sequence: number;
    timestampUtc: UtcTimestamp;
    operationId: Uuid;
    kind: "model-usage";
    payload: {
        parentPromptOperationId: Uuid;
        usageEvidenceRef: ImmutableReference;
    };
} | {
    protocolVersion: 1;
    eventId: Uuid;
    streamId: Uuid;
    streamEpoch: Uuid;
    sessionId: Uuid;
    attemptId: Uuid;
    sequence: number;
    timestampUtc: UtcTimestamp;
    operationId: Uuid;
    kind: "tool-start" | "tool-update";
    payload: {
        source: ToolEventSource;
        toolCallId: string;
        status: string;
    };
} | {
    protocolVersion: 1;
    eventId: Uuid;
    streamId: Uuid;
    streamEpoch: Uuid;
    sessionId: Uuid;
    attemptId: Uuid;
    sequence: number;
    timestampUtc: UtcTimestamp;
    operationId: Uuid;
    kind: "tool-result";
    payload: {
        source: ToolEventSource;
        toolCallId: string;
        receipt: OperationReceipt;
    };
} | {
    protocolVersion: 1;
    eventId: Uuid;
    streamId: Uuid;
    streamEpoch: Uuid;
    sessionId: Uuid;
    attemptId: Uuid;
    sequence: number;
    timestampUtc: UtcTimestamp;
    operationId: Uuid;
    kind: "approval";
    payload: {
        approval: ApprovalSummary;
    };
} | {
    protocolVersion: 1;
    eventId: Uuid;
    streamId: Uuid;
    streamEpoch: Uuid;
    sessionId: Uuid;
    attemptId: Uuid;
    sequence: number;
    timestampUtc: UtcTimestamp;
    operationId: Uuid;
    kind: "settled";
    payload: {
        receipt: OperationReceipt;
    };
} | {
    protocolVersion: 1;
    eventId: Uuid;
    streamId: Uuid;
    streamEpoch: Uuid;
    sessionId: Uuid;
    sequence: number;
    timestampUtc: UtcTimestamp;
    operationId: Uuid;
    kind: "metadata";
    payload: {
        revision: number;
        title?: string;
        projectId?: Uuid;
        targetId?: Uuid;
        archived?: boolean;
        receipt: OperationReceipt;
    };
} | {
    protocolVersion: 1;
    eventId: Uuid;
    streamId: Uuid;
    streamEpoch: Uuid;
    sessionId: Uuid;
    attemptId: Uuid;
    sequence: number;
    timestampUtc: UtcTimestamp;
    operationId: Uuid;
    kind: "error";
    payload: {
        code: string;
        diagnosticId: Uuid;
        receipt: OperationReceipt;
    };
};
