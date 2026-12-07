import { ContractError } from "./json.ts";
import { validateContract } from "./index.ts";
import type {
    TerminalTarget, TerminalSnapshot, TerminalWriteRequest, TerminalResizeRequest,
    TerminalWriterTransferRequest, TerminalWriteSettlement,
} from "./terminal-types.ts";

export type * from "./terminal-types.ts";

type PendingWrite = Omit<TerminalWriteSettlement, "result"> & { byteLength: number };

export type TerminalControlState = Pick<TerminalSnapshot, "target" | "writerLease" | "inputFrozen" | "lastInputSequence" | "resizeRevision"> & {
    pendingWrite?: PendingWrite;
};

export function transferTerminalWriter(snapshot: TerminalSnapshot, request: TerminalWriterTransferRequest): TerminalSnapshot {
    validateContract("TerminalSnapshot", snapshot);
    validateContract("TerminalWriterTransferRequest", request);
    checkTarget(snapshot.target, request.target);
    const { writerLease } = snapshot;
    const { expectedWriterLeaseId, expectedWriterLeaseEpoch, nextWriterLease } = request;
    if (!writerLease || writerLease.id !== expectedWriterLeaseId || writerLease.epoch !== expectedWriterLeaseEpoch ||
        nextWriterLease.epoch !== writerLease.epoch + 1) {
        throw new ContractError("WriterLeaseStale");
    }
    return { ...snapshot, writerLease: { ...nextWriterLease } };
}

function checkTarget(target: TerminalTarget, submitted: TerminalTarget): void {
    if (submitted.rootId !== target.rootId || submitted.restoreGeneration !== target.restoreGeneration ||
        submitted.terminalId !== target.terminalId || submitted.terminalGeneration !== target.terminalGeneration ||
        submitted.processClaimId !== target.processClaimId) {
        throw new ContractError("TerminalTargetStale");
    }
}

function checkWriter(state: TerminalControlState, clientId: string, request: TerminalWriteRequest | TerminalResizeRequest): void {
    checkTarget(state.target, request.target);
    const { writerLease } = state;
    if (!writerLease || writerLease.clientId !== clientId || writerLease.id !== request.writerLeaseId ||
        writerLease.epoch !== request.writerLeaseEpoch) {
        throw new ContractError("WriterLeaseStale");
    }
}

export function checkTerminalWrite(state: TerminalControlState, clientId: string, request: TerminalWriteRequest): void {
    validateContract("TerminalWriteRequest", request);
    checkWriter(state, clientId, request);
    if (state.inputFrozen) throw new ContractError("TerminalInputFrozen");
    if (state.pendingWrite) throw new ContractError("ResourceBusy");
    if (request.inputSequence !== state.lastInputSequence + 1) throw new ContractError("InputSequenceMismatch");
}

/** The service commits the returned binding and sequence together with its journal acceptance. */
export function reserveTerminalWrite(
    state: TerminalControlState, clientId: string, operationId: string, request: TerminalWriteRequest,
): TerminalControlState {
    checkTerminalWrite(state, clientId, request);
    validateContract("Uuid", operationId);
    const { target, writerLeaseId, writerLeaseEpoch, inputSequence, bytesDigest, bytesBase64 } = request;
    return {
        ...state, lastInputSequence: inputSequence,
        pendingWrite: {
            target: { ...target }, writerLeaseId, writerLeaseEpoch, operationId, inputSequence, bytesDigest,
            byteLength: Buffer.from(bytesBase64, "base64").length,
        },
    };
}

export function recordTerminalWrite(state: TerminalControlState, settlement: TerminalWriteSettlement): TerminalControlState {
    validateContract("TerminalWriteSettlement", settlement);
    const { pendingWrite, ...current } = state;
    const { target, operationId, writerLeaseId, writerLeaseEpoch, inputSequence, bytesDigest, result } = settlement;
    checkTarget(current.target, target);
    if (!pendingWrite || pendingWrite.operationId !== operationId || pendingWrite.writerLeaseId !== writerLeaseId ||
        pendingWrite.writerLeaseEpoch !== writerLeaseEpoch || pendingWrite.inputSequence !== inputSequence ||
        current.lastInputSequence !== inputSequence || pendingWrite.bytesDigest !== bytesDigest) {
        throw new ContractError("OperationConflict");
    }
    checkTarget(pendingWrite.target, target);
    const { byteLength } = pendingWrite;
    if ((result.writeResult === "written" && result.writtenBytes !== byteLength) ||
        (result.writeResult === "partial" && result.writtenBytes >= byteLength) ||
        (result.writeResult === "unknown" && result.writtenBytes !== undefined && result.writtenBytes > byteLength)) {
        throw new ContractError("InvalidContract");
    }
    return {
        ...current, inputFrozen: current.inputFrozen || result.writeResult === "partial" || result.writeResult === "unknown",
    };
}

export function checkTerminalResize(state: TerminalControlState, clientId: string, request: TerminalResizeRequest): void {
    validateContract("TerminalResizeRequest", request);
    checkWriter(state, clientId, request);
    if (request.resizeRevision <= state.resizeRevision) throw new ContractError("ResizeRevisionStale");
}

