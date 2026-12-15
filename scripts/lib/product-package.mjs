import { createHash } from 'node:crypto';
import { readWebView2Pin, verifyWebView2Payload } from './platform-desktop-pins.mjs';
import { constants, copyFileSync, lstatSync, mkdirSync, readdirSync, readFileSync, realpathSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { fileURLToPath } from 'node:url';
import { dirname, isAbsolute, join, posix, relative, resolve, sep } from 'node:path';

/**
 * Strict verification of a produced product package.
 *
 * This module only inspects bytes on disk. It never executes package code and
 * must not be used as evidence that a product runs; it establishes that the
 * directory is a physical, link-free payload whose regular files exactly match
 * a versioned `product` manifest bound by the caller-supplied SHA-256.
 */

const manifestName = 'package-manifest.json';
const sourceManifestName = 'source-manifest.json';
const digestPattern = /^[a-f0-9]{64}$/;
const sha256 = (bytes) => createHash('sha256').update(bytes).digest('hex');
const samePath = (left, right) => process.platform === 'win32'
    ? left.toLowerCase() === right.toLowerCase()
    : left === right;

function failure(code, detail) {
    const error = new Error(`${code}: ${detail}`);
    error.code = code;
    return error;
}

function assertDigest(value, code, detail) {
    if (typeof value !== 'string' || !digestPattern.test(value)) throw failure(code, detail);
}

/**
 * A safe manifest path is a non-empty relative POSIX path with no empty, `.`
 * or `..` segments, no drive prefix, no backslashes, and the manifest itself
 * must never appear as payload.
 */
function safeRelativePath(value) {
    if (typeof value !== 'string' || value.length === 0) return false;
    if (value.includes('\0') || value.includes('\\')) return false;
    if (isAbsolute(value) || value.startsWith('/') || /^[A-Za-z]:/.test(value)) return false;
    if (value.endsWith('/') || value.toLowerCase() === manifestName) return false;
    if (posix.normalize(value) !== value) return false;
    return value.split('/').every(segment => segment !== '' && !/[. ]$/u.test(segment) &&
        !/[<>:"|?*\x00-\x1f]/u.test(segment) && !/^(con|prn|aux|nul|com[1-9¹²³]|lpt[1-9¹²³])(\.|$)/iu.test(segment));
}

function hasSourceManifest(directory) {
    const stats = lstatSync(join(directory, sourceManifestName), { throwIfNoEntry: false });
    return Boolean(stats?.isFile());
}

function collectPayload(directory) {
    const files = new Map();
    const seen = new Set();
    const visit = (absolute, prefix) => {
        for (const entry of readdirSync(absolute, { withFileTypes: true })) {
            const local = join(absolute, entry.name);
            const name = prefix + entry.name;
            const stats = lstatSync(local);
            if (stats.isSymbolicLink()) throw failure('PRODUCT_PACKAGE_LINK', `linked path is not allowed: ${name}`);
            if (name === manifestName && stats.isFile()) continue;
            const key = name.normalize('NFC').toUpperCase();
            if (!safeRelativePath(name) || seen.has(key)) throw failure('PRODUCT_PACKAGE_ENTRY', 'unsafe or colliding path: ' + name);
            seen.add(key);
            if (stats.isDirectory()) {
                visit(local, `${name}/`);
                continue;
            }
            if (!stats.isFile()) throw failure('PRODUCT_PACKAGE_ENTRY', `non-regular entry: ${name}`);
            if (stats.nlink !== 1) throw failure('PRODUCT_PACKAGE_LINK', 'linked payload: ' + name);
            files.set(name, { sha256: sha256(readFileSync(local)), size: stats.size });
        }
    };
    visit(directory, '');
    return files;
}

function packageDirectory(directory) {
    if (typeof directory !== 'string' || directory.length === 0) {
        throw failure('PRODUCT_PACKAGE_ARGUMENT', 'an explicit package directory is required');
    }

    const target = resolve(directory);
    const directoryStat = lstatSync(target, { throwIfNoEntry: false });
    if (!directoryStat?.isDirectory() || directoryStat.isSymbolicLink()) {
        throw failure('PRODUCT_PACKAGE_DIRECTORY', 'package directory must be a physical directory');
    }
    if (!samePath(realpathSync.native(target), target)) {
        throw failure('PRODUCT_PACKAGE_DIRECTORY', 'package directory must not resolve through a link or reparse point');
    }
    return target;
}

function checkInventory(files, actual) {
    if (!Array.isArray(files) || files.length === 0) {
        throw failure('PRODUCT_PACKAGE_MANIFEST', 'manifest files must be a non-empty array');
    }

    const listed = new Set();
    for (const file of files) {
        if (!file || typeof file !== 'object' || Array.isArray(file)) {
            throw failure('PRODUCT_PACKAGE_ENTRY', 'each manifest file entry must be an object');
        }
        if (!safeRelativePath(file.path)) {
            throw failure('PRODUCT_PACKAGE_ENTRY', `unsafe or missing manifest path: ${JSON.stringify(file.path)}`);
        }
        assertDigest(file.sha256, 'PRODUCT_PACKAGE_ENTRY', `manifest sha256 must be lowercase 64-hex for ${file.path}`);
        const key = file.path.normalize('NFC').toUpperCase();
        if (listed.has(key)) {
            throw failure('PRODUCT_PACKAGE_ENTRY', `duplicate manifest path: ${file.path}`);
        }
        listed.add(key);
    }
    for (const { path, sha256, size } of files) {
        const entry = actual.get(path);
        if (!entry || entry.sha256 !== sha256 || (size !== undefined && entry.size !== size)) {
            throw failure('PRODUCT_PACKAGE_PAYLOAD', 'missing or mismatched payload: ' + path);
        }
    }
    if (actual.size !== files.length) throw failure('PRODUCT_PACKAGE_PAYLOAD', 'package contains unlisted files');
}

/**
 * Verify that `directory` is a complete product package for the exact raw
 * manifest bytes whose SHA-256 is `expectedManifestDigest`.
 *
 * @param {string} directory physical package root
 * @param {string} expectedManifestDigest lowercase SHA-256 of package-manifest.json
 * @returns {Readonly<{directory: string, manifestPath: string, manifestDigest: string, schemaVersion: number, phase: string, files: string[]}>}
 */
export function verifyProductPackage(directory, expectedManifestDigest) {
    return verifyInventory(directory, expectedManifestDigest);
}

// The external manifest digest fixes these bytes. Rebuild their canonical
// representation against this checkout without claiming provenance of the
// external coordinator, maintenance, or source artifacts.
export function verifyProductLayout(directory, expectedManifestDigest) {
    return verifyInventory(directory, expectedManifestDigest, undefined, true);
}

function verifyInventory(directory, expectedManifestDigest, inputs, checkLayout = false) {
    const target = packageDirectory(directory);
    assertDigest(expectedManifestDigest, 'PRODUCT_PACKAGE_ARGUMENT', 'an explicit lowercase manifest SHA-256 is required');
    const manifestPath = join(target, manifestName);
    const manifestStat = lstatSync(manifestPath, { throwIfNoEntry: false });
    if (!manifestStat) {
        if (hasSourceManifest(target)) {
            throw failure('PRODUCT_PACKAGE_SOURCE_MANIFEST', 'a source manifest is not a product package');
        }
        throw failure('PRODUCT_PACKAGE_MANIFEST_MISSING', `${manifestName} is required`);
    }
    if (manifestStat.isSymbolicLink() || manifestStat.nlink !== 1) {
        throw failure('PRODUCT_PACKAGE_LINK', `${manifestName} must not be a link`);
    }
    if (!manifestStat.isFile()) {
        throw failure('PRODUCT_PACKAGE_MANIFEST', `${manifestName} must be a regular file`);
    }

    const bytes = readFileSync(manifestPath);
    const manifestDigest = sha256(bytes);
    if (manifestDigest !== expectedManifestDigest) {
        throw failure('PRODUCT_PACKAGE_MANIFEST_DIGEST',
            `package manifest SHA-256 ${manifestDigest} does not match ${expectedManifestDigest}`);
    }

    let manifest;
    try {
        manifest = JSON.parse(bytes.toString('utf8'));
    } catch {
        throw failure('PRODUCT_PACKAGE_MANIFEST_JSON', `${manifestName} is not valid JSON`);
    }
    if (!manifest || typeof manifest !== 'object' || Array.isArray(manifest)) {
        throw failure('PRODUCT_PACKAGE_MANIFEST', 'manifest must be a JSON object');
    }
    if (manifest.phase === 'source') {
        throw failure('PRODUCT_PACKAGE_SOURCE_MANIFEST', 'a source manifest is not a product package');
    }
    if (manifest.schemaVersion !== 1) {
        throw failure('PRODUCT_PACKAGE_MANIFEST', 'manifest schemaVersion must be 1');
    }
    if (manifest.phase !== 'product') {
        throw failure('PRODUCT_PACKAGE_MANIFEST', `manifest phase must be "product", received ${JSON.stringify(manifest.phase)}`);
    }
    const actual = collectPayload(target);
    checkInventory(manifest.files, actual);
    if ((inputs || checkLayout) && !bytes.equals(candidateBytes(target, actual, inputs ?? manifest))) {
        throw failure('PRODUCT_PACKAGE_IDENTITY', 'manifest differs from the frozen build inputs');
    }

    return Object.freeze({
        directory: target,
        manifestPath,
        manifestDigest,
        schemaVersion: 1,
        phase: 'product',
        files: [...actual.keys()].sort(),
    });
}

const sourceRoot = fileURLToPath(new URL('../../', import.meta.url));
const sourceBytes = path => readFileSync(join(sourceRoot, path));
const sourceJson = path => JSON.parse(sourceBytes(path));
const sourceDigest = path => sha256(sourceBytes(path));

function assertCandidate(condition, detail) {
    if (!condition) throw failure('PRODUCT_PACKAGE_IDENTITY', detail);
}

// The Host consumes this nested manifest directly. The product digest binds
// the separate machine-coordinator role manifest over those exact same bytes.
export function coordinatorManifestBytes(machine, sourceCommit) {
    const directory = packageDirectory(machine);
    const product = sourceJson('runtime/product.json');
    const host = sourceJson('runtime/dotnet-host.json');
    const actual = collectPayload(directory);
    assertCandidate(actual.has('payload-manifest.json') && !lstatSync(join(directory, manifestName), { throwIfNoEntry: false }),
        'missing or invalid coordinator payload manifest');
    const payload = JSON.parse(readFileSync(join(directory, 'payload-manifest.json')));
    assertCandidate(payload.schemaVersion === 1 && payload.runtimeIdentifier === 'win-x64' && payload.runtimeVersion === host.runtimeVersion &&
        payload.entryPoint === 'AgentLauncher.Host.exe' && payload.selfContained === true && payload.protocolVersion === product.protocolMajor &&
        payload.resourceNamespaceVersion === 1 && payload.trustKind === 'admin-reviewed-digest' && Array.isArray(payload.files),
        'unexpected F06 coordinator metadata');
    for (const path of ['AgentLauncher.Host.exe', 'AgentLauncher.Host.dll', 'AgentLauncher.Host.deps.json', 'AgentLauncher.Host.runtimeconfig.json',
        'hostfxr.dll', 'hostpolicy.dll', 'coreclr.dll', 'System.Private.CoreLib.dll', 'clrjit.dll']) {
        assertCandidate(actual.get(path)?.size > 0, 'missing coordinator component: ' + path);
    }
    const files = [...actual.keys()].sort().map(path => ({ path, ...actual.get(path) }));
    actual.delete('payload-manifest.json');
    checkInventory(payload.files.map(({ path, length, sha256 }) => ({ path, size: length ?? -1, sha256 })), actual);
    const manifest = { schemaVersion: 1, phase: 'product', payloadRole: 'machine-coordinator', product: product.productName,
        version: product.version, sourceCommit, target: host.runtimeIdentifier, protocolMajor: product.protocolMajor, files };
    return Buffer.from(JSON.stringify(manifest, null, 2) + '\n');
}

// The build supplies a frozen inventory, independently of the staging tree.
// The source, coordinator and maintenance digests bind separate payloads.
// The corresponding signatures and execution gates are outside this writer.
function candidateBytes(target, actual, inputs) {
    checkInventory(inputs?.files, actual);
    const { sourceCommit, sourceManifestDigest, coordinatorManifestDigest, maintenanceManifestDigest } = inputs;
    const { min, max } = inputs.schemaRange ?? {};
    assertCandidate(Number.isSafeInteger(min) && min > 0 && Number.isSafeInteger(max) && max >= min, 'invalid schema range');
    for (const digest of [sourceManifestDigest, coordinatorManifestDigest, maintenanceManifestDigest]) {
        assertDigest(digest, 'PRODUCT_PACKAGE_IDENTITY', 'missing or invalid prerequisite manifest digest');
    }
    assertCandidate(new Set([sourceManifestDigest, coordinatorManifestDigest, maintenanceManifestDigest]).size === 3,
        'different payload roles cannot share one manifest');
    const schema = sourceJson('runtime/distribution-schema.json');
    for (const path of schema['x-requiredFiles']) assertCandidate(actual.get(path)?.size > 0, 'missing or empty component: ' + path);
    for (const path of actual.keys()) {
        assertCandidate(!/^(?:source-manifest\.json|payload-envelope\.(?:json|sig)|release\.(?:json|sig))$/iu.test(path),
            'external metadata cannot be part of the payload: ' + path);
    }
    const product = sourceJson('runtime/product.json');
    const pi = sourceJson('runtime/pi-upstream.json');
    const host = sourceJson('runtime/dotnet-host.json');
    const { node } = sourceJson('runtime/dependencies.json');
    const { runtime: webView } = readWebView2Pin(sourceRoot);
    const brand = sourceJson('docs/assets/chipdeck/manifest.json');
    const { productName, version, buildNumber, protocolMajor } = product;
    const commitPattern = new RegExp(schema.$defs.commit.pattern);
    const versionPattern = new RegExp(schema.$defs.version.pattern);
    assertCandidate([sourceCommit, pi.commit].every(value => typeof value === 'string' && commitPattern.test(value)), 'invalid source commit');
    assertCandidate([version, host.runtimeVersion, node.version, webView.version].every(value => typeof value === 'string' && versionPattern.test(value)),
        'invalid component version');
    assertCandidate(productName === schema.properties.product.const && brand.productName === productName &&
        Number.isInteger(buildNumber) && buildNumber > 0 && buildNumber <= 65535 && Number.isSafeInteger(protocolMajor) && protocolMajor > 0,
        'invalid product identity');
    assertCandidate(host.runtimeIdentifier === 'win-x64' && webView.kind === 'webview2-fixed-version' && webView.architecture === 'x64',
        'win-x64 Host and provisioned fixed WebView2 are required');
    function pin(path, digest) {
        assertDigest(digest, 'PRODUCT_PACKAGE_IDENTITY', 'invalid pin for ' + path);
        assertCandidate(actual.get(path)?.sha256 === digest, 'component differs from source: ' + path);
    }
    for (const path of ['runtime/product.json', 'LICENSE', 'NOTICE']) pin(path, sourceDigest(path));
    pin('runtime/node.exe', node.executableSha256);
    pin('PI-LICENSE.txt', pi.source.licenseSha256);
    for (const [prefix, files] of [['webview2-fixed/', webView.files], ['resources/brand/', brand.exports.files]]) {
        const subset = new Map([...actual].filter(([path]) => path.startsWith(prefix)).map(([path, value]) => [path.slice(prefix.length), value]));
        checkInventory(files, subset);
    }
    const skills = 'docs/assets/chipdeck/skills/';
    for (const path of ['manifest.json', 'LICENSE-REVIEW.json']) pin('runtime/skills/' + path, sourceDigest(skills + path));
    const approvedSkills = new Set();
    for (const entry of sourceJson(skills + 'manifest.json').skills) {
        const path = 'runtime/skills/' + entry.path;
        approvedSkills.add(path);
        pin(path, entry.sha256);
    }
    for (const path of actual.keys()) {
        if (/^runtime\/skills\/(?:.*\/)?SKILL\.md$/iu.test(path)) assertCandidate(approvedSkills.has(path), 'unreviewed skill: ' + path);
    }
    const stagedJson = path => JSON.parse(readFileSync(join(target, path)));
    assertCandidate(actual.has('runtime/coordinator-payload/payload-manifest.json'), 'missing coordinator payload');
    assertCandidate(sha256(coordinatorManifestBytes(join(target, 'runtime/coordinator-payload'), sourceCommit)) === coordinatorManifestDigest,
        'coordinator manifest differs from the frozen build');
    assertCandidate(actual.has('product-files.json'), 'missing CLI inventory');
    const cli = stagedJson('product-files.json');
    assertCandidate(cli.schemaVersion === 1 && cli.name === 'embit' && cli.version === version &&
        cli.files?.['runtime/AgentLauncher.Host.exe'] && cli.files['app/bin/embit.mjs'] && cli.files['dist/bundle/cli.js'], 'invalid CLI inventory');
    for (const [path, digest] of Object.entries(cli.files)) pin(path, digest);
    const sbom = stagedJson('sbom.json');
    assertCandidate(sbom && typeof sbom === 'object' && !Array.isArray(sbom) && Object.keys(sbom).length > 0, 'empty or invalid SBOM');
    for (const path of ['package.json', 'app/package.json']) assertCandidate(stagedJson(path).version === version, 'wrong version: ' + path);
    const options = stagedJson('runtime/AgentLauncher.Host.runtimeconfig.json').runtimeOptions;
    assertCandidate(options?.tfm === 'net10.0' && !('framework' in options) && !('frameworks' in options) &&
        Array.isArray(options.includedFrameworks) && options.includedFrameworks.some(framework =>
            framework.name === 'Microsoft.NETCore.App' && framework.version === host.runtimeVersion) &&
        stagedJson('runtime/AgentLauncher.Host.deps.json').runtimeTarget?.name?.endsWith('/win-x64'), 'self-contained win-x64 Host required');
    const workspace = 'runtime/workspace-runtime/';
    const index = workspace + 'workspace-runtime.json';
    pin('runtime/workspace-runtime.sha256', sha256(actual.get(index).sha256));
    const tree = [...actual].filter(([path]) => path.startsWith(workspace) && path !== index);
    checkInventory(stagedJson(index).files, new Map(tree.map(([path, value]) => [path.slice(workspace.length), value])));
    const manifest = {
        schemaVersion: 1, phase: 'product', product: productName, version, buildNumber, protocolMajor, target: host.runtimeIdentifier,
        sourceCommit, sourceManifestDigest, coordinatorManifestDigest, maintenanceManifestDigest, schemaRange: { min, max },
        piCommit: pi.commit, patchLedgerSha256: sourceDigest('runtime/PI-PATCHES.md'), dependenciesSha256: sourceDigest('runtime/dependencies.json'),
        workspaceLockSha256: sourceDigest('package-lock.json'), hostRuntimeVersion: host.runtimeVersion, nodeVersion: node.version,
        webView2Version: webView.version, brandManifestDigest: sourceDigest('docs/assets/chipdeck/manifest.json'),
        files: [...actual.keys()].sort().map(path => ({ path, ...actual.get(path) })),
    };
    return Buffer.from(JSON.stringify(manifest, null, 2) + '\n');
}

/** Recheck the raw file, its exact payload and its build identity in place. */
export function verifyProductManifest(directory, expectedManifestDigest, inputs) {
    if (!inputs) throw failure('PRODUCT_PACKAGE_ARGUMENT', 'frozen build inputs are required');
    return verifyInventory(directory, expectedManifestDigest, inputs);
}

/** Copy only verified regular files into the builder's private, empty staging directory. */
export function stageProductCandidate(sourceDirectory, stagingDirectory, inputs) {
    const source = packageDirectory(sourceDirectory);
    const target = packageDirectory(stagingDirectory);
    assertCandidate(!lstatSync(join(source, manifestName), { throwIfNoEntry: false }), 'candidate manifest already exists');
    assertCandidate(!readdirSync(target).length, 'staging directory must be empty');
    const files = collectPayload(source);
    checkInventory(inputs?.files, files);
    for (const path of files.keys()) {
        const dest = join(target, path);
        mkdirSync(dirname(dest), { recursive: true });
        packageDirectory(dirname(dest));
        copyFileSync(join(source, path), dest, constants.COPYFILE_EXCL);
    }
    return writeProductManifest(target, inputs);
}

/** Seal a private staging tree exactly once, before the builder publishes it. */
export function writeProductManifest(directory, inputs) {
    const target = packageDirectory(directory);
    const inside = parent => {
        const path = relative(parent, target);
        return path !== '' && !isAbsolute(path) && path !== '..' && !path.startsWith('..' + sep);
    };
    assertCandidate(inside(join(sourceRoot, 'artifacts')) || (!inside(sourceRoot) && inside(realpathSync.native(tmpdir()))),
        'use a private staging directory under artifacts or external TEMP');
    const path = join(target, manifestName);
    assertCandidate(!lstatSync(path, { throwIfNoEntry: false }), 'candidate manifest already exists');
    const actual = collectPayload(target);
    checkInventory(inputs?.files, actual);
    try { verifyWebView2Payload(sourceRoot); }
    catch (error) { throw failure('PRODUCT_PACKAGE_IDENTITY', 'provisioned fixed WebView2 required: ' + error.message); }
    const bytes = candidateBytes(target, actual, inputs);
    writeFileSync(path, bytes, { flag: 'wx', flush: true });
    return verifyProductManifest(target, sha256(bytes), inputs);
}
