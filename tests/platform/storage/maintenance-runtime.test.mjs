import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { after, before, test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { canonicalize } from '../../../packages/contracts/src/index.ts';
import { BackupService, capturePathIdentity, sha256 } from '../../../packages/workspace-service/src/backup/manifest.ts';
import { CheckpointRegistry, OperationJournalCheckpointWriter, WorkspaceStoreCheckpointWriter } from '../../../packages/workspace-service/src/backup/checkpoint.ts';
import { WorkspaceStore } from '../../../packages/workspace-service/src/store.ts';

const root = fileURLToPath(new URL('../../../', import.meta.url));
const sandbox = mkdtempSync(join(realpathSync.native(tmpdir()), 'embit-maintenance-'));
const service = join(sandbox, 'independent');
const entry = join(service, 'data-lifecycle-service.mjs');
const execute = (...args) => spawnSync(process.execPath, args, { cwd: sandbox, encoding: 'utf8', windowsHide: true });
const build = (target, ...args) => execute(join(root, 'scripts/build-maintenance-runtime.mjs'), '--target', target, ...args);
const verify = (file, digest) => execute(entry, 'verify-backup', '--manifest', file, '--sha256', digest);
const load = file => JSON.parse(readFileSync(file, 'utf8'));
before(() => {
    const result = build(service);
    assert.equal(result.status, 0, result.stderr);
});
after(() => rmSync(sandbox, { recursive: true, force: true }));

function backup() {
    const directory = mkdtempSync(join(sandbox, 'isolated-'));
    const source = join(directory, 'source');
    mkdirSync(source);
    const rootId = randomUUID();
    const store = WorkspaceStore.create(join(source, 'store.sqlite'), { rootId, restoreGeneration: randomUUID() });
    try {
        const registry = new CheckpointRegistry();
        registry.register(new WorkspaceStoreCheckpointWriter(store));
        registry.register(new OperationJournalCheckpointWriter(store));
        const service = new BackupService({
            sourceRootIdentity: { schemaVersion: 1, rootId, ...capturePathIdentity(source) },
            stateDirectory: join(directory, 'catalog'), registry,
            permission: { permissionEpoch: 1, policyDigest: sha256('policy'), revokedSources: [] },
            credentialRefs: [{ credentialRefId: randomUUID(), provider: 'fixture', principalIdentity: 'private-name',
                secretStoreKind: 'fixture', bindingRevision: 1 }], productVersion: 'fixture', runtimeVersion: process.version,
        });
        const plan = service.preview({ scope: { rootId, selectedDomains: ['workspace', 'credentials'], selectedProjectIds: [],
            sourceInclusion: ['workspace'], externalReferencePolicy: 'reference-only' }, target: { path: join(directory, 'backup') } });
        return service.create({ planId: plan.id, planHash: plan.planHash });
    } finally { store.close(); }
}

test('S13 offline runtime verifies its inventory and refuses overwrite, mismatched commit and destructive requests', () => {
    const index = load(join(service, 'maintenance-runtime.json'));
    assert.deepEqual(index.schemaRange, { min: 1, max: 1 });
    assert.equal(index.files.filter(file => file.path.startsWith('adapters/')).length, 10);
    for (const file of index.files) {
        const bytes = readFileSync(join(service, file.path));
        assert.equal(file.size, bytes.length);
        assert.equal(file.sha256, sha256(bytes));
    }
    assert.notEqual(build(service).status, 0);
    const other = join(sandbox, 'wrong');
    assert.notEqual(build(other, '--source-commit', '0'.repeat(40)).status, 0);
    assert.equal(existsSync(other), false);
    assert.equal(execute(entry, 'erase').status, 2);
    assert.equal(execute(entry, 'activate').status, 2);
});

test('S13 checks a real F10 SQLite backup from an independent runtime without exposing credential references', () => {
    const { manifestPath, completeManifestHash } = backup();
    const original = readFileSync(manifestPath);
    const result = verify(manifestPath, completeManifestHash);
    assert.equal(result.status, 0, result.stderr);
    const report = JSON.parse(result.stdout);
    assert.equal(report.readOnly, true);
    assert.equal(report.filesVerified, 2);
    assert.equal(report.domains.find(d => d.domain === 'credentials').status, 'rebind');
    assert.equal(report.domains.find(d => d.domain === 'operations').replay, false);
    assert.equal(report.domains.find(d => d.domain === 'memory').status, 'absent');
    assert.doesNotMatch(result.stdout + result.stderr, /private-name|store\.sqlite/);
    assert.deepEqual(readFileSync(manifestPath), original);
    assert.equal(verify(manifestPath, '0'.repeat(64)).status, 1);
    const file = join(manifestPath, '..', 'writers/workspace-store/state.json');
    const changed = readFileSync(file);
    changed[0] ^= 1;
    writeFileSync(file, changed);
    assert.equal(verify(manifestPath, completeManifestHash).status, 1);
});

test('S13 fails closed on malformed checkpoints even with a newly computed manifest checksum', () => {
    const { manifestPath } = backup();
    const original = load(manifestPath).payload;
    for (const mutate of [
        body => { body.checkpointSet[0].schemaVersion++; },
        body => { body.checkpointSet[0].flushAcknowledged = false; },
        body => { body.checkpointSet.find(c => c.writerId === 'operation-journal').dependencyRefs[0].cursor = 'changed'; },
        body => { body.checkpointSet.pop(); },
        body => { body.files[0].relativePath = '../other.json'; },
        body => { body.excludedScopes = []; },
    ]) {
        const { manifestHash, ...body } = structuredClone(original);
        mutate(body);
        const checksum = sha256(canonicalize(body));
        writeFileSync(manifestPath, JSON.stringify({ checksum, payload: { ...body, manifestHash: checksum } }));
        assert.equal(verify(manifestPath, checksum).status, 1);
    }
});
