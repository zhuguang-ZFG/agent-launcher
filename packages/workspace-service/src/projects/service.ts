import { createHash, randomUUID } from "node:crypto";
import {
    closeSync, copyFileSync, existsSync, lstatSync, mkdirSync, openSync, readdirSync, readFileSync,
    realpathSync, renameSync, rmSync, statSync, writeFileSync,
} from "node:fs";
import { basename, dirname, join, relative, resolve } from "node:path";
import type {
    ImportProjectInput, ProjectFileRecord, ProjectGitBinding, ProjectRecord,
    ProjectServiceOptions, ProjectSnapshot, ProjectStoreState, RelinkProjectInput,
} from "./types.ts";
import { ProjectServiceError } from "./types.ts";

const SCHEMA_VERSION = 1 as const;
const DEFAULT_MAX_FILES = 10_000;
const DEFAULT_MAX_TOTAL_BYTES = 64 * 1024 * 1024;
const DEFAULT_MAX_FILE_BYTES = 8 * 1024 * 1024;
const DEFAULT_EXCLUDES = [".git", "node_modules", ".DS_Store", "Thumbs.db"];
const STORE_FILE = "projects.json";

function sha256Bytes(bytes: Uint8Array | string): string {
    return createHash("sha256").update(bytes).digest("hex");
}

function sha256File(path: string): string {
    return createHash("sha256").update(readFileSync(path)).digest("hex");
}

function assertSafeSegment(name: string): void {
    if (!name || name === "." || name === "..") throw new ProjectServiceError("InvalidInput", "invalid path segment");
    if (name.includes("/") || name.includes("\\")) throw new ProjectServiceError("InvalidInput", "path segment contains separator");
    if (/[\x00-\x1f<>:"|?*]/u.test(name)) throw new ProjectServiceError("InvalidInput", "path segment contains invalid characters");
    if (/^(con|prn|aux|nul|com[1-9]|lpt[1-9])(\.|$)/iu.test(name)) {
        throw new ProjectServiceError("InvalidInput", "path segment is a reserved device name");
    }
    if (name.endsWith(" ") || name.endsWith(".")) throw new ProjectServiceError("InvalidInput", "path segment has trailing space or dot");
}

function normalizeRelativePath(file: string): string {
    if (typeof file !== "string" || file.length === 0 || file.length > 1024) {
        throw new ProjectServiceError("InvalidInput", "invalid relative path");
    }
    const normalized = file.replace(/\\/gu, "/").normalize("NFC");
    if (normalized.startsWith("/") || /^[A-Za-z]:/u.test(normalized)) {
        throw new ProjectServiceError("InvalidInput", "absolute path is not allowed");
    }
    const parts = normalized.split("/");
    if (parts.some(p => p.length === 0)) throw new ProjectServiceError("InvalidInput", "empty path segment");
    for (const part of parts) assertSafeSegment(part);
    return parts.join("/");
}

function isExcluded(relPath: string, excludes: Set<string>): boolean {
    const parts = relPath.split("/");
    return parts.some(part => excludes.has(part));
}

function canonicalRealPath(path: string): string {
    const resolved = resolve(path);
    const real = realpathSync.native(resolved);
    return real.replace(/^[A-Za-z]:/u, m => m.toUpperCase());
}

function canonicalizeLike(value: unknown): string {
    if (value === null || typeof value !== "object") return JSON.stringify(value);
    if (Array.isArray(value)) return `[${value.map(canonicalizeLike).join(",")}]`;
    const obj = value as Record<string, unknown>;
    const keys = Object.keys(obj).sort();
    return `{${keys.map(k => JSON.stringify(k) + ":" + canonicalizeLike(obj[k])).join(",")}}`;
}

function realPathIdentity(absPath: string): string {
    const canonical = canonicalRealPath(absPath);
    const st = lstatSync(canonical);
    const dev = String(st.dev ?? 0);
    const ino = String(st.ino ?? 0);
    // Prefer volume+inode identity (stable across same-volume rename). Fall back to canonical path when inode is unavailable.
    const key = (ino !== "0" && ino !== "")
        ? { kind: "inode", dev, ino }
        : { kind: "path", canonical };
    return sha256Bytes(canonicalizeLike(key));
}

function normalizePathString(p: string): string {
    const n = resolve(p).replace(/\\/gu, "/").replace(/^[A-Za-z]:/u, m => m.toUpperCase());
    return process.platform === "win32" ? n.toLowerCase() : n;
}

function canonicalRealPathOrResolve(path: string): string {
    try { return canonicalRealPath(path); } catch { return normalizePathString(path); }
}

function samePath(a: string, b: string): boolean {
    const na = canonicalRealPathOrResolve(a).replace(/\\/gu, "/");
    const nb = canonicalRealPathOrResolve(b).replace(/\\/gu, "/");
    return process.platform === "win32" ? na.toLowerCase() === nb.toLowerCase() : na === nb;
}

function ensureDir(path: string): void {
    mkdirSync(path, { recursive: true });
}

function atomicWriteJson(filePath: string, data: unknown): void {
    const dir = dirname(filePath);
    ensureDir(dir);
    const tmp = join(dir, `.${basename(filePath)}.tmp-${process.pid}-${randomUUID()}`);
    const payload = JSON.stringify(data, null, 2) + "\n";
    try {
        writeFileSync(tmp, payload, "utf8");
        const fd = openSync(tmp, "r");
        try { /* ensure handle closed */ } finally { closeSync(fd); }
        renameSync(tmp, filePath);
    } catch (err) {
        try { rmSync(tmp, { force: true }); } catch { /* ignore */ }
        throw new ProjectServiceError("AtomicWriteFailed", `failed to atomically write ${filePath}: ${String(err)}`);
    }
}

function readJsonFile<T>(filePath: string): T | undefined {
    if (!existsSync(filePath)) return undefined;
    return JSON.parse(readFileSync(filePath, "utf8")) as T;
}

function validateSourceRoot(sourceRoot: string): string {
    if (typeof sourceRoot !== "string" || sourceRoot.trim().length === 0) {
        throw new ProjectServiceError("InvalidInput", "sourceRoot is required");
    }
    const resolved = resolve(sourceRoot);
    let st;
    try { st = lstatSync(resolved); } catch {
        throw new ProjectServiceError("SourceNotFound", `source root not found: ${resolved}`);
    }
    if (st.isSymbolicLink()) {
        // resolve symlink then require directory; reject symlinked root to avoid escape surprises
        const real = canonicalRealPath(resolved);
        const rst = lstatSync(real);
        if (!rst.isDirectory()) throw new ProjectServiceError("SourceNotDirectory", `source root is not a directory: ${resolved}`);
        return real;
    }
    if (!st.isDirectory()) {
        throw new ProjectServiceError("SourceNotDirectory", `source root is not a directory: ${resolved}`);
    }
    const real = canonicalRealPath(resolved);
    const realSt = lstatSync(real);
    if (!realSt.isDirectory()) throw new ProjectServiceError("SourceNotDirectory", `source root real path is not a directory: ${real}`);
    return real;
}

function validateGitBinding(binding: ProjectGitBinding | null | undefined): ProjectGitBinding | null {
    if (binding === undefined || binding === null) return null;
    if (typeof binding !== "object") throw new ProjectServiceError("InvalidInput", "gitBinding must be an object");
    const worktreePath = resolve(String(binding.worktreePath ?? ""));
    if (!worktreePath) throw new ProjectServiceError("InvalidInput", "gitBinding.worktreePath is required");
    const branch = binding.branch === null || binding.branch === undefined ? null : String(binding.branch);
    const head = binding.head === null || binding.head === undefined ? null : String(binding.head);
    if (head !== null && !/^[0-9a-f]{7,64}$/iu.test(head)) {
        throw new ProjectServiceError("InvalidInput", "gitBinding.head must be a hex commit id");
    }
    return {
        worktreePath,
        branch,
        head,
        isDetached: Boolean(binding.isDetached),
        ...(binding.gitCommonDir ? { gitCommonDir: resolve(String(binding.gitCommonDir)) } : {}),
    };
}

function collectFiles(root: string, excludes: Set<string>, maxFiles: number, maxTotalBytes: number, maxFileBytes: number): ProjectSnapshot {
    const files: ProjectFileRecord[] = [];
    const excluded: string[] = [];
    const overflow: string[] = [];
    let totalBytes = 0;

    const walk = (absDir: string): void => {
        if (overflow.length > 0) return;
        const entries = readdirSync(absDir, { withFileTypes: true }).sort((a, b) => a.name.localeCompare(b.name));
        for (const entry of entries) {
            if (overflow.length > 0) return;
            const abs = join(absDir, entry.name);
            const rel = normalizeRelativePath(relative(root, abs).replace(/\\/gu, "/"));
            if (isExcluded(rel, excludes)) { excluded.push(rel); continue; }
            const lst = lstatSync(abs);
            if (lst.isSymbolicLink()) { excluded.push(rel + " (symlink)"); continue; }
            if (lst.isDirectory()) { walk(abs); continue; }
            if (!lst.isFile()) { excluded.push(rel + " (non-file)"); continue; }
            const size = lst.size;
            if (size > maxFileBytes) { overflow.push(`${rel} (file exceeds maxFileBytes ${maxFileBytes})`); return; }
            if (files.length + 1 > maxFiles) { overflow.push(`file count exceeds maxFiles ${maxFiles}`); return; }
            totalBytes += size;
            if (totalBytes > maxTotalBytes) { overflow.push(`${rel} (total exceeds maxTotalBytes ${maxTotalBytes})`); return; }
            files.push({ path: rel, size, sha256: sha256File(abs), readonly: (lst.mode & 0o222) === 0 });
        }
    };

    walk(root);
    files.sort((a, b) => a.path < b.path ? -1 : a.path > b.path ? 1 : 0);
    return { files, totalFiles: files.length, totalBytes, excluded: excluded.sort(), overflow };
}

function snapshotDigest(snapshot: ProjectSnapshot): string {
    return sha256Bytes(canonicalizeLike({
        files: snapshot.files.map(f => ({ path: f.path, size: f.size, sha256: f.sha256, readonly: f.readonly })),
        totalFiles: snapshot.totalFiles,
        totalBytes: snapshot.totalBytes,
        excluded: snapshot.excluded,
        overflow: snapshot.overflow,
    }));
}

function copySnapshotFiles(sourceRoot: string, destRoot: string, files: ProjectFileRecord[]): void {
    for (const file of files) {
        const src = join(sourceRoot, ...file.path.split("/"));
        const dst = join(destRoot, ...file.path.split("/"));
        ensureDir(dirname(dst));
        copyFileSync(src, dst);
        const copiedDigest = sha256File(dst);
        const copiedSize = statSync(dst).size;
        if (copiedDigest !== file.sha256 || copiedSize !== file.size) {
            throw new ProjectServiceError("AtomicWriteFailed", `byte fidelity verification failed for ${file.path}`, {
                expected: { sha256: file.sha256, size: file.size },
                actual: { sha256: copiedDigest, size: copiedSize },
            });
        }
    }
}

function loadStore(storePath: string): ProjectStoreState {
    const data = readJsonFile<ProjectStoreState>(storePath);
    if (!data) return { schemaVersion: SCHEMA_VERSION, projects: [] };
    if (data.schemaVersion !== SCHEMA_VERSION || !Array.isArray(data.projects)) {
        throw new ProjectServiceError("InvalidInput", "unsupported or corrupt project store");
    }
    return data;
}

function saveStore(storePath: string, state: ProjectStoreState): void {
    atomicWriteJson(storePath, state);
}

function projectManifestPath(projectDir: string): string { return join(projectDir, "manifest.json"); }
function projectSnapshotDir(projectDir: string): string { return join(projectDir, "snapshot"); }

export class ProjectService {
    readonly #dataRoot: string;
    readonly #storePath: string;
    readonly #projectsDir: string;
    readonly #now: () => string;

    constructor(options: ProjectServiceOptions) {
        if (!options || typeof options.dataRoot !== "string" || options.dataRoot.trim().length === 0) {
            throw new ProjectServiceError("InvalidInput", "dataRoot is required");
        }
        this.#dataRoot = resolve(options.dataRoot);
        this.#projectsDir = join(this.#dataRoot, "projects");
        this.#storePath = join(this.#dataRoot, STORE_FILE);
        this.#now = options.now ?? (() => new Date().toISOString());
        ensureDir(this.#dataRoot);
        ensureDir(this.#projectsDir);
    }

    get dataRoot(): string { return this.#dataRoot; }

    list(): ProjectRecord[] {
        return loadStore(this.#storePath).projects.map(p => structuredClone(p));
    }

    get(projectId: string): ProjectRecord {
        const project = loadStore(this.#storePath).projects.find(p => p.projectId === projectId);
        if (!project) throw new ProjectServiceError("ProjectNotFound", `project not found: ${projectId}`);
        return structuredClone(project);
    }

    importProject(input: ImportProjectInput): ProjectRecord {
        const sourceRoot = validateSourceRoot(input.sourceRoot);
        const identity = realPathIdentity(sourceRoot);
        const name = (input.name && input.name.trim()) ? input.name.trim() : basename(sourceRoot);
        const gitBinding = validateGitBinding(input.gitBinding);
        const excludeSet = new Set([...(input.exclude ?? []), ...DEFAULT_EXCLUDES]);
        const maxFiles = input.maxFiles ?? DEFAULT_MAX_FILES;
        const maxTotalBytes = input.maxTotalBytes ?? DEFAULT_MAX_TOTAL_BYTES;
        const maxFileBytes = input.maxFileBytes ?? DEFAULT_MAX_FILE_BYTES;
        for (const n of [maxFiles, maxTotalBytes, maxFileBytes]) {
            if (!Number.isInteger(n) || n <= 0) throw new ProjectServiceError("InvalidInput", "limits must be positive integers");
        }
        const snapshot = collectFiles(sourceRoot, excludeSet, maxFiles, maxTotalBytes, maxFileBytes);
        if (snapshot.overflow.length > 0) {
            throw new ProjectServiceError("SnapshotOverflow", "project snapshot exceeded bounds", {
                overflow: snapshot.overflow, totalFiles: snapshot.totalFiles, totalBytes: snapshot.totalBytes,
            });
        }
        const now = this.#now();
        const projectId = randomUUID();
        const record: ProjectRecord = {
            schemaVersion: SCHEMA_VERSION,
            projectId,
            name,
            sourceRoot,
            sourceRealPathIdentity: identity,
            importedAt: now,
            updatedAt: now,
            rootRevision: 1,
            snapshotDigest: snapshotDigest(snapshot),
            snapshot,
            gitBinding,
        };

        const projectDir = join(this.#projectsDir, projectId);
        const stagingDir = join(this.#projectsDir, `.staging-${projectId}-${randomUUID()}`);
        try {
            ensureDir(stagingDir);
            const stagingSnapshotDir = join(stagingDir, "snapshot");
            ensureDir(stagingSnapshotDir);
            copySnapshotFiles(sourceRoot, stagingSnapshotDir, snapshot.files);
            atomicWriteJson(join(stagingDir, "manifest.json"), record);
            renameSync(stagingDir, projectDir);
        } catch (err) {
            try { rmSync(stagingDir, { recursive: true, force: true }); } catch { /* ignore */ }
            if (err instanceof ProjectServiceError) throw err;
            throw new ProjectServiceError("AtomicWriteFailed", `import failed: ${String(err)}`);
        }

        try {
            const store = loadStore(this.#storePath);
            if (store.projects.some(p => p.sourceRealPathIdentity === identity)) {
                try { rmSync(projectDir, { recursive: true, force: true }); } catch { /* ignore */ }
                throw new ProjectServiceError("DuplicateProjectIdentity", "a project with the same source identity is already registered", { identity });
            }
            store.projects.push(record);
            saveStore(this.#storePath, store);
        } catch (err) {
            if (err instanceof ProjectServiceError) {
                if (err.code !== "DuplicateProjectIdentity") {
                    try { rmSync(projectDir, { recursive: true, force: true }); } catch { /* ignore */ }
                }
                throw err;
            }
            try { rmSync(projectDir, { recursive: true, force: true }); } catch { /* ignore */ }
            throw new ProjectServiceError("AtomicWriteFailed", `store update failed: ${String(err)}`);
        }
        return structuredClone(record);
    }

    relinkProject(input: RelinkProjectInput): ProjectRecord {
        if (!input || typeof input.projectId !== "string" || !input.projectId) {
            throw new ProjectServiceError("InvalidInput", "projectId is required");
        }
        const newRoot = validateSourceRoot(input.newSourceRoot);
        const newIdentity = realPathIdentity(newRoot);
        const store = loadStore(this.#storePath);
        const idx = store.projects.findIndex(p => p.projectId === input.projectId);
        if (idx < 0) throw new ProjectServiceError("ProjectNotFound", `project not found: ${input.projectId}`);
        const existing = store.projects[idx];

        // Same-path replaced directory is an identity mismatch (safety against silent takeover).
        if (samePath(existing.sourceRoot, newRoot) && existing.sourceRealPathIdentity !== newIdentity) {
            throw new ProjectServiceError("RebindIdentityMismatch", "source root path was replaced by a different directory identity", {
                projectId: existing.projectId,
                expectedIdentity: existing.sourceRealPathIdentity,
                actualIdentity: newIdentity,
            });
        }
        // Another project already owns the target identity.
        const conflict = store.projects.find(p => p.projectId !== existing.projectId && p.sourceRealPathIdentity === newIdentity);
        if (conflict) {
            throw new ProjectServiceError("RebindConflict", "another project already owns this source identity", {
                conflictProjectId: conflict.projectId,
            });
        }

        const now = this.#now();
        const updated: ProjectRecord = {
            ...existing,
            sourceRoot: newRoot,
            sourceRealPathIdentity: newIdentity, // explicit rebind updates identity anchor
            rootRevision: existing.rootRevision + 1,
            updatedAt: now,
        };

        const projectDir = join(this.#projectsDir, existing.projectId);
        const manifestPath = projectManifestPath(projectDir);
        const oldManifest = readJsonFile<ProjectRecord>(manifestPath);
        atomicWriteJson(manifestPath, updated);
        try {
            const nextStore: ProjectStoreState = { ...store, projects: store.projects.slice() };
            nextStore.projects[idx] = updated;
            saveStore(this.#storePath, nextStore);
        } catch (err) {
            try { if (oldManifest) atomicWriteJson(manifestPath, oldManifest); } catch { /* best-effort rollback */ }
            if (err instanceof ProjectServiceError) throw err;
            throw new ProjectServiceError("AtomicWriteFailed", `relink store update failed: ${String(err)}`);
        }
        return structuredClone(updated);
    }

    reopen(projectId: string): ProjectRecord {
        const record = this.get(projectId);
        const manifestPath = projectManifestPath(join(this.#projectsDir, projectId));
        const manifest = readJsonFile<ProjectRecord>(manifestPath);
        if (!manifest) throw new ProjectServiceError("ProjectNotFound", `project manifest missing for ${projectId}`);
        if (manifest.projectId !== record.projectId) throw new ProjectServiceError("InvalidInput", "project manifest id mismatch");
        return structuredClone(manifest);
    }

    verifySnapshot(projectId: string): { ok: true; checkedFiles: number } {
        const record = this.reopen(projectId);
        const snapshotDir = projectSnapshotDir(join(this.#projectsDir, projectId));
        if (!existsSync(snapshotDir)) throw new ProjectServiceError("InvalidInput", "snapshot directory missing");
        for (const file of record.snapshot.files) {
            const abs = join(snapshotDir, ...file.path.split("/"));
            const st = statSync(abs);
            if (st.size !== file.size) throw new ProjectServiceError("InvalidInput", `snapshot size mismatch for ${file.path}`);
            const digest = sha256File(abs);
            if (digest !== file.sha256) throw new ProjectServiceError("InvalidInput", `snapshot hash mismatch for ${file.path}`);
        }
        return { ok: true, checkedFiles: record.snapshot.files.length };
    }

    sourceStatus(projectId: string): { projectId: string; sourceRoot: string; exists: boolean; identityMatches: boolean; currentIdentity?: string } {
        const record = this.reopen(projectId);
        let exists = false;
        let currentIdentity: string | undefined;
        try {
            const st = lstatSync(record.sourceRoot);
            exists = st.isDirectory();
            if (exists) currentIdentity = realPathIdentity(record.sourceRoot);
        } catch { exists = false; }
        return {
            projectId: record.projectId,
            sourceRoot: record.sourceRoot,
            exists,
            identityMatches: exists && currentIdentity === record.sourceRealPathIdentity,
            ...(currentIdentity ? { currentIdentity } : {}),
        };
    }
}
