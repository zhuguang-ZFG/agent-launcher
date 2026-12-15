import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { copyFileSync, cpSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, realpathSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, sep } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { extraProjectExecutors, projectExecutors } from '../../../scripts/lib/package-project.mjs';
import { buildWorkspaceRuntime } from '../../../scripts/lib/workspace-runtime.mjs';

const root = fileURLToPath(new URL('../../../', import.meta.url));
const execute = projectExecutors['cross-sheet-project-source-identity'];
const sha256 = bytes => createHash('sha256').update(bytes).digest('hex');

// Assemble an isolated component with the actual workspace sources. Only the
// complete product runner can count this probe toward the release gate.
function component(t) {
    const temp = mkdtempSync(join(realpathSync.native(tmpdir()), 'Embit project test '));
    t.after(() => rmSync(temp, { recursive: true, force: true, maxRetries: 3 }));
    const directory = join(temp, 'package');
    const runtime = join(directory, 'runtime');
    mkdirSync(runtime, { recursive: true });
    copyFileSync(process.execPath, join(runtime, 'node.exe'));
    const targetDirectory = join(runtime, 'workspace-runtime');
    const { manifestPath, manifestSha256 } = buildWorkspaceRuntime({ sourceRoot: root, targetDirectory });
    const files = JSON.parse(readFileSync(manifestPath)).files.map(({ path, sha256 }) =>
        ({ path: 'runtime/workspace-runtime/' + path, sha256 }));
    files.push({ path: 'runtime/workspace-runtime/workspace-runtime.json', sha256: manifestSha256 },
        { path: 'runtime/node.exe', sha256: sha256(readFileSync(process.execPath)) });
    const manifest = JSON.stringify({ schemaVersion: 1, phase: 'product', files });
    writeFileSync(join(directory, 'package-manifest.json'), manifest);
    return { temp, directory, digest: sha256(manifest), targetDirectory, manifestSha256 };
}

test('AP08.01 packaged workspace reopens a project and detects a split between pins on different sheets', t => {
    const pkg = component(t);
    const result = execute(pkg, root);
    assert.equal(result.workspaceRuntimeSha256, pkg.manifestSha256);
    assert.equal(result.exitCode, 0);
    assert.deepEqual(result.revisions.map(item => item.comparison.status), ['agree', 'conflict']);
    const [first, second] = result.revisions;
    assert.notEqual(first.manifest.digest, second.manifest.digest);
    assert.notEqual(first.comparison.netlist.contentDigest, second.comparison.netlist.contentDigest);
    assert.deepEqual(first.sheets, second.sheets);
    assert.equal(first.link.kind, 'hierarchical');
    const [split] = second.comparison.findings;
    assert.equal(split.code, 'net-split-conflict');
    assert.deepEqual(split.schematicRefs.map(ref => ref.file).sort(), ['child.kicad_sch', 'root.kicad_sch']);
    assert.deepEqual(result.rejections, { exportDrift: 'ContextMismatch', oldManifest: 'ContextMismatch',
        withdrawn: 'ContextMismatch', replacedSheet: 'ContextMismatch' });
});

test('AP08.01 rejects a disconnected port and a changed package before accepting evidence', t => {
    const pkg = component(t);
    const fixtures = 'tests/platform/embedded-tools/fixtures/hardware-context/schematic';
    mkdirSync(join(pkg.temp, fixtures), { recursive: true });
    for (const file of ['root.kicad_sch', 'child.kicad_sch']) {
        const text = readFileSync(join(root, fixtures, file), 'utf8');
        writeFileSync(join(pkg.temp, fixtures, file), text.replace('input (at 110 52', 'input (at 110 56'));
    }
    assert.throws(() => execute(pkg, pkg.temp), /cross-sheet/);
    assert.throws(() => execute({ ...pkg, digest: '0'.repeat(64) }, root), /PRODUCT_PACKAGE_MANIFEST_DIGEST/);
    rmSync(join(pkg.targetDirectory, 'packages/workspace-service/src/content/source-manifest.ts'));
    assert.throws(() => execute(pkg, root), /PRODUCT_PACKAGE_PAYLOAD/);
});

const formatsKey = 'pre-publication/engineering-E17/E17/AP08.02/easyeda-eagle-bom-and-pdf-import-boundaries';

test('AP08.02 packaged CLI preserves explicit format evidence and rejects damage and future versions', t => {
    const executeFormats = new Map(extraProjectExecutors).get(formatsKey);
    const temp = mkdtempSync(join(realpathSync.native(tmpdir()), 'Embit formats test '));
    t.after(() => rmSync(temp, { recursive: true, force: true, maxRetries: 3 }));
    const directory = join(temp, 'package');
    const runtime = join(directory, 'runtime');
    mkdirSync(runtime, { recursive: true });
    execFileSync(process.execPath, [join(root, 'scripts/build-cli-runtime.mjs'), '--target', runtime],
        { cwd: root, windowsHide: true, timeout: 90_000 });
    cpSync(join(root, 'packages/contracts/schemas'), join(runtime, 'packages/contracts/schemas'), { recursive: true });
    copyFileSync(process.execPath, join(runtime, 'node.exe'));
    copyFileSync(join(root, 'runtime/product.json'), join(runtime, 'product.json'));
    writeFileSync(join(directory, 'package.json'), JSON.stringify({ name: 'embit', type: 'module' }));
    for (const part of ['src', 'bin']) cpSync(join(root, 'apps/cli', part), join(directory, 'app', part), { recursive: true });
    const files = readdirSync(directory, { recursive: true, encoding: 'utf8' })
        .filter(file => statSync(join(directory, file)).isFile())
        .map(file => ({ path: file.split(sep).join('/'), sha256: sha256(readFileSync(join(directory, file))) }));
    const manifest = JSON.stringify({ schemaVersion: 1, phase: 'product', files });
    writeFileSync(join(directory, 'package-manifest.json'), manifest);
    const digest = sha256(manifest);
    assert.throws(() => executeFormats({ directory, digest: '0'.repeat(64) }, root), /PRODUCT_PACKAGE_MANIFEST_DIGEST/);
    const evidence = executeFormats({ directory, digest }, root);
    const { calls, packageManifestDigest, blockers } = evidence;
    assert.equal(packageManifestDigest, digest);
    assert.deepEqual(blockers, []);
    assert.equal(calls.length, 13);
    assert.equal(new Set(calls.map(c => c.inputSha256)).size, calls.length);
    for (const call of calls) assert.match(call.stdoutSha256, /^[a-f0-9]{64}$/);
    const [sheet, board] = calls;
    assert.deepEqual([sheet.edges, sheet.diagnosticCodes, sheet.lookup.pins], [0, ['wire-labels-only'], []]);
    assert.deepEqual([board.edges, board.diagnosticCodes], [1, ['pad-net-only']]);
    assert.deepEqual(board.lookup.pins.map(p => [p.net, p.connection]), [['CTRL', 'connected'], [null, 'unknown']]);
    const accepted = calls.filter(c => c.exitCode === 0);
    assert.deepEqual(accepted.map(c => c.format), ['easyeda-pro-schematic', 'easyeda-pro-pcb', 'eagle-schematic', 'bom-csv', 'pdf-summary']);
    for (const row of accepted) {
        assert.equal(row.completeness, 'partial');
        assert.equal(row.sourceDigest, row.inputSha256);
    }
    for (const row of calls.filter(c => c.errorCode)) {
        assert.equal(row.exitCode, row.sample === 'future' ? 4 : 2);
        assert.equal(row.errorCode, row.sample === 'future' ? 'CapabilityUnsupported' : 'InvalidInput');
        assert.ok(row.diagnostic);
    }
    assert.equal(calls.filter(c => c.sample === 'damaged').length, 7);
    assert.equal(JSON.stringify(evidence).includes(temp), false);
    rmSync(join(directory, 'app/src/backends/easyeda-pro.mjs'));
    assert.throws(() => executeFormats({ directory, digest }, root), /PRODUCT_PACKAGE_PAYLOAD/);
});
