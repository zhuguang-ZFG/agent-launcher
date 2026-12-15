import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { copyFileSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { projectExecutors } from '../../../scripts/lib/package-project.mjs';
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
