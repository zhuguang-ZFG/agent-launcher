import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";
import { test } from "node:test";
import { parseKicadSchematic } from "../../../packages/embedded-tools/src/hardware-context/parsers/kicad-schematic.ts";

const file = "mapping.kicad_sch";
const text = readFileSync(new URL("../embedded-tools/fixtures/hardware-context/schematic/" + file, import.meta.url), "utf8");
const pin = '(pin input line (at 0 0 0) (name "A") (number "1"))';
const parse = (input: string) => parseKicadSchematic(input, file);

test("E17 maps unit and number to exact embedded bytes and definition line independently of pin type", () => {
    const parsed = parse(text);
    const library = text.slice(text.indexOf("(lib_symbols"), text.indexOf('(symbol (lib_id')).trimEnd();
    const libraryDigest = createHash("sha256").update(library).digest("hex");
    assert.equal(parsed.edges[0]?.netName, "SCL");
    assert.deepEqual(parsed.pins[0]?.mapping, { version: "kicad-embedded/1", libraryDigest, unit: 1, line: 5 });
    assert.equal(parsed.pins[0]?.electricalType, "input");
    assert.deepEqual(parse(text.replace('"SCL"', '"VDD"')).pins[0]?.mapping, parsed.pins[0]?.mapping);
    assert.notEqual(parse(text.replace("input line", "output line")).pins[0]?.mapping?.libraryDigest, libraryDigest);
    assert.equal(parse(text.replace("Gate_1_1", "Gate_0_1")).pins[0]?.mapping?.unit, 0);
});

test("E17 duplicate, missing, hidden, malformed and unsupported mappings cannot create a pin edge", () => {
    for (const input of [
        text.replace(pin, pin + pin.replace("input", "output")),
        text.replace(pin, pin + pin.replace("(at 0", "(at 1")),
        text.replace("(lib_symbols", '(lib_symbols (symbol "Fixture:Gate")'),
        text.replace("(lib_symbols", "(lib_symbols) (lib_symbols"),
        text.replace('(lib_id "Fixture:Gate")', '(lib_id "Missing:Gate")'),
        text.replace("input line", "input line hide"), text.replace("input line", "input line (hide yes)"),
        text.replace("input line", "unexpected line"), text.replace("Gate_1_1", "Gate_2_1"),
        text.replace("Gate_1_1", "Other_1_1"), text.replace("Gate_1_1", "Gate_1_2"),
        text.replace("(unit 1)", "(unit 1) (convert 2)"), text.replace("(unit 1)", "(unit 1) (unit 2)"),
        text.replace('(uuid "gate-1")', '(alternate "B") (uuid "gate-1")'),
    ]) {
        const parsed = parse(input);
        assert.equal(parsed.edges.length, 0, input);
        assert.equal(parsed.pins[0]?.status, "unknown", input);
        assert.equal(parsed.pins[0]?.mapping, undefined);
        assert.equal(parsed.pins[0]?.electricalType, undefined);
        assert.notEqual(parsed.components[0]?.status, "confirmed");
        assert.ok(parsed.diagnostics.length > 0);
    }
});

test("E17 missing instances and conflicting format versions cannot produce complete topology", () => {
    const omitted = parse(text.replace('(pin "1" (uuid "gate-1"))', ""));
    assert.equal(omitted.components[0]?.status, "partial");
    assert.ok(omitted.diagnostics.some(d => d.code === "missing-instance-pin"));
    assert.equal(parse(text.replace("(version 20250114)", "(version 20250114) (version 1)")).ok, false);
});
