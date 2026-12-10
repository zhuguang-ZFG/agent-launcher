// F10 恢复：只恢复到新根。先校验 committed manifest、schema、引用与当前 Host 事实，
// 再在目标内以原操作归属的 staging 标记重建工作区存储/内容库/会话事件，最后登记新根。
// 任何写入都可在原 operationId 上继续；旧审批、旧占用与旧凭据不会带出新 egress。

import { randomUUID } from "node:crypto";
import {
    closeSync, fsyncSync, lstatSync, mkdirSync, openSync, readFileSync, realpathSync, renameSync, unlinkSync, writeSync,
} from "node:fs";
import { dirname, join, resolve } from "node:path";
import { canonicalize, ContractError } from "../../../contracts/src/index.ts";
import type {
    BackupSourceLocator, DataRootIdentity, DataTargetIdentity, ImmutableReference, RestorePreviewRequest,
    RestoreSourceSnapshot, Sha256, UtcTimestamp, Uuid,
} from "../../../contracts/src/index.ts";
import type { SessionEvent } from "../../../contracts/src/index.ts";
import { SessionEventStore } from "../events.ts";
import { ContentStore } from "../content/store.ts";
import type { ContentRecord } from "../content/store.ts";
import { OperationJournal } from "../operations/journal.ts";
import type { OperationRecord, StoreState } from "../operations/types.ts";
import { WorkspaceStore } from "../store.ts";
import type { VolumeProbe } from "../storage/capacity.ts";
import { FsVolumeProbe } from "../storage/capacity.ts";
import {
    capturePathIdentity, describeDataTarget, externalReferenceDigest, pathExists, readCommittedManifest, sameDataTarget,
    sha256, verifyManifestFiles,
} from "./manifest.ts";
import type { BackupCatalog, BackupManifest, ManifestFileEntry, PathIdentity } from "./manifest.ts";

const defaultProbe = new FsVolumeProbe();
const planExpiryMs = 30 * 60_000;
/**
 * A manifest may contain writers this Host cannot materialize (for example a newer knowledge
 * writer). Activating the rest would silently drop that data, so restore refuses the whole
 * backup instead of publishing an incomplete root.
 */
const restorableWriters = new Set(["workspace-store", "operation-journal", "content", "session-events", "pi-session"]);
/**
 * Every restorable writer has a closed payload namespace at schema 1. A path outside it is
 * data this materializer would drop, so the manifest is rejected during preview rather than
 * activated with a silently narrowed root.
 */
function checkpointRefAllowed(writerId: string, relativePath: string): boolean {
    switch (writerId) {
        case "workspace-store": return relativePath === "state.json";
        case "operation-journal": return relativePath === "journal.json";
        case "content": return relativePath === "references.json" || /^blobs\/[a-f0-9]{64}$/u.test(relativePath);
        case "session-events": return /^sessions\/[^/]+\.json$/u.test(relativePath);
        case "pi-session":
            return relativePath.startsWith("pi/") && safeRelativePath(relativePath.slice("pi/".length));
        default: return false;
    }
}

const requiredCheckpointRefs: Record<string, readonly string[]> = {
    "workspace-store": ["state.json"],
    "operation-journal": ["journal.json"],
    content: ["references.json"],
};

/** 恢复只看当前 Host 事实：新根、代、流 epoch 由 Host 分配，绝不沿用备份来源的。 */
export interface RestoreHostFacts {
    authorityId: Uuid;
    authorityEpoch: Uuid;
    machineIdentity: string;
    accounts: Array<{ credentialRefId: Uuid; provider: string; principalIdentity: string }>;
    revokedSources: string[];
}

export interface CredentialRebind {
    credentialRefId: Uuid;
    provider: string;
    principalIdentity: string;
    requirement: "rebind";
    originalReference: string;
}

export interface ExternalReferenceResolution {
    externalRefId: Uuid;
    state: "relocated" | "unresolved" | "missing" | "content-changed";
    targetPath?: string;
    targetIdentity?: PathIdentity;
}

export interface RestorePlan {
    id: Uuid;
    operationId: Uuid;
    source: BackupSourceLocator;
    sourceSnapshot: RestoreSourceSnapshot;
    targetIdentity: DataTargetIdentity;
    hostAuthorityId: Uuid;
    hostAuthorityEpoch: Uuid;
    newRootId: Uuid;
    restoreGeneration: Uuid;
    newStreamEpoch: Uuid;
    externalRefMapping: RestorePreviewRequest["externalRefMapping"];
    credentialRebinds: CredentialRebind[];
    warnings: string[];
    createdAt: UtcTimestamp;
    expiresAt: UtcTimestamp;
    planHash: Sha256;
}

export type RestorePhase = "preflight" | "staging" | "verify" | "reconcile" | "ready-for-activation" | "activated";

export interface RestoreReceipt {
    operationId: Uuid;
    backupId: Uuid;
    state: "activated";
    newRootIdentity: DataRootIdentity;
    restoreGeneration: Uuid;
    streamEpoch: Uuid;
    revokedSources: string[];
    quarantined: { approvals: number; holds: number };
    externalRefs: ExternalReferenceResolution[];
    credentialRebinds: CredentialRebind[];
    importedOperations: number;
    replayedSessions: number;
    warnings: string[];
    diagnosticId: Uuid;
}

export type RestoreFaultPoint =
    "after-target-create" | "after-store-write" | "after-event-replay" | "after-mapping" | "before-root-registration";

export interface RootRegistry {
    register(identity: DataRootIdentity): void;
    find(rootId: Uuid): DataRootIdentity | undefined;
}

const rootsFile = "roots.json";

/** Host 侧根登记；同 rootId 只接受同一物理身份。 */
export class FileRootRegistry implements RootRegistry {
    readonly #path: string;
    readonly #directory: string;
    readonly #roots = new Map<Uuid, DataRootIdentity>();
    #loaded = false;

    constructor(directory: string) {
        this.#directory = resolve(directory);
        this.#path = join(this.#directory, rootsFile);
    }

    register(identity: DataRootIdentity): void {
        this.#load();
        const existing = this.#roots.get(identity.rootId);
        if (existing) {
            if (canonicalize(existing) !== canonicalize(identity)) {
                throw new ContractError("HostAuthorityConflict", "root id is already registered with another identity");
            }
            return;
        }
        this.#roots.set(identity.rootId, structuredClone(identity));
        this.#persist();
    }

    find(rootId: Uuid): DataRootIdentity | undefined {
        this.#load();
        const identity = this.#roots.get(rootId);
        return identity === undefined ? undefined : structuredClone(identity);
    }

    #load(): void {
        if (this.#loaded) return;
        this.#loaded = true;
        let text: string;
        try {
            text = readFileSync(this.#path, "utf8");
        } catch (error) {
            if ((error as NodeJS.ErrnoException).code === "ENOENT") return;
            throw new ContractError("StorageUnavailable");
        }
        let parsed: Record<string, unknown>;
        try {
            parsed = JSON.parse(text) as Record<string, unknown>;
        } catch {
            throw new ContractError("StateCorrupt");
        }
        if (typeof parsed !== "object" || parsed === null || typeof parsed.checksum !== "string" ||
            typeof parsed.payload !== "object" || parsed.payload === null ||
            sha256(canonicalize(parsed.payload)) !== parsed.checksum) {
            throw new ContractError("StateCorrupt");
        }
        const roots = (parsed.payload as Record<string, unknown>).roots;
        if (!Array.isArray(roots)) throw new ContractError("StateCorrupt");
        for (const value of roots) {
            if (typeof value !== "object" || value === null) throw new ContractError("StateCorrupt");
            const identity = value as unknown as DataRootIdentity;
            if (typeof identity.rootId !== "string" || typeof identity.canonicalPath !== "string" ||
                typeof identity.volumeIdentity !== "string" || typeof identity.realPathIdentity !== "string" ||
                this.#roots.has(identity.rootId)) {
                throw new ContractError("StateCorrupt");
            }
            this.#roots.set(identity.rootId, identity);
        }
    }

    #persist(): void {
        mkdirSync(this.#directory, { recursive: true });
        const payload = { schemaVersion: 1, roots: [...this.#roots.values()].sort((left, right) => left.rootId.localeCompare(right.rootId)) };
        writeAtomic(this.#path, Buffer.from(canonicalize({ checksum: sha256(canonicalize(payload)), payload }), "utf8"));
    }
}

function writeAtomic(path: string, bytes: Uint8Array): void {
    const temporary = `${path}.tmp-${randomUUID()}`;
    let fd: number | undefined;
    try {
        fd = openSync(temporary, "wx", 0o600);
        const buffer = Buffer.from(bytes);
        let offset = 0;
        while (offset < buffer.length) {
            const written = writeSync(fd, buffer, offset, buffer.length - offset);
            if (written <= 0) throw new Error("short write");
            offset += written;
        }
        fsyncSync(fd);
    } finally {
        if (fd !== undefined) closeSync(fd);
    }
    renameSync(temporary, path);
}

function hashFile(path: string): { hash: Sha256; size: number } {
    const bytes = readFileSync(path);
    return { hash: sha256(bytes), size: bytes.byteLength };
}

interface ArtifactRecord {
    hash: Sha256;
    size: number;
}

interface RestoreOperationRecord {
    operationId: Uuid;
    planId: Uuid;
    planHash: Sha256;
    hostAuthorityId: Uuid;
    phase: RestorePhase;
    artifacts: Record<string, ArtifactRecord>;
    quarantinedApprovals: number;
    replayedSessions: number;
    receipt?: RestoreReceipt;
    updatedAt: UtcTimestamp;
}

function persisted(value: unknown): string {
    return canonicalize({ checksum: sha256(canonicalize(value)), payload: value });
}

function safeRelativePath(path: string): boolean {
    if (path.length === 0 || path.includes("\\") || path.startsWith("/")) return false;
    return path.split("/").every(segment => segment !== "" && segment !== "." && segment !== "..");
}

function manifestBytes(manifestPath: string, relativePath: string): Uint8Array {
    if (!safeRelativePath(relativePath)) throw new ContractError("StateCorrupt", "manifest file path is unsafe");
    return readFileSync(join(dirname(manifestPath), ...relativePath.split("/")));
}

function sourceFiles(manifest: BackupManifest): ManifestFileEntry[] {
    return [...manifest.files].sort((left, right) => left.relativePath.localeCompare(right.relativePath));
}

function snapshotDigest(files: Array<{ relativePath: string; realPathIdentity: string; hash: Sha256; size: number }>): Sha256 {
    return sha256(canonicalize(files));
}

function normalizePath(path: string): string {
    return resolve(path).toLowerCase().replace(/\\/gu, "/");
}

export interface RestoreServiceOptions {
    stateDirectory: string;
    hostAuthority: RestoreHostFacts;
    catalog?: BackupCatalog;
    rootRegistry?: RootRegistry;
    probe?: VolumeProbe;
    now?: () => UtcTimestamp;
    fault?: (point: RestoreFaultPoint) => void;
}

interface PersistedRestorePlan {
    checksum: Sha256;
    payload: RestorePlan;
}

/**
 * 恢复服务：preview 冻结来源快照、目标物理身份与新代/流 epoch；execute 在目标目录内
 * 以本操作归属重建数据，任何一步中断都可按同一 plan/operationId 继续，绝不接管旧根。
 */
export class RestoreService {
    readonly #options: RestoreServiceOptions;
    readonly #registry: RootRegistry;
    readonly #now: () => UtcTimestamp;
    readonly #plans = new Map<Uuid, RestorePlan>();

    constructor(options: RestoreServiceOptions) {
        this.#options = options;
        this.#registry = options.rootRegistry ?? new FileRootRegistry(options.stateDirectory);
        this.#now = options.now ?? (() => new Date().toISOString());
    }

    preview(request: RestorePreviewRequest): RestorePlan {
        this.#validateRequest(request);
        const manifestPath = this.#locateManifest(request.source);
        const result = readCommittedManifest(manifestPath, this.#probe());
        const manifest = result.manifest;
        this.#validateManifestSupport(manifest);
        verifyManifestFiles(manifest, result.manifestPath);
        // 目标路径先与来源根比较，避免“原根非空目录”先被目标校验拒绝而掩盖接管企图。
        this.#refuseSourceRootPath(request.target.path, manifest);
        const targetIdentity = describeDataTarget(request.target.path, this.#probe());
        this.#refuseSourceRootOverlap(targetIdentity, manifest);
        const credentialRebinds = this.#credentialRebinds(manifest);
        if (manifest.scope.selectedDomains.includes("credentials") && credentialRebinds.length > 0) {
            throw new ContractError("CredentialRebindRequired",
                "restored credentials belong to another account; rebind them before this restore can proceed");
        }
        this.#validateMapping(request.externalRefMapping, manifest);
        const files = this.#captureSourceFiles(manifest, result.manifestPath);
        const snapshotFiles = files.map(file => {
            const identity = capturePathIdentity(join(dirname(result.manifestPath), ...file.relativePath.split("/")), this.#probe());
            if (!identity) throw new ContractError("SourceChanged", `backup file ${file.relativePath} moved during preview`);
            return { relativePath: file.relativePath, realPathIdentity: identity.realPathIdentity, hash: file.hash, size: file.size };
        });
        const sourceSnapshot: RestoreSourceSnapshot = {
            locator: structuredClone(request.source),
            manifestPathIdentity: {
                canonicalPath: result.identity.canonicalPath,
                volumeIdentity: result.identity.volumeIdentity,
                realPathIdentity: result.identity.realPathIdentity,
            },
            backupId: manifest.backupId,
            backupManifestHash: result.manifestHash,
            fileManifestDigest: snapshotDigest(snapshotFiles),
            files: snapshotFiles,
            scope: structuredClone(manifest.scope),
            excludedScopes: [...manifest.excludedScopes],
            currentReadAuthorization: this.#authorization(result.manifestHash),
        };
        const createdAt = this.#nowUtc();
        const body = {
            id: randomUUID(),
            operationId: randomUUID(),
            source: structuredClone(request.source),
            sourceSnapshot,
            targetIdentity,
            hostAuthorityId: this.#options.hostAuthority.authorityId,
            hostAuthorityEpoch: this.#options.hostAuthority.authorityEpoch,
            newRootId: randomUUID(),
            restoreGeneration: randomUUID(),
            newStreamEpoch: randomUUID(),
            externalRefMapping: structuredClone(request.externalRefMapping),
            credentialRebinds,
            warnings: manifest.excludedDependencies.map(dependency => `excluded:${dependency.ref}:${dependency.reason}`),
            createdAt,
            expiresAt: new Date(Date.parse(createdAt) + planExpiryMs).toISOString(),
        };
        const plan: RestorePlan = { ...body, planHash: sha256(canonicalize(body)) };
        this.#plans.set(plan.id, plan);
        this.#persistPlan(plan);
        return structuredClone(plan);
    }

    execute(command: { planId: Uuid; planHash: Sha256 }): RestoreReceipt {
        if (!command || typeof command.planId !== "string" || typeof command.planHash !== "string") {
            throw new ContractError("InvalidContract");
        }
        const plan = this.#loadPlan(command.planId);
        if (plan.planHash !== command.planHash) throw new ContractError("PreviewStale", "restore plan hash changed");
        const recordPath = join(this.#options.stateDirectory, "restore-operations", `${plan.operationId}.json`);
        const started = pathExists(recordPath);
        const record = this.#loadRecord(plan);
        if (record.receipt) {
            // 已激活的恢复不再依赖计划时效；若上次在移除归属标记前中断，这里补齐。
            try { this.#removeMarker(plan.targetIdentity.canonicalPath); } catch { /* marker cleanup is best effort */ }
            return structuredClone(record.receipt);
        }
        // 预览时效只约束“尚未开始”的执行；已受理的原操作可以跨越长中断继续。
        if (!started && Date.parse(plan.expiresAt) <= Date.parse(this.#nowUtc())) {
            throw new ContractError("PreviewStale", "restore plan expired");
        }
        const host = this.#options.hostAuthority;
        if (plan.hostAuthorityId !== host.authorityId || plan.hostAuthorityEpoch !== host.authorityEpoch) {
            throw new ContractError("HostAuthorityConflict", "Host authority changed after restore preview");
        }
        const manifest = this.#verifySource(plan);
        const credentialRebinds = this.#credentialRebinds(manifest);
        if (manifest.scope.selectedDomains.includes("credentials") && credentialRebinds.length > 0) {
            throw new ContractError("CredentialRebindRequired",
                "restored credentials belong to another account; rebind them before this restore can continue");
        }
        const target = plan.targetIdentity.canonicalPath;
        this.#verifyTarget(plan, record);
        const at = this.#nowUtc();
        if (record.phase === "preflight") {
            if (plan.targetIdentity.kind === "pending" && !pathExists(target)) mkdirSync(target, { recursive: true });
            if (!pathExists(join(target, ".embit-staging.json"))) {
                writeAtomic(join(target, ".embit-staging.json"),
                    Buffer.from(canonicalize({ ownerOperationId: plan.operationId, revision: 0 }), "utf8"));
            }
            this.#advance(record, "staging");
            this.#options.fault?.("after-target-create");
        }
        if (record.phase === "staging") {
            this.#materializeWorkspace(plan, record, manifest, at);
            this.#options.fault?.("after-store-write");
            this.#materializeContent(plan, record, manifest);
            record.replayedSessions = this.#materializeEvents(plan, record, manifest);
            this.#materializePiSessions(plan, record, manifest);
            this.#advance(record, "verify");
            this.#options.fault?.("after-event-replay");
        }
        if (record.phase === "verify") {
            this.#verifyArtifacts(plan, record);
            this.#materializeMapping(plan, record, manifest);
            this.#options.fault?.("after-mapping");
            this.#advance(record, "reconcile");
        }
        if (record.phase === "reconcile") {
            this.#materializeGeneration(plan, record, manifest, at);
            this.#advance(record, "ready-for-activation");
        }
        if (record.phase === "ready-for-activation") {
            const identity = this.#registerRoot(plan);
            const quarantined = { approvals: record.quarantinedApprovals, holds: 0 };
            const externalRefs = this.#readExternalRefs(plan, record);
            const state = this.#readRestoredState(plan);
            record.receipt = {
                operationId: plan.operationId,
                backupId: manifest.backupId,
                state: "activated",
                newRootIdentity: identity,
                restoreGeneration: plan.restoreGeneration,
                streamEpoch: plan.newStreamEpoch,
                revokedSources: this.#revokedUnion(manifest),
                quarantined,
                externalRefs,
                credentialRebinds,
                importedOperations: state.operations.length,
                replayedSessions: record.replayedSessions,
                warnings: [...plan.warnings],
                diagnosticId: randomUUID(),
            };
            this.#advance(record, "activated");
            this.#removeMarker(target);
        }
        if (!record.receipt) throw new ContractError("RecoveryConflict", "restore finished without an activation receipt");
        return structuredClone(record.receipt);
    }

    #validateRequest(request: RestorePreviewRequest): void {
        if (!request || typeof request !== "object" || !request.source || !request.target ||
            typeof request.target.path !== "string" || request.target.path.length === 0 ||
            !Array.isArray(request.externalRefMapping)) {
            throw new ContractError("InvalidContract");
        }
        if (request.source.kind === "catalog") {
            if (typeof request.source.backupId !== "string" || request.source.backupId.length === 0) {
                throw new ContractError("InvalidContract");
            }
        } else if (request.source.kind === "external") {
            if (typeof request.source.manifestPath !== "string" || request.source.manifestPath.length === 0) {
                throw new ContractError("InvalidContract");
            }
        } else {
            throw new ContractError("InvalidContract");
        }
        const seen = new Set<string>();
        for (const entry of request.externalRefMapping) {
            if (typeof entry !== "object" || entry === null || typeof entry.externalRefId !== "string" ||
                (entry.targetPath !== null && typeof entry.targetPath !== "string") || seen.has(entry.externalRefId)) {
                throw new ContractError("InvalidContract");
            }
            seen.add(entry.externalRefId);
        }
    }

    #locateManifest(source: BackupSourceLocator): string {
        if (source.kind === "catalog") {
            const entry = this.#options.catalog?.locate(source.backupId);
            if (!entry) throw new ContractError("SourceChanged", "catalog has no committed backup for this id");
            return entry.manifestPath;
        }
        return source.manifestPath;
    }

    #validateManifestSupport(manifest: BackupManifest): void {
        if (manifest.formatVersion !== 1) throw new ContractError("RestoreSchemaUnsupported", "manifest format is newer than this Host");
        if (!Array.isArray(manifest.checkpointSet) || manifest.checkpointSet.length === 0) {
            throw new ContractError("BackupCheckpointUnavailable", "manifest has no writer checkpoints");
        }
        const writers = new Set<string>();
        for (const checkpoint of manifest.checkpointSet) {
            if (!Number.isSafeInteger(checkpoint.schemaVersion) || checkpoint.schemaVersion < 1) {
                throw new ContractError("BackupIntegrityFailed", `writer ${checkpoint.writerId} has an invalid schema version`);
            }
            if (checkpoint.schemaVersion > 1) {
                throw new ContractError("RestoreSchemaUnsupported", `writer ${checkpoint.writerId} needs a newer Host`);
            }
            if (writers.has(checkpoint.writerId)) throw new ContractError("BackupIntegrityFailed", "duplicate writer checkpoint");
            if (!restorableWriters.has(checkpoint.writerId)) {
                throw new ContractError("RestoreSchemaUnsupported", `writer ${checkpoint.writerId} cannot be restored by this Host`);
            }
            writers.add(checkpoint.writerId);
            const refPaths = new Set<string>();
            for (const ref of checkpoint.immutableFileRefs) {
                if (!checkpointRefAllowed(checkpoint.writerId, ref.relativePath)) {
                    throw new ContractError("BackupIntegrityFailed", `writer ${checkpoint.writerId} has an unknown file path`);
                }
                if (refPaths.has(ref.relativePath)) {
                    throw new ContractError("BackupIntegrityFailed", `writer ${checkpoint.writerId} repeats a file path`);
                }
                refPaths.add(ref.relativePath);
            }
            for (const required of requiredCheckpointRefs[checkpoint.writerId] ?? []) {
                if (!refPaths.has(required)) {
                    throw new ContractError("BackupDependencyMissing", `writer ${checkpoint.writerId} is missing ${required}`);
                }
            }
        }
        if (!writers.has("workspace-store")) {
            throw new ContractError("BackupDependencyMissing", "manifest has no workspace-store checkpoint");
        }
        const filePaths = new Set(manifest.files.map(file => file.relativePath));
        for (const checkpoint of manifest.checkpointSet) {
            for (const ref of checkpoint.immutableFileRefs) {
                const expected = `writers/${checkpoint.writerId}/${ref.relativePath}`;
                const file = manifest.files.find(candidate => candidate.relativePath === expected);
                if (!file || file.hash !== ref.hash || file.size !== ref.size) {
                    throw new ContractError("BackupIntegrityFailed", `checkpoint ${checkpoint.writerId} references a missing file`);
                }
            }
            for (const file of manifest.files) {
                if (!file.relativePath.startsWith(`writers/${checkpoint.writerId}/`)) continue;
                const relativePath = file.relativePath.slice(`writers/${checkpoint.writerId}/`.length);
                if (!checkpoint.immutableFileRefs.some(ref => ref.relativePath === relativePath)) {
                    throw new ContractError("BackupIntegrityFailed", `writer ${checkpoint.writerId} has an undeclared file`);
                }
            }
        }
        for (const file of manifest.files) {
            if (!filePaths.has(file.relativePath)) throw new ContractError("BackupIntegrityFailed");
        }
    }

    #refuseSourceRootPath(targetPath: string, manifest: BackupManifest): void {
        const sourceRoot = normalizePath(manifest.sourceRootIdentity.canonicalPath);
        const targetBase = normalizePath(targetPath);
        if (targetBase === sourceRoot || targetBase.startsWith(sourceRoot + "/")) {
            throw new ContractError("HostAuthorityConflict", "restore target would seize the original root; choose a new root");
        }
    }

    #refuseSourceRootOverlap(target: DataTargetIdentity, manifest: BackupManifest): void {
        const sourceRoot = normalizePath(manifest.sourceRootIdentity.canonicalPath);
        const targetBase = normalizePath(target.canonicalPath);
        if (targetBase === sourceRoot || targetBase.startsWith(sourceRoot + "/")) {
            throw new ContractError("HostAuthorityConflict", "restore target would seize the original root; choose a new root");
        }
    }

    #credentialRebinds(manifest: BackupManifest): CredentialRebind[] {
        const host = this.#options.hostAuthority;
        const rebinds: CredentialRebind[] = [];
        for (const reference of manifest.credentialRefs) {
            const matched = host.accounts.some(account => account.credentialRefId === reference.credentialRefId &&
                account.provider === reference.provider && account.principalIdentity === reference.principalIdentity);
            if (!matched) {
                rebinds.push({
                    credentialRefId: reference.credentialRefId, provider: reference.provider,
                    principalIdentity: reference.principalIdentity, requirement: "rebind",
                    originalReference: `${reference.credentialRefId}@${reference.provider}`,
                });
            }
        }
        return rebinds;
    }

    #validateMapping(mapping: RestorePreviewRequest["externalRefMapping"], manifest: BackupManifest): void {
        const known = new Set(manifest.externalRefs.map(reference => reference.externalRefId));
        for (const entry of mapping) {
            if (!known.has(entry.externalRefId)) {
                throw new ContractError("InvalidInput", "external reference mapping names an unknown reference");
            }
        }
    }

    #captureSourceFiles(manifest: BackupManifest, manifestPath: string): ManifestFileEntry[] {
        const files = sourceFiles(manifest);
        for (const file of files) {
            const path = join(dirname(manifestPath), ...file.relativePath.split("/"));
            const stat = lstatSync(path, { throwIfNoEntry: false });
            if (!stat || !stat.isFile() || stat.size !== file.size) {
                throw new ContractError("SourceChanged", `backup file ${file.relativePath} is missing`);
            }
            if (sha256(readFileSync(path)) !== file.hash) {
                throw new ContractError("SourceChanged", `backup file ${file.relativePath} changed`);
            }
        }
        return files;
    }

    #authorization(manifestHash: Sha256): ImmutableReference {
        const host = this.#options.hostAuthority;
        return {
            id: randomUUID(),
            version: `${host.authorityEpoch}`,
            digest: sha256(canonicalize({ manifestHash, authorityId: host.authorityId, authorityEpoch: host.authorityEpoch })),
        };
    }

    #verifySource(plan: RestorePlan): BackupManifest {
        const result = readCommittedManifest(plan.sourceSnapshot.manifestPathIdentity.canonicalPath, this.#probe());
        if (result.manifestHash !== plan.sourceSnapshot.backupManifestHash ||
            result.identity.realPathIdentity !== plan.sourceSnapshot.manifestPathIdentity.realPathIdentity ||
            result.identity.canonicalPath !== plan.sourceSnapshot.manifestPathIdentity.canonicalPath ||
            result.identity.volumeIdentity !== plan.sourceSnapshot.manifestPathIdentity.volumeIdentity) {
            throw new ContractError("SourceChanged", "backup manifest was replaced after restore preview");
        }
        verifyManifestFiles(result.manifest, result.manifestPath);
        const current = sourceFiles(result.manifest);
        if (snapshotDigest(current.map(file => ({
            relativePath: file.relativePath, realPathIdentity: plan.sourceSnapshot.files.find(entry => entry.relativePath === file.relativePath)?.realPathIdentity ?? "",
            hash: file.hash, size: file.size,
        }))) !== plan.sourceSnapshot.fileManifestDigest) {
            throw new ContractError("SourceChanged", "backup file list changed after restore preview");
        }
        for (const file of plan.sourceSnapshot.files) {
            const path = join(dirname(result.manifestPath), ...file.relativePath.split("/"));
            const identity = capturePathIdentity(path, this.#probe());
            if (!identity || identity.realPathIdentity !== file.realPathIdentity) {
                throw new ContractError("SourceChanged", `backup file ${file.relativePath} was replaced`);
            }
            if (hashFile(path).hash !== file.hash) {
                throw new ContractError("SourceChanged", `backup file ${file.relativePath} changed`);
            }
        }
        return result.manifest;
    }

    #verifyTarget(plan: RestorePlan, record: RestoreOperationRecord): void {
        const target = plan.targetIdentity.canonicalPath;
        if (record.phase !== "preflight") {
            let described: DataTargetIdentity;
            try {
                described = describeDataTarget(target, this.#probe());
            } catch {
                throw new ContractError("StateCorrupt", "interrupted restore target is no longer readable");
            }
            if (described.kind === "owned-staging" && described.ownerOperationId === plan.operationId) return;
            if (described.kind === "owned-staging") {
                throw new ContractError("PermissionDenied", "target belongs to another interrupted operation");
            }
            throw new ContractError("StateCorrupt", "target no longer carries this operation's staging ownership");
        }
        let described: DataTargetIdentity;
        try {
            described = describeDataTarget(target, this.#probe());
        } catch {
            throw new ContractError("PreviewStale", "target changed after restore preview");
        }
        if (sameDataTarget(plan.targetIdentity, described)) return;
        // 目录已创建但标记尚未持久化的窗口：原操作可沿归属继续。
        if (described.kind === "owned-staging" && described.ownerOperationId === plan.operationId) return;
        throw new ContractError("PreviewStale", "target identity changed after restore preview");
    }

    #materializeWorkspace(plan: RestorePlan, record: RestoreOperationRecord, manifest: BackupManifest, at: UtcTimestamp): void {
        const checkpoint = manifest.checkpointSet.find(candidate => candidate.writerId === "workspace-store");
        if (!checkpoint) throw new ContractError("BackupDependencyMissing", "workspace-store checkpoint is missing");
        const stateRef = checkpoint.immutableFileRefs.find(ref => ref.relativePath === "state.json");
        if (!stateRef) throw new ContractError("BackupDependencyMissing", "workspace-store state file is missing");
        const sourceBytes = manifestBytes(this.#manifestPath(plan), `writers/workspace-store/state.json`);
        if (sha256(sourceBytes) !== stateRef.hash) throw new ContractError("SourceChanged", "workspace state hash changed");
        const source = JSON.parse(Buffer.from(sourceBytes).toString("utf8")) as StoreState;
        const binding = { rootId: plan.newRootId, restoreGeneration: plan.restoreGeneration };
        const { state: sanitized, activeApprovals } = this.#sanitizeState(source, binding, manifest, at);
        record.quarantinedApprovals = activeApprovals;
        const relativePath = "workspace/store.sqlite";
        const absolute = join(plan.targetIdentity.canonicalPath, "workspace", "store.sqlite");
        this.#ensureSqlite(record, relativePath, absolute, () => {
            const store = WorkspaceStore.create(absolute, binding);
            try {
                store.transaction(draft => {
                    draft.binding = structuredClone(binding);
                    draft.operations = sanitized.operations;
                    draft.approvals = sanitized.approvals;
                    draft.policies = sanitized.policies;
                    draft.credentials = sanitized.credentials;
                    draft.holds = sanitized.holds;
                });
            } finally {
                store.close();
            }
        }, () => {
            const store = WorkspaceStore.open(absolute, binding);
            try {
                const state = store.read();
                if (state.operations.length !== sanitized.operations.length) {
                    throw new ContractError("StateCorrupt", "restored workspace state is incomplete");
                }
            } finally {
                store.close();
            }
        });
        this.#persistRecord(record);
    }

    #sanitizeState(
        source: StoreState, binding: { rootId: Uuid; restoreGeneration: Uuid }, manifest: BackupManifest, at: UtcTimestamp,
    ): { state: StoreState; activeApprovals: number } {
        if (!source || typeof source !== "object" || source.schemaVersion !== 1 || !Array.isArray(source.operations) ||
            !Array.isArray(source.approvals) || !Array.isArray(source.policies) || !Array.isArray(source.credentials) ||
            !Array.isArray(source.holds)) {
            throw new ContractError("StateCorrupt", "backup workspace state is malformed");
        }
        const operations = structuredClone(source.operations);
        for (const record of operations) {
            if (record.phase === "dispatching") {
                try {
                    OperationJournal.unknown(record as OperationRecord, at);
                } catch {
                    throw new ContractError("StateCorrupt", "backup operation journal cannot be settled");
                }
            }
            // 终端租约绑旧根；带出会要求新根继续旧 rootId，直接拒绝导入。
            if (record.terminalClientId !== undefined) delete (record as { terminalClientId?: Uuid }).terminalClientId;
        }
        // consumed 审批只是已发生派发的证据，保留以满足账本不变量；活动审批绝不导入。
        const approvals = structuredClone(source.approvals.filter(approval => approval.state === "consumed"));
        const activeApprovals = source.approvals.length - approvals.length;
        const revokedSources = this.#revokedUnion(manifest);
        const policies = structuredClone(source.policies).map(policy => ({
            ...policy,
            revokedSources: [...new Set([...policy.revokedSources, ...revokedSources, ...this.#options.hostAuthority.revokedSources])].sort(),
            revokedCapabilities: [...new Set(policy.revokedCapabilities)].sort(),
            canDispatch: false,
        }));
        const credentials = structuredClone(source.credentials).map(credential => ({ ...credential, valid: false }));
        const holds = structuredClone(source.holds);
        const state: StoreState = {
            schemaVersion: 1,
            binding,
            operations,
            approvals,
            policies,
            credentials,
            holds,
        };
        return { state, activeApprovals };
    }

    #materializeContent(plan: RestorePlan, record: RestoreOperationRecord, manifest: BackupManifest): number {
        const checkpoint = manifest.checkpointSet.find(candidate => candidate.writerId === "content");
        if (!checkpoint) return 0;
        const contentRoot = join(plan.targetIdentity.canonicalPath, "content");
        mkdirSync(join(contentRoot, "blobs"), { recursive: true });
        mkdirSync(join(contentRoot, "journal"), { recursive: true });
        const referencesRef = checkpoint.immutableFileRefs.find(ref => ref.relativePath === "references.json");
        let records: ContentRecord[] = [];
        if (referencesRef) {
            const bytes = manifestBytes(this.#manifestPath(plan), `writers/content/references.json`);
            if (sha256(bytes) !== referencesRef.hash) throw new ContractError("SourceChanged", "content reference list changed");
            let parsed: Record<string, unknown>;
            try {
                parsed = JSON.parse(Buffer.from(bytes).toString("utf8")) as Record<string, unknown>;
            } catch {
                throw new ContractError("StateCorrupt", "content reference list is malformed");
            }
            if (!parsed || parsed.schemaVersion !== 1 || !Array.isArray(parsed.records)) {
                throw new ContractError("StateCorrupt", "content reference list is malformed");
            }
            records = parsed.records.map(value => ({ ...(value as ContentRecord), state: "sealed" as const }));
        }
        const blobs = new Map<string, Uint8Array>();
        for (const ref of checkpoint.immutableFileRefs) {
            if (!ref.relativePath.startsWith("blobs/")) continue;
            const digest = ref.relativePath.slice("blobs/".length);
            const bytes = manifestBytes(this.#manifestPath(plan), `writers/content/${ref.relativePath}`);
            if (sha256(bytes) !== digest || bytes.byteLength !== ref.size) {
                throw new ContractError("BackupIntegrityFailed", `content blob ${digest} does not match its digest`);
            }
            blobs.set(digest, bytes);
        }
        for (const recordRef of records) {
            if (!blobs.has(recordRef.digest)) {
                throw new ContractError("BackupDependencyMissing", `sealed content ${recordRef.artifactId} has no chunk`);
            }
        }
        for (const [digest, bytes] of blobs) {
            this.#writeArtifact(plan, record, `content/blobs/${digest}`, bytes);
        }
        const statePath = join(contentRoot, "state.json");
        if (record.artifacts["content/state.json"] === undefined) {
            if (!pathExists(statePath)) {
                const payload = { schemaVersion: 1, lastSequence: 0, entries: records };
                writeAtomic(statePath, Buffer.from(canonicalize({
                    checksum: sha256(canonicalize(payload)), payload,
                }), "utf8"));
            }
            const store = ContentStore.open(contentRoot);
            try {
                if (store.records().length !== records.length) throw new ContractError("StateCorrupt", "content library is incomplete");
            } finally {
                store.close();
            }
            record.artifacts["content/state.json"] = hashFile(statePath);
        }
        this.#persistRecord(record);
        return records.length;
    }

    #materializeEvents(plan: RestorePlan, record: RestoreOperationRecord, manifest: BackupManifest): number {
        const checkpoint = manifest.checkpointSet.find(candidate => candidate.writerId === "session-events");
        if (!checkpoint) return 0;
        const sessionFiles = checkpoint.immutableFileRefs.filter(ref => ref.relativePath.startsWith("sessions/"));
        const binding = { rootId: plan.newRootId, restoreGeneration: plan.restoreGeneration };
        const directory = join(plan.targetIdentity.canonicalPath, "events");
        const database = join(directory, "sessions.sqlite");
        const replayed: Array<{ sessionId: Uuid; session: { projectId?: Uuid; targetId?: Uuid; title?: string }; events: SessionEvent[] }> = [];
        for (const ref of sessionFiles) {
            const bytes = manifestBytes(this.#manifestPath(plan), `writers/session-events/${ref.relativePath}`);
            if (sha256(bytes) !== ref.hash) throw new ContractError("SourceChanged", "session checkpoint changed");
            let parsed: Record<string, unknown>;
            try {
                parsed = JSON.parse(Buffer.from(bytes).toString("utf8")) as Record<string, unknown>;
            } catch {
                throw new ContractError("StateCorrupt", "session checkpoint is malformed");
            }
            if (!parsed || parsed.schemaVersion !== 1 || typeof parsed.session !== "object" || parsed.session === null ||
                !Array.isArray(parsed.events)) {
                throw new ContractError("StateCorrupt", "session checkpoint is malformed");
            }
            const session = parsed.session as Record<string, unknown>;
            if (typeof session.sessionId !== "string") throw new ContractError("StateCorrupt", "session identity is missing");
            replayed.push({
                sessionId: session.sessionId,
                session: {
                    ...(typeof session.projectId === "string" ? { projectId: session.projectId } : {}),
                    ...(typeof session.targetId === "string" ? { targetId: session.targetId } : {}),
                    ...(typeof session.title === "string" ? { title: session.title } : {}),
                },
                events: parsed.events as SessionEvent[],
            });
        }
        const verify = (): void => {
            const store = SessionEventStore.open(database, binding);
            try {
                if (store.sessions().length !== replayed.length) {
                    throw new ContractError("StateCorrupt", "restored session index is incomplete");
                }
            } finally {
                store.close();
            }
        };
        mkdirSync(directory, { recursive: true });
        this.#ensureSqlite(record, "events/sessions.sqlite", database, () => {
            const store = SessionEventStore.create(database, binding);
            try {
                for (const entry of replayed) {
                    store.createSession(entry.sessionId, entry.session);
                    const inputs = entry.events.map(event => {
                        const copy = structuredClone(event) as Record<string, unknown>;
                        for (const key of ["protocolVersion", "eventId", "streamId", "streamEpoch", "sessionId", "sequence", "timestampUtc"]) {
                            delete copy[key];
                        }
                        return copy;
                    });
                    if (inputs.length > 0) store.append(entry.sessionId, inputs as never);
                }
            } finally {
                store.close();
            }
        }, verify);
        this.#persistRecord(record);
        return replayed.length;
    }

    #materializePiSessions(plan: RestorePlan, record: RestoreOperationRecord, manifest: BackupManifest): void {
        const checkpoint = manifest.checkpointSet.find(candidate => candidate.writerId === "pi-session");
        if (!checkpoint) return;
        for (const ref of checkpoint.immutableFileRefs) {
            // The Pi writer owns only its `pi/` namespace. On restore the namespace is a backup
            // container, not a directory under the data root: strip it so a future session store
            // rooted at `<dataRoot>/sessions` finds the exact bytes it checkpointed.
            if (!ref.relativePath.startsWith("pi/") || ref.relativePath.length === 3) {
                throw new ContractError("BackupIntegrityFailed", "Pi session checkpoint contains an unknown path");
            }
            const relativePath = ref.relativePath.slice("pi/".length);
            if (!safeRelativePath(relativePath)) {
                throw new ContractError("BackupIntegrityFailed", "Pi session checkpoint path is unsafe");
            }
            const bytes = manifestBytes(this.#manifestPath(plan), `writers/pi-session/${ref.relativePath}`);
            if (sha256(bytes) !== ref.hash || bytes.byteLength !== ref.size) {
                throw new ContractError("SourceChanged", "Pi session checkpoint changed");
            }
            this.#writeArtifact(plan, record, `sessions/${relativePath}`, bytes);
        }
        this.#persistRecord(record);
    }

    #materializeMapping(plan: RestorePlan, record: RestoreOperationRecord, manifest: BackupManifest): void {
        const resolutions = this.#resolveExternal(plan, manifest);
        const payload = {
            schemaVersion: 1,
            backupId: manifest.backupId,
            resolved: resolutions,
        };
        this.#writeArtifact(plan, record, "external-refs.json", Buffer.from(canonicalize(payload), "utf8"));
        this.#persistRecord(record);
    }

    #resolveExternal(plan: RestorePlan, manifest: BackupManifest): ExternalReferenceResolution[] {
        const mapping = new Map(plan.externalRefMapping.map(entry => [entry.externalRefId, entry]));
        const resolutions: ExternalReferenceResolution[] = [];
        for (const reference of manifest.externalRefs) {
            const entry = mapping.get(reference.externalRefId);
            if (!entry || entry.targetPath === null) {
                resolutions.push({ externalRefId: reference.externalRefId, state: "unresolved" });
                continue;
            }
            const path = resolve(entry.targetPath);
            const stat = lstatSync(path, { throwIfNoEntry: false });
            if (!stat) {
                resolutions.push({ externalRefId: reference.externalRefId, state: "missing", targetPath: path });
                continue;
            }
            let digest: Sha256;
            try {
                digest = externalReferenceDigest(path);
            } catch {
                resolutions.push({ externalRefId: reference.externalRefId, state: "content-changed", targetPath: path });
                continue;
            }
            if (digest !== reference.contentDigest) {
                resolutions.push({ externalRefId: reference.externalRefId, state: "content-changed", targetPath: path });
                continue;
            }
            const identity = capturePathIdentity(path, this.#probe());
            resolutions.push({
                externalRefId: reference.externalRefId, state: "relocated", targetPath: path,
                ...(identity === undefined ? {} : { targetIdentity: identity }),
            });
        }
        return resolutions;
    }

    #materializeGeneration(plan: RestorePlan, record: RestoreOperationRecord, manifest: BackupManifest, at: UtcTimestamp): void {
        const generation = {
            formatVersion: 1,
            rootId: plan.newRootId,
            restoreGeneration: plan.restoreGeneration,
            streamEpoch: plan.newStreamEpoch,
            restoredFromBackupId: manifest.backupId,
            sourceRootId: manifest.sourceRootIdentity.rootId,
            revokedSources: this.#revokedUnion(manifest),
            restoredAt: at,
        };
        this.#writeArtifact(plan, record, "generation.json", Buffer.from(canonicalize(generation), "utf8"));
        this.#persistRecord(record);
    }

    #registerRoot(plan: RestorePlan): DataRootIdentity {
        const canonical = realpathSync.native(plan.targetIdentity.canonicalPath);
        const identity = capturePathIdentity(canonical, this.#probe());
        if (!identity) throw new ContractError("DataRootUnavailable", "restored root cannot be identified");
        const root: DataRootIdentity = {
            schemaVersion: 1,
            rootId: plan.newRootId,
            canonicalPath: identity.canonicalPath,
            volumeIdentity: identity.volumeIdentity,
            realPathIdentity: identity.realPathIdentity,
        };
        const existing = this.#registry.find(plan.newRootId);
        if (existing) {
            if (canonicalize(existing) !== canonicalize(root)) {
                throw new ContractError("HostAuthorityConflict", "new root id is already registered with another identity");
            }
            return root;
        }
        this.#options.fault?.("before-root-registration");
        this.#registry.register(root);
        return root;
    }

    #verifyArtifacts(plan: RestorePlan, record: RestoreOperationRecord): void {
        for (const [relativePath, artifact] of Object.entries(record.artifacts)) {
            if (!safeRelativePath(relativePath)) throw new ContractError("StateCorrupt", "artifact path is unsafe");
            const path = join(plan.targetIdentity.canonicalPath, ...relativePath.split("/"));
            const stat = lstatSync(path, { throwIfNoEntry: false });
            if (!stat || !stat.isFile()) throw new ContractError("StateCorrupt", `restored artifact ${relativePath} is missing`);
            const current = hashFile(path);
            if (current.hash !== artifact.hash || current.size !== artifact.size) {
                throw new ContractError("StateCorrupt", `restored artifact ${relativePath} changed`);
            }
        }
    }

    #readRestoredState(plan: RestorePlan): StoreState {
        const binding = { rootId: plan.newRootId, restoreGeneration: plan.restoreGeneration };
        const store = WorkspaceStore.open(join(plan.targetIdentity.canonicalPath, "workspace", "store.sqlite"), binding);
        try {
            return store.read();
        } finally {
            store.close();
        }
    }

    #readExternalRefs(plan: RestorePlan, record: RestoreOperationRecord): ExternalReferenceResolution[] {
        const artifact = record.artifacts["external-refs.json"];
        if (!artifact) return [];
        const path = join(plan.targetIdentity.canonicalPath, "external-refs.json");
        const parsed = JSON.parse(readFileSync(path, "utf8")) as { resolved?: ExternalReferenceResolution[] };
        return Array.isArray(parsed.resolved) ? parsed.resolved : [];
    }

    #revokedUnion(manifest: BackupManifest): string[] {
        return [...new Set([
            ...manifest.sourcePermissions.revokedSources,
            ...this.#options.hostAuthority.revokedSources,
        ])].sort();
    }

    #ensureSqlite(
        record: RestoreOperationRecord, relativePath: string, absolute: string, create: () => void, verify: () => void,
    ): void {
        if (!safeRelativePath(relativePath)) throw new ContractError("InvalidContract");
        const recorded = record.artifacts[relativePath];
        if (recorded) {
            const stat = lstatSync(absolute, { throwIfNoEntry: false });
            if (!stat || !stat.isFile()) throw new ContractError("StateCorrupt", `restored artifact ${relativePath} is missing`);
            const current = hashFile(absolute);
            if (current.hash !== recorded.hash || current.size !== recorded.size) {
                throw new ContractError("StateCorrupt", `restored artifact ${relativePath} changed`);
            }
            return;
        }
        if (pathExists(absolute)) {
            verify();
            record.artifacts[relativePath] = hashFile(absolute);
            this.#persistRecord(record);
            return;
        }
        mkdirSync(dirname(absolute), { recursive: true });
        create();
        verify();
        record.artifacts[relativePath] = hashFile(absolute);
        this.#persistRecord(record);
    }

    #writeArtifact(plan: RestorePlan, record: RestoreOperationRecord, relativePath: string, bytes: Uint8Array): void {
        if (!safeRelativePath(relativePath)) throw new ContractError("InvalidContract");
        const absolute = join(plan.targetIdentity.canonicalPath, ...relativePath.split("/"));
        const recorded = record.artifacts[relativePath];
        if (recorded) {
            const stat = lstatSync(absolute, { throwIfNoEntry: false });
            if (!stat || !stat.isFile()) throw new ContractError("StateCorrupt", `restored artifact ${relativePath} is missing`);
            const current = hashFile(absolute);
            if (current.hash !== recorded.hash || current.size !== recorded.size) {
                throw new ContractError("StateCorrupt", `restored artifact ${relativePath} changed`);
            }
            return;
        }
        if (pathExists(absolute)) {
            if (hashFile(absolute).hash !== sha256(bytes)) {
                throw new ContractError("StateCorrupt", `restored artifact ${relativePath} conflicts with this restore`);
            }
        } else {
            mkdirSync(dirname(absolute), { recursive: true });
            writeAtomic(absolute, bytes);
        }
        record.artifacts[relativePath] = { hash: sha256(bytes), size: bytes.byteLength };
    }

    #removeMarker(target: string): void {
        const marker = join(target, ".embit-staging.json");
        try {
            unlinkSync(marker);
        } catch (error) {
            if ((error as NodeJS.ErrnoException).code !== "ENOENT") throw new ContractError("StorageWriteFailed");
        }
    }

    #manifestPath(plan: RestorePlan): string {
        return plan.sourceSnapshot.manifestPathIdentity.canonicalPath;
    }

    #probe(): VolumeProbe {
        return this.#options.probe ?? defaultProbe;
    }

    #nowUtc(): UtcTimestamp {
        const value = this.#now();
        if (typeof value !== "string" || Number.isNaN(Date.parse(value))) throw new ContractError("InvalidContract");
        return new Date(value).toISOString();
    }

    #advance(record: RestoreOperationRecord, phase: RestorePhase): void {
        record.phase = phase;
        this.#persistRecord(record);
    }

    #persistPlan(plan: RestorePlan): void {
        const directory = join(this.#options.stateDirectory, "restore-plans");
        mkdirSync(directory, { recursive: true });
        const path = join(directory, `${plan.id}.json`);
        if (pathExists(path)) return;
        writeAtomic(path, Buffer.from(persisted(plan), "utf8"));
    }

    #loadPlan(planId: Uuid): RestorePlan {
        const cached = this.#plans.get(planId);
        if (cached) return structuredClone(cached);
        const path = join(this.#options.stateDirectory, "restore-plans", `${planId}.json`);
        let text: string;
        try {
            text = readFileSync(path, "utf8");
        } catch {
            throw new ContractError("PreviewStale", "restore plan is no longer available");
        }
        let parsed: PersistedRestorePlan;
        try {
            parsed = JSON.parse(text) as PersistedRestorePlan;
        } catch {
            throw new ContractError("StateCorrupt");
        }
        if (!parsed || typeof parsed !== "object" || parsed.checksum !== sha256(canonicalize(parsed.payload))) {
            throw new ContractError("StateCorrupt");
        }
        this.#plans.set(parsed.payload.id, parsed.payload);
        return structuredClone(parsed.payload);
    }

    #loadRecord(plan: RestorePlan): RestoreOperationRecord {
        const directory = join(this.#options.stateDirectory, "restore-operations");
        const path = join(directory, `${plan.operationId}.json`);
        let text: string;
        try {
            text = readFileSync(path, "utf8");
        } catch (error) {
            if ((error as NodeJS.ErrnoException).code !== "ENOENT") throw new ContractError("StorageUnavailable");
            const record: RestoreOperationRecord = {
                operationId: plan.operationId, planId: plan.id, planHash: plan.planHash,
                hostAuthorityId: plan.hostAuthorityId, phase: "preflight", artifacts: {},
                quarantinedApprovals: 0, replayedSessions: 0, updatedAt: this.#nowUtc(),
            };
            mkdirSync(directory, { recursive: true });
            this.#persistRecord(record);
            return record;
        }
        let parsed: { checksum?: Sha256; payload?: RestoreOperationRecord };
        try {
            parsed = JSON.parse(text) as { checksum?: Sha256; payload?: RestoreOperationRecord };
        } catch {
            throw new ContractError("StateCorrupt");
        }
        if (!parsed || typeof parsed !== "object" || !parsed.payload || parsed.checksum !== sha256(canonicalize(parsed.payload))) {
            throw new ContractError("StateCorrupt");
        }
        if (parsed.payload.operationId !== plan.operationId || parsed.payload.planId !== plan.id ||
            parsed.payload.planHash !== plan.planHash) {
            throw new ContractError("OperationConflict", "operation record belongs to another restore plan");
        }
        return parsed.payload;
    }

    #persistRecord(record: RestoreOperationRecord): void {
        record.updatedAt = this.#nowUtc();
        const directory = join(this.#options.stateDirectory, "restore-operations");
        mkdirSync(directory, { recursive: true });
        writeAtomic(join(directory, `${record.operationId}.json`), Buffer.from(persisted(record), "utf8"));
    }
}
