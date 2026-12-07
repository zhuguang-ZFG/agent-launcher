import { checkTerminalWrite, ContractError, validateContract } from "../../../contracts/src/index.ts";
import type { TerminalControlState, TerminalTarget, TerminalWriteRequest, TerminalWriteResult, TerminalWriteSettlement, Uuid } from "../../../contracts/src/index.ts";
import type { OperationRecord, StoreState } from "./types.ts";

export const terminalWriteOperation = "terminal.write";

export type CommittedTerminalWrite = Omit<TerminalWriteSettlement, "result"> & { byteLength: number };
export type DefinitiveTerminalWrite = Extract<TerminalWriteResult, { writeResult: "written" | "rejected" }>;

export interface TerminalWriteAdapter {
    /** Current local writer projection, without IPC or store access during admission. */
    getState(target: TerminalTarget): TerminalControlState | undefined;
    /** The Host must revalidate the lease and target before the native write. */
    write(committed: CommittedTerminalWrite, request: TerminalWriteRequest, clientId: string): TerminalWriteResult | Promise<TerminalWriteResult>;
    /** Read only the exact reservation from the authenticated Host; never resend input. */
    queryWrite?(committed: CommittedTerminalWrite, clientId: Uuid): TerminalWriteResult | Promise<TerminalWriteResult>;
}

export function terminalResourceKey(target: TerminalTarget): string {
    const { rootId, restoreGeneration, terminalId, terminalGeneration, processClaimId } = target;
    return `terminal:${rootId}:${restoreGeneration}:${terminalId}:${terminalGeneration}:${processClaimId}`;
}

/** Recover the exact target encoded in the frozen operation's resource key. */
export function terminalTargetFromKey(key: string): TerminalTarget {
    const [, rootId, restoreGeneration, terminalId, generation, processClaimId] = key.split(":");
    const target = validateContract("TerminalTarget", { rootId, restoreGeneration, terminalId,
        terminalGeneration: Number(generation), processClaimId });
    if (terminalResourceKey(target) !== key) throw new ContractError("StateCorrupt");
    return target;
}

export function checkTerminalAdmission(state: StoreState, live: TerminalControlState | undefined,
    clientId: string, request: TerminalWriteRequest): void {
    if (!live) throw new ContractError("TerminalTargetStale");
    const resourceKey = terminalResourceKey(request.target);
    let sequence = 0;
    let frozen = live.inputFrozen;
    let pending = false;
    for (const record of state.operations) {
        const { intent } = record.request;
        if (intent.name !== terminalWriteOperation || !record.dispatchDecision?.allow || !intent.resourceKeys.includes(resourceKey)) continue;
        const next = intent.preconditions.inputSequence;
        if (!Number.isSafeInteger(next) || next !== sequence + 1) throw new ContractError("OwnerRecoveryRequired");
        sequence = next;
        pending ||= record.phase === "dispatching";
        frozen ||= (record.phase === "effect-unknown" || isPartialTerminalWrite(record)) &&
            !record.history.some(entry => entry.kind === "verified");
    }
    if (live.lastInputSequence > sequence) throw new ContractError("OwnerRecoveryRequired");
    if (live.pendingWrite || pending) throw new ContractError("ResourceBusy");
    checkTerminalWrite({ ...live, lastInputSequence: sequence, inputFrozen: frozen }, clientId, request);
}

export function isPartialTerminalWrite(record: Pick<OperationRecord, "phase" | "request" | "receipt">): boolean {
    return record.request.intent.name === terminalWriteOperation && record.phase === "result" &&
        (record.receipt.result as Partial<TerminalWriteResult> | undefined)?.writeResult === "partial";
}

export function checkedTerminalResult(value: unknown, byteLength: number): TerminalWriteResult {
    const result = validateContract("TerminalWriteResult", value);
    if ((result.writeResult === "written" && result.writtenBytes !== byteLength) ||
        (result.writeResult === "partial" && result.writtenBytes >= byteLength) ||
        (result.writeResult === "unknown" && result.writtenBytes !== undefined && result.writtenBytes > byteLength)) {
        throw new ContractError("InvalidContract");
    }
    return result;
}
