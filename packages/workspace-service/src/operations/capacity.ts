import { canonicalize, ContractError, MAX_FRAME_BYTES } from "../../../contracts/src/index.ts";
import type { OperationRecord, StoreState } from "./types.ts";
import { isPartialTerminalWrite, terminalWriteOperation } from "./terminal.ts";

const at = "9999-12-31T23:59:59.999Z";
const bytes = (value: unknown): number => Buffer.byteLength(canonicalize(value), "utf8");
const historyBytes = (value: unknown): number => bytes(value) + 1;
const cancelStates = ["requested", "acknowledged", "settled"] as const;
// Store identifiers have at most 1,024 UTF-16 code units. Escaping a control
// character uses six bytes, which also bounds every valid Unicode identifier.
const verificationBytes = historyBytes({ kind: "verified", at, outcome: "unexecuted",
    evidence: "f".repeat(64), actor: "\u0000".repeat(1_024) });
const terminalUnknownBytes = bytes({ result: { writeResult: "unknown", writtenBytes: 256 * 1024 } }) - 1;
const terminalProofBytes = bytes({ terminalResult: { writeResult: "written", writtenBytes: 256 * 1024 } }) - 1;

function unresolved(record: OperationRecord): boolean {
    return record.phase !== "result" && !record.history.some(entry => entry.kind === "verified");
}

function operationReserve(record: OperationRecord): number {
    if (record.phase === "prepared" || record.phase === "authorized") {
        // At this point only cancellation is promised. Dispatch must separately
        // acquire the larger budget before its intent and approval are committed.
        return historyBytes({ kind: "cancellation", state: "requested", at }) +
            historyBytes({ kind: "result", at }) +
            Math.max(0, bytes("cancelled") - bytes(record.receipt.state)) +
            Math.max(0, bytes("result") - bytes(record.phase));
    }
    let reserve = 0;
    const cancellationCount = record.history.filter(entry => entry.kind === "cancellation").length;
    const canCancel = record.phase === "dispatching" || (record.dispatchDecision?.allow && cancellationCount > 0);
    if (canCancel) {
        for (const state of cancelStates.slice(cancellationCount)) reserve += historyBytes({ kind: "cancellation", state, at });
    }
    if (record.phase === "dispatching") {
        reserve += historyBytes({ kind: "effect-unknown", at }) +
            bytes("effect-unknown") - bytes("dispatching") + bytes("interrupted") - bytes("running");
        if (record.request.intent.name === terminalWriteOperation) reserve += terminalUnknownBytes;
    }
    if (((record.phase === "dispatching" || record.phase === "effect-unknown") && unresolved(record)) ||
        (isPartialTerminalWrite(record) && !record.history.some(entry => entry.kind === "verified"))) {
        reserve += verificationBytes;
        if (record.terminalClientId && record.phase !== "result") reserve += terminalProofBytes;
    }
    return reserve;
}

/** Remaining logical projection budget; this does not reserve physical disk space. */
export function operationControlReserve(state: StoreState): number {
    let reserve = state.operations.reduce((total, record) => total + operationReserve(record), 0);
    // Pending approvals can grow when a prepared operation is cancelled.
    for (const approval of state.approvals) {
        if (approval.state === "pending" || approval.state === "approved") reserve += bytes("cancelled") - bytes(approval.state);
    }
    for (const policy of state.policies) {
        reserve += bytes(Number.MAX_SAFE_INTEGER) - bytes(policy.epoch) + Number(policy.canDispatch) + Number(policy.canRead);
        const sources = new Set<string>();
        const capabilities = new Set<string>();
        for (const record of state.operations) {
            if (record.scopeId !== policy.scopeId || !unresolved(record)) continue;
            if (record.source !== undefined) sources.add(record.source);
            capabilities.add(record.request.intent.name);
            if (record.capability !== undefined) capabilities.add(record.capability);
        }
        // Protect revocation of every currently unresolved source/capability.
        // Arbitrarily large unrelated policy maintenance is still a normal write.
        for (const source of sources) if (!policy.revokedSources.includes(source)) reserve += bytes(source) + 1;
        for (const capability of capabilities) if (!policy.revokedCapabilities.includes(capability)) reserve += bytes(capability) + 1;
    }
    return reserve;
}

export function requireOperationCapacity(state: StoreState, payloadBytes: number): void {
    if (payloadBytes + operationControlReserve(state) > MAX_FRAME_BYTES) throw new ContractError("StorageCapacityExceeded");
}
