// E17 source library persistence: source identity, scope and revocation are
// durable metadata only. Parsed facts, credentials and content bytes stay in
// their original stores; this file never persists a secret or a filesystem
// path supplied by a source record.

import { createHash } from "node:crypto";
import { DatabaseSync } from "node:sqlite";
import {
    closeSync, existsSync, fsyncSync, linkSync, lstatSync, mkdirSync, openSync, readFileSync, readdirSync, renameSync,
    rmSync, statSync, unlinkSync, writeSync,
} from "node:fs";
import { basename, dirname, isAbsolute, join, resolve } from "node:path";
import {
    HardwareSourceError,
    HardwareSourceRegistry,
    hardwareSourceVisible,
    type HardwareSourceInput,
    type HardwareSourcePrincipal,
    type HardwareSourceSnapshot,
    type HardwareSourceStatus,
} from "./sources.ts";

export interface HardwareSourceQuery {
    readonly project?: string;
    readonly target?: string;
    readonly boardRevision?: string;
    readonly status?: HardwareSourceStatus;
}

const SNAPSHOT_KEYS = ["schemaVersion", "record"];
const RECORD_KEYS = [
    "sourceId", "contentDigest", "format", "parserVersion", "project", "target", "boardRevision", "scope",
    "registeredAt", "status", "revokedAt", "revokeReason",
];
const QUERY_KEYS = ["project", "target", "boardRevision", "status"];
const SHA256 = /^[0-9a-f]{64}$/u;
const LOCK_TIMEOUT_MS = 2_000;
const sleepCell = new Int32Array(new SharedArrayBuffer(4));

function invalid(message: string): never {
    throw new HardwareSourceError("SourceInvalid", message);
}

function requireText(value: unknown, field: string, max = 512): string {
    if (typeof value !== "string" || value.trim() === "" || value.length > max) invalid(`${field} must be a non-empty string`);
    return value;
}

function fileName(sourceId: string): string {
    return createHash("sha256").update(sourceId, "utf8").digest("hex") + ".json";
}

function sameInput(left: HardwareSourceInput, right: HardwareSourceInput): boolean {
    return left.sourceId === right.sourceId && left.contentDigest === right.contentDigest &&
        left.format === right.format && left.parserVersion === right.parserVersion &&
        left.project === right.project && left.target === right.target &&
        left.boardRevision === right.boardRevision && JSON.stringify(left.scope) === JSON.stringify(right.scope);
}

function inputOf(record: HardwareSourceSnapshot): HardwareSourceInput {
    return {
        sourceId: record.sourceId,
        contentDigest: record.contentDigest,
        format: record.format,
        parserVersion: record.parserVersion,
        project: record.project,
        target: record.target,
        boardRevision: record.boardRevision,
        scope: record.scope,
    };
}

function exactKeys(value: unknown, allowed: ReadonlyArray<string>, field: string): Record<string, unknown> {
    if (typeof value !== "object" || value === null || Array.isArray(value)) invalid(`${field} must be an object`);
    const object = value as Record<string, unknown>;
    for (const key of Object.keys(object)) if (!allowed.includes(key)) invalid(`${field} has an unknown field`);
    return object;
}

function encode(snapshot: HardwareSourceSnapshot): string {
    return JSON.stringify({ schemaVersion: 1, record: snapshot }, null, 2) + "\n";
}

function decode(text: string, expectedFile: string): HardwareSourceSnapshot {
    let payload: unknown;
    try { payload = JSON.parse(text); } catch { invalid("source record is not valid JSON"); }
    const outer = exactKeys(payload, SNAPSHOT_KEYS, "source record");
    if (outer.schemaVersion !== 1) invalid("source record has an unsupported schema version");
    const record = exactKeys(outer.record, RECORD_KEYS, "source snapshot");
    for (const key of ["sourceId", "contentDigest", "format", "parserVersion", "project", "target", "boardRevision",
        "registeredAt", "status"] as const) {
        if (!(key in record)) invalid(`source snapshot is missing ${key}`);
    }
    if (typeof record.contentDigest !== "string" || !SHA256.test(record.contentDigest)) invalid("source contentDigest is invalid");
    const sourceId = requireText(record.sourceId, "sourceId", 256);
    if (fileName(sourceId) !== expectedFile) invalid("source record does not match its file name");
    const probe = new HardwareSourceRegistry();
    const registered = probe.register({
        sourceId,
        contentDigest: record.contentDigest,
        format: record.format as HardwareSourceInput["format"],
        parserVersion: requireText(record.parserVersion, "parserVersion", 256),
        project: requireText(record.project, "project"),
        target: requireText(record.target, "target"),
        boardRevision: requireText(record.boardRevision, "boardRevision"),
        scope: record.scope as HardwareSourceInput["scope"],
    }, requireText(record.registeredAt, "registeredAt"));
    if (record.status === "active") {
        if ("revokedAt" in record || "revokeReason" in record) invalid("active source carries revocation fields");
        return registered;
    }
    if (record.status !== "revoked") invalid("source status is invalid");
    const revokedAt = requireText(record.revokedAt, "revokedAt");
    const reason = record.revokeReason === undefined ? undefined : requireText(record.revokeReason, "revokeReason", 1024);
    return probe.revoke(sourceId, revokedAt, reason);
}

function writeAtomic(path: string, contents: string, overwrite: boolean): void {
    const temporary = join(dirname(path), ".tmp-" + process.pid + "-" + createHash("sha256")
        .update(String(process.hrtime.bigint())).digest("hex"));
    const bytes = Buffer.from(contents, "utf8");
    let fd: number | undefined;
    let created = false;
    try {
        fd = openSync(temporary, "wx", 0o600);
        created = true;
        for (let offset = 0; offset < bytes.length;) {
            const written = writeSync(fd, bytes, offset, bytes.length - offset);
            if (written <= 0) throw new Error("source record write made no progress");
            offset += written;
        }
        fsyncSync(fd);
        closeSync(fd);
        fd = undefined;
        if (overwrite) {
            renameSync(temporary, path);
        } else {
            // link(2) publishes a completed file without replacing an
            // existing identity. The temporary name is owned by this call.
            linkSync(temporary, path);
            unlinkSync(temporary);
        }
        try {
            const directory = openSync(dirname(path), "r");
            try { fsyncSync(directory); } finally { closeSync(directory); }
        } catch { /* Directory fsync is unavailable on some Windows filesystems. */ }
    } finally {
        if (fd !== undefined) closeSync(fd);
        if (created && existsSync(temporary)) rmSync(temporary, { force: true });
    }
}

/**
 * Durable source registry backed by one JSON record per source. The registry
 * revalidates every record on load; corruption, an unknown field or a record
 * copied under another name fails closed instead of inventing a source.
 */
export class FileHardwareSourceStore {
    readonly #registry = new HardwareSourceRegistry();
    readonly #sources: string;

    constructor(root: string, options: { create?: boolean } = {}) {
        if (typeof root !== "string" || !isAbsolute(root) || root.length < 3) invalid("store root must be an absolute path");
        const directory = resolve(root);
        const sources = join(directory, "sources");
        if (options.create === false && !existsSync(sources)) {
            throw new HardwareSourceError("SourceNotFound", "source library does not exist");
        }
        try {
            if (options.create !== false) mkdirSync(sources, { recursive: true });
            if (lstatSync(sources).isSymbolicLink() || !lstatSync(sources).isDirectory()) invalid("source library is not a directory");
            for (const entry of readdirSync(sources).sort()) {
                if (entry.endsWith(".tmp") || entry.startsWith(".tmp-") || entry.endsWith(".lock")) continue;
                if (!entry.endsWith(".json")) continue;
                const path = join(sources, entry);
                if (lstatSync(path).isSymbolicLink() || !lstatSync(path).isFile()) invalid("source record is not a regular file");
                const record = decode(readFileSync(path, "utf8"), entry);
                this.#registry.register(inputOf(record), record.registeredAt);
                if (record.status === "revoked") {
                    this.#registry.revoke(record.sourceId, record.revokedAt!, record.revokeReason);
                }
            }
        } catch (error) {
            if (error instanceof HardwareSourceError) throw error;
            invalid("source library cannot be loaded");
        }
        this.#sources = sources;
    }

    register(input: HardwareSourceInput, registeredAt: string): HardwareSourceSnapshot {
        const candidate = new HardwareSourceRegistry().register(input, registeredAt);
        return this.#withLock(candidate.sourceId, () => {
            const durable = this.#readDurable(candidate.sourceId);
            if (durable !== undefined) {
                if (durable.status === "revoked" || !sameInput(inputOf(durable), inputOf(candidate))) {
                    throw new HardwareSourceError("SourceConflict", `source ${candidate.sourceId} is already registered`);
                }
                this.#ensureLoaded(durable);
                return this.#registry.register(inputOf(durable), durable.registeredAt);
            }
            if (this.#registry.get(candidate.sourceId) !== undefined) {
                throw new HardwareSourceError("SourceInvalid", `source ${candidate.sourceId} is missing from the library`);
            }
            const path = join(this.#sources, fileName(candidate.sourceId));
            try {
                writeAtomic(path, encode(candidate), false);
                return this.#registry.register(inputOf(candidate), candidate.registeredAt);
            } catch (error) {
                if (error instanceof HardwareSourceError) throw error;
                if ((error as NodeJS.ErrnoException).code === "EEXIST") {
                    throw new HardwareSourceError("SourceConflict", `source ${candidate.sourceId} is already registered`);
                }
                invalid("source record cannot be persisted");
            }
        });
    }

    revoke(sourceId: string, revokedAt: string, reason?: string): HardwareSourceSnapshot {
        const id = requireText(sourceId, "sourceId", 256);
        requireText(revokedAt, "revokedAt");
        if (reason !== undefined) requireText(reason, "revokeReason");
        return this.#withLock(id, () => {
            const durable = this.#readDurable(id);
            if (durable === undefined) throw new HardwareSourceError("SourceNotFound", `source ${id} is not registered`);
            if (durable.status === "revoked") {
                this.#ensureLoaded(durable);
                return this.#registry.revoke(id, revokedAt, reason);
            }
            this.#ensureLoaded(durable);
            const probe = new HardwareSourceRegistry();
            probe.register(inputOf(durable), durable.registeredAt);
            const snapshot = probe.revoke(id, revokedAt, reason);
            writeAtomic(join(this.#sources, fileName(id)), encode(snapshot), true);
            return this.#registry.revoke(id, revokedAt, reason);
        });
    }

    get(sourceId: string): HardwareSourceSnapshot | undefined {
        return this.#registry.get(sourceId);
    }

    /** Re-read a source record without acquiring the write-side lock domain. */
    readCurrent(sourceId: string): HardwareSourceSnapshot | undefined {
        const id = requireText(sourceId, "sourceId", 256);
        const durable = this.#readDurable(id);
        if (durable === undefined) {
            if (this.#registry.get(id) !== undefined) invalid(`source ${id} record is missing from the library`);
            return undefined;
        }
        this.#ensureLoaded(durable);
        return this.#registry.get(id);
    }

    /**
     * Re-read one record under the per-source lock so a caller about to write
     * a derived fact never authorizes a snapshot another instance revoked.
     * Missing in-memory records stay `undefined`; a record that vanished from
     * disk while this instance still knows it fails closed.
     */
    refresh(sourceId: string): HardwareSourceSnapshot | undefined {
        return this.withSourceLock(sourceId, snapshot => snapshot);
    }

    /**
     * Hold the per-source lock while `action` runs, so a derived write that
     * authorizes this source cannot race a revocation: revoke takes the same
     * lock, and the callback may keep the returned snapshot. A record present
     * in memory but missing on disk fails closed.
     */
    withSourceLock<T>(sourceId: string, action: (source: HardwareSourceSnapshot | undefined) => T): T {
        const id = requireText(sourceId, "sourceId", 256);
        return this.#withLock(id, () => {
            const durable = this.#readDurable(id);
            if (durable === undefined) {
                if (this.#registry.get(id) !== undefined) invalid(`source ${id} record is missing from the library`);
                return action(undefined);
            }
            this.#ensureLoaded(durable);
            return action(this.#registry.get(id));
        });
    }

    list(): HardwareSourceSnapshot[] {
        return this.#registry.list();
    }

    #readDurable(sourceId: string): HardwareSourceSnapshot | undefined {
        const path = join(this.#sources, fileName(sourceId));
        let entry;
        try {
            entry = lstatSync(path);
        } catch (error) {
            if ((error as NodeJS.ErrnoException).code === "ENOENT") return undefined;
            invalid("source record cannot be read");
        }
        if (entry.isSymbolicLink() || !entry.isFile()) invalid("source record is not a regular file");
        return decode(readFileSync(path, "utf8"), basename(path));
    }

    #ensureLoaded(durable: HardwareSourceSnapshot): void {
        const existing = this.#registry.get(durable.sourceId);
        if (existing === undefined) {
            this.#registry.register(inputOf(durable), durable.registeredAt);
            if (durable.status === "revoked") {
                this.#registry.revoke(durable.sourceId, durable.revokedAt!, durable.revokeReason);
            }
            return;
        }
        if (!sameInput(inputOf(existing), inputOf(durable))) {
            throw new HardwareSourceError("SourceConflict", `source ${durable.sourceId} changed on disk`);
        }
        if (existing.status === "revoked") {
            if (durable.status === "active") {
                throw new HardwareSourceError("SourceConflict", `source ${durable.sourceId} changed on disk`);
            }
            return;
        }
        if (durable.status === "revoked") {
            this.#registry.revoke(durable.sourceId, durable.revokedAt!, durable.revokeReason);
        }
    }

    // Cross-instance exclusion uses SQLite's operating-system file locking:
    // BEGIN EXCLUSIVE is held for the whole action and released by the
    // operating system if this process dies, so no stale-lock recovery
    // protocol is needed. The database file carries no records; it is only
    // a lock domain named after the source. It is deliberately not deleted
    // on release: unlinking a pathname another instance has just opened
    // would split the lock domain.
    #withLock<T>(sourceId: string, action: () => T): T {
        const database = join(this.#sources, "." + fileName(sourceId).slice(0, 32) + ".lockdb");
        const deadline = Date.now() + LOCK_TIMEOUT_MS;
        let connection: DatabaseSync;
        for (;;) {
            let candidate: DatabaseSync | undefined;
            try {
                candidate = new DatabaseSync(database);
                candidate.exec("PRAGMA busy_timeout = 100;");
                candidate.exec("BEGIN EXCLUSIVE;");
                connection = candidate;
                break;
            } catch (error) {
                try { candidate?.close(); } catch { /* Nothing was locked. */ }
                const code = (error as { errcode?: unknown }).errcode;
                if (code !== 5 && code !== 6) invalid("source library lock cannot be acquired");
                if (Date.now() >= deadline) invalid("source library is busy");
            }
        }
        try {
            return action();
        } finally {
            try { connection.exec("COMMIT;"); } catch { /* Closing rolls back. */ }
            try { connection.close(); } catch { /* Nothing further is required. */ }
        }
    }

    query(principal: HardwareSourcePrincipal, filters: HardwareSourceQuery = {}): HardwareSourceSnapshot[] {
        if (typeof principal !== "object" || principal === null) invalid("principal must be an object");
        const rootId = requireText(principal.rootId, "principal.rootId", 256);
        const principalIdentity = requireText(principal.principalIdentity, "principal.principalIdentity", 256);
        if (typeof filters !== "object" || filters === null) invalid("source query must be an object");
        const values = exactKeys(filters, QUERY_KEYS, "source query");
        const status = values.status === undefined ? "active" : values.status;
        if (status === null || typeof status !== "string" || (status !== "active" && status !== "revoked")) {
            invalid("source query status must be active or revoked");
        }
        for (const key of ["project", "target", "boardRevision"] as const) {
            if (values[key] !== undefined) requireText(values[key], key);
        }
        // A store instance may outlive another instance revoking a source.
        // Re-enumerate durable records and re-read each candidate while holding
        // the same per-source lock used by revoke(), so a query cannot return a
        // cached active snapshot after a completed revocation. The result is a
        // per-source snapshot: a later revoke can still happen after this call;
        // consumers that authorize a derived write must use withSourceLock().
        let entries: string[];
        try {
            const directory = lstatSync(this.#sources);
            if (directory.isSymbolicLink() || !directory.isDirectory()) invalid("source library is not a directory");
            entries = readdirSync(this.#sources).filter(entry => entry.endsWith(".json")).sort();
        } catch (error) {
            if (error instanceof HardwareSourceError) throw error;
            invalid("source library cannot be queried");
        }

        const diskIds = new Set<string>();
        const records: HardwareSourceSnapshot[] = [];
        for (const entry of entries) {
            const path = join(this.#sources, entry);
            let candidate: HardwareSourceSnapshot;
            try {
                const metadata = lstatSync(path);
                if (metadata.isSymbolicLink() || !metadata.isFile()) invalid("source record is not a regular file");
                candidate = decode(readFileSync(path, "utf8"), entry);
            } catch (error) {
                if (error instanceof HardwareSourceError) throw error;
                invalid("source record cannot be queried");
            }
            diskIds.add(candidate.sourceId);
            const current = this.#withLock(candidate.sourceId, () => {
                const durable = this.#readDurable(candidate.sourceId);
                if (durable === undefined) invalid(`source ${candidate.sourceId} record is missing from the library`);
                this.#ensureLoaded(durable);
                return this.#registry.get(candidate.sourceId);
            });
            if (current !== undefined) records.push(current);
        }
        // A previously loaded identity disappearing from disk is corruption or
        // an out-of-band deletion, not an implicit revocation/deletion signal.
        for (const cached of this.#registry.list()) {
            if (!diskIds.has(cached.sourceId)) invalid(`source ${cached.sourceId} record is missing from the library`);
        }

        return records.filter(record =>
            record.status === status &&
            hardwareSourceVisible(record.scope, { rootId, principalIdentity }) &&
            (values.project === undefined || record.project === values.project) &&
            (values.target === undefined || record.target === values.target) &&
            (values.boardRevision === undefined || record.boardRevision === values.boardRevision));
    }
}
