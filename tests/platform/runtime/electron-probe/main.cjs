const assert = require('node:assert/strict');
const { execFile } = require('node:child_process');
const { mkdirSync, readFileSync, realpathSync } = require('node:fs');
const { join } = require('node:path');
const { pathToFileURL } = require('node:url');
const { promisify } = require('node:util');
const { app, BrowserWindow, ipcMain } = require('electron');

const config = JSON.parse(readFileSync(process.argv[2], 'utf8'));
const local = (path) => join(__dirname, path);
const page = pathToFileURL(local('index.html')).href;
assert.ok(config.mode === 'host' || config.mode === 'sdk');
assert.equal(typeof config.sdkEntry === 'string', config.mode === 'sdk');
mkdirSync(join(config.profile, 'electron'));
mkdirSync(join(config.profile, 'session'));
app.setPath('userData', join(config.profile, 'electron'));
app.setPath('sessionData', join(config.profile, 'session'));
app.commandLine.appendSwitch('disable-background-networking');

const deadline = setTimeout(() => fail(new Error('Electron compatibility probe timed out')), 15_000);
function fail(error) {
    clearTimeout(deadline);
    process.stderr.write(`${error.stack ?? error}\n`, () => app.exit(1));
}

app.whenReady().then(async () => {
    assert.equal(process.platform, 'win32');
    assert.equal(process.arch, 'x64');
    assert.equal(process.versions.electron, config.electronVersion);
    assert.equal(process.versions.node, config.embeddedNode);
    assert.equal(realpathSync.native(process.execPath), realpathSync.native(config.electron));
    let sdkResources = null;
    if (config.mode === 'sdk') {
        const { probePiResources } = await import(pathToFileURL(local('sdk-resource-probe.mjs')).href);
        sdkResources = await probePiResources({ root: config.sdkRoot, entry: config.sdkEntry, files: config.sdkFiles,
            digests: config.digests, sdk: true });
    } else {
        const native = require(local('win32-platform.node'));
        assert.equal(typeof native.getText, 'function');
        assert.equal(typeof native.getImage, 'function');
        await WebAssembly.compile(readFileSync(local('quickjs.wasm')));
    }
    const child = await promisify(execFile)(config.node, ['-e',
        'process.stdout.write(JSON.stringify({node:process.versions.node, arch:process.arch, executable:process.execPath}))'], {
        cwd: config.profile, windowsHide: true, timeout: 4_000, maxBuffer: 4096,
    });
    const independent = JSON.parse(child.stdout);
    assert.equal(independent.node, config.nodeVersion);
    assert.equal(independent.arch, 'x64');
    assert.equal(realpathSync.native(independent.executable), realpathSync.native(config.node));
    independent.executable = realpathSync.native(independent.executable);

    const window = new BrowserWindow({ show: false, webPreferences: {
        contextIsolation: true, nodeIntegration: false, sandbox: true, preload: local('preload.cjs'),
    } });
    window.webContents.setWindowOpenHandler(() => ({ action: 'deny' }));
    window.webContents.on('will-navigate', (event) => event.preventDefault());
    window.webContents.session.webRequest.onBeforeRequest(({ url }, done) => done({ cancel: url !== page }));
    const ready = new Promise((resolve) => {
        ipcMain.handle('chipdeck:f03:echo', (event, payload) => {
            if (event.sender !== window.webContents || event.senderFrame !== window.webContents.mainFrame ||
                event.senderFrame.url !== page || payload !== '芯舟-π') throw new Error('Unexpected compatibility probe IPC input');
            return payload;
        });
        ipcMain.once('chipdeck:f03:result', (event, payload) => {
            assert.equal(event.sender, window.webContents);
            assert.equal(event.senderFrame, window.webContents.mainFrame);
            assert.equal(payload, '芯舟-π');
            resolve(payload);
        });
    });
    await window.loadFile(local('index.html'));
    const roundTrip = await ready;
    window.destroy();
    clearTimeout(deadline);
    const result = { scope: config.mode, electron: process.versions.electron, executable: process.execPath,
        embeddedNode: process.versions.node, independent, roundTrip, native: true, wasm: true, sdkEntry: config.sdkEntry ?? null, sdkResources };
    process.stdout.write(`${JSON.stringify(result)}\n`, () => app.exit(0));
}).catch(fail);
