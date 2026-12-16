import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { createHash, randomUUID } from 'node:crypto';
import { readFileSync, realpathSync } from 'node:fs';
import { isAbsolute, join, relative, sep } from 'node:path';
import { verifyProductLayout } from './product-package.mjs';

const json = file => JSON.parse(readFileSync(file, 'utf8'));
const sha256 = file => createHash('sha256').update(readFileSync(file)).digest('hex');

// The probe attaches a single live session before opening the desktop. After
// closing the window it queries that same session, then disposes the writer.
export function readDesktopEvidence(product, evidence) {
    const file = join(evidence, 'report.json');
    const report = json(file);
    const work = join(evidence, 'work');
    const { directory, manifestDigest, files } = product;
    assert.equal(report.passed, true);
    assert.equal(report.candidate, directory);
    assert.equal(report.work, work);
    assert.deepEqual(report.before, { sha256: manifestDigest, verifiedFiles: files.length });
    assert.deepEqual(report.after, report.before);
    assert.deepEqual(report.runs.map(run => [run.label, run.exitCode]), [['sdk', 0], ['compile', 0], ['probe', 0]]);
    const { probe } = report;
    const { desktop } = probe;
    assert.equal(probe.cli, join(directory, 'runtime/AgentLauncher.Host.exe'));
    assert.equal(probe.hostDigest, sha256(join(directory, 'runtime/AgentLauncher.Host.dll')));
    assert.equal(desktop.executable, join(directory, 'embit-desktop.exe'));
    assert.equal(report.desktopHash, sha256(desktop.executable));
    assert.equal(desktop.dataFolder, join(work, 'webview'));
    assert.equal(desktop.isolatedWebview, true);
    assert.equal(desktop.status, 'Host 已认证 · 1 个会话');
    assert.equal(desktop.button, '刷新 Host 状态');
    assert.equal(desktop.printWindow, true);
    assert.equal(desktop.model?.dialog, true);
    assert.equal(desktop.model?.saved, true);
    assert.equal(desktop.model?.closed, true);
    assert.equal(desktop.model?.provider, 'embit');
    assert.equal(desktop.model?.model, 'probe-model');
    assert.match(desktop.model?.baseUrl ?? '', /^http:\/\/127\.0\.0\.1:\d+\/v1$/u);
    assert.equal(desktop.model?.placeholder, '$EMBIT_MODEL_API_KEY');
    assert.equal(desktop.model?.credentialFilePresent, true);
    assert.equal(desktop.model?.secretInFiles, false);
    assert.equal(desktop.model?.sessionFilesInAgentDir, 0);
    assert.equal(desktop.connectionTest?.ok, true);
    assert.match(desktop.connectionTest?.text ?? '', /probe-ok/u);
    assert.equal(desktop.connectionTest?.authorizationMatched, true);
    assert.equal(desktop.connectionTest?.requestCount, 1);
    assert.equal(typeof desktop.connectionTest?.elapsedMs, 'number');
    assert.equal(report.modelServer?.requestCount, 1);
    assert.equal(report.modelServer?.authorizationMatched, true);
    assert.equal(report.modelServer?.sawSecretInBody, false);
    assert.equal(desktop.closeRequested, true);
    assert.ok(!desktop.forced && desktop.exited && desktop.exitCode === 0, 'Desktop did not close normally');
    assert.match(probe.ownerHashBefore, /^[a-f0-9]{64}$/u);
    assert.equal(probe.ownerHashAfter, probe.ownerHashBefore, 'Desktop changed the owner');
    assert.ok(probe.attachCreated && probe.session && probe.listCount === 1 && probe.state === 'idle', 'CLI session not preserved');
    assert.equal(probe.writerExited, true);
    const screenshot = join(work, 'desktop.png');
    assert.equal(report.screenshotSha256, sha256(screenshot), 'Desktop screenshot changed');
    return { scope: 'isolated-same-SID-owner-desktop-close-and-CLI-session-survival', packageManifestDigest: manifestDigest,
        report: file, reportSha256: sha256(file), screenshot, screenshotSha256: report.screenshotSha256,
        desktopSha256: report.desktopHash, verifiedFiles: files.length, probe };
}

function execute({ directory, digest }, root) {
    const product = verifyProductLayout(directory, digest);
    const pin = json(join(root, 'runtime/dotnet-host.json'));
    const artifacts = realpathSync.native(join(root, 'artifacts'));
    const sdk = join(artifacts, 'toolchains', 'dotnet-' + pin.sdkVersion);
    assert.equal(sha256(join(sdk, 'dotnet.exe')), pin.executableSha256, 'Desktop probe requires the pinned SDK');
    const rel = relative(realpathSync.native(product.directory), artifacts);
    assert.ok(isAbsolute(rel) || rel === '..' || rel.startsWith('..' + sep), 'Desktop evidence must be outside the package');
    const evidence = join(artifacts, 'desktop-' + randomUUID().slice(0, 18));
    const runner = join(root, 'tests/AgentLauncher.Host.Tests/desktop-probe/run.mjs');
    // Load the runner only for a live desktop check, keeping inventory reads independent.
    const { runDesktopProbe } = createRequire(import.meta.url)(runner);
    try {
        const result = runDesktopProbe({ candidate: product.directory, manifestSha256: digest, sdkDirectory: sdk,
            evidenceDirectory: evidence });
        assert.deepEqual(result, { passed: true, report: join(evidence, 'report.json'), verifiedFiles: product.files.length });
        verifyProductLayout(product.directory, digest);
        return readDesktopEvidence(product, evidence);
    } catch (cause) {
        const error = new Error('Desktop UIA probe failed', { cause });
        error.evidence = { directory: evidence, packageManifestDigest: digest };
        throw error;
    }
}

// Tray, ConPTY, reconnect, root shutdown and multiple roots remain unverified.
export const partialDesktopExecutors = [
    ['pre-publication/desktop/F12/AP12.04/desktop-terminal-and-exit', execute],
];
