// E02 首个可执行切片：冻结 ChangeSet 模型（add/update/delete/rename）。
// 结构校验不触磁盘；磁盘校验（摘要/符号链接/存在性）在 service.ts 的预览中完成。
// 合同对应 lifecycle spec §2/§3.2 的 create/write/delete/rename，此处用 add/update/delete/rename 命名。

import { createHash } from "node:crypto";

export type ChangeOperationKind = "add" | "update" | "delete" | "rename";

export type RenameMode = "move" | "case-only";

export type ChangeContent = string | Uint8Array;

export interface ChangeOperationInput {
    operationId: string;
    kind: ChangeOperationKind;
    /** 根内相对路径，POSIX 分隔符，如 "src/main.ts"。 */
    path: string;
    /** add 必须为 null（预期不存在）；update/delete 必须为现有文件 SHA-256 十六进制摘要。 */
    expectedBeforeSha256: string | null;
    /** add/update 必填精确字节（UTF-8 文本或原始字节）；delete 不得提供。 */
    content?: ChangeContent;
    /** 可选目标文件模式（0o0000–0o7777）；缺省保留既有模式（新建用默认）。rename 不适用。 */
    mode?: number;
    /** rename 必填：根内规范化相对目标路径，纯改名不携带新内容。 */
    destination?: string;
    /** rename 模式：move 为普通改名（目标必须不存在）；case-only 仅允许源/目标大小写不同。 */
    renameMode?: RenameMode;
    /** rename 目标预期摘要：必须为 null/缺省（预期不存在）；case-only 内部豁免（同一文件）。 */
    expectedDestinationSha256?: string | null;
}

export interface ChangeSetDraft {
    id: string;
    operations: readonly ChangeOperationInput[];
}

/** 冻结后逐项精确输出：afterSha256 在冻结时由内容字节计算，不信任调用方传入的摘要。 */
export interface FrozenChangeOperation {
    operationId: string;
    kind: ChangeOperationKind;
    path: string;
    expectedBeforeSha256: string | null;
    afterSha256: string | null;
    byteLength: number;
    mode: number | null;
    /** delete 为 null；其余为冻结时拷贝的精确字节。引擎使用前再次拷贝，调用方不得修改。 */
    contentBytes: Uint8Array | null;
    /** rename 的目标路径；其余 kind 为 null。 */
    destination: string | null;
    /** rename 已解析模式（缺省 move）；其余 kind 为 null。 */
    renameMode: RenameMode | null;
    /** rename 目标预期摘要（恒为 null=预期不存在）；其余 kind 为 null。 */
    expectedDestinationSha256: string | null;
}

export interface FrozenChangeSet {
    id: string;
    operations: readonly FrozenChangeOperation[];
    previewHash: string;
}

export interface ChangeSetPreviewError {
    code: string;
    message: string;
    operationId?: string;
    path?: string;
    expected?: string | null;
    observed?: string | null;
}

export class ChangeSetValidationError extends Error {
    readonly errors: readonly ChangeSetPreviewError[];
    constructor(errors: readonly ChangeSetPreviewError[]) {
        super(`ChangeSet validation failed: ${errors.map(e => e.code).join(", ")}`);
        this.name = "ChangeSetValidationError";
        this.errors = errors.map(e => Object.freeze({ ...e }));
        Object.freeze(this.errors);
    }
}

/** 故障注入：强制失败，触发确定性回滚（或按选项保留 partial）。仅测试/受控演练使用。 */
export class ChangeSetInjectedFailure extends Error {
    constructor(message = "injected changeset failure") {
        super(message);
        this.name = "ChangeSetInjectedFailure";
    }
}

/** 故障注入：模拟崩溃中断，已提交项保留，日志留待 resumeChangeSet 续办。 */
export class ChangeSetInterruption extends Error {
    constructor(message = "simulated changeset interruption") {
        super(message);
        this.name = "ChangeSetInterruption";
    }
}

export const CHANGESET_JOURNAL_DIRECTORY = ".agent-changeset";

const sha256Pattern = /^[0-9a-f]{64}$/u;
const reservedSegment = CHANGESET_JOURNAL_DIRECTORY;

export function sha256Hex(bytes: Uint8Array | string): string {
    return createHash("sha256").update(bytes).digest("hex");
}

export function isSha256(value: unknown): value is string {
    return typeof value === "string" && sha256Pattern.test(value);
}

function toBytes(content: ChangeContent): Uint8Array {
    if (typeof content === "string") return new TextEncoder().encode(content);
    return Uint8Array.from(content);
}

/** 规范化相对路径校验；返回 null 表示合法，否则返回错误码。 */
export function relativePathError(path: string): string | null {
    if (typeof path !== "string" || path.length === 0) return "PATH_INVALID";
    if (path.length > 1024) return "PATH_TOO_LONG";
    if (path.includes("\0")) return "PATH_INVALID";
    if (/[\x00-\x1f\x7f]/u.test(path)) return "PATH_INVALID";
    if (path.includes("\\")) return "PATH_INVALID";
    if (path.startsWith("/") || /^[a-zA-Z][a-zA-Z0-9+.-]*:/u.test(path)) return "PATH_ABSOLUTE";
    if (path.startsWith("//") || /^[a-zA-Z]:/u.test(path)) return "PATH_ABSOLUTE";
    const segments = path.split("/");
    for (const segment of segments) {
        if (segment === "" || segment === ".") return "PATH_NOT_NORMALIZED";
        if (segment === "..") return "PATH_TRAVERSAL";
        if (/[\x00-\x1f<>:"|?*]/u.test(segment) || /[. ]$/u.test(segment)) return "PATH_INVALID";
        if (/^(?:con|prn|aux|nul|com[1-9]|lpt[1-9])(?:\.|$)/iu.test(segment)) return "PATH_INVALID";
    }
    if (segments[0] === reservedSegment) return "PATH_RESERVED";
    return null;
}

/** 路径身份键：Windows 大小写不敏感，避免 Foo.ts/foo.ts 成为两个写者。 */
export function pathIdentityKey(path: string): string {
    return process.platform === "win32" ? path.toLowerCase() : path;
}

/** rename 结构校验：目标必填/合法、与源的身份关系、模式声明，以及全局路径占用（源与目标同属一集）。 */
function validateRenameStructure(
    op: ChangeOperationInput,
    where: Partial<ChangeSetPreviewError>,
    pathKeys: Map<string, string>,
    push: (code: string, message: string, extra?: Partial<ChangeSetPreviewError>) => void,
): void {
    const destination = typeof op.destination === "string" ? op.destination : undefined;
    if (destination === undefined) {
        push("DESTINATION_REQUIRED", "rename requires a destination path", where);
        return;
    }
    const destWhere = { ...where, path: destination };
    const destError = relativePathError(destination);
    if (destError) {
        push(destError, `destination ${JSON.stringify(destination)} is not a normalized in-root relative path`, destWhere);
        return;
    }
    if (op.renameMode !== undefined && op.renameMode !== "move" && op.renameMode !== "case-only") {
        push("RENAME_MODE_INVALID", `unsupported renameMode ${String(op.renameMode)}`, where);
        return;
    }
    if (op.expectedDestinationSha256 !== undefined && op.expectedDestinationSha256 !== null) {
        push("DESTINATION_EXPECTATION_INVALID", "rename requires expectedDestinationSha256=null (destination expected absent)", destWhere);
    }
    const source = op.path;
    if (destination === source) {
        push("DESTINATION_SAME_AS_SOURCE", "rename destination must differ from the source path", destWhere);
        return;
    }
    const sameIdentity = destination.toLowerCase() === source.toLowerCase();
    if (sameIdentity) {
        if (op.renameMode !== "case-only") {
            push("RENAME_MODE_REQUIRED", "a case-only rename must declare renameMode=\"case-only\"", destWhere);
        }
        // 同一文件的大小写变体只占一个路径身份；大小写敏感平台上目标路径仍须被占用登记。
        const key = pathIdentityKey(destination);
        if (key !== pathIdentityKey(source)) {
            const prior = pathKeys.get(key);
            if (prior !== undefined) {
                push("PATH_DUPLICATE", `destination ${destination} duplicates ${prior}`, destWhere);
            } else {
                pathKeys.set(key, destination);
            }
        }
        return;
    }
    if (op.renameMode === "case-only") {
        push("RENAME_CASE_ONLY_INVALID", "case-only rename requires source and destination to differ only by case", destWhere);
        return;
    }
    const key = pathIdentityKey(destination);
    const prior = pathKeys.get(key);
    if (prior !== undefined) {
        push("PATH_DUPLICATE", `destination ${destination} duplicates ${prior}`, destWhere);
    } else {
        pathKeys.set(key, destination);
    }
}

/** 纯结构校验（无磁盘访问）。重复路径/操作 ID、kind 与内容/摘要组合、模式范围。 */
export function validateChangeSetStructure(draft: ChangeSetDraft): ChangeSetPreviewError[] {
    const errors: ChangeSetPreviewError[] = [];
    const push = (code: string, message: string, extra: Partial<ChangeSetPreviewError> = {}) =>
        errors.push({ code, message, ...extra });

    if (!draft || typeof draft !== "object" || typeof draft.id !== "string" || draft.id.trim() === "") {
        push("CHANGESET_INVALID", "ChangeSet id must be a non-empty string");
        return errors;
    }
    if (!Array.isArray(draft.operations) || draft.operations.length === 0) {
        push("CHANGESET_EMPTY", "ChangeSet must contain at least one operation", {});
        return errors;
    }
    const operationIds = new Set<string>();
    const pathKeys = new Map<string, string>();
    for (const op of draft.operations) {
        const operationId = typeof op?.operationId === "string" ? op.operationId : undefined;
        const path = typeof op?.path === "string" ? op.path : undefined;
        const where = { ...(operationId ? { operationId } : {}), ...(path ? { path } : {}) };
        if (!operationId || operationId.trim() === "") {
            push("OPERATION_ID_INVALID", "operationId must be a non-empty string", where);
            continue;
        }
        if (operationIds.has(operationId)) {
            push("OPERATION_ID_DUPLICATE", `duplicate operationId ${operationId}`, where);
        }
        operationIds.add(operationId);

        if (op.kind !== "add" && op.kind !== "update" && op.kind !== "delete" && op.kind !== "rename") {
            push("KIND_INVALID", `unsupported operation kind ${String(op.kind)}`, where);
            continue;
        }
        if (path === undefined) {
            push("PATH_INVALID", "path must be a string", where);
            continue;
        }
        const pathError = relativePathError(path);
        if (pathError) {
            push(pathError, `path ${JSON.stringify(path)} is not a normalized in-root relative path`, where);
        } else {
            const key = pathIdentityKey(path);
            const prior = pathKeys.get(key);
            if (prior !== undefined) {
                push("PATH_DUPLICATE", `path ${path} duplicates ${prior}`, where);
            } else {
                pathKeys.set(key, path);
            }
        }

        if (op.kind !== "rename") {
            if (op.destination !== undefined) {
                push("DESTINATION_FORBIDDEN", "only rename operations may carry a destination", where);
            }
            if (op.renameMode !== undefined) {
                push("DESTINATION_FORBIDDEN", "only rename operations may carry a renameMode", where);
            }
            if (op.expectedDestinationSha256 !== undefined) {
                push("DESTINATION_FORBIDDEN", "only rename operations may carry expectedDestinationSha256", where);
            }
        } else {
            validateRenameStructure(op, where, pathKeys, push);
        }

        if (op.kind === "add") {
            if (op.expectedBeforeSha256 !== null) {
                push("EXPECTED_BEFORE_INVALID", "add requires expectedBeforeSha256=null (expected absent)", where);
            }
            if (op.content === undefined) {
                push("CONTENT_REQUIRED", "add requires content bytes", where);
            }
        } else if (op.kind === "update") {
            if (!isSha256(op.expectedBeforeSha256)) {
                push("EXPECTED_BEFORE_INVALID", "update requires expectedBeforeSha256 as SHA-256 hex", where);
            }
            if (op.content === undefined) {
                push("CONTENT_REQUIRED", "update requires content bytes", where);
            }
        } else if (op.kind === "delete") {
            if (!isSha256(op.expectedBeforeSha256)) {
                push("EXPECTED_BEFORE_INVALID", "delete requires expectedBeforeSha256 as SHA-256 hex", where);
            }
            if (op.content !== undefined) {
                push("CONTENT_FORBIDDEN", "delete must not carry content", where);
            }
        } else {
            if (!isSha256(op.expectedBeforeSha256)) {
                push("EXPECTED_BEFORE_INVALID", "rename requires expectedBeforeSha256 as SHA-256 hex of the source", where);
            }
            if (op.content !== undefined) {
                push("CONTENT_FORBIDDEN", "rename is a pure rename and must not carry new content", where);
            }
            if (op.mode !== undefined) {
                push("MODE_FORBIDDEN", "rename preserves the source mode and must not carry a mode", where);
            }
        }
        if (op.content !== undefined && typeof op.content !== "string" && !(op.content instanceof Uint8Array)) {
            push("CONTENT_INVALID", "content must be a string or Uint8Array", where);
        }
        if (op.mode !== undefined && (!Number.isInteger(op.mode) || op.mode < 0 || op.mode > 0o7777)) {
            push("MODE_INVALID", "mode must be an integer in 0o0000..0o7777", where);
        }
    }
    return errors;
}

function canonicalPreviewInput(id: string, ops: readonly Omit<FrozenChangeOperation, "contentBytes">[]): string {
    return JSON.stringify({
        id,
        operations: ops.map(op => ({
            operationId: op.operationId,
            kind: op.kind,
            path: op.path,
            expectedBeforeSha256: op.expectedBeforeSha256,
            afterSha256: op.afterSha256,
            byteLength: op.byteLength,
            mode: op.mode,
            destination: op.destination,
            renameMode: op.renameMode,
            expectedDestinationSha256: op.expectedDestinationSha256,
        })),
    });
}

export function computePreviewHash(id: string, ops: readonly Omit<FrozenChangeOperation, "contentBytes">[]): string {
    return sha256Hex(canonicalPreviewInput(id, ops));
}

/** 由调用方输入生成冻结模型；结构非法抛 ChangeSetValidationError（带精确 errors）。 */
export function freezeChangeSet(draft: ChangeSetDraft): FrozenChangeSet {
    const errors = validateChangeSetStructure(draft);
    if (errors.length > 0) throw new ChangeSetValidationError(errors);
    const operations = draft.operations.map(op => {
        const isRename = op.kind === "rename";
        const contentBytes = op.kind === "delete" || isRename ? null : toBytes(op.content as ChangeContent);
        const frozen: FrozenChangeOperation = {
            operationId: op.operationId,
            kind: op.kind,
            path: op.path,
            expectedBeforeSha256: op.expectedBeforeSha256,
            // rename 为纯改名：输出即源字节，after 摘要等于 before 摘要，字节在源文件原地保留。
            afterSha256: isRename ? op.expectedBeforeSha256 : contentBytes ? sha256Hex(contentBytes) : null,
            byteLength: contentBytes ? contentBytes.length : 0,
            mode: op.mode ?? null,
            contentBytes,
            destination: isRename ? (op.destination as string) : null,
            renameMode: isRename ? (op.renameMode ?? "move") : null,
            expectedDestinationSha256: null,
        };
        return Object.freeze(frozen);
    });
    const previewHash = computePreviewHash(draft.id, operations);
    return Object.freeze({
        id: draft.id,
        operations: Object.freeze(operations),
        previewHash,
    });
}

/** 冻结集是否仍与内容摘要一致（apply/resume 前的篡改检查）。 */
export function verifyFrozenChangeSet(frozen: FrozenChangeSet): boolean {
    if (!frozen || typeof frozen.id !== "string" || !Array.isArray(frozen.operations)) return false;
    for (const op of frozen.operations) {
        if (op.contentBytes !== null && sha256Hex(op.contentBytes) !== op.afterSha256) return false;
        if (op.kind === "rename") {
            if (op.afterSha256 !== op.expectedBeforeSha256 || !op.destination || !op.renameMode) return false;
        } else if (op.contentBytes === null && op.afterSha256 !== null) return false;
    }
    return computePreviewHash(frozen.id, frozen.operations) === frozen.previewHash;
}

/** 还原为输入形状（供预览磁盘校验复用冻结字节）。 */
export function frozenToDraft(frozen: FrozenChangeSet): ChangeSetDraft {
    return {
        id: frozen.id,
        operations: frozen.operations.map(op => ({
            operationId: op.operationId,
            kind: op.kind,
            path: op.path,
            expectedBeforeSha256: op.expectedBeforeSha256,
            ...(op.contentBytes ? { content: Uint8Array.from(op.contentBytes) } : {}),
            ...(op.mode !== null ? { mode: op.mode } : {}),
            ...(op.kind === "rename" && op.destination
                ? { destination: op.destination, renameMode: op.renameMode ?? "move", expectedDestinationSha256: null }
                : {}),
        })),
    };
}
