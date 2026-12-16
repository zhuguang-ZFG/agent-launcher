// E02 ChangeSet 引擎：预览校验、暂存、逐文件原子提交、确定性回滚、日志恢复。
// 跨文件没有文件系统原子事务：靠持久化 journal（暂存字节 + 原字节备份 + 逐项状态）
// 实现确定性回滚与中断续办；已提交内容按摘要核实后绝不重写，外部修改绝不静默覆盖。

import { randomUUID } from "node:crypto";
import {
    chmodSync, closeSync, existsSync, fsyncSync, linkSync, lstatSync, mkdirSync, openSync,
    readdirSync, readFileSync, realpathSync, renameSync, rmdirSync, rmSync, unlinkSync, writeSync,
} from "node:fs";
import { dirname, join, resolve, sep } from "node:path";
import {
    CHANGESET_JOURNAL_DIRECTORY, ChangeSetInterruption, ChangeSetInjectedFailure,
    computePreviewHash, freezeChangeSet, frozenToDraft, sha256Hex, verifyFrozenChangeSet,
    validateChangeSetStructure,
    type ChangeSetDraft, type ChangeSetPreviewError, type FrozenChangeOperation,
    type FrozenChangeSet,
} from "./model.ts";

export type ChangeSetReceiptState =
    | "applied" | "rejected" | "conflict" | "rolledBack" | "partial" | "interrupted";

export type ChangeEntryOutcome =
    | "applied" | "alreadyApplied" | "pending" | "restored"
    | "conflict" | "failed" | "rejected";

export interface ChangeSetEntryReceipt {
    operationId: string;
    path: string;
    kind: FrozenChangeOperation["kind"];
    outcome: ChangeEntryOutcome;
    expectedBeforeSha256: string | null;
    intendedAfterSha256: string | null;
    observedSha256: string | null;
    /** rename 的目标路径；其余 kind 为 null。 */
    destination: string | null;
    error?: string;
}

export interface ChangeSetReceipt {
    changeSetId: string;
    /** 本次 apply/resume 的操作 ID（调用方未给时生成）。 */
    operationId: string;
    state: ChangeSetReceiptState;
    previewHash: string;
    rolledBack: boolean;
    resumed: boolean;
    entries: readonly ChangeSetEntryReceipt[];
    /** 按 operationId 索引的逐项回执（同一批条目的便捷视图）。 */
    byOperationId: Readonly<Record<string, ChangeSetEntryReceipt>>;
    errors: readonly ChangeSetPreviewError[];
}

export interface ChangeSetHooks {
    beforeStageFile?: (operation: FrozenChangeOperation) => void;
    beforeCommitFile?: (operation: FrozenChangeOperation) => void;
    afterCommitFile?: (operation: FrozenChangeOperation) => void;
}

export interface ChangeSetApplyOptions {
    operationId?: string;
    /** journal 目录；默认 <root>/.agent-changeset（该段在模型层被保留路径拒绝）。 */
    journalDirectory?: string;
    hooks?: ChangeSetHooks;
    /** 注入失败时是否回滚已提交项（默认 true）。false 则保留 partial 并留日志待续办。 */
    rollbackOnFailure?: boolean;
}

export interface ChangeSetPreview {
    ok: boolean;
    changeSet: FrozenChangeSet | null;
    previewHash: string | null;
    errors: readonly ChangeSetPreviewError[];
}

export interface ChangeSetJournalEntry {
    operationId: string;
    kind: FrozenChangeOperation["kind"];
    path: string;
    expectedBeforeSha256: string | null;
    afterSha256: string | null;
    byteLength: number;
    mode: number | null;
    observedMode: number | null;
    state: "pending" | "applied" | "restored" | "conflict" | "failed";
    stagedBlob: string;
    beforeBlob: string | null;
    destination: string | null;
    renameMode: FrozenChangeOperation["renameMode"];
    expectedDestinationSha256: string | null;
    /** case-only 改名的中间路径（与源同目录，目标不存在时占用）；其余为 null。 */
    intermediatePath: string | null;
}

export interface ChangeSetJournal {
    version: 1;
    changeSetId: string;
    previewHash: string;
    operationId: string;
    state: "staged" | "applying" | "applied" | "partial" | "interrupted" | "conflict" | "rolledBack";
    entries: ChangeSetJournalEntry[];
}

export class ChangeSetJournalNotFoundError extends Error {
    readonly changeSetId: string;
    constructor(changeSetId: string) {
        super(`ChangeSet journal not found for ${changeSetId}`);
        this.name = "ChangeSetJournalNotFoundError";
        this.changeSetId = changeSetId;
    }
}

// ----- 路径与文件安全原语 -----

interface RootContext { root: string; realRoot: string }

function openRoot(rootInput: string): RootContext | ChangeSetPreviewError {
    if (typeof rootInput !== "string" || rootInput.length === 0) {
        return { code: "ROOT_INVALID", message: "project root must be a non-empty path" };
    }
    const root = resolve(rootInput);
    try {
        const info = lstatSync(root);
        if (!info.isDirectory() || info.isSymbolicLink()) {
            return { code: "ROOT_INVALID", message: `project root ${root} is not a real directory` };
        }
        return { root, realRoot: realpathSync.native(root) };
    } catch {
        return { code: "ROOT_UNAVAILABLE", message: `project root ${root} is unavailable` };
    }
}

function targetPath(ctx: RootContext, relativePath: string): string {
    return join(ctx.root, ...relativePath.split("/"));
}

/** 逐级检查已存在的祖先组件：符号链接一律拒绝（逃逸或根内重定向都改变写入身份）。 */
function ancestorSymlinkError(ctx: RootContext, relativePath: string): ChangeSetPreviewError | null {
    const segments = relativePath.split("/");
    let cursor = ctx.root;
    for (const segment of segments.slice(0, -1)) {
        cursor = join(cursor, segment);
        try {
            const info = lstatSync(cursor);
            if (info.isSymbolicLink()) {
                let escapes = true;
                try { escapes = !isInside(realpathSync.native(cursor), ctx.realRoot); } catch { escapes = true; }
                return {
                    code: escapes ? "SYMLINK_ESCAPE" : "SYMLINK_COMPONENT",
                    message: `path component ${segment} is a symbolic link`,
                    path: relativePath,
                };
            }
            if (!info.isDirectory()) {
                return { code: "PATH_NOT_DIRECTORY", message: `path component ${segment} is not a directory`, path: relativePath };
            }
        } catch {
            return null; // 尚不存在的祖先由提交期 mkdir 建立，无符号链接可逃逸
        }
    }
    return null;
}

function isInside(candidate: string, root: string): boolean {
    const rel = candidate === root ? "" : candidate.startsWith(root + sep) ? candidate.slice(root.length + 1) : null;
    return rel !== null;
}

type ObservedFile =
    | { state: "absent" }
    | { state: "present"; bytes: Uint8Array; sha256: string; mode: number }
    | { state: "error"; error: ChangeSetPreviewError };

function observeFile(ctx: RootContext, relativePath: string, operationId: string): ObservedFile {
    const where = { operationId, path: relativePath };
    const symlink = ancestorSymlinkError(ctx, relativePath);
    if (symlink) return { state: "error", error: { ...symlink, ...where } };
    const absolute = targetPath(ctx, relativePath);
    let info;
    try {
        info = lstatSync(absolute);
    } catch {
        return { state: "absent" };
    }
    if (info.isSymbolicLink()) {
        return { state: "error", error: { code: "SYMLINK_TARGET", message: `target ${relativePath} is a symbolic link`, ...where } };
    }
    if (!info.isFile()) {
        return { state: "error", error: { code: "TARGET_NOT_FILE", message: `target ${relativePath} is not a regular file`, ...where } };
    }
    const bytes = new Uint8Array(readFileSync(absolute));
    return { state: "present", bytes, sha256: sha256Hex(bytes), mode: info.mode & 0o7777 };
}

function writeAtomic(absolutePath: string, bytes: Uint8Array): void {
    const temporary = `${absolutePath}.changeset-tmp-${randomUUID()}`;
    const handle = openSync(temporary, "wx", 0o600);
    try {
        writeSync(handle, bytes);
        fsyncSync(handle);
    } finally {
        closeSync(handle);
    }
    try {
        renameSync(temporary, absolutePath);
    } catch (error) {
        try { unlinkSync(temporary); } catch { /* 清理失败不掩盖原始错误 */ }
        throw error;
    }
}

function ensureParentDirectories(ctx: RootContext, relativePath: string): void {
    const segments = relativePath.split("/").slice(0, -1);
    let cursor = ctx.root;
    for (const segment of segments) {
        cursor = join(cursor, segment);
        try {
            const info = lstatSync(cursor);
            if (info.isSymbolicLink() || !info.isDirectory()) {
                throw new Error(`unsafe parent component ${segment}`);
            }
        } catch (error) {
            if ((error as NodeJS.ErrnoException).code === "ENOENT") mkdirSync(cursor);
            else throw error;
        }
    }
}

function commitBytes(ctx: RootContext, relativePath: string, bytes: Uint8Array, mode: number | null): void {
    ensureParentDirectories(ctx, relativePath);
    const absolute = targetPath(ctx, relativePath);
    writeAtomic(absolute, bytes);
    if (mode !== null) {
        try {
            chmodSync(absolute, mode);
        } catch { /* Windows 模式语义有限；字节保真不受影响，模式仅在支持的平台生效 */ }
    }
}

function commitDelete(ctx: RootContext, relativePath: string): void {
    const absolute = targetPath(ctx, relativePath);
    const trash = `${absolute}.changeset-del-${randomUUID()}`;
    renameSync(absolute, trash);
    try {
        unlinkSync(trash);
    } catch (error) {
        try { renameSync(trash, absolute); } catch { /* 恢复原位失败时保留原始错误 */ }
        throw error;
    }
}

// ----- Rename 原语 -----

interface RenameInspection {
    sourceHash: string | null;
    destHash: string | null;
    sourceExact: boolean;
    destExact: boolean;
    destPresent: boolean;
    errorMessage: string | null;
    errorCode: string | null;
}

function baseNameOf(relativePath: string): string {
    const segments = relativePath.split("/");
    return segments[segments.length - 1] as string;
}

function parentListing(ctx: RootContext, relativePath: string): string[] | null {
    const parent = targetPath(ctx, relativePath.split("/").slice(0, -1).join("/"));
    try {
        return readdirSync(parent);
    } catch {
        return null;
    }
}

/**
 * 同时核查源与目标：摘要走 observeFile（符号链接拒绝），大小写精确存在性走父目录清单
 * （大小写不敏感文件系统上按路径 lstat 无法区分 Foo.ts 与 foo.ts）。
 */
function inspectRename(
    ctx: RootContext,
    operationId: string,
    sourcePath: string,
    destination: string,
    renameMode: string,
): RenameInspection {
    const fail = (code: string, message: string): RenameInspection => ({
        sourceHash: null, destHash: null, sourceExact: false, destExact: false,
        destPresent: false, errorMessage: message, errorCode: code,
    });
    const source = observeFile(ctx, sourcePath, operationId);
    if (source.state === "error") return fail(source.error.code, source.error.message);
    const destAncestor = ancestorSymlinkError(ctx, destination);
    if (destAncestor) return fail(destAncestor.code, destAncestor.message);
    const sourceListing = parentListing(ctx, sourcePath);
    const destListing = parentListing(ctx, destination);
    const sourceExact = sourceListing ? sourceListing.includes(baseNameOf(sourcePath)) : source.state === "present";
    const destExact = destListing ? destListing.includes(baseNameOf(destination)) : false;
    if (renameMode === "case-only") {
        const dest = observeFile(ctx, destination, operationId);
        if (dest.state === "error" && dest.error.code !== "TARGET_NOT_FILE") {
            return fail(dest.error.code, dest.error.message);
        }
        return {
            sourceHash: source.state === "present" ? source.sha256 : null,
            destHash: dest.state === "present" ? dest.sha256 : null,
            sourceExact, destExact,
            destPresent: dest.state === "present" || dest.state === "error",
            errorMessage: null, errorCode: null,
        };
    }
    const dest = observeFile(ctx, destination, operationId);
    if (dest.state === "error") {
        if (dest.error.code === "TARGET_NOT_FILE") {
            return {
                sourceHash: source.state === "present" ? source.sha256 : null,
                destHash: null, sourceExact, destExact: true, destPresent: true,
                errorMessage: null, errorCode: null,
            };
        }
        return fail(dest.error.code, dest.error.message);
    }
    return {
        sourceHash: source.state === "present" ? source.sha256 : null,
        destHash: dest.state === "present" ? dest.sha256 : null,
        sourceExact, destExact,
        destPresent: dest.state === "present",
        errorMessage: null, errorCode: null,
    };
}

function renamePreState(entry: ChangeSetJournalEntry, inspection: RenameInspection): boolean {
    if (inspection.errorMessage !== null || inspection.sourceHash !== entry.expectedBeforeSha256) return false;
    return entry.renameMode === "case-only"
        ? inspection.sourceExact && !inspection.destExact
        : !inspection.destPresent;
}

function renamePostState(entry: ChangeSetJournalEntry, inspection: RenameInspection): boolean {
    if (inspection.errorMessage !== null || inspection.destHash !== entry.afterSha256) return false;
    return entry.renameMode === "case-only"
        ? inspection.destExact && !inspection.sourceExact
        : inspection.sourceHash === null && inspection.destPresent;
}

function pathExistsLstat(absolute: string): boolean {
    try { lstatSync(absolute); return true; } catch { return false; }
}

/** 无覆盖改名：linkAll 或 unlink 原子建目标（目标已存在即 EEXIST），成功后才摘源；不支持 link 时回退 rename。 */
function commitRenameMove(ctx: RootContext, fromRelative: string, toRelative: string): void {
    ensureParentDirectories(ctx, toRelative);
    const from = targetPath(ctx, fromRelative);
    const to = targetPath(ctx, toRelative);
    if (pathExistsLstat(to)) throw new Error(`rename destination ${toRelative} already exists`);
    try {
        linkSync(from, to);
    } catch (error) {
        if ((error as NodeJS.ErrnoException).code === "EEXIST") {
            throw new Error(`rename destination ${toRelative} already exists`);
        }
        if (pathExistsLstat(to)) throw new Error(`rename destination ${toRelative} already exists`);
        renameSync(from, to);
        return;
    }
    try {
        unlinkSync(from);
    } catch (error) {
        try { unlinkSync(to); } catch { /* 回退失败不掩盖原始错误 */ }
        throw error;
    }
}

/** case-only 改名经同目录中间名两段完成；任一段失败即回到源路径，不留中间名。 */
function commitRenameCaseOnlyStep(ctx: RootContext, fromRelative: string, intermediateRelative: string, toRelative: string): void {
    const from = targetPath(ctx, fromRelative);
    const intermediate = targetPath(ctx, intermediateRelative);
    const to = targetPath(ctx, toRelative);
    if (pathExistsLstat(intermediate)) throw new Error(`rename intermediate ${intermediateRelative} already exists`);
    renameSync(from, intermediate);
    try {
        renameSync(intermediate, to);
    } catch (error) {
        try { renameSync(intermediate, from); } catch { /* 回退失败不掩盖原始错误 */ }
        throw error;
    }
}

function commitRename(ctx: RootContext, entry: ChangeSetJournalEntry): void {
    const destination = entry.destination as string;
    if (entry.renameMode === "case-only") {
        commitRenameCaseOnlyStep(ctx, entry.path, entry.intermediatePath as string, destination);
    } else {
        commitRenameMove(ctx, entry.path, destination);
    }
}

// ----- 预览 -----

/** rename 预览：源存在性/摘要同 update；目标移动模式必须不存在，case-only 不得已有精确目标项。 */
function previewRename(
    ctx: RootContext,
    op: FrozenChangeOperation,
    observed: Extract<ObservedFile, { state: "absent" } | { state: "present" }>,
    errors: ChangeSetPreviewError[],
): void {
    const destination = op.destination as string;
    if (observed.state === "absent") {
        errors.push({
            code: "MISSING_FILE", operationId: op.operationId, path: op.path,
            expected: op.expectedBeforeSha256,
            message: `rename source ${op.path} does not exist`,
        });
        return;
    }
    if (observed.sha256 !== op.expectedBeforeSha256) {
        errors.push({
            code: "STALE_BEFORE_DIGEST", operationId: op.operationId, path: op.path,
            expected: op.expectedBeforeSha256, observed: observed.sha256,
            message: `before digest of rename source ${op.path} changed since preview`,
        });
        return;
    }
    const inspection = inspectRename(ctx, op.operationId, op.path, destination, op.renameMode ?? "move");
    if (inspection.errorMessage !== null) {
        errors.push({
            code: inspection.errorCode ?? "RENAME_DESTINATION_UNAVAILABLE",
            operationId: op.operationId, path: destination,
            message: inspection.errorMessage,
        });
        return;
    }
    const collision = op.renameMode === "case-only" ? inspection.destExact : inspection.destPresent;
    if (collision) {
        errors.push({
            code: "DESTINATION_EXISTS", operationId: op.operationId, path: destination,
            expected: null, observed: inspection.destHash,
            message: `rename destination ${destination} already exists`,
        });
    }
}

/** 不写盘。结构错误直接返回；否则逐项核对存在性与 before 摘要，并给出精确 per-path 错误。 */
export function previewChangeSet(rootInput: string, draft: ChangeSetDraft): ChangeSetPreview {
    const ctxOrError = openRoot(rootInput);
    if ("code" in ctxOrError) return { ok: false, changeSet: null, previewHash: null, errors: [ctxOrError] };
    const ctx = ctxOrError;

    const structural = validateChangeSetStructure(draft);
    if (structural.length > 0) return { ok: false, changeSet: null, previewHash: null, errors: structural };

    const frozen = freezeChangeSet(draft);
    const errors: ChangeSetPreviewError[] = [];
    for (const op of frozen.operations) {
        const observed = observeFile(ctx, op.path, op.operationId);
        if (observed.state === "error") { errors.push(observed.error); continue; }
        if (op.kind === "rename") {
            previewRename(ctx, op, observed, errors);
            continue;
        }
        if (op.kind === "add") {
            if (observed.state === "present") {
                errors.push({
                    code: "TARGET_EXISTS", operationId: op.operationId, path: op.path,
                    expected: null, observed: observed.sha256,
                    message: `add target ${op.path} already exists`,
                });
            }
        } else if (observed.state === "absent") {
            errors.push({
                code: "MISSING_FILE", operationId: op.operationId, path: op.path,
                expected: op.expectedBeforeSha256,
                message: `${op.kind} target ${op.path} does not exist`,
            });
        } else if (observed.sha256 !== op.expectedBeforeSha256) {
            errors.push({
                code: "STALE_BEFORE_DIGEST", operationId: op.operationId, path: op.path,
                expected: op.expectedBeforeSha256, observed: observed.sha256,
                message: `before digest of ${op.path} changed since preview`,
            });
        }
    }
    if (errors.length > 0) return { ok: false, changeSet: null, previewHash: null, errors };
    return { ok: true, changeSet: frozen, previewHash: frozen.previewHash, errors: [] };
}

// ----- Journal -----

function journalDirFor(root: string, journalDirectory: string | undefined, changeSetId: string): string {
    const base = journalDirectory ? resolve(journalDirectory) : join(root, CHANGESET_JOURNAL_DIRECTORY);
    return join(base, changeSetId);
}

/** 删除单个 ChangeSet 的 journal 目录；基目录为空时一并收起，不留空壳。 */
function removeJournal(dir: string): void {
    rmSync(dir, { recursive: true, force: true });
    try { rmdirSync(dirname(dir)); } catch { /* 基目录仍有其它 journal，保留 */ }
}

function persistJournal(dir: string, journal: ChangeSetJournal): void {
    mkdirSync(join(dir, "blobs"), { recursive: true });
    writeAtomic(join(dir, "manifest.json"), new TextEncoder().encode(JSON.stringify(journal, null, 2) + "\n"));
}

export function readChangeSetJournal(rootInput: string, changeSetId: string, journalDirectory?: string): ChangeSetJournal {
    const dir = journalDirFor(resolve(rootInput), journalDirectory, changeSetId);
    const manifestPath = join(dir, "manifest.json");
    if (!existsSync(manifestPath)) throw new ChangeSetJournalNotFoundError(changeSetId);
    const parsed = JSON.parse(new TextDecoder().decode(readFileSync(manifestPath))) as ChangeSetJournal;
    if (parsed.version !== 1 || parsed.changeSetId !== changeSetId || !Array.isArray(parsed.entries)) {
        throw new Error(`ChangeSet journal for ${changeSetId} is corrupt`);
    }
    return parsed;
}

function receipt(
    frozen: FrozenChangeSet, operationId: string, state: ChangeSetReceiptState,
    entries: ChangeSetEntryReceipt[], errors: readonly ChangeSetPreviewError[],
    opts: { rolledBack?: boolean; resumed?: boolean } = {},
): ChangeSetReceipt {
    const byOperationId: Record<string, ChangeSetEntryReceipt> = {};
    for (const entry of entries) byOperationId[entry.operationId] = entry;
    return {
        changeSetId: frozen.id,
        operationId,
        state,
        previewHash: frozen.previewHash,
        rolledBack: opts.rolledBack ?? false,
        resumed: opts.resumed ?? false,
        entries,
        byOperationId,
        errors,
    };
}

function baseEntry(op: FrozenChangeOperation, outcome: ChangeEntryOutcome, observedSha256: string | null, error?: string): ChangeSetEntryReceipt {
    return {
        operationId: op.operationId,
        path: op.path,
        kind: op.kind,
        outcome,
        expectedBeforeSha256: op.expectedBeforeSha256,
        intendedAfterSha256: op.afterSha256,
        observedSha256,
        destination: op.destination,
        ...(error ? { error } : {}),
    };
}

function errorMessage(error: unknown): string {
    return error instanceof Error ? error.message : String(error);
}

// ----- 回滚（确定性：逆序、条件校验） -----

/** 仅当当前字节仍等于预期 after 时才恢复原字节；外部后续修改记 conflict，绝不覆盖。 */
function rollbackApplied(
    ctx: RootContext, dir: string, journal: ChangeSetJournal,
    outcomes: Map<string, ChangeSetEntryReceipt>,
): boolean {
    let complete = true;
    const applied = journal.entries.filter(e => e.state === "applied").reverse();
    for (const entry of applied) {
        const opLike: FrozenChangeOperation = {
            operationId: entry.operationId, kind: entry.kind, path: entry.path,
            expectedBeforeSha256: entry.expectedBeforeSha256, afterSha256: entry.afterSha256,
            byteLength: entry.byteLength, mode: entry.mode, contentBytes: null,
            destination: entry.destination, renameMode: entry.renameMode,
            expectedDestinationSha256: entry.expectedDestinationSha256,
        };
        if (entry.kind === "rename") {
            rollbackRename(ctx, dir, entry, opLike, outcomes);
            if (entry.state !== "restored") complete = false;
            continue;
        }
        const observedNow = observeFile(ctx, entry.path, entry.operationId);
        if (observedNow.state === "error") {
            outcomes.set(entry.operationId, baseEntry(opLike, "conflict", null, observedNow.error.message));
            entry.state = "conflict"; complete = false; continue;
        }
        const currentHash = observedNow.state === "present" ? observedNow.sha256 : null;
        if (currentHash !== entry.afterSha256) {
            outcomes.set(entry.operationId, baseEntry(opLike, "conflict", currentHash, "file changed after commit; rollback refused"));
            entry.state = "conflict"; complete = false; continue;
        }
        try {
            if (entry.beforeBlob === null) {
                commitDelete(ctx, entry.path);
            } else {
                const beforeBytes = new Uint8Array(readFileSync(join(dir, entry.beforeBlob)));
                commitBytes(ctx, entry.path, beforeBytes, entry.mode);
            }
            entry.state = "restored";
            outcomes.set(entry.operationId, baseEntry(opLike, "restored", entry.expectedBeforeSha256));
        } catch (error) {
            complete = false;
            entry.state = "failed";
            outcomes.set(entry.operationId, baseEntry(opLike, "failed", currentHash, errorMessage(error)));
        }
    }
    return complete;
}

/**
 * rename 回滚：目标仍等于预期输出时反向改名回源（case-only 经同一中间名）；
 * 目标已被外部删除且源缺失时用暂存原字节重建源；目标被外部修改则记 conflict 绝不覆盖。
 */
function rollbackRename(
    ctx: RootContext, dir: string, entry: ChangeSetJournalEntry,
    opLike: FrozenChangeOperation, outcomes: Map<string, ChangeSetEntryReceipt>,
): void {
    const destination = entry.destination as string;
    const inspection = inspectRename(ctx, entry.operationId, entry.path, destination, entry.renameMode ?? "move");
    if (inspection.errorMessage !== null) {
        entry.state = "conflict";
        outcomes.set(entry.operationId, baseEntry(opLike, "conflict", inspection.destHash, inspection.errorMessage));
        return;
    }
    try {
        if (renamePostState(entry, inspection)) {
            if (entry.renameMode === "case-only") {
                commitRenameCaseOnlyStep(ctx, destination, entry.intermediatePath as string, entry.path);
            } else {
                commitRenameMove(ctx, destination, entry.path);
            }
            const restored = inspectRename(ctx, entry.operationId, entry.path, destination, entry.renameMode ?? "move");
            if (!renamePreState(entry, restored)) throw new Error("post-rollback rename verification failed");
        } else if (entry.renameMode !== "case-only" && !inspection.destPresent && inspection.sourceHash === null && entry.beforeBlob !== null) {
            commitBytes(ctx, entry.path, new Uint8Array(readFileSync(join(dir, entry.beforeBlob))), null);
        } else {
            entry.state = "conflict";
            outcomes.set(entry.operationId, baseEntry(opLike, "conflict", inspection.destHash, "renamed file changed after commit; rollback refused"));
            return;
        }
    } catch (error) {
        entry.state = "failed";
        outcomes.set(entry.operationId, baseEntry(opLike, "failed", inspection.destHash, errorMessage(error)));
        return;
    }
    entry.state = "restored";
    outcomes.set(entry.operationId, baseEntry(opLike, "restored", entry.expectedBeforeSha256));
}

// ----- 应用 -----

export function applyChangeSet(rootInput: string, frozenInput: FrozenChangeSet, options: ChangeSetApplyOptions = {}): ChangeSetReceipt {
    const operationId = options.operationId ?? randomUUID();
    const hooks = options.hooks ?? {};
    const ctxOrError = openRoot(rootInput);
    if ("code" in ctxOrError) {
        const empty = freezeChangeSetSafe(frozenInput);
        return receipt(empty, operationId, "rejected",
            empty.operations.map(op => baseEntry(op, "rejected", null, ctxOrError.message)),
            [ctxOrError]);
    }
    const ctx = ctxOrError;

    if (!verifyFrozenChangeSet(frozenInput)) {
        const error: ChangeSetPreviewError = { code: "PREVIEW_HASH_MISMATCH", message: "frozen ChangeSet digest does not match its content" };
        return receipt(frozenInput, operationId, "rejected",
            frozenInput.operations.map(op => baseEntry(op, "rejected", null, error.message)), [error]);
    }

    const preview = previewChangeSet(ctx.root, frozenToDraft(frozenInput));
    if (!preview.ok) {
        const outcomes = new Map<string, ChangeSetEntryReceipt>();
        const errorByOp = new Map(preview.errors.map(e => [e.operationId ?? "", e]));
        for (const op of frozenInput.operations) {
            const err = errorByOp.get(op.operationId);
            outcomes.set(op.operationId, baseEntry(op, "rejected", err?.observed ?? null, err?.message));
        }
        const state = preview.errors.some(e => e.code === "STALE_BEFORE_DIGEST") ? "conflict" : "rejected";
        return receipt(frozenInput, operationId, state, orderedOutcomes(frozenInput, outcomes), preview.errors);
    }
    const frozen = preview.changeSet as FrozenChangeSet;

    const dir = journalDirFor(ctx.root, options.journalDirectory, frozen.id);
    if (existsSync(join(dir, "manifest.json"))) {
        const error: ChangeSetPreviewError = { code: "JOURNAL_EXISTS", message: `ChangeSet ${frozen.id} already has a journal; resume it instead of re-applying` };
        return receipt(frozen, operationId, "interrupted",
            frozen.operations.map(op => baseEntry(op, "pending", null, error.message)), [error]);
    }

    // 暂存：全部输出字节与原字节备份先落 journal，再核对冲突、逐项提交。
    const journal: ChangeSetJournal = {
        version: 1, changeSetId: frozen.id, previewHash: frozen.previewHash,
        operationId, state: "staged", entries: [],
    };
    const outcomes = new Map<string, ChangeSetEntryReceipt>();
    try {
        mkdirSync(join(dir, "blobs"), { recursive: true });
        for (const op of frozen.operations) {
            hooks.beforeStageFile?.(op);
            const before = observeFile(ctx, op.path, op.operationId);
            if (before.state === "error") throw new Error(before.error.message);
            const stagedBlob = join("blobs", `${op.operationId}.after`);
            const beforeBlob = op.kind === "add" ? null : join("blobs", `${op.operationId}.before`);
            if (op.contentBytes) writeAtomic(join(dir, stagedBlob), op.contentBytes);
            if (beforeBlob && before.state === "present") writeAtomic(join(dir, beforeBlob), before.bytes);
            const intermediatePath = op.kind === "rename" && op.renameMode === "case-only"
                ? [...op.path.split("/").slice(0, -1), `.changeset-case-${randomUUID()}`].join("/")
                : null;
            journal.entries.push({
                operationId: op.operationId, kind: op.kind, path: op.path,
                expectedBeforeSha256: op.expectedBeforeSha256, afterSha256: op.afterSha256,
                byteLength: op.byteLength, mode: op.mode,
                observedMode: before.state === "present" ? before.mode : null,
                state: "pending",
                // rename 无暂存输出字节：stagedBlob 指向原字节备份（仅作回滚重建源之用）。
                stagedBlob: op.kind === "rename" ? (beforeBlob as string) : stagedBlob,
                beforeBlob,
                destination: op.destination,
                renameMode: op.renameMode,
                expectedDestinationSha256: op.expectedDestinationSha256,
                intermediatePath,
            });
            outcomes.set(op.operationId, baseEntry(op, "pending", before.state === "present" ? before.sha256 : null));
        }
        persistJournal(dir, journal);
    } catch (error) {
        rmSync(dir, { recursive: true, force: true });
        if (error instanceof ChangeSetInterruption) {
            return receipt(frozen, operationId, "interrupted", orderedOutcomes(frozen, outcomes), []);
        }
        return receipt(frozen, operationId, "rolledBack", orderedOutcomes(frozen, outcomes), [], { rolledBack: true });
    }

    // 提交期逐项复核 before 摘要（暂存后外部修改 → 写前拒绝，不写任何已提交文件之外的内容）。
    journal.state = "applying";
    persistJournal(dir, journal);
    return commitJournalEntries(ctx, dir, journal, frozen, operationId, hooks, outcomes, options.rollbackOnFailure ?? true, false);
}

function freezeChangeSetSafe(frozen: FrozenChangeSet): FrozenChangeSet {
    try { return freezeChangeSet(frozenToDraft(frozen)); } catch { return frozen; }
}

function orderedOutcomes(frozen: FrozenChangeSet, outcomes: Map<string, ChangeSetEntryReceipt>): ChangeSetEntryReceipt[] {
    return frozen.operations.map(op => outcomes.get(op.operationId) ?? baseEntry(op, "pending", null));
}

function commitJournalEntries(
    ctx: RootContext, dir: string, journal: ChangeSetJournal, frozen: FrozenChangeSet,
    operationId: string, hooks: ChangeSetHooks, outcomes: Map<string, ChangeSetEntryReceipt>,
    rollbackOnFailure: boolean, resumed: boolean,
): ChangeSetReceipt {
    for (const entry of journal.entries) {
        const op = frozen.operations.find(o => o.operationId === entry.operationId) as FrozenChangeOperation;
        if (entry.state === "applied") {
            if (entry.kind === "rename") {
                const inspection = inspectRename(ctx, entry.operationId, entry.path, entry.destination as string, entry.renameMode ?? "move");
                if (inspection.errorMessage !== null || !renamePostState(entry, inspection)) {
                    entry.state = "conflict";
                    outcomes.set(entry.operationId, baseEntry(op, "conflict", inspection.destHash, "committed rename changed externally"));
                    journal.state = "conflict";
                    persistJournal(dir, journal);
                    return receipt(frozen, operationId, "conflict", orderedOutcomes(frozen, outcomes), [], { resumed });
                }
                outcomes.set(entry.operationId, baseEntry(op, "alreadyApplied", entry.afterSha256));
                continue;
            }
            const now = observeFile(ctx, entry.path, entry.operationId);
            const hash = now.state === "present" ? now.sha256 : null;
            if (now.state === "error" || hash !== entry.afterSha256) {
                entry.state = "conflict";
                outcomes.set(entry.operationId, baseEntry(op, "conflict", hash, "committed file changed externally"));
                journal.state = "conflict";
                persistJournal(dir, journal);
                return receipt(frozen, operationId, "conflict", orderedOutcomes(frozen, outcomes), [], { resumed });
            }
            outcomes.set(entry.operationId, baseEntry(op, "alreadyApplied", hash));
            continue;
        }
        try {
            if (entry.kind === "rename") {
                const destination = entry.destination as string;
                const inspect = () => inspectRename(ctx, entry.operationId, entry.path, destination, entry.renameMode ?? "move");
                let inspection = inspect();
                if (inspection.errorMessage !== null) throw new Error(inspection.errorMessage);
                if (resumed && renamePostState(entry, inspection)) {
                    // 中断窗口内已实际改名但回执未记：核实后认为已应用，不重复改名。
                    entry.state = "applied";
                    outcomes.set(entry.operationId, baseEntry(op, "alreadyApplied", entry.afterSha256));
                    persistJournal(dir, journal);
                    continue;
                }
                if (!renamePreState(entry, inspection)) {
                    entry.state = "conflict";
                    outcomes.set(entry.operationId, baseEntry(op, "conflict", inspection.sourceHash, "rename source/destination changed since staging"));
                    journal.state = "conflict";
                    persistJournal(dir, journal);
                    return receipt(frozen, operationId, "conflict", orderedOutcomes(frozen, outcomes), [], { resumed });
                }
                hooks.beforeCommitFile?.(op);
                inspection = inspect();
                if (inspection.errorMessage !== null || !renamePreState(entry, inspection)) {
                    entry.state = "conflict";
                    outcomes.set(entry.operationId, baseEntry(op, "conflict", inspection.sourceHash, "rename source/destination changed during apply"));
                    journal.state = "conflict";
                    persistJournal(dir, journal);
                    return receipt(frozen, operationId, "conflict", orderedOutcomes(frozen, outcomes), [], { resumed });
                }
                commitRename(ctx, entry);
                const after = inspect();
                if (after.errorMessage !== null || !renamePostState(entry, after)) {
                    throw new Error(`post-commit verification failed for rename ${entry.path} -> ${destination}`);
                }
                entry.state = "applied";
                outcomes.set(entry.operationId, baseEntry(op, "applied", entry.afterSha256));
                persistJournal(dir, journal);
                hooks.afterCommitFile?.(op);
                continue;
            }
            const before = observeFile(ctx, entry.path, entry.operationId);
            if (before.state === "error") throw new Error(before.error.message);
            const currentHash = before.state === "present" ? before.sha256 : null;
            if (resumed && currentHash === entry.afterSha256 && entry.afterSha256 !== null) {
                // 中断窗口内已实际落盘但回执未记：核实后认为已应用，不重写。
                entry.state = "applied";
                outcomes.set(entry.operationId, baseEntry(op, "alreadyApplied", currentHash));
                persistJournal(dir, journal);
                continue;
            }
            if (currentHash !== entry.expectedBeforeSha256) {
                entry.state = "conflict";
                outcomes.set(entry.operationId, baseEntry(op, "conflict", currentHash, "file changed since staging"));
                journal.state = "conflict";
                persistJournal(dir, journal);
                return receipt(frozen, operationId, "conflict", orderedOutcomes(frozen, outcomes), [], { resumed });
            }
            hooks.beforeCommitFile?.(op);
            // 复核后、写入前再确认一次摘要（hook 注入的外部修改在此被拒绝）。
            const rechecked = observeFile(ctx, entry.path, entry.operationId);
            const recheckedHash = rechecked.state === "present" ? rechecked.sha256 : null;
            if (rechecked.state === "error" || recheckedHash !== entry.expectedBeforeSha256) {
                entry.state = "conflict";
                outcomes.set(entry.operationId, baseEntry(op, "conflict", recheckedHash, "file changed during apply"));
                journal.state = "conflict";
                persistJournal(dir, journal);
                return receipt(frozen, operationId, "conflict", orderedOutcomes(frozen, outcomes), [], { resumed });
            }
            if (entry.kind === "delete") {
                commitDelete(ctx, entry.path);
            } else {
                const staged = new Uint8Array(readFileSync(join(dir, entry.stagedBlob)));
                if (sha256Hex(staged) !== entry.afterSha256) throw new Error(`staged bytes for ${entry.path} are corrupt`);
                commitBytes(ctx, entry.path, staged, entry.mode);
            }
            const after = observeFile(ctx, entry.path, entry.operationId);
            const afterHash = after.state === "present" ? after.sha256 : null;
            if (after.state === "error" || afterHash !== entry.afterSha256) {
                throw new Error(`post-commit verification failed for ${entry.path}`);
            }
            entry.state = "applied";
            outcomes.set(entry.operationId, baseEntry(op, "applied", afterHash));
            persistJournal(dir, journal);
            hooks.afterCommitFile?.(op);
        } catch (error) {
            if (error instanceof ChangeSetInterruption) {
                journal.state = "interrupted";
                persistJournal(dir, journal);
                outcomes.set(entry.operationId, entry.state === "applied"
                    ? baseEntry(op, "applied", entry.afterSha256)
                    : baseEntry(op, "pending", null, "interrupted before commit"));
                return receipt(frozen, operationId, "interrupted", orderedOutcomes(frozen, outcomes), [], { resumed });
            }
            const failureMessage = errorMessage(error);
            outcomes.set(entry.operationId, baseEntry(op, "failed", null, failureMessage));
            if (entry.state === "pending") entry.state = "failed";
            if (!rollbackOnFailure) {
                journal.state = "partial";
                persistJournal(dir, journal);
                return receipt(frozen, operationId, "partial", orderedOutcomes(frozen, outcomes), [], { resumed });
            }
            const rolledBack = rollbackApplied(ctx, dir, journal, outcomes);
            journal.state = rolledBack ? "rolledBack" : "partial";
            persistJournal(dir, journal);
            if (rolledBack) removeJournal(dir);
            return receipt(frozen, operationId, rolledBack ? "rolledBack" : "partial",
                orderedOutcomes(frozen, outcomes), [], { rolledBack, resumed });
        }
    }
    journal.state = "applied";
    persistJournal(dir, journal);
    removeJournal(dir);
    return receipt(frozen, operationId, "applied", orderedOutcomes(frozen, outcomes), [], { resumed });
}

// ----- 恢复 -----

/**
 * 从持久化 journal 续办：已提交且摘要仍合预期值者不重写；
 * 仍等于 before 者继续提交；既非 before 也非 after 者记 conflict 并停下，绝不覆盖外部修改。
 */
export function resumeChangeSet(rootInput: string, changeSetId: string, options: ChangeSetApplyOptions = {}): ChangeSetReceipt {
    const operationId = options.operationId ?? randomUUID();
    const ctxOrError = openRoot(rootInput);
    if ("code" in ctxOrError) throw new Error(ctxOrError.message);
    const ctx = ctxOrError;
    const dir = journalDirFor(ctx.root, options.journalDirectory, changeSetId);
    const journal = readChangeSetJournal(ctx.root, changeSetId, options.journalDirectory);

    // 由 journal 重建冻结集（字节取自暂存 blob），重算 previewHash 防篡改。
    const operations: FrozenChangeOperation[] = journal.entries.map(entry => {
        const contentBytes = entry.kind === "delete" || entry.kind === "rename"
            ? null
            : new Uint8Array(readFileSync(join(dir, entry.stagedBlob)));
        if (contentBytes && sha256Hex(contentBytes) !== entry.afterSha256) {
            throw new Error(`staged bytes for ${entry.path} are corrupt`);
        }
        return Object.freeze({
            operationId: entry.operationId, kind: entry.kind, path: entry.path,
            expectedBeforeSha256: entry.expectedBeforeSha256, afterSha256: entry.afterSha256,
            byteLength: entry.byteLength, mode: entry.mode, contentBytes,
            destination: entry.destination ?? null,
            renameMode: entry.renameMode ?? null,
            expectedDestinationSha256: entry.expectedDestinationSha256 ?? null,
        });
    });
    const frozen: FrozenChangeSet = Object.freeze({
        id: changeSetId, operations: Object.freeze(operations),
        previewHash: computePreviewHash(changeSetId, operations),
    });
    if (frozen.previewHash !== journal.previewHash) throw new Error("ChangeSet journal preview hash mismatch");

    const outcomes = new Map<string, ChangeSetEntryReceipt>();
    for (const entry of journal.entries) {
        const op = operations.find(o => o.operationId === entry.operationId) as FrozenChangeOperation;
        outcomes.set(entry.operationId, baseEntry(op,
            entry.state === "applied" ? "applied" : entry.state === "pending" ? "pending" : entry.state === "restored" ? "restored" : entry.state === "conflict" ? "conflict" : "failed",
            null));
    }
    journal.state = "applying";
    persistJournal(dir, journal);
    return commitJournalEntries(ctx, dir, journal, frozen, operationId, options.hooks ?? {}, outcomes, options.rollbackOnFailure ?? true, true);
}

export { ChangeSetInjectedFailure, ChangeSetInterruption };
