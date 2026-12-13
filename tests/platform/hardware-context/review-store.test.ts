import assert from "node:assert/strict";
import { existsSync, mkdtempSync, readdirSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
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
            assert.equal(second.store.history("source-1", edge, reviewer).length, 1);
            assert.equal(second.store.decide(decision({
                expectedAssertionRevision: 1, state: "rejected", reason: "net name contradicts the datasheet",
            })).assertionRevision, 2);
            assert.deepEqual(second.store.history("source-1", edge, reviewer).map(entry => entry.state),
                ["confirmed", "rejected"]);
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

test("the shared command decides, reads and rejects malformed requests", () => {
    withRoot((root) => {
        new FileHardwareSourceStore(root).register(input(), at);
        const base = {
            storeDirectory: root, authorityEpoch: 7, reviewer, sourceId: "source-1", edgeObjectId: edge,
            expectedAssertionRevision: 0, contextRevision: 1, state: "confirmed", decidedAt: at,
        };
        const decided = runHardwareReviewCommand({ ...base, operation: "decide" });
        assert.equal(decided.ok, true);
        assert.equal(decided.ok && decided.operation === "decide" ? decided.assertion.assertionRevision : 0, 1);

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
