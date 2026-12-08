import { createHash, randomUUID } from "node:crypto";
import { closeSync, openSync } from "node:fs";
import { basename, dirname, join, resolve } from "node:path";
import { DatabaseSync } from "node:sqlite";
import type { DatabaseSyncOptions } from "node:sqlite";
import { pathToFileURL } from "node:url";
import { canonicalize, ContractError, MAX_FRAME_BYTES, validateContract } from "../../contracts/src/index.ts";
import { reduceSession } from "../../contracts/src/session.ts";
import type {
    EventCursor, JsonValue, OperationReceipt, SessionEvent, SessionSnapshot, SnapshotPageReference, Uuid,
} from "../../contracts/src/index.ts";
import type { StoreBinding } from "./operations/types.ts";

const schemaVersion = 1;
const segmentCapacity = 64;
const defaultPageSize = 64;
const artifactKind = 1;

const schema = `CREATE TABLE meta (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    schema_version INTEGER NOT NULL,
    root_id TEXT NOT NULL,
    restore_generation TEXT NOT NULL
) STRICT;
CREATE TABLE streams (
    session_id TEXT PRIMARY KEY,
    stream_id TEXT NOT NULL,
    stream_epoch TEXT NOT NULL,
    next_sequence INTEGER NOT NULL,
    snapshot TEXT NOT NULL,
    snapshot_checksum TEXT NOT NULL
) STRICT;
CREATE TABLE events (
    stream_id TEXT NOT NULL,
    stream_epoch TEXT NOT NULL,
    sequence INTEGER NOT NULL,
    session_id TEXT NOT NULL,
    event_id TEXT NOT NULL,
    kind TEXT NOT NULL,
    segment INTEGER NOT NULL,
    payload TEXT NOT NULL,
    PRIMARY KEY (stream_id, stream_epoch, sequence)
) STRICT;
CREATE TABLE artifacts (
    ref TEXT PRIMARY KEY,
    digest TEXT NOT NULL,
    kind INTEGER NOT NULL,
    payload TEXT NOT NULL
) STRICT;
CREATE TABLE submissions (
    operation_id TEXT PRIMARY KEY,
    session_id TEXT NOT NULL,
    content_digest TEXT NOT NULL
) STRICT;
CREATE TABLE receipts (
    operation_id TEXT PRIMARY KEY,
    receipt TEXT NOT NULL
) STRICT`;

type DistributiveOmit<T, K extends PropertyKey> = T extends unknown ? Omit<T, K> : never;
const envelopeFields = ["protocolVersion", "eventId", "streamId", "streamEpoch", "sessionId", "sequence", "timestampUtc"] as const;
export type SessionEventInput = DistributiveOmit<SessionEvent, typeof envelopeFields[number]>;

function sha256(text: string): string {
    return createHash("sha256").update(text).digest("hex");
}

function corrupt(condition: unknown): asserts condition {
    if (!condition) throw new ContractError("StateCorrupt");
}

function sqlError(error: unknown): ContractError {
    if (error instanceof ContractError) return error;
    const errcode = typeof error === "object" && error && "errcode" in error ? error.errcode : undefined;
    if (typeof errcode === "number") {
        switch (errcode & 0xff) {
            case 5: case 6: return new ContractError("WriterLeaseStale");
            case 11: case 26: return new ContractError("StateCorrupt");
            case 3: case 8: case 14: return new ContractError("StorageUnavailable");
        }
    }
    return new ContractError("StorageWriteFailed");
}

function snapshotOf(row: Record<string, unknown>): SessionSnapshot {
    corrupt(typeof row.snapshot === "string" && typeof row.snapshot_checksum === "string" &&
        sha256(row.snapshot) === row.snapshot_checksum);
    return JSON.parse(row.snapshot as string) as SessionSnapshot;
}

function receiptOfEvent(event: SessionEvent): { operationId: Uuid; receipt: OperationReceipt } | undefined {
    if ("receipt" in event.payload) {
        const receipt = event.payload.receipt;
        if (event.kind === "settled" || event.kind === "accepted" || event.kind === "tool-result" || event.kind === "error") {
            return { operationId: receipt.operationId, receipt };
        }
    }
    return undefined;
}

export class SessionSubscription {
    readonly sessionId: Uuid;
    readonly #state: {
        queue: SessionEvent[]; frontier: EventCursor; capacity: number;
        status: "live" | "expired"; recovery: EventCursor;
    };
    readonly #detach: () => void;

    constructor(sessionId: Uuid, cursor: EventCursor, capacity: number, detach: () => void) {
        if (!Number.isSafeInteger(capacity) || capacity < 1 || capacity > 4096) throw new RangeError("Invalid subscription capacity");
        this.sessionId = sessionId;
        this.#state = { queue: [], frontier: { ...cursor }, capacity, status: "live", recovery: { ...cursor } };
        this.#detach = detach;
    }

    get status(): "live" | "expired" { return this.#state.status; }
    get recoveryCursor(): EventCursor { return { ...this.#state.recovery }; }
    get pending(): number { return this.#state.queue.length; }

    poll(): SessionEvent[] {
        return this.#state.queue.splice(0, this.#state.queue.length);
    }

    push(event: SessionEvent): void {
        if (this.#state.status !== "live") return;
        if (event.sessionId !== this.sessionId || event.sequence !== this.#state.frontier.sequence + 1) {
            this.#expire();
            return;
        }
        if (this.#state.queue.length === this.#state.capacity) {
            this.#expire();
            return;
        }
        this.#state.queue.push(event);
        this.#state.frontier = { streamId: event.streamId, streamEpoch: event.streamEpoch, sequence: event.sequence };
        this.#state.recovery = { ...this.#state.frontier };
    }

    #expire(): void {
        this.#state.status = "expired";
        this.#detach();
    }

    close(): void {
        this.#state.status = "expired";
        this.#detach();
    }
}

/** 单写者分段会话事件库：事件、派生收货索引与快照游标在同一事务提交。 */
export class SessionEventStore {
    #closed = false;
    readonly #db: DatabaseSync;
    readonly #binding: StoreBinding;
    readonly #subscriptions = new Set<SessionSubscription>();

    private constructor(db: DatabaseSync, binding: StoreBinding) {
        this.#db = db;
        this.#binding = binding;
    }

    get isClosed(): boolean { return this.#closed; }

    static create(path: string, binding: StoreBinding): SessionEventStore {
        return SessionEventStore.#start(path, binding, true);
    }

    static open(path: string, binding: StoreBinding): SessionEventStore {
        return SessionEventStore.#start(path, binding, false);
    }

    static #start(path: string, binding: StoreBinding, create: boolean): SessionEventStore {
        let database: DatabaseSync | undefined;
        const absolute = resolve(path);
        const file = join(dirname(absolute), basename(absolute));
        try {
            if (create) closeSync(openSync(file, "wx", 0o600));
            database = new DatabaseSync(pathToFileURL(file).href + "?mode=rw", { timeout: 0, defensive: true } as DatabaseSyncOptions);
            database.exec("PRAGMA trusted_schema = OFF; PRAGMA locking_mode = EXCLUSIVE; PRAGMA synchronous = EXTRA; BEGIN EXCLUSIVE");
            if (create) {
                database.exec(schema);
                database.prepare("INSERT INTO meta VALUES (1, ?, ?, ?)").run(schemaVersion, binding.rootId, binding.restoreGeneration);
            }
            const meta = database.prepare("SELECT schema_version, root_id, restore_generation FROM meta LIMIT 2").all();
            corrupt(meta.length === 1 && meta[0].schema_version === schemaVersion &&
                meta[0].root_id === binding.rootId && meta[0].restore_generation === binding.restoreGeneration);
            database.exec("COMMIT");
            return new SessionEventStore(database, structuredClone(binding));
        } catch (error) {
            database?.close();
            throw error instanceof ContractError ? error : sqlError(error);
        }
    }

    #requireOpen(): void {
        if (this.#closed) throw new ContractError("StorageUnavailable");
    }

    createSession(sessionId: Uuid): void {
        this.#requireOpen();
        validateContract("Uuid", sessionId);
        if (this.#stream(sessionId)) throw new ContractError("OperationConflict");
        const snapshot: SessionSnapshot = {
            sessionId, revision: 0, phase: "starting",
            cursor: { streamId: randomUUID(), streamEpoch: randomUUID(), sequence: 0 },
            inputCapabilities: { immediate: true, queue: false, steer: false },
            inputAccepting: true, admissionEpoch: 0,
            inputEntries: { items: [] }, submissions: { items: [] },
            currentOperations: { items: [] }, pendingApprovals: { items: [] }, terminalReceipts: { items: [] },
        };
        this.#write(store => {
            const payload = canonicalize(snapshot);
            store.prepare("INSERT INTO streams VALUES (?, ?, ?, 1, ?, ?)").run(
                sessionId, snapshot.cursor.streamId, snapshot.cursor.streamEpoch, payload, sha256(payload));
        });
    }

    hasSession(sessionId: Uuid): boolean {
        return this.#stream(sessionId) !== undefined;
    }

    /** 只读列出全部会话的身份与相位；恢复扫描不得借此恢复任何执行权。 */
    sessions(): Array<{ sessionId: Uuid; phase: SessionSnapshot["phase"] }> {
        this.#requireOpen();
        const rows = this.#db.prepare("SELECT session_id, snapshot, snapshot_checksum FROM streams ORDER BY session_id").all();
        return rows.map(row => {
            const state = snapshotOf(row as Record<string, unknown>);
            return { sessionId: state.sessionId, phase: state.phase };
        });
    }

    /** 追加事件并与快照、收货/提交索引原子提交；返回已编号事件。 */
    append(sessionId: Uuid, inputs: SessionEventInput[], options: { inputAccepting?: boolean } = {}): SessionEvent[] {
        this.#requireOpen();
        if (inputs.length === 0) return [];
        const events: SessionEvent[] = [];
        this.#write(store => {
            const row = store.prepare("SELECT stream_id, stream_epoch, next_sequence, snapshot, snapshot_checksum FROM streams WHERE session_id = ?").get(sessionId);
            corrupt(row !== undefined);
            let state = snapshotOf(row as Record<string, unknown>);
            let sequence = Number(row.next_sequence);
            for (const input of inputs) {
                const event = validateContract("SessionEvent", {
                    protocolVersion: 1, eventId: randomUUID(),
                    streamId: row.stream_id as string, streamEpoch: row.stream_epoch as string,
                    sessionId, sequence: sequence++, timestampUtc: new Date().toISOString(),
                    ...structuredClone(input),
                });
                if (event.kind === "input-invalidated") {
                    state = {
                        ...state,
                        cursor: { streamId: event.streamId, streamEpoch: event.streamEpoch, sequence: event.sequence },
                        revision: Math.max(state.revision, event.payload.revision),
                        admissionEpoch: Math.max(state.admissionEpoch, event.payload.admissionEpoch),
                        inputAccepting: options.inputAccepting ?? false,
                    };
                } else {
                    state = reduceSession(state, event);
                }
                events.push(event);
            }
            const payload = canonicalize(state);
            store.prepare("UPDATE streams SET next_sequence = ?, snapshot = ?, snapshot_checksum = ? WHERE session_id = ?")
                .run(sequence, payload, sha256(payload), sessionId);
            const insert = store.prepare("INSERT INTO events VALUES (?, ?, ?, ?, ?, ?, ?, ?)");
            const receipt = store.prepare("INSERT INTO receipts (operation_id, receipt) VALUES (?, ?) " +
                "ON CONFLICT(operation_id) DO UPDATE SET receipt = excluded.receipt");
            const submission = store.prepare("INSERT INTO submissions (operation_id, session_id, content_digest) VALUES (?, ?, ?)");
            for (const event of events) {
                insert.run(event.streamId, event.streamEpoch, event.sequence, event.sessionId, event.eventId,
                    event.kind, Math.floor((event.sequence - 1) / segmentCapacity), canonicalize(event));
                const indexed = receiptOfEvent(event);
                if (indexed) receipt.run(indexed.operationId, canonicalize(indexed.receipt));
                if (event.kind === "accepted" && event.payload.submission) {
                    const association = event.payload.submission;
                    submission.run(association.operationId, association.sessionId, association.submittedContentDigest);
                }
            }
        });
        for (const event of events) {
            for (const subscription of [...this.#subscriptions]) {
                if (subscription.sessionId === event.sessionId) subscription.push(event);
            }
        }
        return events;
    }

    /** 同进程服务读取完整投影；不得直接作为客户端 DTO（列表未分页）。 */
    inspect(sessionId: Uuid): SessionSnapshot {
        const row = this.#stream(sessionId);
        corrupt(row !== undefined);
        return snapshotOf(row as Record<string, unknown>);
    }

    /** 原子快照与游标；列表超过一页时在同一水位冻结后续页引用。 */
    serve(sessionId: Uuid, pageSize = defaultPageSize): SessionSnapshot {
        this.#requireOpen();
        if (!Number.isSafeInteger(pageSize) || pageSize < 1 || pageSize > 64) throw new RangeError("Invalid snapshot page size");
        const row = this.#stream(sessionId);
        corrupt(row !== undefined);
        const state = snapshotOf(row as Record<string, unknown>);
        const cursor: EventCursor = {
            streamId: row.stream_id as string, streamEpoch: row.stream_epoch as string,
            sequence: Number(row.next_sequence) - 1,
        };
        const served: SessionSnapshot = { ...structuredClone(state), cursor };
        const artifacts: Array<{ ref: string; digest: string; payload: string }> = [];
        const paginate = <T>(items: T[]): { items: T[]; nextPage?: SnapshotPageReference } => {
            if (items.length <= pageSize) return { items: structuredClone(items) };
            const chunks: T[][] = [];
            for (let start = pageSize; start < items.length; start += pageSize) chunks.push(items.slice(start, start + pageSize));
            let nextPage: SnapshotPageReference | undefined;
            for (let index = chunks.length - 1; index >= 0; index--) {
                const payload = canonicalize({
                    kind: artifactKind, atCursor: cursor, items: chunks[index],
                    ...(nextPage === undefined ? {} : { nextPage }),
                });
                const ref = randomUUID();
                artifacts.push({ ref, digest: sha256(payload), payload });
                nextPage = { ref, digest: sha256(payload), atCursor: cursor };
            }
            return { items: structuredClone(items.slice(0, pageSize)), nextPage };
        };
        served.inputEntries = paginate(state.inputEntries.items);
        served.submissions = paginate(state.submissions.items);
        served.currentOperations = paginate(state.currentOperations.items);
        served.pendingApprovals = paginate(state.pendingApprovals.items);
        served.terminalReceipts = paginate(state.terminalReceipts.items);
        validateContract("SessionSnapshot", served);
        if (artifacts.length > 0) {
            this.#write(store => {
                const insert = store.prepare("INSERT INTO artifacts VALUES (?, ?, ?, ?)");
                for (const artifact of artifacts) insert.run(artifact.ref, artifact.digest, artifactKind, artifact.payload);
            });
        }
        return served;
    }

    /** 读取一页已冻结的后续条目；摘要不符或缺失即 StateCorrupt。 */
    page(ref: Uuid, digest: string): { items: JsonValue[]; nextPage?: SnapshotPageReference; atCursor: EventCursor } {
        this.#requireOpen();
        const row = this.#db.prepare("SELECT digest, kind, payload FROM artifacts WHERE ref = ?").get(ref);
        corrupt(row !== undefined && row.kind === artifactKind && row.digest === digest && sha256(row.payload as string) === digest);
        return JSON.parse(row!.payload as string) as { items: JsonValue[]; nextPage?: SnapshotPageReference; atCursor: EventCursor };
    }

    /** 从游标读取连续事件；同水位按字节与条数分页。 */
    read(sessionId: Uuid, after: EventCursor, options: { limit?: number; maxBytes?: number } = {}): { events: SessionEvent[]; cursor: EventCursor } {
        this.#requireOpen();
        const limit = options.limit ?? 512;
        const maxBytes = options.maxBytes ?? MAX_FRAME_BYTES;
        if (!Number.isSafeInteger(limit) || limit < 1 || limit > 4096) throw new RangeError("Invalid event limit");
        if (!Number.isSafeInteger(maxBytes) || maxBytes < 1 || maxBytes > MAX_FRAME_BYTES) throw new RangeError("Invalid event byte limit");
        const row = this.#stream(sessionId);
        corrupt(row !== undefined);
        if (row.stream_id !== after.streamId || row.stream_epoch !== after.streamEpoch) throw new ContractError("StreamReset");
        const rows = this.#db.prepare("SELECT sequence, payload FROM events WHERE stream_id = ? AND stream_epoch = ? AND sequence > ? " +
            "ORDER BY sequence LIMIT ?").all(after.streamId, after.streamEpoch, after.sequence, limit);
        const events: SessionEvent[] = [];
        let bytes = 0;
        let expected = after.sequence + 1;
        for (const candidate of rows) {
            corrupt(Number(candidate.sequence) === expected);
            const size = Buffer.byteLength(candidate.payload as string, "utf8");
            if (events.length > 0 && bytes + size > maxBytes) break;
            corrupt(size <= MAX_FRAME_BYTES);
            events.push(JSON.parse(candidate.payload as string) as SessionEvent);
            bytes += size;
            expected++;
        }
        const last = events.at(-1);
        return {
            events,
            cursor: last ? { streamId: last.streamId, streamEpoch: last.streamEpoch, sequence: last.sequence } : { ...after },
        };
    }

    /** 先同步回放已有事件再接收实时事件；同一回合内注册，快照与订阅之间不丢事件。 */
    subscribe(sessionId: Uuid, after: EventCursor, capacity = 256): SessionSubscription {
        this.#requireOpen();
        const subscription = new SessionSubscription(sessionId, after, capacity,
            () => this.#subscriptions.delete(subscription));
        const replay = this.read(sessionId, after, { limit: 4096, maxBytes: MAX_FRAME_BYTES });
        let cursor: EventCursor = { ...after };
        for (const event of replay.events) {
            if (subscription.status !== "live") break;
            subscription.push(event);
            if (subscription.status === "live") {
                cursor = { streamId: event.streamId, streamEpoch: event.streamEpoch, sequence: event.sequence };
            }
        }
        if (subscription.status === "live") {
            // 回放受字节分页或容量限制时可能仍有后续：有界断开，客户端用恢复游标继续。
            if (this.read(sessionId, cursor, { limit: 1 }).events.length > 0) subscription.close();
            else this.#subscriptions.add(subscription);
        }
        return subscription;
    }

    receipt(operationId: Uuid): OperationReceipt | undefined {
        const row = this.#db.prepare("SELECT receipt FROM receipts WHERE operation_id = ?").get(operationId);
        return row === undefined ? undefined : JSON.parse(row.receipt as string) as OperationReceipt;
    }

    submissionDigest(operationId: Uuid): string | undefined {
        const row = this.#db.prepare("SELECT content_digest FROM submissions WHERE operation_id = ?").get(operationId);
        return row === undefined ? undefined : row.content_digest as string;
    }

    #stream(sessionId: Uuid): Record<string, unknown> | undefined {
        this.#requireOpen();
        return this.#db.prepare("SELECT stream_id, stream_epoch, next_sequence, snapshot, snapshot_checksum FROM streams WHERE session_id = ?")
            .get(sessionId) as Record<string, unknown> | undefined;
    }

    #write<T>(mutate: (store: DatabaseSync) => T): T {
        this.#requireOpen();
        let stage: "read" | "mutate" | "commit" = "read";
        try {
            this.#db.exec("BEGIN EXCLUSIVE");
            stage = "mutate";
            const result = mutate(this.#db);
            stage = "commit";
            this.#db.exec("COMMIT");
            return result;
        } catch (error) {
            let uncertain = stage === "commit";
            try {
                if (this.#db.isTransaction) this.#db.exec("ROLLBACK");
            } catch {
                uncertain = true;
            }
            if (uncertain) {
                this.#db.close();
                this.#closed = true;
                throw new ContractError("StorageWriteFailed");
            }
            throw error instanceof ContractError ? error : sqlError(error);
        }
    }

    close(): void {
        if (this.#closed) return;
        for (const subscription of [...this.#subscriptions]) subscription.close();
        this.#db.close();
        this.#closed = true;
    }
}

