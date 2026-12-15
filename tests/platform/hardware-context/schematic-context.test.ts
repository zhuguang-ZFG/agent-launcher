import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";
import { test } from "node:test";
import { validateContract } from "../../../packages/contracts/src/index.ts";
import { buildHardwareContext, hardwareContextDigestMatches } from "../../../packages/embedded-tools/src/hardware-context/context.ts";
import { HardwareSourceRegistry } from "../../../packages/embedded-tools/src/hardware-context/sources.ts";
import { assertCoverageClosed, buildCoverageManifest, CoverageError } from "../../../packages/embedded-tools/src/hardware-context/coverage.ts";

const fileName = "root.kicad_sch";
const file = new URL(`../embedded-tools/fixtures/hardware-context/schematic/${fileName}`, import.meta.url);
const content = readFileSync(file);
const sourceId = "fixture-root-sheet";

function source(scope = { kind: "root-local" as const, rootId: "root-a", principalIdentity: "alice" }) {
    return new HardwareSourceRegistry().register({
        sourceId,
        contentDigest: createHash("sha256").update(content).digest("hex"),
        format: "kicad-schematic",
        parserVersion: "kicad-schematic/2",
        project: "synthetic-e17",
        target: "board-a",
        boardRevision: "rev-a",
        scope,
    }, "2026-12-14T00:00:00.000Z");
}

test("HardwareContext builds a digest-bound native schematic topology through source admission", () => {
    const context = buildHardwareContext({
        source: source(),
        content,
        fileName,
        revision: 3,
    });

    assert.equal(context.status, "parsed");
    assert.equal(context.source.format, "kicad-schematic");
    assert.equal(context.source.parserVersion, "kicad-schematic/2");
    assert.ok(hardwareContextDigestMatches(context));
    assert.equal(context.components.filter((component) => component.ref === "U1").length, 2);
    assert.equal(context.pins?.length, 2);
    assert.ok(context.pins?.every((pin) => pin.source.sheetPath === "/"));
    assert.ok(context.edges.every((edge) => edge.source.sheetPath === "/"));
    assert.equal(context.childSheets?.length, 1);
    assert.equal(context.childSheets?.[0]?.file, "child.kicad_sch");
    assert.equal(context.childSheets?.[0]?.name, "child");
    assert.equal(context.childSheets?.[0]?.status, "partial");
    assert.equal(context.childSheets?.[0]?.pins[0]?.name, "CHILD_SIG");
    assert.doesNotThrow(() => validateContract("HardwareContext", context));

    const sourceSnapshot = source();
    const coverage = buildCoverageManifest(sourceSnapshot, context);
    assert.equal(coverage.objects.find((object) => object.kind === "sheet")?.state, "unresolved");
    assert.throws(() => assertCoverageClosed(coverage, context), (error: unknown) =>
        error instanceof CoverageError && error.code === "CoverageIncomplete");
});

test("schematic contexts are isolated by source identity and user scope under parallel construction", async () => {
    const aliceSource = source({ kind: "root-local", rootId: "root-alice", principalIdentity: "alice" });
    const bobSource = new HardwareSourceRegistry().register({
        ...aliceSource,
        sourceId: "fixture-root-sheet-bob",
        scope: { kind: "root-local", rootId: "root-bob", principalIdentity: "bob" },
    }, "2026-12-14T00:00:00.000Z");
    const [alice, bob] = await Promise.all([
        Promise.resolve().then(() => buildHardwareContext({ source: aliceSource, content, fileName, revision: 3 })),
        Promise.resolve().then(() => buildHardwareContext({ source: bobSource, content, fileName, revision: 3 })),
    ]);

    assert.notEqual(alice.digest, bob.digest);
    assert.equal(alice.source.scope.kind, "root-local");
    assert.equal(bob.source.scope.kind, "root-local");
    assert.equal(alice.components[0]?.sourceId, alice.source.sourceId);
    assert.equal(bob.components[0]?.sourceId, bob.source.sourceId);
    assert.ok(alice.edges.every((edge) => edge.sourceId === alice.source.sourceId));
    assert.ok(bob.edges.every((edge) => edge.sourceId === bob.source.sourceId));
});
