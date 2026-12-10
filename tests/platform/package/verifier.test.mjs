import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { mkdirSync, mkdtempSync, rmSync, symlinkSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { after, test } from 'node:test';
import { verifyProductPackage } from '../../../scripts/lib/product-package.mjs';

// Every package below is a synthetic fixture. It proves manifest/payload
// binding only; none of it is a product build or an execution result.

const digest = (bytes) => createHash('sha256').update(bytes).digest('hex');
const roots = [];

after(() => {
    for (const root of roots) rmSync(root, { recursive: true, force: true });
});

function manifest(files, { schemaVersion = 1, phase = 'product' } = {}) {
    return {
        schemaVersion,
        phase,
        product: 'chipdeck',
        version: '0.0.0-synthetic-fixture',
        files,
    };
}

function entries(payload) {
    return Object.entries(payload).map(([path, content]) => ({ path, sha256: digest(Buffer.from(content)) }));
}

function fixture(value, payload, name = 'package-manifest.json') {
    const root = mkdtempSync(join(tmpdir(), 'chipdeck-product-package-'));
    roots.push(root);
    for (const [path, content] of Object.entries(payload)) {
        const file = join(root, ...path.split('/'));
        mkdirSync(dirname(file), { recursive: true });
        writeFileSync(file, content);
    }
    const bytes = Buffer.from(`${JSON.stringify(value, null, 2)}\n`);
    writeFileSync(join(root, name), bytes);
    return { root, manifestDigest: digest(bytes) };
}

function rejects(root, expectedDigest, code) {
    assert.throws(
        () => verifyProductPackage(root, expectedDigest),
        (error) => error instanceof Error && error.code === code && error.message.startsWith(`${code}:`),
        `expected ${code}`,
    );
}

test('accepts a physical product package whose payload exactly matches its manifest', () => {
    const payload = { 'payload/app.bin': 'synthetic payload', 'payload/data.txt': 'synthetic data' };
    const { root, manifestDigest } = fixture(manifest(entries(payload)), payload);
    const receipt = verifyProductPackage(root, manifestDigest);
    assert.equal(receipt.manifestDigest, manifestDigest);
    assert.equal(receipt.phase, 'product');
    assert.equal(receipt.schemaVersion, 1);
    assert.deepEqual(receipt.files, ['payload/app.bin', 'payload/data.txt']);
});

test('rejects a manifest digest that does not match the raw bytes', () => {
    const payload = { 'payload/app.bin': 'synthetic payload' };
    const { root } = fixture(manifest(entries(payload)), payload);
    rejects(root, '0'.repeat(64), 'PRODUCT_PACKAGE_MANIFEST_DIGEST');
});

test('rejects a source-phase manifest even when its digest matches', () => {
    const payload = { 'src/main.ts': 'export const synthetic = true;' };
    const { root, manifestDigest } = fixture(manifest(entries(payload), { phase: 'source' }), payload);
    rejects(root, manifestDigest, 'PRODUCT_PACKAGE_SOURCE_MANIFEST');
});

test('distinguishes a source manifest from a missing product manifest', () => {
    const payload = { 'src/main.ts': 'export const synthetic = true;' };
    const { root, manifestDigest } = fixture(manifest(entries(payload), { phase: 'source' }), payload, 'source-manifest.json');
    rejects(root, manifestDigest, 'PRODUCT_PACKAGE_SOURCE_MANIFEST');
});

test('rejects a package missing a manifest-listed file', () => {
    const listed = entries({ 'payload/app.bin': 'synthetic payload', 'payload/missing.bin': 'synthetic missing' });
    const { root, manifestDigest } = fixture(manifest(listed), { 'payload/app.bin': 'synthetic payload' });
    rejects(root, manifestDigest, 'PRODUCT_PACKAGE_PAYLOAD');
});

test('rejects a package containing an unlisted physical file', () => {
    const payload = { 'payload/app.bin': 'synthetic payload', 'payload/extra.bin': 'synthetic extra' };
    const { root, manifestDigest } = fixture(manifest(entries({ 'payload/app.bin': payload['payload/app.bin'] })), payload);
    rejects(root, manifestDigest, 'PRODUCT_PACKAGE_PAYLOAD');
});

test('rejects a manifest that lists the same path twice', () => {
    const entry = { path: 'payload/app.bin', sha256: digest(Buffer.from('synthetic payload')) };
    const { root, manifestDigest } = fixture(manifest([entry, { ...entry }]), { 'payload/app.bin': 'synthetic payload' });
    rejects(root, manifestDigest, 'PRODUCT_PACKAGE_ENTRY');
});

test('rejects uppercase manifest digests instead of normalizing them', () => {
    const path = 'payload/app.bin';
    const content = Buffer.from('synthetic payload');
    const { root, manifestDigest } = fixture(manifest([{ path, sha256: digest(content).toUpperCase() }]), { [path]: content });
    rejects(root, manifestDigest, 'PRODUCT_PACKAGE_ENTRY');
});

test('rejects unsafe manifest paths', () => {
    for (const path of ['../escape.bin', '/absolute.bin', 'C:/drive.bin', 'nested\\windows.bin', 'a/../b.bin', 'a//b.bin', '']) {
        const { root, manifestDigest } = fixture(manifest([{ path, sha256: digest(Buffer.from('x')) }]), {});
        rejects(root, manifestDigest, 'PRODUCT_PACKAGE_ENTRY');
    }
});

test('rejects a manifest that lists itself as payload', () => {
    const { root, manifestDigest } = fixture(manifest([{ path: 'package-manifest.json', sha256: digest(Buffer.from('x')) }]), {});
    rejects(root, manifestDigest, 'PRODUCT_PACKAGE_ENTRY');
});

test('rejects a manifest with an unsupported schema version', () => {
    const payload = { 'payload/app.bin': 'synthetic payload' };
    const { root, manifestDigest } = fixture(manifest(entries(payload), { schemaVersion: 2 }), payload);
    rejects(root, manifestDigest, 'PRODUCT_PACKAGE_MANIFEST');
});

test('rejects a non-directory package path', () => {
    const payload = { 'payload/app.bin': 'synthetic payload' };
    const { root, manifestDigest } = fixture(manifest(entries(payload)), payload);
    rejects(join(root, 'package-manifest.json'), manifestDigest, 'PRODUCT_PACKAGE_DIRECTORY');
});

test('requires an explicit lowercase manifest digest', () => {
    const payload = { 'payload/app.bin': 'synthetic payload' };
    const { root } = fixture(manifest(entries(payload)), payload);
    rejects(root, undefined, 'PRODUCT_PACKAGE_ARGUMENT');
    rejects(root, 'NOT-A-DIGEST', 'PRODUCT_PACKAGE_ARGUMENT');
});

test('rejects symlinked payload entries when the host supports symlinks', (t) => {
    const path = 'payload/app.bin';
    const content = 'synthetic payload';
    const entry = { path, sha256: digest(Buffer.from(content)) };
    const { root, manifestDigest } = fixture(manifest([entry]), { [path]: content });
    const link = join(root, 'payload', 'linked.bin');
    try {
        symlinkSync(join(root, ...path.split('/')), link);
    } catch (error) {
        t.skip(`host cannot create symlinks: ${error.code ?? error.message}`);
        return;
    }
    rejects(root, manifestDigest, 'PRODUCT_PACKAGE_LINK');
});
