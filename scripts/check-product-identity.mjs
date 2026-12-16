import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { readFileSync, realpathSync } from 'node:fs';
import { isAbsolute, join, relative, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url));
const options = process.argv.slice(2);
assert.ok(options.length === 0 || (options.length === 1 && options[0] === '--source-only'), 'Usage: node scripts/check-product-identity.mjs [--source-only]');
const json = path => JSON.parse(readFileSync(join(root, path), 'utf8'));
const product = json('runtime/product.json');
const pkg = json('package.json');
const lock = json('package-lock.json');
const manifest = json(product.brandManifest);
assert.equal(product.schemaVersion, 1);
const version = /^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-((?:0|[1-9]\d*|\d*[A-Za-z-][0-9A-Za-z-]*)(?:\.(?:0|[1-9]\d*|\d*[A-Za-z-][0-9A-Za-z-]*))*))?$/.exec(product.version);
assert.ok(version, 'Product version must be SemVer without build metadata; source identity is recorded separately');
assert.ok(Number.isInteger(product.buildNumber) && product.buildNumber >= 1 && product.buildNumber <= 65535);
const core = version.slice(1, 4).map(Number);
assert.ok(core.every(value => Number.isSafeInteger(value) && value <= 65535), 'Windows version component overflow');
assert.equal(product.windowsFileVersion, [...core, product.buildNumber].join('.'));
const prerelease = version[4];
if (!prerelease) {
    assert.equal(product.channel, 'stable', 'A release version requires the stable channel');
} else {
    assert.ok(['alpha', 'beta', 'rc'].includes(product.channel), 'Invalid prerelease channel');
    if (/^[0-9]+$/.test(prerelease)) {
        // The numeric installer-compatible suffix carries the build number only.
        assert.equal(prerelease, String(product.buildNumber), 'Numeric prerelease must match buildNumber');
    } else {
        assert.equal(product.channel, prerelease.split('.')[0], 'Named prerelease must match the product channel');
    }
}
assert.equal(pkg.version, product.version);
assert.equal(lock.version, product.version);
assert.equal(lock.packages[''].version, product.version);
for (const key of ['productName', 'shortName', 'applicationId', 'cliBinary']) assert.equal(product[key], manifest[key], 'Product/brand mismatch: ' + key);
assert.equal(product.releaseTagPrefix, 'embit-v');

function readAsset(path) {
    assert.equal(isAbsolute(path), false, 'Asset paths must be relative');
    const file = resolve(root, path);
    const physical = realpathSync.native(file);
    const rel = relative(resolve(root), physical);
    assert.ok(rel && !rel.startsWith('..') && !isAbsolute(rel), 'Asset outside repository');
    const bytes = readFileSync(physical);
    return { path, bytes, sha256: createHash('sha256').update(bytes).digest('hex') };
}
const sources = Object.entries(manifest.sources).map(([kind, file]) => {
    const asset = readAsset('docs/assets/chipdeck/' + file);
    assert.match(asset.bytes.toString('utf8'), kind === 'small' ? /<svg\b[^>]*viewBox="0 0 16 16"/ : /<svg\b[^>]*viewBox="0 0 64 64"/);
    assert.equal(asset.sha256, manifest.exports.sourceHashes[asset.path], 'Brand source differs from export manifest: ' + file);
    return { path: asset.path, sha256: asset.sha256 };
});
const wordmarks = Object.entries(manifest.wordmarks).map(([theme, file]) => {
    const asset = readAsset('docs/assets/chipdeck/' + file);
    const content = asset.bytes.toString('utf8');
    assert.match(asset.bytes.toString('utf8'), /<svg\b[^>]*viewBox="0 0 360 72"/);
    assert.match(content, /<title\b[^>]*>Embit<\/title>/);
    assert.doesNotMatch(content, /芯舟|ChipArk/);
    assert.match(content, /嵌入式开发 Agent 工作台/);
    assert.equal(asset.sha256, manifest.exports.sourceHashes[asset.path], 'Wordmark differs from export manifest: ' + file);
    return { theme, path: asset.path, sha256: asset.sha256 };
});
assert.deepEqual(wordmarks.map(wordmark => wordmark.theme).sort(), ['dark', 'light'], 'Expected light and dark wordmarks');
const exports = [];
if (!options.length) {
    const files = [manifest.exports.windowsIcon.path,
        ...manifest.exports.appPng.sizes.map(size => manifest.exports.appPng.pattern.replace('{size}', size)),
        ...manifest.exports.trayPng.patterns.flatMap(pattern => manifest.exports.trayPng.sizes.map(size => pattern.replace('{size}', size)))];
    assert.equal(new Set(files).size, files.length, 'Duplicate export paths');
    assert.equal(manifest.exports.files.length, files.length, 'Export manifest count mismatch');
    assert.equal(new Set(manifest.exports.files.map(item => item.path)).size, files.length, 'Duplicate manifest entries');
    for (const file of files) {
        const asset = readAsset(manifest.exports.directory + '/' + file);
        assert.ok(asset.bytes.length > 0, 'Empty asset: ' + file);
        const expected = manifest.exports.files.find(item => item.path === file);
        assert.ok(expected, 'Export missing from manifest: ' + file);
        assert.equal(asset.sha256, expected.sha256, 'Export hash mismatch: ' + file);
        assert.equal(asset.bytes.length, expected.bytes, 'Export length mismatch: ' + file);
        exports.push({ path: asset.path, sha256: asset.sha256, byteLength: asset.bytes.length });
    }
}
console.log(JSON.stringify({ kind: 'product-identity-check', version: product.version, channel: product.channel,
    windowsFileVersion: product.windowsFileVersion, releaseTag: product.releaseTagPrefix + product.version,
    scope: options.length ? 'source-only' : 'source-and-exports', sources, exports,
    applicationOrInstallerVerified: false }, null, 2));
