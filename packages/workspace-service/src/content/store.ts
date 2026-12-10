// F08 封存内容库：内容寻址字节 + journal/快照持久化。
// 只有 sealed 记录能产生可发送 ContentRef；导入中/失败/移除的字节保留但不可引用。

import { createHash, randomUUID } from "node:crypto";
import {
    closeSync, fsyncSync, lstatSync, mkdirSync, openSync, readdirSync, readFileSync, realpathSync, renameSync,
    statSync, unlinkSync, writeSync,
} from "node:fs";
import { join, resolve } from "node:path";
import { canonicalize, ContractError, validateContract } from "../../../contracts/src/index.ts";
import type { ContentRef, Sha256, Uuid } from "../../../contracts/src/index.ts";

const schemaVersion = 1;
const journalLimit = 32;
const journalPattern = /^\d{12}\.json$/u;
const temporaryMarker = ".tmp-";

export type ContentSourceState = "importing" | "sealed" | "failed" | "removed";

export type ContentRecord = ContentRef & { state: ContentSourceState };

export interface ContentMetadata {
    mimeType: string;
    sourceId: Uuid;
    sourceRevision: string;
    range?: ContentRef["range"];
    derivedFrom?: ContentRef["derivedFrom"];
}

/** 故障注入点只用于测试崩溃窗口；正常路径不依赖该钩子。 */
export type ContentFaultPoint = "after-begin" | "before-seal";

export interface ContentStoreOptions {
    fault?: (point: ContentFaultPoint) => void;
}

type JournalRecord =
    | { kind: "begin"; record: ContentRecord }
    | { kind: "sealed"; artifactId: Uuid; digest: Sha256; byteLength: number }
    | { kind: "failed"; artifactId: Uuid }
    | { kind: "removed"; artifactId: Uuid };

interface SnapshotPayload {
    schemaVersion: number;
    lastSequence: number;
    entries: ContentRecord[];
}

function sha256(bytes: Uint8Array | string): string {
    return createHash("sha256").update(bytes).digest("hex");
}

function storageFailure(error: unknown): ContractError {
    if (error instanceof ContractError) return error;
    const code = typeof error === "object" && error !== null && "code" in error ? (error as { code?: unknown }).code : undefined;
    if (code === "ENOENT" || code === "EEXIST" || code === "EACCES" || code === "EPERM") return new ContractError("StorageUnavailable");
    return new ContractError("StorageWriteFailed");
}

function writeAtomic(path: string, bytes: Uint8Array): void {
    const temporary = `${path}${temporaryMarker}${randomUUID()}`;
    const handle = openSync(temporary, "wx", 0o600);
    try {
        writeSync(handle, bytes);
        fsyncSync(handle);
    } finally {
        closeSync(handle);
    }
    renameSync(temporary, path);
}

function quarantine(path: string): void {
    try {
        renameSync(path, `${path}.corrupt-${randomUUID()}`);
    } catch {
        // 无法移走时保留原文件，绝不覆盖证据。
    }
}

function requireObject(value: unknown): Record<string, unknown> {
    if (value === null || typeof value !== "object" || Array.isArray(value)) throw new ContractError("StateCorrupt");
    return value as Record<string, unknown>;
}

function requireRecord(value: unknown): ContentRecord {
    const entries = requireObject(value);
    const state = entries.state;
    if (state !== "importing" && state !== "sealed" && state !== "failed" && state !== "removed") {
        throw new ContractError("StateCorrupt");
    }
    const { state: _, ...reference } = entries;
    try {
        validateContract("ContentRef", reference);
    } catch {
        throw new ContractError("StateCorrupt");
    }
    return { ...(reference as unknown as ContentRef), state };
}

function requireUuid(value: unknown): Uuid {
    try {
        return validateContract("Uuid", value);
    } catch {
        throw new ContractError("StateCorrupt");
    }
}

function requireSha256(value: unknown): Sha256 {
    try {
        return validateContract("Sha256", value);
    } catch {
        throw new ContractError("StateCorrupt");
    }
}

function requireJournalRecord(value: unknown): JournalRecord {
    const entries = requireObject(value);
    switch (entries.kind) {
        case "begin": {
            const record = requireRecord(entries.record);
            if (record.state !== "importing") throw new ContractError("StateCorrupt");
            return { kind: "begin", record };
        }
        case "sealed": {
            const byteLength = entries.byteLength;
            if (!Number.isSafeInteger(byteLength) || (byteLength as number) < 0) throw new ContractError("StateCorrupt");
            return {
                kind: "sealed", artifactId: requireUuid(entries.artifactId),
                digest: requireSha256(entries.digest), byteLength: byteLength as number,
            };
        }
        case "failed":
            return { kind: "failed", artifactId: requireUuid(entries.artifactId) };
        case "removed":
            return { kind: "removed", artifactId: requireUuid(entries.artifactId) };
        default:
            throw new ContractError("StateCorrupt");
    }
}

/** 单写者内容库：字节按摘要寻址，元数据先入 journal 再压缩进快照。 */
export class ContentStore {
    #closed = false;
    readonly #directory: string;
    readonly #fault?: (point: ContentFaultPoint) => void;
    readonly #records = new Map<Uuid, ContentRecord>();
    #lastSequence = 0;
    #journalCount = 0;

    private constructor(directory: string, options: ContentStoreOptions) {
        this.#directory = directory;
        this.#fault = options.fault;
    }

    get isClosed(): boolean { return this.#closed; }

    /** The library directory this writer actually opened. */
    get directory(): string { return this.#directory; }

    static create(directory: string, options: ContentStoreOptions = {}): ContentStore {
        const absolute = resolve(directory);
        try {
            mkdirSync(absolute);
            mkdirSync(join(absolute, "blobs"));
            mkdirSync(join(absolute, "journal"));
        } catch (error) {
            throw storageFailure(error);
        }
        return ContentStore.#start(absolute, options);
    }

    static open(directory: string, options: ContentStoreOptions = {}): ContentStore {
        return ContentStore.#start(resolve(directory), options);
    }

    static #start(absolute: string, options: ContentStoreOptions): ContentStore {
        try {
            absolute = realpathSync.native(absolute);
            if (!lstatSync(join(absolute, "blobs")).isDirectory() || !lstatSync(join(absolute, "journal")).isDirectory()) {
                throw new ContractError("StorageUnavailable");
            }
        } catch (error) {
            throw storageFailure(error);
        }
        const store = new ContentStore(absolute, options);
        store.#load();
        return store;
    }

    /** 导入字节并封存；只有返回的引用可发送。导入中途崩溃会由恢复标记为 failed。 */
    put(bytes: Uint8Array, metadata: ContentMetadata): ContentRef {
        this.#requireOpen();
        if (!(bytes instanceof Uint8Array)) throw new ContractError("InvalidContract", "content bytes must be a Uint8Array");
        if (metadata === null || typeof metadata !== "object") throw new ContractError("InvalidContract", "content metadata is required");
        const reference: ContentRef = {
            artifactId: randomUUID(),
            digest: sha256(bytes),
            mimeType: metadata.mimeType,
            byteLength: bytes.byteLength,
            sourceId: metadata.sourceId,
            sourceRevision: metadata.sourceRevision,
            ...(metadata.range === undefined ? {} : { range: structuredClone(metadata.range) }),
            ...(metadata.derivedFrom === undefined ? {} : { derivedFrom: structuredClone(metadata.derivedFrom) }),
        };
        validateContract("ContentRef", reference);
        this.#append({ kind: "begin", record: { ...structuredClone(reference), state: "importing" } });
        this.#fault?.("after-begin");
        this.#publishBlob(reference.digest, bytes);
        this.#fault?.("before-seal");
        this.#append({
            kind: "sealed", artifactId: reference.artifactId,
            digest: reference.digest, byteLength: reference.byteLength,
        });
        this.#checkpoint(false);
        return structuredClone(reference);
    }

    /** 读取封存字节；状态不可发送或摘要/尺寸/媒体不符时按 AttachmentInvalid 拒绝。 */
    get(ref: ContentRef): Uint8Array {
        this.#requireOpen();
        let valid: ContentRef;
        try {
            valid = validateContract("ContentRef", structuredClone(ref));
        } catch {
            throw new ContractError("AttachmentInvalid", "attachment reference is malformed");
        }
        const record = this.#records.get(valid.artifactId);
        if (!record || record.state !== "sealed") {
            throw new ContractError("AttachmentInvalid", "attachment is not sealed and cannot be sent");
        }
        if (record.digest !== valid.digest || record.byteLength !== valid.byteLength || record.mimeType !== valid.mimeType) {
            throw new ContractError("AttachmentInvalid", "attachment reference does not match the sealed artifact");
        }
        let bytes: Uint8Array;
        try {
            bytes = readFileSync(join(this.#directory, "blobs", valid.digest));
        } catch {
            throw new ContractError("AttachmentInvalid", "sealed attachment bytes are unavailable");
        }
        if (bytes.byteLength !== valid.byteLength) throw new ContractError("AttachmentInvalid", "sealed attachment size changed");
        if (sha256(bytes) !== valid.digest) throw new ContractError("AttachmentInvalid", "sealed attachment digest changed");
        return bytes;
    }

    /** 导入失败：保留字节，但该来源不再产生可发送引用。 */
    fail(artifactId: Uuid): void {
        this.#requireOpen();
        validateContract("Uuid", artifactId);
        const record = this.#records.get(artifactId);
        if (!record || (record.state !== "importing" && record.state !== "sealed")) throw new ContractError("OperationConflict");
        this.#append({ kind: "failed", artifactId });
        this.#checkpoint(false);
    }

    /** 移除来源：保留字节以便取证/恢复，但拒绝后续发送。 */
    remove(artifactId: Uuid): void {
        this.#requireOpen();
        validateContract("Uuid", artifactId);
        const record = this.#records.get(artifactId);
        if (!record || record.state === "removed") throw new ContractError("OperationConflict");
        this.#append({ kind: "removed", artifactId });
        this.#checkpoint(false);
    }

    record(artifactId: Uuid): ContentRecord | undefined {
        this.#requireOpen();
        const record = this.#records.get(artifactId);
        return record === undefined ? undefined : structuredClone(record);
    }

    records(): ContentRecord[] {
        this.#requireOpen();
        return [...this.#records.values()].map(record => structuredClone(record));
    }

    close(): void {
        this.#closed = true;
    }

    #requireOpen(): void {
        if (this.#closed) throw new ContractError("StorageUnavailable");
    }

    #load(): void {
        this.#removeTemporaries();
        this.#readSnapshot();
        this.#replayJournal();
        for (const record of [...this.#records.values()]) {
            if (record.state !== "importing") continue;
            this.#append({ kind: "failed", artifactId: record.artifactId });
        }
        this.#verifySealedBlobs();
        this.#checkpoint(true);
    }

    #readSnapshot(): void {
        const path = join(this.#directory, "state.json");
        let exists = false;
        try {
            exists = lstatSync(path).isFile();
        } catch (error) {
            if ((error as NodeJS.ErrnoException).code !== "ENOENT") throw storageFailure(error);
        }
        if (!exists) return;
        let text: string;
        try {
            text = readFileSync(path, "utf8");
        } catch (error) {
            throw storageFailure(error);
        }
        try {
            const parsed = requireObject(JSON.parse(text));
            if (canonicalize(parsed) !== text) throw new ContractError("StateCorrupt");
            const payload = requireObject(parsed.payload);
            if (typeof parsed.checksum !== "string" || sha256(canonicalize(payload)) !== parsed.checksum) {
                throw new ContractError("StateCorrupt");
            }
            if (payload.schemaVersion !== schemaVersion || !Array.isArray(payload.entries) ||
                !Number.isSafeInteger(payload.lastSequence) || (payload.lastSequence as number) < 0) {
                throw new ContractError("StateCorrupt");
            }
            const records = payload.entries.map(requireRecord);
            const identifiers = new Set<Uuid>();
            for (const record of records) {
                if (identifiers.has(record.artifactId)) throw new ContractError("StateCorrupt");
                identifiers.add(record.artifactId);
            }
            this.#lastSequence = payload.lastSequence as number;
            for (const record of records) this.#records.set(record.artifactId, record);
        } catch (error) {
            quarantine(path);
            throw error instanceof ContractError ? error : new ContractError("StateCorrupt");
        }
    }

    #replayJournal(): void {
        const directory = join(this.#directory, "journal");
        let names: string[];
        try {
            names = readdirSync(directory).sort();
        } catch (error) {
            throw storageFailure(error);
        }
        for (const name of names) {
            if (!journalPattern.test(name)) continue;
            const sequence = Number(name.slice(0, 12));
            if (sequence <= this.#lastSequence) continue;
            const record = this.#readJournalRecord(join(directory, name), sequence);
            if (sequence !== this.#lastSequence + 1) throw new ContractError("StateCorrupt");
            this.#lastSequence = sequence;
            this.#journalCount++;
            this.#apply(record);
        }
    }

    #readJournalRecord(path: string, sequence: number): JournalRecord {
        let text: string;
        try {
            text = readFileSync(path, "utf8");
        } catch (error) {
            throw storageFailure(error);
        }
        try {
            const parsed = requireObject(JSON.parse(text));
            if (canonicalize(parsed) !== text || parsed.sequence !== sequence) throw new ContractError("StateCorrupt");
            if (typeof parsed.checksum !== "string" || sha256(canonicalize(parsed.record)) !== parsed.checksum) {
                throw new ContractError("StateCorrupt");
            }
            return requireJournalRecord(parsed.record);
        } catch (error) {
            quarantine(path);
            throw error instanceof ContractError ? error : new ContractError("StateCorrupt");
        }
    }

    #apply(record: JournalRecord): void {
        switch (record.kind) {
            case "begin": {
                if (this.#records.has(record.record.artifactId)) throw new ContractError("StateCorrupt");
                this.#records.set(record.record.artifactId, structuredClone(record.record));
                return;
            }
            case "sealed": {
                const current = this.#records.get(record.artifactId);
                if (!current || current.state !== "importing" ||
                    current.digest !== record.digest || current.byteLength !== record.byteLength) {
                    throw new ContractError("StateCorrupt");
                }
                current.state = "sealed";
                return;
            }
            case "failed": {
                const current = this.#records.get(record.artifactId);
                if (!current || current.state === "failed" || current.state === "removed") throw new ContractError("StateCorrupt");
                current.state = "failed";
                return;
            }
            case "removed": {
                const current = this.#records.get(record.artifactId);
                if (!current || current.state === "removed") throw new ContractError("StateCorrupt");
                current.state = "removed";
                return;
            }
        }
    }

    #append(record: JournalRecord): void {
        const sequence = this.#lastSequence + 1;
        const text = canonicalize({ sequence, checksum: sha256(canonicalize(record)), record });
        const target = join(this.#directory, "journal", `${String(sequence).padStart(12, "0")}.json`);
        try {
            writeAtomic(target, Buffer.from(text, "utf8"));
        } catch (error) {
            throw storageFailure(error);
        }
        this.#lastSequence = sequence;
        this.#journalCount++;
        this.#apply(record);
    }

    /** journal 是权威来源；快照只是可重建的压缩副本，原子替换后清理已折叠记录。 */
    #checkpoint(force: boolean): void {
        if (!force && this.#journalCount < journalLimit) return;
        const payload: SnapshotPayload = {
            schemaVersion,
            lastSequence: this.#lastSequence,
            entries: [...this.#records.values()].map(record => structuredClone(record)),
        };
        const text = canonicalize({ checksum: sha256(canonicalize(payload)), payload });
        try {
            writeAtomic(join(this.#directory, "state.json"), Buffer.from(text, "utf8"));
        } catch (error) {
            throw storageFailure(error);
        }
        this.#deleteJournalThrough(this.#lastSequence);
        this.#journalCount = 0;
    }

    #deleteJournalThrough(sequence: number): void {
        const directory = join(this.#directory, "journal");
        let names: string[];
        try {
            names = readdirSync(directory);
        } catch (error) {
            throw storageFailure(error);
        }
        for (const name of names) {
            if (!journalPattern.test(name) || Number(name.slice(0, 12)) > sequence) continue;
            try {
                unlinkSync(join(directory, name));
            } catch (error) {
                if ((error as NodeJS.ErrnoException).code !== "ENOENT") throw storageFailure(error);
            }
        }
    }

    #removeTemporaries(): void {
        for (const directory of [this.#directory, join(this.#directory, "blobs"), join(this.#directory, "journal")]) {
            let names: string[];
            try {
                names = readdirSync(directory);
            } catch (error) {
                throw storageFailure(error);
            }
            for (const name of names) {
                if (!name.includes(temporaryMarker)) continue;
                try {
                    unlinkSync(join(directory, name));
                } catch {
                    // 临时文件清理尽力而为，未发布的字节永远不产生引用。
                }
            }
        }
    }

    #verifySealedBlobs(): void {
        for (const record of this.#records.values()) {
            if (record.state !== "sealed") continue;
            let size: number | undefined;
            try {
                const stat = statSync(join(this.#directory, "blobs", record.digest));
                if (stat.isFile()) size = stat.size;
            } catch {
                // 缺失按损坏处理，不能静默降级为可发送内容。
            }
            if (size !== record.byteLength) throw new ContractError("StateCorrupt");
        }
    }

    #publishBlob(digest: Sha256, bytes: Uint8Array): void {
        const target = join(this.#directory, "blobs", digest);
        let exists = false;
        try {
            exists = lstatSync(target).isFile();
        } catch (error) {
            if ((error as NodeJS.ErrnoException).code !== "ENOENT") throw storageFailure(error);
        }
        if (exists) {
            let existing: Uint8Array;
            try {
                existing = readFileSync(target);
            } catch (error) {
                throw storageFailure(error);
            }
            if (existing.byteLength !== bytes.byteLength || sha256(existing) !== digest) {
                throw new ContractError("StateCorrupt");
            }
            return;
        }
        try {
            writeAtomic(target, bytes);
        } catch (error) {
            throw storageFailure(error);
        }
    }
}
