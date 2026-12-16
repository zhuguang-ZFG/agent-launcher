import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { constants, copyFileSync, cpSync, lstatSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, isAbsolute, join, relative, resolve, sep } from 'node:path';
import { isDeepStrictEqual } from 'node:util';
import { fileURLToPath } from 'node:url';
import { executeSourceEvidence } from './package-source.mjs';
import { verifyPiSource, resolveBuiltPiSdk } from './pi-source.mjs';
import { physicalFiles, testCounts, verifyProductSource } from './platform-build.mjs';
import { verifyProductLayout } from './product-package.mjs';

const json = path => JSON.parse(readFileSync(path));
const digest = path => createHash('sha256').update(readFileSync(path)).digest('hex');

function check(condition, detail) {
    if (!condition) throw new Error('F03 ' + detail);
}

function prepared(name) {
    const path = process.env['EMBIT_F03_' + name] ?? process.env['CHIPDECK_F03_' + name];
    check(path && isAbsolute(path) && lstatSync(path, { throwIfNoEntry: false })?.isDirectory() &&
        realpathSync.native(path) === resolve(path), name + ' must be an absolute physical preparation directory');
    return path;
}

function run(program, args, cwd, env, label) {
    const child = spawnSync(program, args, { cwd, env, encoding: 'utf8', windowsHide: true,
        timeout: 600_000, maxBuffer: 4 * 1024 * 1024 });
    check(!child.error && child.status === 0, label + ' failed (' + (child.error?.code ?? child.status) + ')');
    return child.stdout;
}

function isolated(candidate, root, probe) {
    const product = verifyProductLayout(candidate.directory, candidate.digest);
    const { sourceManifestDigest } = json(product.manifestPath);
    const source = verifyProductSource(candidate.sourceDirectory ?? join(product.directory + '.evidence', 'source'), sourceManifestDigest);
    const temp = realpathSync.native(tmpdir());
    for (const parent of [root, product.directory, source.directory]) {
        const rel = relative(realpathSync.native(parent), temp);
        check(isAbsolute(rel) || rel === '..' || rel.startsWith('..' + sep), 'TEMP must be outside the checkout and both payloads');
    }
    const work = mkdtempSync(join(temp, 'F03-'));
    const env = { SystemRoot: process.env.SystemRoot, WINDIR: process.env.WINDIR, PATH: '',
        HOME: work, USERPROFILE: work, TEMP: work, TMP: work, APPDATA: work, LOCALAPPDATA: work,
        PI_CODING_AGENT_DIR: join(work, 'config'), PI_OFFLINE: '1', PI_SKIP_VERSION_CHECK: '1' };
    try {
        const node = join(product.directory, 'runtime/node.exe');
        const result = probe({ work, env, node, root: resolve(root), source, archives: prepared('TOOL_ARCHIVES') });
        return { packageManifestDigest: candidate.digest, sourceManifestDigest, ...result };
    } finally {
        rmSync(work, { recursive: true, force: true, maxRetries: 3 });
    }
}

function rebuild({ work, env, node, root, source, archives }) {
    const output = join(work, 'source');
    const cache = join(work, 'cache');
    cpSync(join(prepared('NPM_CACHE'), '_cacache'), join(cache, '_cacache'), { recursive: true });
    run(node, [join(root, 'scripts/lib/platform-build.mjs'), 'source', output], work,
        { ...env, EMBIT_F03_TOOL_ARCHIVES: archives, EMBIT_F03_NPM_CACHE: cache }, 'offline source rebuild');
    const rebuilt = verifyProductSource(output, source.digest);
    const report = json(join(output + '.evidence', 'build-steps.json'));
    const steps = ['install-offline', 'check-model-data', 'build-offline', 'sdk-compatibility'];
    check(report.state === 'passed' && report.phase === 'complete' && steps.every(name =>
        report.steps.some(step => step.name === name && step.state === 'passed' && step.exitCode === 0)),
        'offline build evidence incomplete');
    return { rebuiltManifestDigest: rebuilt.digest, files: rebuilt.manifest.files.length,
        catalogLockSha256: rebuilt.manifest.pi.catalogLockSha256, steps };
}

export function verifySdkReceipt(actual, entry, frozen, files, counts) {
    const { executable, independent, sdkEntry, ...observed } = actual;
    const { sdkEntry: original, tests, independentNode, ...expected } = frozen;
    check(original === 'sdk/node_modules/@earendil-works/pi-coding-agent/dist/index.js' && entry === sdkEntry &&
        independent.node === independentNode && independent.arch === 'x64' && observed.scope === 'sdk' &&
        observed.native === true && observed.wasm === true && observed.roundTrip === '芯舟-π' &&
        counts.total > 0 && counts.total === counts.passed && isDeepStrictEqual(tests, counts) &&
        isDeepStrictEqual(expected, observed), 'relocated SDK did not reproduce the pinned compatibility result');
    const resources = observed.sdkResources;
    check(resources?.workerExited === true && resources.value === 42 && resources.toolCalls === 1 &&
        ['native', 'quickjs', 'worker', 'photon'].every(key => files.some(file => isDeepStrictEqual(file, resources[key]))),
        'SDK resource or tool callback mismatch');
    return { sdkEntry: original, tests: counts, independentNode, ...observed };
}

function relocate({ work, node, env, root, source, archives }) {
    const tools = json(join(root, 'runtime/dependencies.json'));
    const archive = join(archives, 'electron-win-x64.zip');
    check(lstatSync(archive).isFile() && digest(archive) === tools.electron.sha256, 'Electron archive mismatch');
    const electron = join(work, 'electron');
    mkdirSync(electron);
    run(join(env.SystemRoot, 'System32/tar.exe'), ['-xf', archive, '-C', electron], work, env, 'extract Electron');
    const moved = join(work, '移动 SDK');
    const files = source.manifest.files.filter(file => file.path.startsWith('sdk/'))
        .map(file => ({ path: file.path.slice(4), sha256: file.sha256 }));
    for (const { path } of files) {
        const target = join(moved, path);
        mkdirSync(dirname(target), { recursive: true });
        copyFileSync(join(source.directory, 'sdk', path), target, constants.COPYFILE_EXCL);
    }
    check(isDeepStrictEqual(physicalFiles(moved), files), 'relocated SDK payload mismatch');
    const entry = fileURLToPath(resolveBuiltPiSdk(moved, 'node_modules/@earendil-works/pi-coding-agent'));
    const inventory = join(work, 'sdk-files.json');
    const receipt = join(work, 'probe.json');
    writeFileSync(inventory, JSON.stringify(files), { flag: 'wx' });
    const tap = run(node, ['--test', '--test-reporter=tap', join(root, 'tests/platform/runtime/runtime-compatibility.test.ts')],
        work, { ...env, CHIPDECK_F03_PROBE_MODE: 'sdk', CHIPDECK_F03_NODE_EXE: node,
            CHIPDECK_F03_ELECTRON_EXE: join(electron, 'electron.exe'), CHIPDECK_F03_MOVED_PI_ROOT: moved,
            CHIPDECK_F03_MOVED_PI_FILES: inventory, CHIPDECK_F03_PROBE_EVIDENCE: receipt }, 'relocated SDK compatibility');
    return verifySdkReceipt(json(receipt), entry, json(join(source.directory, 'sdk-compatibility.json')), files, testCounts(tap));
}

function notices(candidate, root) {
    const result = executeSourceEvidence(candidate, root);
    const { pin, piRoot } = verifyPiSource(root);
    const notice = readFileSync(join(candidate.directory, 'NOTICE'), 'utf8');
    const copyright = readFileSync(join(piRoot, 'LICENSE'), 'utf8').split(/\r?\n/u).find(line => line.startsWith('Copyright '));
    check(copyright && notice.includes(copyright) && notice.includes('Pi ' + pin.tag) &&
        notice.includes(pin.license) && result.licenses['PI-LICENSE.txt'] === pin.source.licenseSha256,
        'missing pinned Pi attribution or notice');
    return { ...result, piCommit: pin.commit, sourceFiles: pin.source.fileCount, treeSha256: pin.source.treeSha256,
        license: pin.license, copyright };
}

export const sourceExecutors = [
    ['pre-publication/source/F03/AP20.01/frozen-inputs-and-offline-rebuild', (candidate, root) => isolated(candidate, root, rebuild)],
    ['pre-publication/source/F03/AP20.02/movable-source-sdk-and-compatibility-probe', (candidate, root) => isolated(candidate, root, relocate)],
    ['pre-publication/source/F03/AP20.04/pinned-source-and-notices', notices],
];
