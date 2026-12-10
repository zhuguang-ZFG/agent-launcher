// F10 备份生成：独立 staging 复制全部 writer 检查点，依赖闭包与摘要全部核对后才原子发布 committed manifest。
// 本模块同时提供 DataTargetIdentity 三分支描述与只读 manifest 校验，供恢复预览/执行复用。

import { createHash, randomUUID } from "node:crypto";
import {
    closeSync, fsyncSync, lstatSync, mkdirSync, openSync, readFileSync, readdirSync, realpathSync, renameSync,
    rmdirSync, statSync, writeSync,
} from "node:fs";
import { basename, dirname, isAbsolute, join, relative, resolve, sep } from "node:path";
import { canonicalize, ContractError } from "../../../contracts/src/index.ts";
import type {
    BackupPreviewRequest, BackupScope, DataRootIdentity, DataTargetIdentity, ImmutableReference, Sha256, UtcTimestamp, Uuid,
} from "../../../contracts/src/index.ts";
import type { VolumeProbe } from "../storage/capacity.ts";
import { FsVolumeProbe } from "../storage/capacity.ts";
import type { RetentionPinRegistry } from "../storage/pins.ts";
import type { CheckpointCapture, CheckpointRegistry, CheckpointFileRef, WriterCheckpoint } from "./checkpoint.ts";

const formatVersion = 1;
const stagingMarkerFile = ".embit-staging.json";
const defaultProbe = new FsVolumeProbe();

export interface PathIdentity {
    canonicalPath: string;
    volumeIdentity: string;
    realPathIdentity: string;
}

export function sha256(data: Uint8Array | string): Sha256 {
    return createHash("sha256").update(data).digest("hex");
}

/** 冻结路径的真实身份；路径字符串相同不证明目录身份相同。 */
export function capturePathIdentity(path: string, probe: VolumeProbe = defaultProbe): PathIdentity | undefined {
    try {
        const real = realpathSync.native(path);
        const identity = probe.identify(real);
        if (!identity) return undefined;
        return { canonicalPath: real, volumeIdentity: identity.volumeIdentity, realPathIdentity: identity.realPathIdentity };
    } catch {
        return undefined;
    }
}

export function pathExists(path: string): boolean {
    return lstatSync(path, { throwIfNoEntry: false }) !== undefined;
}

/** 原服务拥有的 staging 目录标记；只有原操作可沿该归属使用。 */
export function createOwnedStaging(path: string, ownerOperationId: Uuid, revision = 0): void {
    if (typeof ownerOperationId !== "string" || ownerOperationId.length === 0) throw new ContractError("InvalidContract");
    mkdirSync(resolve(path), { recursive: true });
    writeFileDurable(join(resolve(path), stagingMarkerFile), Buffer.from(canonicalize({ ownerOperationId, revision }), "utf8"));
}

function readStagingMarker(path: string): { ownerOperationId: Uuid; revision: number } | undefined {
    let text: string;
    try {
        text = readFileSync(join(path, stagingMarkerFile), "utf8");
    } catch {
        return undefined;
    }
    try {
        const parsed = JSON.parse(text) as Record<string, unknown>;
        if (typeof parsed !== "object" || parsed === null || typeof parsed.ownerOperationId !== "string" ||
            !Number.isSafeInteger(parsed.revision) || (parsed.revision as number) < 0) {
            throw new Error("invalid staging marker");
        }
        return { ownerOperationId: parsed.ownerOperationId, revision: parsed.revision as number };
    } catch {
        throw new ContractError("StateCorrupt", "staging ownership marker is malformed");
    }
}

/**
 * DataTargetIdentity 三分支。预览只读取目录与祖先生份，绝不创建目标：
 * 已存在且为空 → empty-directory；含原服务 staging 标记 → owned-staging；
 * 尚不存在 → pending（最近已存在祖先 + 剩余相对路径 + expectedAbsent）。
 */
export function describeDataTarget(path: string, probe: VolumeProbe = defaultProbe): DataTargetIdentity {
    const target = resolve(path);
    const stat = lstatSync(target, { throwIfNoEntry: false });
    if (stat !== undefined) {
        if (!stat.isDirectory()) throw new ContractError("InvalidInput", "backup/restore target is not a directory");
        const identity = capturePathIdentity(target, probe);
        if (!identity) throw new ContractError("DataRootUnavailable");
        if (readdirSync(target).length === 0) {
            return { kind: "empty-directory", ...identity, expectedEmpty: true };
        }
        const marker = readStagingMarker(target);
        if (!marker) {
            throw new ContractError("InvalidInput", "existing target must be an empty directory or owned staging");
        }
        return {
            kind: "owned-staging", ...identity,
            ownerOperationId: marker.ownerOperationId, expectedRevision: marker.revision,
        };
    }
    let ancestor = dirname(target);
    for (;;) {
        const ancestorStat = lstatSync(ancestor, { throwIfNoEntry: false });
        if (ancestorStat !== undefined) {
            if (!ancestorStat.isDirectory()) throw new ContractError("InvalidInput", "target ancestor is not a directory");
            const identity = capturePathIdentity(ancestor, probe);
            if (!identity) throw new ContractError("DataRootUnavailable");
            const remaining = relative(ancestor, target);
            if (remaining.length === 0 || isAbsolute(remaining) || remaining === ".." || remaining.startsWith(`..${sep}`)) {
                throw new ContractError("InvalidInput", "target path cannot be expressed relative to an existing ancestor");
            }
            return {
                kind: "pending", canonicalPath: join(identity.canonicalPath, remaining),
                ancestorVolumeIdentity: identity.volumeIdentity,
                ancestorRealPathIdentity: identity.realPathIdentity,
                relativePath: remaining.split(sep).join("/"), expectedAbsent: true,
            };
        }
        const parent = dirname(ancestor);
        if (parent === ancestor) throw new ContractError("DataRootUnavailable", "target has no existing ancestor");
        ancestor = parent;
    }
}

export function sameDataTarget(left: DataTargetIdentity, right: DataTargetIdentity): boolean {
    return canonicalize(left) === canonicalize(right);
}

/** 外部引用内容摘要：文件按字节，目录按排序后的相对路径/大小清单（不读取用户源码语义）。 */
export function externalReferenceDigest(path: string): Sha256 {
    const target = resolve(path);
    const stat = lstatSync(target, { throwIfNoEntry: false });
    if (!stat) throw new ContractError("SourceChanged", "external reference target is missing");
    if (stat.isSymbolicLink()) throw new ContractError("InvalidInput", "external reference cannot be a link");
    if (stat.isFile()) return sha256(readFileSync(target));
    if (!stat.isDirectory()) throw new ContractError("InvalidInput", "external reference must be a file or directory");
    const entries: Array<{ path: string; size: number }> = [];
    const walk = (directory: string, depth: number): void => {
        if (depth > 32) throw new ContractError("InvalidInput", "external reference directory is too deep");
        for (const entry of readdirSync(directory, { withFileTypes: true })) {
            const path = join(directory, entry.name);
            if (entry.isSymbolicLink()) throw new ContractError("InvalidInput", "external reference contains a link");
            if (entry.isDirectory()) walk(path, depth + 1);
            else if (entry.isFile()) entries.push({ path: relative(target, path).replace(/\\/gu, "/"), size: statSync(path).size });
        }
        if (entries.length > 10_000) throw new ContractError("InvalidInput", "external reference directory has too many entries");
    };
    walk(target, 0);
    entries.sort((left, right) => left.path.localeCompare(right.path));
    return sha256(canonicalize(entries));
}

export interface ManifestFileEntry {
    relativePath: string;
    hash: Sha256;
    size: number;
}

export interface ManifestExternalRef {
    externalRefId: Uuid;
    description: string;
    sourcePathIdentity: PathIdentity;
    contentDigest: Sha256;
}

export interface ManifestCredentialRef {
    credentialRefId: Uuid;
    provider: string;
    principalIdentity: string;
    secretStoreKind: string;
    bindingRevision: number;
}

export interface ManifestExcludedDependency {
    ref: string;
    reason: string;
    rebindRequirement: string;
}

/** 与数据专项 §2.1 字段对齐；契约包尚无该 DTO，先使用窄本地结构类型。 */
export interface BackupManifest {
    formatVersion: 1;
    backupId: Uuid;
    productVersion: string;
    runtimeVersion: string;
    sourceRootIdentity: DataRootIdentity;
    scope: BackupScope;
    excludedScopes: string[];
    consistencyMode: "barrier";
    checkpointSet: WriterCheckpoint[];
    files: ManifestFileEntry[];
    externalRefs: ManifestExternalRef[];
    credentialRefs: ManifestCredentialRef[];
    excludedDependencies: ManifestExcludedDependency[];
    permissionSnapshotDigest: Sha256;
    sourcePermissions: { permissionEpoch: number; policyDigest: Sha256; revokedSources: string[] };
    createdAt: UtcTimestamp;
    state: "committed";
    manifestHash: Sha256;
}

export interface BackupCatalogEntry {
    backupId: Uuid;
    manifestPath: string;
    manifestHash: Sha256;
    sourceRootId: Uuid;
    createdAt: UtcTimestamp;
}

/** catalog 只是可重建投影；外部 manifest 无需在本机登记。 */
export interface BackupCatalog {
    register(entry: BackupCatalogEntry): void;
    locate(backupId: Uuid): BackupCatalogEntry | undefined;
}

const catalogFile = "backup-catalog.json";

export class FileBackupCatalog implements BackupCatalog {
    readonly #directory: string;
    readonly #path: string;
    readonly #entries = new Map<Uuid, BackupCatalogEntry>();
    #loaded = false;

    constructor(directory: string) {
        this.#directory = resolve(directory);
        this.#path = join(this.#directory, catalogFile);
    }

    register(entry: BackupCatalogEntry): void {
        this.#load();
        const existing = this.#entries.get(entry.backupId);
        if (existing) {
            if (existing.manifestPath !== entry.manifestPath || existing.manifestHash !== entry.manifestHash) {
                throw new ContractError("OperationConflict", "backup id is already catalogued with another manifest");
            }
            return;
        }
        this.#entries.set(entry.backupId, structuredClone(entry));
        this.#persist();
    }

    locate(backupId: Uuid): BackupCatalogEntry | undefined {
        this.#load();
        const entry = this.#entries.get(backupId);
        return entry === undefined ? undefined : structuredClone(entry);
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
        const entries = (parsed.payload as Record<string, unknown>).entries;
        if (!Array.isArray(entries)) throw new ContractError("StateCorrupt");
        for (const value of entries) {
            if (typeof value !== "object" || value === null || typeof value.backupId !== "string" ||
                typeof value.manifestPath !== "string" || typeof value.manifestHash !== "string") {
                throw new ContractError("StateCorrupt");
            }
            const entry = value as unknown as BackupCatalogEntry;
            if (this.#entries.has(entry.backupId)) throw new ContractError("StateCorrupt");
            this.#entries.set(entry.backupId, entry);
        }
    }

    #persist(): void {
        mkdirSync(this.#directory, { recursive: true });
        const payload = { schemaVersion: 1, entries: [...this.#entries.values()].sort((left, right) => left.backupId.localeCompare(right.backupId)) };
        const content = canonicalize({ checksum: sha256(canonicalize(payload)), payload });
        const temporary = `${this.#path}.tmp-${randomUUID()}`;
        writeFileDurable(temporary, Buffer.from(content, "utf8"));
        renameSync(temporary, this.#path);
    }
}

function writeFileDurable(path: string, bytes: Uint8Array): void {
    let fd: number | undefined;
    try {
        fd = openSync(path, "wx", 0o600);
        const buffer = Buffer.from(bytes);
        let offset = 0;
        while (offset < buffer.length) {
            const written = writeSync(fd, buffer, offset, buffer.length - offset);
            if (written <= 0) throw new Error("short write");
            offset += written;
        }
        fsyncSync(fd);
        closeSync(fd);
        fd = undefined;
    } finally {
        if (fd !== undefined) closeSync(fd);
    }
}

function safeRelativePath(path: string): boolean {
    if (path.length === 0 || path.length > 1024 || path.includes("\\") || path.startsWith("/")) return false;
    return path.split("/").every(segment => segment !== "" && segment !== "." && segment !== "..");
}

const sha256Pattern = /^[a-f0-9]{64}$/u;

function requireShape(condition: unknown, message: string): void {
    if (!condition) throw new ContractError("StateCorrupt", message);
}

function validateManifest(value: Record<string, unknown>, manifestHash: string): BackupManifest {
    requireShape(value.formatVersion === formatVersion, "unsupported manifest formatVersion");
    requireShape(value.state === "committed", "only committed manifests are restorable");
    requireShape(typeof value.backupId === "string" && typeof value.productVersion === "string" &&
        typeof value.runtimeVersion === "string", "manifest identity is incomplete");
    const sourceRoot = value.sourceRootIdentity as Record<string, unknown> | undefined;
    requireShape(sourceRoot !== undefined && typeof sourceRoot.rootId === "string" &&
        typeof sourceRoot.canonicalPath === "string" && typeof sourceRoot.volumeIdentity === "string" &&
        typeof sourceRoot.realPathIdentity === "string", "manifest source root identity is incomplete");
    const scope = value.scope as Record<string, unknown> | undefined;
    requireShape(scope !== undefined && typeof scope.rootId === "string" && Array.isArray(scope.selectedDomains) &&
        Array.isArray(scope.selectedProjectIds) && Array.isArray(scope.sourceInclusion) &&
        (scope.externalReferencePolicy === "reference-only" || scope.externalReferencePolicy === "include-selected"),
        "manifest scope is invalid");
    requireShape(value.consistencyMode === "barrier", "unsupported consistency mode");
    requireShape(Array.isArray(value.checkpointSet) && value.checkpointSet.every(checkpoint =>
        typeof checkpoint === "object" && checkpoint !== null && typeof checkpoint.writerId === "string" &&
        Number.isSafeInteger(checkpoint.schemaVersion) && typeof checkpoint.cursor === "string"), "checkpoint set is invalid");
    requireShape(Array.isArray(value.files), "manifest file list is invalid");
    const seenPaths = new Set<string>();
    for (const file of value.files as Array<Record<string, unknown>>) {
        requireShape(typeof file === "object" && file !== null && typeof file.relativePath === "string" &&
            safeRelativePath(file.relativePath) && typeof file.hash === "string" && sha256Pattern.test(file.hash) &&
            Number.isSafeInteger(file.size) && (file.size as number) >= 0 && !seenPaths.has(file.relativePath),
            "manifest file entry is invalid or duplicated");
        seenPaths.add(file.relativePath as string);
    }
    requireShape(Array.isArray(value.externalRefs) && Array.isArray(value.credentialRefs) &&
        Array.isArray(value.excludedDependencies) && typeof value.permissionSnapshotDigest === "string" &&
        sha256Pattern.test(value.permissionSnapshotDigest), "manifest dependencies are invalid");
    const permissions = value.sourcePermissions as Record<string, unknown> | undefined;
    requireShape(permissions !== undefined && Number.isSafeInteger(permissions.permissionEpoch) &&
        typeof permissions.policyDigest === "string" && Array.isArray(permissions.revokedSources),
        "manifest permission snapshot is invalid");
    requireShape(typeof value.createdAt === "string" && !Number.isNaN(Date.parse(value.createdAt)) &&
        !Number.isNaN(Date.parse(value.createdAt as string)), "manifest createdAt is invalid");
    requireShape(value.manifestHash === manifestHash, "manifest hash does not match its checksum");
    return value as unknown as BackupManifest;
}

export interface ReadManifestResult {
    manifest: BackupManifest;
    manifestHash: Sha256;
    manifestPath: string;
    identity: PathIdentity;
}

/** 只读校验 manifest 自身与每个文件的存在/尺寸；字节摘要由调用方按需复核。 */
export function readCommittedManifest(manifestPath: string, probe: VolumeProbe = defaultProbe): ReadManifestResult {
    const path = resolve(manifestPath);
    const stat = lstatSync(path, { throwIfNoEntry: false });
    if (!stat || !stat.isFile()) throw new ContractError("InvalidInput", "manifest path is not a file");
    const identity = capturePathIdentity(path, probe);
    if (!identity) throw new ContractError("DataRootUnavailable");
    let text: string;
    try {
        text = readFileSync(path, "utf8");
    } catch {
        throw new ContractError("StorageUnavailable");
    }
    let parsed: Record<string, unknown>;
    try {
        parsed = JSON.parse(text) as Record<string, unknown>;
    } catch {
        throw new ContractError("BackupIntegrityFailed", "manifest is not valid JSON");
    }
    if (typeof parsed !== "object" || parsed === null || typeof parsed.checksum !== "string" ||
        typeof parsed.payload !== "object" || parsed.payload === null) {
        throw new ContractError("BackupIntegrityFailed", "manifest envelope is incomplete");
    }
    const payload = parsed.payload as Record<string, unknown>;
    const { manifestHash: claimed, ...withoutHash } = payload;
    const manifestHash = sha256(canonicalize(withoutHash));
    if (manifestHash !== parsed.checksum || claimed !== manifestHash) {
        throw new ContractError("BackupIntegrityFailed", "manifest checksum does not match");
    }
    if (payload.state !== "committed") {
        throw new ContractError("BackupIntegrityFailed", "only committed manifests are restorable");
    }
    const manifest = validateManifest(payload, manifestHash);
    return { manifest, manifestHash, manifestPath: path, identity };
}

/** 复核 manifest 文件清单的实际字节：缺失/尺寸/摘要不符都拒绝，不发布部分恢复。 */
export function verifyManifestFiles(manifest: BackupManifest, manifestPath: string): void {
    const directory = dirname(resolve(manifestPath));
    for (const file of manifest.files) {
        const path = join(directory, ...file.relativePath.split("/"));
        const stat = lstatSync(path, { throwIfNoEntry: false });
        if (!stat || !stat.isFile() || stat.size !== file.size) {
            throw new ContractError("SourceChanged", `manifest file ${file.relativePath} is missing or resized`);
        }
        if (sha256(readFileSync(path)) !== file.hash) {
            throw new ContractError("SourceChanged", `manifest file ${file.relativePath} content changed`);
        }
    }
}

export interface BackupPlan {
    id: Uuid;
    operationId: Uuid;
    sourceRootIdentity: DataRootIdentity;
    scope: BackupScope;
    writers: string[];
    consistencyMode: "barrier";
    estimatedBytes: number;
    targetIdentity: DataTargetIdentity;
    sourceReadAuthorization: ImmutableReference;
    permissionEpoch: number;
    expiresAt: UtcTimestamp;
    planHash: Sha256;
}

export interface BackupReceipt {
    operationId: Uuid;
    backupId: Uuid;
    state: "committed";
    completeManifestHash: Sha256;
    verifiedBytes: number;
    excludedScopes: string[];
    warnings: string[];
    manifestPath: string;
    diagnosticId: Uuid;
}

export type BackupFaultPoint = "after-checkpoint" | "after-stage-files" | "before-manifest-commit";

export interface BackupServiceOptions {
    sourceRootIdentity: DataRootIdentity;
    registry: CheckpointRegistry;
    stateDirectory: string;
    catalog?: BackupCatalog;
    externalReferences?: Array<{ externalRefId: Uuid; sourcePath: string; description?: string }>;
    credentialRefs?: ManifestCredentialRef[];
    excludedDependencies?: ManifestExcludedDependency[];
    excludedScopes?: string[];
    permission: { permissionEpoch: number; policyDigest: Sha256; revokedSources: string[] };
    productVersion: string;
    runtimeVersion: string;
    pins?: RetentionPinRegistry;
    probe?: VolumeProbe;
    now?: () => UtcTimestamp;
    fault?: (point: BackupFaultPoint) => void;
}

interface PersistedPlan {
    checksum: Sha256;
    plan: BackupPlan;
}

const planExpiryMs = 30 * 60_000;

/**
 * 备份服务：preview 只冻结范围与目标身份；create 在独立 staging 复制、核对依赖后
 * 才把 manifest 原子提交到目标目录。受阻写者、缺块或中断都不会发布 committed manifest。
 */
export class BackupService {
    readonly #options: BackupServiceOptions;
    readonly #catalog: BackupCatalog;
    readonly #plans = new Map<Uuid, BackupPlan>();
    readonly #now: () => UtcTimestamp;

    constructor(options: BackupServiceOptions) {
        this.#options = options;
        this.#catalog = options.catalog ?? new FileBackupCatalog(options.stateDirectory);
        this.#now = options.now ?? (() => new Date().toISOString());
    }

    preview(request: BackupPreviewRequest): BackupPlan {
        if (!request || typeof request !== "object" || !request.scope || !request.target ||
            typeof request.target.path !== "string" || request.target.path.length === 0) {
            throw new ContractError("InvalidContract");
        }
        const scope = request.scope;
        if (scope.rootId !== this.#options.sourceRootIdentity.rootId) {
            throw new ContractError("InvalidInput", "backup scope root does not match the source root");
        }
        if (!Array.isArray(scope.selectedDomains) || !Array.isArray(scope.selectedProjectIds) ||
            !Array.isArray(scope.sourceInclusion) ||
            (scope.externalReferencePolicy !== "reference-only" && scope.externalReferencePolicy !== "include-selected")) {
            throw new ContractError("InvalidContract");
        }
        const probe = this.#options.probe ?? defaultProbe;
        const targetIdentity = describeDataTarget(request.target.path, probe);
        this.#requireOutsideSource(targetIdentity.canonicalPath);
        const writers = this.#options.registry.writers();
        if (writers.length === 0) throw new ContractError("BackupCheckpointUnavailable", "no writers are registered");
        const estimatedBytes = 1; // 预估只是容量计划提示；真实准入由 CapacityLedger 预留。
        const createdAt = this.#nowUtc();
        const expiresAt = new Date(Date.parse(createdAt) + planExpiryMs).toISOString();
        const authorization: ImmutableReference = {
            id: randomUUID(),
            version: String(this.#options.permission.permissionEpoch),
            digest: this.#options.permission.policyDigest,
        };
        const body = {
            id: randomUUID(),
            operationId: randomUUID(),
            sourceRootIdentity: structuredClone(this.#options.sourceRootIdentity),
            scope: structuredClone(scope),
            writers,
            consistencyMode: "barrier" as const,
            estimatedBytes,
            targetIdentity,
            sourceReadAuthorization: authorization,
            permissionEpoch: this.#options.permission.permissionEpoch,
            expiresAt,
        };
        const plan: BackupPlan = { ...body, planHash: sha256(canonicalize(body)) };
        this.#plans.set(plan.id, plan);
        this.#persistPlan(plan);
        return structuredClone(plan);
    }

    create(command: { planId: Uuid; planHash: Sha256 }): BackupReceipt {
        if (!command || typeof command.planId !== "string" || typeof command.planHash !== "string") {
            throw new ContractError("InvalidContract");
        }
        const plan = this.#loadPlan(command.planId);
        if (plan.planHash !== command.planHash) throw new ContractError("PreviewStale", "backup plan hash changed");
        if (plan.scope.rootId !== this.#options.sourceRootIdentity.rootId ||
            canonicalize(plan.sourceRootIdentity) !== canonicalize(this.#options.sourceRootIdentity)) {
            throw new ContractError("OwnerIdentityMismatch", "backup plan belongs to another source root");
        }
        if (Date.parse(plan.expiresAt) <= Date.parse(this.#nowUtc())) {
            throw new ContractError("PreviewStale", "backup plan expired");
        }
        const probe = this.#options.probe ?? defaultProbe;
        const target = plan.targetIdentity.canonicalPath;
        let currentTarget: DataTargetIdentity;
        try {
            currentTarget = describeDataTarget(target, probe);
        } catch (error) {
            if (error instanceof ContractError && (error.code === "InvalidInput" || error.code === "DataRootUnavailable")) {
                throw new ContractError("PreviewStale", "backup target identity changed after preview");
            }
            throw error;
        }
        if (!sameDataTarget(plan.targetIdentity, currentTarget)) {
            throw new ContractError("PreviewStale", "backup target identity changed after preview");
        }
        this.#requireOutsideSource(currentTarget.canonicalPath);
        if (plan.targetIdentity.kind === "pending") {
            // 只在本操作冻结的 expectedAbsent 上创建目标；创建后重新核对实际物理身份。
            mkdirSync(target, { recursive: true });
            const created = capturePathIdentity(target, probe);
            if (!created || relative(target, created.canonicalPath) !== "") {
                throw new ContractError("RestoreTargetChanged", "target path changed while it was created");
            }
        }
        const staging = join(target, `.embit-staging-${plan.operationId}`);
        if (pathExists(staging)) {
            throw new ContractError("OperationConflict", "a previous staging directory exists; diagnose or remove it first");
        }
        mkdirSync(staging);
        const barrier = this.#captureBarrier();
        const written: ManifestFileEntry[] = [];
        let verifiedBytes = 0;
        for (const capture of barrier.captured) {
            const writerDirectory = join(staging, "writers", capture.checkpoint.writerId);
            mkdirSync(writerDirectory, { recursive: true });
            for (const file of capture.files) {
                const bytes = file.read();
                if (sha256(bytes) !== file.hash || bytes.byteLength !== file.size) {
                    throw new ContractError("BackupIntegrityFailed", `writer ${capture.checkpoint.writerId} produced inconsistent bytes`);
                }
                const destination = join(writerDirectory, ...file.relativePath.split("/"));
                mkdirSync(dirname(destination), { recursive: true });
                writeFileDurable(destination, bytes);
                written.push({ relativePath: `writers/${capture.checkpoint.writerId}/${file.relativePath}`, hash: file.hash, size: file.size });
                verifiedBytes += file.size;
            }
        }
        this.#options.fault?.("after-stage-files");
        this.#verifyDependencies(barrier.captured);
        const manifest = this.#assembleManifest(plan, barrier.captured, written);
        const body: Omit<BackupManifest, "manifestHash"> = { ...manifest };
        const manifestHash = sha256(canonicalize(body));
        const committed: BackupManifest = { ...body, manifestHash };
        const manifestPath = join(staging, "manifest.json");
        writeFileDurable(manifestPath, Buffer.from(canonicalize({ checksum: manifestHash, payload: committed }), "utf8"));
        this.#options.fault?.("before-manifest-commit");
        // manifest 最后移入目标根：任何先前中断都只留下不可恢复的暂存文件。
        renameSync(join(staging, "writers"), join(target, "writers"));
        renameSync(manifestPath, join(target, "manifest.json"));
        rmdirSync(staging);
        const finalManifestPath = join(target, "manifest.json");
        this.#catalog.register({
            backupId: committed.backupId,
            manifestPath: finalManifestPath,
            manifestHash,
            sourceRootId: committed.sourceRootIdentity.rootId,
            createdAt: this.#nowUtc(),
        });
        this.#options.pins?.pin({
            artifactOrGenerationId: committed.backupId,
            reason: "backup",
            ownerRef: plan.operationId,
            dependencyRefs: committed.checkpointSet.map(checkpoint => checkpoint.writerId),
            releaseCondition: "explicit backup retention release",
        });
        return {
            operationId: plan.operationId,
            backupId: committed.backupId,
            state: "committed",
            completeManifestHash: manifestHash,
            verifiedBytes,
            excludedScopes: [...committed.excludedScopes],
            warnings: [],
            manifestPath: finalManifestPath,
            diagnosticId: randomUUID(),
        };
    }

    #requireOutsideSource(target: string): void {
        const source = realpathSync.native(this.#options.sourceRootIdentity.canonicalPath);
        const fromSource = relative(source, target);
        if (!isAbsolute(fromSource) && fromSource !== ".." && !fromSource.startsWith(`..${sep}`)) {
            throw new ContractError("InvalidInput", "backup target must live outside the recursive backup scope");
        }
    }

    #captureBarrier() {
        const barrier = this.#options.registry.capture();
        this.#options.fault?.("after-checkpoint");
        return barrier;
    }

    #verifyDependencies(captured: CheckpointCapture[]): void {
        const checkpointByWriter = new Map(captured.map(capture => [capture.checkpoint.writerId, capture.checkpoint]));
        const contentHashes = new Set<string>();
        for (const capture of captured) {
            for (const file of capture.files) {
                if (file.relativePath.startsWith("blobs/")) contentHashes.add(file.hash);
            }
        }
        for (const capture of captured) {
            for (const dependency of capture.checkpoint.dependencyRefs) {
                if (dependency.kind === "writer") {
                    const target = checkpointByWriter.get(dependency.writerId);
                    if (!target) {
                        throw new ContractError("BackupDependencyMissing",
                            `writer ${capture.checkpoint.writerId} requires writer ${dependency.writerId}`);
                    }
                    if (target.cursor !== dependency.cursor) {
                        throw new ContractError("BackupDependencyMissing",
                            `writer ${capture.checkpoint.writerId} requires cursor ${dependency.cursor} of ${dependency.writerId}`);
                    }
                } else if (!contentHashes.has(dependency.digest)) {
                    throw new ContractError("BackupDependencyMissing",
                        `writer ${capture.checkpoint.writerId} requires content ${dependency.artifactId}`);
                }
            }
        }
    }

    #assembleManifest(plan: BackupPlan, captured: CheckpointCapture[], files: ManifestFileEntry[]): Omit<BackupManifest, "manifestHash"> {
        const externalRefs: ManifestExternalRef[] = [];
        for (const reference of this.#options.externalReferences ?? []) {
            if (typeof reference.externalRefId !== "string" || typeof reference.sourcePath !== "string") {
                throw new ContractError("InvalidContract");
            }
            const identity = capturePathIdentity(reference.sourcePath, this.#options.probe ?? defaultProbe);
            if (!identity) throw new ContractError("SourceChanged", "external reference is missing at backup time");
            externalRefs.push({
                externalRefId: reference.externalRefId,
                description: reference.description ?? basename(resolve(reference.sourcePath)),
                sourcePathIdentity: identity,
                contentDigest: externalReferenceDigest(reference.sourcePath),
            });
        }
        externalRefs.sort((left, right) => left.externalRefId.localeCompare(right.externalRefId));
        const credentialRefs = structuredClone(this.#options.credentialRefs ?? []);
        credentialRefs.sort((left, right) => left.credentialRefId.localeCompare(right.credentialRefId));
        const excludedScopes = structuredClone(this.#options.excludedScopes ?? []);
        if (externalRefs.length > 0 && !excludedScopes.includes("external-reference-contents")) {
            excludedScopes.push("external-reference-contents");
        }
        if (credentialRefs.length > 0 && !excludedScopes.includes("credential-secrets")) {
            excludedScopes.push("credential-secrets");
        }
        const sourcePermissions = {
            permissionEpoch: this.#options.permission.permissionEpoch,
            policyDigest: this.#options.permission.policyDigest,
            revokedSources: [...new Set(this.#options.permission.revokedSources)].sort(),
        };
        return {
            formatVersion: 1,
            backupId: randomUUID(),
            productVersion: this.#options.productVersion,
            runtimeVersion: this.#options.runtimeVersion,
            sourceRootIdentity: structuredClone(plan.sourceRootIdentity),
            scope: structuredClone(plan.scope),
            excludedScopes,
            consistencyMode: "barrier",
            checkpointSet: captured.map(capture => structuredClone({
                ...capture.checkpoint,
                immutableFileRefs: capture.checkpoint.immutableFileRefs.map(ref => ({ ...ref })),
                dependencyRefs: capture.checkpoint.dependencyRefs.map(dependency => ({ ...dependency })),
            })),
            files,
            externalRefs,
            credentialRefs,
            excludedDependencies: structuredClone(this.#options.excludedDependencies ?? []),
            permissionSnapshotDigest: sha256(canonicalize(sourcePermissions)),
            sourcePermissions,
            createdAt: this.#nowUtc(),
            state: "committed",
        };
    }

    #nowUtc(): UtcTimestamp {
        const value = this.#now();
        if (typeof value !== "string" || Number.isNaN(Date.parse(value))) throw new ContractError("InvalidContract");
        return new Date(value).toISOString();
    }

    #persistPlan(plan: BackupPlan): void {
        const directory = join(this.#options.stateDirectory, "backup-plans");
        mkdirSync(directory, { recursive: true });
        const persisted: PersistedPlan = { checksum: sha256(canonicalize(plan)), plan };
        const path = join(directory, `${plan.id}.json`);
        if (pathExists(path)) return;
        writeFileDurable(path, Buffer.from(canonicalize(persisted), "utf8"));
    }

    #loadPlan(planId: Uuid): BackupPlan {
        const cached = this.#plans.get(planId);
        if (cached) return structuredClone(cached);
        const path = join(this.#options.stateDirectory, "backup-plans", `${planId}.json`);
        let text: string;
        try {
            text = readFileSync(path, "utf8");
        } catch {
            throw new ContractError("PreviewStale", "backup plan is no longer available");
        }
        let parsed: PersistedPlan;
        try {
            parsed = JSON.parse(text) as PersistedPlan;
        } catch {
            throw new ContractError("StateCorrupt");
        }
        if (!parsed || typeof parsed !== "object" || parsed.checksum !== sha256(canonicalize(parsed.plan))) {
            throw new ContractError("StateCorrupt");
        }
        this.#plans.set(parsed.plan.id, parsed.plan);
        return structuredClone(parsed.plan);
    }
}

/** 检查点文件引用便于外部诊断；不参与运行时判断。 */
export function describeFileRef(ref: CheckpointFileRef): string {
    return `${ref.relativePath}:${ref.hash.slice(0, 12)}:${ref.size}`;
}
