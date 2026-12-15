import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { copyFileSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { executeRelocation, probeRelocatedRuntime, relocateExecutors, verifyRelocatedHostTrace } from '../../../scripts/lib/package-relocation.mjs';

const root = fileURLToPath(new URL('../../../', import.meta.url));
const sha256 = bytes => createHash('sha256').update(bytes).digest('hex');

test('S16 AP20.02 requires an exact product independently of the F13 result', t => {
    assert.deepEqual(relocateExecutors.map(([key]) => key),
        ['pre-publication/services-S16/S16/AP20.02/relocate-product-without-development-dependencies']);
    const [[, execute]] = relocateExecutors;
    const directory = fixture(t);
    writeFileSync(join(directory, 'source-manifest.json'), '{}');
    assert.throws(() => execute({ directory, digest: sha256('{}') }, root), /PRODUCT_PACKAGE_SOURCE_MANIFEST/);
    writeFileSync(join(directory, 'package-manifest.json'), '{}');
    assert.throws(() => execute({ directory, digest: '0'.repeat(64) }, root), /PRODUCT_PACKAGE_MANIFEST_DIGEST/);
});

test('S16 AP20.02 rejects incomplete or externally resolved Host runtime traces', t => {
    const directory = fixture(t);
    const runtime = join(directory, 'runtime');
    const lines = [
        'Resolved fxr [' + join(runtime, 'hostfxr.dll') + ']...',
        'Executing as a self-contained app as per config file [' + join(runtime, 'AgentLauncher.Host.runtimeconfig.json') + ']',
        'Loaded library from ' + join(runtime, 'hostpolicy.dll'),
        "CoreCLR path = '" + join(runtime, 'coreclr.dll') + "', CoreCLR dir = '" + runtime + "'",
    ];
    const verify = entries => verifyRelocatedHostTrace(directory, entries.join('\r\n'));
    assert.deepEqual(verify(lines), ['hostfxr.dll', 'hostpolicy.dll', 'coreclr.dll']);
    for (const line of lines) {
        assert.throws(() => verify(lines.filter(item => item !== line)), /Host runtime/);
        assert.throws(() => verify(lines.map(item => item === line ? item.replace(runtime, root) : item)), /Host runtime/);
        assert.throws(() => verify([...lines, line.replace(runtime, root)]), /Host runtime/);
    }
});

function fixture(t) {
    const directory = mkdtempSync(join(realpathSync.native(tmpdir()), 'Embit 搬迁反例 '));
    t.after(() => rmSync(directory, { recursive: true, force: true, maxRetries: 3 }));
    return directory;
}

test('AP20.02 refuses source-only, substituted, incomplete and changed packages before relocation', t => {
    const directory = fixture(t);
    const run = digest => executeRelocation({ directory, digest }, root);
    const source = join(directory, 'source-manifest.json');
    writeFileSync(source, '{}');
    assert.throws(() => run(sha256('{}')), /PRODUCT_PACKAGE_SOURCE_MANIFEST/);
    rmSync(source);
    const path = 'payload.txt';
    writeFileSync(join(directory, path), 'fixture');
    const manifest = JSON.stringify({ schemaVersion: 1, phase: 'product', files: [{ path, sha256: sha256('fixture') }] });
    writeFileSync(join(directory, 'package-manifest.json'), manifest);
    assert.throws(() => run('0'.repeat(64)), /PRODUCT_PACKAGE_MANIFEST_DIGEST/);
    assert.throws(() => run(sha256(manifest)), /PRODUCT_PACKAGE_IDENTITY/);
    writeFileSync(join(directory, path), 'changed');
    assert.throws(() => run(sha256(manifest)), /PRODUCT_PACKAGE_PAYLOAD/);
    assert.equal(readFileSync(join(directory, path), 'utf8'), 'changed');
});

test('AP20.02 isolated runtime cannot fall back to development Node or Host', t => {
    const directory = fixture(t);
    const run = nodeVersion => probeRelocatedRuntime(directory, { nodeVersion, version: '0.1.0-1' }, root);
    const runtime = join(directory, 'runtime');
    mkdirSync(runtime);
    assert.throws(() => run(process.versions.node), /version check failed/);
    copyFileSync(process.execPath, join(runtime, 'node.exe'));
    assert.throws(() => run('0.0.0'), /Node version mismatch/);
    assert.throws(() => run(process.versions.node), /version check failed/);
    copyFileSync(process.execPath, join(runtime, 'AgentLauncher.Host.exe'));
    assert.throws(() => run(process.versions.node), /Host version mismatch/);
});
