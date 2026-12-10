// F10 writer 检查点注册表：在一个同步屏障里取得 P1 写者的共同一致点。
// P1 已覆盖：工作区存储（含操作账本）、内容库/事件、会话索引/事件。
// Pi SDK 会话文件写者由 agent-runtime/checkpoint.ts 提供（F10）；产品备份装配尚未注册。
// P5 知识库与 P4 设备历史 writer 加入后在 P6 完成全域恢复。注册新写者不改变这里的屏障或 manifest 校验。

import { createHash } from "node:crypto";
import { canonicalize, ContractError, MAX_FRAME_BYTES } from "../../../contracts/src/index.ts";
import type { EventCursor, SessionEvent, SessionSnapshot, Sha256, UtcTimestamp, Uuid } from "../../../contracts/src/index.ts";
import type { ContentRef } from "../../../contracts/src/index.ts";
import type { SessionEventStore } from "../events.ts";
import type { ContentRecord, ContentStore } from "../content/store.ts";
import type { WorkspaceStore } from "../store.ts";
import type { StoreState } from "../operations/types.ts";

const writerIdPattern = /^[a-z][a-z0-9-]{0,63}$/u;
const sha256Pattern = /^[a-f0-9]{64}$/u;

export type CheckpointDependency =
    | { kind: "writer"; writerId: string; cursor: string }
    | { kind: "content"; artifactId: string; digest: Sha256 };

export interface CheckpointFileRef {
    /** writer 命名空间内的相对路径，使用 '/'，不得包含 '..' 或绝对路径。 */
    relativePath: string;
    hash: Sha256;
    size: number;
}

export interface CheckpointFile extends CheckpointFileRef {
    /** 读取一致点冻结的不可变字节；manifest 复制时重新核对 hash/size。 */
    read: () => Uint8Array;
}

export interface WriterCheckpoint {
    writerId: string;
    schemaVersion: number;
    /** 写者内部数据代（P1 无模式升级，固定由写者所有者给出）。 */
    generation: number;
    /** 写者提交位置：内容摘要或日志提交号。 */
    cursor: string;
    journalCommitId?: Sha256;
    immutableFileRefs: CheckpointFileRef[];
    dependencyRefs: CheckpointDependency[];
    /** 写者确认已 flush 到持久边界；false 时备份不得发布。 */
    flushAcknowledged: boolean;
}

export interface CheckpointCapture {
    checkpoint: WriterCheckpoint;
    files: CheckpointFile[];
}

export interface CheckpointBarrier {
    barrierAt: UtcTimestamp;
    captured: CheckpointCapture[];
}

export interface CheckpointWriter {
    readonly writerId: string;
    readonly schemaVersion: number;
    /** 同步取得一致点；失败必须抛 ContractError（通常 BackupCheckpointUnavailable）。 */
    checkpoint(): CheckpointCapture;
}

export interface CheckpointRegistryOptions {
    now?: () => UtcTimestamp;
}

function sha256(text: string): Sha256 {
    return createHash("sha256").update(text, "utf8").digest("hex");
}

function safeRelativePath(path: string): boolean {
    if (path.length === 0 || path.length > 1024 || path.includes("\\") || path.startsWith("/")) return false;
    return path.split("/").every(segment => segment !== "" && segment !== "." && segment !== "..");
}

function validateCheckpoint(capture: CheckpointCapture, writerId: string, schemaVersion: number): void {
    const { checkpoint, files } = capture;
    if (!checkpoint || checkpoint.writerId !== writerId || checkpoint.schemaVersion !== schemaVersion ||
        !Number.isSafeInteger(checkpoint.generation) || checkpoint.generation < 0 ||
        typeof checkpoint.cursor !== "string" || checkpoint.cursor.length === 0 || checkpoint.cursor.length > 4096 ||
        (checkpoint.journalCommitId !== undefined && !sha256Pattern.test(checkpoint.journalCommitId)) ||
        typeof checkpoint.flushAcknowledged !== "boolean" || !Array.isArray(checkpoint.immutableFileRefs) ||
        !Array.isArray(files)) {
        throw new ContractError("BackupCheckpointUnavailable", `writer ${writerId} returned a malformed checkpoint`);
    }
    const refs = new Map<string, CheckpointFileRef>();
    for (const ref of checkpoint.immutableFileRefs) {
        if (!safeRelativePath(ref.relativePath) || !sha256Pattern.test(ref.hash) ||
            !Number.isSafeInteger(ref.size) || ref.size < 0 || refs.has(ref.relativePath)) {
            throw new ContractError("BackupCheckpointUnavailable", `writer ${writerId} returned an invalid file ref`);
        }
        refs.set(ref.relativePath, ref);
    }
    const filePaths = new Set<string>();
    for (const file of files) {
        const expected = refs.get(file.relativePath);
        if (!expected || expected.hash !== file.hash || expected.size !== file.size || filePaths.has(file.relativePath) ||
            typeof file.read !== "function") {
            throw new ContractError("BackupCheckpointUnavailable", `writer ${writerId} file list does not match its refs`);
        }
        filePaths.add(file.relativePath);
    }
    if (filePaths.size !== refs.size) {
        throw new ContractError("BackupCheckpointUnavailable", `writer ${writerId} omitted an immutable file`);
    }
    for (const dependency of checkpoint.dependencyRefs) {
        if (dependency.kind === "writer") {
            if (!writerIdPattern.test(dependency.writerId) || typeof dependency.cursor !== "string" ||
                dependency.cursor.length === 0) {
                throw new ContractError("BackupCheckpointUnavailable", `writer ${writerId} declared an invalid writer dependency`);
            }
        } else if (dependency.kind === "content") {
            if (typeof dependency.artifactId !== "string" || dependency.artifactId.length === 0 ||
                !sha256Pattern.test(dependency.digest)) {
                throw new ContractError("BackupCheckpointUnavailable", `writer ${writerId} declared an invalid content dependency`);
            }
        } else {
            throw new ContractError("BackupCheckpointUnavailable", `writer ${writerId} declared an unknown dependency kind`);
        }
    }
}

/**
 * writer 注册表与共同一致点。capture() 同步遍历全部写者：
 * 单进程 P1 写者都在同一事件循环线程内提交，屏障期间没有其他写入可以插入，
 * 因此每个返回的 checkpoint 与 cursor 属于同一逻辑水位。阻塞写者会让整次备份失败，
 * 不发布部分检查点，也不静默缩小范围。
 */
export class CheckpointRegistry {
    readonly #writers = new Map<string, CheckpointWriter>();
    readonly #now: () => UtcTimestamp;

    constructor(options: CheckpointRegistryOptions = {}) {
        this.#now = options.now ?? (() => new Date().toISOString());
    }

    register(writer: CheckpointWriter): void {
        if (!writer || !writerIdPattern.test(writer.writerId) || !Number.isSafeInteger(writer.schemaVersion) ||
            writer.schemaVersion < 1 || typeof writer.checkpoint !== "function") {
            throw new ContractError("InvalidContract");
        }
        if (this.#writers.has(writer.writerId)) throw new ContractError("InvalidContract", "duplicate writer id");
        this.#writers.set(writer.writerId, writer);
    }

    writers(): string[] {
        return [...this.#writers.keys()].sort();
    }

    capture(): CheckpointBarrier {
        const captured: CheckpointCapture[] = [];
        for (const writer of this.#writers.values()) {
            let capture: CheckpointCapture;
            try {
                capture = writer.checkpoint();
            } catch (error) {
                if (error instanceof ContractError && error.code === "BackupCheckpointUnavailable") {
                    throw new ContractError("BackupCheckpointUnavailable", `writer ${writer.writerId}: ${error.message}`);
                }
                throw new ContractError("BackupCheckpointUnavailable", `writer ${writer.writerId} failed to flush`);
            }
            validateCheckpoint(capture, writer.writerId, writer.schemaVersion);
            if (!capture.checkpoint.flushAcknowledged) {
                throw new ContractError("BackupCheckpointUnavailable", `writer ${writer.writerId} did not acknowledge flush`);
            }
            captured.push(capture);
        }
        const value = this.#now();
        if (typeof value !== "string" || Number.isNaN(Date.parse(value))) throw new ContractError("InvalidContract");
        return { barrierAt: new Date(value).toISOString(), captured };
    }
}

export function workspaceStateCursor(state: StoreState): Sha256 {
    return sha256(canonicalize(state));
}

/** 工作区存储写者：操作、审批、策略、凭据绑定与占用在同一 SQLite 事务里。 */
export class WorkspaceStoreCheckpointWriter implements CheckpointWriter {
    readonly writerId = "workspace-store";
    readonly schemaVersion: number;
    readonly #store: WorkspaceStore;
    readonly #generation: number;

    constructor(store: WorkspaceStore, options: { schemaVersion?: number; generation?: number } = {}) {
        this.#store = store;
        this.schemaVersion = options.schemaVersion ?? 1;
        this.#generation = options.generation ?? 1;
    }

    checkpoint(): CheckpointCapture {
        if (this.#store.isClosed) throw new ContractError("BackupCheckpointUnavailable", "workspace store is closed");
        const state = this.#store.read();
        const bytes = Buffer.from(canonicalize(state), "utf8");
        const cursor = workspaceStateCursor(state);
        const relativePath = "state.json";
        return {
            checkpoint: {
                writerId: this.writerId, schemaVersion: this.schemaVersion, generation: this.#generation,
                cursor, journalCommitId: cursor,
                immutableFileRefs: [{ relativePath, hash: cursor, size: bytes.byteLength }],
                dependencyRefs: [], flushAcknowledged: true,
            },
            files: [{ relativePath, hash: cursor, size: bytes.byteLength, read: () => bytes }],
        };
    }
}

/** 操作账本写者：只导出提交水位与未结操作/占用投影，依赖产品存储的同一提交。 */
export class OperationJournalCheckpointWriter implements CheckpointWriter {
    readonly writerId = "operation-journal";
    readonly schemaVersion: number;
    readonly #store: WorkspaceStore;
    readonly #generation: number;

    constructor(store: WorkspaceStore, options: { schemaVersion?: number; generation?: number } = {}) {
        this.#store = store;
        this.schemaVersion = options.schemaVersion ?? 1;
        this.#generation = options.generation ?? 1;
    }

    checkpoint(): CheckpointCapture {
        if (this.#store.isClosed) throw new ContractError("BackupCheckpointUnavailable", "operation journal store is closed");
        const state = this.#store.read();
        const view = {
            schemaVersion: 1,
            operations: state.operations.map(record => ({
                operationId: record.request.operationId,
                phase: record.phase,
                receiptState: record.receipt.state,
                authorizationKind: record.request.authorizationBinding.kind,
            })),
            unsettled: state.operations
                .filter(record => record.phase !== "result")
                .map(record => record.request.operationId),
            holds: state.holds.map(hold => ({ resourceKey: hold.resourceKey, operationId: hold.operationId })),
            approvals: state.approvals.map(approval => ({ approvalId: approval.approvalId, state: approval.state })),
        };
        const bytes = Buffer.from(canonicalize(view), "utf8");
        const cursor = sha256(canonicalize(view));
        const relativePath = "journal.json";
        return {
            checkpoint: {
                writerId: this.writerId, schemaVersion: this.schemaVersion, generation: this.#generation,
                cursor, journalCommitId: cursor,
                immutableFileRefs: [{ relativePath, hash: cursor, size: bytes.byteLength }],
                dependencyRefs: [{ kind: "writer", writerId: "workspace-store", cursor: workspaceStateCursor(state) }],
                flushAcknowledged: true,
            },
            files: [{ relativePath, hash: cursor, size: bytes.byteLength, read: () => bytes }],
        };
    }
}

function contentRefOf(record: ContentRecord): ContentRef {
    const reference: ContentRef = {
        artifactId: record.artifactId, digest: record.digest, mimeType: record.mimeType,
        byteLength: record.byteLength, sourceId: record.sourceId, sourceRevision: record.sourceRevision,
    };
    if (record.range !== undefined) reference.range = structuredClone(record.range);
    if (record.derivedFrom !== undefined) reference.derivedFrom = structuredClone(record.derivedFrom);
    return reference;
}

/** 内容库写者：只导出 sealed 字节；导入中/失败/移除内容不产生可恢复引用。 */
export class ContentLibraryCheckpointWriter implements CheckpointWriter {
    readonly writerId = "content";
    readonly schemaVersion: number;
    readonly #store: ContentStore;
    readonly #generation: number;

    constructor(store: ContentStore, options: { schemaVersion?: number; generation?: number } = {}) {
        this.#store = store;
        this.schemaVersion = options.schemaVersion ?? 1;
        this.#generation = options.generation ?? 1;
    }

    checkpoint(): CheckpointCapture {
        if (this.#store.isClosed) throw new ContractError("BackupCheckpointUnavailable", "content store is closed");
        const sealed = this.#store.records().filter(record => record.state === "sealed")
            .sort((left, right) => left.artifactId.localeCompare(right.artifactId));
        const blobs = new Map<string, CheckpointFile>();
        const files: CheckpointFile[] = [];
        for (const record of sealed) {
            const relativePath = `blobs/${record.digest}`;
            const existing = blobs.get(relativePath);
            if (existing) {
                // 相同字节的不同封存记录共享一个 blob；引用清单仍逐条保留。
                if (existing.hash !== record.digest) throw new ContractError("BackupIntegrityFailed", "blob digest mismatch");
                continue;
            }
            let bytes: Uint8Array;
            try {
                bytes = this.#store.get(contentRefOf(record));
            } catch {
                throw new ContractError("BackupCheckpointUnavailable", `sealed content ${record.digest} is unreadable`);
            }
            const file: CheckpointFile = {
                relativePath, hash: record.digest, size: bytes.byteLength, read: () => bytes,
            };
            blobs.set(relativePath, file);
            files.push(file);
        }
        const cursor = sha256(canonicalize(sealed.map(record => ({
            artifactId: record.artifactId, digest: record.digest, byteLength: record.byteLength,
            sourceId: record.sourceId, sourceRevision: record.sourceRevision,
        }))));
        // 引用清单与 blob 同属一个检查点；恢复端据此重建封存元数据，而不是从字节猜测。
        const references = Buffer.from(canonicalize({
            schemaVersion: 1,
            records: sealed.map(contentRefOf),
        }), "utf8");
        files.unshift({
            relativePath: "references.json", hash: sha256(references.toString("utf8")),
            size: references.byteLength, read: () => references,
        });
        return {
            checkpoint: {
                writerId: this.writerId, schemaVersion: this.schemaVersion, generation: this.#generation,
                cursor, journalCommitId: cursor,
                immutableFileRefs: files.map(file => ({ relativePath: file.relativePath, hash: file.hash, size: file.size })),
                dependencyRefs: [], flushAcknowledged: true,
            },
            files,
        };
    }
}

interface SessionCheckpointFile {
    schemaVersion: 1;
    session: {
        sessionId: Uuid; projectId: Uuid; targetId: Uuid; title: string; createdAt: string;
        updatedAt: string; archivedAt?: string; revision: number;
    };
    snapshot: SessionSnapshot;
    events: SessionEvent[];
}

function collectContentDependencies(value: unknown, into: Map<string, Sha256>): void {
    if (Array.isArray(value)) {
        for (const item of value) collectContentDependencies(item, into);
        return;
    }
    if (value === null || typeof value !== "object") return;
    const record = value as Record<string, unknown>;
    if (typeof record.artifactId === "string" && typeof record.digest === "string" && sha256Pattern.test(record.digest) &&
        typeof record.byteLength === "number" && typeof record.mimeType === "string") {
        into.set(record.artifactId, record.digest);
    }
    for (const item of Object.values(record)) collectContentDependencies(item, into);
}

/** 会话索引/事件写者：按会话导出快照与完整事件序列；恢复时重放为新 streamEpoch。 */
export class SessionEventsCheckpointWriter implements CheckpointWriter {
    readonly writerId = "session-events";
    readonly schemaVersion: number;
    readonly #store: SessionEventStore;
    readonly #generation: number;

    constructor(store: SessionEventStore, options: { schemaVersion?: number; generation?: number } = {}) {
        this.#store = store;
        this.schemaVersion = options.schemaVersion ?? 1;
        this.#generation = options.generation ?? 1;
    }

    checkpoint(): CheckpointCapture {
        if (this.#store.isClosed) throw new ContractError("BackupCheckpointUnavailable", "session event store is closed");
        const index: Array<{ sessionId: Uuid; cursor: EventCursor; revision: number; eventCount: number }> = [];
        const files: CheckpointFile[] = [];
        const dependencies = new Map<string, Sha256>();
        let cursor: string | undefined;
        for (;;) {
            const page = this.#store.listHistory({ includeArchived: true, limit: 64, ...(cursor === undefined ? {} : { cursor }) });
            for (const entry of page.sessions) {
                const snapshot = this.#store.inspect(entry.sessionId);
                const events = this.#readAll(entry.sessionId, snapshot);
                const file: SessionCheckpointFile = {
                    schemaVersion: 1,
                    session: {
                        sessionId: entry.sessionId, projectId: entry.projectId, targetId: entry.targetId,
                        title: entry.title, createdAt: entry.createdAt, updatedAt: entry.updatedAt,
                        ...(entry.archivedAt === undefined ? {} : { archivedAt: entry.archivedAt }),
                        revision: entry.revision,
                    },
                    snapshot,
                    events,
                };
                const bytes = Buffer.from(canonicalize(file), "utf8");
                const relativePath = `sessions/${entry.sessionId}.json`;
                files.push({ relativePath, hash: sha256(canonicalize(file)), size: bytes.byteLength, read: () => bytes });
                index.push({
                    sessionId: entry.sessionId, cursor: entry.cursor, revision: entry.revision, eventCount: events.length,
                });
                collectContentDependencies(file, dependencies);
            }
            if (page.nextCursor === undefined) break;
            cursor = page.nextCursor;
        }
        const writerCursor = sha256(canonicalize(index));
        return {
            checkpoint: {
                writerId: this.writerId, schemaVersion: this.schemaVersion, generation: this.#generation,
                cursor: writerCursor, journalCommitId: writerCursor,
                immutableFileRefs: files.map(file => ({ relativePath: file.relativePath, hash: file.hash, size: file.size })),
                dependencyRefs: [...dependencies.entries()].map(([artifactId, digest]) => ({
                    kind: "content" as const, artifactId, digest,
                })),
                flushAcknowledged: true,
            },
            files,
        };
    }

    #readAll(sessionId: Uuid, snapshot: SessionSnapshot): SessionEvent[] {
        const events: SessionEvent[] = [];
        let after: EventCursor = { streamId: snapshot.cursor.streamId, streamEpoch: snapshot.cursor.streamEpoch, sequence: 0 };
        for (;;) {
            const page = this.#store.read(sessionId, after, { limit: 4096, maxBytes: MAX_FRAME_BYTES });
            if (page.events.length === 0) return events;
            events.push(...page.events);
            after = page.cursor;
            if (events.length > 1_000_000) throw new ContractError("BackupCheckpointUnavailable", "session event checkpoint is unbounded");
        }
    }
}
