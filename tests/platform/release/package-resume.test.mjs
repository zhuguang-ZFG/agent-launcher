import assert from 'node:assert/strict';
import { copyFileSync, mkdirSync, mkdtempSync, readdirSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { probeResume, resumeExecutors } from '../../../scripts/lib/package-resume.mjs';
import { buildWorkspaceRuntime } from '../../../scripts/lib/workspace-runtime.mjs';

const root = fileURLToPath(new URL('../../../', import.meta.url));

function temporary(t) {
    const path = mkdtempSync(join(realpathSync.native(tmpdir()), 'Embit 恢复 '));
    t.after(() => rmSync(path, { recursive: true, force: true, maxRetries: 3 }));
    return path;
}

test('F07 AP13.04 rejects an unbound manifest and missing bundled Node', t => {
    const directory = temporary(t);
    writeFileSync(join(directory, 'package-manifest.json'), '{}');
    assert.deepEqual(resumeExecutors.map(([key]) => key), ['pre-publication/sessions/F07/AP13.04/local-resume']);
    assert.throws(() => resumeExecutors[0][1]({ directory, digest: '0'.repeat(64) }, root), /PRODUCT_PACKAGE_MANIFEST_DIGEST/);
    assert.throws(() => probeResume(directory), /Packaged resume failed/);
});

test('F07 AP13.04 fresh prompt succeeds after truncated Pi stream and restart preserves both receipts without replay', t => {
    const directory = temporary(t);
    const runtime = join(directory, 'runtime');
    mkdirSync(runtime);
    copyFileSync(process.execPath, join(runtime, 'node.exe'));
    writeFileSync(join(directory, 'package.json'), JSON.stringify({ name: 'embit', type: 'module' }));
    buildWorkspaceRuntime({ sourceRoot: root, targetDirectory: join(runtime, 'workspace-runtime') });
    const bundle = join(root, 'vendor/pi/packages/coding-agent/dist/bundle');
    const target = join(directory, 'dist/bundle');
    mkdirSync(join(target, 'chunks'), { recursive: true });
    copyFileSync(join(bundle, 'index.js'), join(target, 'index.js'));
    for (const name of readdirSync(join(bundle, 'chunks'))) {
        copyFileSync(join(bundle, 'chunks', name), join(target, 'chunks', name));
    }
    const evidence = probeResume(directory);
    assert.equal(evidence.osLockSleepTested, false);
    assert.equal(evidence.error, 'ProviderInterrupted');
    assert.equal(evidence.phase, 'interrupted');
    assert.equal(evidence.approvalState, 'expired');
    assert.equal(evidence.modelRequests, 3);
    assert.equal(evidence.freshState, 'succeeded');
    assert.equal(evidence.freshSessionId, evidence.failedSessionId);
    assert.notEqual(evidence.freshOperationId, evidence.failedOperationId);
    assert.equal(evidence.recoveryDispatches, 0);
    assert.notEqual(evidence.failedOperationId, evidence.operationId);
    assert.equal(evidence.before.cursor.streamId, evidence.after.cursor.streamId);
    assert.ok(evidence.before.cursor.sequence < evidence.after.cursor.sequence);
    assert.ok(evidence.before.admissionEpoch < evidence.after.admissionEpoch);

    // Only the temporary component loses its recovery implementation.
    writeFileSync(join(runtime, 'workspace-runtime/packages/workspace-service/src/lifecycle/recovery.ts'),
        'export function recoverSessions() { return []; }');
    assert.throws(() => probeResume(directory), /Packaged resume failed .* at reopen/);
});
