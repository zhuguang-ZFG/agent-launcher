import { createHash } from 'node:crypto';
import { lstatSync, readFileSync, readdirSync, realpathSync } from 'node:fs';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';

const repository = 'https://github.com/earendil-works/pi';
const commit = 'fb0fe823539f6d04850f6e34748c01f01f212e1f';
const gitTree = '12bd22b80a5e430b42054f55b5cf7885320950fb';
const version = '1.7.0';
const sdkName = '@earendil-works/pi-coding-agent';
const sdkPath = 'packages/coding-agent';
const hashFormat = 'sorted-path-nul-byte-length-nul-sha256-lf-v1';
const treeSha256 = 'f17efb18e66037091e4e1cda8ae736a127c5fd39f1e6c533f3d7c62dfeba9d7c';
const archiveSha256 = 'dcbe37ba092c76132deefa53d5d6fa6d23f3225159a52df73ffbc58163aee35d';
const digestPattern = /^[0-9a-f]{64}$/;
const sha256 = (bytes) => createHash('sha256').update(bytes).digest('hex');

function requireFile(root, path, error) {
    const file = join(root, path);
    if (!lstatSync(file, { throwIfNoEntry: false })?.isFile() || realpathSync.native(file) !== file) {
        throw new Error(`${error}: ${path}`);
    }
    return file;
}

function verifyDigest(bytes, expected, description) {
    if (!digestPattern.test(expected) || sha256(bytes) !== expected) {
        throw new Error(`Pi ${description} digest mismatch`);
    }
}

export function isGeneratedPiDirectory(relativePath) {
    const name = relativePath.slice(relativePath.lastIndexOf('/') + 1);
    return name === 'node_modules' || name === 'dist' || relativePath === 'packages/ai/src/providers/data';
}

function sourcePaths(root, paths, path = '') {
    for (const entry of readdirSync(join(root, path), { withFileTypes: true })) {
        const relative = path + entry.name;
        if (entry.isDirectory()) {
            // The vendored tree is built in place; npm and tsc outputs are not part of the frozen release archive.
            if (isGeneratedPiDirectory(relative)) continue;
            sourcePaths(root, paths, relative + '/');
        } else if (entry.isFile()) paths.push(relative);
        else throw new Error(`Non-regular Pi source entry: ${relative}`);
    }
}

function readSdk(root, directory = sdkPath) {
    const file = requireFile(root, `${directory}/package.json`, 'Missing or linked local Pi SDK manifest');
    const bytes = readFileSync(file);
    const sdk = JSON.parse(bytes.toString('utf8'));
    if (sdk.name !== sdkName || sdk.version !== version || sdk.license !== 'MIT') {
        throw new Error(`Unexpected local Pi SDK package; expected ${sdkName}@${version} under MIT`);
    }
    return { sdk, bytes };
}

export function verifyPiSource(repositoryRoot) {
    const root = realpathSync.native(repositoryRoot);
    const pin = JSON.parse(readFileSync(requireFile(root, 'runtime/pi-upstream.json', 'Missing or linked Pi source pin'), 'utf8'));
    if (pin?.schemaVersion !== 1 || pin.repository !== repository || pin.tag !== `v${version}` ||
        pin.commit !== commit || pin.gitTree !== gitTree || pin.archiveSha256 !== archiveSha256 || pin.license !== 'MIT') {
        throw new Error('Pi source pin does not identify the required official release');
    }
    const source = pin.source;
    if (source?.hashFormat !== hashFormat || source.treeSha256 !== treeSha256 ||
        !Number.isSafeInteger(source.fileCount) || source.fileCount < 1 ||
        pin.sdk?.name !== sdkName || pin.sdk.version !== version) {
        throw new Error('Invalid Pi source integrity manifest');
    }
    const piRoot = join(root, 'vendor', 'pi');
    const license = readFileSync(requireFile(piRoot, 'LICENSE', 'Missing or linked Pi source license'));
    const lock = readFileSync(requireFile(piRoot, 'package-lock.json', 'Missing or linked Pi dependency lock'));
    const { bytes: sdk } = readSdk(piRoot);
    verifyDigest(license, source.licenseSha256, 'source license');
    verifyDigest(lock, source.dependencyLockSha256, 'dependency lock');
    verifyDigest(sdk, pin.sdk.manifestSha256, 'SDK manifest');
    const paths = [];
    sourcePaths(piRoot, paths);
    if (paths.length !== source.fileCount) throw new Error('Pi source file count mismatch');
    const hash = createHash('sha256');
    for (const path of paths.sort()) {
        const bytes = readFileSync(join(piRoot, path));
        hash.update(`${path}\0${bytes.length}\0${sha256(bytes)}\n`);
    }
    if (hash.digest('hex') !== source.treeSha256) throw new Error('Pi source tree digest mismatch');
    return { piRoot, pin };
}

export function resolveBuiltPiSdk(piRoot, packageDirectory = sdkPath) {
    const root = realpathSync.native(piRoot);
    if (packageDirectory !== sdkPath && packageDirectory !== `node_modules/${sdkName}`) {
        throw new Error('Unexpected local Pi SDK directory');
    }
    const { sdk } = readSdk(root, packageDirectory);
    const entry = 'dist/index.js';
    if (sdk.exports?.['.']?.import !== `./${entry}`) throw new Error('Unexpected local Pi SDK import entry');
    return pathToFileURL(requireFile(root, `${packageDirectory}/${entry}`, 'Missing or linked local Pi SDK build'));
}
