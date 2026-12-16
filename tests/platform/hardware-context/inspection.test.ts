import assert from "node:assert/strict";
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test, type TestContext } from "node:test";
import { inspectHardwareFile } from "../../../apps/cli/src/backends/hardware.mjs";
import { createProjectTools } from "../../../packages/agent-runtime/src/main.ts";
import { readTool } from "../../../packages/agent-runtime/src/tools/read.ts";

const fixture = new URL("../embedded-tools/fixtures/hardware-context/", import.meta.url);
const schematic = readFileSync(new URL("schematic/root.kicad_sch", fixture), "utf8");
const bus = schematic.replace("CTRL", "SDA").replace("SHARED", "SCL").replace("(at 70 60 0)", "(at 50 40 0)")
    .replace(/\(sheet\s+[\s\S]*?(?=\(symbol \(lib_id)/, "")
    .replace(/\(symbol \(lib_id "Missing:Ghost"[\s\S]*?(?=\(sheet_instances)/, "");

function project(t: TestContext) {
    const root = mkdtempSync(join(tmpdir(), "e17-inspection-"));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    return root;
}

async function compare(root: string, path: string, content: string) {
    writeFileSync(join(root, path), content);
    const result = readTool(root, { path });
    const { path: local, ...summary } = await inspectHardwareFile(join(root, path));
    assert.equal(JSON.parse(result.text).revision, 1);
    assert.deepEqual(JSON.parse(result.text), JSON.parse(JSON.stringify(summary)));
    assert.ok(Buffer.byteLength(result.text) <= 24 * 1024);
    assert.equal(result.byteLength, Buffer.byteLength(content));
    assert.equal(result.lineCount, content.split(/\r\n|\r|\n/).length);
    assert.ok(!result.text.includes(local));
    return JSON.parse(result.text);
}

test("E17 project_read and CLI share one ephemeral source revision and closed candidate evidence", async t => {
    const root = project(t);
    const initial = await compare(root, "board.kicad_sch", bus + " ".repeat(70000));
    const tool = createProjectTools(root).find(tool => tool.name === "project_read")!;
    const result = await tool.execute("inspection", { path: "board.kicad_sch" }, undefined, undefined, {}) as {
        content: Array<{ text: string }>;
    };
    assert.deepEqual(JSON.parse(result.content[0].text.split("\n---\n")[1]), initial);
    assert.doesNotMatch(result.content[0].text, /\(lib_symbols/u);
    const [hint] = initial.functions.candidates;
    assert.equal(hint.kind, "i2c-label-hint");
    assert.equal(hint.contextDigest, initial.contextDigest);
    assert.equal(hint.sourceDigest, initial.sourceDigest);
    assert.deepEqual(new Set(initial.functions.evidence.map((e: { objectId: string }) => e.objectId)),
        new Set([...hint.componentRefs, ...hint.pinRefs, ...hint.netRefs]));
    const partial = await compare(root, "board.kicad_sch", schematic);
    assert.notEqual(partial.contextDigest, initial.contextDigest);
    assert.equal(partial.completeness, "partial");
    assert.equal(partial.unknownComponents, 1);
    assert.equal(partial.functions.status, "unknown");
    const net = await compare(root, "board.net", readFileSync(new URL("minimal.net", fixture), "utf8"));
    assert.equal(net.functions.status, "unsupported");
    assert.equal(net.edges, 1);
});

test("E17 malformed and oversized input never falls back to an unrestricted schematic read", async t => {
    const root = project(t);
    const path = "broken.kicad_sch";
    const marker = "private-note";
    const result = await compare(root, path, '(kicad_sch\n(text "' + marker + '")');
    assert.equal(result.functions.status, "parse-failed");
    assert.ok(!JSON.stringify(result).includes(marker));
    assert.equal(readTool(root, { path, startLine: 2, endLine: 2 }).text, '(text "private-note")');
    for (const content of [marker, Buffer.from([0xff, 0x80]), bus + " ".repeat(4 * 1024 * 1024)]) {
        writeFileSync(join(root, path), content);
        assert.throws(() => readTool(root, { path }), { code: "InvalidInput" });
    }
});

test("E17 UTF-8 limits drop whole candidates, evidence and oversized lookup rows", async t => {
    const root = project(t);
    const path = "large.kicad_sch";
    const oversized = bus.replace('(name "A")', '(name "' + "网".repeat(12000) + '")');
    const result = await compare(root, path, oversized);
    assert.equal(result.functions.truncated, true);
    assert.deepEqual(result.functions.candidates, []);
    assert.deepEqual(result.functions.evidence, []);
    const { lookup } = await inspectHardwareFile(join(root, path), "U1");
    assert.equal(lookup.truncated, true);
    assert.ok(Buffer.byteLength(JSON.stringify(lookup)) <= 24 * 1024);
});
