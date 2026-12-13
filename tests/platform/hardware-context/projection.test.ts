import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { test } from "node:test";
import { buildHardwareContext, type HardwareContext } from "../../../packages/embedded-tools/src/hardware-context/context.ts";
import { projectVisibleHardwareContexts } from "../../../packages/embedded-tools/src/hardware-context/projection.ts";
import {
    HardwareSourceRegistry,
    type HardwareSourceScope,
} from "../../../packages/embedded-tools/src/hardware-context/sources.ts";

const text = [
    "(export (version D)",
    "  (components (comp (ref U1) (value MCU) (footprint QFP)))",
    "  (nets (net (code 1) (name VCC) (node (ref U1) (pin 1)))))",
].join("\n");
const encoder = new TextEncoder();
const hash = (value: Uint8Array): string => createHash("sha256").update(value).digest("hex");

function context(sourceId: string, scope: HardwareSourceScope, boardRevision = "rev-a"): HardwareContext {
    const registry = new HardwareSourceRegistry();
    const source = registry.register({
        sourceId,
        contentDigest: hash(encoder.encode(text)),
        format: "kicad-netlist",
        parserVersion: "kicad-netlist/1",
        project: "demo",
        target: "board",
        boardRevision,
        scope,
    }, "2026-12-12T00:00:00.000Z");
    return buildHardwareContext({
        source, content: encoder.encode(text), fileName: `${sourceId}.net`, revision: 1,
    });
}

const local = (rootId: string, principalIdentity: string): HardwareSourceScope =>
    ({ kind: "root-local", rootId, principalIdentity });

test("public and matching root-local contexts are visible; other principals are hidden", () => {
    const contexts = [
        context("public-1", { kind: "public" }),
        context("local-1", local("root-1", "dev")),
        context("local-2", local("root-2", "dev")),
        context("local-3", local("root-1", "other")),
    ];
    const visible = projectVisibleHardwareContexts(contexts, { rootId: "root-1", principalIdentity: "dev" });
    assert.deepEqual(visible.map((entry) => entry.source.sourceId), ["local-1", "public-1"]);
});

test("revocation tombstones hide even public contexts", () => {
    const contexts = [
        context("public-1", { kind: "public" }),
        context("local-1", local("root-1", "dev")),
    ];
    const visible = projectVisibleHardwareContexts(
        contexts,
        { rootId: "root-1", principalIdentity: "dev" },
        new Set(["public-1"]),
    );
    assert.deepEqual(visible.map((entry) => entry.source.sourceId), ["local-1"]);
});

test("projection sorts by target, board revision, source id and revision without mutating input", () => {
    const contexts = [
        context("b-source", { kind: "public" }, "rev-b"),
        context("a-source", { kind: "public" }, "rev-b"),
        context("a-source", { kind: "public" }, "rev-a"),
    ];
    const before = contexts.map((entry) => entry.source.sourceId);
    const visible = projectVisibleHardwareContexts(contexts, { rootId: "root-1", principalIdentity: "dev" });
    assert.deepEqual(visible.map((entry) => [entry.source.sourceId, entry.boardRevision]), [
        ["a-source", "rev-a"],
        ["a-source", "rev-b"],
        ["b-source", "rev-b"],
    ]);
    assert.deepEqual(contexts.map((entry) => entry.source.sourceId), before);
});
