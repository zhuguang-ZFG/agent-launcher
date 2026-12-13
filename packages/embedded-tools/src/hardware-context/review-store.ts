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
const COLUMNS = [
    "source_id", "edge_object_id", "revision", "context_revision", "state", "reviewer_root",
    "reviewer_identity", "authority_epoch", "decided_at", "reason", "supersedes",
] as const;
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
            this.#ensureSchema();
        } catch (error) {
            try { database.close(); } catch { /* Nothing further is required. */ }
            if (error instanceof ReviewError) throw error;
            invalid("review database schema is invalid");
        }
        database.prepare("SELECT 1").get();
    }

    #ensureSchema(): void {
        const version = Number((this.#database.prepare("PRAGMA user_version").get() as { user_version?: unknown } | undefined)?.user_version);
        if (version === 0) {
            if (!this.#writable) invalid("review database has no schema");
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
                PRIMARY KEY (source_id, edge_object_id, revision)
            ) STRICT;
            PRAGMA user_version = 1;`);
        } else if (version !== 1) {
            invalid("unsupported review database schema");
        }
        const columns = (this.#database.prepare("PRAGMA table_info(edge_reviews)").all() as Array<{ name?: unknown }>)
            .map(column => column.name);
        if (columns.length !== COLUMNS.length || columns.some((name, index) => name !== COLUMNS[index])) {
            invalid("review database table does not match the pinned schema");
        }
    }

    #transaction<T>(action: () => T): T {
        const deadline = Date.now() + LOCK_TIMEOUT_MS;
        for (;;) {
            try {
                this.#database.exec("BEGIN IMMEDIATE;");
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
        const authorityEpoch = Number(row.authority_epoch);
        if (sourceId === undefined || edgeObjectId === undefined || state === undefined || !STATES.has(state) ||
            reviewerRoot === undefined || reviewerIdentity === undefined || decidedAt === undefined ||
            !Number.isSafeInteger(revision) || revision < 1 ||
            !Number.isSafeInteger(contextRevision) || contextRevision < 1 ||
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
        const rows = this.#database.prepare(
            `SELECT source_id, edge_object_id, revision, context_revision, state, reviewer_root,
                reviewer_identity, authority_epoch, decided_at, reason, supersedes
             FROM edge_reviews WHERE source_id = ? AND edge_object_id = ? ORDER BY revision ASC`,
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
                        reviewer_root, reviewer_identity, authority_epoch, decided_at, reason, supersedes)
                     VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)`,
                ).run(
                    assertion.sourceId, assertion.edgeObjectId, assertion.assertionRevision, assertion.contextRevision,
                    assertion.state, assertion.reviewer.rootId, assertion.reviewer.principalIdentity,
                    assertion.authorityEpoch, assertion.decidedAt, assertion.reason ?? null, assertion.supersedes ?? null,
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
                        reviewer_root, reviewer_identity, authority_epoch, decided_at, reason, supersedes)
                     VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)`,
                ).run(
                    assertion.sourceId, assertion.edgeObjectId, assertion.assertionRevision, assertion.contextRevision,
                    assertion.state, assertion.reviewer.rootId, assertion.reviewer.principalIdentity,
                    assertion.authorityEpoch, assertion.decidedAt, assertion.reason ?? null, assertion.supersedes ?? null,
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
        return latest === undefined || latest.state === "withdrawn" ? undefined : clone(latest);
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
