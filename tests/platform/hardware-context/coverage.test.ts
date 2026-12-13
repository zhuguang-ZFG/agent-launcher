import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { test } from "node:test";
import { canonicalize } from "../../../packages/contracts/src/index.ts";
import { buildHardwareContext } from "../../../packages/embedded-tools/src/hardware-context/context.ts";
import type { HardwareContext } from "../../../packages/embedded-tools/src/hardware-context/context.ts";
import {
    assertCoverageClosed,
    buildCoverageManifest,
    CoverageError,
    type HardwareCoverageManifest,
} from "../../../packages/embedded-tools/src/hardware-context/coverage.ts";
import { HardwareSourceRegistry } from "../../../packages/embedded-tools/src/hardware-context/sources.ts";

const at = "2026-12-12T00:00:00.000Z";
const encoder = new TextEncoder();
const text = [
    "(export (version D)",
    "  (components (comp (ref U1) (value MCU) (footprint QFP)))",
    "  (nets (net (code 1) (name VCC) (node (ref U1) (pin 1)))))",
].join("\n");

function fixture(sourceText = text) {
    const sources = new HardwareSourceRegistry();
    const source = sources.register({
        sourceId: "source-1",
        contentDigest: createHash("sha256").update(sourceText).digest("hex"),
        format: "kicad-netlist",
        parserVersion: "kicad-netlist/1",
        project: "demo",
        target: "board",
        boardRevision: "rev-a",
        scope: { kind: "public" },
    }, at);
    const context = buildHardwareContext({
        source, content: encoder.encode(sourceText), fileName: "board.net", revision: 1,
    });
    return { source, context, manifest: buildCoverageManifest(source, context) };
}

function resignContext(context: HardwareContext, patch: Partial<HardwareContext>): HardwareContext {
    const next = { ...context, ...patch };
    const { digest: ignored, ...body } = next;
    void ignored;
    return { ...next, digest: createHash("sha256").update(canonicalize(body)).digest("hex") };
}

function resign(manifest: HardwareCoverageManifest, objects: HardwareCoverageManifest["objects"]): HardwareCoverageManifest {
    const unsigned = {
        schemaVersion: manifest.schemaVersion,
        sourceId: manifest.sourceId,
        contentDigest: manifest.contentDigest,
        parserVersion: manifest.parserVersion,
        objects,
    };
    return { ...unsigned, digest: createHash("sha256").update(canonicalize(unsigned)).digest("hex") };
}

test("a complete manifest closes over every fact and returns a receipt", () => {
    const { context, manifest } = fixture();
    assert.deepEqual(manifest.objects.map((entry) => [entry.kind, entry.state]), [
        ["component", "included"],
        ["net", "included"],
        ["edge", "included"],
    ]);
    const receipt = assertCoverageClosed(manifest, context);
    assert.equal(receipt.includedObjects, 3);
    assert.equal(receipt.manifestDigest, manifest.digest);
});

test("omitted, duplicated, unresolved or extra included objects fail closed", () => {
    const { context, manifest } = fixture();
    const edge = manifest.objects.find((entry) => entry.kind === "edge")!;
    assert.throws(
        () => assertCoverageClosed(resign(manifest, manifest.objects.filter((entry) => entry !== edge)), context),
        (error: unknown) => error instanceof CoverageError && error.code === "CoverageIncomplete",
    );
    assert.throws(
        () => assertCoverageClosed(resign(manifest, [...manifest.objects, edge]), context),
        (error: unknown) => error instanceof CoverageError && error.code === "CoverageIncomplete",
    );
    assert.throws(
        () => assertCoverageClosed(resign(manifest, [...manifest.objects, {
            objectId: "page:1", kind: "edge", state: "unresolved", reason: "page not parsed",
        }]), context),
        (error: unknown) => error instanceof CoverageError && error.code === "CoverageIncomplete",
    );
    assert.throws(
        () => assertCoverageClosed(resign(manifest, [...manifest.objects, {
            objectId: "edge:extra", kind: "edge", state: "included",
        }]), context),
        (error: unknown) => error instanceof CoverageError && error.code === "CoverageIncomplete",
    );
});

test("partial facts and failed contexts cannot be closed", () => {
    const partialText = [
        "(export (version D)",
        "  (components (comp (ref U1) (value MCU) (footprint QFP)))",
        "  (nets (net (code 1) (name VCC) (node (ref U2) (pin 1)))))",
    ].join("\n");
    const partial = fixture(partialText);
    assert.equal(partial.manifest.objects.find((entry) => entry.kind === "edge")?.state, "unresolved");
    assert.throws(
        () => assertCoverageClosed(partial.manifest, partial.context),
        (error: unknown) => error instanceof CoverageError && error.code === "CoverageIncomplete",
    );

    const failed = fixture("(export (version D) (components (comp (ref U1))))");
    assert.throws(
        () => assertCoverageClosed(failed.manifest, failed.context),
        (error: unknown) => error instanceof CoverageError && error.code === "CoverageIncomplete",
    );
});

test("duplicate context fact identities cannot share one manifest entry", () => {
    const { context, manifest } = fixture();
    const edge = context.edges[0]!;
    const duplicateContext = resignContext(context, { edges: [edge, { ...edge, source: { ...edge.source } }] });
    const edgeEntry = manifest.objects.find((entry) => entry.kind === "edge")!;
    const oneEntry = resign(manifest, manifest.objects.filter((entry) => entry.kind !== "edge" || entry === edgeEntry));
    assert.throws(
        () => assertCoverageClosed(oneEntry, duplicateContext),
        (error: unknown) => error instanceof CoverageError && error.code === "CoverageIncomplete",
    );
});

test("digest and source identity are rechecked", () => {
    const { context, manifest } = fixture();
    const tampered: HardwareCoverageManifest = {
        ...manifest,
        objects: [...manifest.objects, { objectId: "edge:extra", kind: "edge", state: "included" }],
    };
    assert.throws(
        () => assertCoverageClosed(tampered, context),
        (error: unknown) => error instanceof CoverageError && error.code === "CoverageInvalid",
    );
    const other = fixture(text.replace("VCC", "GND"));
    assert.throws(
        () => assertCoverageClosed(manifest, other.context),
        (error: unknown) => error instanceof CoverageError && error.code === "CoverageInvalid",
    );
});

test("coverage rechecks the context digest and every context/source binding", () => {
    const { context, manifest } = fixture();
    const stale = { ...context, revision: context.revision + 1 };
    assert.throws(
        () => assertCoverageClosed(manifest, stale),
        (error: unknown) => error instanceof CoverageError && error.code === "CoverageInvalid",
    );

    const foreignFact = resignContext(context, {
        components: [{ ...context.components[0]!, sourceId: "source-2" }],
    });
    assert.throws(
        () => assertCoverageClosed(manifest, foreignFact),
        (error: unknown) => error instanceof CoverageError && error.code === "CoverageInvalid",
    );

    const foreignTarget = resignContext(context, { target: "other-board" });
    assert.throws(
        () => assertCoverageClosed(manifest, foreignTarget),
        (error: unknown) => error instanceof CoverageError && error.code === "CoverageInvalid",
    );

    const foreignRevision = resignContext(context, { boardRevision: "rev-b" });
    assert.throws(
        () => assertCoverageClosed(manifest, foreignRevision),
        (error: unknown) => error instanceof CoverageError && error.code === "CoverageInvalid",
    );
});

test("excluded extras need a reason and do not block closure", () => {
    const { context, manifest } = fixture();
    const excluded = resign(manifest, [...manifest.objects, {
        objectId: "component:LOGO", kind: "component", state: "excluded", reason: "graphic, not electrical",
    }]);
    assert.equal(assertCoverageClosed(excluded, context).includedObjects, 3);
    assert.throws(
        () => assertCoverageClosed(resign(manifest, [...manifest.objects, {
            objectId: "component:LOGO", kind: "component", state: "excluded",
        }]), context),
        (error: unknown) => error instanceof CoverageError && error.code === "CoverageIncomplete",
    );
});
