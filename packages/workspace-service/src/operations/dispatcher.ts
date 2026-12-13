import { createHash } from "node:crypto";
import { canonicalize, ContractError, validateContract } from "../../../contracts/src/index.ts";
import type { OperationReceipt, Sha256, TerminalWriteRequest, TerminalWriteResult, UtcTimestamp, Uuid } from "../../../contracts/src/index.ts";
import type { AdmissionFence } from "../sessions.ts";
import type { WorkspaceStore } from "../store.ts";
import { authorizeDispatch, matchesRevocation, requireOperationControl, requireOperationRead } from "./authorization.ts";
import type { CheckCurrent, CurrentCredentialSource, OperationContext, RevocationRequest } from "./authorization.ts";
import { assertNoSecretFields, freezeJson, freezeOperationRequest, isOperationId, projectOperationRequest } from "./digests.ts";
import { OperationJournal } from "./journal.ts";
import type { AuthorizationBinding, DispatchDecision, FrozenOperationRequest, OperationRecord, OperationRequest, StoreState } from "./types.ts";
import { checkedTerminalResult, checkTerminalAdmission, isPartialTerminalWrite, terminalResourceKey, terminalTargetFromKey, terminalWriteOperation } from "./terminal.ts";
import type { CommittedTerminalWrite, DefinitiveTerminalWrite, TerminalWriteAdapter } from "./terminal.ts";

export interface DispatcherOptions {
    effect: (request: FrozenOperationRequest, decision: DispatchDecision) => OperationReceipt | Promise<OperationReceipt>;
    checkCurrent: CheckCurrent;
    /** Live credential service view; when omitted, the persisted snapshot in StoreState is used. */
    credentialSource?: CurrentCredentialSource;
    terminal?: TerminalWriteAdapter;
    now?: () => UtcTimestamp;
    /** Fixture barrier before the serialized admission transaction. */
    beforeAdmission?: (request: FrozenOperationRequest) => void | Promise<void>;
    /** Trusted recovery adapter resolves and checks the evidence digest against the original operation. */
    verifyEvidence?: (request: FrozenOperationRequest, evidence: string) => "unexecuted" | "completed" | undefined;
    /** Local root admission fence; once closed no new operation or terminal write is admitted. */
    fence?: AdmissionFence;
    /**
     * Cross-ledger reservation probe: a persisted root-drain intent already owns this id.
     * Checked synchronously before the first write; a hold observed during beforeAdmission
     * cancels the held operation like the fence does.
     */
    reserved?: (operationId: Uuid) => boolean;
}

function requireRecord(state: StoreState, operationId: Uuid): OperationRecord {
    const record = OperationJournal.find(state, operationId);
    if (!record) throw new ContractError("OperationConflict");
    return record;
}

function requestCancellation(record: OperationRecord, at: UtcTimestamp): void {
    if (record.phase === "dispatching" && !record.history.some(entry => entry.kind === "cancellation")) {
        OperationJournal.cancellation(record, "requested", at);
    }
}

function settleCancellation(record: OperationRecord, at: UtcTimestamp): void {
    const latest = record.history.findLast(entry => entry.kind === "cancellation");
    if (latest?.state === "acknowledged") OperationJournal.cancellation(record, "settled", at);
}

function validateRevocation(input: RevocationRequest): void {
    const label = (value: unknown): boolean => typeof value === "string" && value.length > 0 &&
        value.length <= 1024 && value.trim() === value;
    canonicalize(input);
    if (!label(input.scopeId) || !Array.isArray(input.revokedSources) || !input.revokedSources.every(label) ||
        !Array.isArray(input.revokedCapabilities) || !input.revokedCapabilities.every(label)) {
        throw new ContractError("InvalidInput");
    }
}

export class OperationDispatcher {
    readonly #store: WorkspaceStore;
    readonly #options: DispatcherOptions;

    constructor(store: WorkspaceStore, options: DispatcherOptions) {
        this.#store = store;
        this.#options = { ...options };
    }

    #now(): UtcTimestamp {
        return validateContract("UtcTimestamp", this.#options.now?.() ?? new Date().toISOString());
    }

    status(context: OperationContext, operationId: Uuid): OperationReceipt | undefined {
        const state = this.#store.read();
        requireOperationRead(state, context);
        if (!isOperationId(operationId)) throw new ContractError("InvalidInput");
        const record = OperationJournal.find(state, operationId);
        if (record) requireOperationRead(state, context, record);
        return record?.receipt;
    }

    submit(context: OperationContext, input: OperationRequest): Promise<OperationReceipt> {
        return this.#submit(context, input);
    }

    async submitTerminalWrite(context: OperationContext & { clientId: Uuid }, operationId: Uuid, payload: TerminalWriteRequest,
        authorizationBinding: AuthorizationBinding, definitionDigest: Sha256, configurationDigest: Sha256): Promise<OperationReceipt> {
        const clientId = validateContract("Uuid", context.clientId);
        if (typeof payload?.bytesBase64 !== "string" || payload.bytesBase64.length > 349_528) throw new ContractError("InvalidContract");
        const write = freezeJson(validateContract("TerminalWriteRequest", JSON.parse(canonicalize(payload))));
        const { target, writerLeaseId, writerLeaseEpoch, inputSequence, bytesDigest, bytesBase64 } = write;
        if (target.rootId !== context.binding.rootId || target.restoreGeneration !== context.binding.restoreGeneration)
            throw new ContractError("PermissionDenied");
        return this.#submit(context, {
            operationId, authorizationBinding,
            intent: { name: terminalWriteOperation, parameters: { writerLeaseId, byteLength: Buffer.byteLength(bytesBase64, "base64") },
                resourceKeys: [terminalResourceKey(target)], contentDigest: bytesDigest, definitionDigest, configurationDigest,
                preconditions: { writerLeaseEpoch, inputSequence } },
        }, { write, clientId });
    }

    async #submit(context: OperationContext, input: OperationRequest,
        terminalInput?: { write: TerminalWriteRequest; clientId: Uuid }): Promise<OperationReceipt> {
        const caller = structuredClone(context);
        const snapshot = this.#store.read();
        requireOperationRead(snapshot, caller);
        const { request, verifyDigests } = projectOperationRequest(input);
        if (request.intent.name === terminalWriteOperation && !terminalInput) throw new ContractError("InvalidInput");
        const existing = OperationJournal.find(snapshot, request.operationId);
        if (existing) {
            requireOperationRead(snapshot, caller, existing);
            if (existing.request.requestDigest !== request.requestDigest) throw new ContractError("OperationConflict");
            verifyDigests();
            return existing.receipt;
        }

        verifyDigests();
        if (this.#options.reserved?.(request.operationId)) throw new ContractError("OperationConflict");
        if (this.#options.fence?.closed) throw new ContractError("ResourceBusy");
        if (terminalInput) {
            const { write, clientId } = terminalInput;
            const terminal = this.#options.terminal;
            if (!terminal) throw new ContractError("HostAuthorityUnavailable");
            const admission = this.#store.transaction(state => {
                requireOperationRead(state, caller);
                const at = this.#now();
                const record = OperationJournal.prepare(state, request, caller.scopeId, caller.actor, at);
                if (caller.source !== undefined) record.source = caller.source;
                if (caller.capability !== undefined) record.capability = caller.capability;
                if (this.#options.reserved?.(request.operationId) || this.#options.fence?.closed) {
                    OperationJournal.cancelBeforeDispatch(state, record, at);
                    return undefined;
                }
                OperationJournal.authorize(record, at);
                const evaluated = authorizeDispatch(state, record, at, this.#options.checkCurrent, this.#options.credentialSource);
                if (evaluated.allow)
                    checkTerminalAdmission(state, terminal.getState(write.target), clientId, write);
                if (!OperationJournal.admit(state, record, evaluated)) return undefined;
                record.terminalClientId = clientId;
                const { target, writerLeaseId, writerLeaseEpoch, inputSequence, bytesDigest, bytesBase64 } = write;
                const committed: CommittedTerminalWrite = { target, writerLeaseId, writerLeaseEpoch, operationId: record.request.operationId,
                    inputSequence, bytesDigest, byteLength: Buffer.byteLength(bytesBase64, "base64") };
                return { decision: evaluated, committed };
            });
            if (admission) await this.#execute(request, freezeJson(admission.decision),
                { terminal, write, clientId, committed: freezeJson(admission.committed) });
            return this.status(caller, request.operationId)!;
        }
        this.#store.transaction(state => {
            requireOperationRead(state, caller);
            const record = OperationJournal.prepare(state, request, caller.scopeId, caller.actor, this.#now());
            if (caller.source !== undefined) record.source = caller.source;
            if (caller.capability !== undefined) record.capability = caller.capability;
        });
        this.#store.transaction(state => OperationJournal.authorize(requireRecord(state, request.operationId), this.#now()));

        if (this.#options.beforeAdmission) await this.#options.beforeAdmission(request);

        const decision = this.#store.transaction(state => {
            const record = requireRecord(state, request.operationId);
            if (record.phase === "result" && record.receipt.state === "cancelled") return undefined;
            if (this.#options.reserved?.(record.request.operationId)) {
                OperationJournal.cancelBeforeDispatch(state, record, this.#now());
                return undefined;
            }
            if (this.#options.fence?.closed) {
                OperationJournal.cancelBeforeDispatch(state, record, this.#now());
                return undefined;
            }
            const evaluated = authorizeDispatch(state, record, this.#now(), this.#options.checkCurrent, this.#options.credentialSource);
            return OperationJournal.admit(state, record, evaluated) ? evaluated : undefined;
        });
        if (decision) await this.#execute(request, freezeJson(decision));
        return this.status(caller, request.operationId)!;
    }

    async #execute(request: FrozenOperationRequest, decision: DispatchDecision,
        terminalWrite?: { terminal: TerminalWriteAdapter; write: TerminalWriteRequest; clientId: Uuid; committed: CommittedTerminalWrite }): Promise<void> {
        const { operationId } = request;
        let result: OperationReceipt | undefined;
        let uncertain: Extract<TerminalWriteResult, { writeResult: "unknown" }> | undefined;
        try {
            let reported: OperationReceipt;
            if (terminalWrite) {
                const { terminal, write, clientId, committed } = terminalWrite;
                const outcome = checkedTerminalResult(JSON.parse(canonicalize(await terminal.write(committed, write, clientId))),
                    committed.byteLength);
                if (outcome.writeResult === "unknown") uncertain = outcome;
                reported = { operationId, state: outcome.writeResult === "written" ? "succeeded" :
                    outcome.writeResult === "unknown" ? "interrupted" : "failed", result: outcome };
            } else {
                reported = await this.#options.effect(request, decision);
            }
            const detached: unknown = JSON.parse(canonicalize(reported));
            const receipt = validateContract("OperationReceipt", detached);
            assertNoSecretFields(receipt.result);
            if (receipt.operationId === operationId && ["succeeded", "failed", "cancelled"].includes(receipt.state)) {
                result = receipt;
            }
        } catch {
            // A thrown or malformed adapter response leaves execution uncertain.
        }

        if (result) {
            const authoritativeReceipt = result;
            try {
                this.#store.transaction(state => {
                    const record = requireRecord(state, operationId);
                    const at = this.#now();
                    OperationJournal.result(state, record, authoritativeReceipt, at);
                    settleCancellation(record, at);
                });
                return;
            } catch (error) {
                // Only a confirmed rollback leaves this writer open. An uncertain commit
                // must be reopened and queried before touching its durable receipt.
                if (this.#store.isClosed || !(error instanceof ContractError) ||
                    !["StorageCapacityExceeded", "StorageWriteFailed"].includes(error.code)) throw error;
            }
        }

        this.#store.transaction(state => OperationJournal.unknown(requireRecord(state, operationId), this.#now(), uncertain));
    }

    /** Apply a trusted permission-service event in admission's transaction domain. */
    revoke(input: RevocationRequest, options: { revokeRead?: boolean } = {}): number {
        validateRevocation(input);
        return this.#store.transaction(state => {
            const policy = state.policies.find(item => item.scopeId === input.scopeId);
            if (!policy) throw new ContractError("PermissionDenied");
            if (policy.epoch === Number.MAX_SAFE_INTEGER) throw new ContractError("InvalidInput");
            const wholeScope = input.revokedSources.length === 0 && input.revokedCapabilities.length === 0;
            policy.epoch++;
            policy.revokedSources = [...new Set([...policy.revokedSources, ...input.revokedSources])];
            policy.revokedCapabilities = [...new Set([...policy.revokedCapabilities, ...input.revokedCapabilities])];
            if (wholeScope) policy.canDispatch = false;
            if (options.revokeRead) policy.canRead = false;
            for (const approval of state.approvals) {
                if (approval.permissionSnapshot.scopeId === input.scopeId && ["pending", "approved"].includes(approval.state)) {
                    approval.state = "revoked";
                }
            }
            const at = this.#now();
            for (const record of state.operations) {
                if (record.scopeId === input.scopeId && (wholeScope || matchesRevocation(record, input))) requestCancellation(record, at);
            }
            return policy.epoch;
        });
    }

    requestCancellation(context: OperationContext, operationId: Uuid): OperationReceipt {
        return this.#store.transaction(state => {
            requireOperationRead(state, context);
            const record = requireRecord(state, operationId);
            requireOperationControl(state, context, record);
            const at = this.#now();
            if (record.phase === "prepared" || record.phase === "authorized") {
                OperationJournal.cancelBeforeDispatch(state, record, at);
            } else {
                requestCancellation(record, at);
            }
            return record.receipt;
        });
    }

    /** Internal signal from the effect adapter associated with this operation. */
    acknowledgeCancellation(operationId: Uuid): void {
        this.#store.transaction(state => {
            const record = requireRecord(state, operationId);
            const at = this.#now();
            OperationJournal.cancellation(record, "acknowledged", at);
            if (record.phase === "result" || record.history.some(entry => entry.kind === "verified")) settleCancellation(record, at);
        });
    }

    /** Reconcile a lost Host acknowledgement without re-dispatching or replacing the original receipt. */
    async reconcileTerminalWrite(context: OperationContext, operationId: Uuid): Promise<DefinitiveTerminalWrite> {
        const caller = structuredClone(context);
        if (!isOperationId(operationId)) throw new ContractError("InvalidInput");
        const requireUnknownTerminal = (state: StoreState) => {
            requireOperationRead(state, caller);
            const record = requireRecord(state, operationId);
            requireOperationControl(state, caller, record);
            if (record.phase !== "effect-unknown" || record.request.intent.name !== terminalWriteOperation)
                throw new ContractError("RecoveryConflict");
            const verified = record.history.find(entry => entry.kind === "verified");
            if (verified && !verified.terminalResult) throw new ContractError("RecoveryConflict");
            return { record, recovered: verified?.terminalResult };
        };
        const { record, recovered } = requireUnknownTerminal(this.#store.read());
        if (recovered) return recovered;
        const clientId = record.terminalClientId;
        if (!clientId) throw new ContractError("EvidenceIncomplete");
        const adapter = this.#options.terminal;
        if (!adapter?.queryWrite) throw new ContractError("HostAuthorityUnavailable");
        const { resourceKeys, contentDigest, parameters, preconditions } = record.request.intent;
        // WorkspaceStore validates these fields on read for every admitted terminal operation.
        const { writerLeaseId, byteLength } = parameters as { writerLeaseId: Uuid; byteLength: number };
        const reservation = freezeJson<CommittedTerminalWrite>({ operationId, target: terminalTargetFromKey(resourceKeys[0]),
            writerLeaseId, byteLength, bytesDigest: contentDigest!, writerLeaseEpoch: preconditions.writerLeaseEpoch,
            inputSequence: preconditions.inputSequence });
        const result = checkedTerminalResult(JSON.parse(canonicalize(await adapter.queryWrite(reservation, clientId))), byteLength);
        const original = checkedTerminalResult(record.receipt.result, byteLength);
        if ((result.writeResult !== "written" && result.writeResult !== "rejected") ||
            (result.writeResult === "rejected" && original.writtenBytes)) throw new ContractError("EvidenceIncomplete");
        const proof = createHash("sha256").update(canonicalize({ reservation, clientId, result })).digest("hex");
        return this.#store.transaction(state => {
            const { record: current, recovered: settled } = requireUnknownTerminal(state);
            if (settled) return settled;
            const at = this.#now();
            OperationJournal.verify(state, current, "completed", proof, caller.actor, at, result);
            settleCancellation(current, at);
            return result;
        });
    }

    verify(context: OperationContext, operationId: Uuid, evidence: string): OperationReceipt {
        return this.#store.transaction(state => {
            requireOperationRead(state, context);
            const record = requireRecord(state, operationId);
            requireOperationControl(state, context, record);
            const partial = isPartialTerminalWrite(record);
            if (record.phase !== "effect-unknown" && !partial) throw new ContractError("RecoveryConflict");
            const proof = validateContract("Sha256", evidence);
            const outcome = this.#options.verifyEvidence?.(freezeOperationRequest(record.request), proof);
            if (outcome !== "unexecuted" && outcome !== "completed") throw new ContractError("EvidenceIncomplete");
            if (partial && outcome !== "completed") throw new ContractError("EvidenceIncomplete");
            const at = this.#now();
            OperationJournal.verify(state, record, outcome, proof, context.actor, at);
            settleCancellation(record, at);
            return record.receipt;
        });
    }
}
