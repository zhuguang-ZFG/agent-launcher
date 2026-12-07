import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { copyFileSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, symlinkSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { test, type TestContext } from 'node:test';
import { fileURLToPath } from 'node:url';
import { verifyPiSource } from '../../../scripts/lib/pi-source.mjs';
import { readCatalogLock } from '../../../scripts/prepare-pi-model-data.mjs';
import { testCounts } from '../../../scripts/lib/platform-build.mjs';

const repository = fileURLToPath(new URL('../../../', import.meta.url));
const pinPath = 'runtime/pi-upstream.json';
const sdkPath = 'vendor/pi/packages/coding-agent/package.json';

function fixture(t: TestContext) {
    const root = mkdtempSync(join(realpathSync.native(tmpdir()), 'AgentLauncher-tests-pi-source-'));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    for (const path of [pinPath, sdkPath, 'vendor/pi/LICENSE', 'vendor/pi/package-lock.json']) {
        mkdirSync(dirname(join(root, path)), { recursive: true });
        copyFileSync(join(repository, path), join(root, path));
    }
    return root;
}

function changeJson(root: string, path: string, fields: Record<string, string>) {
    const file = join(root, path);
    writeFileSync(file, JSON.stringify({ ...JSON.parse(readFileSync(file, 'utf8')), ...fields }));
}

test('AP20.01 admits the imported release bytes and untouched dependency lock', () => {
    assert.equal(verifyPiSource(repository).pin.tag, 'v1.7.0');
});

test('AP20.01 ignores in-place build outputs when hashing the frozen source tree', (t) => {
    const root = fixture(t);
    const pi = join(root, 'vendor/pi');
    mkdirSync(join(pi, 'node_modules'), { recursive: true });
    symlinkSync(join(pi, 'packages/coding-agent'), join(pi, 'node_modules/linked-sdk'), 'junction');
    mkdirSync(join(pi, 'packages/tui/dist'), { recursive: true });
    writeFileSync(join(pi, 'packages/tui/dist/index.js'), '');
    mkdirSync(join(pi, 'packages/ai/src/providers/data'), { recursive: true });
    writeFileSync(join(pi, 'packages/ai/src/providers/data/catalog.json'), '{}');
    assert.throws(() => verifyPiSource(root), /file count mismatch/);
});

test('AP20.01 still rejects linked source outside generated outputs', (t) => {
    const root = fixture(t);
    const pi = join(root, 'vendor/pi');
    mkdirSync(join(pi, 'packages/schema'), { recursive: true });
    symlinkSync(join(pi, 'packages/coding-agent'), join(pi, 'packages/schema/linked'), 'junction');
    assert.throws(() => verifyPiSource(root), /Non-regular Pi source entry/);
});

test('AP20.01 rejects an otherwise plausible upstream pin naming a different commit', (t) => {
    const root = fixture(t);
    changeJson(root, pinPath, { commit: '9'.repeat(40) });
    assert.throws(() => verifyPiSource(root), /required official release/);
});

test('AP20.01 refuses an SDK source directory with no frozen pin', (t) => {
    const root = fixture(t);
    rmSync(join(root, pinPath));
    assert.throws(() => verifyPiSource(root), /Missing or linked Pi source pin/);
});

test('AP20.01 rejects a substituted SDK manifest before admitting source', (t) => {
    const root = fixture(t);
    changeJson(root, sdkPath, { version: '1.7.1' });
    assert.throws(() => verifyPiSource(root), /Unexpected local Pi SDK package/);
});

test('AP20.04 refuses source missing its original license', (t) => {
    const root = fixture(t);
    rmSync(join(root, 'vendor/pi/LICENSE'));
    assert.throws(() => verifyPiSource(root), /Missing or linked Pi source license/);
});

test('AP20.01 refuses a replaced lock even with unchanged source identity', (t) => {
    const root = fixture(t);
    changeJson(root, 'vendor/pi/package-lock.json', { name: 'changed-lock' });
    assert.throws(() => verifyPiSource(root), /dependency lock digest mismatch/);
});

test('AP20.02 cannot resolve an installed SDK in place of the missing local build', (t) => {
    const root = fixture(t);
    const otherInstall = join(root, 'node_modules/@earendil-works/pi-coding-agent');
    mkdirSync(otherInstall, { recursive: true });
    writeFileSync(join(otherInstall, 'package.json'), '{"main":"index.js"}');
    writeFileSync(join(otherInstall, 'index.js'), 'throw new Error("wrong SDK loaded");');
    const script = `
        import assert from 'node:assert/strict';
        import { createRequire } from 'node:module';
        import { resolveBuiltPiSdk } from ${JSON.stringify(new URL('../../../scripts/lib/pi-source.mjs', import.meta.url).href)};
        const require = createRequire(import.meta.url);
        assert.equal(require.resolve('@earendil-works/pi-coding-agent'), process.argv[2]);
        assert.throws(() => resolveBuiltPiSdk(process.argv[1]), /Missing or linked local Pi SDK build/);
    `;
    const result = spawnSync(process.execPath, ['--input-type=module', '-e', script,
        join(root, 'vendor/pi'), join(otherInstall, 'index.js')], { cwd: root, encoding: 'utf8', timeout: 5_000 });
    assert.equal(result.status, 0, result.error?.message ?? result.stderr);
});

test('AP20.01 refuses a different tree digest under the official Git identity', (t) => {
    const root = fixture(t);
    const file = join(root, pinPath);
    const pin = JSON.parse(readFileSync(file, 'utf8'));
    pin.source.treeSha256 = 'ab'.repeat(32);
    writeFileSync(file, JSON.stringify(pin));
    assert.throws(() => verifyPiSource(root), /Invalid Pi source integrity manifest/);
});

const catalogUrls = [
    'https://models.dev/experimental/v2.0/api.json',
    'https://models.dev/models.json?type=decision',
    'https://openrouter.ai/api/v1/models',
    'https://openrouter.ai/api/v1/models?output_modalities=image',
    'https://openrouter.ai/api/v1/models?output_modalities=decisions',
    'https://ai-gateway.vercel.sh/v1/models',
    'https://radius.pi.dev/v1/config',
];
const commit = 'fb0fe823539f6d04850f6e34748c01f01f212e1f';
const sha256 = (data: string) => createHash('sha256').update(data).digest('hex');

test('AP20.01 rejects unknown catalog rights, a missing conditional input, and changed response bytes', (t) => {
    const root = fixture(t);
    const lock = join(root, 'catalog-lock.json');
    assert.throws(() => readCatalogLock(lock, commit, root), /Licensed Pi catalog lock is missing/);
    const generatedAt = '2026-01-01T00:00:00.000Z';
    const inputs = catalogUrls.map((url, i) => {
        const path = `input-${i}.json`;
        const raw = i === 0 ? '{"nvidia":{"models":{}}}' : '{}';
        writeFileSync(join(root, path), raw);
        return { url, path, sha256: sha256(raw), retrievedAt: generatedAt, license: {
            id: 'synthetic-test-only', reference: 'https://example.invalid/test-fixture', notice: 'Synthetic input',
            acquireAndUse: true, distributeDerived: false, distributeRaw: 'retained-only',
        } };
    });
    const outputs = ['src/models.generated.ts', 'src/providers/data/.manifest.json'].map(path => ({ path, sha256: sha256('unused') }));
    const save = () => writeFileSync(lock, JSON.stringify({ schemaVersion: 1, commit, generatedAt, inputs, outputs }));
    save();
    assert.throws(() => readCatalogLock(lock, commit, root), /lacks recorded acquisition and derived distribution rights/);
    for (const input of inputs) input.license.distributeDerived = true;
    save();
    assert.throws(() => readCatalogLock(lock, commit, root), /Wrong NVIDIA snapshot set/);
    writeFileSync(join(root, inputs[0].path), '{}');
    assert.throws(() => readCatalogLock(lock, commit, root), /Catalog response digest mismatch/);
});

test('AP13.01 foundation refuses source artifacts, wrong package bytes, and missing suites', (t) => {
    const root = fixture(t);
    const pkg = join(root, 'candidate');
    mkdirSync(pkg);
    writeFileSync(join(pkg, 'source-manifest.json'), '{"phase":"source"}');
    const run = (id: string, digest: string, error: RegExp) => {
        const out = join(root, id);
        const result = spawnSync(process.execPath, [join(repository, 'scripts/lib/platform-test.mjs'), '--suite', 'all',
            '--scope', 'foundation', '--artifacts', out, '--package-directory', pkg, '--package-digest', digest], {
            cwd: repository, encoding: 'utf8', timeout: 5_000,
        });
        assert.equal(result.status, 1, result.error?.message ?? result.stderr);
        const report = JSON.parse(readFileSync(join(out, 'gate-report.json'), 'utf8'));
        assert.match(report.error, error);
        assert.notEqual(report.state, 'passed');
        assert.equal(report.checks.length, 0);
    };
    run('source-rejected', '0'.repeat(64), /source manifest is not a product/);
    rmSync(join(pkg, 'source-manifest.json'));
    writeFileSync(join(pkg, 'payload'), 'synthetic');
    const manifest = JSON.stringify({ schemaVersion: 1, phase: 'product', files: [{ path: 'payload', sha256: sha256('synthetic') }] });
    writeFileSync(join(pkg, 'package-manifest.json'), manifest);
    run('wrong-digest', '0'.repeat(64), /manifest SHA-256 mismatch/);
    run('missing-suites', sha256(manifest), /Required suites are not registered/);
    writeFileSync(join(pkg, 'payload'), 'replaced');
    run('wrong-payload', sha256(manifest), /payload differs from its manifest/);
});

test('AP13.01 preserves the zero executed successes in a real all-skipped test report', (t) => {
    const root = fixture(t);
    const file = join(root, 'skip.cjs');
    writeFileSync(file, 'require("node:test")("synthetic skipped test", { skip: true }, () => {});');
    const env = { ...process.env };
    delete env.NODE_TEST_CONTEXT;
    const result = spawnSync(process.execPath, ['--test', '--test-reporter=tap', file], { env, encoding: 'utf8', timeout: 5_000 });
    assert.equal(result.status, 0, result.error?.message ?? result.stderr);
    assert.deepEqual(testCounts(result.stdout), { total: 1, passed: 0, failed: 0, cancelled: 0, skipped: 1, todo: 0 });
});
