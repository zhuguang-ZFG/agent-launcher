import { randomUUID } from "node:crypto";
import { canonicalize, ContractError } from "../../../contracts/src/index.ts";
import type { OperationErrorCode, OperationReceipt, TerminalWriteResult, UtcTimestamp, Uuid } from "../../../contracts/src/index.ts";
import type { WorkspaceStore } from "../store.ts";
import type { DispatchDecision, FrozenOperationRequest, OperationPhase, OperationRecord, StoreState } from "./types.ts";
import { isPartialTerminalWrite, terminalWriteOperation } from "./terminal.ts";
import type { DefinitiveTerminalWrite } from "./terminal.ts";

const denialCodes = {
    PermissionDenied: "The current policy denies dispatch.",
    PreviewStale: "Approved operation preconditions have changed.",
    CredentialExpired: "The bound credential is unavailable.",
    CredentialRebindRequired: "The credential binding has changed.",
    ResourceBusy: "The operation resource is held for settlement.",
} satisfies Partial<Record<OperationErrorCode, string>>;

function requirePhase(record: OperationRecord, phase: OperationPhase): void {
    if (record.phase !== phase) throw new ContractError("OperationConflict");
}

function advance(record: OperationRecord, phase: OperationPhase, receipt: OperationReceipt, at: UtcTimestamp): void {
    record.phase = phase;
    record.history.push({ kind: phase, at });
    record.receipt = structuredClone(receipt);
}

export class OperationJournal {
    readonly #store: WorkspaceStore;

    constructor(store: WorkspaceStore) {
        this.#store = store;
    }

    static find(state: StoreState, operationId: Uuid): OperationRecord | undefined {
        return state.operations.find(record => record.request.operationId === operationId);
    }

    static prepare(
        state: StoreState, request: FrozenOperationRequest, scopeId: string, actor: string, at: UtcTimestamp,
    ): OperationRecord {
        if (this.find(state, request.operationId)) throw new ContractError("OperationConflict");
        const record: OperationRecord = {
            request: structuredClone(request), scopeId, actor, phase: "prepared", history: [],
            receipt: { operationId: request.operationId, state: "accepted" },
        };
        record.history.push({ kind: "prepared", at });
        state.operations.push(record);
        return record;
    }

    static authorize(record: OperationRecord, at: UtcTimestamp): void {
        requirePhase(record, "prepared");
        advance(record, "authorized", record.receipt, at);
    }

    static admit(state: StoreState, record: OperationRecord, decision: DispatchDecision): boolean {
        requirePhase(record, "authorized");
        const { operationId, requestDigest, authorizationBinding, intentDigest, intent: { resourceKeys } } = record.request;
        if (this.find(state, operationId) !== record || decision.operationId !== operationId || decision.requestDigest !== requestDigest) {
            throw new ContractError("OperationConflict");
        }
        const decisionCopy = structuredClone(decision);
        if (decisionCopy.allow && state.holds.some(hold => resourceKeys.includes(hold.resourceKey))) {
            decisionCopy.allow = false;
            decisionCopy.reason = "ResourceBusy";
        }
        if (!decisionCopy.allow) {
            const code = Object.hasOwn(denialCodes, decisionCopy.reason)
                ? decisionCopy.reason as keyof typeof denialCodes : "PermissionDenied";
            record.dispatchDecision = decisionCopy;
            advance(record, "result", {
                operationId, state: "failed",
                error: { code, message: denialCodes[code], retryable: false, diagnosticId: randomUUID() },
            }, decisionCopy.checkedAt);
            return false;
        }

        if (authorizationBinding.kind === "approval") {
            const approval = state.approvals.find(candidate => candidate.approvalId === authorizationBinding.approvalId);
            if (approval?.state !== "approved" || approval.operationId !== operationId || approval.intentDigest !== intentDigest ||
                canonicalize([...approval.resourceKeys].sort()) !== canonicalize([...resourceKeys].sort()) ||
                approval.permissionSnapshot.scopeId !== record.scopeId || Date.parse(approval.expiresAtUtc) <= Date.parse(decisionCopy.checkedAt)) {
                throw new ContractError("PermissionDenied");
            }
            approval.state = "consumed";
        }
        for (const resourceKey of resourceKeys) state.holds.push({ resourceKey, operationId });
        record.dispatchDecision = decisionCopy;
        advance(record, "dispatching", { operationId, state: "running" }, decisionCopy.checkedAt);
        return true;
    }

    static result(state: StoreState, record: OperationRecord, receipt: OperationReceipt, at: UtcTimestamp): void {
        requirePhase(record, "dispatching");
        if (this.find(state, receipt.operationId) !== record || !["succeeded", "failed", "cancelled"].includes(receipt.state)) {
            throw new ContractError("OperationConflict");
        }
        advance(record, "result", receipt, at);
        state.holds = state.holds.filter(hold => hold.operationId !== receipt.operationId);
    }

    static unknown(record: OperationRecord, at: UtcTimestamp, terminalResult?: Extract<TerminalWriteResult, { writeResult: "unknown" }>): void {
        requirePhase(record, "dispatching");
        const receipt: OperationReceipt = { operationId: record.request.operationId, state: "interrupted" };
        if (record.request.intent.name === terminalWriteOperation) receipt.result = terminalResult ?? { writeResult: "unknown" };
        advance(record, "effect-unknown", receipt, at);
    }

    static cancelBeforeDispatch(state: StoreState, record: OperationRecord, at: UtcTimestamp): void {
        const { operationId, intentDigest, authorizationBinding } = record.request;
        if (this.find(state, operationId) !== record || (record.phase !== "prepared" && record.phase !== "authorized")) {
            throw new ContractError("OperationConflict");
        }
        if (authorizationBinding.kind === "approval") {
            const approval = state.approvals.find(item => item.approvalId === authorizationBinding.approvalId &&
                item.operationId === operationId && item.intentDigest === intentDigest && item.permissionSnapshot.scopeId === record.scopeId);
            if (approval?.state === "approved" || approval?.state === "pending") approval.state = "cancelled";
        }
        record.history.push({ kind: "cancellation", state: "requested", at });
        advance(record, "result", { operationId, state: "cancelled" }, at);
    }

    static cancellation(record: OperationRecord, status: "requested" | "acknowledged" | "settled", at: UtcTimestamp): void {
        const entries = record.history.filter(entry => entry.kind === "cancellation");
        const expected = ["requested", "acknowledged", "settled"][entries.length];
        if (expected !== status || (status === "requested" && record.phase !== "dispatching") ||
            (status === "settled" && record.phase !== "result" && !record.history.some(entry => entry.kind === "verified"))) {
            throw new ContractError("OperationConflict");
        }
        record.history.push({ kind: "cancellation", state: status, at });
    }

    /** Append the trusted adapter's proof after the caller checks current authorization in this transaction. */
    static verify(
        state: StoreState, record: OperationRecord, outcome: "unexecuted" | "completed", evidence: string, actor: string, at: UtcTimestamp,
        terminalResult?: DefinitiveTerminalWrite,
    ): void {
        if (record.phase !== "effect-unknown" && !(outcome === "completed" && isPartialTerminalWrite(record)))
            throw new ContractError("RecoveryConflict");
        const { operationId } = record.request;
        if (this.find(state, operationId) !== record || record.history.some(entry => entry.kind === "verified") || !evidence.trim()) {
            throw new ContractError("RecoveryConflict");
        }
        record.history.push({ kind: "verified", outcome, evidence, actor, at, ...(terminalResult && { terminalResult }) });
        state.holds = state.holds.filter(hold => hold.operationId !== operationId);
    }

    recover(at: UtcTimestamp): void {
        this.#store.transaction(state => {
            for (const record of state.operations) {
                if (record.phase === "dispatching") OperationJournal.unknown(record, at);
            }
        });
    }
}
