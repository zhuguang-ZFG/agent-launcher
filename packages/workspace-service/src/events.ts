import { createHash, randomUUID } from "node:crypto";
import { closeSync, openSync, realpathSync } from "node:fs";
import { resolve } from "node:path";
import { DatabaseSync } from "node:sqlite";
import type { DatabaseSyncOptions } from "node:sqlite";
import { pathToFileURL } from "node:url";
import { canonicalize, ContractError, MAX_FRAME_BYTES, validateContract } from "../../contracts/src/index.ts";
import { reduceSession } from "../../contracts/src/session.ts";
import type {
    EventCursor, JsonValue, OperationReceipt, ProjectRootBinding, SessionEvent, SessionSnapshot, SnapshotPageReference,
    TerminalSnapshot, TerminalTarget, Uuid,
} from "../../contracts/src/index.ts";
import type { StoreBinding } from "./operations/types.ts";
import { screenFormatVersion } from "./terminals/screen.ts";
import type { ScreenState } from "./terminals/screen.ts";

const schemaVersion = 4;
const segmentCapacity = 64;
const defaultPageSize = 64;
const artifactKind = 1;
/** 快照与任务树分页共用同一 artifacts 种类；消费方读取时按摘要校验。 */
export { artifactKind as sessionArtifactKind };
const terminalTailTable = `CREATE TABLE terminal_tails (
    root_id TEXT NOT NULL,
    restore_generation TEXT NOT NULL,
    terminal_id TEXT NOT NULL,
    terminal_generation INTEGER NOT NULL,
    process_claim_id TEXT NOT NULL,
    snapshot TEXT NOT NULL,
    snapshot_checksum TEXT NOT NULL,
    screen TEXT NOT NULL,
    screen_checksum TEXT NOT NULL,
    PRIMARY KEY (root_id, restore_generation, terminal_id, terminal_generation, process_claim_id)
) STRICT;`;
const taskTreeTable = `CREATE TABLE task_trees (
    tree_id TEXT PRIMARY KEY,
    revision INTEGER NOT NULL,
    payload TEXT NOT NULL,
    checksum TEXT NOT NULL
) STRICT;`;

export interface TerminalTailRecord {
    snapshot: TerminalSnapshot;
    screen: ScreenState;
}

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
) STRICT;
CREATE TABLE session_meta (
    session_id TEXT PRIMARY KEY,
    project_id TEXT NOT NULL,
    target_id TEXT NOT NULL,
    title TEXT NOT NULL,
    created_at TEXT NOT NULL
) STRICT;
CREATE TABLE session_index (
    session_id TEXT PRIMARY KEY,
    project_id TEXT NOT NULL,
    target_id TEXT NOT NULL,
    title TEXT NOT NULL,
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL,
    archived_at TEXT,
    revision INTEGER NOT NULL,
    cursor_stream TEXT NOT NULL,
    cursor_epoch TEXT NOT NULL,
    cursor_sequence INTEGER NOT NULL
) STRICT;
CREATE TABLE session_messages (
    session_id TEXT NOT NULL,
    sequence INTEGER NOT NULL,
    text TEXT NOT NULL,
    PRIMARY KEY (session_id, sequence)
) STRICT;
CREATE TABLE index_meta (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    revision INTEGER NOT NULL
) STRICT;
${terminalTailTable}
${taskTreeTable}`;

type DistributiveOmit<T, K extends PropertyKey> = T extends unknown ? Omit<T, K> : never;
const envelopeFields = ["protocolVersion", "eventId", "streamId", "streamEpoch", "sessionId", "sequence", "timestampUtc"] as const;
export type SessionEventInput = DistributiveOmit<SessionEvent, typeof envelopeFields[number]>;

export interface SessionAttributes {
    projectId?: Uuid;
    targetId?: Uuid;
    title?: string;
}

export interface SessionHistoryQuery {
    projectId?: Uuid;
    targetId?: Uuid;
    text?: string;
    updatedAfter?: string;
    updatedBefore?: string;
    includeArchived?: boolean;
    cursor?: string;
    limit?: number;
}

/** 当前调用者的历史读取上下文；由 F12/F05 在认证 SID 与根绑定后提供。 */
export interface SessionHistoryAccess {
    rootId: Uuid;
    restoreGeneration: Uuid;
    userSid: string;
    project: ProjectRootBinding;
    /** 当前 principal 可读的会话集合；空集合表示无读取权。 */
    readableSessionIds: readonly Uuid[];
}

export interface SessionIndexEntry {
    sessionId: Uuid;
    projectId: Uuid;
    targetId: Uuid;
    title: string;
    createdAt: string;
    updatedAt: string;
    archivedAt?: string;
    revision: number;
    cursor: EventCursor;
}

export interface SessionHistoryPage {
    sessions: SessionIndexEntry[];
    nextCursor?: string;
    historyIndexRevision: number;
    stale: boolean;
}

export interface SessionRename {
    operationId: Uuid;
    expectedRevision: number;
    title: string;
}

export interface SessionArchive {
    operationId: Uuid;
    expectedRevision: number;
    archived: boolean;
}

const nilUuid: Uuid = "00000000-0000-0000-0000-000000000000";

interface HistoryCursor {
    revision: number;
    filter: string;
    updatedAt: string;
    sessionId: Uuid;
}

function escapeLike(text: string): string {
    return text.replace(/[\\%_]/g, match => `\\${match}`);
}

function encodeHistoryCursor(cursor: HistoryCursor): string {
    return Buffer.from(JSON.stringify({ v: 1, ...cursor }), "utf8").toString("base64url");
}

function decodeHistoryCursor(encoded: string): HistoryCursor {
    let value: Record<string, unknown>;
    try {
        value = JSON.parse(Buffer.from(encoded, "base64url").toString("utf8")) as Record<string, unknown>;
    } catch {
        throw new ContractError("InvalidContract");
    }
    if (typeof value !== "object" || value === null || value.v !== 1 || !Number.isSafeInteger(value.revision) ||
        typeof value.filter !== "string" || !/^[a-f0-9]{64}$/.test(value.filter) ||
        typeof value.updatedAt !== "string" || typeof value.sessionId !== "string") {
        throw new ContractError("InvalidContract");
    }
    validateContract("Uuid", value.sessionId);
    validateContract("UtcTimestamp", value.updatedAt);
    return {
        revision: value.revision as number, filter: value.filter,
        updatedAt: value.updatedAt, sessionId: value.sessionId as Uuid,
    };
}

function sha256(text: string): string {
    return createHash("sha256").update(text).digest("hex");
}

function corrupt(condition: unknown): asserts condition {
    if (!condition) throw new ContractError("StateCorrupt");
}

/** 迁移只补缺失的表；模拟旧版账本或部分升级的账本都不应因此拒绝打开。 */
function ensureTable(database: DatabaseSync, name: string, ddl: string): void {
    if (database.prepare("SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = ?").get(name) === undefined) {
        database.exec(ddl);
    }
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

function taskTreeValue(row: Record<string, unknown>): JsonValue {
    corrupt(typeof row.payload === "string" && typeof row.checksum === "string" && sha256(row.payload) === row.checksum);
    let value: unknown;
    try {
        value = JSON.parse(row.payload as string);
    } catch {
        throw new ContractError("StateCorrupt");
    }
    corrupt(value !== null && typeof value === "object" && !Array.isArray(value) &&
        (value as Record<string, unknown>).revision === Number(row.revision));
    return value as JsonValue;
}

function receiptOfEvent(event: SessionEvent): { operationId: Uuid; receipt: OperationReceipt } | undefined {
    if ("receipt" in event.payload) {
        const receipt = event.payload.receipt;
        if (event.kind === "settled" || event.kind === "accepted" || event.kind === "tool-result" ||
            event.kind === "metadata" || event.kind === "error") {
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
    readonly #path: string;
    readonly #binding: StoreBinding;
    readonly #subscriptions = new Set<SessionSubscription>();

    private constructor(db: DatabaseSync, path: string, binding: StoreBinding) {
        this.#db = db;
        this.#path = path;
        this.#binding = binding;
    }

    get isClosed(): boolean { return this.#closed; }

    /** The ledger file this writer actually opened; owner-scope checks cannot trust a lexical path. */
    get path(): string { return this.#path; }

    /** True when this ledger was opened for the same physical root tuple. */
    belongsTo(binding: StoreBinding): boolean {
        return binding.rootId === this.#binding.rootId &&
            binding.restoreGeneration === this.#binding.restoreGeneration &&
            (this.#binding.userSid === undefined || binding.userSid === this.#binding.userSid);
    }

    static create(path: string, binding: StoreBinding): SessionEventStore {
        return SessionEventStore.#start(path, binding, true);
    }

    static open(path: string, binding: StoreBinding): SessionEventStore {
        return SessionEventStore.#start(path, binding, false);
    }

    static #start(path: string, binding: StoreBinding, create: boolean): SessionEventStore {
        let database: DatabaseSync | undefined;
        const absolute = resolve(path);
        try {
            if (create) closeSync(openSync(absolute, "wx", 0o600));
            const file = realpathSync.native(absolute);
            database = new DatabaseSync(pathToFileURL(file).href + "?mode=rw", { timeout: 0, defensive: true } as DatabaseSyncOptions);
            database.exec("PRAGMA trusted_schema = OFF; PRAGMA locking_mode = EXCLUSIVE; PRAGMA synchronous = EXTRA; BEGIN EXCLUSIVE");
            if (create) {
                database.exec(schema);
                database.prepare("INSERT INTO meta VALUES (1, ?, ?, ?)").run(schemaVersion, binding.rootId, binding.restoreGeneration);
                database.prepare("INSERT INTO index_meta VALUES (1, 0)").run();
            }
            const meta = database.prepare("SELECT schema_version, root_id, restore_generation FROM meta LIMIT 2").all();
            corrupt(meta.length === 1 && meta[0].root_id === binding.rootId && meta[0].restore_generation === binding.restoreGeneration);
            const storedVersion = Number(meta[0].schema_version);
            corrupt(storedVersion === 2 || storedVersion === 3 || storedVersion === schemaVersion);
            if (storedVersion === 2) ensureTable(database, "terminal_tails", terminalTailTable);
            if (storedVersion === 2 || storedVersion === 3) {
                ensureTable(database, "task_trees", taskTreeTable);
                database.prepare("UPDATE meta SET schema_version = ? WHERE id = 1").run(schemaVersion);
            }
            const migrated = database.prepare("SELECT schema_version FROM meta WHERE id = 1").get();
            corrupt(migrated !== undefined && Number(migrated.schema_version) === schemaVersion);
            database.exec("COMMIT");
            return new SessionEventStore(database, file, structuredClone(binding));
        } catch (error) {
            database?.close();
            throw error instanceof ContractError ? error : sqlError(error);
        }
    }

    #requireOpen(): void {
        if (this.#closed) throw new ContractError("StorageUnavailable");
    }

    createSession(sessionId: Uuid, attributes: SessionAttributes = {}): void {
        this.#requireOpen();
        validateContract("Uuid", sessionId);
        const projectId = attributes.projectId ?? nilUuid;
        const targetId = attributes.targetId ?? nilUuid;
        validateContract("Uuid", projectId);
        validateContract("Uuid", targetId);
        const title = attributes.title ?? "";
        if (typeof title !== "string" || title.length > 200) throw new ContractError("InvalidContract");
        if (this.#stream(sessionId)) throw new ContractError("OperationConflict");
        const createdAt = new Date().toISOString();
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
            const cursor = snapshot.cursor;
            store.prepare("INSERT INTO streams VALUES (?, ?, ?, 1, ?, ?)").run(
                sessionId, cursor.streamId, cursor.streamEpoch, payload, sha256(payload));
            store.prepare("INSERT INTO session_meta VALUES (?, ?, ?, ?, ?)").run(sessionId, projectId, targetId, title, createdAt);
            store.prepare("INSERT INTO session_index VALUES (?, ?, ?, ?, ?, ?, NULL, 0, ?, ?, 0)").run(
                sessionId, projectId, targetId, title, createdAt, createdAt, cursor.streamId, cursor.streamEpoch);
            store.prepare("UPDATE index_meta SET revision = revision + 1 WHERE id = 1").run();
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
        const events = this.#write(store => this.#appendEvents(store, sessionId, inputs, options));
        this.#notify(events);
        return events;
    }

    #appendEvents(store: DatabaseSync, sessionId: Uuid, inputs: SessionEventInput[],
        options: { inputAccepting?: boolean }): SessionEvent[] {
        const row = store.prepare("SELECT stream_id, stream_epoch, next_sequence, snapshot, snapshot_checksum FROM streams WHERE session_id = ?").get(sessionId);
        corrupt(row !== undefined);
        let state = snapshotOf(row as Record<string, unknown>);
        let sequence = Number(row!.next_sequence);
        const events: SessionEvent[] = [];
        const projectedReceipts = new Map<Uuid, OperationReceipt>();
        const projectedSubmissions = new Set<Uuid>();
        const receiptOwners = new Map<Uuid, { sessionId: Uuid; metadata: boolean }>();
        const receiptSnapshots = store.prepare("SELECT session_id, snapshot, snapshot_checksum FROM streams WHERE " +
            "EXISTS (SELECT 1 FROM json_each(snapshot, '$.currentOperations.items') WHERE json_extract(value, '$.operationId') = ?) OR " +
            "EXISTS (SELECT 1 FROM json_each(snapshot, '$.terminalReceipts.items') WHERE json_extract(value, '$.operationId') = ?)");
        const receiptMetadata = store.prepare("SELECT session_id FROM events WHERE kind = 'metadata' " +
            "AND json_extract(payload, '$.payload.receipt.operationId') = ?");
        for (const input of inputs) {
            const event = validateContract("SessionEvent", {
                protocolVersion: 1, eventId: randomUUID(),
                streamId: row!.stream_id as string, streamEpoch: row!.stream_epoch as string,
                sessionId, sequence: sequence++, timestampUtc: new Date().toISOString(),
                ...structuredClone(input),
            });
            const receiptApplies = event.kind === "metadata" || ("attemptId" in event && event.attemptId === state.attemptId);
            const indexed = receiptOfEvent(event);
            if (indexed && receiptApplies) {
                let owner = receiptOwners.get(indexed.operationId);
                if (!owner && this.receipt(indexed.operationId)) {
                    // Raw events also contain deliberately ignored old attempts.
                    // Only a validated authoritative projection can establish ownership.
                    const snapshots = receiptSnapshots.all(indexed.operationId, indexed.operationId);
                    const metadata = receiptMetadata.all(indexed.operationId);
                    corrupt(snapshots.length + metadata.length === 1);
                    if (snapshots.length) {
                        const original = snapshotOf(snapshots[0]);
                        corrupt(original.sessionId === snapshots[0].session_id);
                        owner = { sessionId: original.sessionId, metadata: false };
                    } else {
                        owner = { sessionId: metadata[0].session_id as string, metadata: true };
                    }
                }
                if (owner && (owner.sessionId !== sessionId || owner.metadata || event.kind === "metadata")) {
                    throw new ContractError("OperationConflict");
                }
                receiptOwners.set(indexed.operationId, { sessionId, metadata: event.kind === "metadata" });
            }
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
            if (indexed && receiptApplies) {
                // The reducer can ignore a late or regressive receipt. Persist its
                // authoritative projection, never the unconditionally received payload.
                const projected = event.kind === "metadata" ? indexed.receipt :
                    state.terminalReceipts.items.find(item => item.operationId === indexed.operationId) ??
                    state.currentOperations.items.find(item => item.operationId === indexed.operationId);
                if (projected) projectedReceipts.set(event.eventId, projected);
            }
            if (event.kind === "accepted" && event.payload.submission && receiptApplies &&
                state.submissions.items.some(item => item.operationId === event.operationId)) {
                const association = event.payload.submission;
                const existing = this.submission(association.operationId);
                if (existing && (existing.sessionId !== association.sessionId || existing.contentDigest !== association.submittedContentDigest)) {
                    throw new ContractError("OperationConflict");
                }
                if (!existing) projectedSubmissions.add(event.eventId);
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
        const message = store.prepare("INSERT INTO session_messages (session_id, sequence, text) VALUES (?, ?, ?)");
        const title = store.prepare("UPDATE session_index SET title = ? WHERE session_id = ?");
        const archived = store.prepare("UPDATE session_index SET archived_at = ? WHERE session_id = ?");
        const project = store.prepare("UPDATE session_index SET project_id = ? WHERE session_id = ?");
        const target = store.prepare("UPDATE session_index SET target_id = ? WHERE session_id = ?");
        for (const event of events) {
            insert.run(event.streamId, event.streamEpoch, event.sequence, event.sessionId, event.eventId,
                event.kind, Math.floor((event.sequence - 1) / segmentCapacity), canonicalize(event));
            const projected = projectedReceipts.get(event.eventId);
            if (projected) receipt.run(projected.operationId, canonicalize(projected));
            if (event.kind === "accepted" && event.payload.submission && projectedSubmissions.has(event.eventId)) {
                const association = event.payload.submission;
                submission.run(association.operationId, association.sessionId, association.submittedContentDigest);
            }
            if (event.kind === "text") message.run(event.sessionId, event.sequence, event.payload.text);
            if (event.kind === "metadata") {
                if (event.payload.title !== undefined) title.run(event.payload.title, event.sessionId);
                if (event.payload.archived !== undefined) {
                    archived.run(event.payload.archived ? event.timestampUtc : null, event.sessionId);
                }
                if (event.payload.projectId !== undefined) project.run(event.payload.projectId, event.sessionId);
                if (event.payload.targetId !== undefined) target.run(event.payload.targetId, event.sessionId);
            }
        }
        const last = events[events.length - 1];
        const changed = store.prepare("UPDATE session_index SET revision = ?, updated_at = ?, cursor_stream = ?, cursor_epoch = ?, " +
            "cursor_sequence = ? WHERE session_id = ?")
            .run(state.revision, last.timestampUtc, state.cursor.streamId, state.cursor.streamEpoch, state.cursor.sequence, sessionId);
        corrupt(Number(changed.changes) === 1);
        store.prepare("UPDATE index_meta SET revision = revision + 1 WHERE id = 1").run();
        return events;
    }

    #notify(events: SessionEvent[]): void {
        for (const event of events) {
            for (const subscription of [...this.#subscriptions]) {
                if (subscription.sessionId === event.sessionId) subscription.push(event);
            }
        }
    }

    historyIndexRevision(): number {
        this.#requireOpen();
        const row = this.#db.prepare("SELECT revision FROM index_meta WHERE id = 1").get();
        corrupt(row !== undefined);
        return Number(row!.revision);
    }

    #checkedHistoryAccess(access: SessionHistoryAccess, query: SessionHistoryQuery): SessionHistoryAccess {
        if (access.rootId !== this.#binding.rootId || access.restoreGeneration !== this.#binding.restoreGeneration)
            throw new ContractError("OwnerIdentityMismatch");
        if (typeof access.userSid !== "string" || access.userSid.length < 1 || access.userSid.length > 256)
            throw new ContractError("InvalidContract");
        if (this.#binding.userSid === undefined || access.userSid !== this.#binding.userSid)
            throw new ContractError("OwnerIdentityMismatch");
        const project = validateContract("ProjectRootBinding", access.project);
        if (query.projectId !== undefined && query.projectId !== project.projectId)
            throw new ContractError("OwnerIdentityMismatch");
        if (!Array.isArray(access.readableSessionIds) || access.readableSessionIds.length > 4096)
            throw new ContractError("InvalidContract");
        for (const sessionId of access.readableSessionIds) validateContract("Uuid", sessionId);
        return { ...access, project, readableSessionIds: [...new Set(access.readableSessionIds)].sort() };
    }

    /** 历史索引只读分页：过滤器与排序水位绑定不透明游标，索引变化即 CursorExpired。 */
    listHistory(query: SessionHistoryQuery = {}, access?: SessionHistoryAccess): SessionHistoryPage {
        this.#requireOpen();
        const scope = access === undefined ? undefined : this.#checkedHistoryAccess(access, query);
        const limit = query.limit ?? 32;
        if (!Number.isSafeInteger(limit) || limit < 1 || limit > 64) throw new RangeError("Invalid history limit");
        if (query.projectId !== undefined) validateContract("Uuid", query.projectId);
        if (query.targetId !== undefined) validateContract("Uuid", query.targetId);
        if (query.text !== undefined && (typeof query.text !== "string" || query.text.length < 1 || query.text.length > 200)) {
            throw new ContractError("InvalidContract");
        }
        if (query.updatedAfter !== undefined) validateContract("UtcTimestamp", query.updatedAfter);
        if (query.updatedBefore !== undefined) validateContract("UtcTimestamp", query.updatedBefore);
        if (query.includeArchived !== undefined && typeof query.includeArchived !== "boolean") throw new ContractError("InvalidContract");
        const projectId = scope?.project.projectId ?? query.projectId;
        const filterDigest = sha256(canonicalize({
            projectId: projectId ?? null, targetId: query.targetId ?? null,
            text: query.text ?? null, updatedAfter: query.updatedAfter ?? null, updatedBefore: query.updatedBefore ?? null,
            includeArchived: query.includeArchived === true,
            access: scope === undefined ? null : {
                rootId: scope.rootId, restoreGeneration: scope.restoreGeneration, userSid: scope.userSid,
                projectId: scope.project.projectId, readableSessionIds: scope.readableSessionIds,
            },
        }));
        const historyIndexRevision = this.historyIndexRevision();
        let cursor: HistoryCursor | undefined;
        if (query.cursor !== undefined) {
            if (typeof query.cursor !== "string") throw new ContractError("InvalidContract");
            cursor = decodeHistoryCursor(query.cursor);
            if (cursor.revision !== historyIndexRevision || cursor.filter !== filterDigest) {
                throw new ContractError("CursorExpired");
            }
        }
        const conditions: string[] = [];
        const parameters: Array<string | number> = [];
        if (projectId !== undefined) { conditions.push("i.project_id = ?"); parameters.push(projectId); }
        if (query.targetId !== undefined) { conditions.push("i.target_id = ?"); parameters.push(query.targetId); }
        if (scope !== undefined) {
            if (scope.readableSessionIds.length === 0) conditions.push("0");
            else {
                conditions.push(`i.session_id IN (${scope.readableSessionIds.map(() => "?").join(", ")})`);
                parameters.push(...scope.readableSessionIds);
            }
        }
        if (query.updatedAfter !== undefined) { conditions.push("i.updated_at >= ?"); parameters.push(query.updatedAfter); }
        if (query.updatedBefore !== undefined) { conditions.push("i.updated_at <= ?"); parameters.push(query.updatedBefore); }
        if (query.includeArchived !== true) conditions.push("i.archived_at IS NULL");
        if (query.text !== undefined) {
            const pattern = `%${escapeLike(query.text)}%`;
            conditions.push("(i.title LIKE ? ESCAPE '\\' OR EXISTS (SELECT 1 FROM session_messages m " +
                "WHERE m.session_id = i.session_id AND m.text LIKE ? ESCAPE '\\'))");
            parameters.push(pattern, pattern);
        }
        if (cursor) {
            conditions.push("(i.updated_at < ? OR (i.updated_at = ? AND i.session_id > ?))");
            parameters.push(cursor.updatedAt, cursor.updatedAt, cursor.sessionId);
        }
        const where = conditions.length === 0 ? "" : `WHERE ${conditions.join(" AND ")}`;
        const rows = this.#db.prepare("SELECT session_id, project_id, target_id, title, created_at, updated_at, archived_at, revision, " +
            "cursor_stream, cursor_epoch, cursor_sequence FROM session_index i " + where +
            " ORDER BY i.updated_at DESC, i.session_id ASC LIMIT ?").all(...parameters, limit + 1) as Array<Record<string, unknown>>;
        const sessions = rows.slice(0, limit).map(row => ({
            sessionId: row.session_id as Uuid, projectId: row.project_id as Uuid, targetId: row.target_id as Uuid,
            title: row.title as string, createdAt: row.created_at as string, updatedAt: row.updated_at as string,
            ...(row.archived_at === null ? {} : { archivedAt: row.archived_at as string }),
            revision: Number(row.revision),
            cursor: {
                streamId: row.cursor_stream as Uuid, streamEpoch: row.cursor_epoch as Uuid,
                sequence: Number(row.cursor_sequence),
            },
        }));
        const stats = this.#db.prepare("SELECT (SELECT COUNT(*) FROM streams) AS streams, " +
            "(SELECT COUNT(*) FROM session_index) AS indexed, " +
            "(SELECT COUNT(*) FROM streams s JOIN session_index i ON i.session_id = s.session_id " +
            "WHERE json_extract(s.snapshot, '$.revision') <> i.revision) AS drifted").get() as Record<string, unknown>;
        const last = rows[limit - 1];
        return {
            sessions,
            ...(rows.length > limit ? {
                nextCursor: encodeHistoryCursor({
                    revision: historyIndexRevision, filter: filterDigest,
                    updatedAt: last.updated_at as string, sessionId: last.session_id as Uuid,
                }),
            } : {}),
            historyIndexRevision,
            stale: Number(stats.streams) !== Number(stats.indexed) || Number(stats.drifted) !== 0,
        };
    }

    /** 重命名按 expectedRevision CAS 提交 metadata 事件；同 operationId 重试返回原回执。 */
    renameSession(sessionId: Uuid, input: SessionRename): OperationReceipt {
        this.#requireOpen();
        validateContract("Uuid", sessionId);
        validateContract("Uuid", input.operationId);
        if (!Number.isSafeInteger(input.expectedRevision) || input.expectedRevision < 0) throw new ContractError("InvalidContract");
        if (typeof input.title !== "string" || input.title.length < 1 || input.title.length > 200) {
            throw new ContractError("InvalidContract");
        }
        return this.#patchMetadata(sessionId, input.operationId, input.expectedRevision, { title: input.title });
    }

    /** 归档/取消归档只影响默认列表筛选，不删除消息、回执或恢复记录。 */
    setSessionArchived(sessionId: Uuid, input: SessionArchive): OperationReceipt {
        this.#requireOpen();
        validateContract("Uuid", sessionId);
        validateContract("Uuid", input.operationId);
        if (!Number.isSafeInteger(input.expectedRevision) || input.expectedRevision < 0) throw new ContractError("InvalidContract");
        if (typeof input.archived !== "boolean") throw new ContractError("InvalidContract");
        return this.#patchMetadata(sessionId, input.operationId, input.expectedRevision, { archived: input.archived });
    }

    #patchMetadata(sessionId: Uuid, operationId: Uuid, expectedRevision: number,
        patch: { title: string } | { archived: boolean }): OperationReceipt {
        const existing = this.receipt(operationId);
        if (existing) {
            const original = this.#db.prepare("SELECT payload FROM events WHERE kind = 'metadata' " +
                "AND json_extract(payload, '$.operationId') = ? LIMIT 1").get(operationId);
            const event = original === undefined ? undefined : JSON.parse(original.payload as string) as Extract<SessionEvent, { kind: "metadata" }>;
            const matches = event?.sessionId === sessionId && event.payload.revision === expectedRevision + 1 &&
                ("title" in patch ? event.payload.title === patch.title : event.payload.archived === patch.archived);
            if (!matches) throw new ContractError("OperationConflict");
            return existing;
        }
        const { events, receipt } = this.#write(store => {
            const row = store.prepare("SELECT snapshot, snapshot_checksum FROM streams WHERE session_id = ?").get(sessionId);
            corrupt(row !== undefined);
            const state = snapshotOf(row as Record<string, unknown>);
            if (state.revision !== expectedRevision) throw new ContractError("SessionRevisionStale");
            const receipt: OperationReceipt = {
                operationId, state: "succeeded",
                result: { sessionId, revision: expectedRevision + 1, ...patch },
            };
            const events = this.#appendEvents(store, sessionId, [{
                kind: "metadata", operationId,
                payload: { revision: expectedRevision + 1, ...patch, receipt },
            }], {});
            return { events, receipt };
        });
        this.#notify(events);
        return receipt;
    }

    /** 从头重建 session_index 与正文索引；不改事件序列，重建前后行内容一致。 */
    rebuildIndex(): number {
        this.#requireOpen();
        return this.#write(store => {
            const metas = store.prepare("SELECT session_id, project_id, target_id, title, created_at FROM session_meta ORDER BY session_id")
                .all() as Array<Record<string, unknown>>;
            const streams = store.prepare("SELECT session_id, stream_id, stream_epoch, next_sequence, snapshot, snapshot_checksum FROM streams")
                .all() as Array<Record<string, unknown>>;
            const metaById = new Map(metas.map(row => [row.session_id as string, row]));
            corrupt(streams.length === metas.length && streams.every(stream => metaById.has(stream.session_id as string)));
            store.prepare("DELETE FROM session_index").run();
            store.prepare("DELETE FROM session_messages").run();
            const insertIndex = store.prepare("INSERT INTO session_index VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)");
            const insertMessage = store.prepare("INSERT INTO session_messages (session_id, sequence, text) VALUES (?, ?, ?)");
            const readEvents = store.prepare("SELECT sequence, payload FROM events WHERE stream_id = ? AND stream_epoch = ? ORDER BY sequence");
            for (const stream of streams) {
                const snapshot = snapshotOf(stream);
                const meta = metaById.get(stream.session_id as string)!;
                let revision = 0;
                let projectId = meta.project_id as string;
                let targetId = meta.target_id as string;
                let title = meta.title as string;
                const createdAt = meta.created_at as string;
                let archivedAt: string | null = null;
                let updatedAt = createdAt;
                let sequence = 0;
                for (const row of readEvents.all(stream.stream_id as string, stream.stream_epoch as string)) {
                    let event: SessionEvent;
                    try { event = validateContract("SessionEvent", JSON.parse(row.payload as string)); }
                    catch { throw new ContractError("StateCorrupt"); }
                    corrupt(event.sequence === ++sequence && event.sequence === Number(row.sequence) &&
                        event.sessionId === stream.session_id && event.streamId === stream.stream_id && event.streamEpoch === stream.stream_epoch);
                    if (event.kind === "metadata") {
                        if (event.payload.revision !== revision + 1) throw new ContractError("StateCorrupt");
                        revision = event.payload.revision;
                        if (event.payload.projectId !== undefined) projectId = event.payload.projectId;
                        if (event.payload.targetId !== undefined) targetId = event.payload.targetId;
                        if (event.payload.title !== undefined) title = event.payload.title;
                        if (event.payload.archived !== undefined) archivedAt = event.payload.archived ? event.timestampUtc : null;
                    } else if (event.kind === "input-invalidated" || event.kind === "ready" || event.kind === "state") {
                        revision = Math.max(revision, event.payload.revision);
                    } else if (event.kind === "text") {
                        insertMessage.run(event.sessionId, event.sequence, event.payload.text);
                    }
                    updatedAt = event.timestampUtc;
                }
                corrupt(revision === snapshot.revision && snapshot.sessionId === stream.session_id &&
                    snapshot.cursor.streamId === stream.stream_id && snapshot.cursor.streamEpoch === stream.stream_epoch &&
                    snapshot.cursor.sequence === sequence && Number(stream.next_sequence) === sequence + 1);
                insertIndex.run(stream.session_id, projectId, targetId, title, createdAt, updatedAt, archivedAt, revision,
                    snapshot.cursor.streamId, snapshot.cursor.streamEpoch, snapshot.cursor.sequence);
            }
            store.prepare("UPDATE index_meta SET revision = revision + 1 WHERE id = 1").run();
            const row = store.prepare("SELECT revision FROM index_meta WHERE id = 1").get();
            return Number(row!.revision);
        });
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
        return this.submission(operationId)?.contentDigest;
    }

    submission(operationId: Uuid): { sessionId: Uuid; contentDigest: string } | undefined {
        this.#requireOpen();
        const row = this.#db.prepare("SELECT session_id, content_digest FROM submissions WHERE operation_id = ?").get(operationId);
        return row === undefined ? undefined : { sessionId: row.session_id as string, contentDigest: row.content_digest as string };
    }

    /**
     * 根停止前冻结最终终端尾部：屏幕与快照同水位、带摘要，一次写入后不可改写。
     * 同一字节重放幂等；同一 target 的不同内容必须以 OperationConflict 拒绝。
     */
    commitTerminalTail(target: TerminalTarget, record: TerminalTailRecord): void {
        this.#requireOpen();
        const value = validateContract("TerminalTarget", target);
        if (value.rootId !== this.#binding.rootId || value.restoreGeneration !== this.#binding.restoreGeneration) {
            throw new ContractError("TerminalTargetStale");
        }
        const snapshot = validateContract("TerminalSnapshot", structuredClone(record.snapshot));
        if (canonicalize(snapshot.target) !== canonicalize(value)) throw new ContractError("TerminalTargetStale");
        const screen = structuredClone(record.screen);
        if (screen === null || typeof screen !== "object" || Array.isArray(screen) ||
            screen.formatVersion !== screenFormatVersion || screen.cols !== snapshot.cols || screen.rows !== snapshot.rows) {
            throw new ContractError("InvalidContract");
        }
        const screenPayload = canonicalize(screen);
        if (snapshot.screenStateRef.id !== value.terminalId || snapshot.screenStateRef.digest !== sha256(screenPayload)) {
            throw new ContractError("StateCorrupt");
        }
        const snapshotPayload = canonicalize(snapshot);
        this.#write(store => {
            const existing = store.prepare("SELECT snapshot, snapshot_checksum, screen, screen_checksum FROM terminal_tails " +
                "WHERE root_id = ? AND restore_generation = ? AND terminal_id = ? AND terminal_generation = ? AND process_claim_id = ?")
                .get(value.rootId, value.restoreGeneration, value.terminalId, value.terminalGeneration, value.processClaimId);
            if (existing !== undefined) {
                corrupt(sha256(existing.snapshot as string) === existing.snapshot_checksum &&
                    sha256(existing.screen as string) === existing.screen_checksum);
                if (existing.snapshot === snapshotPayload && existing.screen === screenPayload) return;
                throw new ContractError("OperationConflict");
            }
            store.prepare("INSERT INTO terminal_tails VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)").run(
                value.rootId, value.restoreGeneration, value.terminalId, value.terminalGeneration, value.processClaimId,
                snapshotPayload, sha256(snapshotPayload), screenPayload, sha256(screenPayload));
        });
    }

    /** 只读取回根停止时冻结的终端尾部；缺失返回 undefined，摘要或结构不符为 StateCorrupt。 */
    readTerminalTail(target: TerminalTarget): TerminalTailRecord | undefined {
        this.#requireOpen();
        const value = validateContract("TerminalTarget", target);
        if (value.rootId !== this.#binding.rootId || value.restoreGeneration !== this.#binding.restoreGeneration) return undefined;
        const row = this.#db.prepare("SELECT snapshot, snapshot_checksum, screen, screen_checksum FROM terminal_tails " +
            "WHERE root_id = ? AND restore_generation = ? AND terminal_id = ? AND terminal_generation = ? AND process_claim_id = ?")
            .get(value.rootId, value.restoreGeneration, value.terminalId, value.terminalGeneration, value.processClaimId);
        if (row === undefined) return undefined;
        corrupt(sha256(row.snapshot as string) === row.snapshot_checksum &&
            sha256(row.screen as string) === row.screen_checksum);
        let snapshot: TerminalSnapshot;
        let screen: ScreenState;
        try {
            snapshot = validateContract("TerminalSnapshot", JSON.parse(row.snapshot as string));
            screen = JSON.parse(row.screen as string) as ScreenState;
        } catch {
            throw new ContractError("StateCorrupt");
        }
        corrupt(canonicalize(snapshot.target) === canonicalize(value) &&
            snapshot.screenStateRef.id === value.terminalId && snapshot.screenStateRef.digest === sha256(canonicalize(screen)));
        return { snapshot, screen };
    }

    /** 读取持久化的任务树；缺失返回 undefined，摘要或 revision 不符为 StateCorrupt。 */
    readTaskTree(treeId: Uuid): JsonValue | undefined {
        this.#requireOpen();
        validateContract("Uuid", treeId);
        const row = this.#db.prepare("SELECT revision, payload, checksum FROM task_trees WHERE tree_id = ?").get(treeId);
        return row === undefined ? undefined : taskTreeValue(row);
    }

    /**
     * 在单个写事务里读取-修改任务树：并发登记不丢节点，回调抛错时整笔回滚。
     * 回调返回 undefined 表示放弃写入；任何实际写入必须推进 revision，否则 InvalidContract。
     */
    updateTaskTree(treeId: Uuid, update: (current: JsonValue | undefined) => JsonValue | undefined): JsonValue | undefined {
        validateContract("Uuid", treeId);
        return this.#write(store => {
            const row = store.prepare("SELECT revision, payload, checksum FROM task_trees WHERE tree_id = ?").get(treeId);
            const current = row === undefined ? undefined : taskTreeValue(row);
            const next = update(current);
            if (next === undefined) return undefined;
            if (next === null || typeof next !== "object" || Array.isArray(next)) throw new ContractError("InvalidContract");
            const revision = (next as Record<string, unknown>).revision;
            if (typeof revision !== "number" || !Number.isSafeInteger(revision) || revision < 0) {
                throw new ContractError("InvalidContract");
            }
            if (current !== undefined && revision <= ((current as Record<string, unknown>).revision as number)) {
                throw new ContractError("InvalidContract");
            }
            const text = canonicalize(next);
            store.prepare("INSERT INTO task_trees (tree_id, revision, payload, checksum) VALUES (?, ?, ?, ?) " +
                "ON CONFLICT(tree_id) DO UPDATE SET revision = excluded.revision, payload = excluded.payload, checksum = excluded.checksum")
                .run(treeId, revision, text, sha256(text));
            return next;
        });
    }

    /** 冻结任务树后续页；与快照分页共用 artifacts 与 page()，摘要必须匹配内容。 */
    freezeTaskPage(ref: Uuid, digest: string, payload: string): void {
        validateContract("Uuid", ref);
        validateContract("Sha256", digest);
        if (typeof payload !== "string" || sha256(payload) !== digest) throw new ContractError("InvalidContract");
        this.#write(store => {
            store.prepare("INSERT INTO artifacts VALUES (?, ?, ?, ?)").run(ref, digest, artifactKind, payload);
        });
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

