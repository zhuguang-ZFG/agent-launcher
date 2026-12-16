import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import test from "node:test";
import { fixture } from "./harness.ts";

type Receipt = { commandId: string; data?: Record<string, unknown>; error?: { code: string } };

test('hardware.inspect distinguishes EasyEDA wire labels from explicit PCB pads', t => {
    const {run, write} = fixture(t);
    const inspect = (file: string, lines: unknown[][]) => run(['command', 'hardware.inspect', '--path',
        write(file, lines.map(line => JSON.stringify(line)).join('\n')), '--ref', 'U1', '--json']);
    const sch = inspect('board.sch', [['DOCTYPE','SCH','1.1'], ['COMPONENT','a'], ['ATTR','d','a','Designator','U1'],
        ['WIRE','w',[[0,0,10,0]]], ['ATTR','n','w','NET','VCC']]);
    assert.equal(receipt(sch.stdout).data!.nets, 1);
    assert.equal(receipt(sch.stdout).data!.edges, 0);
    const rows = [['DOCTYPE','PCB','1.4'], ['COMPONENT','a'], ['ATTR','d',0,'a',3,0,0,'Designator','U1'],
        ['NET','VCC'], ['PAD_NET','a','1','VCC'], ['PAD_NET','a','2','missing']];
    const pcb = receipt(inspect('board.pcb', rows).stdout).data!;
    assert.equal(pcb.completeness, 'partial');
    assert.deepEqual((pcb.lookup as {pins: {net:string|null}[]}).pins.map(p => p.net), ['VCC', null]);
    assert.notEqual(inspect('dup.epcb', [...rows, ['PAD_NET','a','1','GND']]).status, 0);
    assert.notEqual(inspect('future.esch', [['DOCTYPE','SCH','9.0'], ['COMPONENT','x']]).status, 0);
});

test("ngspice CLI reports signed currents and rejects incomplete or failed simulations", t => {
    const { run, write } = fixture(t);
    const log = "Doing analysis at TEMP = 27 and TNOM = 27\nNo. of Data Rows : 1\nNode Voltage\nout 1.65\nSource Current\nv1#branch -1.65e-3\nTotal analysis time (seconds) = 0";
    const args = ["command", "hardware.inspect", "--path", write("op.log", log)];
    const parsed = receipt(run([...args, "--json"]).stdout).data!;
    assert.equal(parsed.measured, false);
    assert.deepEqual(parsed.currents, [{ name: "v1#branch", value: -0.00165, unit: "A", line: 6 }]);
    assert.match(run(args).stdout, /未经实板测量/u);
    const markdown = run([...args, '--format', 'markdown']);
    assert.match(markdown.stdout, /^# ngspice .*未经实板测量\s+out  +1.65 V.*\n    v1#branch  +-0.00165 A/u);
    assert.ok(markdown.stdout.includes(String(parsed.sourceDigest)));
    assert.notEqual(run([...args, '--format', 'markdown', '--json']).status, 0);
    for (const bad of [log.split("Total")[0], log + "\nError: failed", log.replace("out 1.65", "out NaN")]) {
        assert.notEqual(run([...args.slice(0, 3), write("bad.log", bad), "--json"]).status, 0);
    }
});

test('ERC displays findings and never accepts a report missing error checks', t => {
    const { run, write } = fixture(t);
    const report = { $schema: 'https://schemas.kicad.org/erc.v1.json', source: 'sample.kicad_sch', kicad_version: '10',
        included_severities: ['error', 'warning'], ignored_checks: [], sheets: [{ path: '/child/', violations: [
            { type: 'pin_not_connected', severity: 'error', description: 'unconnected', items: [{ description: 'U1 pin 2' }] }] }] };
    const inspect = () => run(['command', 'hardware.inspect', '--path', write('sample.erc.json', JSON.stringify(report))]);
    assert.match(inspect().stdout, /1 个错误.*\n.*child.*U1 pin 2/u);
    report.sheets[0].violations[0].description = '\n![external](https://example.invalid/image)';
    const result = run(['command', 'hardware.inspect', '--path', write('linked.erc.json', JSON.stringify(report)), '--format', 'markdown']);
    assert.match(result.stdout, /^# KiCad ERC .*\s+    error .*external.*U1 pin 2/u);
    assert.ok(result.stdout.trimEnd().split('\n').slice(2).every(line => line.startsWith('    ')));
    report.included_severities.shift();
    assert.notEqual(inspect().status, 0);
});

function receipt(stdout: string): Receipt {
    const value = JSON.parse(stdout) as Receipt;
    assert.equal(value.commandId, "hardware.inspect");
    return value;
}

test("hardware.inspect --ref keeps schematic units separate and returns only supported nets", (t) => {
    const { run } = fixture(t);
    const query = (file: string, ref: string) => {
        const path = fileURLToPath(new URL("../embedded-tools/fixtures/hardware-context/" + file, import.meta.url));
        const result = run(["command", "hardware.inspect", "--path", path, "--ref", ref, "--json"]);
        assert.equal(result.status, 0, result.stdout + result.stderr);
        return receipt(result.stdout).data!.lookup as { status: string; pins: { unit?: number; net: string | null;
            connection: string; electricalType?: string; mapping?: { version: string } }[] };
    };
    const pair = query("schematic/root.kicad_sch", "U1");
    assert.equal(pair.status, "multiple");
    assert.equal(pair.pins[0].electricalType, "passive");
    assert.equal(pair.pins[0].mapping?.version, "kicad-embedded/1");
    assert.deepEqual(pair.pins.map(p => [p.unit, p.net, p.connection]), [[1, "CTRL", "connected"], [2, null, "unknown"]]);
    assert.equal(query("minimal.net", "U1").pins[0].net, "VCC");
    assert.equal(query("minimal.net", "U10").status, "not-found");
});

test("KiCad export E shows explicit connectivity separately from missing footprint and dangling pin", t => {
    const { run } = fixture(t);
    const path = fileURLToPath(new URL("../embedded-tools/fixtures/hardware-context/schematic/root.net", import.meta.url));
    const data = receipt(run(["command", "hardware.inspect", "--path", path, "--ref", "U1", "--json"]).stdout).data!;
    assert.equal(data.completeness, "partial");
    assert.deepEqual((data.lookup as { pins: { net: string | null }[] }).pins.map(pin => pin.net), ["/CTRL", null]);
});

test("an unrelated empty net preserves confirmed pins without resolving partial nets", t => {
    const { run, write } = fixture(t);
    const path = write("mixed.net", `(export (version D)
        (components (comp (ref U1) (value MCU) (footprint QFP)))
        (nets (net (code 1) (name VCC) (node (ref U1) (pin 1)))
              (net (code 2) (name UNUSED)) (net (code 3) (node (ref U1) (pin 2)))))`);
    const data = receipt(run(["command", "hardware.inspect", "--path", path, "--ref", "U1", "--json"]).stdout).data!;
    assert.equal(data.completeness, "partial");
    assert.deepEqual((data.lookup as { pins: { net: string | null }[] }).pins.map(pin => pin.net), ["VCC", null]);
});

test("hardware.inspect reads KiCad netlists and preserves byte provenance", (t) => {
    const { run } = fixture(t);
    const file = fileURLToPath(new URL("../embedded-tools/fixtures/hardware-context/minimal.net", import.meta.url));
    const bytes = readFileSync(file);
    const result = run(["command", "hardware.inspect", "--path", file, "--json"]);
    const body = receipt(result.stdout).data!;

    assert.equal(result.status, 0, result.stderr);
    assert.equal(body.format, "kicad-netlist");
    assert.equal((body.functions as { status: string }).status, "unsupported");
    assert.equal(body.sourceDigest, createHash("sha256").update(bytes).digest("hex"));
    assert.equal(body.components, 1);
    assert.equal(body.nets, 1);
    assert.equal(body.edges, 1);
    assert.equal(body.completeness, "complete");
    assert.equal("sourceId" in body, false, "ephemeral inspection must not pretend to register a source");
});

test("hardware.inspect parses one schematic sheet and exposes unresolved hierarchy", (t) => {
    const { run } = fixture(t);
    const file = fileURLToPath(new URL("../embedded-tools/fixtures/hardware-context/schematic/root.kicad_sch", import.meta.url));
    const bytes = readFileSync(file);
    const result = run(["command", "hardware.inspect", "--path", file, "--json"]);
    const body = receipt(result.stdout).data!;

    assert.equal(result.status, 0, `${result.stdout}\n${result.stderr}`);
    assert.equal(body.format, "kicad-schematic");
    assert.equal(body.parserVersion, "kicad-schematic/2");
    assert.equal(body.revision, 1);
    const display = run(["command", "hardware.inspect", "--path", file, "--ref", "U1"]);
    assert.equal(display.status, 0, display.stderr);
    assert.ok(display.stdout.includes("上下文版本 1 · SHA-256 " + body.contextDigest));
    assert.match(display.stdout, /库定义行 [0-9]+ · 电气类型 passive/u);
    assert.equal(body.sourceDigest, createHash("sha256").update(bytes).digest("hex"));
    assert.equal(body.components, 3);
    assert.equal(body.pins, 2);
    assert.equal(body.nets, 3);
    assert.equal(body.edges, 1);
    assert.equal(body.childSheets, 1);
    assert.equal(body.unresolvedChildSheets, 1,
        "a single-file inspection must not treat an unparsed child file as connected");
    assert.equal(body.completeness, "partial");
    assert.equal("sourceId" in body, false, "inspection does not create a persistent HardwareContext source");
});

test("hardware.inspect binds label hints to the inspected sheet and drops them after a broken edit", t => {
    const { run, write } = fixture(t);
    const source = readFileSync(new URL("../embedded-tools/fixtures/hardware-context/schematic/root.kicad_sch", import.meta.url), "utf8")
        .replace("CTRL", "SDA").replace("SHARED", "SCL").replace("(at 70 60 0)", "(at 50 40 0)")
        .replace(/\(sheet\s+[\s\S]*?(?=\(symbol \(lib_id)/, "")
        .replace(/\(symbol \(lib_id "Missing:Ghost"[\s\S]*?(?=\(sheet_instances)/, "");
    const inspect = (text: string) => {
        const file = write("bus.kicad_sch", text);
        const result = run(["command", "hardware.inspect", "--path", file, "--json"]);
        assert.equal(result.status, 0, result.stdout + result.stderr);
        return JSON.parse(result.stdout).data;
    };
    const data = inspect(source);
    const [hint] = data.functions.candidates;
    assert.equal(hint?.kind, "i2c-label-hint", JSON.stringify(data));
    assert.equal(hint.status, "candidate");
    assert.equal(hint.contextDigest, data.contextDigest);
    assert.equal(hint.sourceDigest, createHash("sha256").update(source).digest("hex"));
    assert.ok(hint.unknowns.length);
    for (const id of [...hint.componentRefs, ...hint.pinRefs, ...hint.netRefs]) {
        assert.ok(data.functions.evidence.some((e: { objectId: string; line: number }) => e.objectId === id && e.line > 0));
    }
    const broken = inspect(source.slice(0, -5));
    assert.notEqual(broken.contextDigest, data.contextDigest);
    assert.equal(broken.functions.status, "parse-failed");
    assert.deepEqual(broken.functions.candidates, []);
});

test("E17 hardware.inspect displays unverified UART and SPI hints with source identity", t => {
    const { run, write } = fixture(t);
    const uart = readFileSync(new URL("../embedded-tools/fixtures/hardware-context/schematic/root.kicad_sch", import.meta.url), "utf8")
        .replace("CTRL", "TX").replace("SHARED", "RX")
        .replace(/\)\s+\(symbol "Pair_2_1"/, "")
        .replace(/\(sheet\s+[\s\S]*?(?=\(symbol \(lib_id)/, "")
        .replace(/\(symbol \(lib_id "Fixture:Pair"\) \(at 70 60 0\)[\s\S]*?(?=\(sheet_instances)/, "")
        .replace("(instances", '(pin "2" (uuid "31000000-0000-4000-8000-000000000002"))\n(instances');
    const spi = uart.replace('"TX"', '"SCK"').replace('"RX"', '"MOSI"')
        .replace('(name "B")', '(name "B") (number "3"))\n(pin passive line (at 5.08 5 180) (length 2.54) (name "C")')
        .replace("(instances", '(pin "3" (uuid "31000000-0000-4000-8000-000000000003"))\n(instances')
        .replace('(label "SCK"', '(label "MISO" (at 55.08 35 0) (uuid "12000000-0000-4000-8000-000000000003"))\n(label "SCK"');
    for (const [name, source] of [["UART", uart], ["SPI", spi]] as const) {
        const args = ["command", "hardware.inspect", "--path", write(name + ".kicad_sch", source)];
        const result = run([...args, "--json"]);
        assert.equal(result.status, 0, result.stdout + result.stderr);
        const { data } = JSON.parse(result.stdout);
        const [hint] = data.functions.candidates;
        assert.equal(hint?.kind, name.toLowerCase() + "-label-hint", JSON.stringify(data));
        assert.equal(hint.status, "candidate");
        assert.equal(hint.sourceDigest, createHash("sha256").update(source).digest("hex"));
        assert.equal(hint.contextDigest, data.contextDigest);
        const human = run(args);
        assert.equal(human.status, 0, human.stderr);
        assert.match(human.stdout, new RegExp("功能候选（未核验）.*" + name));
        assert.doesNotMatch(human.stdout, /undefined/);
    }
});
