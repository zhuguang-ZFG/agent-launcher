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
    assert.deepEqual(KICAD_NETLIST_CAPABILITY.supportedVersions, ["D"]);
    assert.deepEqual(KICAD_NETLIST_CAPABILITY.sections, ["components", "nets"]);
    assert.equal(detectKicadNetlist(readFileSync(fixturePath, "utf8")), true);
    assert.equal(detectKicadNetlist('{"components":[],"nets":[]}'), false);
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
