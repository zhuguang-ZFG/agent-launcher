import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { copyFileSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { executeRelocation, probeRelocatedRuntime } from '../../../scripts/lib/package-relocation.mjs';

const root = fileURLToPath(new URL('../../../', import.meta.url));
const sha256 = bytes => createHash('sha256').update(bytes).digest('hex');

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
