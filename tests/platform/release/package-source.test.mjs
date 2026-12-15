import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { physicalFiles } from '../../../scripts/lib/platform-build.mjs';
import { executeSourceEvidence, executeSourceIdentity, probeSourceRecords } from '../../../scripts/lib/package-source.mjs';

const root = fileURLToPath(new URL('../../../', import.meta.url));
const hash = bytes => createHash('sha256').update(bytes).digest('hex');
const read = name => readFileSync(join(root, name));
const pin = path => ({ path, sha256: hash(read(path)) });
const json = name => JSON.parse(read(name));

// A tiny F03 record set with one SDK package and the checkout's real pins.
// No fixture is executable or eligible for a product gate pass.
function fixture(t, edit = () => {}) {
    const temp = mkdtempSync(join(realpathSync.native(tmpdir()), 'F13 证据 '));
    t.after(() => rmSync(temp, { recursive: true, force: true }));
    const directory = join(temp, 'product');
    const evidence = directory + '.evidence';
    const sourceDirectory = join(evidence, 'source');
    function write(folder, name, value) {
        const path = join(folder, name);
        const bytes = Buffer.isBuffer(value) ? value : Buffer.from(JSON.stringify(value));
        mkdirSync(dirname(path), { recursive: true });
        writeFileSync(path, bytes);
        return hash(bytes);
    }
    const pi = json('runtime/pi-upstream.json');
    const catalog = json('runtime/pi-model-data.lock.json');
    const identity = { commit: pi.commit, catalogKind: catalog.kind, catalogRevision: catalog.revision,
        catalogLockSha256: pin('runtime/pi-model-data.lock.json').sha256,
        runtimeAdapter: { sha256: pin('scripts/prepare-pi-runtime.mjs').sha256 } };
    const provenance = { ...identity, licenses: [{ url: catalog.input.url, ...catalog.input.license }],
        outputs: Object.fromEntries(catalog.outputs.map(row => [row.path, row.sha256])) };
    const target = 'node_modules/' + pi.sdk.name;
    const metadata = { name: pi.sdk.name, version: pi.sdk.version, license: pi.license };
    const source = { tools: json('runtime/dependencies.json'), runtimePackages: [{ ...metadata, target, workspace: true,
        source: 'packages/coding-agent', integrity: 'sha512-' + Buffer.alloc(64).toString('base64') }] };
    edit({ source, metadata, provenance });
    const sdkEntry = 'sdk/' + target + '/dist/index.js';
    write(sourceDirectory, sdkEntry, Buffer.from('// synthetic'));
    write(sourceDirectory, 'sdk/' + target + '/package.json', metadata);
    write(sourceDirectory, 'sdk-compatibility.json', { scope: 'sdk', tests: { total: 1, passed: 1 }, sdkEntry,
        sdkResources: { value: 42, toolCalls: 1, workerExited: true } });
    write(sourceDirectory, 'PI-LICENSE.txt', read('vendor/pi/LICENSE'));
    write(sourceDirectory, 'catalog-provenance.json', provenance);
    write(sourceDirectory, 'sbom-input.json', source);
    const pins = { patchLedgerSha256: pin('runtime/PI-PATCHES.md').sha256, dependenciesSha256: pin('runtime/dependencies.json').sha256,
        workspaceLockSha256: pin('package-lock.json').sha256 };
    const sourceManifestDigest = write(sourceDirectory, 'source-manifest.json', { ...pins, schemaVersion: 1, phase: 'source',
        sourcePinSha256: pin('runtime/pi-upstream.json').sha256, adapterSha256: pin('scripts/prepare-pi-model-data.mjs').sha256,
        pi: identity, files: physicalFiles(sourceDirectory) });
    const product = { product: 'Embit', version: '1.0.0', sourceCommit: 'a'.repeat(40), sourceManifestDigest };
    const manifest = { ...product, ...pins, piCommit: pi.commit,
        files: [pin('LICENSE'), pin('NOTICE'), { path: 'PI-LICENSE.txt', sha256: pi.source.licenseSha256 }] };
    const cargo = pin('apps/desktop/src-tauri/Cargo.lock');
    const sbom = { ...product, schemaVersion: 1, source, dotnet: json('runtime/dotnet-host.json'), cargoLockSha256: cargo.sha256,
        desktopInputsDigest: write(evidence, 'desktop-inputs.json', [cargo]),
        workspaceInputsDigest: write(evidence, 'workspace-inputs.json', ['runtime/pi-upstream.json', 'runtime/pi-model-data.lock.json',
            'runtime/PI-PATCHES.md', 'runtime/dependencies.json', 'package-lock.json', 'LICENSE', 'NOTICE'].map(pin)) };
    const inspect = () => probeSourceRecords({ manifest, sbom, sourceDirectory, evidence }, root);
    return { directory, evidence, sourceDirectory, manifest, sbom, inspect, write };
}

test('AP20.01 F03 source, catalog, both input lists and package notices agree', t => {
    const { inspect, manifest } = fixture(t);
    const result = inspect();
    assert.equal(result.sourceManifestDigest, manifest.sourceManifestDigest);
    assert.equal(result.runtimePackages, 1);
    assert.equal(result.catalogLicense, 'MIT');
    assert.equal(result.licenses.NOTICE, pin('NOTICE').sha256);
    assert.equal(result.licenses['PI-LICENSE.txt'], pin('vendor/pi/LICENSE').sha256);
});

test('AP20.01 missing build evidence and source-only trees cannot clear product scenarios', t => {
    const { directory, evidence, write } = fixture(t);
    const candidate = { directory, digest: 'b'.repeat(64) };
    assert.throws(() => executeSourceIdentity(candidate, root), /frozen-inputs/);
    write(evidence, 'frozen-inputs.json', {});
    write(directory, 'source-manifest.json', {});
    assert.throws(() => executeSourceEvidence(candidate, root), /PRODUCT_PACKAGE_SOURCE_MANIFEST/);
    write(directory, 'package-manifest.json', { phase: 'product' });
    assert.throws(() => executeSourceIdentity(candidate, root), /PRODUCT_PACKAGE_MANIFEST_DIGEST/);
});

test('AP20.01 reject substituted F03 manifest and changed SDK bytes', t => {
    const { inspect, sourceDirectory, manifest, sbom, write } = fixture(t);
    const digest = manifest.sourceManifestDigest;
    sbom.sourceManifestDigest = manifest.sourceManifestDigest = 'e'.repeat(64);
    assert.throws(inspect, /F03 source manifest digest/);
    sbom.sourceManifestDigest = manifest.sourceManifestDigest = digest;
    write(sourceDirectory, 'PI-LICENSE.txt', Buffer.from('changed'));
    assert.throws(inspect, /F03 source payload changed/);
});

test('AP20.01 reject changed model outputs and missing catalog license even in resealed F03', t => {
    assert.throws(fixture(t, ({ provenance }) => { provenance.outputs = {}; }).inspect, /model catalog/);
    assert.throws(fixture(t, ({ provenance }) => { provenance.licenses = []; }).inspect, /model catalog/);
});

test('AP20.04 reject substituted SBOM source, commit, toolchain and historical input lists', t => {
    const { inspect, evidence, sbom, write } = fixture(t);
    const original = structuredClone(sbom);
    sbom.sourceCommit = 'd'.repeat(40);
    assert.throws(inspect, /source mismatch/);
    sbom.sourceCommit = original.sourceCommit;
    sbom.source.runtimePackages = [];
    assert.throws(inspect, /SBOM dependencies/);
    sbom.source = original.source;
    sbom.dotnet.license = null;
    assert.throws(inspect, /toolchain mismatch/);
    sbom.dotnet = original.dotnet;
    write(evidence, 'desktop-inputs.json', []);
    assert.throws(inspect, /desktop-inputs.json digest mismatch/);
    sbom.desktopInputsDigest = write(evidence, 'desktop-inputs.json', []);
    assert.throws(inspect, /mismatched inputs/);
});

test('AP20.04 reject missing or inconsistent licenses, metadata and duplicate components', t => {
    const { inspect, manifest } = fixture(t);
    manifest.files.pop();
    assert.throws(inspect, /Pi license mismatch/);
    assert.throws(fixture(t, ({ source }) => { source.runtimePackages[0].license = null; }).inspect, /SDK identity/);
    assert.throws(fixture(t, ({ metadata }) => { metadata.version = '0.0.0'; }).inspect, /SDK identity/);
    assert.throws(fixture(t, ({ source }) => { source.runtimePackages.push(source.runtimePackages[0]); }).inspect, /inventory/);
});
