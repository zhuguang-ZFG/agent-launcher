import { createHash } from 'node:crypto';
import { lstatSync, readFileSync, realpathSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { isDeepStrictEqual } from 'node:util';
import { verifyProductSource } from './platform-build.mjs';
import { verifyProductManifest } from './product-package.mjs';

const sha256 = bytes => createHash('sha256').update(bytes).digest('hex');
const json = path => JSON.parse(readFileSync(path, 'utf8'));

function check(condition, detail) {
    if (!condition) throw new Error('F13 source: ' + detail);
}

function evidenceBytes(directory, name) {
    const path = resolve(directory, name);
    const stat = lstatSync(path, { throwIfNoEntry: false });
    check(stat?.isFile() && stat.nlink === 1 && realpathSync.native(path) === path, 'missing or linked ' + name);
    return readFileSync(path);
}

function pinnedJson(directory, name, digest) {
    const bytes = evidenceBytes(directory, name);
    check(sha256(bytes) === digest, name + ' digest mismatch');
    return JSON.parse(bytes);
}

// Historical input lists belong to the build. Recheck their raw digests and
// the pins used here without assuming that the whole checkout is unchanged.
function inputList(evidence, name, expected, pins) {
    const entries = pinnedJson(evidence, name, expected);
    check(Array.isArray(entries) && entries.every(entry => typeof entry?.path === 'string' && entry.path &&
        /^[0-9a-f]{64}$/u.test(entry.sha256)), 'invalid ' + name);
    const inputs = new Map(entries.map(entry => [entry.path, entry.sha256]));
    check(inputs.size === entries.length && Object.entries(pins).every(([path, digest]) => inputs.get(path) === digest),
        name + ' duplicate or mismatched inputs');
    return inputs.size;
}

function verifyRuntimePackages(root, source, packages, pi) {
    const bytes = readFileSync(join(root, 'vendor/pi/package-lock.json'));
    check(sha256(bytes) === pi.source.dependencyLockSha256, 'Pi dependency lock changed');
    const lock = JSON.parse(bytes).packages;
    const descriptors = new Map(source.manifest.files.filter(file =>
        /^sdk\/(?:node_modules\/(?:@[^/]+\/)?[^/]+\/)+package\.json$/u.test(file.path))
        .map(file => [file.path, file.sha256]));
    check(Array.isArray(packages) && packages.length === descriptors.size &&
        packages.some(entry => entry.name === pi.sdk.name && entry.workspace && entry.version === pi.sdk.version),
        'incomplete SDK package inventory');
    for (const entry of packages) {
        const path = 'sdk/' + entry.target + '/package.json';
        check(descriptors.has(path), 'duplicate or unknown SDK package');
        const installed = pinnedJson(source.directory, path, descriptors.get(path));
        descriptors.delete(path);
        const pinned = lock[entry.source];
        check(pinned && entry.name === installed.name && entry.version === installed.version && entry.version === pinned.version &&
            typeof entry.license === 'string' && entry.license.trim() && entry.license === installed.license && entry.license === pinned.license &&
            /^sha512-[A-Za-z0-9+/]{86}==$/u.test(entry.integrity) && (entry.workspace === true ?
                lock[entry.target]?.link && lock[entry.target].resolved === entry.source && pinned.name === entry.name :
                entry.workspace === false && pinned.integrity === entry.integrity && entry.source.endsWith('node_modules/' + entry.name)),
            'SDK identity, integrity or license mismatch for ' + path);
    }
    return packages.length;
}

// Component probe for the F03 records. Only the executors below bind it to a
// verified product. Publisher trust and distribution approval belong to S16.
export function probeSourceRecords({ manifest, sbom, sourceDirectory, evidence }, root) {
    check(sbom.schemaVersion === 1 && ['product', 'version', 'sourceCommit', 'sourceManifestDigest'].every(key =>
        sbom[key] === manifest[key]), 'SBOM product or source mismatch');
    const source = verifyProductSource(sourceDirectory, manifest.sourceManifestDigest);
    const pi = json(join(root, 'runtime/pi-upstream.json'));
    const catalog = json(join(root, 'runtime/pi-model-data.lock.json'));
    const sourceFiles = new Map(source.manifest.files.map(entry => [entry.path, entry.sha256]));
    const sourceJson = name => pinnedJson(source.directory, name, sourceFiles.get(name));
    const { licenses, outputs, ...identity } = sourceJson('catalog-provenance.json');
    check(isDeepStrictEqual(identity, source.manifest.pi) && identity.commit === manifest.piCommit &&
        identity.commit === catalog.commit && identity.catalogRevision === catalog.revision && identity.catalogKind === catalog.kind &&
        identity.runtimeAdapter?.sha256 === sha256(readFileSync(join(root, 'scripts/prepare-pi-runtime.mjs'))) &&
        isDeepStrictEqual(outputs, Object.fromEntries(catalog.outputs.map(entry => [entry.path, entry.sha256]))) &&
        isDeepStrictEqual(licenses, [{ url: catalog.input.url, ...catalog.input.license }]) && catalog.input.license.id === pi.license,
        'model catalog provenance or license mismatch');
    const productFiles = new Map(manifest.files.map(entry => [entry.path, entry.sha256]));
    check(productFiles.get('PI-LICENSE.txt') === pi.source.licenseSha256 &&
        sourceFiles.get('PI-LICENSE.txt') === pi.source.licenseSha256, 'Pi license mismatch');
    check(isDeepStrictEqual(sbom.source, sourceJson('sbom-input.json')) &&
        isDeepStrictEqual(sbom.source.tools, json(join(root, 'runtime/dependencies.json'))) &&
        isDeepStrictEqual(sbom.dotnet, json(join(root, 'runtime/dotnet-host.json'))) &&
        sbom.cargoLockSha256 === sha256(readFileSync(join(root, 'apps/desktop/src-tauri/Cargo.lock'))),
        'SBOM dependencies or toolchain mismatch');
    const workspaceInputs = inputList(evidence, 'workspace-inputs.json', sbom.workspaceInputsDigest, {
        'runtime/pi-upstream.json': source.manifest.sourcePinSha256, 'runtime/pi-model-data.lock.json': identity.catalogLockSha256,
        'runtime/PI-PATCHES.md': manifest.patchLedgerSha256, 'runtime/dependencies.json': manifest.dependenciesSha256,
        'package-lock.json': manifest.workspaceLockSha256, LICENSE: productFiles.get('LICENSE'), NOTICE: productFiles.get('NOTICE'),
    });
    const desktopInputs = inputList(evidence, 'desktop-inputs.json', sbom.desktopInputsDigest,
        { 'apps/desktop/src-tauri/Cargo.lock': sbom.cargoLockSha256 });
    return { sourceManifestDigest: source.digest, sourceCommit: manifest.sourceCommit, piCommit: identity.commit,
        catalogLockSha256: identity.catalogLockSha256, catalogRevision: identity.catalogRevision, catalogLicense: catalog.input.license.id,
        workspaceInputs, desktopInputs, runtimePackages: verifyRuntimePackages(root, source, sbom.source.runtimePackages, pi),
        licenses: Object.fromEntries(['LICENSE', 'NOTICE', 'PI-LICENSE.txt'].map(path => [path, productFiles.get(path)])) };
}

function records({ directory, digest, sourceDirectory }, root) {
    const evidence = resolve(directory) + '.evidence';
    const frozen = JSON.parse(evidenceBytes(evidence, 'frozen-inputs.json'));
    const product = verifyProductManifest(directory, digest, frozen);
    const manifest = pinnedJson(product.directory, 'package-manifest.json', digest);
    const sbomSha256 = manifest.files.find(file => file.path === 'sbom.json').sha256;
    const sbom = pinnedJson(product.directory, 'sbom.json', sbomSha256);
    const result = probeSourceRecords({ manifest, sbom, sourceDirectory: sourceDirectory ?? join(evidence, 'source'), evidence }, root);
    return { packageManifestDigest: digest, sbomSha256, ...result };
}

export function executeSourceIdentity(candidate, root) {
    const { packageManifestDigest, sourceManifestDigest, sourceCommit, piCommit, catalogLockSha256, catalogRevision,
        workspaceInputs, desktopInputs } = records(candidate, root);
    return { packageManifestDigest, sourceManifestDigest, sourceCommit, piCommit, catalogLockSha256, catalogRevision,
        workspaceInputs, desktopInputs };
}

export function executeSourceEvidence(candidate, root) {
    const { packageManifestDigest, sourceManifestDigest, sbomSha256, runtimePackages, licenses, catalogLicense } = records(candidate, root);
    return { packageManifestDigest, sourceManifestDigest, sbomSha256, runtimePackages, licenses, catalogLicense };
}
