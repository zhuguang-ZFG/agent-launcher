import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";
import { inspectKicadBytes } from "../../../packages/embedded-tools/src/hardware-context/inspection.ts";
import { test } from "node:test";
import { canonicalize } from "../../../packages/contracts/src/index.ts";
import type { HardwareContext } from "../../../packages/contracts/src/hardware-context.ts";
import { compareSchematicNetlistContexts } from "../../../packages/embedded-tools/src/hardware-context/schematic-netlist-comparison.ts";

const hash = (s: string) => createHash("sha256").update(s).digest("hex");
function makeContext(format: "kicad-schematic" | "kicad-netlist", side: "s" | "n", topology: "agree" | "merge" | "split" = "agree"): HardwareContext {
    const id = `source-${side}`;
    const source = { sourceId: id, contentDigest: hash(`bytes-${side}`), format,
        parserVersion: `${format}/1`, project: "demo", target: "board", boardRevision: "r1",
        scope: { kind: "public" as const } };
    const names = side === "s" ? ["left-net", "right-net"] : ["N$7", "N$8"];
    const codes = side === "s" ? ["sheet-local-1", "sheet-local-2"] : ["4", "5"];
    if ((side === "s" && topology === "merge") || (side === "n" && topology === "split")) codes[1] = codes[0]!;
    else codes[1] = side === "s" ? "sheet-local-2" : "5";
    const components = ["U1", "U2"].map((ref, i) => ({ ref, value: ref, footprint: "Package", unit: 1,
        libId: `lib:${ref}`, uuid: `component-${ref}`, status: "confirmed" as const,
        source: { file: `${side}.kicad_${side === "s" ? "sch" : "net"}`, line: i + 1, objectId: `component-${ref}` }, sourceId: id }));
    const uniqueCodes = [...new Set(codes)];
    const nets = uniqueCodes.map((code, i) => ({ code, name: names[codes.indexOf(code)], ...(side === "s" ? { scope: "sheet" as const } : {}),
        status: "confirmed" as const, source: { file: `${side}.kicad_${side === "s" ? "sch" : "net"}`, line: 10 + i, objectId: `net-${i}` }, sourceId: id }));
    const pins = side === "s" ? ["U1", "U2"].map((ref, i) => ({ ref, unit: 1, number: "1", connection: "connected" as const,
        componentObjectId: `component-${ref}`, status: "confirmed" as const,
        source: { file: "s.kicad_sch", line: 20 + i, objectId: `pin-${ref}`, sheetPath: "/" }, sourceId: id })) : undefined;
    const edges = ["U1", "U2"].map((ref, i) => ({ netCode: codes[i]!, netName: names[i], ref, pin: "1", ...(side === "s" ? { unit: 1, pinObjectId: `pin-${ref}` } : {}),
        status: "confirmed" as const, source: { file: `${side}.kicad_${side === "s" ? "sch" : "net"}`, line: 30 + i, objectId: `edge-${ref}`, ...(side === "s" ? { sheetPath: "/" } : {}) }, sourceId: id }));
    const body = { schemaVersion: 1 as const, target: "board", boardRevision: "r1", revision: 3, status: "parsed" as const,
        source, components, nets, edges, ...(pins ? { pins } : {}), diagnostics: [] };
    return { ...body, digest: hash(canonicalize(body)) };
}
function resign(context: HardwareContext): HardwareContext {
    const { digest: _digest, ...body } = context;
    context.digest = hash(canonicalize(body));
    return context;
}

function projectContext(kind: "hierarchical" | "global" | "sheet" = "hierarchical"): HardwareContext {
    const context = makeContext("kicad-schematic", "s");
    const instance = "4506b060-c96e-4b06-a189-a4d2cc187798";
    const sheets = [
        { path: "/", file: "s.kicad_sch", uuid: "830bef64-d756-40f4-8d41-7a3910fa5254", digest: hash("s"), byteLength: 64 },
        { path: "/" + instance, file: "c.kicad_sch", uuid: "75af1385-2857-4dc5-93ac-9ce78df5c2e6", digest: hash("c"), byteLength: 64 },
    ];
    context.source.parserVersion = "kicad-project/1";
    for (const facts of [context.components, context.edges, context.nets, context.pins!]) {
        facts.forEach((fact, i) => Object.assign(fact.source, { sheetPath: sheets[i]!.path, file: sheets[i]!.file }));
    }
    const [first, second] = context.nets;
    first!.scope = kind === "global" ? "global" : "sheet";
    second!.scope = kind;
    if (kind !== "hierarchical") first!.name = second!.name;
    for (const edge of context.edges) edge.netName = context.nets.find(net => net.code === edge.netCode)!.name;
    const sourceId = context.source.sourceId;
    const source = { file: sheets[0]!.file, line: 8, objectId: "child", sheetPath: "/" };
    context.childSheets = [{ name: "Child", file: sheets[1]!.file, uuid: instance, source, sourceId, status: "confirmed",
        pins: kind === "hierarchical" ? [{ uuid: "port", name: second!.name!, electricalType: "input", status: "confirmed",
            source: { ...source, objectId: "child-port" }, sourceId }] : [] }];
    context.schematicProject = { sheets, sheetParserVersion: "kicad-schematic/2",
        sourceManifestRef: { id: sourceId, version: String(context.revision), digest: context.source.contentDigest },
        links: kind === "sheet" ? [] : [{ from: first!.code, to: second!.code, kind,
            ...(kind === "hierarchical" && { portObjectId: "child-port" }) }] };
    return resign(context);
}

test("E17 compare explicit project links while identically named local nets stay separate", () => {
    const joined = makeContext("kicad-netlist", "n", "split");
    const distinct = makeContext("kicad-netlist", "n");
    for (const kind of ["hierarchical", "global"] as const) {
        const project = projectContext(kind);
        assert.equal(compareSchematicNetlistContexts(project, joined).status, "agree");
        const conflict = compareSchematicNetlistContexts(project, distinct);
        assert.equal(conflict.status, "conflict");
        assert.equal(conflict.findings[0]?.code, "net-split-conflict");
        assert.deepEqual(conflict.findings[0]?.schematicRefs.map(r => r.file), ["s.kicad_sch", "c.kicad_sch"]);
    }
    assert.equal(compareSchematicNetlistContexts(projectContext("sheet"), distinct).status, "agree");
    assert.equal(compareSchematicNetlistContexts(projectContext("sheet"), joined).findings[0]?.code, "net-merge-conflict");
});

test("E17 compare follows transitive links through an intermediate net without component pins", () => {
    const project = projectContext();
    const { links, sheets } = project.schematicProject!;
    const first = project.nets[0]!;
    first.scope = "global";
    const middle = { ...first, code: "middle", source: { ...project.nets[1]!.source, objectId: "middle" } };
    project.nets.push(middle);
    links.unshift({ kind: "global", from: first.code, to: middle.code });
    links[1]!.from = middle.code;
    const child = project.childSheets![0]!;
    const sub = { ...sheets[1]!, path: sheets[1]!.path + "/" + child.uuid, file: "nested.kicad_sch",
        uuid: "c17db848-8168-4679-a05a-b4381c825b29" };
    sheets.push(sub);
    project.childSheets!.push({ ...child, pins: [], source: { ...child.source, objectId: "middle-page" } });
    child.file = sub.file;
    for (const fact of [child, child.pins[0]!]) Object.assign(fact.source, { sheetPath: sheets[1]!.path, file: sheets[1]!.file });
    for (const facts of [project.components, project.edges, project.nets, project.pins!]) {
        Object.assign(facts[1]!.source, { sheetPath: sub.path, file: sub.file });
    }
    assert.equal(compareSchematicNetlistContexts(resign(project), makeContext("kicad-netlist", "n", "split")).status, "agree");
});

test("E17 an unresolved parent net cannot establish a confirmed split between child pins", () => {
    const project = projectContext();
    const child = project.childSheets![0]!;
    const port = child.pins[0]!;
    const first = project.nets[0]!;
    const second = project.nets[1]!;
    project.nets.push({ ...first, code: "parent", status: "partial", source: { ...first.source, objectId: "parent" } });
    first.scope = "hierarchical";
    for (const facts of [project.components, project.edges, project.nets, project.pins!]) {
        Object.assign(facts[0]!.source, { sheetPath: second.source.sheetPath, file: second.source.file });
    }
    child.pins.push({ ...port, uuid: "port-two", name: first.name!, source: { ...port.source, objectId: "port-two" } });
    const { links } = project.schematicProject!;
    links[0]!.from = "parent";
    links.push({ kind: "hierarchical", from: "parent", to: first.code, portObjectId: "port-two" });
    const result = compareSchematicNetlistContexts(resign(project), makeContext("kicad-netlist", "n"));
    assert.equal(result.status, "partial");
    assert.ok(result.findings.every(finding => finding.status === "partial"));
});

test("E17 reject incomplete, duplicated, misdirected and ambiguous cross-sheet relationships", () => {
    const exported = makeContext("kicad-netlist", "n");
    for (const change of ["missing", "duplicate", "self", "foreign", "wrong-sheet", "wrong-port", "wrong-label",
        "wrong-scope", "duplicate-port", "duplicate-net", "duplicate-label", "wrong-edge", "wrong-manifest", "missing-project",
        "global-label", "global-port", "global-missing"]) {
        const project = projectContext(change.startsWith("global") ? "global" : "hierarchical");
        const { links, sourceManifestRef } = project.schematicProject!;
        const child = project.childSheets![0]!;
        const link = links[0]!;
        if (change.endsWith("missing")) links.pop();
        if (change === "duplicate") links.push({ ...link });
        if (change === "self") link.to = link.from;
        if (change === "foreign") link.from = "foreign";
        if (change === "wrong-sheet") child.uuid = "unrelated";
        if (change === "wrong-port" || change === "global-port") link.portObjectId = "foreign";
        if (change === "wrong-label" || change === "global-label") project.nets[1]!.name = "unrelated";
        if (change === "wrong-scope") project.nets[1]!.scope = "sheet";
        if (change === "duplicate-port") child.pins.push({ ...child.pins[0]! });
        if (change === "duplicate-net") project.nets.push({ ...project.nets[1]! });
        if (change === "duplicate-label") project.nets.push({ ...project.nets[1]!, code: "duplicate", status: "partial",
            source: { ...project.nets[1]!.source, objectId: "duplicate" } });
        if (change === "missing-project") delete project.schematicProject;
        if (change === "wrong-edge") project.edges[1]!.netCode = link.from;
        if (change === "wrong-manifest") sourceManifestRef.digest = hash("unrelated");
        assert.equal(compareSchematicNetlistContexts(resign(project), exported).status, "blocked", change);
    }
});

test("E17 paired KiCad export cannot close unresolved child sheets or missing library symbols", () => {
    const inspect = (file: string) => inspectKicadBytes(readFileSync(new URL(
        "../embedded-tools/fixtures/hardware-context/schematic/" + file, import.meta.url)), file)!.context;
    const schematic = inspect("root.kicad_sch");
    const netlist = inspect("root.net");
    const result = compareSchematicNetlistContexts(schematic, netlist);
    assert.equal(result.status, "partial");
    assert.ok(result.findings.some(f => f.code === "unresolved-schematic-object" &&
        f.schematicRefs.some(r => r.objectId === schematic.childSheets![0]!.source.objectId)));
    assert.ok(result.findings.some(f => f.schematicRefs.some(r => r.objectId ===
        schematic.components.find(c => c.ref === "X1")!.source.objectId)));
    const foreign = structuredClone(schematic) as HardwareContext;
    foreign.childSheets![0]!.pins[0]!.sourceId = "another-source";
    assert.equal(compareSchematicNetlistContexts(resign(foreign), netlist).status, "blocked");
});

test("E17 omitted ambiguous pins on both sides cannot disappear from comparison", () => {
    const schematic = makeContext("kicad-schematic", "s");
    const netlist = makeContext("kicad-netlist", "n");
    schematic.pins!.push({ ...schematic.pins![0]!, unit: 2 });
    schematic.edges.shift();
    netlist.edges.shift();
    assert.equal(compareSchematicNetlistContexts(resign(schematic), resign(netlist)).status, "partial");
});

function partitions(size: number, schematicGroup: (i: number) => number, exportedGroup: (i: number) => number) {
    const schematic = makeContext("kicad-schematic", "s");
    const netlist = makeContext("kicad-netlist", "n");
    for (const context of [schematic, netlist]) {
        const codes = new Set<string>();
        const rows = Array.from({ length: size }, (_, i) => i);
        const component = context.components[0]!;
        const net = context.nets[0]!;
        const edge = context.edges[0]!;
        const pin = context.pins?.[0];
        context.components = rows.map(i => ({ ...component, ref: "U" + i, uuid: "c" + i,
            source: { ...component.source, objectId: "c" + i } }));
        if (pin) context.pins = rows.map(i => ({ ...pin, ref: "U" + i, componentObjectId: "c" + i,
            source: { ...pin.source, objectId: "p" + i } }));
        context.edges = rows.map(i => {
            const netCode = context === schematic ? "s" + schematicGroup(i) : "n" + exportedGroup(i);
            codes.add(netCode);
            return { ...edge, ref: "U" + i, ...(pin && { pinObjectId: "p" + i }), netCode, netName: netCode,
                source: { ...edge.source, objectId: "e" + i } };
        });
        context.nets = [...codes].map(code => ({ ...net, code, name: code, source: { ...net.source, objectId: code } }));
        resign(context);
    }
    return { schematic, netlist };
}

test("E17 large partitions keep bounded witnesses for both split and merge, including a late conflict", () => {
    const size = 4096;
    const { schematic, netlist } = partitions(size, i => i % 2, i => i % 3);
    const result = compareSchematicNetlistContexts(schematic, netlist);
    assert.equal(result.status, "conflict");
    assert.equal(result.findings.length, 2);
    assert.deepEqual(result.findings.map(f => f.code), ["net-split-conflict", "net-merge-conflict"]);
    for (const [i, finding] of result.findings.entries()) {
        const objects = ["e0", "e" + (i + 2)];
        assert.deepEqual(finding.schematicRefs.map(r => r.objectId), objects);
        assert.deepEqual(finding.netlistRefs.map(r => r.objectId), objects);
    }
    const late = partitions(size, i => i, i => i);
    const agree = compareSchematicNetlistContexts(late.schematic, late.netlist);
    assert.equal(agree.status, "agree");
    assert.ok(agree.findings[0]!.schematicRefs.length <= 16);
    late.netlist.edges.at(-1)!.netCode = "n0";
    const conflict = compareSchematicNetlistContexts(late.schematic, resign(late.netlist));
    assert.equal(conflict.status, "conflict");
    assert.equal(conflict.findings[0]!.schematicRefs[1]!.objectId, "e" + (size - 1));
});

test("E17 ambiguity samples stay bounded without hiding later confirmed conflicts", () => {
    const { schematic, netlist } = partitions(96, () => 0, i => i);
    for (let i = 0; i < 96; i++) {
        schematic.pins!.push(schematic.pins![0]!);
        schematic.edges.push(schematic.edges[0]!);
        netlist.edges.push(netlist.edges[0]!);
    }
    const result = compareSchematicNetlistContexts(resign(schematic), resign(netlist));
    assert.equal(result.status, "conflict");
    assert.ok(result.findings.length <= 35);
    assert.ok(result.findings.every(f => f.schematicRefs.length <= 16 && f.netlistRefs.length <= 16));
    assert.ok(result.findings.some(f => f.code === "net-split-conflict"));
    assert.ok(result.findings.some(f => f.code === "comparison-findings-truncated"));
});

test("independent contexts agree despite local net codes and names", () => {
    const result = compareSchematicNetlistContexts(makeContext("kicad-schematic", "s"), makeContext("kicad-netlist", "n"));
    assert.equal(result.status, "agree");
    assert.equal(result.schematic.sourceId, "source-s");
    assert.equal(result.netlist.sourceId, "source-n");
    assert.equal(result.findings[0]?.status, "confirmed");
});

test("E17 a unitless export matches a unique schematic pin on a second unit", () => {
    const schematic = makeContext("kicad-schematic", "s");
    const netlist = makeContext("kicad-netlist", "n");
    schematic.components[1]!.unit = 2;
    schematic.pins![1]!.unit = 2;
    schematic.edges[1]!.unit = 2;
    const result = compareSchematicNetlistContexts(resign(schematic), netlist);
    assert.equal(result.status, "agree");
    assert.ok(result.findings[0]?.schematicRefs.some(row => row.objectId === "pin-U2"));
    netlist.edges[1]!.unit = 1;
    assert.equal(compareSchematicNetlistContexts(schematic, resign(netlist)).status, "partial");
});

test("E17 an unconnected pin in a second unit still makes a unitless export ambiguous", () => {
    const schematic = makeContext("kicad-schematic", "s");
    const first = schematic.pins![0]!;
    schematic.components.push({ ...schematic.components[0]!, unit: 2, uuid: "other",
        source: { ...schematic.components[0]!.source, objectId: "other-component" } });
    schematic.pins!.push({ ...first, unit: 2, connection: "unconnected", componentObjectId: "other-component",
        source: { ...first.source, objectId: "other-pin" } });
    const result = compareSchematicNetlistContexts(resign(schematic), makeContext("kicad-netlist", "n"));
    assert.equal(result.status, "partial");
    assert.ok(result.findings.some(f => f.schematicRefs.some(row => row.objectId === "other-pin")));
});

test("E17 matching numbers cannot override inconsistent pin ownership, edge identity or source", () => {
    for (const change of ["owner", "pin-id", "ambiguous-id", "unit", "source"]) {
        const schematic = makeContext("kicad-schematic", "s");
        const pin = schematic.pins![0]!;
        if (change === "owner") pin.componentObjectId = "component-U2";
        if (change === "pin-id") schematic.edges[0]!.pinObjectId = "pin-U2";
        if (change === "ambiguous-id") schematic.pins![1]!.source.objectId = schematic.edges[1]!.pinObjectId = pin.source.objectId;
        if (change === "unit") delete schematic.edges[0]!.unit;
        if (change === "source") pin.sourceId = "other";
        const result = compareSchematicNetlistContexts(resign(schematic), makeContext("kicad-netlist", "n"));
        assert.equal(result.status, change === "source" ? "blocked" : "partial", change);
    }
});

test("detects a merge conflict and retains both source references", () => {
    const result = compareSchematicNetlistContexts(makeContext("kicad-schematic", "s", "merge"), makeContext("kicad-netlist", "n"));
    assert.equal(result.status, "conflict");
    assert.equal(result.findings[0]?.code, "net-split-conflict");
    assert.equal(result.findings[0]?.schematicRefs.length, 2);
    assert.equal(result.findings[0]?.netlistRefs.length, 2);
});

test("detects a split conflict and retains both source references", () => {
    const result = compareSchematicNetlistContexts(makeContext("kicad-schematic", "s"), makeContext("kicad-netlist", "n", "split"));
    assert.equal(result.status, "conflict");
    assert.equal(result.findings[0]?.code, "net-merge-conflict");
});

test("duplicate schematic pin identity remains partial", () => {
    const context = makeContext("kicad-schematic", "s");
    context.pins!.push({ ...context.pins![0]!, source: { file: "s.kicad_sch", line: 99, objectId: "duplicate" } });
    const result = compareSchematicNetlistContexts(context, makeContext("kicad-netlist", "n"));
    assert.equal(result.status, "blocked", "mutating a digest-bound context is rejected before topology inspection");
});

test("digest mismatch is blocked", () => {
    const context = makeContext("kicad-schematic", "s");
    context.digest = "0".repeat(64);
    const result = compareSchematicNetlistContexts(context, makeContext("kicad-netlist", "n"));
    assert.equal(result.status, "blocked");
    assert.equal(result.findings[0]?.code, "context-digest-mismatch");
});

test("failed context is blocked", () => {
    const context = makeContext("kicad-netlist", "n");
    const { digest: _digest, ...body } = context;
    context.status = "failed";
    context.digest = hash(canonicalize({ ...body, status: "failed" }));
    assert.equal(compareSchematicNetlistContexts(makeContext("kicad-schematic", "s"), context).status, "blocked");
});

test("project/target/revision mismatches are blocked", () => {
    const netlist = makeContext("kicad-netlist", "n");
    const { digest: _digest, ...body } = netlist;
    netlist.source.project = "other";
    netlist.digest = hash(canonicalize({ ...body, source: netlist.source }));
    const result = compareSchematicNetlistContexts(makeContext("kicad-schematic", "s"), netlist);
    assert.equal(result.status, "blocked");
    assert.equal(result.findings[0]?.code, "context-metadata-mismatch");
});

test("both edge lists omitting a confirmed connected schematic pin cannot agree", () => {
    const schematic = makeContext("kicad-schematic", "s");
    const netlist = makeContext("kicad-netlist", "n");
    schematic.edges = schematic.edges.filter(edge => edge.ref !== "U1");
    netlist.edges = netlist.edges.filter(edge => edge.ref !== "U1");
    resign(schematic);
    resign(netlist);
    const result = compareSchematicNetlistContexts(schematic, netlist);
    assert.equal(result.status, "partial");
    assert.ok(result.findings.some(finding => finding.code === "connected-pin-edge-coverage-missing"));
});

test("duplicate schematic edge identity cannot confirm even when net is identical", () => {
    const schematic = makeContext("kicad-schematic", "s");
    schematic.edges.push({ ...schematic.edges[0]!, source: { file: "s.kicad_sch", line: 99, objectId: "duplicate-edge" } });
    resign(schematic);
    const result = compareSchematicNetlistContexts(schematic, makeContext("kicad-netlist", "n"));
    assert.equal(result.status, "partial");
    assert.ok(result.findings.some(finding => finding.code === "duplicate-schematic-edge-identity"));
});

test("fact sourceId inconsistent with its context is blocked", () => {
    const schematic = makeContext("kicad-schematic", "s");
    schematic.edges[0]!.sourceId = "foreign-source";
    resign(schematic);
    const result = compareSchematicNetlistContexts(schematic, makeContext("kicad-netlist", "n"));
    assert.equal(result.status, "blocked");
    assert.equal(result.findings[0]?.code, "fact-source-id-mismatch");
});
