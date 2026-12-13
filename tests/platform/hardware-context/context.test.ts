import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { test } from "node:test";
import { buildHardwareContext, HardwareContextError } from "../../../packages/embedded-tools/src/hardware-context/context.ts";
import { HardwareSourceRegistry, type HardwareSourceInput, type HardwareSourceSnapshot } from "../../../packages/embedded-tools/src/hardware-context/sources.ts";

const valid = [
    "(export (version D)",
    "  (components (comp (ref U1) (value MCU) (footprint QFP-48)))",
    "  (nets (net (code 1) (name VCC) (node (ref U1) (pin 1)))))",
].join("\n");

const encoder = new TextEncoder();
const bytes = (text: string): Uint8Array => encoder.encode(text);
const hash = (value: Uint8Array): string => createHash("sha256").update(value).digest("hex");

function activeSource(text = valid, overrides: Partial<HardwareSourceInput> = {}): HardwareSourceSnapshot {
    const registry = new HardwareSourceRegistry();
    return registry.register({
        sourceId: "source-1",
        contentDigest: hash(bytes(text)),
        format: "kicad-netlist",
        parserVersion: "kicad-netlist/1",
        project: "demo",
        target: "board",
        boardRevision: "rev-a",
        scope: { kind: "root-local", rootId: "root-1", principalIdentity: "dev" },
        ...overrides,
    }, "2026-12-12T00:00:00.000Z");
}

function build(source: HardwareSourceSnapshot, text: string, revision = 1, fileName = "board.net") {
    return buildHardwareContext({ source, content: bytes(text), fileName, revision });
}

test("context preserves source-addressed facts and parse diagnostics", () => {
    const context = build(activeSource(), valid);
    assert.equal(context.status, "parsed");
    assert.equal(context.schemaVersion, 1);
    assert.equal(context.target, "board");
    assert.equal(context.boardRevision, "rev-a");
    assert.equal(context.revision, 1);
    assert.equal(context.source.sourceId, "source-1");
    assert.equal(context.source.scope.kind, "root-local");
    assert.match(context.digest, /^[0-9a-f]{64}$/u);
    assert.equal(context.source.contentDigest, hash(bytes(valid)));

    assert.equal(context.components.length, 1);
    assert.equal(context.components[0]?.sourceId, "source-1");
    assert.equal(context.components[0]?.source.file, "board.net");
    assert.equal(context.components[0]?.source.objectId, "component:U1");
    assert.equal(context.nets[0]?.sourceId, "source-1");
    assert.equal(context.edges[0]?.source.objectId, "edge:1:U1:1");
    assert.deepEqual(context.diagnostics, []);

    assert.equal(build(activeSource(), valid).digest, context.digest);
});

test("source digest and parser version are bound before parsing", () => {
    const mismatched = activeSource("different bytes");
    assert.throws(
        () => build(mismatched, valid),
        (error: unknown) => error instanceof HardwareContextError && error.code === "ContextMismatch",
    );
    const oldParser = activeSource(valid, { parserVersion: "kicad-netlist/0" });
    assert.throws(
        () => build(oldParser, valid),
        (error: unknown) => error instanceof HardwareContextError && error.code === "ContextMismatch",
    );
});

test("failed parses still produce a failed context with diagnostics", () => {
    const broken = "(export (version D) (components (comp (ref U1))))";
    const context = build(activeSource(broken, { boardRevision: "rev-b" }), broken, 2);
    assert.equal(context.status, "failed");
    assert.equal(context.boardRevision, "rev-b");
    assert.ok(context.diagnostics.some((entry) => entry.sourceId === "source-1"));
});

test("partial facts keep their original status and unknown-field diagnostic", () => {
    const partial = [
        "(export (version D)",
        "  (components (comp (ref U1) (value MCU) (footprint QFP) (mystery x)))",
        "  (nets (net (code 1) (name VCC) (node (ref U1) (pin 1)))))",
    ].join("\n");
    const context = build(activeSource(partial), partial, 1, "partial.net");
    assert.equal(context.components[0]?.status, "partial");
    assert.ok(context.diagnostics.some((entry) => entry.code === "unknown-field" && entry.severity === "warning"));
});

test("revoked sources and invalid inputs cannot produce a context", () => {
    const registry = new HardwareSourceRegistry();
    const registered = registry.register({
        sourceId: "source-1",
        contentDigest: hash(bytes(valid)),
        format: "kicad-netlist",
        parserVersion: "kicad-netlist/1",
        project: "demo",
        target: "board",
        boardRevision: "rev-a",
        scope: { kind: "public" },
    }, "2026-12-12T00:00:00.000Z");
    const revoked = registry.revoke("source-1", "2026-12-12T00:01:00.000Z");
    assert.equal(build(registered, valid).status, "parsed");
    assert.throws(
        () => build(revoked, valid),
        (error: unknown) => error instanceof HardwareContextError && error.code === "ContextInvalid",
    );
    assert.throws(
        () => build(registered, valid, 0),
        (error: unknown) => error instanceof HardwareContextError && error.code === "ContextInvalid",
    );
    assert.throws(
        () => build(registered, valid, 1, " "),
        (error: unknown) => error instanceof HardwareContextError && error.code === "ContextInvalid",
    );
    assert.throws(
        () => buildHardwareContext({
            source: registered, content: "text" as never, fileName: "board.net", revision: 1,
        }),
        (error: unknown) => error instanceof HardwareContextError && error.code === "ContextInvalid",
    );
});
