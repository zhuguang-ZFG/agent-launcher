import { createHash } from "node:crypto";
import { closeSync, fstatSync, lstatSync, openSync, readSync, realpathSync } from "node:fs";
import { isAbsolute, join, resolve } from "node:path";
import { canonicalize, validateContract, type ImmutableReference, type SystemInspectRequest } from "../../../contracts/src/index.ts";
import type { ContentStore } from "./store.ts";
import type { WorkspaceStore } from "../store.ts";
import type { StoreState } from "../operations/types.ts";

export interface SourceMember {
    file: string;
    sheet?: { uuid: string; path: string };
    comparison?: "kicad-netlist";
}

/** Supplied by the Workspace owner under its current project binding, never by worker JSON. */
export interface ProjectBinding extends Pick<SystemInspectRequest, "projectId" | "worktreeId" | "sourceRevision" | "rootRevision"> {
    directory: string;
    rootId: string;
    principalIdentity: string;
    members: readonly SourceMember[];
    sourceManifestRef?: ImmutableReference;
}

/** The Workspace owner compares the full binding including the previous reference
 * in its project transaction and returns true only after the new reference commits. */
export type ProjectManifestCompareAndSwap = (expected: ProjectBinding, next: ImmutableReference) => boolean;

const mimeType = "application/vnd.embit.source-manifest+json";
const sha = (bytes: Uint8Array | string) => createHash("sha256").update(bytes).digest("hex");
const uuid = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/u;

function check(value: unknown): asserts value {
    if (!value) throw new Error("Project source manifest is unavailable or stale");
}

export function validSourcePath(file: string): boolean {
    return typeof file === "string" && file.length <= 1024 && file.normalize() === file &&
        file.split("/").every(part => part && !/[\x00-\x1f<>:"\\|?*]|[. ]$/u.test(part) &&
            !/^(?:con|prn|aux|nul|com[1-9]|lpt[1-9])(?:\.|$)/iu.test(part));
}

function rootIdentity(directory: string): string {
    check(isAbsolute(directory) && resolve(directory) === directory && realpathSync.native(directory) === directory);
    const info = lstatSync(directory, { bigint: true });
    check(info.isDirectory() && info.ino > 0n);
    return sha(canonicalize([directory, String(info.dev), String(info.ino)]));
}

function readMember(directory: string, file: string, budget: number) {
    const path = join(directory, file);
    function inspect() {
        let cursor = directory;
        for (const part of file.split("/").slice(0, -1)) {
            cursor = join(cursor, part);
            check(lstatSync(cursor).isDirectory());
        }
        const info = lstatSync(path, { bigint: true });
        check(info.isFile() && info.nlink === 1n && info.ino > 0n && realpathSync.native(path) === path);
        return info;
    }
    const info = inspect();
    check(info.size <= budget);
    function unchanged(current: typeof info) {
        check(current.isFile() && current.dev === info.dev && current.ino === info.ino && current.nlink === 1n &&
            current.size === info.size && current.mtimeNs === info.mtimeNs && current.ctimeNs === info.ctimeNs);
    }
    const fd = openSync(path, "r");
    try {
        unchanged(fstatSync(fd, { bigint: true }));
        const bytes = Buffer.alloc(Number(info.size));
        for (let offset = 0; offset < bytes.length;) {
            const count = readSync(fd, bytes, offset, bytes.length - offset, offset);
            check(count > 0);
            offset += count;
        }
        unchanged(fstatSync(fd, { bigint: true }));
        unchanged(inspect());
        return { bytes, identity: sha(String(info.dev) + "/" + String(info.ino)), digest: sha(bytes), byteLength: bytes.length };
    } finally {
        closeSync(fd);
    }
}

function snapshot(binding: ProjectBinding) {
    const { directory, rootId, principalIdentity, projectId, worktreeId, sourceRevision, rootRevision, members } = binding;
    validateContract("Uuid", projectId);
    check([sourceRevision, rootRevision].every(n => Number.isSafeInteger(n) && n >= 0));
    check([rootId, principalIdentity, worktreeId].every(s => typeof s === "string" && s.trim() && s.length <= 256));
    check(Array.isArray(members) && members.length > 0 && members.length <= 256);
    const rootDigest = rootIdentity(directory);
    const paths = new Set<string>();
    const sheets = new Set<string>();
    const instances = new Set<string>();
    let remaining = 16 * 1024 * 1024;
    let comparisonFile: string | undefined;
    const files = [...members].map(({ file, sheet, comparison }: SourceMember) => {
        check(validSourcePath(file) && !paths.has(file.toUpperCase()));
        if (comparison !== undefined) {
            check(comparison === "kicad-netlist" && !sheet && !comparisonFile && /[.]net$/iu.test(file));
            comparisonFile = file;
        }
        paths.add(file.toUpperCase());
        if (sheet) {
            check(uuid.test(sheet.uuid) && !sheets.has(sheet.uuid) && !instances.has(sheet.path));
            check(sheet.path.startsWith("/") && sheet.path.length <= 4096 &&
                (sheet.path === "/" || sheet.path.slice(1).split("/").every(part => uuid.test(part))));
            sheets.add(sheet.uuid);
            instances.add(sheet.path);
        }
        const data = readMember(directory, file, remaining);
        remaining -= data.byteLength;
        return { file, ...(sheet && { sheet: { uuid: sheet.uuid, path: sheet.path } }), ...(comparison && { comparison }), ...data };
    }).sort((a, b) => a.file < b.file ? -1 : a.file > b.file ? 1 : 0);
    check(!sheets.size || instances.has("/"));
    check(!comparisonFile || instances.has("/"));
    check(rootIdentity(directory) === rootDigest);
    const scope = { kind: "root-local" as const, rootId, principalIdentity };
    const subject = { projectId, worktreeId, sourceRevision, rootRevision, rootDigest, scope };
    const manifest = { schemaVersion: 1, ...subject, files: files.map(({ bytes, ...entry }) => entry) };
    return { subject, files, encoded: Buffer.from(canonicalize(manifest)) };
}

/** Only the owner publishes the returned ref into its current project record. A sealed blob alone conveys no access. */
export class ProjectSourceAuthority {
    readonly #store: ContentStore;
    readonly #current: () => ProjectBinding | undefined;
    readonly #compareAndSwap?: ProjectManifestCompareAndSwap;

    constructor(store: ContentStore, current: () => ProjectBinding | undefined, compareAndSwap?: ProjectManifestCompareAndSwap) {
        this.#store = store;
        this.#current = current;
        this.#compareAndSwap = compareAndSwap;
    }

    /** The external project owner must return a fresh authorized binding on every call,
     * including inside the writer transaction. Only WorkspaceStore supplies the pointer. */
    static forWorkspace(store: ContentStore, workspace: WorkspaceStore,
        current: () => Omit<ProjectBinding, "sourceManifestRef"> | undefined): ProjectSourceAuthority {
        function read(state: StoreState) {
            const project = structuredClone(current());
            check(project && project.rootId === state.binding.rootId && !Object.hasOwn(project, "sourceManifestRef"));
            const key = sha(canonicalize([state.binding, project.projectId, project.worktreeId, project.principalIdentity]));
            const ref = state.sourceManifests?.[key];
            return { key, binding: ref ? { ...project, sourceManifestRef: ref } : project };
        }
        return new ProjectSourceAuthority(store, () => read(workspace.read()).binding,
            (expected, next) => workspace.transaction(state => {
                const { key, binding } = read(state);
                if (canonicalize(binding) !== canonicalize(expected)) return false;
                (state.sourceManifests ??= {})[key] = next;
                return true;
            }));
    }

    #binding(): ProjectBinding {
        const binding = structuredClone(this.#current());
        check(binding);
        return binding;
    }

    freeze(): ImmutableReference {
        return this.#seal(this.#binding());
    }

    #seal(binding: ProjectBinding): ImmutableReference {
        const { encoded } = snapshot(binding);
        check(canonicalize(binding) === canonicalize(this.#current()));
        const version = String(binding.sourceRevision);
        const ref = this.#store.put(encoded, { sourceId: binding.projectId, sourceRevision: version, mimeType });
        return { id: ref.artifactId, version, digest: ref.digest };
    }

    /** Reopen through the current owner binding. Never infer publication from sealed blobs. */
    publishedReference(): ImmutableReference {
        const { sourceManifestRef } = this.#binding();
        check(sourceManifestRef);
        return this.resolve(sourceManifestRef).sourceManifestRef;
    }

    /** A retry after an interrupted acknowledgement returns the committed reference.
     * A removed or stale manifest cannot be replaced within the same revision. */
    publish(): ImmutableReference {
        check(this.#compareAndSwap);
        const binding = this.#binding();
        if (binding.sourceManifestRef) {
            const prior = validateContract("ImmutableReference", binding.sourceManifestRef);
            if (prior.version === String(binding.sourceRevision)) return this.resolve(prior).sourceManifestRef;
            check(/^(0|[1-9][0-9]*)$/u.test(prior.version) && Number(prior.version) < binding.sourceRevision);
        }
        const candidate = this.#seal(binding);
        this.#verify(binding, candidate);
        check(this.#compareAndSwap(structuredClone(binding), structuredClone(candidate)) === true);
        return this.resolve(candidate).sourceManifestRef;
    }

    resolve(reference: ImmutableReference) {
        const ref = validateContract("ImmutableReference", structuredClone(reference));
        const binding = this.#binding();
        check(binding.sourceManifestRef && canonicalize(binding.sourceManifestRef) === canonicalize(ref));
        return this.#verify(binding, ref);
    }

    #verify(binding: ProjectBinding, ref: ImmutableReference) {
        const record = this.#store.record(ref.id);
        check(record?.state === "sealed" && record.mimeType === mimeType && record.digest === ref.digest &&
            record.sourceId === binding.projectId && record.sourceRevision === ref.version && ref.version === String(binding.sourceRevision));
        const { state, ...content } = record;
        const sealed = this.#store.get(content);
        const { encoded, subject, files } = snapshot(binding);
        check(encoded.equals(sealed) && canonicalize(binding) === canonicalize(this.#current()));
        check(this.#store.record(ref.id)?.state === "sealed");
        return { ...subject, sourceManifestRef: ref, files };
    }
}
