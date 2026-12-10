import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { createReadStream, cpSync, existsSync, lstatSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, realpathSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { basename, delimiter, dirname, isAbsolute, join, posix, relative, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { preparePiModelData } from '../prepare-pi-model-data.mjs';
import { resolveBuiltPiSdk } from './pi-source.mjs';

const root = realpathSync.native(fileURLToPath(new URL('../../', import.meta.url)));
const sdk = '@earendil-works/pi-coding-agent';
const catalogLock = join(root, 'runtime/pi-model-data.lock.json');
const json = (path) => JSON.parse(readFileSync(path, 'utf8'));
const writeJson = (path, value) => writeFileSync(path, JSON.stringify(value, null, 2) + '\n', { flag: 'wx' });
const slash = (path) => path.replaceAll('\\', '/');
const inside = (parent, child) => {
    const path = slash(relative(parent, child));
    return !isAbsolute(path) && path !== '..' && !path.startsWith('../');
};
const sha256 = (path) => createHash('sha256').update(readFileSync(path)).digest('hex');

async function streamDigest(path) {
    const hash = createHash('sha256');
    for await (const chunk of createReadStream(path)) hash.update(chunk);
    return hash.digest('hex');
}

export function testCounts(tap) {
    const counts = {};
    for (const [field, label] of [['total', 'tests'], ['passed', 'pass'], ['failed', 'fail'],
        ['cancelled', 'cancelled'], ['skipped', 'skipped'], ['todo', 'todo']]) {
        const rows = [...tap.matchAll(new RegExp(`^# ${label} (\\d+)\\r?$`, 'gm'))];
        if (rows.length !== 1) throw new Error(`Incomplete test summary: ${label}`);
        counts[field] = Number(rows[0][1]);
    }
    if (!Number.isSafeInteger(counts.total) || counts.total === 0 ||
        counts.total !== counts.passed + counts.failed + counts.cancelled + counts.skipped + counts.todo) {
        throw new Error('Test summary has zero or inconsistent case counts');
    }
    return counts;
}

export function proposedOutput(path) {
    const absolute = resolve(path);
    const base = inside(root, absolute) ? join(root, 'artifacts') : realpathSync.native(tmpdir());
    if (!inside(base, absolute) || absolute === base || lstatSync(absolute, { throwIfNoEntry: false })) {
        throw new Error('Use a new output directory under artifacts/ or the external TEMP');
    }
    let parent = dirname(absolute);
    while (!lstatSync(parent, { throwIfNoEntry: false })) parent = dirname(parent);
    if (!lstatSync(parent).isDirectory() || realpathSync.native(parent) !== parent) {
        throw new Error('Output ancestor is not a physical directory');
    }
    return absolute;
}

function pathInput(name) {
    const path = process.env[name] ?? process.env[name.replace(/^EMBIT_/, 'CHIPDECK_')];
    if (!path || !isAbsolute(path) || realpathSync.native(path) !== resolve(path)) {
        throw new Error(`${name} must identify an absolute physical preparation directory`);
    }
    return path;
}

function commandRunner(evidenceDirectory) {
    const report = { schemaVersion: 1, state: 'running', phase: 'preparation', error: null, steps: [] };
    const save = () => writeFileSync(join(evidenceDirectory, 'build-steps.json'), JSON.stringify(report, null, 2) + '\n');
    save();
    const run = (name, executable, argv, options) => {
        if (!/^[a-z0-9-]+$/.test(name) || report.steps.some(step => step.name === name)) throw new Error('Invalid or duplicate build step');
        const stdoutPath = name === 'sdk-compatibility' ? `${name}.tap` : `${name}.stdout.log`;
        const stderrPath = `${name}.stderr.log`;
        const step = { name, state: 'running', exitCode: null, stdoutPath, stderrPath, error: null };
        report.steps.push(step);
        save();
        const child = spawnSync(executable, argv, { windowsHide: true, timeout: 300_000, maxBuffer: 4 * 1024 * 1024, encoding: 'utf8', ...options });
        writeFileSync(join(evidenceDirectory, stdoutPath), child.stdout ?? '', { flag: 'wx' });
        writeFileSync(join(evidenceDirectory, stderrPath), child.stderr ?? '', { flag: 'wx' });
        step.exitCode = child.status;
        step.error = child.error?.message ?? (child.status === 0 ? null : `Process exited ${child.status}`);
        step.state = step.error ? 'failed' : 'passed';
        save();
        if (child.stderr) process.stderr.write(child.stderr);
        if (step.state !== 'passed') {
            if (child.stdout) process.stderr.write(child.stdout);
            throw new Error(`${name} failed: ${step.error}`);
        }
        return child.stdout;
    };
    run.phase = (phase) => { report.phase = phase; save(); };
    run.finish = (error = null) => { report.state = error ? 'failed' : 'passed'; report.error = error; save(); };
    return run;
}

// Node 24.14.0's native recursive cp aborts this Windows host when publishing
// the complete relocated closure. Explicit regular-file copies also reject links.
export function copyPhysicalTree(source, target, excluded = null) {
    const stat = lstatSync(source);
    if (source === excluded) return;
    if (stat.isDirectory()) {
        mkdirSync(target, { recursive: true });
        if (realpathSync.native(target) !== resolve(target)) throw new Error('Copy target is linked');
        for (const name of readdirSync(source)) copyPhysicalTree(join(source, name), join(target, name), excluded);
    } else if (stat.isFile()) {
        mkdirSync(dirname(target), { recursive: true });
        writeFileSync(target, readFileSync(source), { flag: 'wx', mode: stat.mode });
    } else {
        throw new Error('Source closure contains a linked or non-regular entry');
    }
}

function dependencyLocation(lock, pi, owner, name) {
    if (!/^(?:@[a-z0-9._-]+\/)?[a-z0-9._-]+$/i.test(name)) throw new Error(`Invalid locked dependency name: ${name}`);
    for (let parent = owner; ; parent = posix.dirname(parent) === '.' ? '' : posix.dirname(parent)) {
        if (posix.basename(parent) !== 'node_modules') {
            const key = posix.join(parent, 'node_modules', name);
            if (lock[key] && existsSync(join(pi, key, 'package.json'))) return key;
        }
        if (parent === '') return undefined;
    }
}

function runtimePlan(pi) {
    const lock = json(join(pi, 'package-lock.json')).packages;
    const targets = new Map();
    const workspaceTargets = new Map(Object.entries(lock).filter(([, entry]) => entry.link).map(([key, entry]) => [entry.resolved, key]));
    const locate = (key) => {
        for (const [source, target] of workspaceTargets) {
            if (key.startsWith(`${source}/node_modules/`)) return target + key.slice(source.length);
        }
        return key;
    };
    function visit(key) {
        const descriptor = lock[key];
        const source = descriptor.link ? descriptor.resolved : key;
        const target = locate(key);
        const previous = targets.get(target);
        if (previous) {
            if (previous.source !== source) throw new Error(`Runtime packages conflict at ${target}`);
            return;
        }
        const metadata = json(join(pi, source, 'package.json'));
        if (metadata.version !== lock[source]?.version || !inside(pi, realpathSync.native(join(pi, source)))) {
            throw new Error(`Installed package does not match Pi lock: ${key}`);
        }
        targets.set(target, { source, target, workspace: Boolean(descriptor.link), name: metadata.name,
            version: metadata.version, license: metadata.license ?? null, integrity: descriptor.integrity ?? null });
        const dependencies = { ...metadata.peerDependencies, ...metadata.dependencies, ...metadata.optionalDependencies };
        for (const name of Object.keys(dependencies)) {
            const next = dependencyLocation(lock, pi, source, name);
            if (next) visit(next);
            else if (!Object.hasOwn(metadata.optionalDependencies ?? {}, name) && !metadata.peerDependenciesMeta?.[name]?.optional) {
                throw new Error(`Locked runtime dependency missing: ${metadata.name} → ${name}`);
            }
        }
    }
    visit(`node_modules/${sdk}`);
    return [...targets.values()];
}

function materializeRuntime(pi, output, packed, node, npm, tar, env, run) {
    const plan = runtimePlan(pi);
    mkdirSync(packed);
    for (const entry of plan) {
        const source = join(pi, entry.source);
        const target = join(output, entry.target);
        if (entry.workspace) {
            const stepName = entry.name.replace(/[^a-z0-9-]/g, '-');
            const [pack] = JSON.parse(run(`pack-${stepName}`, node, [npm, 'pack', '--ignore-scripts', '--offline', '--json', '--pack-destination', packed], { cwd: source, env }));
            if (pack.name !== entry.name || pack.version !== entry.version || basename(pack.filename) !== pack.filename) {
                throw new Error(`Unexpected packed Pi workspace: ${entry.name}`);
            }
            mkdirSync(target, { recursive: true });
            run(`unpack-${stepName}`, tar, ['-xf', join(packed, pack.filename), '-C', target, '--strip-components', '1'], { env });
            entry.integrity = pack.integrity;
        } else {
            const nested = join(source, 'node_modules');
            copyPhysicalTree(source, target, nested);
        }
    }
    return plan;
}

export function physicalFiles(directory) {
    const files = [];
    function visit(path, prefix) {
        for (const entry of readdirSync(path, { withFileTypes: true })) {
            const local = join(path, entry.name);
            const name = prefix + entry.name;
            if (entry.isDirectory()) visit(local, `${name}/`);
            else if (entry.isFile()) files.push({ path: name, sha256: sha256(local) });
            else throw new Error(`Package contains a linked or non-regular path: ${name}`);
        }
    }
    visit(directory, '');
    return files.sort((a, b) => a.path < b.path ? -1 : a.path > b.path ? 1 : 0);
}

async function extractTools(tools, input, stage, tar, env, run) {
    for (const [name, archive] of [['node', 'node-win-x64.zip'], ['electron', 'electron-win-x64.zip']]) {
        const file = join(input, archive);
        if (!lstatSync(file, { throwIfNoEntry: false })?.isFile() || await streamDigest(file) !== tools[name].sha256) {
            throw new Error(`Missing or mismatched pinned tool archive: ${archive}`);
        }
        const output = join(stage, name);
        mkdirSync(output);
        run(`extract-${name}`, tar, ['-xf', file, '-C', output], { env });
    }
}

export async function buildSource(outputDirectory, { evidenceDirectory = `${outputDirectory}.evidence` } = {}) {
    if (!lstatSync(catalogLock, { throwIfNoEntry: false })?.isFile()) {
        throw new Error('Source build blocked: licensed runtime/pi-model-data.lock.json is missing; no model data was fetched');
    }
    const out = proposedOutput(outputDirectory);
    const evidence = proposedOutput(evidenceDirectory);
    if (inside(out, evidence) || inside(evidence, out)) throw new Error('Build evidence and payload must use separate directories');
    mkdirSync(evidence, { recursive: true });
    const run = commandRunner(evidence);
    const tools = json(join(root, 'runtime/dependencies.json'));
    if (process.platform !== tools.target.platform || process.arch !== tools.target.arch || process.versions.node !== tools.node.version) {
        throw new Error(`Run the platform build with pinned Windows x64 Node ${tools.node.version}`);
    }
    if (await streamDigest(process.execPath) !== tools.node.executableSha256) throw new Error('Build Node executable does not match the fixed archive');
    const archives = pathInput('EMBIT_F03_TOOL_ARCHIVES');
    const cache = pathInput('EMBIT_F03_NPM_CACHE');
    const system = process.env.SystemRoot;
    const tar = join(system, 'System32/tar.exe');
    const scratch = mkdtempSync(join(realpathSync.native(tmpdir()), 'AgentLauncher-tests-F03-build-'));
    let stagedOutput;
    try {
        const pi = join(scratch, 'pi');
        const generated = await preparePiModelData(root, catalogLock, pi);
        const { piRoot, licenses, outputs, ...catalogIdentity } = generated;
        const configs = ['user.npmrc', 'global.npmrc'].map(name => join(scratch, name));
        for (const config of configs) writeFileSync(config, '', { flag: 'wx' });
        const env = { SystemRoot: system, WINDIR: system, ComSpec: join(system, 'System32/cmd.exe'),
            TEMP: scratch, TMP: scratch, HOME: scratch, USERPROFILE: scratch, APPDATA: scratch, LOCALAPPDATA: scratch,
            PI_CODING_AGENT_DIR: join(scratch, 'pi-config'), npm_config_userconfig: configs[0], npm_config_globalconfig: configs[1],
            npm_config_cache: cache, npm_config_logs_dir: join(evidence, 'npm-logs'),
            npm_config_offline: 'true', npm_config_audit: 'false', npm_config_fund: 'false',
            npm_config_registry: 'https://registry.npmjs.org/', npm_config_ignore_scripts: 'true', PATH: join(system, 'System32') };
        env.PATHEXT = '.COM;.EXE;.BAT;.CMD';
        await extractTools(tools, archives, scratch, tar, env, run);
        const nodeDir = join(scratch, 'node', `node-v${tools.node.version}-win-x64`);
        const node = join(nodeDir, 'node.exe');
        const npm = join(nodeDir, 'node_modules/npm/bin/npm-cli.js');
        const electron = join(scratch, 'electron/electron.exe');
        env.PATH = nodeDir + delimiter + env.PATH;
        if (run('node-version', node, ['--version'], { env }).trim() !== `v${tools.node.version}` || run('npm-version', node, [npm, '--version'], { env }).trim() !== tools.npm.version) {
            throw new Error('Pinned Node or npm version mismatch after extraction');
        }
        for (const [name, args] of [['install-offline', ['ci', '--ignore-scripts', '--offline']],
            ['check-model-data', ['run', 'check:model-data']], ['build-offline', ['run', 'build:offline']]]) {
            process.stdout.write(run(name, node, [npm, ...args], { cwd: pi, env }));
        }
        const runtime = join(scratch, 'sdk');
        run.phase('materialize-runtime');
        const runtimePackages = materializeRuntime(pi, runtime, join(scratch, 'packed'), node, npm, tar, env, run);
        const moved = join(scratch, '芯舟 SDK');
        renameSync(runtime, moved);
        const entry = resolveBuiltPiSdk(moved, `node_modules/${sdk}`);
        const native = join(moved, 'node_modules/@earendil-works/pi-tui/native/win32/prebuilds/win32-x64/win32-platform.node');
        const quickjs = join(moved, 'node_modules/quickjs-wasi/quickjs.wasm');
        for (const path of [native, quickjs, join(moved, 'node_modules/@silvia-odwyer/photon-node/photon_rs_bg.wasm')]) {
            if (!lstatSync(path, { throwIfNoEntry: false })?.isFile()) throw new Error(`Required Pi runtime resource missing: ${basename(path)}`);
        }
        const files = physicalFiles(moved);
        const filesManifest = join(scratch, 'sdk-files.json');
        writeJson(filesManifest, files);
        const probeEvidence = join(scratch, 'sdk-compatibility.json');
        const tap = run('sdk-compatibility', node, ['--test', '--test-reporter=tap', join(root, 'tests/platform/runtime/runtime-compatibility.test.ts')], { cwd: scratch, env: {
            ...env, CHIPDECK_F03_PROBE_MODE: 'sdk', CHIPDECK_F03_ELECTRON_EXE: electron, CHIPDECK_F03_NODE_EXE: node,
            CHIPDECK_F03_MOVED_PI_ROOT: moved, CHIPDECK_F03_MOVED_PI_FILES: filesManifest,
            CHIPDECK_F03_PROBE_EVIDENCE: probeEvidence,
        } });
        process.stdout.write(tap);
        const compatibilityTests = testCounts(tap);
        if (compatibilityTests.passed !== compatibilityTests.total) throw new Error('SDK compatibility did not pass every test');
        const compatibility = json(probeEvidence);
        if (compatibility.scope !== 'sdk' || compatibility.sdkEntry !== fileURLToPath(entry)) throw new Error('SDK probe validated a different runtime');
        for (const execution of [compatibility]) {
            const resources = execution?.sdkResources;
            if (resources?.value !== 42 || resources.toolCalls !== 1 || resources.workerExited !== true) {
                throw new Error('SDK probe did not execute the real Pi worker and tool callback');
            }
            for (const key of ['quickjs', 'worker', 'native', 'photon']) {
                const resource = resources[key];
                if (!resource || !files.some(file => file.path === resource.path && file.sha256 === resource.sha256)) {
                    throw new Error(`SDK probe resource is absent from the relocated closure: ${key}`);
                }
            }
        }
        run.phase('publish-runtime');
        mkdirSync(dirname(out), { recursive: true });
        stagedOutput = mkdtempSync(join(dirname(out), '.source-'));
        copyPhysicalTree(moved, join(stagedOutput, 'sdk'));
        cpSync(join(pi, 'LICENSE'), join(stagedOutput, 'PI-LICENSE.txt'));
        writeJson(join(stagedOutput, 'catalog-provenance.json'), { ...catalogIdentity, licenses, outputs });
        writeJson(join(stagedOutput, 'sbom-input.json'), { runtimePackages, tools });
        writeJson(join(stagedOutput, 'sdk-compatibility.json'), {
            scope: compatibility.scope, electron: compatibility.electron, embeddedNode: compatibility.embeddedNode,
            independentNode: compatibility.independent.node, roundTrip: compatibility.roundTrip,
            native: compatibility.native, wasm: compatibility.wasm, tests: compatibilityTests,
            sdkResources: compatibility.sdkResources,
            sdkEntry: `sdk/${slash(relative(moved, fileURLToPath(entry)))}`,
        });
        const published = physicalFiles(stagedOutput);
        const sdkFiles = published.filter(item => item.path.startsWith('sdk/'));
        if (sdkFiles.length !== files.length || files.some((file, index) =>
            sdkFiles[index].path !== `sdk/${file.path}` || sdkFiles[index].sha256 !== file.sha256)) {
            throw new Error('Relocated source payload changed');
        }
        const manifest = { schemaVersion: 1, phase: 'source', pi: catalogIdentity, files: published,
            sourcePinSha256: sha256(join(root, 'runtime/pi-upstream.json')), patchLedgerSha256: sha256(join(root, 'runtime/PI-PATCHES.md')),
            adapterSha256: sha256(join(root, 'scripts/prepare-pi-model-data.mjs')), dependenciesSha256: sha256(join(root, 'runtime/dependencies.json')),
            workspaceLockSha256: sha256(join(root, 'package-lock.json')), compatibility: { file: 'sdk-compatibility.json', scope: 'sdk' } };
        writeJson(join(stagedOutput, 'source-manifest.json'), manifest);
        if (lstatSync(out, { throwIfNoEntry: false })) throw new Error('Output was created during the build');
        renameSync(stagedOutput, out);
        stagedOutput = undefined;
        run.phase('complete');
        run.finish();
        return { path: join(out, 'source-manifest.json'), sha256: sha256(join(out, 'source-manifest.json')), compatibilityTests };
    } catch (error) {
        run.finish(error.message);
        throw error;
    } finally {
        if (stagedOutput) rmSync(stagedOutput, { recursive: true, force: true });
        rmSync(scratch, { recursive: true, force: true });
    }
}

if (process.argv[1] && pathToFileURL(resolve(process.argv[1])).href === import.meta.url) {
    try {
        const [phase, outputDirectory] = process.argv.slice(2);
        if (!outputDirectory || !['source', 'product'].includes(phase)) throw new Error('Specify source or product and an output directory');
        if (phase === 'product') throw new Error('Product build unavailable: the production Host, runtime, CLI, and desktop closure (F06/F07/F11/F12) is not registered');
        console.log(JSON.stringify(await buildSource(outputDirectory)));
    } catch (error) {
        console.error(error.message);
        process.exitCode = 1;
    }
}
