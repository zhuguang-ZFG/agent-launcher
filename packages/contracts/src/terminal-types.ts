import type { DigestReference, EventCursor, OperationReceipt, Sha256, Uuid } from "./operations.ts";
import type { SnapshotPageReference } from "./session-types.ts";

export interface TerminalTarget {
    rootId: Uuid;
    restoreGeneration: Uuid;
    terminalId: Uuid;
    terminalGeneration: number;
    processClaimId: Uuid;
}

export interface WriterLease {
    id: Uuid;
    epoch: number;
    clientId: Uuid;
}

export interface TerminalSnapshot {
    target: TerminalTarget;
    cols: number;
    rows: number;
    phase: "starting" | "running" | "closing" | "exited" | "recovery-required";
    screenStateRef: DigestReference;
    screenFormatVersion: number;
    outputCursor: EventCursor;
    lastInputSequence: number;
    resizeRevision: number;
    inputFrozen: boolean;
    writerLease?: WriterLease;
}

export interface TerminalWriteRequest {
    target: TerminalTarget;
    writerLeaseId: Uuid;
    writerLeaseEpoch: number;
    inputSequence: number;
    bytesDigest: Sha256;
    bytesBase64: string;
}

export interface TerminalWriterTransferRequest {
    target: TerminalTarget;
    expectedWriterLeaseId: Uuid;
    expectedWriterLeaseEpoch: number;
    nextWriterLease: WriterLease;
}

export interface TerminalWriteSettlement {
    target: TerminalTarget;
    writerLeaseId: Uuid;
    writerLeaseEpoch: number;
    operationId: Uuid;
    inputSequence: number;
    bytesDigest: Sha256;
    result: TerminalWriteResult;
}

export interface TerminalResizeRequest {
    target: TerminalTarget;
    writerLeaseId: Uuid;
    writerLeaseEpoch: number;
    resizeRevision: number;
    cols: number;
    rows: number;
}

export type TerminalWriteResult = {
    writeResult: "written";
    writtenBytes: number;
} | {
    writeResult: "partial";
    writtenBytes: number;
} | {
    writeResult: "rejected";
    writtenBytes?: 0;
} | {
    writeResult: "unknown";
    writtenBytes?: number;
};

export interface StopRootAndExitRequest {
    rootId: Uuid;
    restoreGeneration: Uuid;
}

export interface RootDrainSnapshot {
    rootId: Uuid;
    restoreGeneration: Uuid;
    state: "ready" | "draining" | "recovery-required";
    inputAccepting: boolean;
    cursor: EventCursor;
    currentOperations: {
        items: Array<OperationReceipt>;
        nextPage?: SnapshotPageReference;
    };
}
