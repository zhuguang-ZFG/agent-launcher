import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { inspectHardwareFile } from '../src/backends/hardware.mjs';

function fixture(t) {
    const dir = mkdtempSync(join(tmpdir(), 'hardware formats '));
    t.after(() => rmSync(dir, { recursive: true, force: true, maxRetries: 3 }));
    const file = join(dir, 'input.txt');
    return async (text, ref) => {
        writeFileSync(file, text);
        const result = await inspectHardwareFile(file, ref);
        assert.equal(result.sourceDigest, createHash('sha256').update(text).digest('hex'));
        if (result.format !== 'kicad-netlist') {
            assert.equal(result.completeness, 'partial');
            assert.equal(result.edges, 0);
        }
        assert.equal(readFileSync(file, 'utf8'), text);
        return result;
    };
}

test('AP08.02 CSV header text inside a KiCad value keeps the native parser and connections', async t => {
    const netlist = '(export (version "D") (components (comp (ref "U1") (value "A,ref,B") (footprint "SOP8")) ' +
        '(comp (ref "R1") (value "1k") (footprint "0603"))) (nets (net (code "1") (name "IO") ' +
        '(node (ref "U1") (pin "1")) (node (ref "R1") (pin "2")))))';
    const result = await fixture(t)(netlist, 'U1');
    assert.equal(result.format, 'kicad-netlist');
    assert.equal(result.edges, 2);
    assert.equal(result.lookup.pins[0].net, 'IO');
});

test('AP08.02 quoted CSV component fields retain line numbers, literal text and no pin guesses', async t => {
    const inspect = fixture(t);
    const csv = '\uFEFFReference,Value,Footprint,Qty\r\nU1,"A, ""B""",SOP8,1\r\nR2,10k,0603,1\r\n';
    const result = await inspect(csv, 'U1');
    assert.equal(result.format, 'bom-csv');
    assert.equal(result.components, 2);
    assert.deepEqual(result.rows, [{ ref: 'U1', value: 'A, "B"', footprint: 'SOP8', quantity: 1, line: 2 }]);
    assert.equal(result.nets, 0);
    assert.deepEqual((await inspect(csv, 'R2')).rows.map(r => r.line), [3]);
    for (const bad of [csv.replace('R2', 'U1'), csv.replace('10k', '"10k'), csv.replace('0603,1', '0603,-1'),
        csv.replace('R2,10k', 'R2'), csv.replace('Qty', 'Value'), csv.replace('U1', 'U\u001b1')]) {
        await assert.rejects(inspect(bad), { code: 'InvalidInput' });
    }
});

const schematic = '<?xml version="1.0" encoding="UTF-8"?>\n<!DOCTYPE eagle SYSTEM "eagle.dtd">\n' +
    '<eagle version="9.6.2"><drawing><schematic><parts>\n' +
    '<part name="R2" library="device" deviceset="R" device="0603" value="A &amp; B"/>\n' +
    '</parts><sheets><sheet><nets><net name="VCC" class="0"/></nets></sheet></sheets></schematic></drawing></eagle>';

test('AP08.02 Eagle XML extracts only declared parts and sheet nets with their original lines', async t => {
    const inspect = fixture(t);
    const result = await inspect(schematic, 'R2');
    assert.equal(result.format, 'eagle-schematic');
    assert.deepEqual(result.rows, [{ ref: 'R2', library: 'device', deviceset: 'R', device: '0603', value: 'A & B', line: 4 }]);
    assert.deepEqual(result.labels, [{ name: 'VCC', sheet: 1, line: 5 }]);
    for (const bad of [schematic.replace('<parts>', '<parts>]]>'), schematic.slice(0, -8), schematic.replace('</nets>', '</net>'),
        schematic.replace('eagle.dtd', 'unknown.dtd'), schematic.replace('&amp;', '&unknown;'),
        schematic.replace('name="R2"', 'name="R2" name="R3"'), schematic.replace('<parts>', '<parts/>')]) {
        await assert.rejects(inspect(bad), { code: 'InvalidInput' });
    }
});

test('AP08.02 unsupported versions have a distinct exit code from damaged files', async t => {
    const inspect = fixture(t);
    for (const text of ['["DOCTYPE","SCH","9.0"]\n["COMPONENT","u"]', schematic.replace('9.6.2', '12.0.0'),
        '%PDF-2.0\n']) {
        await assert.rejects(inspect(text), { code: 'CapabilityUnsupported', exitCode: 4 });
    }
    for (const text of ['["DOCTYPE","SCH",false]', '%PDF-1.4\nBT (U1) Tj ET\n%%EOF\n']) {
        await assert.rejects(inspect(text), { code: 'InvalidInput', exitCode: 2 });
    }
});

test('AP08.02 BOM bounds its visible rows but still looks up the last original line', async t => {
    const inspect = fixture(t);
    const csv = 'Designator,Value\n' + Array.from({ length: 180 }, (_, i) => 'R' + i + ',10k').join('\n');
    const preview = await inspect(csv);
    assert.equal(preview.truncated, true);
    assert.equal(preview.rows.length, 128);
    assert.equal((await inspect(csv, 'R179')).rows[0].line, 181);
    assert.equal((await inspect(csv, 'R180')).refStatus, 'not-found');
});

test('AP08.02 PDF binds literal text to the referenced page stream and rejects corrupt offsets and length', async t => {
    const inspect = fixture(t);
    const content = 'BT /A 10 Tf (R1 \\(10k\\)) Tj ET';
    const objects = [
        '<< /Type /Catalog /Pages 2 0 R >>',
        '<< /Type /Pages /Kids [3 0 R] /Count 1 >>',
        '<< /Type /Page /Parent 2 0 R /MediaBox [0 0 600 800] /Contents 5 0 R /Resources << /Font << /A 4 0 R >> >> >>',
        '<< /Type /Font /Subtype /Type1 /BaseFont /Courier >>',
        '<< /Length ' + content.length + ' >>\nstream\n' + content + '\nendstream',
    ];
    let source = '%PDF-1.5\n', entries = 'xref\n0 6\n0000000000 65535 f \n';
    for (const [i, obj] of objects.entries()) {
        entries += String(source.length).padStart(10, '0') + ' 00000 n \n';
        source += (i + 1) + ' 0 obj\n' + obj + '\nendobj\n';
    }
    const pdf = source + entries + 'trailer\n<< /Size 6 /Root 1 0 R >>\nstartxref\n' + source.length + '\n%%EOF\n';
    const result = await inspect(pdf);
    assert.deepEqual(result.excerpts, [{ page: 1, streamObject: 5, text: 'R1 (10k)' }]);
    for (const bad of [pdf.replace('startxref\n' + source.length, 'startxref\n' + (source.length - 1)),
        pdf.replace('0000000009', '0000000008'), pdf.replace('/Length ' + content.length, '/Length 10'),
        pdf.replace('/Contents 5', '/Contents 7'), pdf.replace('/Count 1', '/Count 2')]) {
        await assert.rejects(inspect(bad), { code: 'InvalidInput' });
    }
});
