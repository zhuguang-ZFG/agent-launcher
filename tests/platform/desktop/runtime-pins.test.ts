import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { existsSync, lstatSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test, type TestContext } from 'node:test';
import { fileURLToPath } from 'node:url';
import { evaluateWebView2, WEBVIEW2_PIN_PATH } from '../../../scripts/lib/platform-desktop-pins.mjs';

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

test('F12 fixed WebView2 runtime is declared and fail-closed until provisioned', () => {
    const tauri = readJson('apps/desktop/src-tauri/tauri.conf.json');
    assert.deepEqual(tauri.bundle.windows.webviewInstallMode, { type: 'fixedRuntime', path: '../resources/webview2-fixed' });
    const pin = readJson(WEBVIEW2_PIN_PATH);
    assert.equal(pin.schemaVersion, 1);
    assert.equal(pin.directory, 'apps/desktop/resources/webview2-fixed');
    assert.equal(pin.runtime.architecture, 'x64');
    const observed = evaluateWebView2(repository);
    if (pin.runtime.state === 'provisioned') {
        // The 258-file payload is not in version control: a clean checkout has no
        // runtime directory and must fail closed as invalid, while a provisioned
        // working tree (payload present) must evaluate ready.
        if (existsSync(join(repository, pin.directory))) {
            assert.equal(observed.state, 'ready');
        } else {
            assert.equal(observed.state, 'invalid');
            assert.match(observed.reason, /runtime directory missing/);
        }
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
