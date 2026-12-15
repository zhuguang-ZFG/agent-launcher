import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { copyFileSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, realpathSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, sep } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { partialOfflineExecutors } from '../../../scripts/lib/package-offline.mjs';

const root = fileURLToPath(new URL('../../../', import.meta.url));
const [[key, execute]] = partialOfflineExecutors;
const hash = bytes => createHash('sha256').update(bytes).digest('hex');

// Real CLI, test Node and an inert bundle marker. No installer or model.
function component(t, prefix = '') {
    const directory = mkdtempSync(join(realpathSync.native(tmpdir()), '离线 CLI '));
    t.after(() => rmSync(directory, { recursive: true, force: true, maxRetries: 3 }));
    function put(name, bytes) {
        const path = join(directory, name);
        mkdirSync(dirname(path), { recursive: true });
        writeFileSync(path, bytes);
    }
    const version = '1.3.7';
    put('package.json', JSON.stringify({ name: 'embit', type: 'module', version }));
    put('dist/bundle/cli.js', 'throw new Error("unexpected runtime call")');
    put('embit.cmd', '@echo off\r\n"%~dp0runtime\\node.exe" "%~dp0app\\bin\\embit.mjs" %*\r\n');
    put('app/bin/embit.mjs', prefix + '\n' + readFileSync(join(root, 'apps/cli/bin/embit.mjs'), 'utf8').replace(/^#!.*/, ''));
    const src = join(root, 'apps/cli/src');
    for (const name of readdirSync(src, { recursive: true })) {
        if (statSync(join(src, name)).isFile()) put(join('app/src', name), readFileSync(join(src, name)));
    }
    mkdirSync(join(directory, 'runtime'));
    copyFileSync(process.execPath, join(directory, 'runtime/node.exe'));
    const files = readdirSync(directory, { recursive: true }).filter(name => statSync(join(directory, name)).isFile())
        .map(name => ({ path: name.split(sep).join('/'), sha256: hash(readFileSync(join(directory, name))) }));
    const manifest = JSON.stringify({ schemaVersion: 1, phase: 'product', version, files });
    put('package-manifest.json', manifest);
    return { directory, digest: hash(manifest) };
}

test('AP22.02 cmd entry exposes offline Chinese help and setup diagnostics without initializing a data root', t => {
    assert.equal(key, 'pre-publication/services-S16/S16/AP22.02/json-status-cancellation-and-stable-exit-codes');
    const candidate = component(t);
    const evidence = execute(candidate, root);
    assert.equal(evidence.packageManifestDigest, candidate.digest);
    assert.equal(evidence.scope, 'cmd-offline-cli-only');
    assert.deepEqual(evidence.calls.map(call => call.exitCode), [0, 0, 4, 2, 0]);
    for (const call of evidence.calls) {
        assert.match(call.stdoutSha256, /^[a-f0-9]{64}$/);
        assert.match(call.stderrSha256, /^[a-f0-9]{64}$/);
    }
    assert.doesNotMatch(JSON.stringify(evidence), /数据 根|离线 CLI/);
});

test('AP22.02 rejects an unpinned manifest or changed launcher before invocation', t => {
    const candidate = component(t);
    assert.throws(() => execute({ ...candidate, digest: '0'.repeat(64) }, root), /PRODUCT_PACKAGE_MANIFEST_DIGEST/);
    writeFileSync(join(candidate.directory, 'embit.cmd'), '@exit /b 0\r\n');
    assert.throws(() => execute(candidate, root), /PRODUCT_PACKAGE_PAYLOAD/);
});

test('AP22.02 rejects CLI progress noise and swallowed missing-input exit codes', t => {
    const noisy = component(t, 'if (process.argv.includes("--json")) console.log("{}");');
    assert.throws(() => execute(noisy, root), /single JSON document for setup/);
    const swallowed = component(t, 'if (process.argv.includes("--probe")) process.exit(0);');
    assert.throws(() => execute(swallowed, root), /missing-input exited 0/);
});

test('AP22.02 rejects implicit data creation during version checks', t => {
    const candidate = component(t, 'import { mkdirSync } from "node:fs"; mkdirSync(process.env.EMBIT_CLI_STATE_DIR);');
    assert.throws(() => execute(candidate, root), /version wrote state/);
});
