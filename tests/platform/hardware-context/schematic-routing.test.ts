import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";

const fixtureDirectory = new URL("../embedded-tools/fixtures/hardware-context/schematic/", import.meta.url);
const truth = JSON.parse(readFileSync(new URL("truth.json", fixtureDirectory), "utf8")) as {
    status: string;
    kicadCliValidated: boolean;
    cases: Array<{ file: string; sheetPath?: string; sheetUuid?: string; unresolved?: string[] }>;
};

test("KiCad schematic parser exposes a bounded, versioned capability", async () => {
    const { KICAD_SCHEMATIC_CAPABILITY } = await import(
        "../../../packages/embedded-tools/src/hardware-context/parsers/kicad-schematic.ts");

    assert.equal(KICAD_SCHEMATIC_CAPABILITY.format, "kicad-schematic");
    assert.deepEqual(KICAD_SCHEMATIC_CAPABILITY.supportedVersions, ["20250114"]);
    assert.equal(KICAD_SCHEMATIC_CAPABILITY.parserVersion, "kicad-schematic/2");
    assert.equal(truth.status, "synthetic-unverified-human-oracle");
    assert.equal(truth.kicadCliValidated, false);
});

test("native sheet parsing preserves repeated symbol units and maps embedded pins to explicit topology", async () => {
    const { parseKicadSchematic } = await import(
        "../../../packages/embedded-tools/src/hardware-context/parsers/kicad-schematic.ts");
    const expected = truth.cases.find((entry) => entry.file === "root.kicad_sch")!;
    const parsed = parseKicadSchematic(
        readFileSync(new URL(expected.file, fixtureDirectory), "utf8"), expected.file, expected.sheetPath);

    assert.equal(parsed.ok, true, JSON.stringify(parsed.diagnostics));
    assert.equal(parsed.sheet.uuid, expected.sheetUuid);
    assert.deepEqual(parsed.components.map(({ ref, unit }) => [ref, unit]), [
        ["U1", 1], ["U1", 2], ["X1", 1],
    ]);
    assert.equal(new Set(parsed.components.map((component) => component.source.objectId)).size, 3);
    assert.equal(parsed.pins.find((pin) => pin.ref === "U1" && pin.unit === 1 && pin.number === "1")?.connection, "connected");
    assert.equal(parsed.pins.find((pin) => pin.ref === "U1" && pin.unit === 2 && pin.number === "2")?.connection, "unconnected");
    assert.equal(parsed.edges.length, 1);
    assert.deepEqual(parsed.edges.map(({ ref, unit, pin, netName }) => [ref, unit, pin, netName]), [
        ["U1", 1, "1", "CTRL"],
    ]);
    assert.ok(parsed.nets.some((net) => net.name === "SHARED" && net.scope === "global"));
    const unresolvedChildNet = parsed.nets.find((net) => net.name === "CHILD_SIG" && net.scope === "sheet");
    assert.ok(unresolvedChildNet);
    assert.equal(unresolvedChildNet.status, "partial",
        "a same-named local net stays partial until the child sheet is resolved from a trusted manifest");
    const childPort = parsed.childSheets.flatMap((sheet) => sheet.pins).find((pin) => pin.name === "CHILD_SIG");
    assert.ok(childPort);
    assert.equal(childPort.status, "partial");
    assert.ok(parsed.edges.filter((edge) => edge.netCode === unresolvedChildNet.code)
        .every((edge) => edge.status !== "confirmed"));
    assert.equal(parsed.components.find((component) => component.ref === "X1")?.status, "unknown");
    assert.ok(parsed.diagnostics.some((diagnostic) => diagnostic.code === "missing-library-symbol"));
});

test("E17 project parsing binds symbol instances to the root, full sheet path, reference and unit", async () => {
    const { parseKicadSchematic } = await import(
        "../../../packages/embedded-tools/src/hardware-context/parsers/kicad-schematic.ts");
    const root = readFileSync(new URL("root.kicad_sch", fixtureDirectory), "utf8");
    const rootUuid = "00000000-0000-4000-8000-000000000000";
    assert.equal(parseKicadSchematic(root, "root.kicad_sch", "/", rootUuid).ok, true);
    assert.equal(parseKicadSchematic(root, "root.kicad_sch", "/", "different").ok, false);
    const mapping = readFileSync(new URL("mapping.kicad_sch", fixtureDirectory), "utf8");
    const parse = (text: string) => parseKicadSchematic(text, "nested.kicad_sch", "/parent/child", rootUuid);
    const path = '(path "/' + rootUuid + '/parent/child" (reference "U1") (unit 1))';
    const instances = '(instances (project "fixtures" ' + path + '))';
    const text = mapping.replace('(property "Reference" "U1")', '(property "Reference" "U1") ' + instances);
    assert.equal(parse(mapping).ok, true);
    assert.equal(parse(text).ok, true);
    assert.equal(parseKicadSchematic(text.replace('(reference "U1")', '(reference "U2")')).ok, true);
    for (const invalid of [text.replace(rootUuid, "foreign"), text.replace("/parent/child", "/child"),
        text.replace('(reference "U1")', '(reference "U2")'), text.replace('(reference "U1")', ''),
        text.replace(path, path.replace('(unit 1)', '(unit 2)')), text.replace(path, path.replace('(unit 1)', '')),
        text.replace(path, path + path), text.replace(instances, instances + instances), text.replace(instances, '(instances)'),
        text.replace('(reference "U1")', '(reference "U1") (reference "U2")'),
        text.replace(path, path.replace('(unit 1)', '(unit 1) (unit 2)')),
        ...['(uuid "sheet")', '(uuid "gate")', '(lib_id "Fixture:Gate")', '(property "Reference" "U1")', '(unit 1)']
            .map(property => text.replace(property, property + property))]) {
        const parsed = parse(invalid);
        assert.equal(parsed.ok, false, invalid);
        assert.deepEqual(parsed.edges, []);
        assert.ok(parsed.diagnostics.some(d => d.severity === "error"));
    }
});

test("E17 parent sheet port links require geometric contact and stay partial until project resolution", async () => {
    const { parseKicadSchematic } = await import(
        "../../../packages/embedded-tools/src/hardware-context/parsers/kicad-schematic.ts");
    const root = parseKicadSchematic(readFileSync(new URL("root.kicad_sch", fixtureDirectory), "utf8"));
    assert.deepEqual(root.portLinks, [{ portUuid: root.childSheets[0]!.pins[0]!.uuid,
        netCode: root.nets.find(net => net.name === "CHILD_SIG")!.code }]);
    const port = '(sheet (uuid "child") (property "Sheetname" "Child") (property "Sheetfile" "child.kicad_sch") '
        + '(pin "SIG" input (at 5 0 0) (uuid "port")))';
    const parse = (objects: string) => parseKicadSchematic('(kicad_sch (version 20250114) (uuid "sheet") '
        + port + objects + ')');
    const wire = '(wire (pts (xy 0 0) (xy 10 0)) (uuid "w"))';
    const label = '(label "OTHER" (at 5 0 0) (uuid "l"))';
    const cross = wire + '(wire (pts (xy 5 -5) (xy 5 5)) (uuid "v"))';
    const direct = readFileSync(new URL("mapping.kicad_sch", fixtureDirectory), "utf8")
        .replace('(label "SCL" (at 10 20 0) (uuid "wire-label"))', port.replace('(at 5 0 0)', '(at 10 20 0)'));
    for (const parsed of [parse(wire), parse(label), parse(cross + '(junction (at 5 0) (uuid "j"))'),
        parseKicadSchematic(direct)]) {
        assert.equal(parsed.ok, true, JSON.stringify(parsed.diagnostics));
        assert.equal(parsed.nets.length, 1);
        assert.deepEqual(parsed.portLinks, [{ portUuid: "port", netCode: parsed.nets[0]!.code }]);
        assert.equal(parsed.nets[0]!.status, "partial");
        assert.equal(parsed.childSheets[0]!.pins[0]!.status, "partial");
    }
    for (const parsed of [parse(''), parse('(label "SIG" (at 10 0 0) (uuid "other"))'), parse(cross + label),
        parse(label + '(label "SECOND" (at 5 0 0) (uuid "other"))'),
        parse(wire + '(no_connect (at 5 0) (uuid "skip"))')]) {
        assert.deepEqual(parsed.portLinks, []);
    }
});

test("equal label text on different sheets does not collapse local and global scope", async () => {
    const { parseKicadSchematic } = await import(
        "../../../packages/embedded-tools/src/hardware-context/parsers/kicad-schematic.ts");
    const root = truth.cases.find((entry) => entry.file === "root.kicad_sch")!;
    const child = truth.cases.find((entry) => entry.file === "child.kicad_sch")!;
    const rootContext = parseKicadSchematic(
        readFileSync(new URL(root.file, fixtureDirectory), "utf8"), root.file, root.sheetPath);
    const childContext = parseKicadSchematic(
        readFileSync(new URL(child.file, fixtureDirectory), "utf8"), child.file, child.sheetPath);
    const rootShared = rootContext.nets.find((net) => net.name === "SHARED");
    const childShared = childContext.nets.find((net) => net.name === "SHARED");

    assert.ok(rootShared);
    assert.ok(childShared);
    assert.equal(rootShared.scope, "global");
    assert.equal(childShared.scope, "sheet");
    assert.notEqual(rootShared.code, childShared.code);
    assert.ok(childContext.edges.every((edge) => edge.source.sheetPath === child.sheetPath));
});

test("unsupported, malformed, and oversized schematic input fails closed without edges", async () => {
    const { parseKicadSchematic, KICAD_SCHEMATIC_CAPABILITY } = await import(
        "../../../packages/embedded-tools/src/hardware-context/parsers/kicad-schematic.ts");
    const malformed = readFileSync(new URL("malformed.kicad_sch", fixtureDirectory), "utf8");
    const oversized = readFileSync(new URL("oversized.txt", fixtureDirectory), "utf8");
    const unsupported = readFileSync(new URL("root.kicad_sch", fixtureDirectory), "utf8")
        .replace("20250114", "20990101");
    const malformedResult = parseKicadSchematic(malformed, "malformed.kicad_sch");
    const oversizedResult = parseKicadSchematic(oversized, "oversized.txt");
    const unsupportedResult = parseKicadSchematic(unsupported, "future.kicad_sch");

    assert.equal(malformedResult.ok, false);
    assert.deepEqual(malformedResult.edges, []);
    assert.ok(malformedResult.diagnostics.some((diagnostic) => diagnostic.severity === "error"));
    assert.equal(oversizedResult.ok, false);
    assert.deepEqual(oversizedResult.edges, []);
    assert.ok(oversizedResult.diagnostics.some((diagnostic) => diagnostic.code === "input-too-large"));
    assert.equal(unsupportedResult.ok, false);
    assert.deepEqual(unsupportedResult.edges, []);
    assert.ok(unsupportedResult.diagnostics.some((diagnostic) => diagnostic.code === "unsupported-version"));
    assert.ok(KICAD_SCHEMATIC_CAPABILITY.limits.maxBytes > 0);
});

test("wire crossings need a junction while endpoint T connections are joined", async () => {
    const { parseKicadSchematic } = await import(
        "../../../packages/embedded-tools/src/hardware-context/parsers/kicad-schematic.ts");
    const source = (objects: string) => `(kicad_sch (version 20250114) (generator "eeschema")
        (uuid "sheet-routing") ${objects})`;
    const horizontal = `(wire (pts (xy 0 0) (xy 10 0)) (uuid "wire-horizontal"))`;
    const verticalCrossing = `(wire (pts (xy 5 -5) (xy 5 5)) (uuid "wire-vertical"))`;
    const crossing = parseKicadSchematic(source(`${horizontal} ${verticalCrossing}`));
    const crossingWithLabel = parseKicadSchematic(source(`${horizontal} ${verticalCrossing}
        (label "AT_CROSSING" (at 5 0 0) (uuid "label-at-crossing"))`));
    const junction = parseKicadSchematic(source(`${horizontal} ${verticalCrossing}
        (junction (at 5 0) (uuid "junction-crossing"))`));
    const tee = parseKicadSchematic(source(`${horizontal}
        (wire (pts (xy 5 0) (xy 5 5)) (uuid "wire-tee"))`));
    const crossingWithCollinearT = parseKicadSchematic(source(`${horizontal} ${verticalCrossing}
        (wire (pts (xy 5 0) (xy 5 10)) (uuid "wire-tee-continuation"))
        (label "H_RUN" (at 0 0 0) (uuid "label-h-run"))
        (label "V_RUN" (at 5 -5 0) (uuid "label-v-run"))
        (label "T_RUN" (at 5 10 0) (uuid "label-t-run"))`));

    assert.equal(crossing.ok, true);
    assert.equal(crossing.nets.length, 2, "an interior crossing without a junction must stay separate");
    assert.equal(crossingWithLabel.nets.length, 3,
        "a label at an unmarked crossing remains isolated instead of joining both wire runs");
    assert.ok(crossingWithLabel.nets.every((net) => net.status !== "confirmed"));
    assert.ok(crossingWithLabel.diagnostics.some((diagnostic) => diagnostic.code === "unmarked-interior-crossing"));
    assert.equal(junction.ok, true);
    assert.equal(junction.nets.length, 1, "an explicit junction joins the crossing wires");
    assert.equal(tee.ok, true);
    assert.equal(tee.nets.length, 1, "a wire endpoint touching another wire is a T connection");
    assert.equal(crossingWithCollinearT.ok, true);
    const horizontalNet = crossingWithCollinearT.nets.find((net) => net.name === "H_RUN");
    const continuedRun = crossingWithCollinearT.nets.find((net) => net.code !== horizontalNet?.code);
    assert.ok(horizontalNet && continuedRun);
    assert.equal(crossingWithCollinearT.nets.length, 2,
        "the collinear T continuation forms one run while the perpendicular run stays separate");
    assert.notEqual(horizontalNet.code, continuedRun.code,
        "the perpendicular unmarked crossing remains disconnected when a third wire ends there");
    assert.ok(crossingWithCollinearT.diagnostics.some((diagnostic) => diagnostic.code === "conflicting-net-labels" &&
        /T_RUN.*V_RUN|V_RUN.*T_RUN/u.test(diagnostic.message)),
        "the third wire endpoint continues the collinear crossing run");
});

test("a pin at an unmarked interior crossing remains unresolved", async () => {
    const { parseKicadSchematic } = await import(
        "../../../packages/embedded-tools/src/hardware-context/parsers/kicad-schematic.ts");
    const fixture = readFileSync(new URL("root.kicad_sch", fixtureDirectory), "utf8");
    const withPinAtCrossing = fixture.replace(
        '(wire (pts (xy 44.92 40) (xy 50 40)) (stroke (width 0) (type default))',
        '(wire (pts (xy 40 40) (xy 50 40)) (stroke (width 0) (type default))')
        .replace('(sheet_instances', `
        (wire (pts (xy 44.92 35) (xy 44.92 45)) (uuid "wire-through-pin-crossing"))
        (sheet_instances`);
    const parsed = parseKicadSchematic(withPinAtCrossing, "pin-crossing.kicad_sch");
    const pin = parsed.pins.find((entry) => entry.ref === "U1" && entry.unit === 1 && entry.number === "1");

    assert.equal(parsed.ok, true, JSON.stringify(parsed.diagnostics));
    assert.ok(pin);
    assert.equal(pin.connection, "unknown",
        "coordinate coincidence at an unmarked crossing does not prove the pin unconnected or connected");
    assert.equal(pin.status, "partial");
    assert.ok(parsed.edges.every((edge) => edge.pinObjectId !== pin.source.objectId),
        "the ambiguous pin must not be emitted as a connected edge");
    assert.ok(parsed.diagnostics.some((diagnostic) => diagnostic.code === "unmarked-interior-crossing"));
});

test("conflicting no-connect, repeated wire identity, and unsupported geometry do not yield confirmed topology", async () => {
    const { parseKicadSchematic } = await import(
        "../../../packages/embedded-tools/src/hardware-context/parsers/kicad-schematic.ts");
    const fixture = readFileSync(new URL("root.kicad_sch", fixtureDirectory), "utf8");
    const conflict = fixture.replace("(sheet_instances", `
        (no_connect (at 44.92 40) (uuid "no-connect-on-wire"))
        (sheet_instances`);
    const duplicateWireIdentity = fixture.replace(
        'uuid "11000000-0000-4000-8000-000000000001"',
        'uuid "11000000-0000-4000-8000-000000000002"');
    const nonOrthogonal = `(kicad_sch (version 20250114) (generator "eeschema") (uuid "sheet-angle")
        (wire (pts (xy 0 0) (xy 10 10)) (uuid "wire-angle"))
        (label "UNCERTAIN" (at 0 0 0) (uuid "label-angle")))`;
    const unknownObject = `(kicad_sch (version 20250114) (generator "eeschema") (uuid "sheet-unknown")
        (wire (pts (xy 0 0) (xy 10 0)) (uuid "wire-known"))
        (label "UNCERTAIN" (at 0 0 0) (uuid "label-known"))
        (bus (pts (xy 0 0) (xy 0 10)) (uuid "unsupported-bus")))`;
    const conflictResult = parseKicadSchematic(conflict, "conflict.kicad_sch");
    const duplicateResult = parseKicadSchematic(duplicateWireIdentity, "duplicate-wire.kicad_sch");
    const angleResult = parseKicadSchematic(nonOrthogonal, "angle.kicad_sch");
    const unknownResult = parseKicadSchematic(unknownObject, "unknown.kicad_sch");

    assert.ok(!conflictResult.ok || conflictResult.edges.every((edge) => edge.status !== "confirmed"),
        "a pin cannot be simultaneously no-connect and attached to a confirmed edge");
    assert.ok(conflictResult.diagnostics.some((diagnostic) => /no.?connect.*(wire|net)|(?:wire|net).*no.?connect/iu
        .test(diagnostic.code) || diagnostic.code === "no-connect-conflict"));
    assert.equal(duplicateResult.ok, false, "duplicate wire UUIDs make source identity ambiguous");
    assert.deepEqual(duplicateResult.edges, []);
    assert.ok(duplicateResult.diagnostics.some((diagnostic) => diagnostic.code === "duplicate-wire-uuid"));
    assert.ok(!angleResult.ok || angleResult.nets.every((net) => net.status !== "confirmed"),
        "an unsupported segment must not leave an affected net confirmed");
    assert.ok(angleResult.diagnostics.some((diagnostic) => diagnostic.code === "unsupported-wire-angle"));
    assert.ok(!unknownResult.ok || unknownResult.nets.every((net) => net.status !== "confirmed"),
        "an unsupported topology object must not leave the schematic fully confirmed");
    assert.ok(unknownResult.diagnostics.some((diagnostic) => diagnostic.code === "unknown-schematic-object"));
});

test("unsupported pin transforms and missing or hidden pin mappings remain unresolved", async () => {
    const { parseKicadSchematic } = await import(
        "../../../packages/embedded-tools/src/hardware-context/parsers/kicad-schematic.ts");
    const fixture = readFileSync(new URL("root.kicad_sch", fixtureDirectory), "utf8");
    const rotated = fixture.replace(
        '(symbol (lib_id "Fixture:Pair") (at 50 40 0) (unit 1)',
        '(symbol (lib_id "Fixture:Pair") (at 50 40 90) (unit 1)');
    const mirrored = fixture.replace(
        '(symbol (lib_id "Fixture:Pair") (at 50 40 0) (unit 1)',
        '(symbol (lib_id "Fixture:Pair") (at 50 40 0) (mirror x) (unit 1)');
    const missingPin = fixture.replace(
        '(pin "1" (uuid "31000000-0000-4000-8000-000000000001"))',
        '(pin "1" (uuid "31000000-0000-4000-8000-000000000001"))\n\t\t(pin "9" (uuid "31000000-0000-4000-8000-000000000009"))');
    const hiddenPin = fixture.replace(
        '(name "A") (number "1")',
        '(name "A") (number "1") (hide)');
    const rotatedResult = parseKicadSchematic(rotated, "rotated.kicad_sch");
    const mirroredResult = parseKicadSchematic(mirrored, "mirrored.kicad_sch");
    const missingResult = parseKicadSchematic(missingPin, "missing-pin.kicad_sch");
    const hiddenResult = parseKicadSchematic(hiddenPin, "hidden-pin.kicad_sch");

    for (const parsed of [rotatedResult, mirroredResult]) {
        const pin = parsed.pins.find((entry) => entry.ref === "U1" && entry.unit === 1 && entry.number === "1");
        assert.ok(pin);
        assert.equal(pin.connection, "unknown");
        assert.notEqual(pin.status, "confirmed");
        assert.ok(parsed.edges.every((edge) => edge.ref !== "U1" || edge.unit !== 1));
    }
    const absentMapping = missingResult.pins.find((entry) => entry.ref === "U1" && entry.number === "9");
    assert.ok(absentMapping);
    assert.equal(absentMapping.connection, "unknown");
    assert.notEqual(absentMapping.status, "confirmed");
    const hiddenMapping = hiddenResult.pins.find((entry) => entry.ref === "U1" && entry.unit === 1 && entry.number === "1");
    assert.ok(hiddenMapping);
    assert.equal(hiddenMapping.connection, "unknown");
    assert.notEqual(hiddenMapping.status, "confirmed");
});
