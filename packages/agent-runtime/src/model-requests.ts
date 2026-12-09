// F09 逐模型请求子操作账本：每个模型请求在预算预留与网络发送前持久分配子 OperationId、序号与冻结摘要。
// 每个子请求一个 JSON 文件（临时文件 wx 写入后 rename），同一父 prompt 的序号只增不复用；
// 重入父 prompt 只读查询，不重新分配；父取消后不再接受新子请求。

import { randomUUID } from "node:crypto";
import {
    closeSync, existsSync, fsyncSync, openSync, readFileSync, readdirSync, renameSync, rmSync, statSync, writeSync,
} from "node:fs";
import { join } from "node:path";
import { canonicalDigest, canonicalize, ContractError, validateContract } from "../../contracts/src/index.ts";
import type { ContractTypes, DigestReference, ImmutableReference, ModelRequestLink, Sha256, Uuid } from "../../contracts/src/index.ts";

const linkFileSuffix = ".model-request.json";
const closedFilePrefix = "parent-";
const closedFileSuffix = ".closed.json";
const temporaryMarker = ".tmp-";

export type ModelRequestOutcome = "settled" | "failed" | "cancelled";

/** 子请求终态：只按权威结果结清；同一子请求的终态不可改写。 */
export interface ModelRequestSettlement {
    state: ModelRequestOutcome;
    resultDigest?: Sha256;
    settledAt: string;
}

export interface ModelRequestLedgerOptions {
    /** 物理目录，必须已存在；通常复用 F07 会话 journal 目录。 */
    directory: string;
    sessionId: Uuid;
    attemptId: Uuid;
    parentPromptOperationId: Uuid;
    /** 可注入的确定性时钟，返回 UTC ISO 字符串；默认系统时间。 */
    now?: () => string;
}

export interface ModelRequestLinkInput {
    contextSnapshotRef: DigestReference;
    modelBindingRef: ImmutableReference;
    admissionEpoch: number;
    requestDigest: Sha256;
}

interface StoredRecord {
    schemaVersion: 1;
    link: ModelRequestLink;
    settlement: ModelRequestSettlement | null;
}

/**
 * 冻结输入的规范化摘要（公共契约 §10.1.1）。
 * 调用方须在冻结输入中包含父关联、序号、ContextSnapshot、ModelBinding 及实际请求 manifest，
 * 且不得包含 requestDigest 字段自身或后生成的预留/结果摘要。
 */
export function requestDigestOf(frozenInput: unknown): Sha256 {
    return canonicalDigest(canonicalize(frozenInput));
}

function invalid(message: string): never {
    throw new ContractError("InvalidInput", message);
}

function corrupt(message: string): never {
    throw new ContractError("StateCorrupt", message);
}

function storageFailure(error: unknown): ContractError {
    if (error instanceof ContractError) return error;
    const code = typeof error === "object" && error !== null && "code" in error ? (error as { code?: unknown }).code : undefined;
    if (code === "ENOENT" || code === "EEXIST" || code === "EACCES" || code === "EPERM") {
        return new ContractError("StorageUnavailable", "the model request ledger directory is not writable");
    }
    return new ContractError("StorageWriteFailed", "the model request record could not be persisted");
}

function contractOf<Name extends "DigestReference" | "ImmutableReference" | "ModelRequestLink">(
    name: Name, value: unknown, subject: string,
): ContractTypes[Name] {
    try {
        return validateContract(name, value);
    } catch {
        return invalid(`${subject} is invalid`);
    }
}

function uuidOf(value: unknown, subject: string): Uuid {
    try {
        return validateContract("Uuid", value);
    } catch {
        return invalid(`${subject} must be a UUID`);
    }
}

function shaOf(value: unknown, subject: string): Sha256 {
    try {
        return validateContract("Sha256", value);
    } catch {
        return invalid(`${subject} must be a SHA-256 digest`);
    }
}

function settlementOf(value: unknown, subject: string): ModelRequestSettlement | null {
    if (value === null) return null;
    if (typeof value !== "object" || Array.isArray(value)) return corrupt(`${subject} has an invalid settlement`);
    const record = value as Record<string, unknown>;
    const allowed = ["settledAt", "state", "resultDigest"];
    if (Object.keys(record).some(key => !allowed.includes(key)) ||
        !Object.hasOwn(record, "settledAt") || !Object.hasOwn(record, "state")) {
        return corrupt(`${subject} has an invalid settlement shape`);
    }
    const state = record.state;
    if (state !== "settled" && state !== "failed" && state !== "cancelled") corrupt(`${subject} has an invalid settlement state`);
    try {
        validateContract("UtcTimestamp", record.settledAt);
    } catch {
        corrupt(`${subject} has an invalid settlement timestamp`);
    }
    if (record.resultDigest !== undefined) shaOf(record.resultDigest, `${subject} settlement resultDigest`);
    return {
        state,
        ...(record.resultDigest === undefined ? {} : { resultDigest: record.resultDigest as Sha256 }),
        settledAt: record.settledAt as string,
    };
}

export class ModelRequestLedger {
    readonly #directory: string;
    readonly #sessionId: Uuid;
    readonly #attemptId: Uuid;
    readonly #parentPromptOperationId: Uuid;
    readonly #now: () => string;
    readonly #links = new Map<Uuid, ModelRequestLink>();
    readonly #settlements = new Map<Uuid, ModelRequestSettlement>();
    readonly #byParent = new Map<Uuid, ModelRequestLink[]>();
    readonly #closed = new Set<Uuid>();

    constructor(options: ModelRequestLedgerOptions) {
        if (options === null || typeof options !== "object") invalid("ledger options are required");
        if (typeof options.directory !== "string" || options.directory.length === 0) invalid("directory is required");
        let isDirectory = false;
        try {
            isDirectory = statSync(options.directory).isDirectory();
        } catch {
            invalid(`ledger directory does not exist: ${options.directory}`);
        }
        if (!isDirectory) invalid("ledger directory must be a directory");
        this.#directory = options.directory;
        this.#sessionId = uuidOf(options.sessionId, "sessionId");
        this.#attemptId = uuidOf(options.attemptId, "attemptId");
        this.#parentPromptOperationId = uuidOf(options.parentPromptOperationId, "parentPromptOperationId");
        this.#now = options.now ?? (() => new Date().toISOString());
        this.#load();
    }

    /**
     * 为下一个模型请求分配稳定子 Operation 并先落盘再返回。
     * 同一 requestDigest 的重放返回原记录（不重建、不占新序号）；父 prompt 关闭后拒绝分配。
     */
    allocate(input: ModelRequestLinkInput): ModelRequestLink {
        if (input === null || typeof input !== "object") invalid("allocate input is required");
        const contextSnapshotRef = contractOf("DigestReference", input.contextSnapshotRef, "contextSnapshotRef");
        const modelBindingRef = contractOf("ImmutableReference", input.modelBindingRef, "modelBindingRef");
        if (!Number.isSafeInteger(input.admissionEpoch) || input.admissionEpoch < 0) {
            invalid("admissionEpoch must be a non-negative safe integer");
        }
        const requestDigest = shaOf(input.requestDigest, "requestDigest");
        if (this.#closed.has(this.#parentPromptOperationId)) {
            throw new ContractError("OperationConflict", "the parent prompt is closed; no further model request can be allocated");
        }
        const existing = this.#byParent.get(this.#parentPromptOperationId) ?? [];
        const replay = existing.find(link => link.requestDigest === requestDigest);
        if (replay !== undefined) return structuredClone(replay);
        const previous = existing.length === 0 ? undefined : existing[existing.length - 1];
        const link: ModelRequestLink = {
            schemaVersion: 1,
            operationId: randomUUID(),
            parentPromptOperationId: this.#parentPromptOperationId,
            sessionId: this.#sessionId,
            attemptId: this.#attemptId,
            requestOrdinal: (previous === undefined ? 0 : previous.requestOrdinal) + 1,
            ...(previous === undefined ? {} : { previousModelOperationId: previous.operationId }),
            contextSnapshotRef,
            modelBindingRef,
            admissionEpoch: input.admissionEpoch,
            requestDigest,
        };
        validateContract("ModelRequestLink", link);
        this.#write(this.#linkPath(link.operationId), canonicalize({ schemaVersion: 1, link, settlement: null } satisfies StoredRecord), false);
        this.#insert(link, null);
        return structuredClone(link);
    }

    /** 按权威结果结清指定子请求；重复结清同终态幂等，换终态按 OperationConflict 拒绝。 */
    settle(operationId: Uuid, outcome: { state: ModelRequestOutcome; resultDigest?: Sha256 }): ModelRequestSettlement {
        const id = uuidOf(operationId, "operationId");
        if (outcome === null || typeof outcome !== "object") invalid("settle outcome is required");
        const state = outcome.state;
        if (state !== "settled" && state !== "failed" && state !== "cancelled") {
            invalid("settle state must be settled, failed or cancelled");
        }
        const resultDigest = outcome.resultDigest === undefined ? undefined : shaOf(outcome.resultDigest, "resultDigest");
        const link = this.#links.get(id);
        if (link === undefined || link.parentPromptOperationId !== this.#parentPromptOperationId) {
            throw new ContractError("OperationConflict", "settle requires the exact allocated operation of this parent prompt");
        }
        const existing = this.#settlements.get(id);
        if (existing !== undefined) {
            if (existing.state !== state || existing.resultDigest !== resultDigest) {
                throw new ContractError("OperationConflict", "the model request already settled with a different outcome");
            }
            return structuredClone(existing);
        }
        const settlement: ModelRequestSettlement = {
            state,
            ...(resultDigest === undefined ? {} : { resultDigest }),
            settledAt: this.#timestamp(),
        };
        this.#write(this.#linkPath(id), canonicalize({ schemaVersion: 1, link, settlement } satisfies StoredRecord), true);
        this.#settlements.set(id, settlement);
        return structuredClone(settlement);
    }

    /** 关闭父 prompt：之后的分配一律拒绝；已分配子请求仍按原结果结清。 */
    cancelParent(parentPromptOperationId: Uuid): void {
        const parent = uuidOf(parentPromptOperationId, "parentPromptOperationId");
        if (parent !== this.#parentPromptOperationId) invalid("this ledger can only close its own parent prompt");
        if (this.#closed.has(parent)) return;
        const path = join(this.#directory, `${closedFilePrefix}${parent}${closedFileSuffix}`);
        const record = canonicalize({ schemaVersion: 1, parentPromptOperationId: parent, closedAt: this.#timestamp() });
        if (!existsSync(path)) this.#write(path, record, false);
        this.#closed.add(parent);
    }

    /** 只读：父 prompt 下最新登记的模型子请求（不分配、不发送）。 */
    findLatest(parentPromptOperationId: Uuid): ModelRequestLink | undefined {
        const parent = uuidOf(parentPromptOperationId, "parentPromptOperationId");
        const links = this.#byParent.get(parent);
        if (links === undefined || links.length === 0) return undefined;
        return structuredClone(links[links.length - 1]);
    }

    /** 只读：按子 OperationId 查询原记录。 */
    query(operationId: Uuid): ModelRequestLink | undefined {
        const link = this.#links.get(uuidOf(operationId, "operationId"));
        return link === undefined ? undefined : structuredClone(link);
    }

    /** 只读：已存在的子请求的终态；undefined 表示没有该子请求，null 表示尚未结清。 */
    settlementOf(operationId: Uuid): ModelRequestSettlement | null | undefined {
        const id = uuidOf(operationId, "operationId");
        if (!this.#links.has(id)) return undefined;
        const settlement = this.#settlements.get(id);
        return settlement === undefined ? null : structuredClone(settlement);
    }

    #linkPath(operationId: Uuid): string {
        return join(this.#directory, `${operationId}${linkFileSuffix}`);
    }

    #timestamp(): string {
        const value = this.#now();
        try {
            return validateContract("UtcTimestamp", value);
        } catch {
            return invalid("now() must return a UTC timestamp");
        }
    }

    #insert(link: ModelRequestLink, settlement: ModelRequestSettlement | null): void {
        if (this.#links.has(link.operationId)) corrupt(`duplicate model request operation ${link.operationId}`);
        const siblings = this.#byParent.get(link.parentPromptOperationId) ?? [];
        if (siblings.some(existing => existing.requestOrdinal === link.requestOrdinal)) {
            corrupt(`duplicate request ordinal ${link.requestOrdinal} for parent ${link.parentPromptOperationId}`);
        }
        siblings.push(link);
        siblings.sort((left, right) => left.requestOrdinal - right.requestOrdinal);
        this.#byParent.set(link.parentPromptOperationId, siblings);
        this.#links.set(link.operationId, link);
        if (settlement !== null) this.#settlements.set(link.operationId, settlement);
    }

    #write(path: string, content: string, replace: boolean): void {
        if (!replace && existsSync(path)) {
            throw new ContractError("OperationConflict", "the model request record already exists");
        }
        const temporary = `${path}${temporaryMarker}${randomUUID()}`;
        let handle: number | undefined;
        try {
            handle = openSync(temporary, "wx", 0o600);
            writeSync(handle, content);
            fsyncSync(handle);
            closeSync(handle);
            handle = undefined;
            renameSync(temporary, path);
        } catch (error) {
            if (handle !== undefined) {
                try { closeSync(handle); } catch { /* 已关闭 */ }
            }
            try { rmSync(temporary, { force: true }); } catch { /* 保留现场，交由下次重放核对 */ }
            throw storageFailure(error);
        }
    }

    #load(): void {
        let names: string[];
        try {
            names = readdirSync(this.#directory).sort();
        } catch {
            throw new ContractError("StorageUnavailable", "the model request ledger directory is not readable");
        }
        for (const name of names) {
            if (name.startsWith(closedFilePrefix) && name.endsWith(closedFileSuffix)) {
                this.#loadClosed(name);
                continue;
            }
            if (!name.endsWith(linkFileSuffix)) continue;
            const record = this.#readRecord(name);
            if (name !== `${record.link.operationId}${linkFileSuffix}`) {
                corrupt(`model request record ${name} does not match its operation id`);
            }
            if (record.link.sessionId !== this.#sessionId) {
                corrupt(`model request record ${name} belongs to another session`);
            }
            this.#insert(record.link, record.settlement);
        }
    }

    #loadClosed(name: string): void {
        const parent = name.slice(closedFilePrefix.length, name.length - closedFileSuffix.length);
        try {
            validateContract("Uuid", parent);
        } catch {
            corrupt(`closure record ${name} has an invalid parent id`);
        }
        let parsed: unknown;
        try {
            parsed = JSON.parse(readFileSync(join(this.#directory, name), "utf8"));
        } catch {
            return corrupt(`closure record ${name} is unreadable`);
        }
        if (parsed === null || typeof parsed !== "object" || Array.isArray(parsed)) corrupt(`closure record ${name} is invalid`);
        const record = parsed as Record<string, unknown>;
        if (record.schemaVersion !== 1 || record.parentPromptOperationId !== parent ||
            Object.keys(record).sort().join(",") !== "closedAt,parentPromptOperationId,schemaVersion") {
            corrupt(`closure record ${name} is invalid`);
        }
        try {
            validateContract("UtcTimestamp", record.closedAt);
        } catch {
            corrupt(`closure record ${name} has an invalid timestamp`);
        }
        this.#closed.add(parent);
    }

    #readRecord(name: string): { link: ModelRequestLink; settlement: ModelRequestSettlement | null } {
        let parsed: unknown;
        try {
            parsed = JSON.parse(readFileSync(join(this.#directory, name), "utf8"));
        } catch {
            return corrupt(`model request record ${name} is unreadable`);
        }
        if (parsed === null || typeof parsed !== "object" || Array.isArray(parsed)) {
            corrupt(`model request record ${name} is invalid`);
        }
        const record = parsed as Record<string, unknown>;
        if (record.schemaVersion !== 1 || Object.keys(record).sort().join(",") !== "link,schemaVersion,settlement") {
            corrupt(`model request record ${name} is invalid`);
        }
        const link = contractOf("ModelRequestLink", record.link, `model request record ${name}`);
        return { link, settlement: settlementOf(record.settlement, `model request record ${name}`) };
    }
}
