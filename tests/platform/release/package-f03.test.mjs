import assert from 'node:assert/strict';
import { mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { sourceExecutors, verifySdkReceipt } from '../../../scripts/lib/package-f03.mjs';

const root = fileURLToPath(new URL('../../../', import.meta.url));

test('F03 executors cover exactly the declared source scenarios', () => {
    const { foundation } = JSON.parse(readFileSync(join(root, 'tests/platform/gate-requirements.json')));
    const row = foundation.find(entry => entry.owner === 'F03' && entry.suite === 'source');
    assert.deepEqual(sourceExecutors.map(([key]) => key).sort(), Object.entries(row.scenarios).flatMap(([ap, names]) =>
        names.map(name => [row.evidencePhase, row.suite, row.owner, ap, name].join('/'))).sort());
});

test('AP20.01/AP20.02/AP20.04 reject a wrong product digest or missing build records before running any code', t => {
    const directory = mkdtempSync(join(realpathSync.native(tmpdir()), 'F03-fixture-'));
    t.after(() => rmSync(directory, { recursive: true, force: true }));
    writeFileSync(join(directory, 'package-manifest.json'), '{"phase":"product"}');
    for (const [key, execute] of sourceExecutors) {
        assert.throws(() => execute({ directory, digest: '0'.repeat(64) }, root),
            key.includes('AP20.04') ? /frozen-inputs/ : /PRODUCT_PACKAGE_MANIFEST_DIGEST/);
    }
});

// The pinned build result uses relative paths, the live probe reports absolute
// paths. Test both shapes without requiring installed runtimes in unit tests.
function fixture() {
    const entry = join(tmpdir(), '移动 SDK', 'dist/index.js');
    const files = ['native', 'worker', 'photon', 'quickjs'].map((path, i) => ({ path, sha256: String(i).repeat(64) }));
    const tests = { total: 1, passed: 1, failed: 0, cancelled: 0, skipped: 0, todo: 0 };
    const sdkResources = { ...Object.fromEntries(files.map(file => [file.path, file])), workerExited: true, value: 42, toolCalls: 1 };
    const observed = { scope: 'sdk', electron: '45.6.1', embeddedNode: '24.23.0', native: true, wasm: true, roundTrip: '芯舟-π', sdkResources };
    const frozen = structuredClone({ ...observed, sdkEntry: 'sdk/node_modules/@earendil-works/pi-coding-agent/dist/index.js',
        independentNode: '24.14.0', tests });
    const actual = { ...observed, sdkEntry: entry, executable: 'example', independent: { node: '24.14.0', arch: 'x64' } };
    return { actual, frozen, files, tests, verify: () => verifySdkReceipt(actual, entry, frozen, files, tests) };
}

test('AP20.02 preserves the pinned SDK result and removes machine paths from the returned evidence', () => {
    const { frozen, verify } = fixture();
    assert.deepEqual(verify(), frozen);
});

test('AP20.02 rejects host-only execution, a different entry, runtime drift or an incomplete TAP run', () => {
    for (const mutate of [s => { s.actual.scope = 'host'; }, s => { s.actual.sdkEntry = 'checkout'; },
        s => { s.actual.independent.node = 'other'; }, s => { s.actual.native = false; },
        s => { s.tests.passed = 0; }, s => { s.tests.total = 0; }]) {
        const state = fixture();
        mutate(state);
        assert.throws(state.verify, /pinned compatibility result/);
    }
});

test('AP20.02 supplied reports cannot substitute missing moved resources or a worker that never exited', () => {
    const state = fixture();
    state.files.pop();
    assert.throws(state.verify, /resource or tool callback/);
    const changed = fixture();
    changed.actual.sdkResources.workerExited = changed.frozen.sdkResources.workerExited = false;
    assert.throws(changed.verify, /resource or tool callback/);
});
