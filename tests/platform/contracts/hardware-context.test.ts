import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { test } from "node:test";
import {
    loadContractRegistry,
    validateContract,
    type HardwareContext as WireHardwareContext,
    type HardwareCoverageManifest as WireCoverageManifest,
} from "../../../packages/contracts/src/index.ts";
import { buildHardwareContext } from "../../../packages/embedded-tools/src/hardware-context/context.ts";
import { buildCoverageManifest } from "../../../packages/embedded-tools/src/hardware-context/coverage.ts";
import { HardwareSourceRegistry } from "../../../packages/embedded-tools/src/hardware-context/sources.ts";

const at = "2026-12-12T00:00:00.000Z";
const encoder = new TextEncoder();
const text = [
    "(export (version D)",
    "  (components (comp (ref U1) (value MCU) (footprint QFP)))",
    "  (nets (net (code 1) (name VCC) (node (ref U1) (pin 1)))))",
].join("\n");

function fixture() {
    const sources = new HardwareSourceRegistry();
    const source = sources.register({
        sourceId: "source-1",
        contentDigest: createHash("sha256").update(text).digest("hex"),
        format: "kicad-netlist",
        parserVersion: "kicad-netlist/1",
        project: "demo",
        target: "board",
        boardRevision: "rev-a",
        scope: { kind: "public" },
    }, at);
    const context: WireHardwareContext = buildHardwareContext({
        source, content: encoder.encode(text), fileName: "board.net", revision: 1,
    });
    const manifest: WireCoverageManifest = buildCoverageManifest(source, context);
    return { context, manifest };
}

test("the wire schema accepts the embedded-tools context and coverage projection", () => {
    const { context, manifest } = fixture();
    assert.doesNotThrow(() => validateContract("HardwareContext", context));
    assert.doesNotThrow(() => validateContract("HardwareCoverageManifest", manifest));
    assert.equal(context.components[0]?.sourceId, "source-1");
    assert.equal(manifest.objects.length, 3);
});

test("the wire schema accepts sheet-scoped schematic pins and their provenance", () => {
    const { context } = fixture();
    const schematicContext = {
        ...context,
        source: {
            ...context.source,
            format: "kicad-schematic",
            parserVersion: "kicad-schematic/2",
        },
        components: [{
            ...context.components[0],
            unit: 1,
            libId: "Device:R",
            source: { ...context.components[0]!.source, sheetPath: "/" },
        }],
        pins: [{
            ref: "U1",
            unit: 1,
            number: "1",
            name: "IN",
            electricalType: "input",
            mapping: { version: "kicad-embedded/1", libraryDigest: "a".repeat(64), line: 4, unit: 0 },
            connection: "connected",
            status: "confirmed",
            componentObjectId: "symbol:uuid-1",
            source: {
                file: "board.kicad_sch",
                line: 12,
                objectId: "pin:uuid-2",
                sheetPath: "/",
            },
            sourceId: "source-1",
        }],
        childSheets: [{
            uuid: "sheet-uuid-1",
            name: "power",
            file: "power.kicad_sch",
            status: "partial",
            source: { file: "root.kicad_sch", line: 21, objectId: "sheet:sheet-uuid-1", sheetPath: "/" },
            sourceId: "source-1",
            pins: [{
                uuid: "sheet-port-uuid-1",
                name: "VIN",
                electricalType: "input",
                status: "partial",
                source: { file: "root.kicad_sch", line: 22, objectId: "sheet-pin:sheet-port-uuid-1", sheetPath: "/" },
                sourceId: "source-1",
            }],
        }],
        edges: [{
            ...context.edges[0]!,
            unit: 1,
            pinObjectId: "pin:uuid-2",
            source: { ...context.edges[0]!.source, sheetPath: "/" },
        }],
    };
    assert.doesNotThrow(() => validateContract("HardwareContext", schematicContext));
    const [pin] = schematicContext.pins;
    for (const change of [{ version: "unknown" }, { libraryDigest: "wrong" }, { line: 0 }, { unit: -1 }]) {
        assert.throws(() => validateContract("HardwareContext", {
            ...schematicContext, pins: [{ ...pin, mapping: { ...pin!.mapping, ...change } }],
        }));
    }
});

test("the schema rejects malformed context and coverage payloads", () => {
    const { context, manifest } = fixture();
    const cases: Array<[string, unknown]> = [
        ["HardwareContext", { ...context, digest: "A".repeat(64) }],
        ["HardwareContext", { ...context, revision: 0 }],
        ["HardwareContext", { ...context, status: "unknown" }],
        ["HardwareContext", { ...context, unexpected: true }],
        ["HardwareContext", { ...context, source: { ...context.source, scope: { kind: "root-local", rootId: "root" } } }],
        ["HardwareContext", { ...context, childSheets: [{ uuid: "s", name: "child", status: "partial", source: context.components[0]!.source, sourceId: "source-1", pins: [] }] }],
        ["HardwareContext", { ...context, components: [{ ...context.components[0], status: "verified" }] }],
        ["HardwareCoverageManifest", { ...manifest, digest: "b".repeat(63) }],
        ["HardwareCoverageManifest", { ...manifest, objects: [{ objectId: "x", kind: "resistor", state: "included" }] }],
        ["HardwareCoverageManifest", { ...manifest, objects: [{ objectId: "x", kind: "edge", state: "unresolved", reason: "" }] }],
    ];
    for (const [name, value] of cases) {
        assert.throws(() => validateContract(name, value), { code: "InvalidContract" });
    }
});

test("schema bundle includes the hardware-context file and its sha256 dependency", () => {
    const registry = loadContractRegistry();
    const bundle = registry.schemaBundle("HardwareContext");
    assert.equal(bundle.rootContract, "HardwareContext");
    const files = bundle.files.map((file) => file.path);
    assert.ok(files.includes("hardware-context.json"));
    assert.ok(files.includes("envelopes.json"));
});
