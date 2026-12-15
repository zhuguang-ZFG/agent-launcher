// F10 容量控制：同一 HostAuthority/物理卷上的并发空间预留、受保护控制回执预算与低水位状态。
// 逻辑预留协调本产品多生产者；freeBytes 只是有时间戳的实际观测，不保证外部程序不占磁盘。

import { createHash, randomUUID } from "node:crypto";
import {
    closeSync, fsyncSync, lstatSync, mkdirSync, openSync, readFileSync, readdirSync, realpathSync, renameSync,
    statfsSync, unlinkSync, writeSync,
} from "node:fs";
import { join, resolve } from "node:path";
import { canonicalize, ContractError } from "../../../contracts/src/index.ts";
import type { Sha256, UtcTimestamp, Uuid } from "../../../contracts/src/index.ts";

const schemaVersion = 1;
const stateFile = "capacity-state.json";
const leaseFile = "capacity.lock";

export type CapacityState = "normal" | "low" | "write-blocked" | "recovering";

export interface VolumeIdentity {
    volumeIdentity: string;
    realPathIdentity: string;
}

/**
 * 物理卷探测窄接口。HostAuthority 的真实实现与测试替身共用同一形状；
 * 未建立共同仲裁的另一 SID 实例不得复用同一账本宣称跨账户预留已协调。
 */
export interface VolumeProbe {
    /** 规范路径与物理卷身份；卷不可读或被替换时返回 undefined。 */
    identify(path: string): VolumeIdentity | undefined;
    /** 当前剩余字节；这是观测值，不是预留承诺。 */
    freeBytes(path: string): number;
}

/** 默认探测：realpath + lstat 提供目录身份，statfs 提供剩余空间。 */
export class FsVolumeProbe implements VolumeProbe {
    identify(path: string): VolumeIdentity | undefined {
        try {
            const real = realpathSync.native(path);
            const stat = lstatSync(real, { bigint: true });
            const realPathIdentity = stat.ino === 0n ? sha256(real) : `${stat.dev}:${stat.ino}`;
            return { volumeIdentity: `vol-${stat.dev}`, realPathIdentity };
        } catch {
            return undefined;
        }
    }

    freeBytes(path: string): number {
        const stat = statfsSync(path, { bigint: true });
        return Number(stat.bavail * stat.bsize);
    }
}

export interface CapacityPolicy {
    /** 磁盘低水位：freeBytes 低于该值拒绝新的大写入。 */
    lowWaterBytes: number;
    /** 独立受保护的控制回执预算；普通日志/附件/缓存不能消耗。 */
    controlReserveBytes: number;
    /** freeBytes 低于该值进入 write-blocked；正常发布建议等于控制预算。 */
    writeBlockFloorBytes: number;
    /** 生产者按批次增长写入的上限。 */
    batchBytes: number;
}

export interface CapacityLedgerOptions {
    directory: string;
    hostAuthorityId: Uuid;
    authorityEpoch: Uuid;
    /** 卷基准路径：身份与剩余空间都从该路径观测。 */
    volumePath: string;
    probe: VolumeProbe;
    policy: CapacityPolicy;
    now?: () => UtcTimestamp;
}

export interface ReservationRequest {
    rootId: Uuid;
    restoreGeneration?: Uuid;
    operationId: Uuid;
    purpose: string;
    estimatedBytes: number;
    maxBytes: number;
    expiresAt: UtcTimestamp;
    /** 控制回执写入使用独立预算；普通日志/附件不得置 true。 */
    control?: boolean;
    /** 观测 CAS：与最新 capacity 观测代不符时返回 StorageReservationConflict。 */
    expectedObservationToken?: number;
}

export type ReservationState = "reserved" | "consuming" | "committed" | "released";

export interface StorageReservation {
    id: Uuid;
    rootId: Uuid;
    restoreGeneration?: Uuid;
    operationId: Uuid;
    hostAuthorityId: Uuid;
    authorityEpoch: Uuid;
    volumeIdentity: string;
    purpose: string;
    estimatedBytes: number;
    maxBytes: number;
    consumedBytes: number;
    expiresAt: UtcTimestamp;
    state: ReservationState;
    control: boolean;
}

export interface CapacitySnapshot {
    hostAuthorityId: Uuid;
    authorityEpoch: Uuid;
    volumeIdentity: string;
    freeBytes: number;
    observedAt: UtcTimestamp;
    /** 已承诺但尚未实际消耗的额度（普通+控制）。 */
    reservedBytes: number;
    controlReserveBytes: number;
    state: CapacityState;
    /** 低/写阻塞时被要求受控停止的活动生产者预留 id。 */
    blockedProducers: Uuid[];
    /** 观测代：CapacitySnapshot 与 reserve 的 CAS 令牌。 */
    observationToken: number;
}

interface PersistedPayload {
    schemaVersion: 1;
    hostAuthorityId: Uuid;
    authorityEpoch: Uuid;
    volumeIdentity: string;
    observation: { token: number; freeBytes: number; observedAt: UtcTimestamp };
    state: CapacityState;
    reservations: StorageReservation[];
}

const activeDirectories = new Set<string>();

function isObject(value: unknown): value is Record<string, unknown> {
    return value !== null && typeof value === "object" && !Array.isArray(value);
}

function count(value: unknown): value is number {
    return typeof value === "number" && Number.isSafeInteger(value) && value >= 0;
}

function identifier(value: unknown): value is string {
    return typeof value === "string" && value.length > 0 && value.length <= 4096 && value.trim() === value;
}

function sha256(text: string): Sha256 {
    return createHash("sha256").update(text, "utf8").digest("hex");
}

function invalid(): never {
    throw new ContractError("InvalidContract");
}

function corrupt(): never {
    throw new ContractError("StateCorrupt");
}

function isErrno(error: unknown, code: string): boolean {
    return isObject(error) && error.code === code;
}

function requireUtc(value: unknown): UtcTimestamp {
    if (typeof value !== "string" || Number.isNaN(Date.parse(value)) || new Date(value).toISOString() !== value) corrupt();
    return value;
}

/** 单写者容量账本：状态原子替换持久化，重开按校验摘要重建。 */
export class CapacityLedger {
    readonly #directory: string;
    readonly #volumePath: string;
    readonly #probe: VolumeProbe;
    readonly #policy: CapacityPolicy;
    readonly #now: () => UtcTimestamp;
    readonly #statePath: string;
    readonly #leasePath: string;
    readonly #directoryKey: string;
    readonly #reservations = new Map<Uuid, StorageReservation>();
    #hostAuthorityId: Uuid;
    #authorityEpoch: Uuid;
    #volumeIdentity = "";
    #observationToken = 0;
    #freeBytes = 0;
    #observedAt: UtcTimestamp;
    #state: CapacityState = "normal";
    #persistedState: CapacityState = "normal";
    #closed = false;
    #leaseHeld = false;

    constructor(options: CapacityLedgerOptions) {
        if (!isObject(options) || !isObject(options.policy)) invalid();
        const policy = options.policy;
        if (!count(policy.lowWaterBytes) || !count(policy.controlReserveBytes) || !count(policy.writeBlockFloorBytes) ||
            !count(policy.batchBytes) || policy.batchBytes < 1 || policy.writeBlockFloorBytes > policy.lowWaterBytes) {
            invalid();
        }
        if (!identifier(options.hostAuthorityId) || !identifier(options.authorityEpoch) ||
            typeof options.volumePath !== "string" || options.volumePath.length === 0 ||
            typeof options.directory !== "string" || options.directory.length === 0) {
            invalid();
        }
        const directory = resolve(options.directory);
        let directoryKey: string;
        try {
            mkdirSync(directory, { recursive: true });
            directoryKey = realpathSync.native(directory);
        } catch {
            throw new ContractError("StorageUnavailable");
        }
        this.#directory = directory;
        this.#volumePath = resolve(options.volumePath);
        this.#probe = options.probe;
        this.#policy = { ...policy };
        this.#now = options.now ?? (() => new Date().toISOString());
        this.#statePath = join(directory, stateFile);
        this.#leasePath = join(directory, leaseFile);
        this.#directoryKey = directoryKey;
        this.#hostAuthorityId = options.hostAuthorityId;
        this.#authorityEpoch = options.authorityEpoch;
        this.#observedAt = this.#now();
        if (activeDirectories.has(directoryKey)) throw new ContractError("OperationConflict");
        activeDirectories.add(directoryKey);
        try {
            this.#acquireLease();
            this.#load();
            this.#checkAdmission("open");
        } catch (error) {
            activeDirectories.delete(directoryKey);
            this.#releaseLease();
            throw error instanceof ContractError ? error : new ContractError("StorageUnavailable");
        }
    }

    get isClosed(): boolean { return this.#closed; }

    /** 观测实际剩余空间并推进观测代；状态由观测与策略共同决定。 */
    observe(): CapacitySnapshot {
        this.#requireUsable();
        this.#observeInternal();
        this.#persist();
        return this.snapshot();
    }

    /** 当前快照不重新探测磁盘；freeBytes 是最近一次观测的时间戳事实。 */
    snapshot(): CapacitySnapshot {
        this.#requireUsable();
        return {
            hostAuthorityId: this.#hostAuthorityId,
            authorityEpoch: this.#authorityEpoch,
            volumeIdentity: this.#volumeIdentity,
            freeBytes: this.#freeBytes,
            observedAt: this.#observedAt,
            reservedBytes: this.#outstanding().reduce((total, record) => total + (record.maxBytes - record.consumedBytes), 0),
            controlReserveBytes: this.#policy.controlReserveBytes,
            state: this.#state,
            blockedProducers: this.#blockedProducers(),
            observationToken: this.#observationToken,
        };
    }

    reservation(id: Uuid): StorageReservation | undefined {
        this.#requireUsable();
        const record = this.#reservations.get(id);
        return record === undefined ? undefined : structuredClone(record);
    }

    /** 并发预留：准入按最新观测与全部未消耗承诺计算，成功后立即原子持久。 */
    reserve(request: ReservationRequest): StorageReservation {
        this.#requireUsable();
        if (!isObject(request) || !identifier(request.rootId) || !identifier(request.operationId) ||
            (request.restoreGeneration !== undefined && !identifier(request.restoreGeneration)) ||
            typeof request.purpose !== "string" || request.purpose.length === 0 || request.purpose.length > 256 ||
            !count(request.estimatedBytes) || !count(request.maxBytes) || request.maxBytes < request.estimatedBytes ||
            request.maxBytes < 1 || (request.control !== undefined && typeof request.control !== "boolean")) {
            invalid();
        }
        const expiresAt = requireUtc(request.expiresAt);
        const control = request.control === true;
        // 已消耗的额度不再计入预留，准入前必须重读包含实际写入的卷余额。
        this.#checkAdmission("admission");
        if (request.expectedObservationToken !== undefined) {
            if (!count(request.expectedObservationToken)) invalid();
            if (request.expectedObservationToken !== this.#observationToken) {
                throw new ContractError("StorageReservationConflict", "capacity observation changed after the caller snapshot");
            }
        }
        if (!control && (this.#state === "write-blocked" || this.#state === "recovering")) {
            throw new ContractError("StorageCapacityExceeded", `volume is ${this.#state}; ordinary producers must hold`);
        }
        const outstanding = this.#outstanding();
        if (control) {
            const held = outstanding.filter(record => record.control)
                .reduce((total, record) => total + (record.maxBytes - record.consumedBytes), 0);
            const available = this.#policy.controlReserveBytes - held;
            if (request.maxBytes > available) {
                throw new ContractError("StorageCapacityExceeded", "control receipt budget is exhausted");
            }
        } else {
            const held = outstanding.filter(record => !record.control)
                .reduce((total, record) => total + (record.maxBytes - record.consumedBytes), 0);
            // reservedBytes 已从未消耗承诺递减，不能再从 freeBytes 重复扣减已写内容。
            const available = this.#freeBytes - this.#policy.controlReserveBytes - this.#policy.lowWaterBytes - held;
            if (request.maxBytes > available) {
                throw new ContractError("StorageCapacityExceeded",
                    `reservation of ${request.maxBytes} bytes exceeds available ${Math.max(0, available)}`);
            }
        }
        const record: StorageReservation = {
            id: randomUUID(),
            rootId: request.rootId,
            ...(request.restoreGeneration === undefined ? {} : { restoreGeneration: request.restoreGeneration }),
            operationId: request.operationId,
            hostAuthorityId: this.#hostAuthorityId,
            authorityEpoch: this.#authorityEpoch,
            volumeIdentity: this.#volumeIdentity,
            purpose: request.purpose,
            estimatedBytes: request.estimatedBytes,
            maxBytes: request.maxBytes,
            consumedBytes: 0,
            expiresAt,
            state: "reserved",
            control,
        };
        return this.#saveReservation(record);
    }

    /** 按批次增长；累计消耗不能超过 maxBytes，也不能把无限输出塞进内存。 */
    consume(id: Uuid, bytes: number): StorageReservation {
        this.#requireUsable();
        if (!identifier(id) || !count(bytes) || bytes < 1) invalid();
        const record = this.#reservations.get(id);
        if (!record || (record.state !== "reserved" && record.state !== "consuming")) {
            throw new ContractError("StorageReservationConflict", "reservation is not consuming");
        }
        if (record.consumedBytes + bytes > record.maxBytes) {
            throw new ContractError("StorageCapacityExceeded", "batch would exceed the reserved maximum");
        }
        return this.#saveReservation({ ...record, consumedBytes: record.consumedBytes + bytes, state: "consuming" });
    }

    /** 提交结算：释放未使用部分，只保留实际消耗。 */
    commit(id: Uuid, input: { consumedBytes?: number } = {}): StorageReservation {
        this.#requireUsable();
        if (!identifier(id) || !isObject(input)) invalid();
        const record = this.#reservations.get(id);
        if (!record || (record.state !== "reserved" && record.state !== "consuming")) {
            throw new ContractError("StorageReservationConflict", "reservation is not live");
        }
        const consumed = input.consumedBytes ?? record.consumedBytes;
        if (!count(consumed) || consumed > record.maxBytes || consumed < record.consumedBytes) invalid();
        return this.#saveReservation({ ...record, consumedBytes: consumed, state: "committed" });
    }

    /**
     * 释放只回收未使用额度。过期或仍有活动生产者的预留必须先确认停止/缩减写入范围，
     * expiresAt 从不自动释放活动/effect-unknown 生产者的承诺。
     */
    release(id: Uuid, input: { producerStopped?: boolean } = {}): StorageReservation {
        this.#requireUsable();
        if (!identifier(id) || !isObject(input)) invalid();
        const record = this.#reservations.get(id);
        if (!record || (record.state !== "reserved" && record.state !== "consuming")) {
            throw new ContractError("StorageReservationConflict", "reservation is not live");
        }
        const expired = Date.parse(record.expiresAt) <= Date.parse(this.#now());
        if (input.producerStopped !== true && (record.state === "consuming" || expired)) {
            throw new ContractError("StorageReservationConflict",
                "active or expired reservation requires a confirmed producer stop before release");
        }
        return this.#saveReservation({ ...record, state: "released" });
    }

    /** 运维确认已回收空间后显式退出 write-blocked/recovering，不静默恢复普通写入。 */
    acknowledgeRecovery(): CapacitySnapshot {
        this.#requireUsable();
        this.#observeInternal();
        const state = this.#state === "recovering" && this.#freeBytes > this.#policy.lowWaterBytes ? "normal" : this.#state;
        this.#persist(this.#reservations, state);
        this.#state = state;
        return this.snapshot();
    }

    close(): void {
        if (this.#closed) return;
        this.#closed = true;
        activeDirectories.delete(this.#directoryKey);
        this.#releaseLease();
    }

    #requireUsable(): void {
        if (this.#closed) throw new ContractError("StorageUnavailable");
    }

    #nowUtc(): UtcTimestamp {
        return requireUtc(this.#now());
    }

    #checkAdmission(mode: "open" | "admission"): void {
        this.#observeInternal(mode);
        // 首次写入失败后，即使余额未变或已回升，拒绝准入前也要补写恢复要求。
        if ((this.#state === "write-blocked" || this.#state === "recovering") && this.#state !== this.#persistedState) {
            this.#persist();
        }
    }

    #observeInternal(mode: "refresh" | "open" | "admission" = "refresh"): void {
        let identity: VolumeIdentity | undefined;
        let free: number;
        try {
            identity = this.#probe.identify(this.#volumePath);
            free = this.#probe.freeBytes(this.#volumePath);
        } catch {
            throw new ContractError("StorageUnavailable", "volume observation failed");
        }
        if (!identity || !count(free)) throw new ContractError("StorageUnavailable", "volume observation failed");
        if (this.#volumeIdentity !== "" && identity.volumeIdentity !== this.#volumeIdentity) {
            throw new ContractError("StorageUnavailable", "volume identity changed under the capacity ledger");
        }
        if (mode === "admission" && free === this.#freeBytes) return;
        this.#volumeIdentity = identity.volumeIdentity;
        this.#freeBytes = free;
        this.#observedAt = this.#nowUtc();
        this.#observationToken += 1;
        const previous = this.#state;
        if (free <= this.#policy.writeBlockFloorBytes) {
            this.#state = "write-blocked";
        } else if (previous === "write-blocked" || previous === "recovering") {
            this.#state = "recovering";
        } else if (free <= this.#policy.lowWaterBytes) {
            this.#state = "low";
        } else {
            this.#state = "normal";
        }
    }

    #outstanding(): StorageReservation[] {
        return [...this.#reservations.values()].filter(record => record.state === "reserved" || record.state === "consuming");
    }

    #blockedProducers(): Uuid[] {
        if (this.#state === "normal") return [];
        return this.#outstanding().filter(record => !record.control).map(record => record.id).sort();
    }

    #saveReservation(record: StorageReservation): StorageReservation {
        // 未落盘的结算不得让其他生产者复用仍被占用的额度。
        this.#persist(new Map(this.#reservations).set(record.id, record));
        this.#reservations.set(record.id, record);
        return structuredClone(record);
    }

    #persist(reservations = this.#reservations, state = this.#state): void {
        const payload: PersistedPayload = {
            schemaVersion: 1,
            hostAuthorityId: this.#hostAuthorityId,
            authorityEpoch: this.#authorityEpoch,
            volumeIdentity: this.#volumeIdentity,
            observation: { token: this.#observationToken, freeBytes: this.#freeBytes, observedAt: this.#observedAt },
            state,
            reservations: [...reservations.values()].sort((left, right) => left.id.localeCompare(right.id)),
        };
        const content = canonicalize({ checksum: sha256(canonicalize(payload)), payload });
        const temporary = `${this.#statePath}.tmp-${randomUUID()}`;
        let fd: number | undefined;
        try {
            fd = openSync(temporary, "wx", 0o600);
            const bytes = Buffer.from(content, "utf8");
            let offset = 0;
            while (offset < bytes.length) {
                const written = writeSync(fd, bytes, offset, bytes.length - offset);
                if (written <= 0) throw new Error("short capacity state write");
                offset += written;
            }
            fsyncSync(fd);
            closeSync(fd);
            fd = undefined;
            renameSync(temporary, this.#statePath);
        } catch {
            if (fd !== undefined) {
                try { closeSync(fd); } catch { /* the temporary file is discarded below */ }
            }
            try { unlinkSync(temporary); } catch { /* no partial state may mask the original failure */ }
            throw new ContractError("StorageWriteFailed");
        }
        this.#persistedState = state;
    }

    #load(): void {
        let text: string;
        try {
            text = readFileSync(this.#statePath, "utf8");
        } catch (error) {
            if (isErrno(error, "ENOENT")) return;
            throw new ContractError("StorageUnavailable");
        }
        let parsed: Record<string, unknown>;
        try {
            parsed = JSON.parse(text) as Record<string, unknown>;
        } catch {
            corrupt();
        }
        if (!isObject(parsed) || typeof parsed.checksum !== "string" || !isObject(parsed.payload) ||
            sha256(canonicalize(parsed.payload)) !== parsed.checksum) {
            corrupt();
        }
        const payload = parsed.payload;
        if (payload.schemaVersion !== schemaVersion || !identifier(payload.hostAuthorityId) ||
            !identifier(payload.authorityEpoch) || typeof payload.volumeIdentity !== "string" ||
            !isObject(payload.observation) || !count(payload.observation.token) ||
            !count(payload.observation.freeBytes) || !Array.isArray(payload.reservations)) {
            corrupt();
        }
        if (payload.hostAuthorityId !== this.#hostAuthorityId || payload.authorityEpoch !== this.#authorityEpoch) {
            throw new ContractError("HostAuthorityConflict", "capacity ledger belongs to another authority epoch");
        }
        this.#volumeIdentity = payload.volumeIdentity;
        this.#observationToken = payload.observation.token;
        this.#freeBytes = payload.observation.freeBytes;
        this.#observedAt = requireUtc(payload.observation.observedAt);
        if (payload.state !== "normal" && payload.state !== "low" && payload.state !== "write-blocked" &&
            payload.state !== "recovering") {
            corrupt();
        }
        this.#state = payload.state;
        this.#persistedState = payload.state;
        for (const value of payload.reservations) {
            const record = this.#requireReservation(value);
            if (this.#reservations.has(record.id)) corrupt();
            this.#reservations.set(record.id, record);
        }
    }

    #requireReservation(value: unknown): StorageReservation {
        if (!isObject(value) || !identifier(value.id) || !identifier(value.rootId) ||
            (value.restoreGeneration !== undefined && !identifier(value.restoreGeneration)) ||
            !identifier(value.operationId) || !identifier(value.hostAuthorityId) || !identifier(value.authorityEpoch) ||
            typeof value.volumeIdentity !== "string" || !identifier(value.purpose) ||
            !count(value.estimatedBytes) || !count(value.maxBytes) || !count(value.consumedBytes) ||
            value.maxBytes < value.estimatedBytes || value.consumedBytes > value.maxBytes ||
            typeof value.control !== "boolean" || (value.state !== "reserved" && value.state !== "consuming" &&
                value.state !== "committed" && value.state !== "released")) {
            corrupt();
        }
        return {
            id: value.id,
            rootId: value.rootId,
            ...(value.restoreGeneration === undefined ? {} : { restoreGeneration: value.restoreGeneration }),
            operationId: value.operationId,
            hostAuthorityId: value.hostAuthorityId,
            authorityEpoch: value.authorityEpoch,
            volumeIdentity: value.volumeIdentity,
            purpose: value.purpose,
            estimatedBytes: value.estimatedBytes,
            maxBytes: value.maxBytes,
            consumedBytes: value.consumedBytes,
            expiresAt: requireUtc(value.expiresAt),
            state: value.state,
            control: value.control,
        };
    }

    #acquireLease(): void {
        try {
            const fd = openSync(this.#leasePath, "wx", 0o600);
            try {
                writeSync(fd, canonicalize({ pid: process.pid, at: this.#nowUtc() }));
                fsyncSync(fd);
            } finally {
                closeSync(fd);
            }
            this.#leaseHeld = true;
        } catch (error) {
            if (isErrno(error, "EEXIST")) {
                // 崩溃遗留的租约按未知占用保留，必须由运维显式核对后移除，不静默接管。
                throw new ContractError("WriterLeaseStale", "capacity lease exists; confirm no writer is alive before removal");
            }
            throw new ContractError("StorageUnavailable");
        }
    }

    #releaseLease(): void {
        if (!this.#leaseHeld) return;
        this.#leaseHeld = false;
        try { unlinkSync(this.#leasePath); } catch { /* the lease file may already be gone */ }
    }
}

/** 账本目录内容清单，用于诊断/测试确认没有旁路状态文件。 */
export function capacityLedgerFiles(directory: string): string[] {
    return readdirSync(directory).sort();
}
