import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";
import { test } from "node:test";
import { canonicalize } from "../../../packages/contracts/src/index.ts";
import { buildHardwareContext, type HardwareContext } from "../../../packages/embedded-tools/src/hardware-context/context.ts";
import {
    CIRCUIT_FUNCTION_RULE_VERSION,
    deriveCircuitFunctionCandidates,
    type CircuitFunctionKind,
} from "../../../packages/embedded-tools/src/hardware-context/function-patterns.ts";
import { HardwareSourceRegistry } from "../../../packages/embedded-tools/src/hardware-context/sources.ts";

const fileName = "root.kicad_sch";
const content = readFileSync(new URL("../embedded-tools/fixtures/hardware-context/schematic/root.kicad_sch", import.meta.url));
const sourceId = "function-pattern-fixture";
const source = new HardwareSourceRegistry().register({
    sourceId,
    contentDigest: createHash("sha256").update(content).digest("hex"),
    format: "kicad-schematic",
    parserVersion: "kicad-schematic/2",
    project: "synthetic-e17",
    target: "board-a",
    boardRevision: "rev-a",
    scope: { kind: "root-local", rootId: "root-a", principalIdentity: "alice" },
}, "2026-12-14T00:00:00.000Z");
const parsedBase = buildHardwareContext({ source, content, fileName, revision: 1 });

interface PinInput { code: string; name: string }
interface PartInput { ref: string; libId: string; nets: PinInput[] }

function makeContext(parts: readonly PartInput[], status: "parsed" | "failed" = "parsed"): HardwareContext {
    const components: HardwareContext["components"] = [];
    const nets = new Map<string, HardwareContext["nets"][number]>();
    const pins: NonNullable<HardwareContext["pins"]> = [];
    const edges: HardwareContext["edges"] = [];

    for (const part of parts) {
        const componentUuid = `uuid:${part.ref}`;
        const componentObjectId = `symbol:${componentUuid}`;
        components.push({
            ref: part.ref,
            libId: part.libId,
            uuid: componentUuid,
            unit: 1,
            status: "confirmed",
            source: { file: fileName, line: 1, objectId: componentObjectId, sheetPath: "/" },
            sourceId,
        });
        part.nets.forEach((netInput, index) => {
            const net = nets.get(netInput.code) ?? {
                code: netInput.code,
                name: netInput.name,
                scope: "global" as const,
                status: "confirmed" as const,
                source: { file: fileName, line: 1, objectId: `net:${netInput.code}`, sheetPath: "/" },
                sourceId,
            };
            nets.set(netInput.code, net);
            const pinNumber = String(index + 1);
            const pinObjectId = `pin:${part.ref}:${pinNumber}`;
            const pin = {
                ref: part.ref,
                unit: 1,
                number: pinNumber,
                connection: "connected" as const,
                componentObjectId,
                status: "confirmed" as const,
                source: { file: fileName, line: 1, objectId: pinObjectId, sheetPath: "/" },
                sourceId,
            };
            pins.push(pin);
            edges.push({
                netCode: netInput.code,
                netName: netInput.name,
                ref: part.ref,
                unit: 1,
                pin: pinNumber,
                pinObjectId,
                status: "confirmed",
                source: { file: fileName, line: 1, objectId: `edge:${pinObjectId}`, sheetPath: "/" },
                sourceId,
            });
        });
    }

    const { digest: _oldDigest, ...base } = parsedBase;
    const body: Omit<HardwareContext, "digest"> = {
        ...base,
        status,
        components,
        nets: [...nets.values()],
        edges,
        pins,
        childSheets: [],
        diagnostics: [],
    };
    return {
        ...body,
        digest: createHash("sha256").update(canonicalize(body), "utf8").digest("hex"),
    };
}

function pin(code: string, name: string): PinInput { return { code, name }; }

function kinds(context: HardwareContext): CircuitFunctionKind[] {
    return deriveCircuitFunctionCandidates(context).map((candidate) => candidate.kind);
}

function refreshDigest(context: HardwareContext): void {
    const { digest: _oldDigest, ...body } = context;
    context.digest = createHash("sha256").update(canonicalize(body), "utf8").digest("hex");
}

test("E17 function candidates report label hints without upgrading names to electrical facts", () => {
    const context = makeContext([
        { ref: "R1", libId: "Device:R", nets: [pin("N-3V3", "3V3"), pin("N-SDA", "SDA")] },
        { ref: "U1", libId: "Interface:Unknown", nets: [pin("N-SDA", "SDA"), pin("N-SCL", "SCL")] },
    ]);

    const candidates = deriveCircuitFunctionCandidates(context);
    const railLink = candidates.find((candidate) => candidate.kind === "rail-label-resistor-link");
    const i2cHint = candidates.find((candidate) => candidate.kind === "i2c-label-hint");
    assert.ok(railLink);
    assert.ok(i2cHint);
    assert.equal(railLink.status, "candidate");
    assert.ok(railLink.unknowns.some((item) => item.includes("do not prove voltage")));
    assert.ok(i2cHint.unknowns.some((item) => item.includes("do not establish")));
    assert.ok(!candidates.some((candidate) => candidate.status !== "candidate"));
});

test("E17 UART and SPI label hints carry only the participating pins and preserve unknowns", () => {
    const context = makeContext([
        { ref: "J1", libId: "Fixture:Header", nets: [pin("A", "TX"), pin("B", "rx"), pin("C", "GND")] },
        { ref: "U2", libId: "Fixture:Chip", nets: [pin("D", "SCK"), pin("E", "MOSI"), pin("F", "MISO")] },
    ]);
    const candidates = deriveCircuitFunctionCandidates(context);
    assert.deepEqual(candidates.map(hint => hint.kind), ["spi-label-hint", "uart-label-hint"]);
    assert.deepEqual(candidates[0]!.pinRefs, ["pin:U2:1", "pin:U2:2", "pin:U2:3"]);
    assert.deepEqual(candidates[0]!.netRefs, ["net:D", "net:E", "net:F"]);
    assert.deepEqual(candidates[1]!.pinRefs, ["pin:J1:1", "pin:J1:2"]);
    assert.deepEqual(candidates[1]!.netRefs, ["net:A", "net:B"]);
    for (const hint of candidates) {
        assert.equal(hint.status, "candidate");
        assert.equal(hint.contextDigest, context.digest);
        assert.equal(hint.sourceDigest, source.contentDigest);
        assert.equal(hint.ruleVersion, "e17-function-patterns/2");
        assert.ok(hint.unknowns.some(text => text.includes("direction")));
    }
});

test("E17 UART and SPI labels require distinct pins on a common symbol and one sheet", () => {
    for (const names of [["TX", "RX"], ["SCK", "MOSI", "MISO"]]) {
        const nets = names.map(label => pin(label, label));
        const part = { ref: "U1", libId: "Fixture:Chip", nets };
        assert.deepEqual(kinds(makeContext([{ ...part, nets: nets.slice(1) }])), []);
        assert.deepEqual(kinds(makeContext([
            { ...part, nets: nets.slice(1) }, { ...part, ref: "J1", nets: nets.slice(0, 1) },
        ])), []);
        assert.deepEqual(kinds(makeContext([{ ...part, nets: [...nets, pin("dup", names[0]!)] }])), []);
        const mutations: Array<(context: HardwareContext) => void> = [
            context => { context.edges.pop(); },
            context => { context.edges[0]!.netName = "other"; },
            context => { context.nets[0]!.source.sheetPath = "/other"; },
            context => { context.edges.push({ ...context.edges[0]! }); },
            context => { context.pins![0]!.connection = "no-connect"; },
            context => { context.pins![1]!.number = "1"; context.edges[1]!.pin = "1"; },
        ];
        for (const mutate of mutations) {
            const context = makeContext([part]);
            mutate(context);
            refreshDigest(context);
            assert.deepEqual(kinds(context), []);
        }
    }
});

test("E17 serial hints respect the reference budget and the combined candidate cap", () => {
    const uart = { ref: "J1", libId: "Fixture:Header", nets: [pin("A", "TX"), pin("B", "RX")] };
    const headers = Array.from({ length: 43 }, (_, index) => ({ ...uart, ref: "J" + index }));
    assert.equal(deriveCircuitFunctionCandidates(makeContext(headers.slice(0, 42))).length, 1);
    assert.deepEqual(kinds(makeContext(headers)), []);
    const resistors = Array.from({ length: 64 }, (_, index) => ({
        ref: "R" + index, libId: "Device:R", nets: [pin("V", "VCC"), pin("S" + index, "RESET")],
    }));
    const reports = kinds(makeContext([uart, ...resistors]));
    assert.ok(reports.includes("uart-label-hint"));
    assert.equal(reports.length, 64);
});

test("E17 recognizes a resistor chain while keeping divider roles and values unknown", () => {
    const context = makeContext([
        { ref: "R1", libId: "Device:R", nets: [pin("N-A", "A"), pin("N-MID", "MID")] },
        { ref: "R2", libId: "Device:R", nets: [pin("N-MID", "MID"), pin("N-B", "B")] },
    ]);

    const chain = deriveCircuitFunctionCandidates(context).find((candidate) => candidate.kind === "series-resistor-chain");
    assert.ok(chain);
    assert.equal(chain.componentRefs.length, 2);
    assert.equal(chain.netRefs.length, 3);
    assert.ok(chain.unknowns.some((item) => item.includes("divider ratio")));
});

test("E17 emits an RC shared-net hint without claiming a filter response", () => {
    const context = makeContext([
        { ref: "R1", libId: "Device:R", nets: [pin("N-A", "A"), pin("N-B", "B")] },
        { ref: "C1", libId: "Device:C", nets: [pin("N-B", "B"), pin("N-C", "C")] },
    ]);

    const rc = deriveCircuitFunctionCandidates(context).find((candidate) => candidate.kind === "rc-shared-net-hint");
    assert.ok(rc);
    assert.ok(rc.unknowns.some((item) => item.includes("frequency response")));
});

test("ambiguous duplicate interface labels do not produce an I2C candidate", () => {
    const context = makeContext([
        { ref: "U1", libId: "Interface:Unknown", nets: [pin("SDA", "SDA"), pin("SCL-A", "SCL")] },
        { ref: "U2", libId: "Interface:Unknown", nets: [pin("SCL-B", "SCL")] },
    ]);

    assert.ok(!kinds(context).includes("i2c-label-hint"));
});

test("a third occurrence cannot restore a duplicated component object identity", () => {
    const context = makeContext([
        { ref: "R1", libId: "Device:R", nets: [pin("N-A", "A"), pin("N-B", "B")] },
        { ref: "R2", libId: "Device:R", nets: [pin("N-B", "B"), pin("N-C", "C")] },
    ]);
    const repeated = context.components[0]!.source.objectId;
    const copies = [context.components[0]!, context.components[0]!, context.components[0]!];
    context.components = [...copies, ...context.components.slice(1)];
    const { digest: _oldDigest, ...body } = context;
    context.digest = createHash("sha256").update(canonicalize(body), "utf8").digest("hex");

    assert.equal(context.components.filter((component) => component.source.objectId === repeated).length, 3);
    assert.ok(!kinds(context).includes("series-resistor-chain"));
});

test("digest-valid symbol UUID, pin owner, ref, and unit inconsistencies are rejected", () => {
    const mutations: Array<(context: HardwareContext) => void> = [
        (context) => { (context.components[0] as { uuid: string }).uuid = "uuid:other"; },
        (context) => { context.pins![0]!.componentObjectId = "symbol:uuid:other"; },
        (context) => { context.pins![0]!.ref = "R9"; },
        (context) => { (context.edges[0] as { unit: number }).unit = 9; },
    ];
    for (const mutate of mutations) {
        const context = makeContext([
            { ref: "R1", libId: "Device:R", nets: [pin("N-3V3", "3V3"), pin("N-SDA", "SDA")] },
        ]);
        mutate(context);
        refreshDigest(context);
        assert.deepEqual(deriveCircuitFunctionCandidates(context), []);
    }
});

test("distinct UUID and unit instances with the same ref do not merge into a resistor", () => {
    const context = makeContext([
        { ref: "R1", libId: "Device:R", nets: [pin("N-3V3", "3V3")] },
        { ref: "R2", libId: "Device:R", nets: [pin("N-SDA", "SDA")] },
    ]);
    const second = context.components[1]!;
    const secondSchematic = second as { ref: string; unit: number; uuid: string; source: { objectId: string } };
    const oldObjectId = second.source.objectId;
    const newUuid = "uuid:R1-unit2";
    const newObjectId = `symbol:${newUuid}`;
    secondSchematic.ref = "R1";
    secondSchematic.unit = 2;
    secondSchematic.uuid = newUuid;
    secondSchematic.source.objectId = newObjectId;
    for (const pinFact of context.pins!.filter((fact) => fact.componentObjectId === oldObjectId)) {
        pinFact.ref = "R1";
        pinFact.unit = 2;
        pinFact.componentObjectId = newObjectId;
    }
    for (const edge of context.edges.filter((fact) => fact.ref === "R2")) {
        edge.ref = "R1";
        (edge as { unit: number }).unit = 2;
    }
    refreshDigest(context);

    assert.equal(context.components[0]!.ref, context.components[1]!.ref);
    assert.notEqual((context.components[0] as { uuid: string }).uuid, secondSchematic.uuid);
    assert.notEqual((context.components[0] as { unit: number }).unit, secondSchematic.unit);
    assert.ok(!kinds(context).includes("rail-label-resistor-link"));
});

test("foreign-source SDA/SCL facts cannot contaminate a digest-valid candidate", () => {
    const context = makeContext([
        { ref: "U1", libId: "Interface:Unknown", nets: [pin("SDA", "SDA"), pin("SCL", "SCL")] },
    ]);
    context.nets.push({
        ...context.nets.find((net) => net.code === "SDA")!,
        sourceId: "foreign-source",
        source: { ...context.nets.find((net) => net.code === "SDA")!.source, objectId: "foreign-net:SDA" },
    });
    const { digest: _oldDigest, ...body } = context;
    context.digest = createHash("sha256").update(canonicalize(body), "utf8").digest("hex");

    const candidates = deriveCircuitFunctionCandidates(context);
    assert.ok(!candidates.some((candidate) => candidate.kind === "i2c-label-hint"));
    for (const candidate of candidates) {
        assert.ok(candidate.componentRefs.every((id) => context.components.some((fact) => fact.sourceId === sourceId && fact.source.objectId === id)));
        assert.ok(candidate.pinRefs.every((id) => context.pins?.some((fact) => fact.sourceId === sourceId && fact.source.objectId === id)));
        assert.ok(candidate.netRefs.every((id) => context.nets.some((fact) => fact.sourceId === sourceId && fact.source.objectId === id)));
    }
});

test("foreign facts sharing a local objectId are rejected before bare refs can be emitted", () => {
    const context = makeContext([
        { ref: "U1", libId: "Interface:Unknown", nets: [pin("SDA", "SDA"), pin("SCL", "SCL")] },
    ]);
    context.nets.push({
        ...context.nets.find((net) => net.code === "SDA")!,
        sourceId: "foreign-source",
    });
    const { digest: _oldDigest, ...body } = context;
    context.digest = createHash("sha256").update(canonicalize(body), "utf8").digest("hex");

    assert.deepEqual(deriveCircuitFunctionCandidates(context), []);
});

test("failed, non-schematic, invalid-digest, and incomplete facts never become candidates", () => {
    const complete = makeContext([
        { ref: "R1", libId: "Device:R", nets: [pin("N-3V3", "3V3"), pin("N-SDA", "SDA")] },
        { ref: "U1", libId: "Interface:Unknown", nets: [pin("N-SDA", "SDA"), pin("N-SCL", "SCL")] },
    ]);
    const failed = { ...complete, status: "failed" as const };
    const invalidDigest = { ...complete, digest: "0".repeat(64) };
    const netlist = {
        ...complete,
        source: { ...complete.source, format: "kicad-netlist" as const },
    };
    const incompleteBody = {
        ...complete,
        components: complete.components.map((component) => component.ref === "R1" ? { ...component, status: "partial" as const } : component),
    };
    const { digest: _incompleteDigest, ...incompleteWithoutDigest } = incompleteBody;
    const incomplete = {
        ...incompleteWithoutDigest,
        digest: createHash("sha256").update(canonicalize(incompleteWithoutDigest), "utf8").digest("hex"),
    };

    assert.deepEqual(deriveCircuitFunctionCandidates(failed), []);
    assert.deepEqual(deriveCircuitFunctionCandidates(invalidDigest), []);
    assert.deepEqual(deriveCircuitFunctionCandidates(netlist), []);
    assert.deepEqual(deriveCircuitFunctionCandidates(incomplete), []);
});

test("candidate provenance is deterministic, bounded, and bound to stable source object IDs", () => {
    const context = makeContext([
        { ref: "R1", libId: "Device:R", nets: [pin("N-3V3", "3V3"), pin("N-SDA", "SDA")] },
        { ref: "U1", libId: "Interface:Unknown", nets: [pin("N-SDA", "SDA"), pin("N-SCL", "SCL")] },
    ]);

    const first = deriveCircuitFunctionCandidates(context);
    const second = deriveCircuitFunctionCandidates(context);
    assert.deepEqual(first, second);
    assert.ok(first.length <= 64);
    for (const candidate of first) {
        assert.equal(candidate.ruleVersion, CIRCUIT_FUNCTION_RULE_VERSION);
        assert.equal(candidate.sourceId, context.source.sourceId);
        assert.equal(candidate.sourceDigest, context.source.contentDigest);
        assert.equal(candidate.contextDigest, context.digest);
        assert.equal(candidate.status, "candidate");
        for (const id of candidate.componentRefs) assert.equal(context.components.filter((fact) => fact.sourceId === sourceId && fact.source.objectId === id).length, 1);
        for (const id of candidate.pinRefs) assert.equal(context.pins?.filter((fact) => fact.sourceId === sourceId && fact.source.objectId === id).length, 1);
        for (const id of candidate.netRefs) assert.equal(context.nets.filter((fact) => fact.sourceId === sourceId && fact.source.objectId === id).length, 1);
        assert.ok(candidate.conditions.length > 0);
        assert.ok(candidate.unknowns.length > 0);
    }
});
