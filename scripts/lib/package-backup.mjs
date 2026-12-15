import { spawnSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, realpathSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { verifyProductLayout } from './product-package.mjs';

// Executed by the candidate's Node against its P1 writers. Host identities are isolated fixtures.
async function checkBackup() {
    const assert = (await import('node:assert/strict')).default;
    const { createHash, randomUUID } = await import('node:crypto');
    const { copyFileSync, existsSync, mkdirSync, readFileSync, readdirSync, renameSync, unlinkSync, writeFileSync } =
        await import('node:fs');
    const { basename, dirname, join } = await import('node:path');
    const { pathToFileURL } = await import('node:url');
    const directory = process.env.PI_PACKAGE_DIR;
    const load = path => import(pathToFileURL(join(directory, 'runtime/workspace-runtime/packages', path)).href);
    const { canonicalize } = await load('contracts/src/index.ts');
    const { WorkbenchWorkspace } = await load('agent-runtime/src/workbench-workspace.ts');
    const { loadPiSdk } = await load('agent-runtime/src/sdk.ts');
    const { SessionManager } = await loadPiSdk();
    const { WorkspaceStore } = await load('workspace-service/src/store.ts');
    const { ContentStore } = await load('workspace-service/src/content/store.ts');
    const { SessionEventStore } = await load('workspace-service/src/events.ts');
    const { OperationJournal } = await load('workspace-service/src/operations/journal.ts');
    const { freezeOperationRequest } = await load('workspace-service/src/operations/digests.ts');
    const { RetentionPinRegistry } = await load('workspace-service/src/storage/pins.ts');
    const { capturePathIdentity, FileBackupCatalog, readCommittedManifest } = await load('workspace-service/src/backup/manifest.ts');
    const { RestoreService, FileRootRegistry } = await load('workspace-service/src/backup/restore.ts');
    const sha = bytes => createHash('sha256').update(bytes).digest('hex');
    const read = path => JSON.parse(readFileSync(path, 'utf8'));
    const command = ({ id, planHash }) => ({ planId: id, planHash });
    const path = name => join(process.cwd(), name);
    const owner = { rootId: randomUUID(), restoreGeneration: randomUUID(), ownerId: randomUUID(), ownerEpoch: randomUUID(),
        userSid: 'S-1-5-21-9-9-9-1001', hostAuthorityId: randomUUID(), authorityEpoch: randomUUID(), rootClaimId: randomUUID() };
    const binding = { rootId: owner.rootId, restoreGeneration: owner.restoreGeneration, userSid: owner.userSid };
    const data = path('data'), sessions = join(data, 'sessions'), project = path('project'), host = path('host');
    for (const dir of [sessions, join(data, 'workspace'), project, host]) mkdirSync(dir, { recursive: true });
    const sourcePath = join(project, 'board.txt'), mappedPath = path('relocated.txt');
    writeFileSync(sourcePath, randomUUID());
    const state = WorkspaceStore.create(join(data, 'workspace/store.sqlite'), binding);
    const events = SessionEventStore.create(join(data, 'workspace/events.sqlite'), binding);
    const content = ContentStore.create(join(data, 'content'));
    const pins = new RetentionPinRegistry({ directory: host });
    const pi = SessionManager.create(project, sessions);
    const sessionId = pi.getSessionId(), projectId = randomUUID(), operationId = randomUUID(), externalRefId = randomUUID();
    const account = { credentialRefId: randomUUID(), provider: 'fixture', principalIdentity: 'alice' };
    const dependency = { ref: randomUUID(), reason: 'nonportable', rebindRequirement: 'original-host' };
    const at = new Date().toISOString();
    const request = freezeOperationRequest({ operationId, intent: { name: 'fixture.run', parameters: { ref: dependency.ref },
        resourceKeys: ['fixture:1'], definitionDigest: sha('definition'), configurationDigest: sha('config'), preconditions: {} },
        authorizationBinding: { kind: 'scope-grant', scopeId: 'fixture', grantVersion: 1, approvedEpoch: 1 } });
    state.transaction(draft => {
        draft.policies.push({ scopeId: 'fixture', epoch: 1, grantVersion: 1, principals: ['actor'],
            allowedCapabilities: ['fixture.run'], allowedResourceKeys: ['fixture:1'], revokedSources: ['source:blocked'],
            revokedCapabilities: [], canRead: true, canDispatch: true });
        draft.credentials.push({ id: account.credentialRefId, provider: account.provider, principalIdentity: account.principalIdentity,
            bindingRevision: 1, scope: ['fixture'], storeKind: 'fixture', secretVersion: 1, valid: true });
        draft.approvals.push({ approvalId: randomUUID(), operationId: randomUUID(), intentDigest: sha('approval'),
            resourceKeys: ['fixture:1'], permissionSnapshot: { scopeId: 'fixture', epoch: 1 },
            expiresAtUtc: new Date(Date.now() + 3_600_000).toISOString(), actor: 'actor', state: 'approved' });
        const record = OperationJournal.prepare(draft, request, 'fixture', 'actor', at);
        OperationJournal.authorize(record, at);
        OperationJournal.admit(draft, record, { operationId, requestDigest: request.requestDigest,
            currentPolicyEpochs: { fixture: 1 }, principalIdentity: account.principalIdentity, bindingRevision: 1,
            usedSecretVersion: 1, allow: true, reason: 'Allowed', checkedAt: at });
    });
    events.createSession(sessionId, { projectId, targetId: randomUUID(), title: 'Checkpoint' });
    const append = revision => {
        events.append(sessionId, [{ kind: 'ready', payload: { revision, phase: 'idle' } }]);
        pi.appendMessage({ role: 'user', timestamp: Date.now(), content: [{ type: 'text', text: 'revision ' + revision }] });
        pi.appendMessage({ role: 'assistant', timestamp: Date.now(), content: [{ type: 'text', text: 'saved' }],
            provider: 'local', model: 'probe', api: 'openai-completions', stopReason: 'stop',
            usage: { input: 1, output: 1, cacheRead: 0, cacheWrite: 0, totalTokens: 2 } });
        return content.put(Buffer.from('attachment ' + revision), { mimeType: 'text/plain', sourceId: projectId,
            sourceRevision: String(revision) });
    };
    const scope = { rootId: binding.rootId, selectedDomains: ['workspace', 'content', 'sessions', 'credentials'],
        selectedProjectIds: [projectId], sourceInclusion: ['workspace', 'content', 'sessions'], externalReferencePolicy: 'reference-only' };
    let fault;
    const workspace = new WorkbenchWorkspace({ store: events, control: { owner }, backup: {
        sourceRootIdentity: { schemaVersion: 1, rootId: owner.rootId, ...capturePathIdentity(data) },
        workspaceStore: state, contentStore: content, stateDirectory: host, pins,
        productVersion: read(join(directory, 'package.json')).version, runtimeVersion: process.version,
        permission: { permissionEpoch: 1, policyDigest: sha('policy'), revokedSources: ['source:backup'] },
        credentialRefs: [{ ...account, secretStoreKind: 'fixture', bindingRevision: 1 }], excludedDependencies: [dependency],
        externalReferences: [{ externalRefId, sourcePath }], fault: point => fault?.(point),
    } });
    const preview = path => workspace.previewBackup({ scope, target: { path } });
    const blocked = path('blocked'), blockedPlan = preview(blocked);
    renameSync(sessions, path('moved'));
    try {
        assert.throws(() => workspace.createBackup(command(blockedPlan)), { code: 'BackupCheckpointUnavailable' });
        assert.equal(existsSync(blocked), false);
    } finally {
        renameSync(path('moved'), sessions);
    }
    const interrupt = expected => point => { if (point === expected) throw new Error(point); };
    const backupFaults = ['after-checkpoint', 'after-stage-files', 'before-manifest-commit'];
    for (const point of backupFaults) {
        const target = path(point), plan = preview(target);
        assert.equal(existsSync(target), false);
        fault = interrupt(point);
        assert.throws(() => workspace.createBackup(command(plan)), { message: point });
        assert.equal(existsSync(join(target, 'manifest.json')), false);
        assert.equal(pins.pins().length, 0);
    }
    const destination = path('backup');
    mkdirSync(destination);
    const plan = preview(destination);
    assert.equal(plan.targetIdentity.kind, 'empty-directory');
    assert.deepEqual(readdirSync(destination), []);
    const attachment = append(1), transcript = pi.getSessionFile(), original = readFileSync(transcript);
    const cursor = events.inspect(sessionId).cursor;
    fault = point => {
        if (point !== 'after-checkpoint') return;
        append(2);
        state.transaction(draft => { draft.approvals = []; });
    };
    const backup = workspace.createBackup(command(plan));
    assert.equal(backup.state, 'committed');
    assert.equal(backup.operationId, plan.operationId);
    assert.equal(backup.manifestPath, join(destination, 'manifest.json'));
    const { manifest } = readCommittedManifest(backup.manifestPath);
    const { manifestHash, ...payload } = manifest;
    assert.equal(sha(canonicalize(payload)), backup.completeManifestHash);
    assert.equal(manifestHash, backup.completeManifestHash);
    assert.equal(manifest.backupId, backup.backupId);
    assert.equal(manifest.consistencyMode, 'barrier');
    assert.equal(manifest.state, 'committed');
    assert.deepEqual(manifest.excludedDependencies, [dependency]);
    assert.ok(manifest.excludedScopes.includes('credential-secrets'));
    const writers = manifest.checkpointSet.map(cp => cp.writerId).sort();
    assert.deepEqual(writers, ['content', 'operation-journal', 'pi-session', 'session-events', 'workspace-store']);
    assert.deepEqual(plan.writers, writers);
    const checkpoints = Object.fromEntries(manifest.checkpointSet.map(cp => [cp.writerId, cp.cursor]));
    assert.deepEqual(manifest.checkpointSet.find(cp => cp.writerId === 'operation-journal').dependencyRefs,
        [{ kind: 'writer', writerId: 'workspace-store', cursor: checkpoints['workspace-store'] }]);
    const files = manifest.checkpointSet.flatMap(cp => {
        assert.equal(cp.flushAcknowledged, true);
        assert.equal(cp.journalCommitId, cp.cursor);
        assert.ok(cp.immutableFileRefs.length > 0);
        return cp.immutableFileRefs.map(ref => ({ ...ref, relativePath: 'writers/' + cp.writerId + '/' + ref.relativePath }));
    });
    assert.deepEqual(files, manifest.files);
    assert.equal(pins.isPinned(backup.backupId), true);
    assert.equal(new FileBackupCatalog(host).locate(backup.backupId).manifestHash, manifestHash);

    // Transfer only the verified files and manifest. The recipient has no catalog or local credential material.
    const transfer = path('transfer'), stateDirectory = path('recipient'), restored = path('restored');
    mkdirSync(transfer);
    mkdirSync(stateDirectory);
    let verifiedBytes = 0;
    for (const file of files) {
        assert.match(file.relativePath, /^writers\/[a-z-]+\/(?:[a-zA-Z0-9._-]+\/)*[a-zA-Z0-9._-]+$/u);
        assert.ok(!file.relativePath.split('/').includes('..'));
        const source = join(destination, file.relativePath), copy = join(transfer, file.relativePath);
        const bytes = readFileSync(source);
        assert.equal(sha(bytes), file.hash);
        assert.equal(bytes.length, file.size);
        verifiedBytes += bytes.length;
        mkdirSync(dirname(copy), { recursive: true });
        copyFileSync(source, copy);
    }
    assert.equal(verifiedBytes, backup.verifiedBytes);
    const manifestPath = join(transfer, 'manifest.json');
    copyFileSync(backup.manifestPath, manifestPath);
    copyFileSync(sourcePath, mappedPath);
    const catalog = new FileBackupCatalog(stateDirectory);
    assert.equal(catalog.locate(backup.backupId), undefined);
    const roots = new FileRootRegistry(stateDirectory);
    const hostAuthority = { authorityId: randomUUID(), authorityEpoch: randomUUID(), machineIdentity: 'fixture',
        accounts: [account], revokedSources: ['source:later'] };
    const service = options => new RestoreService({ stateDirectory, catalog, rootRegistry: roots, hostAuthority, ...options });
    const external = target => ({ source: { kind: 'external', manifestPath }, target: { path: target },
        externalRefMapping: [{ externalRefId, targetPath: mappedPath }] });
    const other = service({ hostAuthority: { ...hostAuthority, accounts: [{ ...account, principalIdentity: 'bob' }] } });
    assert.throws(() => other.preview(external(restored)), { code: 'CredentialRebindRequired' });
    assert.equal(existsSync(restored), false);
    const occupied = path('occupied'), stale = service().preview(external(occupied));
    mkdirSync(occupied);
    assert.throws(() => service().execute(command(stale)), { code: 'PreviewStale' });
    assert.deepEqual(readdirSync(occupied), []);
    const replaced = service().preview(external(restored));
    renameSync(manifestPath, path('saved-manifest.json'));
    copyFileSync(backup.manifestPath, manifestPath);
    assert.throws(() => service().execute(command(replaced)), { code: 'SourceChanged' });
    assert.equal(existsSync(restored), false);
    const recovery = service().preview(external(restored));
    assert.equal(recovery.sourceSnapshot.backupManifestHash, manifestHash);
    assert.equal(recovery.targetIdentity.kind, 'pending');
    assert.throws(() => other.execute(command(recovery)), { code: 'CredentialRebindRequired' });
    assert.equal(existsSync(restored), false);
    const restoreFaults = ['after-target-create', 'after-store-write', 'after-event-replay', 'after-mapping', 'before-root-registration'];
    for (const point of restoreFaults) {
        assert.throws(() => service({ fault: interrupt(point) }).execute(command(recovery)), { message: point });
        assert.equal(read(join(restored, '.embit-staging.json')).ownerOperationId, recovery.operationId);
        assert.equal(roots.find(recovery.newRootId), undefined);
    }
    const restore = service().execute(command(recovery));
    assert.equal(restore.state, 'activated');
    assert.equal(restore.operationId, recovery.operationId);
    assert.equal(restore.backupId, backup.backupId);
    assert.equal(restore.quarantined.approvals, 1);
    assert.equal(restore.replayedSessions, 1);
    assert.equal(restore.importedOperations, 1);
    assert.equal(restore.externalRefs[0].state, 'relocated');
    assert.equal(restore.externalRefs[0].targetPath, mappedPath);
    assert.deepEqual(restore.warnings, ['excluded:' + dependency.ref + ':' + dependency.reason]);
    assert.deepEqual(new FileRootRegistry(stateDirectory).find(recovery.newRootId), restore.newRootIdentity);
    assert.equal(roots.find(binding.rootId), undefined);
    assert.equal(existsSync(join(restored, '.embit-staging.json')), false);
    const generation = read(join(restored, 'generation.json'));
    assert.equal(generation.restoredFromBackupId, backup.backupId);
    assert.equal(generation.sourceRootId, binding.rootId);
    assert.equal(generation.rootId, recovery.newRootId);
    assert.equal(generation.restoreGeneration, restore.restoreGeneration);
    assert.equal(generation.streamEpoch, recovery.newStreamEpoch);
    assert.notEqual(generation.rootId, binding.rootId);
    assert.notEqual(generation.restoreGeneration, binding.restoreGeneration);
    assert.deepEqual(generation.revokedSources, ['source:backup', 'source:later']);

    const newBinding = { rootId: generation.rootId, restoreGeneration: generation.restoreGeneration };
    const replay = WorkspaceStore.open(join(restored, 'workspace/store.sqlite'), newBinding);
    const history = SessionEventStore.open(join(restored, 'events/sessions.sqlite'), newBinding);
    const library = ContentStore.open(join(restored, 'content'));
    const snapshot = replay.read(), recovered = snapshot.operations[0];
    assert.deepEqual(snapshot.approvals, []);
    assert.equal(recovered.request.operationId, operationId);
    assert.equal(recovered.phase, 'effect-unknown');
    assert.equal(recovered.receipt.state, 'interrupted');
    assert.deepEqual(snapshot.holds, [{ resourceKey: 'fixture:1', operationId }]);
    assert.equal(snapshot.policies[0].canDispatch, false);
    assert.deepEqual(snapshot.policies[0].revokedSources, ['source:backup', 'source:blocked', 'source:later']);
    assert.equal(snapshot.credentials[0].id, account.credentialRefId);
    assert.equal(snapshot.credentials[0].valid, false);
    const replayCursor = history.inspect(sessionId).cursor;
    assert.notEqual(replayCursor.streamEpoch, cursor.streamEpoch);
    const page = history.read(sessionId, { ...replayCursor, sequence: 0 }, { limit: 10, maxBytes: 65536 });
    assert.equal(page.events.length, 1);
    assert.equal(page.events[0].payload.revision, 1);
    assert.equal(library.records().length, 1);
    assert.deepEqual(Buffer.from(library.get(attachment)), Buffer.from('attachment 1'));
    const recoveredTranscript = join(restored, 'sessions', basename(transcript));
    assert.deepEqual(readFileSync(recoveredTranscript), original);
    assert.equal(SessionManager.open(recoveredTranscript).getSessionId(), sessionId);
    assert.deepEqual(state.read().binding, binding);
    assert.equal(state.read().operations[0].phase, 'dispatching');
    assert.deepEqual(state.read().approvals, []);
    assert.equal(content.records().length, 2);
    assert.ok(events.inspect(sessionId).cursor.sequence > cursor.sequence);
    assert.match(readFileSync(transcript, 'utf8'), /revision 2/u);
    assert.equal(pins.isPinned(backup.backupId), true);
    unlinkSync(join(transfer, 'writers/content/blobs', attachment.digest));
    const damaged = path('damaged');
    assert.throws(() => service().preview(external(damaged)), { code: 'SourceChanged' });
    assert.equal(existsSync(damaged), false);
    assert.deepEqual(service().execute(command(recovery)), restore);
    for (const resource of [library, history, replay, workspace, pins, content, events, state]) resource.close();
    const { manifestPath: _manifestPath, ...backupSummary } = backup;
    return { scope: 'P1-workbench', host: 'fixture', writers, checkpoints, backupFaults, restoreFaults,
        sourceGeneration: binding.restoreGeneration, transcriptSha256: sha(original), attachmentSha256: attachment.digest,
        backup: { ...backupSummary, planHash: plan.planHash },
        restore: { state: restore.state, operationId: restore.operationId, backupId: restore.backupId,
            planHash: recovery.planHash, restoreGeneration: restore.restoreGeneration, streamEpoch: restore.streamEpoch,
            quarantined: restore.quarantined, replayedSessions: restore.replayedSessions, operationPhase: recovered.phase } };
}

export function probeBackup(directory) {
    const cwd = mkdtempSync(join(realpathSync.native(tmpdir()), 'Embit Backup '));
    const agent = join(cwd, 'agent');
    const env = { SystemRoot: process.env.SystemRoot, WINDIR: process.env.WINDIR, PATH: '', HOME: cwd, USERPROFILE: cwd,
        TEMP: cwd, TMP: cwd, LOCALAPPDATA: join(cwd, 'local'), APPDATA: join(cwd, 'roaming'), PI_PACKAGE_DIR: directory,
        PI_CODING_AGENT_DIR: agent, EMBIT_CODING_AGENT_DIR: agent, PI_OFFLINE: '1', PI_SKIP_VERSION_CHECK: '1' };
    try {
        for (const path of [agent, env.APPDATA, env.LOCALAPPDATA]) mkdirSync(path);
        const result = spawnSync(join(directory, 'runtime/node.exe'), ['--input-type=module', '-'], {
            env, cwd, windowsHide: true, timeout: 60_000, encoding: 'utf8', maxBuffer: 1024 * 1024,
            input: 'console.log(JSON.stringify(await (' + checkBackup.toString() + ')()));',
        });
        if (result.error || result.status !== 0) {
            const line = result.stderr?.match(/\[eval1\]:(\d+)/u)?.[1];
            const code = result.stderr?.match(/code: '([A-Za-z0-9_]+)'/u)?.[1];
            throw new Error('Packaged backup failed (' + (result.error?.code ?? code ?? result.status) +
                (line ? ', probe line ' + line : '') + ')');
        }
        return JSON.parse(result.stdout);
    } finally {
        rmSync(cwd, { recursive: true, force: true, maxRetries: 3 });
    }
}

function execute({ directory, digest }) {
    const product = verifyProductLayout(directory, digest);
    const evidence = probeBackup(product.directory);
    verifyProductLayout(product.directory, digest);
    return { ...evidence, packageManifestDigest: digest };
}

export const backupExecutors = [
    ['pre-publication/data-lifecycle/F10/AP13.05/consistent-backup-and-restore', execute],
];
