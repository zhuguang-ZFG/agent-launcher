import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { lstatSync, readFileSync, realpathSync } from 'node:fs';
import { createRequire, findPackageJSON } from 'node:module';
import { dirname, isAbsolute, join, relative } from 'node:path';
import { pathToFileURL } from 'node:url';

const importFile = file => import(pathToFileURL(file).href);

export async function probePiResources({ root, entry, files, digests, sdk = false }) {
    const physicalRoot = realpathSync.native(root);
    assert.ok(isAbsolute(root) && root === physicalRoot, 'Pi probe root must be a physical directory');
    assert.ok(Array.isArray(files), 'Pi probe requires a moved file manifest');
    const fileDigests = new Map(files.map(({ path, sha256 }) => [path, sha256]));
    assert.equal(fileDigests.size, files.length, 'Pi probe file manifest contains duplicate paths');

    function verifyFile(file, pinnedDigest) {
        const path = relative(physicalRoot, file).replaceAll('\\', '/');
        assert.ok(isAbsolute(file) && path && !isAbsolute(path) && path !== '..' && !path.startsWith('../'),
            `Pi probe resolved outside the moved closure: ${file}`);
        assert.ok(lstatSync(file, { throwIfNoEntry: false })?.isFile() && realpathSync.native(file) === file,
            `Pi probe resource is missing or linked: ${path}`);
        const sha256 = createHash('sha256').update(readFileSync(file)).digest('hex');
        assert.equal(sha256, fileDigests.get(path), `Pi probe file digest mismatch: ${path}`);
        if (pinnedDigest !== undefined) assert.equal(sha256, pinnedDigest, `Pi probe pinned digest mismatch: ${path}`);
        return { path, sha256 };
    }

    verifyFile(entry);
    const codemodePackage = '@earendil-works/pi-codemode';
    const codemodeManifest = findPackageJSON(codemodePackage, pathToFileURL(entry));
    assert.ok(codemodeManifest, 'Pi codemode package is missing');
    verifyFile(codemodeManifest);
    const codemodeMetadata = JSON.parse(readFileSync(codemodeManifest, 'utf8'));
    assert.equal(codemodeMetadata.name, codemodePackage);
    assert.equal(codemodeMetadata.exports?.['.']?.import, './dist/index.js');
    const codemodeEntry = join(dirname(codemodeManifest), 'dist', 'index.js');
    const codemodeDist = dirname(codemodeEntry);
    verifyFile(codemodeEntry);
    verifyFile(join(codemodeDist, 'runtime', 'host.js'));
    const wasmLoader = join(codemodeDist, 'wasm.js');
    verifyFile(wasmLoader);
    const wasmPath = createRequire(wasmLoader).resolve('quickjs-wasi/quickjs.wasm');
    assert.match(digests.quickjsWasmSha256, /^[a-f0-9]{64}$/);
    const quickjs = verifyFile(wasmPath, digests.quickjsWasmSha256);
    const worker = verifyFile(join(codemodeDist, 'runtime', 'worker.js'));

    const requireFromEntry = createRequire(entry);
    const tuiEntry = requireFromEntry.resolve('@earendil-works/pi-tui');
    verifyFile(tuiEntry);
    const tuiDist = dirname(tuiEntry);
    const nativeLoader = join(tuiDist, 'native-platform.js');
    verifyFile(nativeLoader);
    const candidatesFile = join(tuiDist, 'native-module-path.js');
    verifyFile(candidatesFile);
    assert.equal(process.platform, 'win32');
    assert.equal(process.arch, 'x64');
    const nativeSubpath = join('native', 'win32', 'prebuilds', 'win32-x64', 'win32-platform.node');
    const nativePath = join(tuiDist, '..', nativeSubpath);
    const { getNativeModuleCandidates } = await importFile(candidatesFile);
    assert.equal(getNativeModuleCandidates(nativeSubpath)[0], nativePath);
    assert.match(digests.tuiWin32X64Sha256, /^[a-f0-9]{64}$/);
    const native = verifyFile(nativePath, digests.tuiWin32X64Sha256);
    let runtimeOptions = {};
    let photon;
    const { CodemodeSandbox, loadQuickJSWasm } = await importFile(codemodeEntry);
    if (sdk) {
        const photonLoader = join(dirname(entry), 'utils', 'photon.js');
        verifyFile(photonLoader);
        const requireFromPhoton = createRequire(photonLoader);
        const photonEntry = requireFromPhoton.resolve('@silvia-odwyer/photon-node');
        verifyFile(photonEntry);
        const photonWasm = 'photon_rs_bg.wasm';
        photon = verifyFile(join(dirname(photonEntry), photonWasm));
        const { loadPhoton } = await importFile(photonLoader);
        const photonModule = await loadPhoton();
        assert.ok(photonModule, `Pi Photon could not load ${photonWasm}`);
        assert.equal(photonModule.default, requireFromPhoton.cache[photonEntry]?.exports);
        const pixels = new Uint8Array([24, 68, 114, 255]);
        const image = new photonModule.PhotonImage(pixels, 1, 1);
        try {
            assert.equal(image.get_width(), 1);
            assert.equal(image.get_height(), 1);
            assert.deepEqual(image.get_raw_pixels(), pixels);
        } finally {
            image.free();
        }

        const configFile = join(dirname(entry), 'config.js');
        verifyFile(configFile);
        const { getQuickJSWasmPath, getCodemodeWorkerSpecifier } = await importFile(configFile);
        assert.equal(getQuickJSWasmPath(), wasmPath, 'SDK and Pi codemode resolved different QuickJS resources');
        const workerUrl = getCodemodeWorkerSpecifier();
        assert.equal(workerUrl, undefined, 'The unbundled SDK must select the Pi codemode worker');
        const api = await importFile(entry);
        assert.equal(typeof api.createAgentSession, 'function');
        assert.equal(typeof api.SessionManager, 'function');
        runtimeOptions = { wasm: loadQuickJSWasm(wasmPath), workerUrl };
    }

    let toolCalls = 0;
    let workerExit;
    let canStartWorker = true;
    const sandbox = new CodemodeSandbox({
        ...runtimeOptions,
        timeoutMs: 3_000,
        memoryLimitBytes: 16 * 1024 * 1024,
        acquireWorker() {
            assert.ok(canStartWorker, 'Pi codemode execution has already settled');
            canStartWorker = false;
        },
        onWorkerStarted(exited) {
            assert.equal(workerExit, undefined, 'Expected exactly one Pi codemode worker');
            workerExit = exited;
        },
        tools: [{
            name: 'double',
            execute(value) {
                assert.equal(value, 21);
                toolCalls++;
                return value * 2;
            },
        }],
    });
    let result;
    try {
        result = await sandbox.execute('const input = 3 * 7; return await tools.double(input)');
    } finally {
        canStartWorker = false;
        await sandbox.close();
        if (workerExit) {
            let timer;
            try {
                await Promise.race([workerExit, new Promise((resolve, reject) => {
                    timer = setTimeout(() => reject(new Error('Pi codemode worker did not exit')), 2_000);
                })]);
            } finally {
                clearTimeout(timer);
            }
        }
    }
    assert.ok(result.ok, `Pi codemode worker failed: ${result.error?.message}`);
    assert.equal(result.value, 42);
    assert.equal(toolCalls, 1);
    assert.deepEqual(result.calls.map(({ name, status }) => ({ name, status })), [{ name: 'double', status: 'ok' }]);
    assert.ok(workerExit, 'Pi codemode did not report a worker start');

    const { getNativePlatformHelper } = await importFile(nativeLoader);
    const nativeHelper = getNativePlatformHelper();
    assert.equal(typeof nativeHelper?.getText, 'function', 'Pi TUI loader did not load the moved win32-platform.node');
    assert.equal(typeof nativeHelper.getImage, 'function');
    assert.equal(nativeHelper, requireFromEntry.cache[nativePath]?.exports,
        'Pi TUI loader selected a different win32-platform.node');
    return { quickjs, worker, native, photon, value: result.value, toolCalls, workerExited: true };
}
