import { randomUUID } from "node:crypto";
import { closeSync, existsSync, fsyncSync, lstatSync, mkdirSync, openSync, readFileSync, realpathSync, renameSync, rmSync, writeFileSync } from "node:fs";
import { dirname, join, resolve } from "node:path";
import type { DocumentByteFormat, DocumentSnapshot } from "../../../contracts/src/project-lifecycle.ts";
import {
    CODEC_VERSION, analyzeText, applyTextEdit, byteFormatFor, detectAndDecode, encodeText, isBinaryDecode, normalizeNewlines, sha256,
} from "./encoding.ts";
import type {
    DocumentRecord, OpenDocumentInput, PersistedDocumentState, RenameBindingInput,
    SaveAsInput, SaveDocumentInput,
} from "./types.ts";
import { DocumentServiceError } from "./types.ts";

function normalizeFsPath(path: string): string {
    if (typeof path !== "string" || path.trim().length === 0) {
        throw new DocumentServiceError("InvalidInput", "path is required");
    }
    return resolve(path);
}

function canonicalPath(path: string): string {
    const resolved = normalizeFsPath(path);
    try {
        return realpathSync.native(resolved);
    } catch (err) {
        const code = (err as NodeJS.ErrnoException).code;
        if (code === "ENOENT") return resolved;
        throw new DocumentServiceError("IoError", `cannot resolve path: ${resolved}`, { code });
    }
}

function realPathIdentity(path: string): string | null {
    try {
        const st = lstatSync(path);
        const dev = String(st.dev ?? 0);
        const ino = String(st.ino ?? 0);
        if (ino !== "0" && ino !== "") return `inode:${dev}:${ino}`;
        return `path:${canonicalPath(path)}`;
    } catch (err) {
        const code = (err as NodeJS.ErrnoException).code;
        if (code === "ENOENT") return null;
        throw new DocumentServiceError("IoError", `cannot stat path: ${path}`, { code });
    }
}

function sameIdentity(a: string | null, b: string | null): boolean {
    return a !== null && b !== null && a === b;
}

function readBytes(path: string): Uint8Array {
    try {
        return readFileSync(path);
    } catch (err) {
        const code = (err as NodeJS.ErrnoException).code;
        if (code === "ENOENT") throw new DocumentServiceError("NotFound", `file not found: ${path}`);
        throw new DocumentServiceError("IoError", `cannot read file: ${path}`, { code });
    }
}

function maybeReadBytes(path: string): Uint8Array | null {
    try {
        return readFileSync(path);
    } catch (err) {
        const code = (err as NodeJS.ErrnoException).code;
        if (code === "ENOENT") return null;
        throw new DocumentServiceError("IoError", `cannot read file: ${path}`, { code });
    }
}

function atomicWriteBytes(targetPath: string, bytes: Uint8Array, beforeCommit?: (tempPath: string, targetPath: string) => void | Promise<void>): void {
    const dir = dirname(targetPath);
    mkdirSync(dir, { recursive: true });
    const tmp = join(dir, `.tmp-${randomUUID()}-${process.pid}`);
    try {
        writeFileSync(tmp, bytes);
        const fd = openSync(tmp, "r");
        try { /* flush handle closed */ } finally { closeSync(fd); }
        // Hook for tests: can simulate failure after temp write and before rename.
        // (caller passes async hook; this function is async in that case via wrapper)
        if (beforeCommit) {
            const r = beforeCommit(tmp, targetPath);
            if (r && typeof (r as Promise<void>).then === "function") {
                throw new DocumentServiceError("InvalidInput", "async beforeCommit must be used with atomicWriteBytesAsync");
            }
        }
        renameSync(tmp, targetPath);
    } catch (err) {
        try { rmSync(tmp, { force: true }); } catch { /* ignore */ }
        if (err instanceof DocumentServiceError) throw err;
        throw new DocumentServiceError("IoError", `atomic write failed: ${targetPath}`, { cause: String(err) });
    }
}

async function atomicWriteBytesAsync(targetPath: string, bytes: Uint8Array, beforeCommit?: (tempPath: string, targetPath: string) => void | Promise<void>): Promise<void> {
    const dir = dirname(targetPath);
    mkdirSync(dir, { recursive: true });
    const tmp = join(dir, `.tmp-${randomUUID()}-${process.pid}`);
    try {
        writeFileSync(tmp, bytes);
        const fd = openSync(tmp, "r");
        try {
            try { fsyncSync(fd); } catch (err) {
                const code = (err as NodeJS.ErrnoException).code;
                // Some Windows/filesystem modes disallow fsync on read-only handle; best effort.
                if (code !== "EPERM" && code !== "EINVAL" && code !== "ENOTSUP") throw err;
            }
        } finally { closeSync(fd); }
        if (beforeCommit) await beforeCommit(tmp, targetPath);
        renameSync(tmp, targetPath);
    } catch (err) {
        try { rmSync(tmp, { force: true }); } catch { /* ignore */ }
        if (err instanceof DocumentServiceError) throw err;
        if (err instanceof Error) throw err;
        throw new DocumentServiceError("IoError", `atomic write failed: ${targetPath}`, { cause: String(err) });
    }
}

function ensureNotSymlink(path: string): void {
    try {
        const st = lstatSync(path);
        if (st.isSymbolicLink()) throw new DocumentServiceError("TargetIdentityConflict", "target path is a symlink");
    } catch (err) {
        if (err instanceof DocumentServiceError) throw err;
        const code = (err as NodeJS.ErrnoException).code;
        if (code === "ENOENT") return;
        throw new DocumentServiceError("IoError", `cannot stat path: ${path}`, { code });
    }
}

function parsePathOwnership(owned: Map<string, string>, docId: string, path: string): void {
    const key = ownershipKey(path);
    const existing = owned.get(key);
    if (existing && existing !== docId) {
        throw new DocumentServiceError("PathOwnershipConflict", "another document already owns this path", { path, existingDocumentId: existing, documentId: docId });
    }
    owned.set(key, docId);
}

export function ownershipKey(path: string): string {
    const canonical = canonicalPath(normalizeFsPath(path));
    const n = canonical.replace(/\\/gu, "/");
    return process.platform === "win32" ? n.toLowerCase() : n;
}

function makeRecord(input: {
    projectId: string; worktreeId: string; rootRevision: number; path: string;
    bytes: Uint8Array; bufferId?: string; bufferRevision?: number; bindingRevision?: number;
    bindingState?: "bound" | "deleted"; preferredEncoding?: DocumentByteFormat["encoding"];
    realPathIdentity?: string | null;
}): DocumentRecord {
    const bytes = input.bytes;
    const decoded = detectAndDecode(bytes, input.preferredEncoding);
    const text = isBinaryDecode(decoded) ? undefined : decoded.text;
    const format = byteFormatFor(bytes, decoded, text);
    const contentHash = isBinaryDecode(decoded) ? format.rawByteHash : sha256(text ?? "");
    return {
        projectId: input.projectId,
        worktreeId: input.worktreeId,
        rootRevision: input.rootRevision,
        path: normalizeFsPath(input.path),
        diskHash: format.rawByteHash,
        bufferId: input.bufferId ?? randomUUID(),
        bufferRevision: input.bufferRevision ?? 1,
        bindingRevision: input.bindingRevision ?? 1,
        bindingState: input.bindingState ?? "bound",
        dirty: false,
        contentHash,
        byteFormat: format,
        text,
        bytes: new Uint8Array(bytes),
        realPathIdentity: input.realPathIdentity === undefined ? realPathIdentity(input.path) : input.realPathIdentity,
    };
}

function cloneRecord(record: DocumentRecord): DocumentRecord {
    return {
        ...record,
        byteFormat: { ...record.byteFormat },
        bytes: new Uint8Array(record.bytes),
    };
}

/**
 * In-memory document binding tracker. Owns path ownership/identity conflict checks
 * for open documents within one workspace-service process scope.
 */
export class DocumentService {
    readonly #records = new Map<string, DocumentRecord>();
    readonly #pathOwners = new Map<string, string>();

    open(input: OpenDocumentInput): DocumentRecord {
        const path = normalizeFsPath(input.path);
        ensureNotSymlink(path);
        const bytes = readBytes(path);
        const record = makeRecord({
            projectId: input.projectId,
            worktreeId: input.worktreeId,
            rootRevision: input.rootRevision,
            path,
            bytes,
            preferredEncoding: input.encoding,
        });
        this.#claimPath(record.bufferId, path, record.realPathIdentity);
        this.#records.set(record.bufferId, cloneRecord(record));
        return cloneRecord(record);
    }

    get(bufferId: string): DocumentRecord | undefined {
        const record = this.#records.get(bufferId);
        return record ? cloneRecord(record) : undefined;
    }

    /** Mark a snapshot dirty after an in-memory edit (no disk write). */
    applyTextEdit(snapshot: DocumentRecord, nextText: string): DocumentRecord {
        const current = this.#requireTracked(snapshot);
        if (isBinaryRecord(current)) {
            throw new DocumentServiceError("BinaryTextEdit", "binary files cannot be text-edited");
        }
        const format = current.byteFormat;
        const decoded = { binary: false as const, text: current.text ?? "", encoding: format.encoding, bom: format.bom, encodingSource: format.encodingSource, format };
        // Preserve line endings by normalizing edited text to original convention.
        let normalized = nextText;
        if (format.newline !== "mixed") {
            normalized = normalizeNewlines(nextText, format.newline);
        }
        // preserve final newline default? if original had final newline and editor removed? that's an edit.
        const bytes = encodeText(normalized, format);
        const textInfo = analyzeText(normalized);
        const next: DocumentRecord = {
            ...current,
            text: normalized,
            bytes,
            dirty: bytesNotEqual(bytes, readCurrentBoundBytesOrSnapshot(current)),
            bufferRevision: current.bufferRevision + 1,
            contentHash: sha256(normalized),
            byteFormat: {
                ...format,
                newline: textInfo.newline === "none" ? format.newline : textInfo.newline,
                finalNewline: textInfo.finalNewline,
                rawByteHash: sha256(bytes),
            },
        };
        // dirty is true when bytes differ from disk baseline bytes
        nextDirtyFix(next);
        this.#records.set(next.bufferId, cloneRecord(next));
        return cloneRecord(next);
    }

    async save(input: SaveDocumentInput): Promise<DocumentRecord> {
        this.#requireTracked(input.snapshot);
        const current = this.#records.get(input.snapshot.bufferId)!;
        // Use tracked binding/path identity but allow saving caller-provided buffer bytes/text
        // (caller may have edited outside applyTextEdit). Binding/buffer revision checks already done.
        const base: DocumentRecord = { ...current, ...input.snapshot, bytes: new Uint8Array(input.snapshot.bytes), byteFormat: { ...input.snapshot.byteFormat } };
        if (base.bindingState === "deleted") {
            throw new DocumentServiceError("DocumentDeleted", "deleted document cannot be saved to its old path", {
                path: base.path,
                bufferId: base.bufferId,
            });
        }

        const onDisk = maybeReadBytes(base.path);
        const onDiskHash = onDisk ? sha256(onDisk) : null;
        if (onDiskHash !== base.diskHash) {
            if (!input.force) {
                throw new DocumentServiceError("StaleConflict", "on-disk bytes diverged from opened snapshot", {
                    path: base.path,
                    expectedDiskHash: base.diskHash,
                    actualDiskHash: onDiskHash,
                });
            }
        }

        const output = this.#computeSaveBytes(current, input.text);
        // Unchanged save: byte-identical no-op (disk already has these bytes).
        if (output.format.rawByteHash === onDiskHash) {
            const unchanged: DocumentRecord = { ...current, text: output.text, bytes: new Uint8Array(output.bytes), contentHash: output.contentHash, byteFormat: output.format, diskHash: onDiskHash, dirty: false };
            this.#records.set(unchanged.bufferId, cloneRecord(unchanged));
            return cloneRecord(unchanged);
        }

        ensureNotSymlink(base.path);
        if (onDisk === null && base.diskHash !== null && !input.force) {
            throw new DocumentServiceError("StaleConflict", "on-disk file missing or replaced since open", {
                path: base.path,
                expectedDiskHash: base.diskHash,
                actualDiskHash: null,
            });
        }

        await atomicWriteBytesAsync(base.path, output.bytes, input.beforeCommit);
        const post = readBytes(base.path);
        const postHash = sha256(post);
        if (postHash !== output.format.rawByteHash) {
            throw new DocumentServiceError("DigestMismatch", "post-write digest verification failed", {
                path: base.path,
                expected: output.format.rawByteHash,
                actual: postHash,
            });
        }
        const identity = realPathIdentity(base.path);

        const saved: DocumentRecord = {
            ...current,
            text: output.text,
            bytes: new Uint8Array(output.bytes),
            dirty: false,
            bufferRevision: (input.text !== undefined && output.bytesChanged) ? base.bufferRevision + 1 : base.bufferRevision,
            diskHash: postHash,
            contentHash: output.contentHash,
            byteFormat: output.format,
            realPathIdentity: identity ?? base.realPathIdentity,
        };
        this.#records.set(saved.bufferId, cloneRecord(saved));
        this.#claimPath(saved.bufferId, saved.path, saved.realPathIdentity);
        return cloneRecord(saved);
    }

    async saveAs(input: SaveAsInput): Promise<DocumentRecord> {
        const current = this.#requireTracked(input.snapshot);
        const targetPath = normalizeFsPath(input.targetPath);
        ensureNotSymlink(targetPath);

        const expected = input.expectedExistingTarget;
        if (expected !== undefined && (
            typeof expected !== "object" || expected === null ||
            typeof expected.sha256 !== "string" || !/^[a-f0-9]{64}$/u.test(expected.sha256) ||
            !Number.isSafeInteger(expected.byteLength) || expected.byteLength < 0
        )) {
            throw new DocumentServiceError("InvalidInput", "expectedExistingTarget requires a lowercase sha256 and byteLength");
        }
        const targetBytes = maybeReadBytes(targetPath);
        const targetExisted = targetBytes !== null;
        const owner = this.#pathOwners.get(ownershipKey(targetPath));
        if (targetBytes !== null) {
            if (!expected) {
                throw new DocumentServiceError("TargetExists", "save target already exists", { targetPath });
            }
            if (owner && owner !== current.bufferId) {
                throw new DocumentServiceError("PathOwnershipConflict", "target path is owned by another open document", { targetPath, owner });
            }
            const actualSha256 = sha256(targetBytes);
            if (actualSha256 !== expected.sha256 || targetBytes.byteLength !== expected.byteLength) {
                throw new DocumentServiceError("TargetIdentityConflict", "existing save target does not match the validated digest and size", {
                    targetPath,
                    expected: { sha256: expected.sha256, byteLength: expected.byteLength },
                    actual: { sha256: actualSha256, byteLength: targetBytes.byteLength },
                });
            }
        } else {
            if (expected) {
                throw new DocumentServiceError("TargetIdentityConflict", "expected existing save target is now absent", { targetPath });
            }
            // target absent: also ensure no other tracked doc claims the path
            if (owner && owner !== current.bufferId) {
                throw new DocumentServiceError("PathOwnershipConflict", "target path is owned by another open document", { targetPath, owner });
            }
        }

        const output = this.#computeSaveBytes(current, input.text);
        await atomicWriteBytesAsync(targetPath, output.bytes, async (tempPath, commitPath) => {
            if (input.beforeCommit) await input.beforeCommit(tempPath, commitPath);
            ensureNotSymlink(commitPath);
            let currentBytes: Uint8Array | null;
            try {
                currentBytes = maybeReadBytes(commitPath);
            } catch (error) {
                throw new DocumentServiceError("TargetIdentityConflict", "saveAs target changed before commit", {
                    targetPath: commitPath, cause: String(error),
                });
            }
            if (targetExisted) {
                if (currentBytes === null) {
                    throw new DocumentServiceError("TargetIdentityConflict", "saveAs target disappeared before commit", { targetPath: commitPath });
                }
                const currentSha256 = sha256(currentBytes);
                if (currentSha256 !== expected!.sha256 || currentBytes.byteLength !== expected!.byteLength) {
                    throw new DocumentServiceError("TargetIdentityConflict", "saveAs target changed before commit", {
                        targetPath: commitPath,
                        expected: { sha256: expected!.sha256, byteLength: expected!.byteLength },
                        actual: { sha256: currentSha256, byteLength: currentBytes.byteLength },
                    });
                }
            } else if (currentBytes !== null) {
                throw new DocumentServiceError("TargetIdentityConflict", "saveAs target appeared before commit", { targetPath: commitPath });
            }
        });
        const post = readBytes(targetPath);
        const postHash = sha256(post);
        if (postHash !== output.format.rawByteHash) {
            throw new DocumentServiceError("DigestMismatch", "post-write digest verification failed", { path: targetPath, expected: output.format.rawByteHash, actual: postHash });
        }
        const actualIdentity = realPathIdentity(targetPath);

        const saved: DocumentRecord = {
            ...current,
            path: targetPath,
            bindingState: "bound",
            bindingRevision: current.bindingRevision + 1,
            bufferRevision: input.text !== undefined && !bytesEqual(output.bytes, current.bytes) ? current.bufferRevision + 1 : current.bufferRevision,
            text: output.text,
            bytes: new Uint8Array(output.bytes),
            dirty: false,
            diskHash: postHash,
            contentHash: output.contentHash,
            byteFormat: output.format,
            realPathIdentity: actualIdentity,
        };
        // Move ownership from old path to new path when same doc.
        this.#releasePath(current.bufferId, current.path);
        this.#claimPath(saved.bufferId, saved.path, saved.realPathIdentity);
        this.#records.set(saved.bufferId, cloneRecord(saved));
        return cloneRecord(saved);
    }

    /**
     * Rebind/track an external rename (including case-only rename) without creating a new document.
     * Verifies target exists and refers to same identity when available.
     */
    rebindRename(input: RenameBindingInput): DocumentRecord {
        const current = this.#requireTracked(input.snapshot);
        const nextPath = normalizeFsPath(input.nextPath);
        ensureNotSymlink(nextPath);
        const nextBytes = maybeReadBytes(nextPath);
        if (nextBytes === null) {
            throw new DocumentServiceError("NotFound", "rename target does not exist", { nextPath });
        }
        const owner = this.#pathOwners.get(ownershipKey(nextPath));
        if (owner && owner !== current.bufferId) {
            throw new DocumentServiceError("PathOwnershipConflict", "target path is owned by another open document", { nextPath, owner });
        }
        const nextIdentity = input.observedRealPathIdentity ?? realPathIdentity(nextPath);
        const nextHash = sha256(nextBytes);

        // Same file identity or same bytes required to keep lineage safely.
        const samePath = ownershipKey(current.path) === ownershipKey(nextPath);
        const identityOk = sameIdentity(current.realPathIdentity, nextIdentity ?? null);
        const bytesOk = nextHash === current.diskHash || nextHash === current.byteFormat.rawByteHash;
        if (!samePath && !identityOk && !bytesOk) {
            throw new DocumentServiceError("TargetIdentityConflict", "rename target is not the same document", {
                from: current.path,
                to: nextPath,
                expectedIdentity: current.realPathIdentity,
                actualIdentity: nextIdentity,
            });
        }

        this.#releasePath(current.bufferId, current.path);
        this.#claimPath(current.bufferId, nextPath, nextIdentity ?? null);
        const rebound: DocumentRecord = {
            ...current,
            path: nextPath,
            bindingState: "bound",
            bindingRevision: current.bindingRevision + 1,
            realPathIdentity: nextIdentity ?? current.realPathIdentity,
            diskHash: nextHash,
            // keep buffer content/revision/bytes as-is (lineage preserved)
        };
        this.#records.set(rebound.bufferId, cloneRecord(rebound));
        return cloneRecord(rebound);
    }

    markDeleted(snapshot: DocumentRecord, previousPath = snapshot.path): DocumentRecord {
        const current = this.#requireTracked(snapshot);
        this.#releasePath(current.bufferId, current.path);
        const deleted: DocumentRecord = {
            ...current,
            path: normalizeFsPath(previousPath),
            bindingState: "deleted",
            bindingRevision: current.bindingRevision + 1,
        };
        this.#records.set(deleted.bufferId, cloneRecord(deleted));
        return cloneRecord(deleted);
    }

    exportState(snapshot: DocumentRecord): PersistedDocumentState {
        const current = this.#requireTracked(snapshot);
        return {
            schemaVersion: 1,
            documentId: current.bufferId,
            projectId: current.projectId,
            worktreeId: current.worktreeId,
            rootRevision: current.rootRevision,
            path: current.path,
            bindingState: current.bindingState,
            bindingRevision: current.bindingRevision,
            bufferRevision: current.bufferRevision,
            diskHash: current.diskHash,
            contentHash: current.contentHash,
            rawByteHash: current.byteFormat.rawByteHash,
            byteLength: current.bytes.byteLength,
            byteFormat: { ...current.byteFormat },
            realPathIdentity: current.realPathIdentity,
            bytesBase64: Buffer.from(current.bytes).toString("base64"),
        };
    }

    reopenPersisted(state: PersistedDocumentState): DocumentRecord {
        if (state.schemaVersion !== 1) throw new DocumentServiceError("InvalidInput", "unsupported persisted document schema");
        const bytes = new Uint8Array(Buffer.from(state.bytesBase64, "base64"));
        const rawHash = sha256(bytes);
        if (rawHash !== state.rawByteHash || bytes.byteLength !== state.byteLength) {
            throw new DocumentServiceError("DigestMismatch", "persisted bytes do not match metadata");
        }
        const decoded = detectAndDecode(bytes, state.byteFormat.encoding);
        const text = isBinaryDecode(decoded) ? undefined : decoded.text;
        const format: DocumentByteFormat = { ...state.byteFormat, rawByteHash: rawHash, codecVersion: CODEC_VERSION };
        const contentHash = isBinaryDecode(decoded) ? rawHash : sha256(text ?? "");
        const record: DocumentRecord = {
            projectId: state.projectId,
            worktreeId: state.worktreeId,
            rootRevision: state.rootRevision,
            path: normalizeFsPath(state.path),
            diskHash: state.diskHash,
            bufferId: state.documentId,
            bufferRevision: state.bufferRevision,
            bindingRevision: state.bindingRevision,
            bindingState: state.bindingState,
            dirty: state.bindingState === "deleted" ? true : state.diskHash !== rawHash,
            contentHash,
            byteFormat: format,
            text,
            bytes,
            realPathIdentity: state.realPathIdentity,
        };
        if (record.bindingState === "bound") {
            this.#claimPath(record.bufferId, record.path, record.realPathIdentity);
        }
        this.#records.set(record.bufferId, cloneRecord(record));
        return cloneRecord(record);
    }

    #requireTracked(snapshot: DocumentRecord): DocumentRecord {
        const current = this.#records.get(snapshot.bufferId);
        if (!current) {
            throw new DocumentServiceError("InvalidInput", "snapshot is not tracked by this DocumentService", { bufferId: snapshot.bufferId });
        }
        if (current.bindingRevision !== snapshot.bindingRevision) {
            throw new DocumentServiceError("BindingStale", "document binding revision is stale", {
                bufferId: snapshot.bufferId,
                expected: current.bindingRevision,
                actual: snapshot.bindingRevision,
            });
        }
        if (current.bufferRevision !== snapshot.bufferRevision) {
            throw new DocumentServiceError("StaleConflict", "buffer revision is stale", {
                bufferId: snapshot.bufferId,
                expected: current.bufferRevision,
                actual: snapshot.bufferRevision,
            });
        }
        return cloneRecord(snapshot);
    }

    #computeSaveBytes(current: DocumentRecord, text: string | undefined): { bytes: Uint8Array; text?: string; contentHash: string; format: DocumentByteFormat; bytesChanged: boolean } {
        if (text === undefined) {
            // byte round-trip (binary or unchanged text bytes)
            const bytes = new Uint8Array(current.bytes);
            return {
                bytes,
                text: current.text,
                contentHash: current.contentHash,
                format: { ...current.byteFormat, rawByteHash: sha256(bytes) },
                bytesChanged: false,
            };
        }
        if (isBinaryRecord(current)) {
            throw new DocumentServiceError("BinaryTextEdit", "binary files cannot be text-edited");
        }
        // Unchanged text edit: keep exact original bytes.
        if (text === (current.text ?? "")) {
            const bytes = new Uint8Array(current.bytes);
            return { bytes, text: current.text, contentHash: current.contentHash, format: { ...current.byteFormat, rawByteHash: sha256(bytes) }, bytesChanged: false };
        }

        // Apply edit while preserving encoding/BOM/newline convention.
        let normalized = text;
        if (current.byteFormat.newline !== "mixed") normalized = normalizeNewlines(text, current.byteFormat.newline);
        const bytes = encodeText(normalized, { encoding: current.byteFormat.encoding, bom: current.byteFormat.bom });
        const info = analyzeText(normalized);
        const format: DocumentByteFormat = {
            ...current.byteFormat,
            newline: info.newline === "none" ? current.byteFormat.newline : info.newline,
            finalNewline: info.finalNewline,
            rawByteHash: sha256(bytes),
            codecVersion: CODEC_VERSION,
        };
        return { bytes, text: normalized, contentHash: sha256(normalized), format, bytesChanged: !bytesEqual(bytes, current.bytes) };
    }

    #claimPath(documentId: string, path: string, identity: string | null): void {
        const key = ownershipKey(path);
        const existing = this.#pathOwners.get(key);
        if (existing && existing !== documentId) {
            throw new DocumentServiceError("PathOwnershipConflict", "another document already owns this path", { path, existingDocumentId: existing, documentId });
        }
        // Also check identity conflicts: same identity already owned by different doc id under a different path key.
        for (const [otherKey, otherId] of this.#pathOwners.entries()) {
            if (otherId === documentId || otherKey === key) continue;
            const other = this.#records.get(otherId);
            if (!other) continue;
            if (identity && sameIdentity(identity, other.realPathIdentity)) {
                // case-only rename of same doc is fine (same id); different doc claiming same identity is conflict.
                throw new DocumentServiceError("TargetIdentityConflict", "another document already owns this file identity", {
                    path,
                    identity,
                    existingDocumentId: otherId,
                    existingPath: other.path,
                });
            }
        }
        this.#pathOwners.set(key, documentId);
    }

    #releasePath(documentId: string, path: string): void {
        const key = ownershipKey(path);
        if (this.#pathOwners.get(key) === documentId) this.#pathOwners.delete(key);
    }
}

function bytesEqual(a: Uint8Array, b: Uint8Array): boolean {
    if (a.byteLength !== b.byteLength) return false;
    for (let i = 0; i < a.byteLength; i += 1) if (a[i] !== b[i]) return false;
    return true;
}

function bytesNotEqual(a: Uint8Array, b: Uint8Array): boolean {
    return !bytesEqual(a, b);
}

function isBinaryRecord(record: DocumentRecord): boolean {
    // Binary decode is represented as undefined text and utf8/none/no-newline metadata from binary path.
    return record.text === undefined;
}

function readCurrentBoundBytesOrSnapshot(record: DocumentRecord): Uint8Array {
    if (record.bindingState === "deleted") return record.bytes;
    const disk = maybeReadBytes(record.path);
    return disk ?? record.bytes;
}

function nextDirtyFix(record: DocumentRecord): void {
    // no-op placeholder: dirty set by caller; keep record mutable internal only.
    void record;
}
