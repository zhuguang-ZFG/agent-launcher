import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { copyFileSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test, type TestContext } from 'node:test';
import { fileURLToPath } from 'node:url';
import { preparePiModelData, readCatalogLock } from '../../../scripts/prepare-pi-model-data.mjs';

const repository = realpathSync.native(fileURLToPath(new URL('../../../', import.meta.url)));
const piRoot = join(repository, 'vendor/pi');
const dataRoot = join(repository, 'vendor/pi-model-data');
const lockPath = join(repository, 'runtime/pi-model-data.lock.json');
const commit = 'fb0fe823539f6d04850f6e34748c01f01f212e1f';
const revision = 'sha256-2f6cbe020a6095e2cd6279b360702a5710daccd35a7d105e74f8bedacb503754';
const sha256 = (bytes: string | Buffer) => createHash('sha256').update(bytes).digest('hex');

interface PublishedLock {
    schemaVersion: number;
    kind: string;
    commit: string;
    revision: string;
    generatedAt: string;
    input: {
        url: string;
        path: string;
        sha256: string;
        byteLength: number;
        retrievedAt: string;
        license: { id: string; basis: string; noticePath: string };
    };
    upstreamEvidence: Array<{ path: string; sha256: string }>;
    outputs: Array<{ path: string; sha256: string }>;
}

function lockedInput(): PublishedLock {
    return JSON.parse(readFileSync(lockPath, 'utf8'));
}

function scratch(t: TestContext) {
    const directory = mkdtempSync(join(realpathSync.native(tmpdir()), 'AgentLauncher-tests-published-catalog-'));
    t.after(() => rmSync(directory, { recursive: true, force: true }));
    return directory;
}

function saveLock(directory: string, lock: PublishedLock) {
    const file = join(directory, 'catalog-lock.json');
    writeFileSync(file, JSON.stringify(lock));
    return file;
}

function copyData(directory: string) {
    const target = join(directory, 'data');
    mkdirSync(target);
    for (const file of ['models.all.json', 'LICENSE']) copyFileSync(join(dataRoot, file), join(target, file));
    return target;
}

async function withoutFetch<T>(action: () => T | Promise<T>): Promise<T> {
    const original = globalThis.fetch;
    let calls = 0;
    globalThis.fetch = async () => {
        calls++;
        throw new Error('Published catalog preparation attempted network access');
    };
    try {
        const result = await action();
        assert.equal(calls, 0, 'Published catalog preparation must stay offline');
        return result;
    } finally {
        globalThis.fetch = original;
    }
}

function outputDigests(stage: string) {
    const ai = join(stage, 'packages/ai');
    const providers = join(ai, 'src/providers');
    const files = ['src/models.generated.ts',
        ...readdirSync(providers).filter(name => name.endsWith('.models.ts')).map(name => `src/providers/${name}`),
        ...readdirSync(join(providers, 'data')).map(name => `src/providers/data/${name}`)];
    return Object.fromEntries(files.sort().map(path => [path, sha256(readFileSync(join(ai, path)))]));
}

test('AP20.01 accepts the exact published revision with its original local bytes and provenance', async () => {
    await withoutFetch(() => {
        const catalog = readCatalogLock(lockPath, commit, dataRoot, piRoot);
        const pin = lockedInput();
        assert.ok('kind' in catalog && 'revision' in catalog);
        assert.equal(catalog.kind, 'upstream-published-catalog');
        assert.equal(catalog.revision, revision);
        assert.equal(catalog.digest, sha256(readFileSync(lockPath)));
        assert.equal(catalog.snapshots.size, 1);
        assert.equal(catalog.outputs.size, pin.outputs.length);
        assert.equal(sha256(catalog.snapshots.get(pin.input.url)!), revision.slice(7));
        assert.equal(catalog.generatedAt, '1970-01-01T00:00:00.000Z');
    });
});

test('AP20.01 rejects altered published revision, digest, URL, length, and source evidence', async (t) => {
    const directory = scratch(t);
    const mutations: Array<[string, (pin: PublishedLock) => void, RegExp]> = [
        ['revision', pin => { pin.revision = `sha256-${'a'.repeat(64)}`; }, /Invalid pinned upstream/],
        ['input digest', pin => { pin.input.sha256 = 'a'.repeat(64); }, /Invalid pinned upstream/],
        ['live URL', pin => { pin.input.url = 'https://pi.dev/api/models?types=chat,image,classifier'; }, /Invalid pinned upstream/],
        ['declared byte length', pin => { pin.input.byteLength++; }, /Published catalog digest mismatch/],
        ['source commit', pin => { pin.commit = 'a'.repeat(40); }, /Invalid pinned upstream/],
        ['missing provenance', pin => { pin.upstreamEvidence.pop(); }, /provenance is incomplete/],
        ['provenance digest', pin => { pin.upstreamEvidence[2].sha256 = 'a'.repeat(64); }, /upstream evidence mismatch/],
        ['provenance path', pin => { pin.upstreamEvidence[2].path = 'scripts/release.mjs'; }, /upstream evidence mismatch/],
        ['generation timestamp', pin => { pin.generatedAt = '2026-01-01T00:00:00.000Z'; }, /Invalid pinned upstream/],
    ];
    await withoutFetch(() => {
        for (const [name, mutate, expected] of mutations) {
            const pin = lockedInput();
            mutate(pin);
            assert.throws(() => readCatalogLock(saveLock(directory, pin), commit, dataRoot, piRoot), expected, name);
        }
    });
});

test('AP20.01 refuses a changed or missing published catalog even when its lock is intact', async (t) => {
    const directory = scratch(t);
    const data = copyData(directory);
    const catalog = join(data, 'models.all.json');
    const bytes = readFileSync(catalog);
    bytes[bytes.length - 1] ^= 1;
    writeFileSync(catalog, bytes);
    await withoutFetch(() => {
        assert.throws(() => readCatalogLock(lockPath, commit, data, piRoot), /Published catalog digest mismatch/);
        rmSync(catalog);
        assert.throws(() => readCatalogLock(lockPath, commit, data, piRoot), /Missing, oversized, or linked catalog input/);
    });
});

test('AP20.04 rejects an altered license declaration and a missing or replaced retained notice', async (t) => {
    const directory = scratch(t);
    const data = copyData(directory);
    await withoutFetch(() => {
        for (const field of ['id', 'basis', 'noticePath'] as const) {
            const pin = lockedInput();
            pin.input.license[field] = 'unreviewed';
            assert.throws(() => readCatalogLock(saveLock(directory, pin), commit, data, piRoot), /license basis is missing/, field);
        }
        const notice = join(data, 'LICENSE');
        rmSync(notice);
        assert.throws(() => readCatalogLock(lockPath, commit, data, piRoot), /Missing, oversized, or linked catalog input|notice.*mismatch/i);
        writeFileSync(notice, 'Unrelated replacement notice');
        assert.throws(() => readCatalogLock(lockPath, commit, data, piRoot), /notice.*mismatch|license.*mismatch/i);
    });
});

test('AP20.01 refuses duplicate, missing, escaped, or malformed locked output identities', async (t) => {
    const directory = scratch(t);
    await withoutFetch(() => {
        const mutations: Array<(pin: PublishedLock) => void> = [
            pin => { pin.outputs.push({ ...pin.outputs[0] }); },
            pin => { pin.outputs = pin.outputs.filter(entry => entry.path !== 'src/providers/data/.manifest.json'); },
            pin => { pin.outputs[0].path = '../outside.json'; },
            pin => { pin.outputs[0].sha256 = 'not-a-digest'; },
        ];
        for (const mutate of mutations) {
            const pin = lockedInput();
            mutate(pin);
            assert.throws(() => readCatalogLock(saveLock(directory, pin), commit, dataRoot, piRoot), /locked catalog output|missing from lock/);
        }
    });
});

test('AP20.01 prepares two fresh source copies deterministically without fetching catalogs', async (t) => {
    const directory = scratch(t);
    const pin = lockedInput();
    await withoutFetch(async () => {
        const first = await preparePiModelData(repository, lockPath, join(directory, 'first'));
        const second = await preparePiModelData(repository, lockPath, join(directory, 'second'));
        assert.equal(first.catalogKind, 'upstream-published-catalog');
        assert.equal(first.catalogRevision, revision);
        assert.equal(first.catalogLockSha256, sha256(readFileSync(lockPath)));
        assert.deepEqual(first.outputs, second.outputs);
        const expected = Object.fromEntries(pin.outputs.map(entry => [entry.path, entry.sha256]));
        assert.deepEqual(outputDigests(first.piRoot), expected);
        assert.deepEqual(outputDigests(second.piRoot), expected);
        for (const prepared of [first, second]) {
            const manifest = JSON.parse(readFileSync(join(prepared.piRoot, 'packages/ai/src/providers/data/.manifest.json'), 'utf8'));
            assert.equal(manifest.generatedAt, '1970-01-01T00:00:00.000Z');
            assert.equal(sha256(readFileSync(join(prepared.piRoot, 'LICENSE'))), sha256(readFileSync(join(piRoot, 'LICENSE'))));
        }
        await assert.rejects(() => preparePiModelData(repository, lockPath, first.piRoot), /new physical staging directory/);
    });
});

test('AP20.01 preparation rejects a plausible output hash that does not match hydration', async (t) => {
    const directory = scratch(t);
    const pin = lockedInput();
    const output = pin.outputs.find(entry => entry.path === 'src/providers/data/anthropic.json');
    assert.ok(output);
    output.sha256 = 'a'.repeat(64);
    const changedLock = saveLock(directory, pin);
    await withoutFetch(async () => {
        await assert.rejects(() => preparePiModelData(repository, changedLock, join(directory, 'wrong-output')),
            /Generated Pi catalog output digest mismatch: src\/providers\/data\/anthropic.json/);
    });
});

test('AP20.01 schema v1 still reads original response fixtures and enforces their own rights', async (t) => {
    const directory = scratch(t);
    const urls = [
        'https://models.dev/experimental/v2.0/api.json',
        'https://models.dev/models.json?type=decision',
        'https://openrouter.ai/api/v1/models',
        'https://openrouter.ai/api/v1/models?output_modalities=image',
        'https://openrouter.ai/api/v1/models?output_modalities=decisions',
        'https://ai-gateway.vercel.sh/v1/models',
        'https://radius.pi.dev/v1/config',
    ];
    const inputs = urls.map((url, index) => {
        const path = `fixture-${index}.json`;
        writeFileSync(join(directory, path), '{}');
        return { url, path, sha256: sha256('{}'), retrievedAt: '2026-01-01T00:00:00.000Z', license: {
            id: 'synthetic-test-only', reference: 'https://example.invalid/synthetic', notice: 'Synthetic fixture; no upstream response',
            acquireAndUse: true, distributeDerived: true, distributeRaw: 'retained-only',
        } };
    });
    const pin = { schemaVersion: 1, commit, generatedAt: '2026-01-01T00:00:00.000Z', inputs,
        outputs: ['src/models.generated.ts', 'src/providers/data/.manifest.json'].map(path => ({ path, sha256: sha256('unused') })) };
    const file = join(directory, 'raw-lock.json');
    const save = () => writeFileSync(file, JSON.stringify(pin));
    await withoutFetch(() => {
        save();
        const catalog = readCatalogLock(file, commit, directory, piRoot);
        assert.equal('kind' in catalog, false);
        assert.equal(catalog.snapshots.size, urls.length);
        assert.deepEqual([...catalog.inputs.keys()], urls);
        assert.equal(catalog.digest, sha256(readFileSync(file)));
        inputs[0].license.distributeDerived = false;
        save();
        assert.throws(() => readCatalogLock(file, commit, directory, piRoot), /lacks recorded acquisition and derived distribution rights/);
    });
});
