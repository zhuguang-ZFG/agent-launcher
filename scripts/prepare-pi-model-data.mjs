import { createHash } from 'node:crypto';
import { cpSync, lstatSync, mkdtempSync, readFileSync, readdirSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { registerHooks } from 'node:module';
import { isAbsolute, join, relative, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { parseArgs } from 'node:util';
import { isGeneratedPiDirectory, verifyPiSource } from './lib/pi-source.mjs';

const repository = fileURLToPath(new URL('../', import.meta.url));
const models = 'https://models.dev/experimental/v2.0/api.json';
const nvidia = 'https://integrate.api.nvidia.com/v1/models';
const required = [models, 'https://models.dev/models.json?type=decision', 'https://openrouter.ai/api/v1/models',
    'https://openrouter.ai/api/v1/models?output_modalities=image',
    'https://openrouter.ai/api/v1/models?output_modalities=decisions',
    'https://ai-gateway.vercel.sh/v1/models', 'https://radius.pi.dev/v1/config'];
const sha256 = (bytes) => createHash('sha256').update(bytes).digest('hex');
const digest = /^[a-f0-9]{64}$/;
const isoTime = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$/;
const isTime = (value) => typeof value === 'string' && isoTime.test(value) && Number.isFinite(Date.parse(value)) &&
    new Date(value).toISOString() === value;
const isRecord = (value) => value !== null && typeof value === 'object' && !Array.isArray(value);
const outputPath = /^src\/(?:models\.generated\.ts|providers\/[a-z0-9-]+\.models\.ts|providers\/data\/(?:[a-z0-9-]+\.json|\.manifest\.json))$/;
const aiPath = 'packages/ai';

function readPlain(root, path, maxBytes) {
    const file = join(root, path);
    const stat = lstatSync(file, { throwIfNoEntry: false });
    if (!stat?.isFile() || stat.size > maxBytes || realpathSync.native(file) !== file) {
        throw new Error(`Missing, oversized, or linked catalog input: ${path}`);
    }
    return readFileSync(file);
}

function readPublishedCatalog(pin, bytes, commit, dataRoot, piRoot) {
    const sourcePinBytes = readPlain(piRoot, 'nix/model-catalog.json', 4096);
    const sourcePin = JSON.parse(sourcePinBytes);
    const input = pin.input;
    const expectedUrl = `https://pi.dev/api/models/revisions/${sourcePin.revision}?types=chat,image,classifier`;
    if (pin.kind !== 'upstream-published-catalog' || pin.commit !== commit ||
        pin.generatedAt !== '1970-01-01T00:00:00.000Z' || !isRecord(input) ||
        pin.revision !== sourcePin.revision || !/^sha256-[a-f0-9]{64}$/.test(pin.revision) ||
        input.url !== expectedUrl || input.path !== 'models.all.json' || input.sha256 !== pin.revision.slice(7) ||
        !Number.isSafeInteger(input.byteLength) || input.byteLength < 1 || input.byteLength > 32 * 1024 * 1024 ||
        !isTime(input.retrievedAt) || !Array.isArray(pin.outputs)) {
        throw new Error('Invalid pinned upstream published catalog lock');
    }
    const expectedEvidence = ['nix/model-catalog.json', 'nix/package.nix', 'packages/ai/scripts/hydrate-model-catalog.ts', 'LICENSE'];
    if (!Array.isArray(pin.upstreamEvidence) || pin.upstreamEvidence.length !== expectedEvidence.length) {
        throw new Error('Published catalog provenance is incomplete');
    }
    for (const [index, path] of expectedEvidence.entries()) {
        const item = pin.upstreamEvidence[index];
        if (item?.path !== path || item.sha256 !== sha256(readPlain(piRoot, path, 1024 * 1024))) {
            throw new Error(`Published catalog upstream evidence mismatch: ${path}`);
        }
    }
    if (input.license?.id !== 'MIT' || input.license?.basis !== 'upstream-packaged-software' ||
        input.license?.noticePath !== 'LICENSE') throw new Error('Published catalog license basis is missing');
    const directory = realpathSync.native(dataRoot);
    if (directory !== resolve(dataRoot)) throw new Error('Pi catalog directory must not be a link');
    if (sha256(readPlain(directory, input.license.noticePath, 1024 * 1024)) !==
        sha256(readPlain(piRoot, 'LICENSE', 1024 * 1024))) {
        throw new Error('Published catalog license notice digest mismatch');
    }
    const snapshot = readPlain(directory, input.path, 32 * 1024 * 1024);
    if (snapshot.length !== input.byteLength || sha256(snapshot) !== input.sha256) throw new Error('Published catalog digest mismatch');
    const parsed = JSON.parse(snapshot);
    if (!isRecord(parsed)) throw new Error('Invalid upstream typed catalog');
    const outputs = new Map();
    for (const entry of pin.outputs) {
        if (typeof entry?.path !== 'string' || !outputPath.test(entry.path) || outputs.has(entry.path) || !digest.test(entry.sha256)) {
            throw new Error('Invalid or duplicated locked catalog output');
        }
        outputs.set(entry.path, entry.sha256);
    }
    for (const path of ['src/models.generated.ts', 'src/providers/data/.manifest.json']) {
        if (!outputs.has(path)) throw new Error(`Expected catalog output is missing from lock: ${path}`);
    }
    return { kind: pin.kind, generatedAt: pin.generatedAt, digest: sha256(bytes), revision: pin.revision,
        snapshots: new Map([[input.url, snapshot]]), inputs: new Map([[input.url, input]]), outputs };
}

export function readCatalogLock(lockPath, commit, dataRoot, piRoot = join(repository, 'vendor/pi')) {
    const stat = lstatSync(lockPath, { throwIfNoEntry: false });
    if (!stat?.isFile()) throw new Error('Licensed Pi catalog lock is missing or linked; no model data was fetched');
    if (stat.size > 1024 * 1024 || realpathSync.native(lockPath) !== resolve(lockPath)) throw new Error('Pi catalog lock exceeds 1 MiB or is linked');
    const bytes = readFileSync(lockPath);
    const pin = JSON.parse(bytes);
    if (pin?.schemaVersion === 2) return readPublishedCatalog(pin, bytes, commit, dataRoot, piRoot);
    if (pin?.schemaVersion !== 1 || pin.commit !== commit || !isTime(pin.generatedAt) ||
        !Array.isArray(pin.inputs) || !Array.isArray(pin.outputs)) throw new Error('Invalid Pi catalog lock');
    const inputs = new Map();
    const files = new Set();
    for (const input of pin.inputs) {
        if (!(required.includes(input?.url) || input?.url === nvidia) || inputs.has(input.url) ||
            typeof input.path !== 'string' || !/^[a-z0-9][a-z0-9-]*\.json$/.test(input.path) || files.has(input.path) ||
            !digest.test(input.sha256) || !isTime(input.retrievedAt)) throw new Error('Invalid or duplicated locked catalog input');
        const rights = input.license;
        if (!isRecord(rights) || typeof rights.id !== 'string' || !rights.id.trim() ||
            typeof rights.reference !== 'string' || !/^https:\/\/[^\s]+$/.test(rights.reference) ||
            rights.acquireAndUse !== true || rights.distributeDerived !== true ||
            !['retained-only', 'permitted'].includes(rights.distributeRaw) || typeof rights.notice !== 'string') {
            throw new Error(`Catalog input lacks recorded acquisition and derived distribution rights: ${input.url}`);
        }
        inputs.set(input.url, input);
        files.add(input.path);
    }
    if (required.some(url => !inputs.has(url))) throw new Error('Required Pi catalog snapshot is missing');
    const outputs = new Map();
    for (const entry of pin.outputs) {
        if (typeof entry?.path !== 'string' || !outputPath.test(entry.path) || outputs.has(entry.path) || !digest.test(entry.sha256)) {
            throw new Error('Invalid or duplicated locked catalog output');
        }
        outputs.set(entry.path, entry.sha256);
    }
    for (const path of ['src/models.generated.ts', 'src/providers/data/.manifest.json']) {
        if (!outputs.has(path)) throw new Error(`Expected catalog output is missing from lock: ${path}`);
    }

    const directory = realpathSync.native(dataRoot);
    if (directory !== resolve(dataRoot)) throw new Error('Pi catalog directory must not be a link');
    const snapshots = new Map();
    for (const input of inputs.values()) {
        const snapshot = readPlain(directory, input.path, 32 * 1024 * 1024);
        if (sha256(snapshot) !== input.sha256) throw new Error(`Catalog response digest mismatch: ${input.path}`);
        snapshots.set(input.url, snapshot);
    }
    const modelList = JSON.parse(snapshots.get(models));
    if (!isRecord(modelList)) throw new Error('Invalid models.dev catalog response');
    if (Boolean(modelList.nvidia?.models) !== snapshots.has(nvidia)) throw new Error('Wrong NVIDIA snapshot set for the locked models.dev catalog');
    return { generatedAt: pin.generatedAt, digest: sha256(bytes), snapshots, inputs, outputs };
}

// Only the pinned generator in this dedicated process sees the local response adapter.
// It still uses upstream response parsers, strict validation, and output writers.
async function generate(piRoot, catalog) {
    if (catalog.kind === 'upstream-published-catalog') {
        const { hydrateModelCatalog } = await import(pathToFileURL(join(piRoot, aiPath, 'scripts/hydrate-model-catalog.ts')).href);
        const inputPath = join(piRoot, '.chipdeck-catalog-input.json');
        writeFileSync(inputPath, [...catalog.snapshots.values()][0], { flag: 'wx' });
        try { hydrateModelCatalog(join(piRoot, aiPath), inputPath); }
        finally { rmSync(inputPath); }
        return;
    }
    const entry = pathToFileURL(join(piRoot, aiPath, 'catalog/generate.ts'));
    const savedFetch = globalThis.fetch;
    const savedArgv = process.argv;
    const consumed = new Set();
    globalThis.fetch = async (input, options) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.href : null;
        const bytes = catalog.snapshots.get(url);
        if (!bytes || (options?.method ?? 'GET') !== 'GET' || options?.body != null ||
            new Headers(options?.headers).has('authorization')) throw new Error(`Unapproved offline catalog request: ${url}`);
        consumed.add(url);
        return new Response(bytes, { headers: { 'content-type': 'application/json' } });
    };
    process.argv = [process.execPath, fileURLToPath(entry), '--strict'];
    const hooks = registerHooks({ load(url, context, nextLoad) {
        const loaded = nextLoad(url, context);
        if (url !== entry.href) return loaded;
        let source = typeof loaded.source === 'string' ? loaded.source : Buffer.from(loaded.source).toString('utf8');
        for (const [original, fixed] of [
            ['const generatedAt = new Date().toISOString();', `const generatedAt = ${JSON.stringify(catalog.generatedAt)};`],
            ['left.localeCompare(right)', '(left < right ? -1 : left > right ? 1 : 0)'],
            ['generateModels(readGeneratorOptions(process.argv.slice(2))).catch((error) => {\n\tconsole.error(error);\n\tprocess.exitCode = 1;\n});',
                'await generateModels(readGeneratorOptions(process.argv.slice(2)));'],
        ]) {
            if (source.indexOf(original) < 0 || source.indexOf(original) !== source.lastIndexOf(original)) {
                throw new Error('Pinned Pi catalog generator no longer matches the offline adapter');
            }
            source = source.replace(original, fixed);
        }
        return { ...loaded, source };
    } });
    try {
        await import(entry.href);
        if (consumed.size !== catalog.snapshots.size) throw new Error('Pi catalog generator did not consume every locked input');
    } finally {
        hooks.deregister();
        globalThis.fetch = savedFetch;
        process.argv = savedArgv;
    }
}

function verifyOutputs(piRoot, catalog) {
    const ai = join(piRoot, aiPath);
    const provider = join(ai, 'src/providers');
    const files = ['src/models.generated.ts',
        ...readdirSync(provider).filter(name => name.endsWith('.models.ts')).map(name => `src/providers/${name}`),
        ...readdirSync(join(provider, 'data')).map(name => `src/providers/data/${name}`)];
    if (files.length !== catalog.outputs.size) throw new Error('Generated Pi catalog output set differs from lock');
    for (const path of files) {
        const bytes = readPlain(ai, path, 32 * 1024 * 1024);
        if (sha256(bytes) !== catalog.outputs.get(path)) throw new Error(`Generated Pi catalog output digest mismatch: ${path}`);
    }
}

export async function preparePiModelData(root, lockPath, destination) {
    const { piRoot, pin } = verifyPiSource(root);
    const catalog = readCatalogLock(lockPath, pin.commit, join(root, 'vendor/pi-model-data'), piRoot);
    const parent = realpathSync.native(resolve(destination, '..'));
    if (parent !== resolve(destination, '..') || lstatSync(destination, { throwIfNoEntry: false })) {
        throw new Error('Pi catalog output must be a new physical staging directory');
    }
    const rel = relative(realpathSync.native(root), resolve(destination));
    if (rel === '' || (!isAbsolute(rel) && rel !== '..' && !/^\.\.[\\/]/.test(rel) && !/^artifacts[\\/]/.test(rel))) {
        throw new Error('Pi catalog generation must not write into the repository source');
    }
    cpSync(piRoot, destination, { recursive: true, force: false, errorOnExist: true,
        filter: source => !isGeneratedPiDirectory(relative(piRoot, source).split('\\').join('/')) });
    await generate(destination, catalog);
    verifyOutputs(destination, catalog);
    return { piRoot: destination, commit: pin.commit, catalogKind: catalog.kind ?? 'raw-responses',
        catalogRevision: catalog.revision ?? null, catalogLockSha256: catalog.digest, generatedAt: catalog.generatedAt,
        outputs: Object.fromEntries(catalog.outputs), licenses: [...catalog.inputs.values()].map(({ url, license }) => ({ url, ...license })) };
}

if (process.argv[1] && pathToFileURL(resolve(process.argv[1])).href === import.meta.url) {
    try {
        const { values } = parseArgs({ options: { 'input-manifest': { type: 'string' }, 'output-directory': { type: 'string' } } });
        if (!values['input-manifest']) {
            throw new Error('Usage: node scripts/prepare-pi-model-data.mjs --input-manifest <lock.json> [--output-directory <new staging path>]');
        }
        const lock = resolve(values['input-manifest']);
        if (!lstatSync(lock, { throwIfNoEntry: false })) {
            throw new Error('Licensed Pi catalog lock is missing or linked; no model data was fetched');
        }
        const destination = values['output-directory'] ? resolve(values['output-directory']) :
            join(mkdtempSync(join(realpathSync.native(tmpdir()), 'AgentLauncher-tests-pi-catalog-')), 'pi');
        const result = await preparePiModelData(repository, lock, destination);
        console.log(JSON.stringify(result));
    } catch (error) {
        console.error(error.message);
        process.exitCode = 1;
    }
}
