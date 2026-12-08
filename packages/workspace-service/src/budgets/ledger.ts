import { createHash } from "node:crypto";
import {
    closeSync, existsSync, fsyncSync, mkdirSync, openSync, readFileSync, realpathSync, renameSync, rmSync,
    truncateSync, unlinkSync, writeFileSync, writeSync,
} from "node:fs";
import { join, resolve } from "node:path";
import { canonicalize, ContractError, validateContract } from "../../../contracts/src/index.ts";
import type { ModelRequestLink, Sha256, Uuid } from "../../../contracts/src/index.ts";

const schemaVersion = 1;
const compactAfterEntries = 64;

export const budgetLedgerFiles = {
    snapshot: "budget-ledger.snapshot.json",
    journal: "budget-ledger.journal",
    lock: "budget-ledger.lock",
} as const;

const states = ["reserved", "settled", "usage-unknown", "cancelled"] as const;
const stateSet = new Set<string>(states);

const linkFields = ["schemaVersion", "operationId", "parentPromptOperationId", "sessionId", "attemptId",
    "requestOrdinal", "previousModelOperationId", "contextSnapshotRef", "modelBindingRef", "admissionEpoch",
    "requestDigest"] as const;
const reservationFields = [...linkFields, "inputEstimate", "reservedOutput", "safetyMargin"] as const;

export type BudgetReservationState = (typeof states)[number];

export interface BudgetLedgerOptions {
    directory: string;
    /** 一个 scope 内所有会话/账号共用的 token 池；准入只读同一持久余额。 */
    limitTokens: number;
    pricingVersion: string;
}

export interface ExactModelUsage {
    outcome: "exact";
    inputTokens: number;
    outputTokens: number;
    billingUnit: string;
}

export interface UnknownModelUsage {
    outcome: "unknown";
}

export type BudgetUsage = ExactModelUsage | UnknownModelUsage;

export interface ModelRequestReservation extends ModelRequestLink {
    inputEstimate: number;
    reservedOutput: number;
    safetyMargin: number;
}

export interface BudgetReservationReceipt {
    operationId: Uuid;
    parentPromptOperationId: Uuid;
    requestOrdinal: number;
    state: BudgetReservationState;
    cost: number;
    pricingVersion: string;
    requestDigest: Sha256;
    /** 单调日志序号充当创建水位；墙钟不参与预算排序。 */
    sequence: number;
}

export interface ParentBudgetSummary {
    parentPromptOperationId: Uuid;
    totalCost: number;
    children: BudgetReservationReceipt[];
}

interface SettlementRecord {
    inputTokens: number;
    outputTokens: number;
    billingUnit: string;
    cost: number;
    sequence: number;
}

interface AdjustmentRecord {
    releaseTokens: number;
    remainingHeld: number;
    sequence: number;
}

interface ReservationRecord {
    link: ModelRequestLink;
    inputEstimate: number;
    reservedOutput: number;
    safetyMargin: number;
    pricingVersion: string;
    state: BudgetReservationState;
    reservedCost: number;
    heldCost: number;
    chargedCost: number;
    sequence: number;
    settlement?: SettlementRecord;
    adjustments: AdjustmentRecord[];
}

type LedgerEntry = {
    sequence: number;
    kind: "reserve";
    record: ReservationRecord;
} | {
    sequence: number;
    kind: "settle";
    operationId: Uuid;
    inputTokens: number;
    outputTokens: number;
    billingUnit: string;
} | {
    sequence: number;
    kind: "unknown";
    operationId: Uuid;
} | {
    sequence: number;
    kind: "cancel";
    operationId: Uuid;
} | {
    sequence: number;
    kind: "adjust";
    operationId: Uuid;
    releaseTokens: number;
    remainingHeld: number;
};

interface SnapshotBody {
    schemaVersion: 1;
    limitTokens: number;
    pricingVersion: string;
    sequence: number;
    records: ReservationRecord[];
}

const activeDirectories = new Set<string>();

function sha256(text: string): string {
    return createHash("sha256").update(text, "utf8").digest("hex");
}

function isObject(value: unknown): value is Record<string, unknown> {
    return value !== null && typeof value === "object" && !Array.isArray(value);
}

function count(value: unknown): value is number {
    return typeof value === "number" && Number.isSafeInteger(value) && value >= 0;
}

function hasOnlyKeys(value: Record<string, unknown>, keys: readonly string[]): boolean {
    return Object.keys(value).every(key => keys.includes(key));
}

function invalid(): never {
    throw new ContractError("InvalidContract");
}

function corrupt(): never {
    throw new ContractError("StateCorrupt");
}

function requireCount(value: unknown): number {
    if (!count(value)) corrupt();
    return value;
}

function requireText(value: unknown): string {
    if (typeof value !== "string" || value.length === 0 || value.length > 128) corrupt();
    return value;
}

function tokenCount(value: unknown): number {
    if (!count(value)) invalid();
    return value;
}

function isErrno(error: unknown, code: string): boolean {
    return isObject(error) && error.code === code;
}

function admissionReceipt(record: ReservationRecord): BudgetReservationReceipt {
    return {
        operationId: record.link.operationId,
        parentPromptOperationId: record.link.parentPromptOperationId,
        requestOrdinal: record.link.requestOrdinal,
        state: "reserved",
        cost: record.reservedCost,
        pricingVersion: record.pricingVersion,
        requestDigest: record.link.requestDigest,
        sequence: record.sequence,
    };
}

function currentReceipt(record: ReservationRecord): BudgetReservationReceipt {
    return {
        operationId: record.link.operationId,
        parentPromptOperationId: record.link.parentPromptOperationId,
        requestOrdinal: record.link.requestOrdinal,
        state: record.state,
        cost: record.state === "settled" ? record.chargedCost : record.heldCost,
        pricingVersion: record.pricingVersion,
        requestDigest: record.link.requestDigest,
        sequence: record.sequence,
    };
}

/** 单写者预算账本：快照文件 + 追加日志，预留先落盘再返回，重开按日志重建。 */
export class BudgetLedger {
    readonly #directoryKey: string;
    readonly #limitTokens: number;
    readonly #pricingVersion: string;
    readonly #snapshotPath: string;
    readonly #journalPath: string;
    readonly #lockPath: string;
    readonly #records = new Map<Uuid, ReservationRecord>();
    #sequence = 0;
    #journalEntries = 0;
    #closed = false;
    #broken = false;

    constructor(options: BudgetLedgerOptions) {
        if (!isObject(options)) invalid();
        const directory = options.directory;
        if (typeof directory !== "string" || directory.length === 0 ||
            !count(options.limitTokens) || options.limitTokens < 1 ||
            typeof options.pricingVersion !== "string" || options.pricingVersion.length < 1 ||
            options.pricingVersion.length > 128) {
            invalid();
        }
        const absolute = resolve(directory);
        let directoryKey: string;
        try {
            mkdirSync(absolute, { recursive: true });
            directoryKey = realpathSync.native(absolute);
        } catch {
            throw new ContractError("StorageUnavailable");
        }
        this.#directoryKey = directoryKey;
        this.#limitTokens = options.limitTokens;
        this.#pricingVersion = options.pricingVersion;
        this.#snapshotPath = join(absolute, budgetLedgerFiles.snapshot);
        this.#journalPath = join(absolute, budgetLedgerFiles.journal);
        this.#lockPath = join(absolute, budgetLedgerFiles.lock);
        if (activeDirectories.has(directoryKey)) throw new ContractError("OperationConflict");
        activeDirectories.add(directoryKey);
        let leaseHeld = false;
        try {
            this.#acquireWriterLease();
            leaseHeld = true;
            this.#loadSnapshot();
            this.#loadJournal();
        } catch (error) {
            activeDirectories.delete(directoryKey);
            if (leaseHeld) {
                try { unlinkSync(this.#lockPath); } catch { /* best-effort lease release */ }
            }
            throw error instanceof ContractError ? error : new ContractError("StorageUnavailable");
        }
    }

    /** 预留先持久再返回（durable reservation precedes dispatch）；成功前不改动任何持久状态。 */
    reserve(input: ModelRequestReservation): BudgetReservationReceipt {
        this.#requireUsable();
        if (!isObject(input) || !hasOnlyKeys(input, reservationFields)) invalid();
        const link = this.#linkOf(input);
        const inputEstimate = tokenCount(input.inputEstimate);
        const reservedOutput = tokenCount(input.reservedOutput);
        const safetyMargin = tokenCount(input.safetyMargin);
        const cost = inputEstimate + reservedOutput + safetyMargin;
        if (!Number.isSafeInteger(cost)) invalid();

        const existing = this.#records.get(link.operationId);
        if (existing) {
            if (canonicalize(existing.link) !== canonicalize(link)) throw new ContractError("OperationConflict");
            return admissionReceipt(existing);
        }

        const siblings = this.#siblings(link.parentPromptOperationId);
        for (const sibling of siblings) {
            if (sibling.link.sessionId !== link.sessionId || sibling.link.attemptId !== link.attemptId) {
                throw new ContractError("OperationConflict");
            }
        }
        const highestOrdinal = siblings.reduce((highest, sibling) => Math.max(highest, sibling.link.requestOrdinal), 0);
        if (link.requestOrdinal !== highestOrdinal + 1) throw new ContractError("OperationConflict");
        if (link.requestOrdinal > 1) {
            const previousId = link.previousModelOperationId;
            if (previousId === undefined) throw new ContractError("OperationConflict");
            const previous = this.#records.get(previousId);
            if (!previous || previous.link.parentPromptOperationId !== link.parentPromptOperationId ||
                previous.link.requestOrdinal !== link.requestOrdinal - 1 ||
                previous.link.sessionId !== link.sessionId || previous.link.attemptId !== link.attemptId) {
                throw new ContractError("OperationConflict");
            }
        }

        if (this.#limitTokens - this.#consumed() < cost) throw new ContractError("ResourceBusy");

        const record: ReservationRecord = {
            link: JSON.parse(canonicalize(link)) as ModelRequestLink,
            inputEstimate, reservedOutput, safetyMargin, pricingVersion: this.#pricingVersion,
            state: "reserved", reservedCost: cost, heldCost: cost, chargedCost: 0,
            sequence: this.#sequence + 1, adjustments: [],
        };
        this.#commit({ sequence: record.sequence, kind: "reserve", record });
        return admissionReceipt(record);
    }

    /** 精确用量释放差额；unknown 保留原预留成本，不填0也不换ID重发。 */
    settle(operationId: Uuid, usage: BudgetUsage): BudgetReservationReceipt {
        this.#requireUsable();
        const id = this.#uuid(operationId);
        const parsed = usageOf(usage);
        const record = this.#records.get(id);
        if (!record) throw new ContractError("OperationConflict");
        if (parsed.outcome === "unknown") {
            if (record.state === "settled") throw new ContractError("OperationConflict");
            if (record.state !== "reserved") return currentReceipt(record);
            this.#commit({ sequence: this.#sequence + 1, kind: "unknown", operationId: id });
            return currentReceipt(record);
        }
        if (record.state === "settled" && record.settlement !== undefined &&
            record.settlement.inputTokens === parsed.inputTokens &&
            record.settlement.outputTokens === parsed.outputTokens &&
            record.settlement.billingUnit === parsed.billingUnit) {
            return currentReceipt(record);
        }
        this.#commit({
            sequence: this.#sequence + 1, kind: "settle", operationId: id,
            inputTokens: parsed.inputTokens, outputTokens: parsed.outputTokens, billingUnit: parsed.billingUnit,
        });
        return currentReceipt(record);
    }

    /** 取消只标记状态；未结预留仍按未知保留，等待精确对账或显式 adjust。 */
    cancel(operationId: Uuid): BudgetReservationReceipt {
        this.#requireUsable();
        const id = this.#uuid(operationId);
        const record = this.#records.get(id);
        if (!record) throw new ContractError("OperationConflict");
        if (record.state === "cancelled") return currentReceipt(record);
        if (record.state !== "reserved") throw new ContractError("OperationConflict");
        this.#commit({ sequence: this.#sequence + 1, kind: "cancel", operationId: id });
        return currentReceipt(record);
    }

    /** 显式对账释放路径：只按请求的 token 数释放一次，不推断远端已停止计费。 */
    adjust(operationId: Uuid, input: { releaseTokens: number }): BudgetReservationReceipt {
        this.#requireUsable();
        const id = this.#uuid(operationId);
        if (!isObject(input) || !hasOnlyKeys(input, ["releaseTokens"]) || !count(input.releaseTokens) ||
            input.releaseTokens < 1) {
            invalid();
        }
        const record = this.#records.get(id);
        if (!record) throw new ContractError("OperationConflict");
        if (record.state !== "usage-unknown" && record.state !== "cancelled") throw new ContractError("OperationConflict");
        if (input.releaseTokens > record.heldCost) throw new ContractError("OperationConflict");
        const remainingHeld = record.heldCost - input.releaseTokens;
        this.#commit({
            sequence: this.#sequence + 1, kind: "adjust", operationId: id,
            releaseTokens: input.releaseTokens, remainingHeld,
        });
        return currentReceipt(record);
    }

    receipt(operationId: Uuid): BudgetReservationReceipt | undefined {
        this.#requireUsable();
        const record = this.#records.get(this.#uuid(operationId));
        return record === undefined ? undefined : currentReceipt(record);
    }

    /** 父prompt只聚合，不重复计费；子记录按登记序号排序。 */
    byParent(parentPromptOperationId: Uuid): ParentBudgetSummary {
        this.#requireUsable();
        const parent = this.#uuid(parentPromptOperationId);
        const children = this.#siblings(parent)
            .sort((left, right) => left.link.requestOrdinal - right.link.requestOrdinal)
            .map(currentReceipt);
        return {
            parentPromptOperationId: parent,
            totalCost: children.reduce((total, child) => total + child.cost, 0),
            children,
        };
    }

    pending(): Uuid[] {
        this.#requireUsable();
        return [...this.#records.values()]
            .filter(record => record.state !== "settled")
            .sort((left, right) => left.sequence - right.sequence)
            .map(record => record.link.operationId);
    }

    remainingTokens(): number {
        this.#requireUsable();
        return this.#limitTokens - this.#consumed();
    }

    close(): void {
        if (this.#closed) return;
        this.#closed = true;
        activeDirectories.delete(this.#directoryKey);
        try { unlinkSync(this.#lockPath); } catch { /* the lease file may already be gone */ }
    }

    #requireUsable(): void {
        if (this.#closed) throw new ContractError("StorageUnavailable");
        if (this.#broken) throw new ContractError("StorageWriteFailed");
    }

    #uuid(value: unknown): Uuid {
        try { return validateContract("Uuid", value); } catch { throw new ContractError("InvalidContract"); }
    }

    #linkOf(input: Record<string, unknown>): ModelRequestLink {
        const picked: Record<string, unknown> = {};
        for (const key of linkFields) {
            if (input[key] !== undefined) picked[key] = input[key];
        }
        try { return validateContract("ModelRequestLink", picked); } catch { throw new ContractError("InvalidContract"); }
    }

    #siblings(parentPromptOperationId: Uuid): ReservationRecord[] {
        return [...this.#records.values()]
            .filter(record => record.link.parentPromptOperationId === parentPromptOperationId);
    }

    #consumed(): number {
        let total = 0;
        for (const record of this.#records.values()) {
            total += record.state === "settled" ? record.chargedCost : record.heldCost;
        }
        return total;
    }

    #commit(entry: LedgerEntry): void {
        this.#appendJournal(entry);
        try {
            this.#applyEntry(entry);
        } catch (error) {
            // 已落盘条目必须能重放；本实例继续写会与日志不一致。
            this.#broken = true;
            throw error;
        }
        this.#sequence = entry.sequence;
        this.#journalEntries += 1;
        this.#compactIfNeeded();
    }

    #applyEntry(entry: LedgerEntry): void {
        switch (entry.kind) {
            case "reserve": {
                const { record } = entry;
                if (this.#records.has(record.link.operationId)) corrupt();
                this.#records.set(record.link.operationId, record);
                return;
            }
            case "settle": {
                const record = this.#records.get(entry.operationId);
                if (!record) corrupt();
                const cost = entry.inputTokens + entry.outputTokens;
                record.state = "settled";
                record.heldCost = 0;
                record.chargedCost = cost;
                record.settlement = {
                    inputTokens: entry.inputTokens, outputTokens: entry.outputTokens,
                    billingUnit: entry.billingUnit, cost, sequence: entry.sequence,
                };
                return;
            }
            case "unknown": {
                const record = this.#records.get(entry.operationId);
                if (!record || (record.state !== "reserved" && record.state !== "usage-unknown")) corrupt();
                record.state = "usage-unknown";
                return;
            }
            case "cancel": {
                const record = this.#records.get(entry.operationId);
                if (!record || record.state !== "reserved") corrupt();
                record.state = "cancelled";
                return;
            }
            case "adjust": {
                const record = this.#records.get(entry.operationId);
                if (!record || (record.state !== "usage-unknown" && record.state !== "cancelled")) corrupt();
                if (entry.releaseTokens < 1 || entry.remainingHeld < 0 ||
                    record.heldCost !== entry.remainingHeld + entry.releaseTokens) {
                    corrupt();
                }
                record.heldCost = entry.remainingHeld;
                record.adjustments.push({
                    releaseTokens: entry.releaseTokens, remainingHeld: entry.remainingHeld, sequence: entry.sequence,
                });
                return;
            }
            default:
                corrupt();
        }
    }

    #appendJournal(entry: LedgerEntry): void {
        const line = canonicalize({ checksum: sha256(canonicalize(entry)), payload: entry }) + "\n";
        let fd: number | undefined;
        try {
            fd = openSync(this.#journalPath, "a", 0o600);
            const bytes = Buffer.from(line, "utf8");
            let offset = 0;
            while (offset < bytes.length) {
                const written = writeSync(fd, bytes, offset, bytes.length - offset);
                if (written <= 0) throw new Error("short journal write");
                offset += written;
            }
            fsyncSync(fd);
            closeSync(fd);
            fd = undefined;
        } catch {
            this.#broken = true;
            throw new ContractError("StorageWriteFailed");
        } finally {
            if (fd !== undefined) {
                try { closeSync(fd); } catch { this.#broken = true; }
            }
        }
    }

    #compactIfNeeded(): void {
        if (this.#journalEntries < compactAfterEntries) return;
        try {
            this.#writeSnapshot();
            truncateSync(this.#journalPath, 0);
            this.#journalEntries = 0;
        } catch {
            // 预留已由日志持久；压缩失败只延迟回收，不影响已提交状态。
        }
    }

    #writeSnapshot(): void {
        const body: SnapshotBody = {
            schemaVersion: 1,
            limitTokens: this.#limitTokens,
            pricingVersion: this.#pricingVersion,
            sequence: this.#sequence,
            records: [...this.#records.values()].sort((left, right) => left.sequence - right.sequence),
        };
        const content = canonicalize({ checksum: sha256(canonicalize(body)), payload: body });
        const temp = this.#snapshotPath + ".tmp";
        let fd: number | undefined;
        try {
            fd = openSync(temp, "w", 0o600);
            const bytes = Buffer.from(content, "utf8");
            let offset = 0;
            while (offset < bytes.length) {
                const written = writeSync(fd, bytes, offset, bytes.length - offset);
                if (written <= 0) throw new Error("short snapshot write");
                offset += written;
            }
            fsyncSync(fd);
            closeSync(fd);
            fd = undefined;
            renameSync(temp, this.#snapshotPath);
        } catch (error) {
            if (fd !== undefined) {
                try { closeSync(fd); } catch { /* best-effort cleanup */ }
            }
            try { rmSync(temp, { force: true }); } catch { /* best-effort cleanup */ }
            throw error;
        }
    }

    #loadSnapshot(): void {
        if (!existsSync(this.#snapshotPath)) return;
        let content: string;
        let parsed: unknown;
        try {
            content = readFileSync(this.#snapshotPath, "utf8");
            parsed = JSON.parse(content);
        } catch {
            throw new ContractError("StateCorrupt");
        }
        if (!isObject(parsed) || typeof parsed.checksum !== "string" || !isObject(parsed.payload)) corrupt();
        const body = parsed.payload;
        if (parsed.checksum !== sha256(canonicalize(body))) corrupt();
        if (canonicalize(parsed) !== content) corrupt();
        if (typeof body.schemaVersion === "number" && body.schemaVersion > schemaVersion) {
            throw new ContractError("RestoreSchemaUnsupported");
        }
        if (body.schemaVersion !== schemaVersion) corrupt();
        if (body.limitTokens !== this.#limitTokens || body.pricingVersion !== this.#pricingVersion) {
            throw new ContractError("OperationConflict");
        }
        const sequence = requireCount(body.sequence);
        if (!Array.isArray(body.records)) corrupt();
        let previousSequence = 0;
        for (const value of body.records) {
            const record = this.#validateRecord(value);
            if (record.sequence <= previousSequence || record.sequence > sequence) corrupt();
            if (this.#records.has(record.link.operationId)) corrupt();
            previousSequence = record.sequence;
            this.#records.set(record.link.operationId, record);
        }
        this.#sequence = sequence;
    }

    #loadJournal(): void {
        if (!existsSync(this.#journalPath)) return;
        let bytes: Buffer;
        try {
            bytes = readFileSync(this.#journalPath);
        } catch {
            throw new ContractError("StorageUnavailable");
        }
        const end = bytes.lastIndexOf(0x0a) + 1;
        const torn = end < bytes.length;
        let expected = this.#sequence + 1;
        let applied = 0;
        if (end > 0) {
            const text = bytes.subarray(0, end).toString("utf8");
            for (const line of text.split("\n")) {
                if (line.length === 0) continue;
                const entry = this.#parseEntry(line);
                if (entry.sequence < expected) {
                    // 压缩成功但截断失败时，快照已覆盖这些条目，只按序号跳过。
                    continue;
                }
                if (entry.sequence !== expected) corrupt();
                this.#applyEntry(entry);
                expected += 1;
                applied += 1;
            }
        }
        if (torn) {
            try {
                truncateSync(this.#journalPath, end);
            } catch {
                throw new ContractError("StorageUnavailable");
            }
        }
        this.#sequence = expected - 1;
        this.#journalEntries = applied;
    }

    #parseEntry(line: string): LedgerEntry {
        let parsed: unknown;
        try {
            parsed = JSON.parse(line);
        } catch {
            throw new ContractError("StateCorrupt");
        }
        if (!isObject(parsed) || typeof parsed.checksum !== "string" || !isObject(parsed.payload)) corrupt();
        if (parsed.checksum !== sha256(canonicalize(parsed.payload))) corrupt();
        if (canonicalize(parsed) !== line) corrupt();
        return this.#validateEntry(parsed.payload);
    }

    #validateEntry(value: Record<string, unknown>): LedgerEntry {
        const sequence = requireCount(value.sequence);
        if (sequence < 1) corrupt();
        const kind = value.kind;
        if (kind === "reserve") {
            const record = this.#validateRecord(value.record);
            if (record.state !== "reserved" || record.heldCost !== record.reservedCost) corrupt();
            return { sequence, kind, record };
        }
        if (kind === "settle") {
            const operationId = this.#storedUuid(value.operationId);
            const inputTokens = requireCount(value.inputTokens);
            const outputTokens = requireCount(value.outputTokens);
            const billingUnit = requireText(value.billingUnit);
            if (!Number.isSafeInteger(inputTokens + outputTokens)) corrupt();
            return { sequence, kind, operationId, inputTokens, outputTokens, billingUnit };
        }
        if (kind === "unknown" || kind === "cancel") {
            return { sequence, kind, operationId: this.#storedUuid(value.operationId) };
        }
        if (kind === "adjust") {
            const operationId = this.#storedUuid(value.operationId);
            const releaseTokens = requireCount(value.releaseTokens);
            const remainingHeld = requireCount(value.remainingHeld);
            if (releaseTokens < 1) corrupt();
            return { sequence, kind, operationId, releaseTokens, remainingHeld };
        }
        corrupt();
    }

    #validateRecord(value: unknown): ReservationRecord {
        if (!isObject(value)) corrupt();
        if (value.pricingVersion !== this.#pricingVersion) throw new ContractError("OperationConflict");
        let link: ModelRequestLink;
        try {
            link = validateContract("ModelRequestLink", value.link);
        } catch {
            throw new ContractError("StateCorrupt");
        }
        const sequence = requireCount(value.sequence);
        if (sequence < 1) corrupt();
        const inputEstimate = requireCount(value.inputEstimate);
        const reservedOutput = requireCount(value.reservedOutput);
        const safetyMargin = requireCount(value.safetyMargin);
        const reservedCost = requireCount(value.reservedCost);
        if (reservedCost !== inputEstimate + reservedOutput + safetyMargin) corrupt();
        const heldCost = requireCount(value.heldCost);
        const chargedCost = requireCount(value.chargedCost);
        const state = value.state;
        if (typeof state !== "string" || !stateSet.has(state)) corrupt();
        let settlement: SettlementRecord | undefined;
        if (state === "settled") {
            if (heldCost !== 0 || !isObject(value.settlement)) corrupt();
            const candidate = value.settlement;
            const inputTokens = requireCount(candidate.inputTokens);
            const outputTokens = requireCount(candidate.outputTokens);
            const billingUnit = requireText(candidate.billingUnit);
            const cost = requireCount(candidate.cost);
            const at = requireCount(candidate.sequence);
            if (cost !== inputTokens + outputTokens || chargedCost !== cost || at < 1) corrupt();
            settlement = { inputTokens, outputTokens, billingUnit, cost, sequence: at };
        } else if (chargedCost !== 0 || value.settlement !== undefined || heldCost > reservedCost) {
            corrupt();
        }
        const adjustments = value.adjustments === undefined ? [] : value.adjustments;
        if (!Array.isArray(adjustments)) corrupt();
        let held = reservedCost;
        const trail: AdjustmentRecord[] = [];
        for (const entry of adjustments) {
            if (!isObject(entry)) corrupt();
            const releaseTokens = requireCount(entry.releaseTokens);
            const remainingHeld = requireCount(entry.remainingHeld);
            const at = requireCount(entry.sequence);
            if (releaseTokens < 1 || at < 1 || remainingHeld !== held - releaseTokens || remainingHeld < 0) corrupt();
            trail.push({ releaseTokens, remainingHeld, sequence: at });
            held = remainingHeld;
        }
        if (held !== heldCost) corrupt();
        if (state === "reserved" && heldCost !== reservedCost) corrupt();
        return {
            link: JSON.parse(canonicalize(link)) as ModelRequestLink,
            inputEstimate, reservedOutput, safetyMargin, pricingVersion: this.#pricingVersion,
            state: state as BudgetReservationState,
            reservedCost, heldCost, chargedCost, sequence,
            ...(settlement === undefined ? {} : { settlement }),
            adjustments: trail,
        };
    }

    #storedUuid(value: unknown): Uuid {
        try { return validateContract("Uuid", value); } catch { throw new ContractError("StateCorrupt"); }
    }

    #acquireWriterLease(): void {
        const lease = canonicalize({ pid: process.pid });
        try {
            writeFileSync(this.#lockPath, lease, { flag: "wx", mode: 0o600 });
            return;
        } catch (error) {
            if (!isErrno(error, "EEXIST")) throw new ContractError("StorageUnavailable");
        }
        let owner = 0;
        try {
            const parsed: unknown = JSON.parse(readFileSync(this.#lockPath, "utf8"));
            if (isObject(parsed) && count(parsed.pid)) owner = parsed.pid;
        } catch {
            owner = 0;
        }
        if (owner > 0 && this.#processAlive(owner)) throw new ContractError("WriterLeaseStale");
        rmSync(this.#lockPath, { force: true });
        try {
            writeFileSync(this.#lockPath, lease, { flag: "wx", mode: 0o600 });
        } catch {
            throw new ContractError("WriterLeaseStale");
        }
    }

    #processAlive(pid: number): boolean {
        if (pid === process.pid) return true;
        try {
            process.kill(pid, 0);
            return true;
        } catch (error) {
            return isErrno(error, "EPERM");
        }
    }
}

function usageOf(value: unknown): BudgetUsage {
    if (!isObject(value) || typeof value.outcome !== "string") invalid();
    if (value.outcome === "exact") {
        if (!hasOnlyKeys(value, ["outcome", "inputTokens", "outputTokens", "billingUnit"]) ||
            !count(value.inputTokens) || !count(value.outputTokens) ||
            typeof value.billingUnit !== "string" || value.billingUnit.length < 1 || value.billingUnit.length > 64) {
            invalid();
        }
        if (!Number.isSafeInteger(value.inputTokens + value.outputTokens)) invalid();
        return {
            outcome: "exact", inputTokens: value.inputTokens, outputTokens: value.outputTokens,
            billingUnit: value.billingUnit,
        };
    }
    if (value.outcome === "unknown" && hasOnlyKeys(value, ["outcome"])) return { outcome: "unknown" };
    invalid();
}
