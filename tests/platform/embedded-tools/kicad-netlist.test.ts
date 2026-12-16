import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import { detectKicadNetlist, KICAD_NETLIST_CAPABILITY, parseKicadNetlist } from "../../../packages/embedded-tools/src/hardware-context/parsers/kicad.ts";

const fixturePath = fileURLToPath(new URL("./fixtures/hardware-context/minimal.net", import.meta.url));

test("KiCad netlist maps components, nets and pin edges with provenance", () => {
    const context = parseKicadNetlist(readFileSync(fixturePath, "utf8"), "minimal.net");
    assert.equal(context.ok, true);
    assert.deepEqual(context.diagnostics, []);
    assert.equal(context.components.length, 1);
    const component = context.components[0];
    assert.equal(component.ref, "U1");
    assert.equal(component.value, "MCU");
    assert.equal(component.footprint, "QFP-48");
    assert.equal(component.status, "confirmed");
    assert.equal(component.source.file, "minimal.net");
    assert.equal(component.source.line, 3);
    assert.equal(component.source.objectId, "component:U1");

    assert.equal(context.nets.length, 1);
    const net = context.nets[0];
    assert.equal(net.code, "1");
    assert.equal(net.name, "VCC");
    assert.equal(net.status, "confirmed");
    assert.equal(net.source.line, 5);

    assert.equal(context.edges.length, 1);
    const edge = context.edges[0];
    assert.equal(edge.netCode, "1");
    assert.equal(edge.netName, "VCC");
    assert.equal(edge.ref, "U1");
    assert.equal(edge.pin, "1");
    assert.equal(edge.status, "confirmed");
    assert.equal(edge.source.line, 6);
    assert.equal(edge.source.objectId, "edge:1:U1:1");
});

test("malformed netlists return diagnostics instead of throwing", () => {
    const context = parseKicadNetlist("(export (version D)\n  (components", "broken.net");
    assert.equal(context.ok, false);
    assert.equal(context.components.length, 0);
    assert.ok(context.diagnostics.some((entry) => entry.code === "unbalanced-open" && entry.line === 2));
});

test("unknown fields mark facts partial and are never guessed", () => {
    const text = [
        "(export (version D)",
        "  (components",
        "    (comp (ref U2) (value X) (mystery Y)))",
        "  (nets",
        "    (net (code 1) (name N)",
        "      (node (ref U2) (pin 1)))))",
    ].join("\n");
    const context = parseKicadNetlist(text, "unknown.net");
    assert.equal(context.ok, true);
    assert.equal(context.components[0].ref, "U2");
    assert.equal(context.components[0].value, "X");
    assert.equal(context.components[0].status, "partial");
    assert.ok(context.diagnostics.some((entry) => entry.code === "unknown-field" && entry.severity === "warning"));
});

test("declared capability is narrow and detected by content, not extension", () => {
    assert.equal(KICAD_NETLIST_CAPABILITY.format, "kicad-netlist");
    assert.deepEqual(KICAD_NETLIST_CAPABILITY.supportedVersions, ["D", "E"]);
    assert.deepEqual(KICAD_NETLIST_CAPABILITY.sections, ["components", "nets"]);
    assert.equal(detectKicadNetlist(readFileSync(fixturePath, "utf8")), true);
    assert.equal(detectKicadNetlist('{"components":[],"nets":[]}'), false);
});

test("KiCad 10 export E preserves U1.1 and flags the dangling U1.2 placeholder", () => {
    const net = readFileSync(new URL("./fixtures/hardware-context/schematic/root.net", import.meta.url), "utf8");
    const context = parseKicadNetlist(net, "root.net");
    assert.equal(context.ok, true);
    assert.deepEqual(context.edges.map(e => [e.ref, e.pin, e.netName, e.status]), [
        ["U1", "1", "/CTRL", "confirmed"], ["U1", "2", "unconnected-(U1B-B-Pad2)", "partial"],
    ]);
    assert.ok(context.diagnostics.some(entry => entry.code === "unconnected-placeholder"));
});

test("unsupported or missing versions fail closed", () => {
    const unsupported = parseKicadNetlist("(export (version Z) (components) (nets))", "z.net");
    assert.equal(unsupported.ok, false);
    assert.ok(unsupported.diagnostics.some((entry) => entry.code === "unsupported-version"));

    const missing = parseKicadNetlist("(export (components) (nets))", "m.net");
    assert.equal(missing.ok, false);
    assert.ok(missing.diagnostics.some((entry) => entry.code === "missing-version"));
});

test("byte and nesting bounds fail closed", () => {
    const large = parseKicadNetlist(" ".repeat(KICAD_NETLIST_CAPABILITY.limits.maxBytes + 1), "large.net");
    assert.equal(large.ok, false);
    assert.ok(large.diagnostics.some((entry) => entry.code === "input-too-large"));

    const depth = KICAD_NETLIST_CAPABILITY.limits.maxDepth + 1;
    const nested = parseKicadNetlist("(".repeat(depth) + "D" + ")".repeat(depth), "deep.net");
    assert.equal(nested.ok, false);
    assert.ok(nested.diagnostics.some((entry) => entry.code === "input-too-deep"));
});

test("duplicate net codes and undeclared node refs stay partial", () => {
    const text = [
        "(export (version D)",
        "  (components (comp (ref U1) (value MCU) (footprint QFP)))",
        "  (nets",
        "    (net (code 1) (name A) (node (ref U1) (pin 1)))",
        "    (net (code 1) (name B) (node (ref U9) (pin 2)))))",
    ].join("\n");
    const context = parseKicadNetlist(text, "conflict.net");
    assert.equal(context.ok, false);
    assert.ok(context.diagnostics.some((entry) => entry.code === "duplicate-net-code"));
    assert.ok(context.diagnostics.some((entry) => entry.code === "unknown-component"));
    assert.equal(context.nets.length, 2);
    assert.ok(context.nets.every((net) => net.status === "partial"));
    assert.equal(context.edges[0].status, "confirmed");
    assert.equal(context.edges[1].status, "partial");
});

test("nodes without pin are rejected and mark the net partial", () => {
    const text = [
        "(export (version D)",
        "  (components (comp (ref U3) (value Y) (footprint SOT)))",
        "  (nets (net (code 2) (name SIG) (node (ref U3)))))",
    ].join("\n");
    const context = parseKicadNetlist(text, "invalid-node.net");
    assert.equal(context.ok, false);
    assert.equal(context.edges.length, 0);
    assert.equal(context.nets[0].status, "partial");
    assert.ok(context.diagnostics.some((entry) => entry.code === "invalid-node"));
});

test("same-name nets with the same node keep distinct object identities", () => {
    const text = [
        "(export (version D)",
        "  (components (comp (ref U1) (value MCU) (footprint QFP)))",
        "  (nets",
        "    (net (code 1) (name SAME) (node (ref U1) (pin 1)))",
        "    (net (code 2) (name SAME) (node (ref U1) (pin 1)))))",
    ].join("\n");
    const context = parseKicadNetlist(text, "same-node.net");
    assert.equal(context.ok, true);
    assert.deepEqual(context.nets.map((net) => net.source.objectId), ["net:1", "net:2"]);
    assert.deepEqual(context.edges.map((edge) => edge.source.objectId), ["edge:1:U1:1", "edge:2:U1:1"]);
    assert.equal(new Set(context.edges.map((edge) => edge.source.objectId)).size, 2);
});

test("same-name nets with different codes stay distinct", () => {
    const text = [
        "(export (version D)",
        "  (components (comp (ref U1) (value MCU) (footprint QFP)))",
        "  (nets",
        "    (net (code 1) (name SAME) (node (ref U1) (pin 1)))",
        "    (net (code 2) (name SAME) (node (ref U1) (pin 2)))))",
    ].join("\n");
    const context = parseKicadNetlist(text, "same-name.net");
    assert.equal(context.ok, true);
    assert.equal(context.nets.length, 2);
    assert.deepEqual(context.nets.map((net) => net.code), ["1", "2"]);
    assert.deepEqual(context.edges.map((edge) => edge.netCode), ["1", "2"]);
    assert.ok(context.nets.every((net) => net.status === "confirmed"));
});

test("realistic KiCad export with design/lib_symbols sections parses components, nets, and edges from disk", () => {
    const multiFixturePath = fileURLToPath(new URL("./fixtures/kicad-multi-section.net", import.meta.url));
    const context = parseKicadNetlist(readFileSync(multiFixturePath, "utf8"), "kicad-multi-section.net");

    assert.equal(context.ok, true);
    assert.deepEqual(context.diagnostics, []);
    assert.equal(context.components.length, 3);
    assert.equal(context.nets.length, 3);
    assert.equal(context.edges.length, 7);

    const u1 = context.components.find((component) => component.ref === "U1");
    assert.ok(u1);
    assert.equal(u1.value, "STM32F103");
    assert.equal(u1.footprint, "Package_QFP:LQFP-48_7x7mm_P0.5mm");
    assert.equal(u1.status, "confirmed");
    assert.equal(u1.source.file, "kicad-multi-section.net");
    assert.equal(u1.source.objectId, "component:U1");
    assert.ok(u1.source.line > 0);

    const r1 = context.components.find((component) => component.ref === "R1");
    assert.ok(r1);
    assert.equal(r1.value, "10k");
    assert.equal(r1.footprint, "Resistor_SMD:R_0603_1608Metric");
    assert.equal(r1.status, "confirmed");

    const c1 = context.components.find((component) => component.ref === "C1");
    assert.ok(c1);
    assert.equal(c1.value, "100nF");
    assert.equal(c1.footprint, "Capacitor_SMD:C_0603_1608Metric");
    assert.equal(c1.status, "confirmed");

    const vcc = context.nets.find((net) => net.code === "1");
    assert.ok(vcc);
    assert.equal(vcc.name, "VCC");
    assert.equal(vcc.status, "confirmed");
    assert.equal(vcc.source.objectId, "net:1");

    const gnd = context.nets.find((net) => net.code === "2");
    assert.ok(gnd);
    assert.equal(gnd.name, "GND");
    assert.equal(gnd.status, "confirmed");

    const sig = context.nets.find((net) => net.code === "3");
    assert.ok(sig);
    assert.equal(sig.name, "Net-(U1-Pad3)");
    assert.equal(sig.status, "confirmed");
    assert.equal(sig.source.objectId, "net:3");

    const u1Vcc = context.edges.find((entry) => entry.netCode === "1" && entry.ref === "U1" && entry.pin === "1");
    assert.ok(u1Vcc);
    assert.equal(u1Vcc.netName, "VCC");
    assert.equal(u1Vcc.status, "confirmed");
    assert.equal(u1Vcc.source.file, "kicad-multi-section.net");
    assert.equal(u1Vcc.source.objectId, "edge:1:U1:1");
    assert.ok(u1Vcc.source.line > 0);

    const r1Vcc = context.edges.find((entry) => entry.netCode === "1" && entry.ref === "R1" && entry.pin === "1");
    assert.ok(r1Vcc);
    assert.equal(r1Vcc.netName, "VCC");
    assert.equal(r1Vcc.status, "confirmed");

    const u1Gnd = context.edges.find((entry) => entry.netCode === "2" && entry.ref === "U1" && entry.pin === "2");
    assert.ok(u1Gnd);
    assert.equal(u1Gnd.netName, "GND");

    const c1Gnd = context.edges.find((entry) => entry.netCode === "2" && entry.ref === "C1" && entry.pin === "2");
    assert.ok(c1Gnd);
    assert.equal(c1Gnd.netName, "GND");

    const u1Sig = context.edges.find((entry) => entry.netCode === "3" && entry.ref === "U1" && entry.pin === "3");
    assert.ok(u1Sig);
    const r1Sig = context.edges.find((entry) => entry.netCode === "3" && entry.ref === "R1" && entry.pin === "2");
    assert.ok(r1Sig);
    const c1Sig = context.edges.find((entry) => entry.netCode === "3" && entry.ref === "C1" && entry.pin === "1");
    assert.ok(c1Sig);
    assert.equal(c1Sig.netName, "Net-(U1-Pad3)");
    assert.equal(c1Sig.status, "confirmed");
    assert.equal(c1Sig.source.objectId, "edge:3:C1:1");
});
