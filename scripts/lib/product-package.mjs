import { createHash } from 'node:crypto';
import { lstatSync, readdirSync, readFileSync, realpathSync } from 'node:fs';
import { isAbsolute, join, posix, resolve } from 'node:path';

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
    if (value.endsWith('/') || value === manifestName) return false;
    if (posix.normalize(value) !== value) return false;
    return value.split('/').every((segment) => segment !== '' && segment !== '.' && segment !== '..');
}

function hasSourceManifest(directory) {
    const stats = lstatSync(join(directory, sourceManifestName), { throwIfNoEntry: false });
    return Boolean(stats?.isFile());
}

function collectPayload(directory) {
    const files = new Map();
    const visit = (absolute, prefix) => {
        for (const entry of readdirSync(absolute, { withFileTypes: true })) {
            const local = join(absolute, entry.name);
            const name = prefix + entry.name;
            const stats = lstatSync(local);
            if (stats.isSymbolicLink()) throw failure('PRODUCT_PACKAGE_LINK', `linked path is not allowed: ${name}`);
            if (stats.isDirectory()) {
                visit(local, `${name}/`);
                continue;
            }
            if (!stats.isFile()) throw failure('PRODUCT_PACKAGE_ENTRY', `non-regular entry: ${name}`);
            files.set(name, sha256(readFileSync(local)));
        }
    };
    visit(directory, '');
    return files;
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
    if (typeof directory !== 'string' || directory.length === 0) {
        throw failure('PRODUCT_PACKAGE_ARGUMENT', 'an explicit package directory is required');
    }
    assertDigest(expectedManifestDigest, 'PRODUCT_PACKAGE_ARGUMENT', 'an explicit lowercase manifest SHA-256 is required');

    const target = resolve(directory);
    const directoryStat = lstatSync(target, { throwIfNoEntry: false });
    if (!directoryStat?.isDirectory() || directoryStat.isSymbolicLink()) {
        throw failure('PRODUCT_PACKAGE_DIRECTORY', 'package directory must be a physical directory');
    }
    if (!samePath(realpathSync.native(target), target)) {
        throw failure('PRODUCT_PACKAGE_DIRECTORY', 'package directory must not resolve through a link or reparse point');
    }

    const manifestPath = join(target, manifestName);
    const manifestStat = lstatSync(manifestPath, { throwIfNoEntry: false });
    if (!manifestStat) {
        if (hasSourceManifest(target)) {
            throw failure('PRODUCT_PACKAGE_SOURCE_MANIFEST', 'a source manifest is not a product package');
        }
        throw failure('PRODUCT_PACKAGE_MANIFEST_MISSING', `${manifestName} is required`);
    }
    if (manifestStat.isSymbolicLink()) {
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
    if (!Array.isArray(manifest.files) || manifest.files.length === 0) {
        throw failure('PRODUCT_PACKAGE_MANIFEST', 'manifest files must be a non-empty array');
    }

    const listed = new Map();
    for (const file of manifest.files) {
        if (!file || typeof file !== 'object' || Array.isArray(file)) {
            throw failure('PRODUCT_PACKAGE_ENTRY', 'each manifest file entry must be an object');
        }
        if (!safeRelativePath(file.path)) {
            throw failure('PRODUCT_PACKAGE_ENTRY', `unsafe or missing manifest path: ${JSON.stringify(file.path)}`);
        }
        assertDigest(file.sha256, 'PRODUCT_PACKAGE_ENTRY', `manifest sha256 must be lowercase 64-hex for ${file.path}`);
        if (listed.has(file.path)) {
            throw failure('PRODUCT_PACKAGE_ENTRY', `duplicate manifest path: ${file.path}`);
        }
        listed.set(file.path, file.sha256);
    }

    const actual = collectPayload(target);
    actual.delete(manifestName);
    for (const [path, digest] of listed) {
        if (!actual.has(path)) throw failure('PRODUCT_PACKAGE_PAYLOAD', `package payload is missing ${path}`);
        if (actual.get(path) !== digest) throw failure('PRODUCT_PACKAGE_PAYLOAD', `package payload digest differs for ${path}`);
    }
    for (const path of actual.keys()) {
        if (!listed.has(path)) throw failure('PRODUCT_PACKAGE_PAYLOAD', `package payload contains an unlisted file: ${path}`);
    }

    return Object.freeze({
        directory: target,
        manifestPath,
        manifestDigest,
        schemaVersion: 1,
        phase: 'product',
        files: [...listed.keys()].sort(),
    });
}
