import assert from "node:assert/strict";
import test from "node:test";
import { classifyImportBoundary } from "../../../packages/embedded-tools/src/hardware-context/parsers/import-boundary.ts";
import { parseEasyEdaBom } from "../../../packages/embedded-tools/src/hardware-context/parsers/easyeda.ts";
import { parseEagleBom } from "../../../packages/embedded-tools/src/hardware-context/parsers/eagle.ts";

const META = { file: "board-bom.csv" };
const SHA = /^[a-f0-9]{64}$/u;

test("EasyEDA CSV BOM preserves source refs, row digests and explicit unknowns", () => {
    const csv = "Designator,Value,Footprint,Manufacturer Part,Quantity\r\nR1,10k,0603,RC0603,2\r\nC1,,0402,,1\r\n";
    const result = parseEasyEdaBom(csv, META);
    assert.equal(result.ok, true);
    assert.equal(result.executedCommands, 0);
    assert.equal(result.parserVersion, "easyeda-bom-v1");
    assert.match(result.sourceDigest, SHA);
    assert.deepEqual(result.components.map((component) => component.designator), ["R1", "C1"]);
    assert.deepEqual(result.components[0], {
        designator: "R1",
        value: "10k",
        footprint: "0603",
        manufacturerPart: "RC0603",
        quantity: 2,
        sourceFile: "board-bom.csv",
        row: 2,
        columns: { designator: 1, value: 2, footprint: 3, manufacturerPart: 4, quantity: 5 },
        rawRowDigest: result.components[0].rawRowDigest,
    });
    assert.match(result.components[0].rawRowDigest, SHA);
    assert.equal(result.components[1].value, "unknown");
    assert.equal(result.components[1].manufacturerPart, "unknown");
    assert.ok(result.diagnostics.some((entry) => entry.code === "BOM_FIELD_UNKNOWN"));

    const changed = parseEasyEdaBom(csv.replace("10k", "22k"), META);
    assert.notEqual(changed.components[0].rawRowDigest, result.components[0].rawRowDigest);
    assert.notEqual(changed.sourceDigest, result.sourceDigest);
    assert.match(result.components[0].columns.designator.toString(), /^1$/u);
});

test("EasyEDA JSON BOM parses components, duplicate designators fail, malformed and oversize reject", () => {
    const json = JSON.stringify({
        components: [
            { designator: "U1", value: "STM32F103", package: "LQFP-48", mpn: "STM32F103C8T6", qty: 1 },
            { designator: "u1", value: "OTHER" },
        ],
    });
    const duplicate = parseEasyEdaBom(json, { file: "bom.json" });
    assert.equal(duplicate.ok, false);
    assert.equal(duplicate.components.length, 1);
    assert.ok(duplicate.errors.some((entry) => entry.code === "BOM_DUPLICATE_DESIGNATOR"));
    assert.equal(duplicate.components[0].footprint, "LQFP-48");
    assert.equal(duplicate.components[0].quantity, 1);

    const malformed = parseEasyEdaBom("{not json", { file: "bom.json" });
    assert.equal(malformed.ok, false);
    assert.ok(malformed.errors.some((entry) => entry.code === "BOM_JSON_INVALID"));

    const missingColumn = parseEasyEdaBom("Value,Qty\n10k,1\n", META);
    assert.equal(missingColumn.ok, false);
    assert.ok(missingColumn.errors.some((entry) => entry.code === "BOM_MISSING_DESIGNATOR_COLUMN"));

    const oversize = parseEasyEdaBom("Designator,Value\nR1," + "x".repeat(1024 * 1024), META);
    assert.equal(oversize.ok, false);
    assert.ok(oversize.errors.some((entry) => entry.code === "BOM_TOO_LARGE"));
});

test("Eagle XML BOM parses parts, libraries and devicesets deterministically", () => {
    const xml = `<eagle version="9.6.2">
  <libraries>
    <library name="rcl"><devicesets><deviceset name="R-EU_0603"></deviceset></devicesets></library>
    <library name="mcu"></library>
  </libraries>
  <schematic>
    <parts>
      <part name="R1" value="10k" package="0603" deviceset="R-EU_0603" mpn="RC0603"/>
      <part name="U1" value="MCU &amp; logic" package="LQFP-48"/>
    </parts>
  </schematic>
  <board><plain/></board>
  <devicesets>
    <deviceset name="R-EU_0603"><devices><device name=""><connects><connect gate="G$1" pin="1" pad="1"/></connects></device></devices></deviceset>
  </devicesets>
</eagle>`;
    const result = parseEagleBom(xml, { file: "board.xml" });
    assert.equal(result.ok, true);
    assert.equal(result.executedCommands, 0);
    assert.match(result.sourceDigest, SHA);
    assert.equal(result.metadata.root, "eagle");
    assert.equal(result.metadata.version, "9.6.2");
    assert.deepEqual(result.metadata.libraries, ["rcl", "mcu"]);
    assert.equal(result.metadata.deviceSets[0].name, "R-EU_0603");
    assert.deepEqual(result.metadata.deviceSets[0].connects[0], { gate: "G$1", pin: "1", pad: "1", route: "any", line: 14 });
    assert.deepEqual(result.components.map((component) => component.designator), ["R1", "U1"]);
    assert.equal(result.components[0].value, "10k");
    assert.equal(result.components[0].footprint, "0603");
    assert.equal(result.components[0].manufacturerPart, "RC0603");
    assert.equal(result.components[1].value, "MCU & logic");
    assert.equal(result.components[1].manufacturerPart, "unknown");
    assert.match(result.components[0].rawElementDigest, SHA);
    assert.equal(result.components[0].line, 8);

    const duplicate = parseEagleBom(xml.replace('name="U1"', 'name="r1"'), { file: "board.xml" });
    assert.equal(duplicate.ok, false);
    assert.ok(duplicate.errors.some((entry) => entry.code === "EAGLE_DUPLICATE_DESIGNATOR"));
    assert.equal(duplicate.components.length, 1);
});

test("Eagle XML rejects DTD, entity declarations, malformed XML and oversized input", () => {
    const part = '<eagle version="9"><schematic><parts><part name="R1" value="1k"/></parts></schematic></eagle>';
    const doctype = `<!DOCTYPE eagle SYSTEM "http://example.invalid/eagle.dtd">\n${part}`;
    const dtd = parseEagleBom(doctype);
    assert.equal(dtd.ok, false);
    assert.ok(dtd.errors.some((entry) => entry.code === "EAGLE_DTD_FORBIDDEN"));
    const entity = parseEagleBom('<!DOCTYPE eagle [<!ENTITY xxe SYSTEM "file:///etc/passwd">]>\n' + part);
    assert.equal(entity.ok, false);
    assert.ok(entity.errors.some((entry) => entry.code === "EAGLE_DTD_FORBIDDEN"));
    const undefinedEntity = parseEagleBom(part.replace("1k", "&xxe;"));
    assert.equal(undefinedEntity.components[0].value, "&xxe;", "entity references are never resolved or expanded");
    const malformed = parseEagleBom("<eagle><parts><part name=\"R1\"></parts></eagle>");
    assert.equal(malformed.ok, false);
    assert.ok(malformed.errors.some((entry) => entry.code === "EAGLE_MALFORMED_XML"));
    const oversize = parseEagleBom(part + " ".repeat(2 * 1024 * 1024));
    assert.equal(oversize.ok, false);
    assert.ok(oversize.errors.some((entry) => entry.code === "EAGLE_TOO_LARGE"));
});

test("import boundary accepts UTF-8 text and refuses PDF/image/binary without parsing", () => {
    const csv = new TextEncoder().encode("Designator,Value\nR1,10k\n");
    const supported = classifyImportBoundary(csv, { fileName: "bom.csv" });
    assert.equal(supported.status, "supported");
    assert.equal(supported.format, "csv");
    assert.equal(supported.executedCommands, 0);
    assert.match(supported.sourceDigest, SHA);
    assert.equal(classifyImportBoundary(new TextEncoder().encode('{"components":[]}')).format, "json");
    assert.equal(classifyImportBoundary(new TextEncoder().encode("<eagle/>")).format, "xml");

    const pdf = classifyImportBoundary(new TextEncoder().encode("%PDF-1.7\n1 0 obj\n"), { fileName: "drawing.pdf" });
    assert.equal(pdf.status, "needs-external-adapter");
    assert.equal(pdf.format, "pdf");
    assert.ok(pdf.diagnostics.some((entry) => entry.code === "PDF_REQUIRES_EXTERNAL_ADAPTER"));

    const png = classifyImportBoundary(Uint8Array.of(0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0x00));
    assert.equal(png.status, "needs-external-adapter");
    assert.equal(png.format, "image");
    assert.equal(png.mediaType, "image/png");

    const binary = classifyImportBoundary(Uint8Array.of(0xff, 0xfe, 0x00, 0xd8, 0x00));
    assert.equal(binary.status, "unsupported");
    assert.equal(binary.format, "binary");
    assert.ok(binary.diagnostics.some((entry) => entry.code === "BINARY_UNSUPPORTED"));
});
