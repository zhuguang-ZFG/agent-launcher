import assert from 'node:assert/strict';
import { copyFileSync, mkdirSync, mkdtempSync, readdirSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { backupExecutors, probeBackup } from '../../../scripts/lib/package-backup.mjs';
import { buildWorkspaceRuntime } from '../../../scripts/lib/workspace-runtime.mjs';

const root = fileURLToPath(new URL('../../../', import.meta.url));

function temporary(t) {
    const path = mkdtempSync(join(realpathSync.native(tmpdir()), 'Embit 备份 '));
    t.after(() => rmSync(path, { recursive: true, force: true, maxRetries: 3 }));
    return path;
}

function copyTree(source, destination) {
    mkdirSync(destination, { recursive: true });
    for (const entry of readdirSync(source, { withFileTypes: true })) {
        const from = join(source, entry.name), to = join(destination, entry.name);
        if (entry.isDirectory()) copyTree(from, to);
        else if (entry.isFile()) copyFileSync(from, to);
        else assert.fail('Unexpected link in component');
    }
}

function component(t) {
    const directory = temporary(t);
    const runtime = join(directory, 'runtime');
    mkdirSync(runtime);
    writeFileSync(join(directory, 'package.json'), JSON.stringify({ name: 'embit', type: 'module', version: '1.0.0' }));
    copyFileSync(process.execPath, join(runtime, 'node.exe'));
    copyTree(join(root, 'vendor/pi/packages/coding-agent/dist/bundle'), join(directory, 'dist/bundle'));
    buildWorkspaceRuntime({ sourceRoot: root, targetDirectory: join(runtime, 'workspace-runtime') });
    return directory;
}

test('F10 AP13.05 rejects a substituted package before runtime startup', t => {
    const directory = temporary(t);
    writeFileSync(join(directory, 'package-manifest.json'), '{}');
    assert.deepEqual(backupExecutors.map(([key]) => key),
        ['pre-publication/data-lifecycle/F10/AP13.05/consistent-backup-and-restore']);
    const [[, execute]] = backupExecutors;
    assert.throws(() => execute({ directory, digest: '0'.repeat(64) }, root), /PRODUCT_PACKAGE_MANIFEST_DIGEST/);
    assert.throws(() => probeBackup(directory), /Packaged backup failed/);
});

test('F10 AP13.05 packaged writers restore a single checkpoint after interruptions without reviving authority', t => {
    const directory = component(t);
    const evidence = probeBackup(directory);
    assert.deepEqual(evidence.writers, ['content', 'operation-journal', 'pi-session', 'session-events', 'workspace-store']);
    assert.equal(evidence.backup.state, 'committed');
    assert.equal(evidence.restore.state, 'activated');
    assert.equal(evidence.restore.backupId, evidence.backup.backupId);
    assert.equal(evidence.restore.quarantined.approvals, 1);
    assert.equal(evidence.restore.replayedSessions, 1);
    assert.notEqual(evidence.restore.restoreGeneration, evidence.sourceGeneration);
    assert.deepEqual(evidence.restoreFaults, ['after-target-create', 'after-store-write', 'after-event-replay',
        'after-mapping', 'before-root-registration']);
    for (const digest of [evidence.backup.completeManifestHash, evidence.transcriptSha256, evidence.attachmentSha256,
        evidence.backup.planHash, evidence.restore.planHash]) assert.match(digest, /^[a-f0-9]{64}$/u);
    assert.ok(!JSON.stringify(evidence).includes(directory));

    const checkpoint = join(directory, 'runtime/workspace-runtime/packages/agent-runtime/src/checkpoint.ts');
    writeFileSync(checkpoint, 'export function createWorkbenchCheckpointRegistry() { throw new Error("missing writer"); }');
    assert.throws(() => probeBackup(directory), /Packaged backup failed/);
});
