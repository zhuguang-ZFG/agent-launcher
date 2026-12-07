import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { mkdirSync, mkdtempSync, readFileSync, readdirSync, realpathSync, rmSync, unlinkSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, isAbsolute, join } from 'node:path';
import { test } from 'node:test';
import { probePiResources } from './sdk-resource-probe.mjs';

const piprefix = 'node_modules/@earendil-works';
const entryPath = `${piprefix}/pi-codemode/dist/index.js`;
const resourcePaths = {
    quickjs: 'node_modules/quickjs-wasi/quickjs.wasm',
    worker: `${piprefix}/pi-codemode/dist/runtime/worker.js`,
    native: `${piprefix}/pi-tui/native/win32/prebuilds/win32-x64/win32-platform.node`,
};
const digests = JSON.parse(readFileSync(new URL('../../../runtime/dependencies.json', import.meta.url), 'utf8')).probeResources;

function digest(path: string) {
    return createHash('sha256').update(readFileSync(path)).digest('hex');
}

function closureFiles(root: string, prefix = ''): { path: string; sha256: string }[] {
    return readdirSync(join(root, prefix), { withFileTypes: true }).flatMap(entry => {
        const path = `${prefix}${entry.name}`;
        if (entry.isDirectory()) return closureFiles(root, `${path}/`);
        assert.ok(entry.isFile(), `Expected a physical fixture file at ${path}`);
        return { path, sha256: digest(join(root, path)) };
    });
}

function copyClosure(from: string, to: string, files: { path: string }[]) {
    for (const file of files) {
        const destination = join(to, file.path);
        mkdirSync(dirname(destination), { recursive: true });
        writeFileSync(destination, readFileSync(join(from, file.path)), { flag: 'wx' });
    }
}

test('AP20.02 relocated Pi components execute a tool and reject missing or replaced resources', async (t) => {
    const input = process.env.CHIPDECK_F03_COMPONENT_ROOT;
    assert.ok(input && isAbsolute(input), 'CHIPDECK_F03_COMPONENT_ROOT must identify relocated, compiled Pi codemode and TUI components');
    const relocated = realpathSync.native(input);
    const files = closureFiles(relocated);
    const run = (root: string, manifest = files) => probePiResources({ root, entry: join(root, entryPath), files: manifest, digests });

    await t.test('runs the real QuickJS worker and TUI loader', async () => {
        const result = await run(relocated);
        assert.equal(result.value, 42);
        assert.equal(result.toolCalls, 1);
        assert.equal(result.workerExited, true);
        for (const name of Object.keys(resourcePaths) as (keyof typeof resourcePaths)[]) {
            const path = resourcePaths[name];
            assert.deepEqual(result[name], { path, sha256: digest(join(relocated, path)) });
        }
    });

    for (const [name, path] of Object.entries(resourcePaths)) {
        await t.test(`rejects missing or changed ${name} in a physical copy`, async (scenario) => {
            const scratch = mkdtempSync(join(realpathSync.native(tmpdir()), 'AgentLauncher-tests-F03-resource-'));
            scenario.after(() => rmSync(scratch, { recursive: true, force: true }));
            const moved = join(scratch, '资源 copy');
            copyClosure(relocated, moved, files);
            unlinkSync(join(moved, path));
            await assert.rejects(run(moved), /quickjs\.wasm|worker\.js|win32-platform\.node/i);
            writeFileSync(join(moved, path), 'replaced', { flag: 'wx' });
            await assert.rejects(run(moved), /digest mismatch/i);
        });
    }

    await t.test('rejects a worker that fails despite matching the supplied file manifest', async (scenario) => {
        const scratch = mkdtempSync(join(realpathSync.native(tmpdir()), 'AgentLauncher-tests-F03-worker-'));
        scenario.after(() => rmSync(scratch, { recursive: true, force: true }));
        const moved = join(scratch, 'worker copy');
        copyClosure(relocated, moved, files);
        const worker = join(moved, resourcePaths.worker);
        writeFileSync(worker, 'throw new Error("broken worker fixture");\n');
        const updated = files.map(file => file.path === resourcePaths.worker ? { ...file, sha256: digest(worker) } : file);
        await assert.rejects(run(moved, updated), /broken worker fixture/);
    });
});

const fullSdkInput = process.env.CHIPDECK_F03_FULL_SDK_ROOT;
if (fullSdkInput) {
    test('AP20.02 relocated Pi SDK executes the Photon loader and rejects missing or replaced Photon WASM', async (t) => {
        assert.ok(isAbsolute(fullSdkInput), 'CHIPDECK_F03_FULL_SDK_ROOT must identify the moved full Pi SDK');
        const relocated = realpathSync.native(fullSdkInput);
        const files = closureFiles(relocated);
        const photonPath = 'node_modules/@silvia-odwyer/photon-node/photon_rs_bg.wasm';
        const run = (root: string, manifest = files) => probePiResources({
            root, entry: join(root, piprefix, 'pi-coding-agent/dist/index.js'), files: manifest, digests, sdk: true,
        });
        const result = await run(relocated);
        assert.deepEqual(result.photon, { path: photonPath, sha256: digest(join(relocated, photonPath)) });

        const scratch = mkdtempSync(join(realpathSync.native(tmpdir()), 'AgentLauncher-tests-F03-photon-'));
        t.after(() => rmSync(scratch, { recursive: true, force: true }));
        const moved = join(scratch, '资源 copy');
        copyClosure(relocated, moved, files);
        const wasm = join(moved, photonPath);
        unlinkSync(wasm);
        await assert.rejects(run(moved), /photon_rs_bg\.wasm/);
        writeFileSync(wasm, Buffer.from('0061736d01000000', 'hex'), { flag: 'wx' });
        await assert.rejects(run(moved), /digest mismatch.*photon_rs_bg\.wasm/i);
        const updated = files.map(file => file.path === photonPath ? { ...file, sha256: digest(wasm) } : file);
        await assert.rejects(run(moved, updated), /Pi Photon could not load.*photon_rs_bg\.wasm/);
    });
}
