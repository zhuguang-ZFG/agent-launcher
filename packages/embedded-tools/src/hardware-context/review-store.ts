// E17 durable edge review store: append-only CAS assertions in one SQLite
// database beside the source library. Assertions are validated by the same
// shared helpers as the in-memory store; the database itself is only a write
// domain, so source identity, scope and revocation are re-read from the source
// library on every decision. Review text is not a secret, but it is also never
// merged into the source bytes or the HardwareContext digest.

import { existsSync, lstatSync, mkdirSync } from "node:fs";
import { isAbsolute, join, resolve } from "node:path";
import { DatabaseSync } from "node:sqlite";
import {
    assertReadableReviewSource,
    prepareReviewDecision,
    prepareReviewWithdrawal,
    ReviewError,
    type EdgeReviewAssertion,
    type EdgeReviewReader,
    type HardwareSourceLookup,
    type ReviewDecisionInput,
    type ReviewWithdrawalInput,
} from "./review.ts";
import type { HardwareSourcePrincipal, HardwareSourceSnapshot } from "./sources.ts";

const DATABASE_NAME = "reviews.sqlite";
const LOCK_TIMEOUT_MS = 2_000;
const V1_COLUMNS = [
    "source_id", "edge_object_id", "revision", "context_revision", "state", "reviewer_root",
    "reviewer_identity", "authority_epoch", "decided_at", "reason", "supersedes",
] as const;
const COLUMNS = [...V1_COLUMNS, "context_digest"] as const;
const INTEGER_COLUMNS = new Set(["revision", "context_revision", "authority_epoch", "supersedes"]);
const NULLABLE_COLUMNS = new Set(["reason", "supersedes", "context_digest"]);
const STATES = new Set(["confirmed", "rejected", "withdrawn"]);

function invalid(message: string): never {
    throw new ReviewError("ReviewInvalid", message);
}

function busy(error: unknown): boolean {
    const code = (error as { errcode?: unknown }).errcode;
    return code === 5 || code === 6;
}

function text(value: unknown): string | undefined {
    return typeof value === "string" && value.length > 0 ? value : undefined;
}

interface Row {
    readonly source_id: unknown;
    readonly edge_object_id: unknown;
    readonly revision: unknown;
    readonly context_revision: unknown;
    readonly context_digest?: unknown;
    readonly state: unknown;
    readonly reviewer_root: unknown;
    readonly reviewer_identity: unknown;
    readonly authority_epoch: unknown;
    readonly decided_at: unknown;
    readonly reason: unknown;
    readonly supersedes: unknown;
}

function clone(assertion: EdgeReviewAssertion): EdgeReviewAssertion {
    return { ...assertion, reviewer: { ...assertion.reviewer } };
}

/**
 * Durable review assertions for the source library at the same root. One
 * connection serializes every write through `BEGIN IMMEDIATE`, so a second
 * process either sees the committed revision or fails the CAS instead of
 * overwriting another reviewer's decision.
 */
export class FileEdgeReviewStore implements EdgeReviewReader {
    readonly #sources: HardwareSourceLookup;
    readonly #authorityEpoch: number;
    readonly #database: DatabaseSync;
    readonly #writable: boolean;
    #closed = false;

    constructor(root: string, sources: HardwareSourceLookup, authorityEpoch: number, options: { create?: boolean } = {}) {
        if (typeof root !== "string" || !isAbsolute(root) || root.length < 3) invalid("review store root must be an absolute path");
        if (!Number.isSafeInteger(authorityEpoch) || authorityEpoch < 1) invalid("authorityEpoch must be an integer >= 1");
        this.#sources = sources;
        this.#authorityEpoch = authorityEpoch;
        this.#writable = options.create !== false;
        const directory = resolve(root);
        if (existsSync(directory)) {
            if (lstatSync(directory).isSymbolicLink() || !lstatSync(directory).isDirectory()) invalid("review store root is not a directory");
        } else if (this.#writable) {
            mkdirSync(directory, { recursive: true });
        } else {
            invalid("review store root does not exist");
        }
        const path = join(directory, DATABASE_NAME);
        if (existsSync(path)) {
            const stat = lstatSync(path);
            if (stat.isSymbolicLink() || !stat.isFile()) invalid("review database is not a regular file");
        } else if (!this.#writable) {
            invalid("review database does not exist");
        }
        let database: DatabaseSync;
        try {
            database = new DatabaseSync(path, this.#writable ? {} : { readOnly: true });
        } catch {
            invalid("review database cannot be opened");
        }
        this.#database = database;
        try {
            database.exec("PRAGMA busy_timeout = 250;");
            // Acquire the write lock before reading the version: another opener
            // may be creating or migrating this database at the same time.
            this.#transaction(() => this.#ensureSchema());
        } catch (error) {
            try { database.close(); } catch { /* Nothing further is required. */ }
            if (error instanceof ReviewError) throw error;
            invalid("review database schema is invalid");
        }
    }

    #ensureSchema(): 1 | 2 {
        const version = Number((this.#database.prepare("PRAGMA user_version").get() as { user_version?: unknown } | undefined)?.user_version);
        if (version === 0) {
            if (!this.#writable || this.#database.prepare("SELECT 1 FROM sqlite_schema LIMIT 1").get()) {
                invalid("review database has no recognized schema");
            }
            this.#database.exec(`CREATE TABLE edge_reviews (
                source_id TEXT NOT NULL,
                edge_object_id TEXT NOT NULL,
                revision INTEGER NOT NULL CHECK (revision >= 1),
                context_revision INTEGER NOT NULL CHECK (context_revision >= 1),
                state TEXT NOT NULL CHECK (state IN ('confirmed', 'rejected', 'withdrawn')),
                reviewer_root TEXT NOT NULL,
                reviewer_identity TEXT NOT NULL,
                authority_epoch INTEGER NOT NULL CHECK (authority_epoch >= 1),
                decided_at TEXT NOT NULL,
                reason TEXT,
                supersedes INTEGER,
                context_digest TEXT,
                PRIMARY KEY (source_id, edge_object_id, revision)
            ) STRICT;
            PRAGMA user_version = 2;`);
        } else if (version === 1) {
            this.#verifyTable(V1_COLUMNS);
            if (!this.#writable) return 1;
            this.#database.exec("ALTER TABLE edge_reviews ADD COLUMN context_digest TEXT; PRAGMA user_version = 2;");
        } else if (version !== 2) {
            invalid("unsupported review database schema");
        }
        this.#verifyTable(COLUMNS);
        return 2;
    }

    #verifyTable(expected: readonly string[]): void {
        const table = this.#database.prepare("PRAGMA main.table_list(edge_reviews)").get();
        const columns = this.#database.prepare("PRAGMA main.table_xinfo(edge_reviews)").all();
        if (table?.type !== "table" || table.strict !== 1 || columns.length !== expected.length ||
            columns.some((column, index) => {
                const name = expected[index]!;
                return column.name !== name || column.hidden !== 0 || column.dflt_value !== null ||
                    column.type !== (INTEGER_COLUMNS.has(name) ? "INTEGER" : "TEXT") ||
                    column.notnull !== (NULLABLE_COLUMNS.has(name) ? 0 : 1) ||
                    column.pk !== (index < 3 ? index + 1 : 0);
            })) {
            invalid("review database table does not match the pinned schema");
        }
    }

    #transaction<T>(action: () => T): T {
        const deadline = Date.now() + LOCK_TIMEOUT_MS;
        for (;;) {
            try {
                this.#database.exec(this.#writable ? "BEGIN IMMEDIATE;" : "BEGIN;");
                break;
            } catch (error) {
                if (!busy(error)) invalid("review database cannot be locked");
                if (Date.now() >= deadline) throw new ReviewError("ReviewConflict", "review database is busy");
            }
        }
        try {
            const value = action();
            this.#database.exec("COMMIT;");
            return value;
        } catch (error) {
            try { this.#database.exec("ROLLBACK;"); } catch { /* Closing rolls back. */ }
            if (busy(error)) throw new ReviewError("ReviewConflict", "review database is busy");
            throw error;
        }
    }

    #assertion(row: Row): EdgeReviewAssertion {
        const sourceId = text(row.source_id);
        const edgeObjectId = text(row.edge_object_id);
        const state = text(row.state);
        const reviewerRoot = text(row.reviewer_root);
        const reviewerIdentity = text(row.reviewer_identity);
        const decidedAt = text(row.decided_at);
        const revision = Number(row.revision);
        const contextRevision = Number(row.context_revision);
        const contextDigest = row.context_digest === null || row.context_digest === undefined
            ? undefined
            : text(row.context_digest);
        const authorityEpoch = Number(row.authority_epoch);
        if (sourceId === undefined || edgeObjectId === undefined || state === undefined || !STATES.has(state) ||
            reviewerRoot === undefined || reviewerIdentity === undefined || decidedAt === undefined ||
            !Number.isSafeInteger(revision) || revision < 1 ||
            !Number.isSafeInteger(contextRevision) || contextRevision < 1 ||
            (row.context_digest !== null && row.context_digest !== undefined &&
                (contextDigest === undefined || !/^[0-9a-f]{64}$/u.test(contextDigest))) ||
            !Number.isSafeInteger(authorityEpoch) || authorityEpoch < 1) {
            invalid("review record is corrupt");
        }
        const reason = row.reason === null || row.reason === undefined ? undefined : text(row.reason);
        const supersedes = row.supersedes === null || row.supersedes === undefined ? undefined : Number(row.supersedes);
        if ((row.reason !== null && row.reason !== undefined && reason === undefined) ||
            (supersedes !== undefined && (!Number.isSafeInteger(supersedes) || supersedes < 1))) {
            invalid("review record is corrupt");
        }
        return {
            sourceId,
            edgeObjectId,
            contextRevision,
            ...(contextDigest === undefined ? {} : { contextDigest }),
            assertionRevision: revision,
            state: state as EdgeReviewAssertion["state"],
            reviewer: { rootId: reviewerRoot, principalIdentity: reviewerIdentity },
            authorityEpoch,
            decidedAt,
            ...(reason === undefined ? {} : { reason }),
            ...(supersedes === undefined ? {} : { supersedes }),
        };
    }

    #rows(sourceId: string, edgeObjectId: string): EdgeReviewAssertion[] {
        // Bind the projection to the same read snapshot as the version. A
        // reader opened on v1 can outlive a migration on another connection.
        if (!this.#writable) {
            return this.#transaction(() => this.#readRows(sourceId, edgeObjectId, this.#ensureSchema()));
        }
        return this.#readRows(sourceId, edgeObjectId, 2);
    }

    #readRows(sourceId: string, edgeObjectId: string, version: 1 | 2): EdgeReviewAssertion[] {
        const columns = version === 1 ? V1_COLUMNS : COLUMNS;
        const rows = this.#database.prepare(
            `SELECT ${columns.join(", ")} FROM edge_reviews WHERE source_id = ? AND edge_object_id = ? ORDER BY revision ASC`,
        ).all(sourceId, edgeObjectId) as unknown as Row[];
        const assertions = rows.map(row => this.#assertion(row));
        for (let index = 0; index < assertions.length; index += 1) {
            if (assertions[index]!.assertionRevision !== index + 1) invalid("review record revisions are not contiguous");
        }
        return assertions;
    }

    #withSourceLock<T>(sourceId: unknown, action: (source: HardwareSourceSnapshot | undefined) => T): T {
        if (typeof sourceId !== "string" || sourceId.trim() === "" || sourceId.length > 512) return action(undefined);
        return this.#sources.withSourceLock === undefined
            ? action(this.#sources.get(sourceId))
            : this.#sources.withSourceLock(sourceId, action);
    }

    decide(input: ReviewDecisionInput): EdgeReviewAssertion {
        if (!this.#writable) throw new ReviewError("ReviewInvalid", "review store is read-only");
        const sourceId = (input as { sourceId?: unknown } | null)?.sourceId;
        return this.#withSourceLock(sourceId, snapshot => this.#transaction(() => {
            const assertion = prepareReviewDecision(this.#sources, (id, edgeObjectId) =>
                this.#rows(id, edgeObjectId), input, this.#authorityEpoch, () => snapshot);
            try {
                this.#database.prepare(
                    `INSERT INTO edge_reviews (source_id, edge_object_id, revision, context_revision, state,
                        reviewer_root, reviewer_identity, authority_epoch, decided_at, reason, supersedes, context_digest)
                     VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)`,
                ).run(
                    assertion.sourceId, assertion.edgeObjectId, assertion.assertionRevision, assertion.contextRevision,
                    assertion.state, assertion.reviewer.rootId, assertion.reviewer.principalIdentity,
                    assertion.authorityEpoch, assertion.decidedAt, assertion.reason ?? null, assertion.supersedes ?? null,
                    assertion.contextDigest ?? null,
                );
            } catch (error) {
                if ((error as { errcode?: unknown }).errcode === 19) {
                    throw new ReviewError("ReviewConflict", "review assertion already exists for this revision");
                }
                throw error;
            }
            return clone(assertion);
        }));
    }

    withdraw(input: ReviewWithdrawalInput): EdgeReviewAssertion {
        if (!this.#writable) throw new ReviewError("ReviewInvalid", "review store is read-only");
        const sourceId = (input as { sourceId?: unknown } | null)?.sourceId;
        return this.#withSourceLock(sourceId, snapshot => this.#transaction(() => {
            const assertion = prepareReviewWithdrawal(this.#sources, (id, edgeObjectId) =>
                this.#rows(id, edgeObjectId), input, this.#authorityEpoch, () => snapshot);
            try {
                this.#database.prepare(
                    `INSERT INTO edge_reviews (source_id, edge_object_id, revision, context_revision, state,
                        reviewer_root, reviewer_identity, authority_epoch, decided_at, reason, supersedes, context_digest)
                     VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)`,
                ).run(
                    assertion.sourceId, assertion.edgeObjectId, assertion.assertionRevision, assertion.contextRevision,
                    assertion.state, assertion.reviewer.rootId, assertion.reviewer.principalIdentity,
                    assertion.authorityEpoch, assertion.decidedAt, assertion.reason ?? null, assertion.supersedes ?? null,
                    assertion.contextDigest ?? null,
                );
            } catch (error) {
                if ((error as { errcode?: unknown }).errcode === 19) {
                    throw new ReviewError("ReviewConflict", "review assertion already exists for this revision");
                }
                throw error;
            }
            return clone(assertion);
        }));
    }

    current(sourceId: string, edgeObjectId: string, reviewer: HardwareSourcePrincipal): EdgeReviewAssertion | undefined {
        try {
            assertReadableReviewSource(this.#sources, sourceId, reviewer);
        } catch {
            return undefined;
        }
        const latest = this.#rows(sourceId, edgeObjectId).at(-1);
        return latest?.contextDigest === undefined || latest.state === "withdrawn" ? undefined : clone(latest);
    }

    history(sourceId: string, edgeObjectId: string, reviewer: HardwareSourcePrincipal): EdgeReviewAssertion[] {
        try {
            assertReadableReviewSource(this.#sources, sourceId, reviewer);
        } catch {
            return [];
        }
        return this.#rows(sourceId, edgeObjectId).map(clone);
    }

    close(): void {
        if (this.#closed) return;
        this.#closed = true;
        try { this.#database.close(); } catch { /* Nothing further is required. */ }
    }
}
