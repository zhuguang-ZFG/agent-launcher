import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { test } from "node:test";
import { EdgeReviewStore, ReviewError } from "../../../packages/embedded-tools/src/hardware-context/review.ts";
import {
    HardwareSourceRegistry,
    type HardwareSourceScope,
} from "../../../packages/embedded-tools/src/hardware-context/sources.ts";

const at = "2026-12-12T00:00:00.000Z";
const reviewer = { rootId: "root-1", principalIdentity: "dev" };

function setup(scope: HardwareSourceScope = { kind: "public" }, authorityEpoch = 7) {
    const sources = new HardwareSourceRegistry();
    sources.register({
        sourceId: "source-1",
        contentDigest: "a".repeat(64),
        format: "kicad-netlist",
        parserVersion: "kicad-netlist/1",
        project: "demo",
        target: "board",
        boardRevision: "rev-a",
        scope,
    }, at);
    return { sources, store: new EdgeReviewStore(sources, authorityEpoch) };
}

function decision(overrides: Partial<Parameters<EdgeReviewStore["decide"]>[0]> = {}) {
    return {
        sourceId: "source-1",
        edgeObjectId: "edge:VCC:U1:1",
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

test("a first decision is visible and history is append-only", () => {
    const { store } = setup();
    const assertion = store.decide(decision());
    assert.equal(assertion.assertionRevision, 1);
    assert.equal(assertion.state, "confirmed");
    assert.equal(assertion.contextDigest, "b".repeat(64));
    assert.equal("supersedes" in assertion, false);
    assert.equal(store.current("source-1", "edge:VCC:U1:1", reviewer)?.state, "confirmed");
    assert.equal(store.history("source-1", "edge:VCC:U1:1", reviewer).length, 1);

    assertion.reviewer.principalIdentity = "mallory";
    assert.equal(store.current("source-1", "edge:VCC:U1:1", reviewer)?.reviewer.principalIdentity, "dev");
});

test("CAS admits one decision per revision and requires a reason to change state", () => {
    const { store } = setup();
    store.decide(decision());
    assert.throws(
        () => store.decide(decision()),
        (error: unknown) => error instanceof ReviewError && error.code === "ReviewConflict",
    );
    const second = store.decide(decision({ expectedAssertionRevision: 1 }));
    assert.equal(second.assertionRevision, 2);
    assert.equal(second.supersedes, 1);

    assert.throws(
        () => store.decide(decision({ expectedAssertionRevision: 2, state: "rejected" })),
        (error: unknown) => error instanceof ReviewError && error.code === "ReviewReasonRequired",
    );
    const third = store.decide(decision({ expectedAssertionRevision: 2, state: "rejected", reason: "pin conflicts with sheet 2" }));
    assert.equal(third.assertionRevision, 3);
    assert.equal(third.state, "rejected");
    assert.equal(store.current("source-1", "edge:VCC:U1:1", reviewer)?.state, "rejected");
});

test("stale authority epochs cannot write", () => {
    const { store } = setup({ kind: "public" }, 7);
    assert.throws(
        () => store.decide(decision({ authorityEpoch: 6 })),
        (error: unknown) => error instanceof ReviewError && error.code === "ReviewAuthorityMismatch",
    );
    assert.equal(store.history("source-1", "edge:VCC:U1:1", reviewer).length, 0);
});

test("root-local sources require the matching root and principal", () => {
    const { store } = setup({ kind: "root-local", rootId: "root-1", principalIdentity: "dev" });
    assert.throws(
        () => store.decide(decision({ reviewer: { rootId: "root-2", principalIdentity: "dev" } })),
        (error: unknown) => error instanceof ReviewError && error.code === "ReviewSourceUnavailable",
    );
    assert.throws(
        () => store.decide(decision({ reviewer: { rootId: "root-1", principalIdentity: "other" } })),
        (error: unknown) => error instanceof ReviewError && error.code === "ReviewSourceUnavailable",
    );
    assert.equal(store.current("source-1", "edge:VCC:U1:1", { rootId: "root-2", principalIdentity: "dev" }), undefined);
    assert.equal(store.decide(decision()).state, "confirmed");
});

test("revocation hides current and history and blocks new decisions", () => {
    const { sources, store } = setup();
    store.decide(decision());
    sources.revoke("source-1", at, "license withdrawn");
    assert.equal(store.current("source-1", "edge:VCC:U1:1", reviewer), undefined);
    assert.deepEqual(store.history("source-1", "edge:VCC:U1:1", reviewer), []);
    assert.throws(
        () => store.decide(decision({ expectedAssertionRevision: 1 })),
        (error: unknown) => error instanceof ReviewError && error.code === "ReviewSourceUnavailable",
    );
});

test("withdrawal is CAS-guarded and leaves an auditable history", () => {
    const { store } = setup();
    store.decide(decision());
    const withdrawn = store.withdraw({
        sourceId: "source-1",
        edgeObjectId: "edge:VCC:U1:1",
        expectedAssertionRevision: 1,
        reviewer,
        authorityEpoch: 7,
        decidedAt: at,
        reason: "source revision superseded",
    });
    assert.equal(withdrawn.state, "withdrawn");
    assert.equal(withdrawn.contextDigest, "b".repeat(64));
    assert.equal(withdrawn.assertionRevision, 2);
    assert.equal(store.current("source-1", "edge:VCC:U1:1", reviewer), undefined);
    const history = store.history("source-1", "edge:VCC:U1:1", reviewer);
    assert.deepEqual(history.map((entry) => entry.state), ["confirmed", "withdrawn"]);
    assert.throws(
        () => store.withdraw({
            sourceId: "source-1",
            edgeObjectId: "edge:VCC:U1:1",
            expectedAssertionRevision: 2,
            reviewer,
            authorityEpoch: 7,
            decidedAt: at,
            reason: "again",
        }),
        (error: unknown) => error instanceof ReviewError && error.code === "ReviewConflict",
    );
});

test("NUL-containing ids cannot collide across sources", () => {
    const sources = new HardwareSourceRegistry();
    const register = (sourceId: string, scope: HardwareSourceScope) => sources.register({
        sourceId,
        contentDigest: createHash("sha256").update(sourceId).digest("hex"),
        format: "kicad-netlist",
        parserVersion: "kicad-netlist/1",
        project: "demo",
        target: "board",
        boardRevision: "rev-a",
        scope,
    }, at);
    register("source", { kind: "root-local", rootId: "root-1", principalIdentity: "dev" });
    register("source\u0000edge", { kind: "root-local", rootId: "root-2", principalIdentity: "other" });
    const store = new EdgeReviewStore(sources, 7);
    store.decide({
        sourceId: "source",
        edgeObjectId: "edge\u0000x",
        expectedAssertionRevision: 0,
        contextRevision: 1,
        contextDigest: "b".repeat(64),
        state: "confirmed",
        reviewer,
        authorityEpoch: 7,
        decidedAt: at,
    });
    const other = { rootId: "root-2", principalIdentity: "other" };
    assert.deepEqual(store.history("source\u0000edge", "x", other), []);
    const second = store.decide({
        sourceId: "source\u0000edge",
        edgeObjectId: "x",
        expectedAssertionRevision: 0,
        contextRevision: 1,
        contextDigest: "c".repeat(64),
        state: "confirmed",
        reviewer: other,
        authorityEpoch: 7,
        decidedAt: at,
    });
    assert.equal(second.assertionRevision, 1);
});

test("malformed decisions fail closed", () => {
    const { store } = setup();
    const bad = [
        decision({ expectedAssertionRevision: -1 }),
        decision({ contextRevision: 0 }),
        decision({ contextDigest: "bad-digest" }),
        decision({ contextDigest: "B".repeat(64) }),
        decision({ state: "unreviewed" as never }),
        decision({ reviewer: { rootId: "", principalIdentity: "dev" } }),
        decision({ decidedAt: " " }),
        decision({ reason: " " }),
        decision({ authorityEpoch: 0 }),
    ];
    for (const value of bad) {
        assert.throws(
            () => store.decide(value),
            (error: unknown) => error instanceof ReviewError && error.code === "ReviewInvalid",
        );
    }
});
