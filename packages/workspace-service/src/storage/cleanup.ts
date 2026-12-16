// F10 清理计划：只删除经证明可变现再生的缓存/派生内容，用户原文与活动引用一律拒绝。
// 删除前重核保留钉生成代、路径物理身份与文件摘要；不稳定即保留该项而不是继续删。

import { createHash, randomUUID } from "node:crypto";
import { lstatSync, mkdirSync, readFileSync, realpathSync, renameSync, unlinkSync } from "node:fs";
import type { BigIntStats } from "node:fs";
import { join, resolve, sep } from "node:path";
import { canonicalize, ContractError } from "../../../contracts/src/index.ts";
import type { DataRootIdentity, Sha256, UtcTimestamp, Uuid } from "../../../contracts/src/index.ts";
import type { RetentionPinRegistry } from "./pins.ts";

export type CleanupCandidateKind = "content-cache" | "derived-index" | "staging-temporary";

const regenerableKinds: readonly CleanupCandidateKind[] = ["content-cache", "derived-index", "staging-temporary"];

export interface CleanupCandidateInput {
    /** 稳定引用：内容摘要/索引代 id，不是路径。 */
    ref: string;
    /** 根内相对/绝对文件路径；只允许删除根内普通文件。 */
    path: string;
    kind: CleanupCandidateKind;
    hash: Sha256;
    bytes: number;
    /** 声明该候选包含用户原文时必须为 true；清理会立即拒绝。 */
    containsUserContent: boolean;
}

export interface CleanupPreviewInput {
    rootIdentity: DataRootIdentity;
    candidates: CleanupCandidateInput[];
    activeReaderRevision: number;
    permissionEpoch: number;
}

export interface CleanupPlanCandidate {
    ref: string;
    path: string;
    kind: CleanupCandidateKind;
    hash: Sha256;
    bytes: number;
    /** 预览时冻结的物理身份；删除前不一致即保留。 */
    device: string;
    fileId: string;
}

export interface CleanupPlan {
    id: Uuid;
    rootIdentity: DataRootIdentity;
    candidateRefs: string[];
    hashes: Sha256[];
    bytes: number;
    pinSnapshotRevision: number;
    activeReaderRevision: number;
    excludedRefs: Array<{ ref: string; reason: string }>;
    permissionEpoch: number;
    candidates: CleanupPlanCandidate[];
    createdAt: UtcTimestamp;
    planHash: Sha256;
}

export interface CleanupReceipt {
    operationId: Uuid;
    planHash: Sha256;
    removedRefs: string[];
    retainedRefs: Array<{ ref: string; reason: string }>;
    reclaimedBytes: number;
    interruptedRefs: Uuid[];
}

export interface CleanupServiceOptions {
    quarantineDirectory: string;
    now?: () => UtcTimestamp;
}

function sha256(bytes: Uint8Array | string): Sha256 {
    return createHash("sha256").update(bytes).digest("hex");
}

function planHash(plan: Omit<CleanupPlan, "planHash">): Sha256 {
    return sha256(canonicalize(plan));
}

function withinRoot(root: string, path: string): boolean {
    const prefix = root.endsWith(sep) ? root : root + sep;
    return path === root || path.startsWith(prefix) || path.startsWith(root + "/");
}

/** 单进程清理服务：预览冻结候选身份/摘要，执行时逐项复核后移入同卷隔离区再删除。 */
export class CleanupService {
    readonly #pins: RetentionPinRegistry;
    readonly #quarantine: string;
    readonly #now: () => UtcTimestamp;

    constructor(pins: RetentionPinRegistry, options: CleanupServiceOptions) {
        if (typeof options.quarantineDirectory !== "string" || options.quarantineDirectory.length === 0) {
            throw new ContractError("InvalidContract");
        }
        this.#pins = pins;
        this.#quarantine = resolve(options.quarantineDirectory);
        this.#now = options.now ?? (() => new Date().toISOString());
        try {
            mkdirSync(this.#quarantine, { recursive: true });
        } catch {
            throw new ContractError("StorageUnavailable");
        }
    }

    /**
     * 预览只读：拒绝用户原文/非可再生候选与根外路径；被钉候选进入 excludedRefs。
     * 预览不删除任何字节。
     */
    preview(input: CleanupPreviewInput): CleanupPlan {
        if (!input || typeof input !== "object" || !Array.isArray(input.candidates) ||
            !Number.isSafeInteger(input.activeReaderRevision) || input.activeReaderRevision < 0 ||
            !Number.isSafeInteger(input.permissionEpoch) || input.permissionEpoch < 0) {
            throw new ContractError("InvalidContract");
        }
        const root = this.#rootPath(input.rootIdentity);
        const excludedRefs: Array<{ ref: string; reason: string }> = [];
        const inspected: CleanupPlanCandidate[] = [];
        const pinnedFiles = new Set<string>();
        const unmapped = this.#protectedRefs();
        const seen = new Set<string>();
        for (const candidate of input.candidates) {
            if (!candidate || typeof candidate !== "object" || typeof candidate.ref !== "string" ||
                candidate.ref.length === 0 || candidate.ref.length > 4096 || typeof candidate.path !== "string" ||
                typeof candidate.hash !== "string" || !/^[a-f0-9]{64}$/u.test(candidate.hash) ||
                !Number.isSafeInteger(candidate.bytes) || candidate.bytes < 0 || seen.has(candidate.ref)) {
                throw new ContractError("InvalidContract");
            }
            seen.add(candidate.ref);
            if (candidate.containsUserContent) {
                throw new ContractError("PermissionDenied", "cleanup refuses content that contains user originals");
            }
            if (!regenerableKinds.includes(candidate.kind)) {
                throw new ContractError("PermissionDenied", "only provably regenerable cache content may be cleaned");
            }
            const pinned = unmapped.has(candidate.ref);
            const path = resolve(candidate.path);
            let real: string;
            let stat: BigIntStats;
            try {
                real = realpathSync.native(path);
                stat = lstatSync(real, { bigint: true });
            } catch {
                excludedRefs.push({ ref: candidate.ref, reason: pinned ? "pinned" : "missing" });
                continue;
            }
            // 联接点/符号链接解析后越界，或目录/链接本身不是普通文件，都拒绝清理。
            if (!withinRoot(root, resolve(real)) || !stat.isFile() || lstatSync(path).isSymbolicLink()) {
                throw new ContractError("PermissionDenied", "cleanup candidate escapes the data root");
            }
            if (pinned) {
                pinnedFiles.add(`${stat.dev}:${stat.ino}`);
                unmapped.delete(candidate.ref);
                excludedRefs.push({ ref: candidate.ref, reason: "pinned" });
                continue;
            }
            const bytes = readFileSync(real);
            if (bytes.byteLength !== candidate.bytes || sha256(bytes) !== candidate.hash) {
                throw new ContractError("InvalidInput", "cleanup candidate changed after the caller computed its digest");
            }
            inspected.push({
                ref: candidate.ref, path: real, kind: candidate.kind, hash: candidate.hash, bytes: candidate.bytes,
                device: String(stat.dev), fileId: String(stat.ino),
            });
        }
        // 只有本次预览定位了所有受保护文件，才能排除其它引用指向同一文件的可能。
        const candidates = inspected.filter(candidate => {
            const pinned = pinnedFiles.has(`${candidate.device}:${candidate.fileId}`);
            if (!pinned && unmapped.size === 0) return true;
            excludedRefs.push({ ref: candidate.ref, reason: pinned ? "pinned" : "pin-mapping-incomplete" });
            return false;
        });
        const createdAt = this.#nowUtc();
        const body: Omit<CleanupPlan, "planHash"> = {
            id: randomUUID(),
            rootIdentity: structuredClone(input.rootIdentity),
            candidateRefs: candidates.map(candidate => candidate.ref),
            hashes: candidates.map(candidate => candidate.hash),
            bytes: candidates.reduce((total, candidate) => total + candidate.bytes, 0),
            pinSnapshotRevision: this.#pins.revision(),
            activeReaderRevision: input.activeReaderRevision,
            excludedRefs,
            permissionEpoch: input.permissionEpoch,
            candidates,
            createdAt,
        };
        return { ...body, planHash: planHash(body) };
    }

    /** 执行：生成代/身份/摘要任一变化即停止该项；被钉候选保留并记录原因。 */
    apply(plan: CleanupPlan, command: { operationId: Uuid; planHash: Sha256 }): CleanupReceipt {
        if (!plan || typeof plan !== "object" || !command || typeof command !== "object" ||
            typeof command.operationId !== "string" || typeof command.planHash !== "string") {
            throw new ContractError("InvalidContract");
        }
        const { planHash: expected, ...body } = plan;
        if (planHash(body) !== expected || command.planHash !== expected) throw new ContractError("PreviewStale");
        if (Date.parse(plan.createdAt) > Date.parse(this.#nowUtc())) throw new ContractError("PreviewStale");
        if (plan.candidates.length > 0) {
            const unmapped = this.#protectedRefs();
            for (const entry of plan.excludedRefs) {
                if (entry.reason === "pinned") unmapped.delete(entry.ref);
            }
            if (unmapped.size > 0) throw new ContractError("CleanupPlanStale", "cleanup plan lacks protected references");
        }
        const removedRefs: string[] = [];
        const retainedRefs: Array<{ ref: string; reason: string }> = plan.excludedRefs.map(entry => ({ ...entry }));
        const interruptedRefs: Uuid[] = [];
        let reclaimed = 0;
        for (const candidate of plan.candidates) {
            if (this.#pins.revision() !== plan.pinSnapshotRevision) {
                throw new ContractError("CleanupPlanStale", "retention pin generation advanced after preview");
            }
            if (this.#pins.isPinned(candidate.ref)) {
                retainedRefs.push({ ref: candidate.ref, reason: "pinned" });
                continue;
            }
            let stat: BigIntStats;
            try {
                stat = lstatSync(candidate.path, { bigint: true });
            } catch {
                retainedRefs.push({ ref: candidate.ref, reason: "missing" });
                continue;
            }
            if (!stat.isFile() || String(stat.dev) !== candidate.device || String(stat.ino) !== candidate.fileId) {
                retainedRefs.push({ ref: candidate.ref, reason: "identity-changed" });
                continue;
            }
            const bytes = readFileSync(candidate.path);
            if (bytes.byteLength !== candidate.bytes || sha256(bytes) !== candidate.hash) {
                retainedRefs.push({ ref: candidate.ref, reason: "content-changed" });
                continue;
            }
            // ref 常含 ':' 等跨平台非法文件名字符；隔离名只用于取证定位，不是引用本身。
            const quarantineName = `${candidate.ref.replace(/[^A-Za-z0-9._-]+/gu, "_")}-${randomUUID()}`;
            const quarantined = join(this.#quarantine, quarantineName);
            try {
                // 先移入同卷受控隔离区，再删除；中断时隔离区文件可重查，不会递归删未验证路径。
                renameSync(candidate.path, quarantined);
                unlinkSync(quarantined);
            } catch {
                interruptedRefs.push(plan.id);
                throw new ContractError("StorageWriteFailed", "cleanup interrupted after quarantine; re-run the original operation");
            }
            removedRefs.push(candidate.ref);
            reclaimed += candidate.bytes;
        }
        return {
            operationId: command.operationId,
            planHash: expected,
            removedRefs,
            retainedRefs,
            reclaimedBytes: reclaimed,
            interruptedRefs,
        };
    }

    #protectedRefs(): Set<string> {
        return new Set(this.#pins.pins().flatMap(pin => [pin.artifactOrGenerationId, ...pin.dependencyRefs]));
    }

    #rootPath(identity: DataRootIdentity): string {
        if (!identity || typeof identity.canonicalPath !== "string" || identity.canonicalPath.length === 0) {
            throw new ContractError("InvalidContract");
        }
        try {
            const real = realpathSync.native(identity.canonicalPath);
            const stat = lstatSync(real);
            if (!stat.isDirectory() || real !== identity.canonicalPath) {
                throw new ContractError("DataRootUnavailable", "cleanup root identity does not match its canonical path");
            }
            return real;
        } catch (error) {
            if (error instanceof ContractError) throw error;
            throw new ContractError("DataRootUnavailable");
        }
    }

    #nowUtc(): UtcTimestamp {
        const value = this.#now();
        if (typeof value !== "string" || Number.isNaN(Date.parse(value))) throw new ContractError("InvalidContract");
        return new Date(value).toISOString();
    }
}
