// F10 Pi 会话写者检查点：在一个同步屏障里冻结真实 SDK 会话文件、模型请求账本与上下文快照。
// 只导出最后一次完整换行前的 transcript；临时文件、锁文件和零字节 transcript 不进入备份。

import { createHash } from "node:crypto";
import { lstatSync, readFileSync, readdirSync } from "node:fs";
import { join, relative, resolve, sep } from "node:path";
import { canonicalize, ContractError } from "../../contracts/src/index.ts";
import type { Sha256 } from "../../contracts/src/index.ts";
import {
    CheckpointRegistry, ContentLibraryCheckpointWriter, OperationJournalCheckpointWriter,
    SessionEventsCheckpointWriter, WorkspaceStoreCheckpointWriter,
} from "../../workspace-service/src/backup/checkpoint.ts";
import type {
    CheckpointCapture, CheckpointFile, CheckpointFileRef, CheckpointWriter, WriterCheckpoint,
} from "../../workspace-service/src/backup/checkpoint.ts";
import type { ContentStore } from "../../workspace-service/src/content/store.ts";
import type { SessionEventStore } from "../../workspace-service/src/events.ts";
import type { WorkspaceStore } from "../../workspace-service/src/store.ts";

const maximumFiles = 100_000;
const maximumDepth = 32;

export interface PiSessionCheckpointOptions {
    /** 真实 Pi 会话目录，通常与 createWorkbenchSession 的 sessionDirectory 相同。 */
    sessionDirectory: string;
    schemaVersion?: number;
    generation?: number;
}

function sha256(bytes: Uint8Array | string): Sha256 {
    return createHash("sha256").update(bytes).digest("hex");
}

function unavailable(message: string): never {
    throw new ContractError("BackupCheckpointUnavailable", message);
}

/** 只保留最后一条已提交记录；会话写者以换行作为记录边界。 */
function completeTranscript(bytes: Buffer): Buffer {
    if (bytes.length === 0) return bytes;
    const end = bytes.lastIndexOf(0x0a);
    return end < 0 ? Buffer.alloc(0) : bytes.subarray(0, end + 1);
}

function skipEntry(name: string): boolean {
    return name.includes(".tmp-") || name.endsWith(".lock");
}

/**
 * Pi 会话检查点。捕获是同步的，因此 Node 事件循环中不会插入同一进程的写入；
 * 目录由 sessionDirectory 限定，不扫描 agentDir 的认证/模型配置。
 */
export class PiSessionCheckpointWriter implements CheckpointWriter {
    readonly writerId = "pi-session";
    readonly schemaVersion: number;
    readonly #directory: string;
    readonly #generation: number;

    constructor(options: PiSessionCheckpointOptions) {
        if (options === null || typeof options !== "object" || Array.isArray(options) ||
            typeof options.sessionDirectory !== "string" || options.sessionDirectory.length === 0) {
            throw new ContractError("InvalidContract", "Pi session checkpoint requires a session directory");
        }
        const directory = resolve(options.sessionDirectory);
        const stat = lstatSync(directory, { throwIfNoEntry: false });
        if (stat === undefined || !stat.isDirectory() || stat.isSymbolicLink()) {
            unavailable("the Pi session directory is not a regular directory");
        }
        const schemaVersion = options.schemaVersion ?? 1;
        const generation = options.generation ?? 1;
        if (!Number.isSafeInteger(schemaVersion) || schemaVersion < 1 ||
            !Number.isSafeInteger(generation) || generation < 0) {
            throw new ContractError("InvalidContract");
        }
        this.#directory = directory;
        this.schemaVersion = schemaVersion;
        this.#generation = generation;
    }

    checkpoint(): CheckpointCapture {
        const paths: Array<{ absolute: string; relativePath: string }> = [];
        this.#collect(this.#directory, "", 0, paths);
        const files: CheckpointFile[] = [];
        const refs: CheckpointFileRef[] = [];
        for (const path of paths) {
            let bytes: Buffer;
            try {
                bytes = readFileSync(path.absolute);
            } catch {
                unavailable(`Pi session file is unreadable: ${path.relativePath}`);
            }
            if (path.relativePath.endsWith(".jsonl")) {
                bytes = completeTranscript(bytes);
                if (bytes.length === 0) continue;
            }
            const hash = sha256(bytes);
            const ref: CheckpointFileRef = { relativePath: path.relativePath, hash, size: bytes.byteLength };
            refs.push(ref);
            files.push({ ...ref, read: () => bytes });
        }
        refs.sort((left, right) => left.relativePath.localeCompare(right.relativePath));
        files.sort((left, right) => left.relativePath.localeCompare(right.relativePath));
        const cursor = sha256(canonicalize(refs));
        const checkpoint: WriterCheckpoint = {
            writerId: this.writerId,
            schemaVersion: this.schemaVersion,
            generation: this.#generation,
            cursor,
            journalCommitId: cursor,
            immutableFileRefs: refs,
            dependencyRefs: [],
            flushAcknowledged: true,
        };
        return { checkpoint, files };
    }

    #collect(directory: string, prefix: string, depth: number, out: Array<{ absolute: string; relativePath: string }>): void {
        if (depth > maximumDepth) unavailable("the Pi session directory is too deep");
        const entries = readdirSync(directory, { withFileTypes: true })
            .sort((left, right) => left.name.localeCompare(right.name));
        for (const entry of entries) {
            if (skipEntry(entry.name)) continue;
            const absolute = join(directory, entry.name);
            const relativePath = `pi/${prefix === "" ? entry.name : `${prefix}/${entry.name}`}`;
            if (entry.isSymbolicLink()) unavailable("the Pi session directory contains a symbolic link");
            if (entry.isDirectory()) {
                this.#collect(absolute, prefix === "" ? entry.name : `${prefix}/${entry.name}`, depth + 1, out);
                continue;
            }
            if (!entry.isFile()) unavailable("the Pi session directory contains an unsupported entry");
            out.push({ absolute, relativePath });
            if (out.length > maximumFiles) unavailable("the Pi session directory has too many files");
        }
    }
}

/** 将绝对会话目录转换为备份 manifest 使用的相对路径，供恢复端登记/诊断。 */
export function piSessionRelativePath(sessionDirectory: string, file: string): string {
    const root = resolve(sessionDirectory);
    const path = relative(root, resolve(file));
    if (path === "" || path === ".." || path.startsWith(`..${sep}`)) {
        throw new ContractError("InvalidInput", "the session file is outside the session directory");
    }
    return `pi/${path.split(sep).join("/")}`;
}

export interface WorkbenchCheckpointSources {
    /** The root's authoritative workspace store; also supplies the operation-journal projection. */
    workspace: WorkspaceStore;
    content: ContentStore;
    events: SessionEventStore;
    /** The same directory passed to createWorkbenchSession; Pi remains the transcript authority. */
    piSessionDirectory: string;
}

/**
 * F10 product assembly for the P1 writers. Every backup taken through this registry freezes
 * the workspace ledger, content library, session events, and the real Pi session directory at
 * one synchronous barrier, so a restorable manifest cannot silently omit Pi transcripts.
 */
export function createWorkbenchCheckpointRegistry(sources: WorkbenchCheckpointSources): CheckpointRegistry {
    if (sources === null || typeof sources !== "object" || Array.isArray(sources)) {
        throw new ContractError("InvalidContract", "workbench checkpoint sources are required");
    }
    const binding = sources.workspace.read().binding;
    if (!sources.events.belongsTo(binding)) {
        throw new ContractError("OwnerIdentityMismatch", "the workspace and session event stores belong to different roots");
    }
    const registry = new CheckpointRegistry();
    registry.register(new WorkspaceStoreCheckpointWriter(sources.workspace));
    registry.register(new OperationJournalCheckpointWriter(sources.workspace));
    registry.register(new ContentLibraryCheckpointWriter(sources.content));
    registry.register(new SessionEventsCheckpointWriter(sources.events));
    registry.register(new PiSessionCheckpointWriter({ sessionDirectory: sources.piSessionDirectory }));
    return registry;
}
