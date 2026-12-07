import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { copyFileSync, createReadStream, mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { isAbsolute, join, relative } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { resolveBuiltPiSdk } from '../../../scripts/lib/pi-source.mjs';

const repo = fileURLToPath(new URL('../../../', import.meta.url));
const probe = fileURLToPath(new URL('./electron-probe/', import.meta.url));
const tools = JSON.parse(readFileSync(join(repo, 'runtime/dependencies.json'), 'utf8'));

function input(name: string): string {
    const path = process.env[name];
    assert.ok(path && isAbsolute(path), `${name} must identify an absolute prepared path`);
    return realpathSync.native(path);
}

function outsideRepo(path: string) {
    const rel = relative(realpathSync.native(repo), realpathSync.native(path));
    return rel === '..' || rel.startsWith('..\\') || rel.startsWith('../') || isAbsolute(rel);
}

const mode = process.env.CHIPDECK_F03_PROBE_MODE;
assert.ok(mode === 'host' || mode === 'sdk', 'Select host diagnostics or full SDK compatibility explicitly');

test(`AP20.02 ${mode} compatibility uses a moved, isolated probe with pinned runtimes`, async (t) => {
    const electron = input('CHIPDECK_F03_ELECTRON_EXE');
    const node = input('CHIPDECK_F03_NODE_EXE');
    const hostResources = mode === 'host' ? {
        wasm: input('CHIPDECK_F03_QUICKJS_WASM'),
        native: input('CHIPDECK_F03_TUI_NATIVE'),
    } : undefined;
    const pinnedInputs = [
        [node, tools.node.executableSha256], [electron, tools.electron.executableSha256],
    ];
    if (hostResources) {
        pinnedInputs.push([hostResources.wasm, tools.probeResources.quickjsWasmSha256],
            [hostResources.native, tools.probeResources.tuiWin32X64Sha256]);
    }
    for (const [path, expected] of pinnedInputs) {
        const hash = createHash('sha256');
        for await (const chunk of createReadStream(path)) hash.update(chunk);
        assert.equal(hash.digest('hex'), expected, `Probe input digest mismatch: ${path}`);
    }
    const sdkRoot = mode === 'sdk' ? input('CHIPDECK_F03_MOVED_PI_ROOT') : undefined;
    if (sdkRoot) assert.ok(outsideRepo(sdkRoot), 'SDK probe must run against a moved closure, not the source tree');
    const sdkEntry = sdkRoot ? fileURLToPath(resolveBuiltPiSdk(sdkRoot, 'node_modules/@earendil-works/pi-coding-agent')) : undefined;
    const sdkFiles = sdkRoot ? JSON.parse(readFileSync(input('CHIPDECK_F03_MOVED_PI_FILES'), 'utf8')) : undefined;
    assert.ok(outsideRepo(tmpdir()), 'Probe profile must not be inside the repository');
    const root = mkdtempSync(join(tmpdir(), 'AgentLauncher-tests-F03-'));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    const app = join(root, '芯舟 probe');
    const profile = join(root, 'profile');
    mkdirSync(app);
    mkdirSync(profile);
    for (const file of ['main.cjs', 'preload.cjs', 'index.html']) copyFileSync(join(probe, file), join(app, file));
    if (hostResources) {
        copyFileSync(hostResources.native, join(app, 'win32-platform.node'));
        copyFileSync(hostResources.wasm, join(app, 'quickjs.wasm'));
    } else {
        copyFileSync(join(probe, '..', 'sdk-resource-probe.mjs'), join(app, 'sdk-resource-probe.mjs'));
    }
    const config = join(root, 'probe.json');
    writeFileSync(config, JSON.stringify({ mode, profile, node, electron, sdkEntry, sdkRoot, sdkFiles, digests: tools.probeResources,
        nodeVersion: tools.node.version, electronVersion: tools.electron.version, embeddedNode: tools.electron.embeddedNodeCandidate }));
    const env: NodeJS.ProcessEnv = {
        SystemRoot: process.env.SystemRoot,
        WINDIR: process.env.WINDIR,
        TEMP: profile,
        TMP: profile,
        HOME: profile,
        USERPROFILE: profile,
        APPDATA: profile,
        LOCALAPPDATA: profile,
        PI_CODING_AGENT_DIR: join(profile, 'pi'),
        PATH: '',
    };
    const result = spawnSync(electron, [join(app, 'main.cjs'), config], {
        cwd: root, windowsHide: true, env, encoding: 'utf8', timeout: 20_000, maxBuffer: 32_768,
    });
    assert.equal(result.status, 0, result.error?.message ?? result.stderr);
    const observed = JSON.parse(result.stdout);
    const { sdkResources, ...observedRuntimes } = observed;
    assert.deepEqual(observedRuntimes, {
        scope: mode, electron: tools.electron.version, executable: electron,
        embeddedNode: tools.electron.embeddedNodeCandidate, independent: { node: tools.node.version, arch: 'x64', executable: node },
        roundTrip: '芯舟-π', native: true, wasm: true, sdkEntry: sdkEntry ?? null,
    });
    if (sdkRoot) {
        assert.equal(sdkResources.value, 42);
        assert.equal(sdkResources.toolCalls, 1);
        assert.equal(sdkResources.workerExited, true);
        for (const name of ['quickjs', 'worker', 'native', 'photon']) {
            const resource = sdkResources[name];
            const file = sdkFiles.find(({ path }: { path: string }) => path === resource.path);
            assert.deepEqual(resource, file, `Unexpected SDK probe resource: ${name}`);
        }
    } else {
        assert.equal(sdkResources, null);
    }
    if (process.env.CHIPDECK_F03_PROBE_EVIDENCE) {
        writeFileSync(process.env.CHIPDECK_F03_PROBE_EVIDENCE, JSON.stringify(observed, null, 2) + '\n', { flag: 'wx' });
    }
});
