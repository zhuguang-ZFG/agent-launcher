import { decodeContract, validateContract } from "./index.ts";
import { canonicalize, ContractError } from "./json.ts";
import type { ConnectionState, EventCursor, OperationReceipt } from "./operations.ts";
import type { SessionEvent, SessionSnapshot } from "./session-types.ts";
import { equalCursor, terminalState } from "./semantics.ts";

const knownKinds = new Set([
    "ready", "state", "input-invalidated", "accepted", "text", "tool-candidate", "model-terminal", "model-usage",
    "tool-start", "tool-update", "tool-result", "approval", "settled", "metadata", "error",
]);

function checkCursor(cursor: EventCursor, event: EventCursor): boolean {
    if (event.streamId !== cursor.streamId || event.streamEpoch !== cursor.streamEpoch) {
        throw new ContractError("StreamReset");
    }
    if (event.sequence <= cursor.sequence) return false;
    if (event.sequence !== cursor.sequence + 1) throw new ContractError("EventGap");
    return true;
}

function isAuthority(event: SessionEvent): event is Extract<SessionEvent, { kind: "ready" | "state" }> {
    return event.kind === "ready" || event.kind === "state";
}

function advanceCursor(current: SessionSnapshot, event: SessionEvent): SessionSnapshot {
    // A reference at the prior watermark cannot be relabelled with the event's watermark.
    if ([current.currentOperations, current.terminalReceipts, current.pendingApprovals, current.inputEntries, current.submissions]
        .some(page => page.nextPage)) {
        throw new ContractError("CursorExpired");
    }
    const { streamId, streamEpoch, sequence } = event;
    return { ...current, cursor: { streamId, streamEpoch, sequence } };
}

function inputProjection(snapshot: SessionSnapshot): unknown[] {
    return [snapshot.admissionEpoch, snapshot.inputAccepting, snapshot.inputCapabilities, snapshot.inputEntries, snapshot.submissions];
}

function project(current: SessionSnapshot, event: SessionEvent): SessionSnapshot {
    if (event.kind === "input-invalidated") throw new ContractError("CursorExpired");
    // 索引元数据是 revision CAS 事件：不与 attempt 关联，也不进入操作回执清单。
    if (event.kind === "metadata") {
        if (event.payload.revision !== current.revision + 1) throw new ContractError("SessionRevisionStale");
        return { ...advanceCursor(current, event), revision: event.payload.revision };
    }
    if (isAuthority(event)) {
        if (event.payload.revision <= current.revision) return current;
    } else if (event.attemptId !== current.attemptId) {
        return current;
    }

    const state = advanceCursor(current, event);
    if (isAuthority(event)) {
        return {
            ...state, revision: event.payload.revision, phase: event.payload.phase,
            ...(event.attemptId === undefined ? {} : { attemptId: event.attemptId }),
        };
    }

    if ("receipt" in event.payload) {
        const receipt = event.payload.receipt;
        const id = receipt.operationId;
        const existingTerminal = current.terminalReceipts.items.find(item => item.operationId === id);
        if (existingTerminal) return state;
        const existing = current.currentOperations.items.find(item => item.operationId === id);
        if (receipt.state === "accepted" && existing?.state !== undefined && existing.state !== "accepted") return state;
        const remaining = current.currentOperations.items.filter(item => item.operationId !== id);
        if (terminalState(receipt.state)) {
            state.currentOperations = { items: remaining };
            state.terminalReceipts = { items: [...current.terminalReceipts.items, receipt] };
        } else {
            state.currentOperations = { items: [...remaining, receipt] };
        }
    }
    if (event.kind === "accepted" && event.payload.submission) {
        const submission = event.payload.submission;
        const items = current.submissions.items.filter(item => item.operationId !== submission.operationId);
        state.submissions = { items: [...items, submission] };
    }
    if (event.kind === "approval") {
        const approval = event.payload.approval;
        const items = current.pendingApprovals.items.filter(item => item.approvalId !== approval.approvalId);
        if (approval.state === "pending" || approval.state === "approved") items.push(approval);
        state.pendingApprovals = { items };
    }
    return state;
}

export function reduceSession(current: SessionSnapshot, event: SessionEvent): SessionSnapshot {
    validateContract("SessionEvent", event);
    if (event.sessionId !== current.sessionId) throw new ContractError("StreamReset");
    if (!checkCursor(current.cursor, event)) return current;
    const next = project(current, event);
    return next === current ? advanceCursor(current, event) : next;
}

export class SessionReceiver {
    #snapshot: SessionSnapshot;
    #receivedCursor: EventCursor;
    #seenEvents = new Set<string>();
    #retiredAttempts = new Set<string>();
    #attemptHistoryIncomplete = false;
    #inputFloor?: { revision: number; admissionEpoch: number };
    #connectionState: ConnectionState = "connected";
    #dedupLimit: number;

    constructor(snapshot: SessionSnapshot, dedupLimit = 4096) {
        if (!Number.isSafeInteger(dedupLimit) || dedupLimit < 1 || dedupLimit > 65536) throw new RangeError("Invalid deduplication limit");
        this.#snapshot = structuredClone(validateContract("SessionSnapshot", snapshot));
        this.#receivedCursor = this.#snapshot.cursor;
        this.#dedupLimit = dedupLimit;
    }

    get snapshot(): SessionSnapshot { return structuredClone(this.#snapshot); }
    get receivedCursor(): EventCursor { return { ...this.#receivedCursor }; }
    get connectionState(): ConnectionState { return this.#connectionState; }
    get stale(): boolean { return this.#connectionState !== "connected"; }
    get inputAccepting(): boolean { return !this.stale && this.#snapshot.inputAccepting; }

    disconnect(): void {
        this.#connectionState = "disconnected";
    }

    install(snapshot: SessionSnapshot): void {
        const next = structuredClone(validateContract("SessionSnapshot", snapshot));
        if (next.sessionId !== this.#snapshot.sessionId) throw new ContractError("StreamReset");
        const current = this.#receivedCursor;
        const sameEpoch = next.cursor.streamId === current.streamId && next.cursor.streamEpoch === current.streamEpoch;
        if (sameEpoch && next.cursor.sequence < current.sequence) throw new ContractError("CursorExpired");
        if (next.revision < this.#snapshot.revision || next.admissionEpoch < this.#snapshot.admissionEpoch) {
            throw new ContractError("CursorExpired");
        }
        if (next.revision === this.#snapshot.revision && equalCursor(next.cursor, this.#snapshot.cursor) &&
            canonicalize(inputProjection(next)) !== canonicalize(inputProjection(this.#snapshot))) {
            throw new ContractError("CursorExpired");
        }
        if (this.#inputFloor &&
            (next.revision < this.#inputFloor.revision || next.admissionEpoch < this.#inputFloor.admissionEpoch)) {
            throw new ContractError("CursorExpired");
        }
        if (sameEpoch) {
            if (next.attemptId !== this.#snapshot.attemptId && next.revision === this.#snapshot.revision) {
                throw new ContractError("CursorExpired");
            }
            if (next.attemptId && this.#retiredAttempts.has(next.attemptId)) throw new ContractError("CursorExpired");
            this.#retireAttempt(next, true);
        } else {
            this.#retiredAttempts.clear();
            this.#attemptHistoryIncomplete = false;
        }
        this.#snapshot = next;
        this.#receivedCursor = next.cursor;
        this.#seenEvents.clear();
        this.#inputFloor = undefined;
        this.#connectionState = "connected";
    }

    #retireAttempt(next: SessionSnapshot, fromSnapshot = false): void {
        const previous = this.#snapshot.attemptId;
        if (previous && next.attemptId !== previous) {
            if (this.#retiredAttempts.size === this.#dedupLimit) {
                if (!fromSnapshot) throw new ContractError("CursorExpired");
                const oldest = this.#retiredAttempts.values().next().value!;
                this.#retiredAttempts.delete(oldest);
                this.#attemptHistoryIncomplete = true;
            }
            this.#retiredAttempts.add(previous);
        }
    }

    receive(bytes: Uint8Array | string): "applied" | "ignored" {
        if (this.stale) throw new ContractError("ResyncRequired");
        try {
            const envelope = decodeContract("EventEnvelope", bytes);
            if (envelope.sessionId !== this.#snapshot.sessionId) throw new ContractError("StreamReset");
            if (!knownKinds.has(envelope.kind)) throw new ContractError("UnknownEvent");
            const event = decodeContract("SessionEvent", bytes);
            if (!checkCursor(this.#receivedCursor, event)) return "ignored";
            const seen = this.#seenEvents.has(event.eventId);
            const { streamId, streamEpoch, sequence } = event;
            const received = { streamId, streamEpoch, sequence };
            if (!seen && event.kind === "input-invalidated") {
                this.#receivedCursor = received;
                this.#inputFloor = {
                    revision: Math.max(this.#snapshot.revision, event.payload.revision),
                    admissionEpoch: Math.max(this.#snapshot.admissionEpoch, event.payload.admissionEpoch),
                };
                throw new ContractError("CursorExpired");
            }
            if (!seen && this.#seenEvents.size === this.#dedupLimit) throw new ContractError("CursorExpired");

            const retired = isAuthority(event) && event.attemptId !== undefined && this.#retiredAttempts.has(event.attemptId);
            const previous = this.#snapshot;
            if (!seen && !retired && this.#attemptHistoryIncomplete && isAuthority(event) &&
                event.payload.revision > previous.revision && event.attemptId !== undefined && event.attemptId !== previous.attemptId) {
                throw new ContractError("CursorExpired");
            }
            const next = seen || retired ? previous : project(previous, event);
            this.#retireAttempt(next);
            this.#seenEvents.add(event.eventId);
            this.#snapshot = next;
            this.#receivedCursor = received;
            return next === previous ? "ignored" : "applied";
        } catch (error) {
            if (error instanceof ContractError && ["StreamReset", "EventGap", "CursorExpired", "UnknownEvent"].includes(error.code)) {
                this.#connectionState = "resyncing";
            }
            throw error;
        }
    }
}

export type ReceiptState = OperationReceipt["state"];

