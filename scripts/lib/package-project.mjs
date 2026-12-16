import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { verifyProductPackage } from './product-package.mjs';
import { workspaceRuntimeManifestDigest } from './workspace-runtime.mjs';

const sha256 = bytes => createHash('sha256').update(bytes).digest('hex');
const fixtures = 'tests/platform/embedded-tools/fixtures/hardware-context/schematic';
const rootUuid = '00000000-0000-4000-8000-000000000000';
const instance = '/10000000-0000-4000-8000-000000000005';
const members = [
    { file: 'root.kicad_sch', sheet: { uuid: rootUuid, path: '/' } },
    { file: 'child.kicad_sch', sheet: { uuid: '20000000-0000-4000-8000-000000000000', path: instance } },
    { file: 'pair.net', comparison: 'kicad-netlist' },
];

// Put one unit of U1 on each sheet. Only the hierarchical port joins the two
// physical pins, so a missing link reverses the expected comparison results.
function projectInputs(root) {
    const [parent, child] = members.slice(0, 2).map(({ file }) => readFileSync(join(root, fixtures, file), 'utf8'));
    const library = parent.slice(parent.indexOf('(lib_symbols'), parent.indexOf('(wire'));
    const second = parent.indexOf('(symbol (lib_id "Fixture:Pair") (at 70 60');
    const ghost = parent.indexOf('(symbol (lib_id "Missing:Ghost"');
    assert.ok(second > 0 && ghost > second && library.startsWith('(lib_symbols'), 'cross-sheet fixture changed');
    const unit = parent.slice(second, ghost).replace('/' + rootUuid, '/' + rootUuid + instance);
    const sheets = [parent.slice(0, second).replace('(label "CHILD_SIG"', '(label "CTRL"') + ')',
        child.replace('(lib_symbols)', () => library + unit).replace('(at 10 10 0)', '(at 75.08 60 0)')];
    const exports = ['', ') (net (code "2") (name "B")'].map(separator =>
        '(export (version "E") (components (comp (ref "U1") (value "Pair"))) (nets (net (code "1") (name "A") ' +
        '(node (ref "U1") (pin "1"))' + separator + ' (node (ref "U1") (pin "2")))))');
    return { sheets, exports };
}

// Sent to the packaged Node on stdin. Its only product imports are absolute
// URLs under the verified candidate, and all state stays in the scratch root.
async function probe(members) {
    const { copyFileSync, renameSync } = await import('node:fs');
    const { resolve } = await import('node:path');
    const load = name => import(process.argv[2] + name + '.ts');
    const { WorkspaceStore } = await load('workspace-service/src/store');
    const { ContentStore } = await load('workspace-service/src/content/store');
    const { ProjectSourceAuthority } = await load('workspace-service/src/content/source-manifest');
    const hardware = name => load('embedded-tools/src/hardware-context/' + name);
    const { FileHardwareSourceStore } = await hardware('source-store');
    const { runParseWorker } = await hardware('parse-worker');
    const { compareProjectExport } = await hardware('project-schematic');
    const owner = { rootId: '33333333-3333-4333-8333-333333333333', restoreGeneration: '44444444-4444-4444-8444-444444444444' };
    const principal = { rootId: owner.rootId, principalIdentity: 'fixture-owner' };
    const binding = { ...principal, projectId: '11111111-1111-4111-8111-111111111111', worktreeId: 'fixture',
        sourceRevision: 1, rootRevision: 1, directory: resolve('project'), members };
    let allowed = true;
    const current = () => allowed ? binding : undefined;
    const db = resolve('workspace.sqlite');
    const blobs = resolve('content');
    const writer = WorkspaceStore.create(db, owner);
    const store = ContentStore.create(blobs);
    let published;
    try { published = ProjectSourceAuthority.forWorkspace(store, writer, current).publish(); }
    finally { writer.close(); store.close(); }

    const reopened = WorkspaceStore.open(db, owner);
    const content = ContentStore.open(blobs);
    try {
        const workspace = ProjectSourceAuthority.forWorkspace(content, reopened, current);
        const schematic = { workspace, sources: new FileHardwareSourceStore(resolve('registry')), target: 'pair', boardRevision: 'A' };
        const auth = { principal, sourceScope: { kind: 'root-local', ...principal }, schematic };
        const parse = sourceManifestRef => runParseWorker({ sourceManifestRef }, auth);
        function rejection(ref) {
            const result = parse(ref);
            if (result.ok !== false) throw new Error('Unexpected project admission');
            return result.code;
        }
        function inspect(manifest) {
            const result = parse(manifest);
            if (!result.ok || !result.registered) throw new Error('Project registration failed');
            const { context } = result;
            const { sheets, links } = context.schematicProject;
            const comparison = compareProjectExport(schematic, context, principal);
            return { manifest, sheets, links, edges: context.edges, contextDigest: context.digest, comparison };
        }
        const first = inspect(workspace.publishedReference());
        renameSync('split.net', 'project/pair.net');
        const rejections = { exportDrift: rejection(published) };
        binding.sourceRevision++;
        const second = inspect(workspace.publish());
        rejections.oldManifest = rejection(published);
        allowed = false;
        rejections.withdrawn = rejection(second.manifest);
        allowed = true;
        workspace.publishedReference();
        // Keep the old inode alive while replacing the child with identical bytes.
        renameSync('project/child.kicad_sch', 'old.kicad_sch');
        copyFileSync('old.kicad_sch', 'project/child.kicad_sch');
        rejections.replacedSheet = rejection(second.manifest);
        console.log(JSON.stringify({ published, revisions: [first, second], rejections }));
    } finally { reopened.close(); content.close(); }
}

function validate({ published, revisions, rejections }, inputs) {
    assert.equal(revisions.length, 2);
    assert.deepEqual(revisions[0].manifest, published);
    assert.notEqual(revisions[0].manifest.digest, revisions[1].manifest.digest);
    for (const [i, { manifest, sheets, links, edges, contextDigest, comparison }] of revisions.entries()) {
        assert.equal(manifest.version, String(i + 1));
        assert.match(manifest.digest, /^[a-f0-9]{64}$/);
        assert.equal(sheets.length, 2);
        assert.equal(links.length, 1, 'cross-sheet port missing or ambiguous');
        const [link] = links;
        assert.equal(link.kind, 'hierarchical');
        assert.equal(link.portObjectId, 'sheet-pin:12000000-0000-4000-8000-000000000004');
        assert.equal(edges.length, 2);
        for (const [j, bytes] of inputs.sheets.entries()) {
            const { file, sheet } = members[j];
            assert.deepEqual(sheets.find(s => s.file === file), { file, ...sheet, digest: sha256(bytes), byteLength: Buffer.byteLength(bytes) });
            const edge = edges.find(e => e.source.file === file && e.source.sheetPath === sheet.path);
            assert.ok(edge?.ref === 'U1' && edge.unit === j + 1 && edge.pin === String(j + 1) &&
                edge.status === 'confirmed' && edge.netCode === (j ? link.to : link.from), 'cross-sheet pin mismatch');
        }
        assert.equal(comparison.schematic.sourceId, manifest.id);
        assert.equal(comparison.schematic.contentDigest, manifest.digest);
        assert.match(contextDigest, /^[a-f0-9]{64}$/);
        assert.equal(comparison.schematic.contextDigest, contextDigest);
        assert.match(comparison.netlist.contextDigest, /^[a-f0-9]{64}$/);
        assert.notEqual(comparison.netlist.sourceId, manifest.id);
        assert.equal(comparison.netlist.contentDigest, sha256(inputs.exports[i]));
        assert.equal(comparison.status, i ? 'conflict' : 'agree');
        const [finding] = comparison.findings;
        assert.equal(finding.status, 'confirmed');
        assert.equal(finding.code, i ? 'net-split-conflict' : 'confirmed-connectivity-agreement');
        assert.ok(edges.every(edge => finding.schematicRefs.some(ref => ref.objectId === edge.source.objectId && ref.file === edge.source.file)));
        assert.equal(finding.netlistRefs.length, 2);
        assert.ok(finding.netlistRefs.every(ref => ref.file === 'pair.net'));
    }
    assert.deepEqual(rejections, { exportDrift: 'ContextMismatch', oldManifest: 'ContextMismatch',
        withdrawn: 'ContextMismatch', replacedSheet: 'ContextMismatch' });
}

function executeProject({ directory, digest }, root) {
    const pkg = verifyProductPackage(directory, digest);
    const runtime = join(pkg.directory, 'runtime/workspace-runtime');
    const workspaceRuntimeSha256 = workspaceRuntimeManifestDigest(runtime);
    const inputs = projectInputs(root);
    const cwd = mkdtempSync(join(realpathSync.native(tmpdir()), 'Embit 跨页 '));
    try {
        mkdirSync(join(cwd, 'project'));
        [...inputs.sheets, inputs.exports[0]].forEach((bytes, i) => writeFileSync(join(cwd, 'project', members[i].file), bytes));
        writeFileSync(join(cwd, 'split.net'), inputs.exports[1]);
        const env = { SystemRoot: process.env.SystemRoot, WINDIR: process.env.WINDIR, PATH: '', HOME: cwd,
            TEMP: cwd, TMP: cwd, USERPROFILE: cwd, LOCALAPPDATA: join(cwd, 'local'), APPDATA: join(cwd, 'roaming') };
        const child = spawnSync(join(pkg.directory, 'runtime/node.exe'), ['--input-type=module', '-',
            pathToFileURL(join(runtime, 'packages')).href + '/'], { cwd, env, encoding: 'utf8', windowsHide: true,
            input: 'await (' + probe.toString() + ')(' + JSON.stringify(members) + ');', timeout: 20_000, maxBuffer: 1024 * 1024 });
        if (child.error || child.status !== 0) throw new Error('cross-sheet workspace failed (' + (child.error?.code ?? child.status) + ')');
        const result = JSON.parse(child.stdout);
        validate(result, inputs);
        return { fixtures, workspaceRuntimeSha256, exitCode: child.status, stdoutSha256: sha256(child.stdout),
            revisions: result.revisions.map(({ manifest, sheets, links, comparison }) => ({ manifest, sheets, link: links[0], comparison })),
            rejections: result.rejections };
    } finally { rmSync(cwd, { recursive: true, force: true, maxRetries: 3 }); }
}

export const projectExecutors = { 'cross-sheet-project-source-identity': executeProject };

// Repository-authored boundary samples, not vendor exports or a visual corpus.
function summaryPdf() {
    const content = 'BT /F1 12 Tf 24 48 Td (U1 sample controller) Tj ET\n';
    const objects = [
        '<< /Type /Catalog /Pages 2 0 R >>',
        '<< /Type /Pages /Kids [3 0 R] /Count 1 >>',
        '<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 100] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>',
        '<< /Length ' + content.length + ' >>\nstream\n' + content + 'endstream',
        '<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>',
    ];
    let pdf = '%PDF-1.4\n';
    const offsets = ['0000000000 65535 f '];
    for (const object of objects) {
        offsets.push(String(pdf.length).padStart(10, '0') + ' 00000 n ');
        pdf += (offsets.length - 1) + ' 0 obj\n' + object + '\nendobj\n';
    }
    return pdf + 'xref\n0 ' + offsets.length + '\n' + offsets.join('\n') +
        '\ntrailer\n<< /Size ' + offsets.length + ' /Root 1 0 R >>\nstartxref\n' + pdf.length + '\n%%EOF\n';
}

function importSamples() {
    const records = rows => rows.map(row => JSON.stringify(row)).join('\n') + '\n';
    const sheet = records([['DOCTYPE', 'SCH', '1.1'], ['COMPONENT', 'a'], ['ATTR', 'd', 'a', 'Designator', 'U1'],
        ['WIRE', 'w', [[0, 0, 10, 0]]], ['ATTR', 'n', 'w', 'NET', 'CTRL']]);
    const pcb = records([['DOCTYPE', 'PCB', '1.4'], ['COMPONENT', 'a'], ['ATTR', 'd', 0, 'a', 3, 0, 0, 'Designator', 'U1'],
        ['NET', 'CTRL'], ['PAD_NET', 'a', '1', 'CTRL'], ['PAD_NET', 'a', '2', 'missing']]);
    const eagle = '<?xml version="1.0" encoding="utf-8"?>\n<eagle version="9.6.2"><drawing>' +
        '<layers><layer number="91" name="Nets" color="2" fill="1"/></layers><schematic>' +
        '<libraries/><parts>\n<part name="U1" library="demo" deviceset="Controller" device="SOIC8"/>\n' +
        '</parts><sheets><sheet><instances/><busses/><nets>\n<net name="CTRL" class="0"/>\n' +
        '</nets></sheet></sheets></schematic></drawing></eagle>';
    const bom = 'Designator,Value,Footprint,Quantity\r\nU1,"Sample, controller",SOIC-8,1\r\n';
    const pdf = summaryPdf();
    return [
        ['control.esch', sheet, 'partial'], ['control.epcb', pcb, 'partial'],
        ['bad.esch', sheet + '["ATTR",', 'damaged'], ['bad.epcb', pcb + '["PAD_NET","a","1","CTRL"]', 'damaged'],
        ['future.esch', sheet.replace('"1.1"', '"9.0"'), 'future'],
        ['eagle.sch', eagle, 'normal'], ['bad.sch', eagle.slice(0, -12), 'damaged'],
        ['illegal-text.sch', eagle.replace('<parts>', '<parts>]]>'), 'damaged'],
        ['bom.csv', bom, 'normal'], ['bad.csv', bom.replace('controller"', 'controller'), 'damaged'],
        ['summary.pdf', pdf, 'normal'], ['bad.pdf', pdf.slice(0, pdf.indexOf('endstream')), 'damaged'],
        ['bad-offset.pdf', pdf.replace(/startxref\n(\d+)/u, (_, offset) => 'startxref\n' + (Number(offset) - 1)), 'damaged'],
    ];
}

function easyEdaEvidence(data, file, path, inputSha256) {
    const pcb = file === 'control.epcb';
    assert.equal(data.path, path);
    assert.equal(data.sourceDigest, inputSha256);
    assert.equal(data.ok, true);
    assert.equal(data.format, pcb ? 'easyeda-pro-pcb' : 'easyeda-pro-schematic');
    assert.equal(data.version, pcb ? '1.4' : '1.1');
    assert.equal(data.parserVersion, 'easyeda-pro/1');
    assert.equal(data.completeness, 'partial');
    assert.deepEqual([data.diagnostics, data.warnings, data.errors], [1, 1, 0]);
    assert.deepEqual(data.diagnosticCodes, [pcb ? 'pad-net-only' : 'wire-labels-only']);
    assert.deepEqual([data.components, data.nets, data.wires, data.pins, data.edges], pcb ? [1, 1, 0, 2, 1] : [1, 1, 1, null, 0]);
    assert.deepEqual(data.netNames, ['CTRL']);
    assert.deepEqual(data.lookup, {
        ref: 'U1', status: 'partial', truncated: false, symbols: [{ id: 'a', line: 2, Designator: 'U1' }],
        pins: pcb ? [{ number: '1', line: 5, net: 'CTRL', connection: 'connected' },
            { number: '2', line: 6, net: null, connection: 'unknown' }] : [],
    });
    assert.deepEqual(data.functions.candidates, []);
    const { sourceDigest, format, version, parserVersion, completeness, diagnosticCodes, edges, lookup } = data;
    return { sourceDigest, format, version, parserVersion, completeness, diagnosticCodes, edges, lookup };
}

function formatEvidence(data, file, path, inputSha256) {
    const [format, diagnostic] = {
        'eagle.sch': ['eagle-schematic', 'parts-and-net-labels-only'],
        'bom.csv': ['bom-csv', 'component-fields-only'],
        'summary.pdf': ['pdf-summary', 'explicit-text-only'],
    }[file];
    assert.equal(data.path, path);
    assert.equal(data.sourceDigest, inputSha256);
    assert.equal(data.format, format);
    assert.equal(data.parserVersion, format + '/1');
    assert.equal(data.ok, true);
    assert.equal(data.truncated, false);
    assert.equal(data.completeness, 'partial');
    assert.deepEqual([data.diagnostics, data.warnings, data.errors], [1, 1, 0]);
    assert.deepEqual(data.diagnosticCodes, [diagnostic]);
    assert.deepEqual([data.components, data.pins, data.nets, data.edges], [file === 'summary.pdf' ? 0 : 1, null, file === 'eagle.sch' ? 1 : 0, 0]);
    assert.deepEqual(data.rows, file === 'summary.pdf' ? [] : file === 'eagle.sch'
        ? [{ line: 3, ref: 'U1', library: 'demo', deviceset: 'Controller', device: 'SOIC8' }]
        : [{ line: 2, ref: 'U1', value: 'Sample, controller', footprint: 'SOIC-8', quantity: 1 }]);
    assert.deepEqual(data.labels, file === 'eagle.sch' ? [{ name: 'CTRL', sheet: 1, line: 5 }] : []);
    assert.deepEqual(data.excerpts, file === 'summary.pdf' ? [{ page: 1, streamObject: 4, text: 'U1 sample controller' }] : []);
    const { sourceDigest, version, parserVersion, completeness, diagnosticCodes, edges, rows, labels, excerpts } = data;
    return { sourceDigest, format, version, parserVersion, completeness, diagnosticCodes, edges, rows, labels, excerpts };
}

function inspectSample(directory, cwd, env, [file, input, sample]) {
    const path = join(cwd, file);
    const inputSha256 = sha256(input);
    writeFileSync(path, input, { flag: 'wx' });
    const args = [join(directory, 'app/bin/embit.mjs'), 'command', 'hardware.inspect', '--path', path, '--json'];
    if (sample === 'partial') args.push('--ref', 'U1');
    const child = spawnSync(join(directory, 'runtime/node.exe'), args, { cwd, env, encoding: 'utf8',
        timeout: 20_000, windowsHide: true, maxBuffer: 1024 * 1024 });
    if (child.error || ![0, 2, 4].includes(child.status)) {
        throw new Error('hardware.inspect failed for ' + file + ' (' + (child.error?.code ?? child.status) + ')');
    }
    assert.equal(sha256(readFileSync(path)), inputSha256, 'hardware.inspect changed ' + file);
    const receipt = JSON.parse(child.stdout);
    assert.equal(receipt.schemaVersion, 1);
    assert.equal(receipt.commandId, 'hardware.inspect');
    assert.ok(!('sourceId' in receipt));
    const call = { file, sample, inputSha256, exitCode: child.status, stdoutSha256: sha256(child.stdout) };
    if (sample === 'partial' || (sample === 'normal' && child.status === 0)) {
        assert.equal(child.status, 0);
        assert.equal(receipt.kind, 'QueryResult');
        assert.equal(receipt.state, 'completed');
        assert.ok(!receipt.error);
        const validate = sample === 'normal' ? formatEvidence : easyEdaEvidence;
        return { ...call, ...validate(receipt.data, file, path, inputSha256) };
    }
    assert.equal(receipt.kind, 'OperationReceipt');
    assert.equal(receipt.state, child.status === 4 ? 'unavailable' : 'failed');
    assert.ok(!('data' in receipt));
    const { code, message } = receipt.error;
    assert.ok(code === 'InvalidInput' || (sample !== 'damaged' && code === 'CapabilityUnsupported'));
    assert.equal(child.status, code === 'InvalidInput' ? 2 : 4);
    assert.ok(typeof message === 'string' && message.trim() && !message.includes(cwd));
    return { ...call, errorCode: code, diagnostic: message };
}

function executeFormats({ directory, digest }) {
    const pkg = verifyProductPackage(directory, digest);
    assert.ok(!existsSync(join(pkg.directory, '../packages/embedded-tools/src/hardware-context/inspection.ts')),
        'development parser would override the packaged parser');
    const cwd = mkdtempSync(join(realpathSync.native(tmpdir()), 'Embit 格式 '));
    try {
        const env = { SystemRoot: process.env.SystemRoot, WINDIR: process.env.WINDIR, PATH: '',
            HOME: cwd, USERPROFILE: cwd, TEMP: cwd, TMP: cwd, LOCALAPPDATA: join(cwd, 'local'), APPDATA: join(cwd, 'roaming'),
            EMBIT_CLI_STATE_DIR: join(cwd, 'state'), EMBIT_CODING_AGENT_DIR: join(cwd, 'agent'), EMBIT_SESSION_DIR: join(cwd, 'sessions') };
        for (const path of [env.LOCALAPPDATA, env.APPDATA, env.EMBIT_CODING_AGENT_DIR]) mkdirSync(path);
        const calls = importSamples().map(sample => inspectSample(pkg.directory, cwd, env, sample));
        verifyProductPackage(pkg.directory, digest);
        // Preserve the current rejection matrix without awarding import coverage.
        const blockers = calls.filter(c => (c.sample === 'normal' && c.errorCode) ||
            (c.sample === 'future' && c.errorCode !== 'CapabilityUnsupported')).map(c => c.file);
        const evidence = { commandId: 'hardware.inspect', fixtures: 'generated', packageManifestDigest: digest, calls, blockers };
        if (blockers.length) throw Object.assign(new Error('AP08.02 import support missing for ' + blockers.join(', ')), { evidence });
        return evidence;
    } finally { rmSync(cwd, { recursive: true, force: true, maxRetries: 3 }); }
}

export const extraProjectExecutors = [
    ['pre-publication/engineering-E17/E17/AP08.02/easyeda-eagle-bom-and-pdf-import-boundaries', executeFormats],
];
