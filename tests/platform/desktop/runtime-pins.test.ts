import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { linkSync, lstatSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, symlinkSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test, type TestContext } from 'node:test';
import { fileURLToPath } from 'node:url';
import { evaluateWebView2, verifyWebView2Payload, WEBVIEW2_PIN_PATH } from '../../../scripts/lib/platform-desktop-pins.mjs';
import { desktopFrontendDist } from '../../../scripts/lib/platform-build.mjs';

const repository = fileURLToPath(new URL('../../../', import.meta.url));

function readJson(path: string): any {
    return JSON.parse(readFileSync(join(repository, path), 'utf8'));
}

function fixture(t: TestContext): string {
    const root = mkdtempSync(join(realpathSync.native(tmpdir()), 'AgentLauncher-tests-webview2-pin-'));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    mkdirSync(join(root, 'runtime'), { recursive: true });
    return root;
}

function writePin(root: string, runtime: Record<string, unknown>): void {
    writeFileSync(join(root, WEBVIEW2_PIN_PATH), JSON.stringify({
        schemaVersion: 1,
        directory: 'apps/desktop/resources/webview2-fixed',
        runtime,
    }));
}

function payloadFixture(t: TestContext) {
    const root = fixture(t);
    const directory = join(root, 'apps/desktop/resources/webview2-fixed');
    mkdirSync(join(directory, 'locales'), { recursive: true });
    const digest = (text: string) => createHash('sha256').update(text).digest('hex');
    const files = ['msedgewebview2.exe', 'locales/en-US.pak'].map(path => {
        writeFileSync(join(directory, path), path);
        return { path, sha256: digest(path) };
    });
    const runtime = {
        kind: 'webview2-fixed-version', architecture: 'x64', state: 'unprovisioned', version: '128.0.2739.42', files,
        sha256: digest('locales/en-US.pak:' + files[1].sha256 + '\nmsedgewebview2.exe:' + files[0].sha256 + '\n'),
    };
    writePin(root, runtime);
    return { root, directory, runtime };
}

test('F13 verifies the local WebView2 tree without modifying clean checkout declarations', t => {
    const { root, runtime } = payloadFixture(t);
    const pin = readFileSync(join(root, WEBVIEW2_PIN_PATH));
    assert.deepEqual(verifyWebView2Payload(root), { ...runtime, state: 'provisioned' });
    assert.deepEqual(readFileSync(join(root, WEBVIEW2_PIN_PATH)), pin);
    assert.equal(evaluateWebView2(root).state, 'blocked');
    writePin(root, { ...runtime, state: 'provisioned' });
    assert.equal(verifyWebView2Payload(root).state, 'provisioned');
});

test('F13 rejects extra, modified, missing or linked WebView2 content', t => {
    const { root, directory } = payloadFixture(t);
    const extra = join(directory, 'locales/extra.pak');
    writeFileSync(extra, 'extra');
    assert.throws(() => verifyWebView2Payload(root), /unexpected file/);
    rmSync(extra);
    const file = join(directory, 'locales/en-US.pak');
    const alias = join(root, 'alias.pak');
    linkSync(file, alias);
    assert.throws(() => verifyWebView2Payload(root), /link/);
    rmSync(alias);
    writeFileSync(file, 'tampered');
    assert.throws(() => verifyWebView2Payload(root), /file digest mismatch/);
    rmSync(file);
    assert.throws(() => verifyWebView2Payload(root), /file missing/);
    symlinkSync(join(root, 'runtime'), join(directory, 'linked'), 'junction');
    assert.throws(() => verifyWebView2Payload(root), /link/);
});

test('F13 rejects linked roots and linked WebView2 pins', t => {
    const { root } = payloadFixture(t);
    const alias = join(fixture(t), 'alias');
    symlinkSync(root, alias, 'junction');
    assert.throws(() => verifyWebView2Payload(alias), /link/);
    linkSync(join(root, WEBVIEW2_PIN_PATH), join(root, 'alias.json'));
    assert.throws(() => verifyWebView2Payload(root), /link/);
});

test('F13 rejects drift in the WebView2 inventory and invalid pin metadata', t => {
    const { root, runtime } = payloadFixture(t);
    for (const invalid of [
        { architecture: 'arm64' }, { version: 'unknown' }, { state: 'unknown' }, { files: [] },
        { files: [...runtime.files, runtime.files[0]] },
        { files: [...runtime.files, { ...runtime.files[0], path: 'MSEDGEWEBVIEW2.EXE' }] },
        { files: [{ ...runtime.files[0], path: '../elsewhere' }] },
        { sha256: '0'.repeat(64) },
    ]) {
        writePin(root, { ...runtime, ...invalid });
        assert.throws(() => verifyWebView2Payload(root), /WebView2/);
    }
});

test('F12 node sidecar pin stays single-sourced across the build inputs', () => {
    const dependencies = readJson('runtime/dependencies.json');
    const manifest = readJson('package.json');
    const product = readJson('runtime/product.json');
    assert.equal(dependencies.node.version, '24.14.0');
    assert.equal(manifest.engines.node, dependencies.node.version);
    assert.equal(manifest.packageManager, `npm@${dependencies.npm.version}`);
    assert.equal(dependencies.testRunner.nodeVersion, dependencies.node.version);
    assert.match(dependencies.node.sha256, /^[a-f0-9]{64}$/);
    assert.match(dependencies.node.executableSha256, /^[a-f0-9]{64}$/);
    const script = readFileSync(join(repository, 'scripts/build-cli.ps1'), 'utf8');
    assert.match(script, /runtime\/dependencies\.json/i);
    assert.match(script, /\$deps\.node\.executableSha256/);
    assert.doesNotMatch(script, /[a-f0-9]{64}/, 'build script must not duplicate the pinned digest');
    assert.equal(product.version, manifest.version);
    const tauri = readJson('apps/desktop/src-tauri/tauri.conf.json');
    assert.equal(tauri.identifier, product.applicationId);
    assert.equal(tauri.version, product.version);
    const nodeExe = join(repository, 'artifacts/cli-preview/embit/runtime/node.exe');
    if (lstatSync(nodeExe, { throwIfNoEntry: false })?.isFile()) {
        assert.equal(createHash('sha256').update(readFileSync(nodeExe)).digest('hex'), dependencies.node.executableSha256);
    }
});

test('F12 portable desktop embeds a local frontend directory without a Windows drive URL', t => {
    const root = fixture(t);
    const tauri = join(root, 'apps/desktop/src-tauri');
    const front = join(root, 'artifacts/候选 包/desktop-dist');
    mkdirSync(front, { recursive: true });
    assert.throws(() => desktopFrontendDist(tauri, front));
    writeFileSync(join(front, 'index.html'), '<main>Embit</main>');
    assert.equal(desktopFrontendDist(tauri, front), '../../../artifacts/候选 包/desktop-dist');
    assert.equal(join(tauri, desktopFrontendDist(tauri, front)), front);
});

test('F12 fixed WebView2 runtime is declared and fail-closed until provisioned', () => {
    const tauri = readJson('apps/desktop/src-tauri/tauri.conf.json');
    assert.deepEqual(tauri.bundle.windows.webviewInstallMode, { type: 'fixedRuntime', path: '../resources/webview2-fixed' });
    const pin = readJson(WEBVIEW2_PIN_PATH);
    assert.equal(pin.schemaVersion, 1);
    assert.equal(pin.directory, 'apps/desktop/resources/webview2-fixed');
    assert.equal(pin.runtime.architecture, 'x64');
    const observed = evaluateWebView2(repository);
    if (pin.runtime.state === 'provisioned') {
        assert.equal(observed.state, 'ready');
    } else {
        assert.equal(observed.state, 'blocked');
        assert.match(observed.reason, /not provisioned/);
    }
});

test('F12 fixed WebView2 pin admits matching payload bytes and rejects tampering', (t) => {
    const root = fixture(t);
    const payload = Buffer.from('fixed webview2 payload');
    const digest = createHash('sha256').update(payload).digest('hex');
    const runtime = {
        kind: 'webview2-fixed-version', architecture: 'x64', state: 'provisioned',
        version: '128.0.2739.42', sha256: digest,
        files: [{ path: 'EmbeddedBrowserWebView.dll', sha256: digest }],
    };
    writePin(root, runtime);
    const directory = join(root, 'apps/desktop/resources/webview2-fixed');
    mkdirSync(directory, { recursive: true });
    writeFileSync(join(directory, 'EmbeddedBrowserWebView.dll'), payload);
    assert.equal(evaluateWebView2(root).state, 'ready');
    writeFileSync(join(directory, 'EmbeddedBrowserWebView.dll'), Buffer.from('tampered'));
    const tampered = evaluateWebView2(root);
    assert.equal(tampered.state, 'invalid');
    assert.match(tampered.reason, /digest mismatch/);
    rmSync(join(directory, 'EmbeddedBrowserWebView.dll'));
    const missing = evaluateWebView2(root);
    assert.equal(missing.state, 'invalid');
    assert.match(missing.reason, /file missing/);
    writePin(root, { ...runtime, version: 'not-a-version' });
    assert.equal(evaluateWebView2(root).state, 'invalid');
});
