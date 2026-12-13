import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { DatabaseSync } from "node:sqlite";
import { existsSync, mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { buildHardwareContext } from "../../../packages/embedded-tools/src/hardware-context/context.ts";
import { assertContextReviewed, HardwareGateError } from "../../../packages/embedded-tools/src/hardware-context/gate.ts";
import { runHardwareReviewCommand } from "../../../packages/embedded-tools/src/hardware-context/review-command.ts";
import { FileEdgeReviewStore } from "../../../packages/embedded-tools/src/hardware-context/review-store.ts";
import { ReviewError } from "../../../packages/embedded-tools/src/hardware-context/review.ts";
import { FileHardwareSourceStore } from "../../../packages/embedded-tools/src/hardware-context/source-store.ts";
import type { HardwareSourceInput } from "../../../packages/embedded-tools/src/hardware-context/sources.ts";

const at = "2026-12-13T00:00:00.000Z";
const reviewer = { rootId: "root-1", principalIdentity: "dev" };
const edge = "edge:VCC:U1:1";

function input(overrides: Partial<HardwareSourceInput> = {}): HardwareSourceInput {
    return {
        sourceId: "source-1",
        contentDigest: "a".repeat(64),
        format: "kicad-netlist",
        parserVersion: "kicad-netlist/1",
        project: "demo",
        target: "board",
        boardRevision: "rev-a",
        scope: { kind: "public" },
        ...overrides,
    };
}

function withRoot(run: (root: string) => void): void {
    const root = mkdtempSync(join(tmpdir(), "embit-review-store-"));
    try { run(root); }
    finally { rmSync(root, { recursive: true, force: true }); }
}

function open(root: string, authorityEpoch = 7) {
    const sources = new FileHardwareSourceStore(root);
    sources.register(input(), at);
    return { sources, store: new FileEdgeReviewStore(root, sources, authorityEpoch) };
}

function decision(overrides: Record<string, unknown> = {}) {
    return {
        sourceId: "source-1",
        edgeObjectId: edge,
        expectedAssertionRevision: 0,
        contextRevision: 1,
        contextDigest: "b".repeat(64),
        state: "confirmed" as const,
        reviewer,
        authorityEpoch: 7,
        decidedAt: at,
        ...overrides,
    };
}

function conflict(run: () => unknown): void {
    assert.throws(run, (error: unknown) => error instanceof ReviewError && error.code === "ReviewConflict");
}

test("decisions survive reopening and remain append-only", () => {
    withRoot((root) => {
        const first = open(root);
        assert.equal(first.store.decide(decision()).assertionRevision, 1);
        first.store.close();

        const second = open(root);
        try {
            assert.equal(second.store.current("source-1", edge, reviewer)?.state, "confirmed");
            assert.equal(second.store.current("source-1", edge, reviewer)?.contextDigest, "b".repeat(64));
            assert.equal(second.store.history("source-1", edge, reviewer).length, 1);
            conflict(() => second.store.decide(decision({ expectedAssertionRevision: 0, contextDigest: "c".repeat(64) })));
            assert.equal(second.store.decide(decision({
                expectedAssertionRevision: 1, state: "rejected", reason: "net name contradicts the datasheet",
            })).assertionRevision, 2);
            assert.deepEqual(second.store.history("source-1", edge, reviewer).map(entry => entry.state),
                ["confirmed", "rejected"]);
            assert.ok(second.store.history("source-1", edge, reviewer).every(entry => entry.contextDigest === "b".repeat(64)));
        } finally {
            second.store.close();
        }
    });
});

test("CAS across two instances admits one writer per revision", () => {
    withRoot((root) => {
        const left = open(root);
        const right = open(root);
        try {
            left.store.decide(decision());
            conflict(() => right.store.decide(decision()));
            assert.throws(
                () => right.store.decide(decision({ expectedAssertionRevision: 1, state: "rejected" })),
                (error: unknown) => error instanceof ReviewError && error.code === "ReviewReasonRequired",
            );
            assert.equal(right.store.decide(decision({
                expectedAssertionRevision: 1, state: "rejected", reason: "cross-checked against page 2",
            })).assertionRevision, 2);
        } finally {
            left.store.close();
            right.store.close();
        }
    });
});

test("withdrawal requires a reason and keeps the full history", () => {
    withRoot((root) => {
        const { store } = open(root);
        try {
            store.decide(decision());
            assert.throws(
                () => store.withdraw({
                    sourceId: "source-1", edgeObjectId: edge, expectedAssertionRevision: 1,
                    reviewer, authorityEpoch: 7, decidedAt: at, reason: "",
                }),
                (error: unknown) => error instanceof ReviewError && error.code === "ReviewInvalid",
            );
            const withdrawn = store.withdraw({
                sourceId: "source-1", edgeObjectId: edge, expectedAssertionRevision: 1,
                reviewer, authorityEpoch: 7, decidedAt: at, reason: "schematic superseded",
            });
            assert.equal(withdrawn.assertionRevision, 2);
            assert.equal(withdrawn.contextDigest, "b".repeat(64));
            assert.equal(store.current("source-1", edge, reviewer), undefined);
            assert.deepEqual(store.history("source-1", edge, reviewer).map(entry => entry.state),
                ["confirmed", "withdrawn"]);
        } finally {
            store.close();
        }
    });
});

test("stale authority epoch and out-of-scope reviewers fail closed", () => {
    withRoot((root) => {
        const sources = new FileHardwareSourceStore(root);
        sources.register(input({ scope: { kind: "root-local", rootId: "root-1", principalIdentity: "dev" } }), at);
        const store = new FileEdgeReviewStore(root, sources, 7);
        try {
            assert.throws(
                () => store.decide(decision({ authorityEpoch: 6 })),
                (error: unknown) => error instanceof ReviewError && error.code === "ReviewAuthorityMismatch",
            );
            assert.throws(
                () => store.decide(decision({ reviewer: { rootId: "root-1", principalIdentity: "mallory" } })),
                (error: unknown) => error instanceof ReviewError && error.code === "ReviewSourceUnavailable",
            );
            assert.equal(store.current("source-1", edge, { rootId: "root-1", principalIdentity: "mallory" }), undefined);
            assert.deepEqual(store.history("source-1", edge, { rootId: "root-1", principalIdentity: "mallory" }), []);
        } finally {
            store.close();
        }
    });
});

test("open review readers and the gate observe another instance's committed revocation without a write", () => {
    withRoot((root) => {
        const content = new TextEncoder().encode(`(export (version D)
            (components (comp (ref U1) (value MCU) (footprint QFP)))
            (nets (net (code 1) (name VCC) (node (ref U1) (pin 1)))))`);
        const sources = new FileHardwareSourceStore(root);
        const source = sources.register(input({ contentDigest: createHash("sha256").update(content).digest("hex") }), at);
        const context = buildHardwareContext({ source, content, fileName: "board.net", revision: 1 });
        const edgeObjectId = context.edges[0]!.source.objectId;
        const writer = new FileEdgeReviewStore(root, sources, 7);
        const reader = () => new FileEdgeReviewStore(root, new FileHardwareSourceStore(root, { create: false }), 7, { create: false });
        const historyReader = reader();
        const gateReader = reader();
        try {
            writer.decide(decision({ edgeObjectId, contextDigest: context.digest }));
            assert.equal(writer.current(source.sourceId, edgeObjectId, reviewer)?.state, "confirmed");
            assert.equal(historyReader.history(source.sourceId, edgeObjectId, reviewer).length, 1);
            assert.equal(assertContextReviewed(context, gateReader, reviewer).contextDigest, context.digest);

            new FileHardwareSourceStore(root).revoke(source.sourceId, at, "license withdrawn");
            assert.throws(() => assertContextReviewed(context, gateReader, reviewer),
                (error: unknown) => error instanceof HardwareGateError && error.code === "ReviewIncomplete");
            assert.deepEqual(historyReader.history(source.sourceId, edgeObjectId, reviewer), []);
            assert.equal(writer.current(source.sourceId, edgeObjectId, reviewer), undefined);
        } finally {
            gateReader.close();
            historyReader.close();
            writer.close();
        }
    });
});

test("a revocation by another instance blocks a later decision", () => {
    withRoot((root) => {
        const { sources, store } = open(root);
        try {
            const revoker = new FileHardwareSourceStore(root);
            revoker.revoke("source-1", "2026-12-13T01:00:00.000Z", "license withdrawn");
            assert.throws(
                () => store.decide(decision()),
                (error: unknown) => error instanceof ReviewError && error.code === "ReviewSourceUnavailable",
            );
            assert.equal(store.current("source-1", edge, reviewer), undefined);
            assert.deepEqual(store.history("source-1", edge, reviewer), []);
            assert.equal(sources.get("source-1")?.status, "revoked");
        } finally {
            store.close();
        }
    });
});

test("a corrupt database fails closed instead of inventing an empty store", () => {
    withRoot((root) => {
        const { sources, store } = open(root);
        store.close();
        writeFileSync(join(root, "reviews.sqlite"), "not a sqlite database");
        assert.throws(
            () => new FileEdgeReviewStore(root, sources, 7),
            (error: unknown) => error instanceof ReviewError && error.code === "ReviewInvalid",
        );
    });
});

function legacyStore(root: string, changeSchema?: string) {
    const sources = new FileHardwareSourceStore(root);
    sources.register(input(), at);
    const path = join(root, "reviews.sqlite");
    const database = new DatabaseSync(path);
    try {
        database.exec(`CREATE TABLE edge_reviews (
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
        database.prepare(`INSERT INTO edge_reviews (
            source_id, edge_object_id, revision, context_revision, state, reviewer_root,
            reviewer_identity, authority_epoch, decided_at, reason, supersedes
        ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)`).run(
            "source-1", edge, 1, 1, "confirmed", reviewer.rootId, reviewer.principalIdentity, 7, at, null, null,
        );
        if (changeSchema) database.exec(changeSchema);
    } finally {
        database.close();
    }
    return { sources, path };
}

test("shared read commands show v1 history without migrating or admitting the old confirmation", () => {
    withRoot((root) => {
        const { path } = legacyStore(root);
        const before = readFileSync(path);
        const entries = readdirSync(root);
        const request = { storeDirectory: root, authorityEpoch: 7, reviewer, sourceId: "source-1", edgeObjectId: edge };
        const history = runHardwareReviewCommand({ ...request, operation: "history" });
        assert.ok(history.ok && history.operation === "history");
        assert.deepEqual(history.assertions, [{
            sourceId: "source-1", edgeObjectId: edge, assertionRevision: 1, contextRevision: 1,
            reviewer, authorityEpoch: 7, decidedAt: at, state: "confirmed",
        }]);
        assert.deepEqual(runHardwareReviewCommand({ ...request, operation: "current" }),
            { ok: true, operation: "current", assertion: null });
        const sourceEntries = readdirSync(join(root, "sources"));
        assert.deepEqual(runHardwareReviewCommand({ ...request, sourceId: "missing", operation: "history" }),
            { ok: true, operation: "history", assertions: [] });
        assert.deepEqual(readdirSync(join(root, "sources")), sourceEntries, "no lock file for a missing source");
        assert.deepEqual(readFileSync(path), before);
        assert.deepEqual(readdirSync(root), entries);
    });
});

test("malformed and future schemas are rejected without rewriting the database", () => {
    for (const change of ["PRAGMA user_version = 3", "PRAGMA user_version = 0",
        "ALTER TABLE edge_reviews RENAME COLUMN revision TO other_revision",
        "ALTER TABLE edge_reviews ADD COLUMN context_digest INTEGER; PRAGMA user_version = 2"]) {
        withRoot((root) => {
            const { sources, path } = legacyStore(root, change);
            const before = readFileSync(path);
            for (const create of [false, true]) {
                assert.throws(() => new FileEdgeReviewStore(root, sources, 7, { create }),
                    (error: unknown) => error instanceof ReviewError && error.code === "ReviewInvalid", change);
                assert.deepEqual(readFileSync(path), before);
            }
        });
    }
});

test("a blocked migration commit rolls back schema and data before a retry", () => {
    withRoot((root) => {
        const { path, sources } = legacyStore(root);
        const before = readFileSync(path);
        const reader = new DatabaseSync(path, { readOnly: true });
        try {
            reader.exec("BEGIN; SELECT * FROM edge_reviews;");
            conflict(() => new FileEdgeReviewStore(root, sources, 7));
        } finally {
            reader.close();
        }
        assert.deepEqual(readFileSync(path), before);
        const retry = new FileEdgeReviewStore(root, sources, 7);
        try {
            assert.equal(retry.history("source-1", edge, reviewer).length, 1);
            assert.equal(retry.current("source-1", edge, reviewer), undefined);
        } finally { retry.close(); }
    });
});

test("SQLite v1 history is preserved as unbound when migrated to v2", () => {
    withRoot((root) => {
        const { sources } = legacyStore(root);
        const reader = new FileEdgeReviewStore(root, sources, 7, { create: false });
        const migrated = new FileEdgeReviewStore(root, sources, 7);
        try {
            const history = migrated.history("source-1", edge, reviewer);
            assert.equal(history.length, 1);
            assert.equal(history[0]?.state, "confirmed");
            assert.equal(history[0]?.contextDigest, undefined);
            assert.equal(migrated.current("source-1", edge, reviewer), undefined);
            conflict(() => migrated.decide(decision()));
            assert.equal(migrated.decide(decision({ expectedAssertionRevision: 1 })).contextDigest, "b".repeat(64));
            assert.equal(reader.current("source-1", edge, reviewer)?.contextDigest, "b".repeat(64));
        } finally {
            reader.close();
            migrated.close();
        }

        const reopened = new FileEdgeReviewStore(root, sources, 7);
        try {
            const history = reopened.history("source-1", edge, reviewer);
            assert.equal(history.length, 2);
            assert.equal(history[0]?.contextDigest, undefined, "migration must not guess a digest for legacy evidence");
            assert.equal(history[1]?.contextDigest, "b".repeat(64));
        } finally {
            reopened.close();
        }
    });
});

test("the shared command decides, reads and rejects malformed requests", () => {
    withRoot((root) => {
        new FileHardwareSourceStore(root).register(input(), at);
        const base = {
            storeDirectory: root, authorityEpoch: 7, reviewer, sourceId: "source-1", edgeObjectId: edge,
            expectedAssertionRevision: 0, contextRevision: 1, contextDigest: "b".repeat(64), state: "confirmed", decidedAt: at,
        };
        const decided = runHardwareReviewCommand({ ...base, operation: "decide" });
        assert.equal(decided.ok, true);
        assert.equal(decided.ok && decided.operation === "decide" ? decided.assertion.assertionRevision : 0, 1);
        assert.equal(decided.ok && decided.operation === "decide" ? decided.assertion.contextDigest : undefined, "b".repeat(64));

        const current = runHardwareReviewCommand({ ...base, operation: "current" });
        assert.equal(current.ok && current.operation === "current" ? current.assertion?.state : undefined, "confirmed");

        const history = runHardwareReviewCommand({ ...base, operation: "history" });
        assert.equal(history.ok && history.operation === "history" ? history.assertions.length : 0, 1);

        const beforeRoot = readdirSync(root).sort();
        const beforeSources = readdirSync(join(root, "sources")).sort();
        const reread = runHardwareReviewCommand({ ...base, operation: "current" });
        assert.equal(reread.ok && reread.operation === "current" ? reread.assertion?.state : undefined, "confirmed");
        assert.deepEqual(readdirSync(root).sort(), beforeRoot, "read-only commands must not create root entries");
        assert.deepEqual(readdirSync(join(root, "sources")).sort(), beforeSources,
            "read-only commands must not create source-library entries");

        const noReason = runHardwareReviewCommand({
            ...base, operation: "withdraw", expectedAssertionRevision: 1,
        });
        assert.equal(noReason.ok, false);
        assert.equal(noReason.ok === false ? noReason.code : undefined, "ReviewInvalid");

        const unknown = runHardwareReviewCommand({ ...base, operation: "decide", extra: true });
        assert.equal(unknown.ok === false ? unknown.code : undefined, "ReviewCommandInvalid");

        const badDigest = runHardwareReviewCommand({ ...base, operation: "decide", contextDigest: "invalid" });
        assert.equal(badDigest.ok === false ? badDigest.code : undefined, "ReviewInvalid");

        const relative = runHardwareReviewCommand({ ...base, operation: "decide", storeDirectory: "relative" });
        assert.equal(relative.ok === false ? relative.code : undefined, "ReviewCommandInvalid");

        const missing = runHardwareReviewCommand({ ...base, operation: "decide", sourceId: "source-2" });
        assert.equal(missing.ok === false ? missing.code : undefined, "ReviewSourceUnavailable");

        const absent = join(root, "absent-store");
        const emptyHistory = runHardwareReviewCommand({
            ...base, storeDirectory: absent, operation: "history",
        });
        assert.equal(emptyHistory.ok && emptyHistory.operation === "history" ? emptyHistory.assertions.length : -1, 0);
        const emptyCurrent = runHardwareReviewCommand({
            ...base, storeDirectory: absent, operation: "current",
        });
        assert.equal(emptyCurrent.ok && emptyCurrent.operation === "current" ? emptyCurrent.assertion : "unexpected", null);
        assert.equal(existsSync(absent), false, "read-only commands must not create the store");

        const sourcesOnly = join(root, "sources-only");
        new FileHardwareSourceStore(sourcesOnly);
        const noDatabase = runHardwareReviewCommand({ ...base, storeDirectory: sourcesOnly, operation: "history" });
        assert.equal(noDatabase.ok && noDatabase.operation === "history" ? noDatabase.assertions.length : -1, 0);
        assert.equal(existsSync(join(sourcesOnly, "reviews.sqlite")), false);
    });
});
