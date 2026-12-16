import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";
import { buildCoverageManifest } from "../../../packages/embedded-tools/src/hardware-context/coverage.ts";
import { test } from "node:test";
import { canonicalize } from "../../../packages/contracts/src/index.ts";
import { buildHardwareContext, type HardwareContext } from "../../../packages/embedded-tools/src/hardware-context/context.ts";
import { assertContextReviewed, HardwareGateError } from "../../../packages/embedded-tools/src/hardware-context/gate.ts";
import { EdgeReviewStore } from "../../../packages/embedded-tools/src/hardware-context/review.ts";
import {
    HardwareSourceRegistry,
    type HardwareSourceScope,
} from "../../../packages/embedded-tools/src/hardware-context/sources.ts";

const at = "2026-12-12T00:00:00.000Z";
const encoder = new TextEncoder();
const reviewer = { rootId: "root-1", principalIdentity: "dev" };
const text = [
    "(export (version D)",
    "  (components (comp (ref U1) (value MCU) (footprint QFP)))",
    "  (nets (net (code 1) (name VCC) (node (ref U1) (pin 1)))))",
].join("\n");

function fixture(scope: HardwareSourceScope = { kind: "public" }, sourceText = text) {
    const sources = new HardwareSourceRegistry();
    const source = sources.register({
        sourceId: "source-1",
        contentDigest: createHash("sha256").update(sourceText).digest("hex"),
        format: "kicad-netlist",
        parserVersion: "kicad-netlist/1",
        project: "demo",
        target: "board",
        boardRevision: "rev-a",
        scope,
    }, at);
    const context = buildHardwareContext({
        source, content: encoder.encode(sourceText), fileName: "board.net", revision: 1,
    });
    return { sources, context, reviews: new EdgeReviewStore(sources, 7) };
}

function resignContext(context: HardwareContext, patch: Partial<HardwareContext>): HardwareContext {
    const next = { ...context, ...patch };
    const { digest: ignored, ...body } = next;
    void ignored;
    return { ...next, digest: createHash("sha256").update(canonicalize(body)).digest("hex") };
}

function review(
    reviews: EdgeReviewStore,
    context: HardwareContext,
    state: "confirmed" | "rejected",
    contextRevision = context.revision,
) {
    for (const edge of context.edges) {
        reviews.decide({
            sourceId: context.source.sourceId,
            edgeObjectId: edge.source.objectId,
            expectedAssertionRevision: 0,
            contextRevision,
            contextDigest: context.digest,
            state,
            reviewer,
            authorityEpoch: 7,
            decidedAt: at,
        });
    }
}

test("E17 schematic review requires coverage and a one-to-one binding of mapped pins and edges", () => {
    const fileName = "mapping.kicad_sch";
    const content = readFileSync(new URL("../embedded-tools/fixtures/hardware-context/schematic/" + fileName, import.meta.url));
    const sources = new HardwareSourceRegistry();
    const source = sources.register({
        sourceId: "mapped", contentDigest: createHash("sha256").update(content).digest("hex"),
        format: "kicad-schematic", parserVersion: "kicad-schematic/2", project: "demo",
        target: "board", boardRevision: "rev-a", scope: { kind: "public" },
    }, at);
    const context = buildHardwareContext({ source, content, fileName, revision: 1 });
    const reviews = new EdgeReviewStore(sources, 7);
    review(reviews, context, "confirmed");
    const coverage = buildCoverageManifest(source, context);
    assert.equal(assertContextReviewed(context, reviews, reviewer, coverage).reviewedEdges, 1);
    const incomplete = (e: unknown) => e instanceof HardwareGateError && e.code === "ContextIncomplete";
    assert.throws(() => assertContextReviewed(context, reviews, reviewer), incomplete);
    assert.throws(() => assertContextReviewed(context, reviews, reviewer, { ...coverage, objects: [] }), incomplete);
    const pin = context.pins![0]!;
    const { mapping, ...unmapped } = pin;
    const edge = context.edges[0]!;
    const changes: Partial<HardwareContext>[] = [
        { pins: [] }, { pins: [unmapped] }, { pins: [{ ...pin, status: "unknown" }] },
        { pins: [{ ...pin, sourceId: "other" }] }, { pins: [{ ...pin, connection: "unconnected" }] },
        { pins: [{ ...pin, mapping: { ...mapping!, unit: 2 } }] },
        { pins: [{ ...pin, componentObjectId: "symbol:missing" }] },
        { edges: [{ ...edge, netCode: "wrong" }] }, { edges: [{ ...edge, pinObjectId: "pin:other" }] },
        { edges: [{ ...edge, unit: 2 }] }, { components: [{ ...context.components[0]!, status: "partial" }] },
        { pins: [pin, { ...pin, number: "2", source: { ...pin.source, objectId: "pin:other" } }] },
    ];
    for (const change of changes) {
        const changed = resignContext(context, change);
        const approved = new EdgeReviewStore(sources, 7);
        review(approved, changed, "confirmed");
        const manifest = buildCoverageManifest(source, changed);
        assert.throws(() => assertContextReviewed(changed, approved, reviewer, manifest), incomplete, JSON.stringify(change));
    }
});

test("gate returns a receipt only when every edge is confirmed at this revision", () => {
    const { context, reviews } = fixture();
    review(reviews, context, "confirmed");
    const receipt = assertContextReviewed(context, reviews, reviewer);
    assert.deepEqual(receipt, {
        contextDigest: context.digest,
        sourceId: "source-1",
        target: "board",
        boardRevision: "rev-a",
        revision: 1,
        reviewedEdges: 1,
    });
});

test("missing, rejected, withdrawn and stale reviews fail closed", () => {
    const missing = fixture();
    assert.throws(
        () => assertContextReviewed(missing.context, missing.reviews, reviewer),
        (error: unknown) => error instanceof HardwareGateError && error.code === "ReviewIncomplete",
    );

    const rejected = fixture();
    review(rejected.reviews, rejected.context, "rejected");
    assert.throws(
        () => assertContextReviewed(rejected.context, rejected.reviews, reviewer),
        (error: unknown) => error instanceof HardwareGateError && error.code === "ReviewIncomplete",
    );

    const withdrawn = fixture();
    review(withdrawn.reviews, withdrawn.context, "confirmed");
    for (const edge of withdrawn.context.edges) {
        withdrawn.reviews.withdraw({
            sourceId: withdrawn.context.source.sourceId,
            edgeObjectId: edge.source.objectId,
            expectedAssertionRevision: 1,
            reviewer,
            authorityEpoch: 7,
            decidedAt: at,
            reason: "superseded",
        });
    }
    assert.throws(
        () => assertContextReviewed(withdrawn.context, withdrawn.reviews, reviewer),
        (error: unknown) => error instanceof HardwareGateError && error.code === "ReviewIncomplete",
    );

    const stale = fixture();
    review(stale.reviews, stale.context, "confirmed", stale.context.revision + 1);
    assert.throws(
        () => assertContextReviewed(stale.context, stale.reviews, reviewer),
        (error: unknown) => error instanceof HardwareGateError && error.code === "ReviewIncomplete",
    );
});

test("partial or failed contexts never pass even when reviewed", () => {
    const partialText = [
        "(export (version D)",
        "  (components (comp (ref U1) (value MCU) (footprint QFP)))",
        "  (nets (net (code 1) (name VCC) (node (ref U2) (pin 1)))))",
    ].join("\n");
    const partial = fixture({ kind: "public" }, partialText);
    assert.equal(partial.context.edges[0]?.status, "partial");
    review(partial.reviews, partial.context, "confirmed");
    assert.throws(
        () => assertContextReviewed(partial.context, partial.reviews, reviewer),
        (error: unknown) => error instanceof HardwareGateError && error.code === "ContextIncomplete",
    );

    const failed = fixture({ kind: "public" }, "(export (version D) (components (comp (ref U1))))");
    assert.equal(failed.context.status, "failed");
    assert.throws(
        () => assertContextReviewed(failed.context, failed.reviews, reviewer),
        (error: unknown) => error instanceof HardwareGateError && error.code === "ContextIncomplete",
    );
});

test("unresolved hierarchical sheets and ports block reviewed-context admission", () => {
    const { context, reviews } = fixture();
    review(reviews, context, "confirmed");
    const withUnresolvedSheet = resignContext(context, {
        childSheets: [{
            uuid: "sheet-1",
            name: "child",
            file: "child.kicad_sch",
            status: "partial",
            source: { file: "root.kicad_sch", line: 12, objectId: "sheet:sheet-1", sheetPath: "/" },
            sourceId: context.source.sourceId,
            pins: [{
                uuid: "port-1",
                name: "SIGNAL",
                electricalType: "input",
                status: "partial",
                source: { file: "root.kicad_sch", line: 13, objectId: "sheet-pin:port-1", sheetPath: "/" },
                sourceId: context.source.sourceId,
            }],
        }],
    });
    assert.throws(
        () => assertContextReviewed(withUnresolvedSheet, reviews, reviewer),
        (error: unknown) => error instanceof HardwareGateError && error.code === "ContextIncomplete",
    );
});

test("empty or duplicated edges and unauthorized reviewers fail closed", () => {
    const empty = fixture();
    assert.throws(
        () => assertContextReviewed(resignContext(empty.context, { edges: [] }), empty.reviews, reviewer),
        (error: unknown) => error instanceof HardwareGateError && error.code === "ReviewIncomplete",
    );

    const duplicated = fixture();
    review(duplicated.reviews, duplicated.context, "confirmed");
    const edge = duplicated.context.edges[0]!;
    assert.throws(
        () => assertContextReviewed(resignContext(duplicated.context, { edges: [edge, { ...edge }] }), duplicated.reviews, reviewer),
        (error: unknown) => error instanceof HardwareGateError && error.code === "ContextIncomplete",
    );

    const local = fixture({ kind: "root-local", rootId: "root-1", principalIdentity: "dev" });
    review(local.reviews, local.context, "confirmed");
    assert.throws(
        () => assertContextReviewed(local.context, local.reviews, { rootId: "root-2", principalIdentity: "dev" }),
        (error: unknown) => error instanceof HardwareGateError && error.code === "ReviewIncomplete",
    );
});

test("gate rejects stale or inconsistently bound contexts before review lookup", () => {
    const { context, reviews } = fixture();
    review(reviews, context, "confirmed");

    assert.throws(
        () => assertContextReviewed({ ...context, revision: context.revision + 1 }, reviews, reviewer),
        (error: unknown) => error instanceof HardwareGateError && error.code === "GateInvalid",
    );

    const foreignEdge = resignContext(context, {
        edges: [{ ...context.edges[0]!, sourceId: "source-2" }],
    });
    assert.throws(
        () => assertContextReviewed(foreignEdge, reviews, reviewer),
        (error: unknown) => error instanceof HardwareGateError && error.code === "ContextIncomplete",
    );

    const foreignComponent = resignContext(context, {
        components: [{ ...context.components[0]!, sourceId: "source-2" }],
    });
    assert.throws(
        () => assertContextReviewed(foreignComponent, reviews, reviewer),
        (error: unknown) => error instanceof HardwareGateError && error.code === "ContextIncomplete",
    );

    const foreignNet = resignContext(context, {
        nets: [{ ...context.nets[0]!, sourceId: "source-2" }],
    });
    assert.throws(
        () => assertContextReviewed(foreignNet, reviews, reviewer),
        (error: unknown) => error instanceof HardwareGateError && error.code === "ContextIncomplete",
    );

    const foreignTarget = resignContext(context, { target: "other-board" });
    assert.throws(
        () => assertContextReviewed(foreignTarget, reviews, reviewer),
        (error: unknown) => error instanceof HardwareGateError && error.code === "GateInvalid",
    );
});

test("a review of an earlier digest cannot admit a changed context at the same revision", () => {
    const { context, reviews } = fixture();
    review(reviews, context, "confirmed");
    const changed = resignContext(context, {
        components: [{ ...context.components[0]!, value: "Different MCU" }],
    });
    assert.equal(changed.revision, context.revision);
    assert.notEqual(changed.digest, context.digest);
    assert.throws(
        () => assertContextReviewed(changed, reviews, reviewer),
        (error: unknown) => error instanceof HardwareGateError && error.code === "ReviewIncomplete",
    );
});
