import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { mkdirSync, mkdtempSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { partialDesktopExecutors, readDesktopEvidence } from '../../../scripts/lib/package-desktop.mjs';

// Run directly with <candidate> <manifest-sha256> on an interactive Windows desktop.
if (import.meta.main && process.argv.length > 2) {
    test('F12 AP12.04 live isolated owner and packaged desktop close', t => {
        const [, , directory, digest] = process.argv;
        const [, execute] = partialDesktopExecutors[0];
        const result = execute({ directory, digest }, fileURLToPath(new URL('../../../', import.meta.url)));
        t.diagnostic(result.report);
        assert.equal(result.packageManifestDigest, digest);
    });
}

function temporary(t) {
    const path = mkdtempSync(join(realpathSync.native(tmpdir()), 'Embit desktop '));
    t.after(() => rmSync(path, { recursive: true, force: true, maxRetries: 3 }));
    return path;
}

test('F12 AP12.04 refuses a mismatched product digest before starting UIA', t => {
    const directory = temporary(t);
    writeFileSync(join(directory, 'package-manifest.json'), '{}');
    assert.deepEqual(partialDesktopExecutors.map(([key]) => key), [
        'pre-publication/desktop/F12/AP12.04/desktop-terminal-and-exit',
    ]);
    const [, execute] = partialDesktopExecutors[0];
    assert.throws(() => execute({ directory, digest: '0'.repeat(64) }, directory), /PRODUCT_PACKAGE_MANIFEST_DIGEST/);
});

// Synthetic receipts test the reader only. The executor always runs the real UIA probe.
test('F12 AP12.04 rejects stale evidence, a forced close, changed owner and lost CLI session', t => {
    const root = temporary(t), directory = join(root, 'candidate'), work = join(root, 'work');
    mkdirSync(join(directory, 'runtime'), { recursive: true });
    mkdirSync(work);
    function fixture(file, content) {
        writeFileSync(file, content);
        return createHash('sha256').update(content).digest('hex');
    }
    const executable = join(directory, 'embit-desktop.exe');
    const desktopHash = fixture(executable, 'desktop');
    const hostDigest = fixture(join(directory, 'runtime/AgentLauncher.Host.dll'), 'host');
    const screenshotSha256 = fixture(join(work, 'desktop.png'), 'screenshot');
    const product = { directory, manifestDigest: '1'.repeat(64), files: ['embit-desktop.exe', 'runtime/AgentLauncher.Host.dll'] };
    const before = { sha256: product.manifestDigest, verifiedFiles: product.files.length };
    const owner = '2'.repeat(64);
    const report = { passed: true, candidate: directory, work, before, after: { ...before }, desktopHash, screenshotSha256,
        modelServer: { requestCount: 1, authorizationMatched: true, sawSecretInBody: false },
        runs: ['sdk', 'compile', 'probe'].map(label => ({ label, exitCode: 0 })),
        probe: { cli: join(directory, 'runtime/AgentLauncher.Host.exe'), hostDigest, ownerHashBefore: owner, ownerHashAfter: owner,
            attachCreated: true, session: 'session', listCount: 1, state: 'idle', writerExited: true,
            desktop: { executable, dataFolder: join(work, 'webview'), isolatedWebview: true, status: 'Host 已认证 · 1 个会话',
                button: '刷新 Host 状态', printWindow: true, closeRequested: true, exited: true, exitCode: 0,
                model: { dialog: true, saved: true, closed: true, provider: 'embit', model: 'probe-model',
                    baseUrl: 'http://127.0.0.1:53873/v1', placeholder: '$EMBIT_MODEL_API_KEY',
                    credentialFilePresent: true, secretInFiles: false, sessionFilesInAgentDir: 0 },
                connectionTest: { ok: true, text: '连接成功：「probe-ok」（12 毫秒）', elapsedMs: 12, feedback: null,
                    authorizationMatched: true, requestCount: 1 } } } };
    function read(value) {
        writeFileSync(join(root, 'report.json'), JSON.stringify(value));
        return readDesktopEvidence(product, root);
    }
    assert.equal(read(report).screenshotSha256, screenshotSha256);
    for (const change of [
        r => r.after.sha256 = '3'.repeat(64),
        r => r.probe.desktop.executable = join(root, 'other.exe'),
        r => r.probe.desktop.forced = true,
        r => r.probe.ownerHashAfter = '4'.repeat(64),
        r => r.probe.listCount = 0,
        r => r.probe.writerExited = false,
        r => r.probe.desktop.model = undefined,
        r => r.probe.desktop.model.secretInFiles = true,
        r => r.probe.desktop.model.sessionFilesInAgentDir = 1,
        r => r.probe.desktop.model.placeholder = 'sk-plaintext',
        r => r.probe.desktop.model.baseUrl = 'https://api.example.com/v1',
        r => r.probe.desktop.connectionTest.ok = false,
        r => r.probe.desktop.connectionTest.requestCount = 2,
        r => r.modelServer.authorizationMatched = false,
        r => r.modelServer.sawSecretInBody = true,
    ]) {
        const changed = structuredClone(report);
        change(changed);
        assert.throws(() => read(changed), assert.AssertionError);
    }
    writeFileSync(join(work, 'desktop.png'), 'changed');
    assert.throws(() => read(report), /Desktop screenshot changed/);
});
