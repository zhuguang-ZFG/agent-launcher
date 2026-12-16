// F10 保留钉：活动/未知操作、会话、备份、恢复检查点与验收引用构成根集合。
// 每次 pin/release 推进全局生成代；清理在删除每一项前必须重核该代与逐项钉。

import { createHash, randomUUID } from "node:crypto";
import { closeSync, fsyncSync, mkdirSync, openSync, readFileSync, realpathSync, renameSync, unlinkSync, writeSync } from "node:fs";
import { join, resolve } from "node:path";
import { canonicalize, ContractError } from "../../../contracts/src/index.ts";
import type { Sha256, UtcTimestamp, Uuid } from "../../../contracts/src/index.ts";

const schemaVersion = 1;
const stateFile = "retention-pins.json";

export type PinReason = "active-operation" | "effect-unknown" | "session" | "backup" | "restore-checkpoint" | "acceptance";

const reasons: readonly PinReason[] = ["active-operation", "effect-unknown", "session", "backup", "restore-checkpoint", "acceptance"];

export interface RetentionPin {
    id: Uuid;
    /** 受保护的 artifact/generation/operation/session 标识。 */
    artifactOrGenerationId: string;
    reason: PinReason;
    /** 拥有该保留要求服务/操作（不用于授权，只用于释放定位）。 */
    ownerRef: string;
    dependencyRefs: string[];
    createdAt: UtcTimestamp;
    releaseCondition: string;
}

export interface RetentionPinOptions {
    directory: string;
    now?: () => UtcTimestamp;
}

interface PinsPayload {
    schemaVersion: 1;
    /** 单调生成代：任何 pin/release 都推进，清理计划持有旧代即 stale。 */
    revision: number;
    pins: RetentionPin[];
}

export interface PinInput {
    artifactOrGenerationId: string;
    reason: PinReason;
    ownerRef: string;
    dependencyRefs?: string[];
    releaseCondition: string;
}

function isObject(value: unknown): value is Record<string, unknown> {
    return value !== null && typeof value === "object" && !Array.isArray(value);
}

function count(value: unknown): value is number {
    return typeof value === "number" && Number.isSafeInteger(value) && value >= 0;
}

function label(value: unknown): value is string {
    return typeof value === "string" && value.length > 0 && value.length <= 4096 && value.trim() === value;
}

function sha256(text: string): Sha256 {
    return createHash("sha256").update(text, "utf8").digest("hex");
}

function corrupt(): never {
    throw new ContractError("StateCorrupt");
}

function requireUtc(value: unknown): UtcTimestamp {
    if (typeof value !== "string" || Number.isNaN(Date.parse(value)) || new Date(value).toISOString() !== value) corrupt();
    return value;
}

/** 单写者保留钉注册表：原子持久化，重开保持同一生成代。 */
export class RetentionPinRegistry {
    readonly #statePath: string;
    readonly #now: () => UtcTimestamp;
    #pins = new Map<Uuid, RetentionPin>();
    #revision = 0;
    #closed = false;

    constructor(options: RetentionPinOptions) {
        if (!isObject(options) || typeof options.directory !== "string" || options.directory.length === 0) {
            throw new ContractError("InvalidContract");
        }
        const directory = resolve(options.directory);
        try {
            mkdirSync(directory, { recursive: true });
            realpathSync.native(directory);
        } catch {
            throw new ContractError("StorageUnavailable");
        }
        this.#statePath = join(directory, stateFile);
        this.#now = options.now ?? (() => new Date().toISOString());
        this.#load();
    }

    get isClosed(): boolean { return this.#closed; }

    /** 当前生成代；清理计划冻结该值，删除时不一致即 CleanupPlanStale。 */
    revision(): number {
        this.#requireUsable();
        return this.#revision;
    }

    /** 同一物件+原因+owner 的重复登记是幂等的，不推进生成代。 */
    pin(input: PinInput): RetentionPin {
        this.#requireUsable();
        if (!isObject(input) || !label(input.artifactOrGenerationId) || !reasons.includes(input.reason) ||
            !label(input.ownerRef) || typeof input.releaseCondition !== "string" || input.releaseCondition.length > 1024 ||
            (input.dependencyRefs !== undefined && (!Array.isArray(input.dependencyRefs) ||
                !input.dependencyRefs.every(label) || new Set(input.dependencyRefs).size !== input.dependencyRefs.length))) {
            throw new ContractError("InvalidContract");
        }
        for (const pin of this.#pins.values()) {
            if (pin.artifactOrGenerationId === input.artifactOrGenerationId && pin.reason === input.reason &&
                pin.ownerRef === input.ownerRef) {
                return structuredClone(pin);
            }
        }
        const pin: RetentionPin = {
            id: randomUUID(),
            artifactOrGenerationId: input.artifactOrGenerationId,
            reason: input.reason,
            ownerRef: input.ownerRef,
            dependencyRefs: [...(input.dependencyRefs ?? [])],
            createdAt: this.#nowUtc(),
            releaseCondition: input.releaseCondition,
        };
        this.#persist(new Map(this.#pins).set(pin.id, pin));
        return structuredClone(pin);
    }

    /** 显式释放只按 id 移除对应钉；活动/未知操作仍由其他钉保护。 */
    release(pinId: Uuid): RetentionPin {
        this.#requireUsable();
        const pin = this.#pins.get(pinId);
        if (!pin) throw new ContractError("OperationConflict");
        const next = new Map(this.#pins);
        next.delete(pinId);
        this.#persist(next);
        return structuredClone(pin);
    }

    releaseByOwner(ownerRef: string): RetentionPin[] {
        this.#requireUsable();
        const released: RetentionPin[] = [];
        const next = new Map(this.#pins);
        for (const pin of this.#pins.values()) {
            if (pin.ownerRef !== ownerRef) continue;
            next.delete(pin.id);
            released.push(structuredClone(pin));
        }
        if (released.length > 0) {
            this.#persist(next);
        }
        return released;
    }

    isPinned(artifactOrGenerationId: string): boolean {
        this.#requireUsable();
        for (const pin of this.#pins.values()) {
            if (pin.artifactOrGenerationId === artifactOrGenerationId) return true;
            if (pin.dependencyRefs.includes(artifactOrGenerationId)) return true;
        }
        return false;
    }

    pinsFor(artifactOrGenerationId: string): RetentionPin[] {
        this.#requireUsable();
        return [...this.#pins.values()]
            .filter(pin => pin.artifactOrGenerationId === artifactOrGenerationId ||
                pin.dependencyRefs.includes(artifactOrGenerationId))
            .map(pin => structuredClone(pin));
    }

    pins(): RetentionPin[] {
        this.#requireUsable();
        return [...this.#pins.values()].map(pin => structuredClone(pin));
    }

    /**
     * 清理删除前复核：生成代变化说明期间出现新引用/释放，按 CleanupPlanStale 拒绝；
     * 物件仍被钉时返回 RetentionPinned。两个检查都必须在实际删除前调用。
     */
    verifyCandidate(artifactOrGenerationId: string, expectedRevision: number): void {
        this.#requireUsable();
        if (expectedRevision !== this.#revision) {
            throw new ContractError("CleanupPlanStale", "retention pin generation advanced after the cleanup plan");
        }
        if (this.isPinned(artifactOrGenerationId)) {
            throw new ContractError("RetentionPinned", "candidate is protected by a retention pin");
        }
    }

    close(): void {
        this.#closed = true;
    }

    #requireUsable(): void {
        if (this.#closed) throw new ContractError("StorageUnavailable");
    }

    #nowUtc(): UtcTimestamp {
        const value = this.#now();
        return requireUtc(value);
    }

    #persist(next: Map<Uuid, RetentionPin>): void {
        const payload: PinsPayload = {
            schemaVersion: 1,
            revision: this.#revision + 1,
            pins: [...next.values()].sort((left, right) => left.id.localeCompare(right.id)),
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
                if (written <= 0) throw new Error("short pin state write");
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
        this.#pins = next;
        this.#revision = payload.revision;
    }

    #load(): void {
        let text: string;
        try {
            text = readFileSync(this.#statePath, "utf8");
        } catch (error) {
            if (isObject(error) && error.code === "ENOENT") return;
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
        if (payload.schemaVersion !== schemaVersion || !count(payload.revision) || !Array.isArray(payload.pins)) corrupt();
        this.#revision = payload.revision;
        for (const value of payload.pins) {
            if (!isObject(value) || !label(value.id) || !label(value.artifactOrGenerationId) ||
                !reasons.includes(value.reason as PinReason) || !label(value.ownerRef) ||
                !Array.isArray(value.dependencyRefs) || !value.dependencyRefs.every(label) ||
                new Set(value.dependencyRefs).size !== value.dependencyRefs.length ||
                typeof value.releaseCondition !== "string") {
                corrupt();
            }
            const pin: RetentionPin = {
                id: value.id,
                artifactOrGenerationId: value.artifactOrGenerationId,
                reason: value.reason as PinReason,
                ownerRef: value.ownerRef,
                dependencyRefs: [...value.dependencyRefs] as string[],
                createdAt: requireUtc(value.createdAt),
                releaseCondition: value.releaseCondition,
            };
            if (this.#pins.has(pin.id)) corrupt();
            this.#pins.set(pin.id, pin);
        }
    }
}
