import { createHash } from "node:crypto";
import { canonicalize, ContractError, validateContract } from "../../../contracts/src/index.ts";
import type {
    EventCursor, OperationErrorCode, OperationReceipt, RootOwnerBinding, Sha256, StopRootAndExitRequest, TerminalSnapshot,
    TerminalTarget, Uuid,
} from "../../../contracts/src/index.ts";
import type { SessionEventStore } from "../events.ts";
import type { AdmissionFence } from "../sessions.ts";
import type { TerminalService } from "../terminals/service.ts";
import type { ScreenState } from "../terminals/screen.ts";
import { checkedRootChildStop, checkedRootDrainIntent, checkedRootWriterReady, checkedRootWriterStop } from "./root-drain.ts";
import type { BoundRootControl, RootChildStop, RootDrainIntent, RootWriterStop } from "./root-drain.ts";

const terminalStates = new Set<OperationReceipt["state"]>(["succeeded", "failed", "cancelled"]);
const unsettledPhases = new Set(["running", "cancelling", "awaiting-approval"]);

export interface StopRootInput {
    owner: RootOwnerBinding;
    workspaceClaimId: Uuid;
    operationId: Uuid;
    /** Frozen F05 request digest; defaults to the canonical owner/root/claim/operation tuple digest. */
    requestDigest?: Sha256;
}

export interface ShutdownOutcome {
    operationId: Uuid;
    /**
     * True only after the child receipt is complete, every session/F05/terminal participant is
     * durably settled and a durable `writer-stopped` receipt was observed by this coordinator.
     * A live writer cannot observe the receipt for its own termination; `writerReady` reports the
     * non-durable acknowledgement and `unresolved` keeps `writer` until a surviving observer
     * reads the Host record.
     */
    complete: boolean;
    childStop: RootChildStop | null;
    writerStop: RootWriterStop | null;
    /** True only after the Host acknowledged `root.readyWriter` in this operation. */
    writerReady: boolean;
    /** Lost replies that were reconciled through a read-only query instead of a retried stop. */
    reconciled: Array<"beginDrain" | "stopChildren" | "stopWriter">;
    /** Participant labels that still block completion (`session:`/`operation:`/`terminal:`/`process:`/`writer`). */
    unresolved: string[];
    /** Real contract failures observed; resolved reconciliations are not errors. */
    errors: OperationErrorCode[];
}

export interface ShutdownObservation {
    operationId: Uuid;
    found: boolean;
    childStop: RootChildStop | null;
    writerStop: RootWriterStop | null;
    writerReady: boolean;
    errors: OperationErrorCode[];
}

/** Local per-root admission fence. Closing is monotonic: no reopen or inspection path flips it back. */
export class RootAdmissionGate implements AdmissionFence {
    #operationId: Uuid | undefined;

    get closed(): boolean { return this.#operationId !== undefined; }
    get operationId(): Uuid | undefined { return this.#operationId; }

    /** One shutdown operation owns the fence; a concurrent different operation is rejected, never merged. */
    close(operationId: Uuid): void {
        const id = validateContract("Uuid", operationId);
        if (this.#operationId !== undefined) {
            if (this.#operationId !== id) throw new ContractError("OperationConflict");
            return;
        }
        this.#operationId = id;
    }
}

/**
 * Durable terminal tail sink. `commitTailWatermark` may resolve only once the final output
 * watermark is committed through the writer's existing store; the coordinator never fakes it.
 */
export interface TerminalTail {
    commitTailWatermark(target: TerminalTarget): Promise<EventCursor>;
}

/** Adapter over the existing TerminalService: pump drain, watermark capture, durable commit, then exited projection. */
export function terminalTailWatermarks(terminals: TerminalService,
    commit: (target: TerminalTarget, snapshot: TerminalSnapshot, screen: ScreenState) => void | Promise<void>): TerminalTail {
    return {
        async commitTailWatermark(target: TerminalTarget): Promise<EventCursor> {
            const initial = terminals.snapshot(target);
            if (initial.phase === "recovery-required") throw new ContractError("OwnerRecoveryRequired");
            await terminals.drain(target);
            const { snapshot, screen } = terminals.tailSnapshot(target);
            await commit(target, snapshot, screen);
            // Projection only after the tail watermark is durable; it proves no Job emptiness by itself.
            terminals.markExited(target);
            return structuredClone(snapshot.outputCursor);
        },
    };
}

/** Product assembly: write the final screen and watermark into the same session ledger before exit projection. */
export function workspaceTerminalTails(terminals: TerminalService, store: SessionEventStore): TerminalTail {
    return terminalTailWatermarks(terminals,
        (target, snapshot, screen) => store.commitTerminalTail(target, { snapshot, screen }));
}

/** F05 ledger port supplied by the dispatcher owner; only a terminal receipt proves settlement. */
export interface RootOperationLedger {
    /** Synchronous conflict probe: any existing record (any tuple) already claims this id. */
    holds(operationId: Uuid): boolean;
    /** Non-terminal operations that must settle before the writer may stop. */
    pending(): Uuid[];
    cancel(operationId: Uuid): Promise<OperationReceipt> | OperationReceipt;
}

/** The coordinator only drives authoritative cancellation; it never starts a prompt or writes a receipt. */
export interface SessionSettlementPort {
    cancel(sessionId: Uuid, operationId: Uuid): Promise<OperationReceipt | undefined>;
}

export interface ShutdownCoordinatorOptions {
    control: BoundRootControl;
    gate: RootAdmissionGate;
    sessions: SessionEventStore;
    /** Must be constructed with the same gate; the coordinator cannot verify it. */
    service: SessionSettlementPort;
    /** Required whenever a stop must prove terminal tail output for frozen terminal targets. */
    tail?: TerminalTail;
    ledger?: RootOperationLedger;
}

interface FrozenStopRequest {
    owner: RootOwnerBinding;
    workspaceClaimId: Uuid;
    operationId: Uuid;
    digest: Sha256;
}

interface ShutdownOperation {
    request: FrozenStopRequest;
    intent: RootDrainIntent | null;
    childStop: RootChildStop | null;
    writerStop: RootWriterStop | null;
    writerReady: boolean;
    reconciled: Array<"beginDrain" | "stopChildren" | "stopWriter">;
    unresolved: Set<string>;
    errors: Set<OperationErrorCode>;
}

function freezeStopRequest(input: StopRootInput): FrozenStopRequest {
    if (!input || typeof input !== "object" || Array.isArray(input)) throw new ContractError("InvalidContract");
    const owner = structuredClone(validateContract("RootOwnerBinding", input.owner));
    const workspaceClaimId = validateContract("Uuid", input.workspaceClaimId);
    const operationId = validateContract("Uuid", input.operationId);
    const digest = input.requestDigest === undefined
        ? createHash("sha256").update(canonicalize({ owner, workspaceClaimId, operationId })).digest("hex")
        : validateContract("Sha256", input.requestDigest);
    return { owner, workspaceClaimId, operationId, digest };
}

function codeOf(error: unknown): OperationErrorCode {
    const code = error instanceof ContractError ? error.code : "HostAuthorityUnavailable";
    try {
        return validateContract("OperationErrorCode", code);
    } catch {
        return "HostAuthorityUnavailable";
    }
}

function operationOf(request: FrozenStopRequest): ShutdownOperation {
    return {
        request, intent: null, childStop: null, writerStop: null, writerReady: false,
        reconciled: [], unresolved: new Set(), errors: new Set(),
    };
}

function outcomeOf(operation: ShutdownOperation): ShutdownOutcome {
    const writer = operation.writerStop;
    const complete = writer !== null && writer.state === "writer-stopped" &&
        operation.unresolved.size === 0 && operation.errors.size === 0;
    return structuredClone({
        operationId: operation.request.operationId,
        complete,
        childStop: operation.childStop,
        writerStop: writer,
        writerReady: operation.writerReady,
        reconciled: [...new Set(operation.reconciled)],
        unresolved: [...operation.unresolved].sort(),
        errors: [...operation.errors].sort(),
    });
}

/**
 * F07 stopRootAndExit orchestration. The identity/conflict checks and the admission fence are
 * linearized synchronously before the first await; every later unknown keeps the root draining
 * and never stops the writer or reports durable success.
 */
export class ShutdownCoordinator {
    readonly #control: BoundRootControl;
    readonly #gate: RootAdmissionGate;
    readonly #sessions: SessionEventStore;
    readonly #service: SessionSettlementPort;
    readonly #tail?: TerminalTail;
    readonly #ledger?: RootOperationLedger;
    readonly #operations = new Map<Uuid, ShutdownOperation>();

    constructor(options: ShutdownCoordinatorOptions) {
        this.#control = options.control;
        this.#gate = options.gate;
        this.#sessions = options.sessions;
        this.#service = options.service;
        this.#tail = options.tail;
        this.#ledger = options.ledger;
    }

    get gate(): RootAdmissionGate { return this.#gate; }

    /**
     * Persist the durable Host fence under the caller's frozen OperationId, then stop children,
     * settle sessions/F05/terminal tails and finally stop the writer. A same-tuple replay is
     * read-only: it queries, never re-begins or re-stops.
     */
    async stop(input: StopRootInput): Promise<ShutdownOutcome> {
        const request = freezeStopRequest(input);
        // Synchronous conflict probe: foreign ledgers claiming this id are rejected before any
        // Host exchange and without touching the admission fence.
        this.#checkConflicts(request);
        const known = this.#operations.get(request.operationId);
        if (known) {
            // Reopen/replay never lifts the fence or re-dispatches stop effects; queries only.
            await this.#observe(known);
            return outcomeOf(known);
        }
        // A fresh foreign tuple must not fence the real root or send beginDrain through its pipe.
        this.#checkBinding(request);
        // The fence closes here, before the first await of this call: no runtime.start can slip in.
        this.#gate.close(request.operationId);
        const operation = operationOf(request);
        this.#operations.set(request.operationId, operation);
        return this.#run(operation);
    }

    /**
     * Product-shaped entry for the public StopRootAndExitRequest. The caller supplies the
     * command's OperationId; the immutable owner/workspace claim comes from the authenticated
     * control pipe, never from the request body. A foreign root tuple is rejected before fencing.
     */
    async stopAndExit(request: StopRootAndExitRequest, operationId: Uuid): Promise<ShutdownOutcome> {
        return this.stop(this.#frozenStopAndExit(request, operationId));
    }

    /**
     * Synchronous refusal boundary for callers that must not perform irreversible cleanup
     * (for example closing executor sessions) before the stop request is known to be accepted.
     * It applies the same identity and conflict checks as stopAndExit without fencing or I/O.
     */
    validateStopAndExit(request: StopRootAndExitRequest, operationId: Uuid): void {
        const input = this.#frozenStopAndExit(request, operationId);
        const frozen = freezeStopRequest(input);
        this.#checkConflicts(frozen);
        if (this.#operations.has(input.operationId)) return;
        this.#checkBinding(frozen);
    }

    #frozenStopAndExit(request: StopRootAndExitRequest, operationId: Uuid): StopRootInput {
        const id = validateContract("Uuid", operationId);
        let frozen: StopRootAndExitRequest;
        try {
            frozen = validateContract("StopRootAndExitRequest", request);
        } catch {
            throw new ContractError("InvalidContract");
        }
        const owner = this.#control.owner;
        if (frozen.rootId !== owner.rootId || frozen.restoreGeneration !== owner.restoreGeneration) {
            throw new ContractError("OwnerIdentityMismatch");
        }
        return { owner, workspaceClaimId: this.#control.workspaceClaimId, operationId: id };
    }

    /** Read-only status for a frozen operation; never fences, begins, stops or resumes anything. */
    async inspect(input: StopRootInput): Promise<ShutdownObservation> {
        const request = freezeStopRequest(input);
        const known = this.#operations.get(request.operationId);
        if (known) {
            if (known.request.digest !== request.digest ||
                canonicalize(known.request.owner) !== canonicalize(request.owner) ||
                known.request.workspaceClaimId !== request.workspaceClaimId) throw new ContractError("OperationConflict");
            await this.#observe(known);
            return {
                operationId: request.operationId, found: known.intent !== null,
                childStop: structuredClone(known.childStop), writerStop: structuredClone(known.writerStop),
                writerReady: known.writerReady, errors: [...known.errors].sort(),
            };
        }
        this.#checkBinding(request);
        const operation = operationOf(request);
        await this.#observe(operation);
        return {
            operationId: request.operationId, found: operation.intent !== null,
            childStop: structuredClone(operation.childStop), writerStop: structuredClone(operation.writerStop),
            writerReady: operation.writerReady, errors: [...operation.errors].sort(),
        };
    }

    #checkBinding(request: FrozenStopRequest): void {
        if (request.workspaceClaimId !== this.#control.workspaceClaimId ||
            canonicalize(request.owner) !== canonicalize(this.#control.owner)) {
            throw new ContractError("OwnerIdentityMismatch");
        }
    }

    #checkConflicts(request: FrozenStopRequest): void {
        const operationId = request.operationId;
        if (this.#sessions.receipt(operationId) !== undefined || this.#sessions.submission(operationId) !== undefined) {
            throw new ContractError("OperationConflict");
        }
        if (this.#ledger?.holds(operationId)) throw new ContractError("OperationConflict");
        const known = this.#operations.get(operationId);
        if (known && (known.request.digest !== request.digest ||
            canonicalize(known.request.owner) !== canonicalize(request.owner) ||
            known.request.workspaceClaimId !== request.workspaceClaimId)) throw new ContractError("OperationConflict");
    }

    async #run(operation: ShutdownOperation): Promise<ShutdownOutcome> {
        try {
            const intent = await this.#begin(operation);
            // A durable F05 ledger is required to discover and settle queued work. Without it,
            // keep the Host barrier but do not stop any children or claim successful shutdown.
            if (!this.#ledger) {
                operation.unresolved.add("operation-ledger-unavailable");
                return outcomeOf(operation);
            }
            const childStop = await this.#stopChildren(operation, intent);
            if (childStop.state !== "children-stopped") {
                for (const id of childStop.unresolvedProcessClaimIds) operation.unresolved.add(`process:${id}`);
                for (const target of childStop.unresolvedTerminalTargets) operation.unresolved.add(`terminal:${target.terminalId}`);
                if (childStop.processRecordError !== null) operation.errors.add(validateContract("OperationErrorCode", childStop.processRecordError));
                return outcomeOf(operation);
            }
            await this.#settle(operation, childStop);
            // Any unresolved participant or durability error keeps the writer alive and the root draining.
            if (operation.unresolved.size > 0 || operation.errors.size > 0) return outcomeOf(operation);
            await this.#stopWriter(operation);
        } catch (error) {
            operation.errors.add(codeOf(error));
        }
        return outcomeOf(operation);
    }

    async #begin(operation: ShutdownOperation): Promise<RootDrainIntent> {
        const { operationId, owner, workspaceClaimId } = operation.request;
        let result: unknown;
        try {
            result = await this.#control.dispatch({ name: "root.beginDrain", operationId });
        } catch (error) {
            // A lost begin ACK may already be durable; reconcile by query only, never re-begin.
            if (!(error instanceof ContractError) || error.code !== "HostAuthorityUnavailable") throw error;
            operation.reconciled.push("beginDrain");
            result = await this.#control.dispatch({ name: "root.queryDrain", operationId });
        }
        const intent = checkedRootDrainIntent(result, owner, workspaceClaimId, operationId);
        operation.intent = intent;
        return intent;
    }

    async #stopChildren(operation: ShutdownOperation, intent: RootDrainIntent): Promise<RootChildStop> {
        const { operationId, workspaceClaimId } = operation.request;
        let result: unknown;
        try {
            result = await this.#control.dispatch({ name: "root.stopChildren", operationId });
        } catch (error) {
            // A lost child-stop reply is queried once; the stop is never sent twice.
            if (!(error instanceof ContractError) || error.code !== "HostAuthorityUnavailable") throw error;
            operation.reconciled.push("stopChildren");
            result = await this.#control.dispatch({ name: "root.queryChildren", operationId });
        }
        const childStop = checkedRootChildStop(result, workspaceClaimId, intent);
        operation.childStop = childStop;
        // The writer stop is only admitted under the intent that carries this complete partition.
        intent.childStop = structuredClone(childStop);
        return childStop;
    }

    async #settle(operation: ShutdownOperation, childStop: RootChildStop): Promise<void> {
        await this.#settleSessions(operation);
        await this.#settleLedger(operation);
        await this.#settleTerminals(operation, childStop);
    }

    async #settleSessions(operation: ShutdownOperation): Promise<void> {
        for (const { sessionId } of this.#sessions.sessions()) {
            const state = this.#sessions.inspect(sessionId);
            const pending = state.currentOperations.items.filter(receipt => !terminalStates.has(receipt.state));
            for (const receipt of pending) {
                try {
                    // Concurrent user cancel and shutdown share one pending runtime cancel inside SessionService.
                    const settled = await this.#service.cancel(sessionId, receipt.operationId);
                    const durable = this.#sessions.receipt(receipt.operationId);
                    if (!settled || !terminalStates.has(settled.state) || !durable || canonicalize(durable) !== canonicalize(settled)) {
                        operation.unresolved.add(`session:${sessionId}:${receipt.operationId}`);
                    }
                } catch {
                    operation.unresolved.add(`session:${sessionId}:${receipt.operationId}`);
                }
            }
            const after = this.#sessions.inspect(sessionId);
            if (after.currentOperations.items.some(item => !terminalStates.has(item.state)) || unsettledPhases.has(after.phase)) {
                operation.unresolved.add(`session:${sessionId}`);
            }
        }
    }

    async #settleLedger(operation: ShutdownOperation): Promise<void> {
        const ledger = this.#ledger;
        if (!ledger) return;
        for (const operationId of ledger.pending()) {
            try {
                const receipt = await ledger.cancel(operationId);
                if (!receipt || !terminalStates.has(receipt.state)) operation.unresolved.add(`operation:${operationId}`);
            } catch {
                operation.unresolved.add(`operation:${operationId}`);
            }
        }
        // A cancel acknowledgement alone is not settlement; anything still pending stays unresolved.
        for (const operationId of ledger.pending()) operation.unresolved.add(`operation:${operationId}`);
    }

    async #settleTerminals(operation: ShutdownOperation, childStop: RootChildStop): Promise<void> {
        if (childStop.stoppedTerminalTargets.length === 0) return;
        const tail = this.#tail;
        if (!tail) {
            // Without a durable tail sink the final watermark cannot be proven; never fake it.
            for (const target of childStop.stoppedTerminalTargets) operation.unresolved.add(`terminal:${target.terminalId}`);
            return;
        }
        for (const target of childStop.stoppedTerminalTargets) {
            try {
                await tail.commitTailWatermark(target);
            } catch {
                operation.unresolved.add(`terminal:${target.terminalId}`);
            }
        }
    }

    async #stopWriter(operation: ShutdownOperation): Promise<void> {
        const { operationId, workspaceClaimId } = operation.request;
        const intent = operation.intent;
        const childStop = operation.childStop;
        if (!intent || !childStop || childStop.state !== "children-stopped") throw new ContractError("OperationConflict");
        if (intent.writerStop !== undefined) {
            this.#recordWriterStop(operation, checkedRootWriterStop(intent.writerStop, workspaceClaimId, intent));
            return;
        }
        try {
            checkedRootWriterReady(await this.#control.dispatch({ name: "root.readyWriter", operationId }), workspaceClaimId);
            operation.writerReady = true;
        } catch (error) {
            if (!(error instanceof ContractError) ||
                (error.code !== "HostAuthorityUnavailable" && error.code !== "OperationConflict")) throw error;
            // The Host stops the writer only after the pipe closes. A lost readiness reply may
            // therefore mean the writer is already being terminated; only a read-only intent
            // query can reveal a receipt that a prior observer persisted. Never claim the stop
            // from the non-durable acknowledgement itself.
            await this.#reconcileWriterReceipt(operation);
        }
        if (operation.writerStop === null) operation.unresolved.add("writer");
    }

    #recordWriterStop(operation: ShutdownOperation, writerStop: RootWriterStop): void {
        operation.writerStop = writerStop;
        if (writerStop.state === "writer-stopped") {
            operation.unresolved.delete("writer");
            return;
        }
        operation.unresolved.add("writer");
        if (writerStop.fenceError !== null) operation.errors.add(validateContract("OperationErrorCode", writerStop.fenceError));
        if (writerStop.processRecordError !== null) operation.errors.add(validateContract("OperationErrorCode", writerStop.processRecordError));
    }

    /** Read-only: the writer itself cannot query the receipt after the Host has stopped it. */
    async #reconcileWriterReceipt(operation: ShutdownOperation): Promise<void> {
        const { operationId, owner, workspaceClaimId } = operation.request;
        try {
            const intent = checkedRootDrainIntent(
                await this.#control.dispatch({ name: "root.queryDrain", operationId }), owner, workspaceClaimId, operationId);
            operation.intent = intent;
            if (intent.childStop !== undefined) operation.childStop = structuredClone(intent.childStop);
            if (intent.writerStop !== undefined) {
                this.#recordWriterStop(operation, checkedRootWriterStop(intent.writerStop, workspaceClaimId, intent));
                if (!operation.reconciled.includes("stopWriter")) operation.reconciled.push("stopWriter");
            }
        } catch (error) {
            // A transport miss is not knowledge; a contract failure is. Leave the writer unresolved.
            if (!(error instanceof ContractError) || error.code !== "HostAuthorityUnavailable") {
                operation.errors.add(codeOf(error));
            }
        }
    }

    /** Read-only reconciliation: queryDrain → queryChildren → queryWriter; never begin or stop. */
    async #observe(operation: ShutdownOperation): Promise<void> {
        const { operationId, owner, workspaceClaimId } = operation.request;
        let intent: RootDrainIntent;
        try {
            intent = checkedRootDrainIntent(await this.#control.dispatch({ name: "root.queryDrain", operationId }),
                owner, workspaceClaimId, operationId);
        } catch (error) {
            operation.errors.add(codeOf(error));
            return;
        }
        operation.intent = intent;
        if (operation.childStop === null && intent.childStop !== undefined) operation.childStop = structuredClone(intent.childStop);
        if (operation.childStop === null) {
            try {
                const receipt = checkedRootChildStop(await this.#control.dispatch({ name: "root.queryChildren", operationId }),
                    workspaceClaimId, intent);
                operation.childStop = receipt;
                intent.childStop = structuredClone(receipt);
            } catch (error) {
                if (codeOf(error) !== "OperationConflict") operation.errors.add(codeOf(error));
                return;
            }
        }
        if (operation.childStop.state !== "children-stopped") return;
        if (operation.writerStop === null && intent.writerStop !== undefined) {
            this.#recordWriterStop(operation, checkedRootWriterStop(intent.writerStop, workspaceClaimId, intent));
        }
    }
}
