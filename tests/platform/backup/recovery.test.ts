// F10 跨 writer 备份与恢复：完整外部备份、映射迁移、仅 committed manifest 可恢复、
// 目标/来源变化拒绝、原操作续跑、凭据跨账号重绑与新根隔离。

import assert from "node:assert/strict";
import { createHash, randomUUID } from "node:crypto";
import {
    constants, copyFileSync, existsSync, lstatSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, realpathSync,
    renameSync, rmSync, symlinkSync, unlinkSync, writeFileSync,
} from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { canonicalize, ContractError } from "../../../packages/contracts/src/index.ts";
import type { ContentRef, DataRootIdentity } from "../../../packages/contracts/src/index.ts";
import { WorkspaceStore } from "../../../packages/workspace-service/src/store.ts";
import { ContentStore } from "../../../packages/workspace-service/src/content/store.ts";
import { SessionEventStore } from "../../../packages/workspace-service/src/events.ts";
import { freezeOperationRequest } from "../../../packages/workspace-service/src/operations/digests.ts";
import { OperationJournal } from "../../../packages/workspace-service/src/operations/journal.ts";
import { CheckpointRegistry } from "../../../packages/workspace-service/src/backup/checkpoint.ts";
import { createWorkbenchCheckpointRegistry } from "../../../packages/agent-runtime/src/checkpoint.ts";
import {
    ContentLibraryCheckpointWriter, OperationJournalCheckpointWriter, SessionEventsCheckpointWriter,
    WorkspaceStoreCheckpointWriter,
} from "../../../packages/workspace-service/src/backup/checkpoint.ts";
import {
    BackupService, FileBackupCatalog, capturePathIdentity, pathExists, readCommittedManifest, sha256,
} from "../../../packages/workspace-service/src/backup/manifest.ts";
import type { BackupReceipt } from "../../../packages/workspace-service/src/backup/manifest.ts";
import { FileRootRegistry, RestoreService } from "../../../packages/workspace-service/src/backup/restore.ts";
import type { RestoreHostFacts, RestorePlan, RestoreReceipt } from "../../../packages/workspace-service/src/backup/restore.ts";
import type { VolumeProbe } from "../../../packages/workspace-service/src/storage/capacity.ts";

function uuid(n: number): string {
    return `00000000-0000-4000-8000-${n.toString(16).padStart(12, "0")}`;
}

function sha(text: string): string {
    return createHash("sha256").update(text).digest("hex");
}

function now(): string {
    return new Date().toISOString();
}

// Node 24.14.0 on Windows can abort in recursive cpSync under a Chinese TEMP path.
function copyFixturePath(source: string, destination: string): void {
    const entry = lstatSync(source);
    if (entry.isFile()) {
        copyFileSync(source, destination, constants.COPYFILE_EXCL);
        return;
    }
    if (!entry.isDirectory()) throw new Error("Expected a regular fixture file or directory");
    mkdirSync(destination);
    for (const name of readdirSync(source)) {
        copyFixturePath(join(source, name), join(destination, name));
    }
}

interface ManifestEnvelopeBody {
    checkpointSet: Array<{
        writerId: string;
        schemaVersion: number;
        generation: number;
        cursor: string;
        journalCommitId?: string;
        immutableFileRefs: Array<{ relativePath: string; hash: string; size: number }>;
        dependencyRefs: unknown[];
        flushAcknowledged: boolean;
    }>;
    files: Array<{ relativePath: string; hash: string; size: number }>;
    manifestHash?: string;
    [key: string]: unknown;
}

interface Fixture {
    directory: string;
    host: string;
    sourceRoot: string;
    sourceRootIdentity: DataRootIdentity;
    sourceBinding: { rootId: string; restoreGeneration: string };
    sourceStore: WorkspaceStore;
    contentStore: ContentStore;
    eventStore: SessionEventStore;
    contentRef: ContentRef;
    contentBytes: Buffer;
    sessionId: string;
    sourceEpoch: string;
    operationId: string;
    backupTarget: string;
    backupReceipt: BackupReceipt;
    backupId: string;
    externalRefs: Array<{ id: string; path: string }>;
    credentialId: string;
    scopeRootId: string;
    sourceRootId: string;
    piSessionFiles: Array<{ relativePath: string; bytes: Buffer }>;
}

const sourceRootId = uuid(20);
const credentialId = uuid(60);
const operationId = uuid(70);
const externalRefOne = uuid(40);
const externalRefTwo = uuid(41);
const sessionId = uuid(80);

function fixture(t: { after: (fn: () => void) => void }): Fixture {
    const directory = mkdtempSync(join(realpathSync.native(tmpdir()), "AgentLauncher-tests-F10-recovery-"));
    const host = join(directory, "host");
    const sourceRoot = join(directory, "source");
    mkdirSync(join(sourceRoot, "workspace"), { recursive: true });
    mkdirSync(host, { recursive: true });
    const sourceBinding = { rootId: sourceRootId, restoreGeneration: uuid(21) };
    const sourceStore = WorkspaceStore.create(join(sourceRoot, "workspace", "store.sqlite"), sourceBinding);
    const at = now();
    sourceStore.transaction(draft => {
        draft.policies.push({
            scopeId: "fixture", epoch: 1, grantVersion: 1, principals: ["actor"],
            allowedCapabilities: ["fixture.run"], allowedResourceKeys: ["fixture:1"],
            revokedSources: ["source:blocked"], revokedCapabilities: [], canRead: true, canDispatch: true,
        });
        draft.credentials.push({
            id: credentialId, provider: "fixture", principalIdentity: "alice", bindingRevision: 1,
            scope: ["fixture"], storeKind: "fixture", secretVersion: 1, valid: true,
        });
        draft.approvals.push({
            approvalId: uuid(61), operationId: uuid(62), intentDigest: sha("approved"),
            resourceKeys: ["fixture:1"], permissionSnapshot: { scopeId: "fixture", epoch: 1 },
            expiresAtUtc: new Date(Date.now() + 3_600_000).toISOString(), actor: "actor", state: "approved",
        });
        draft.approvals.push({
            approvalId: uuid(63), operationId: uuid(64), intentDigest: sha("pending"),
            resourceKeys: ["fixture:2"], permissionSnapshot: { scopeId: "fixture", epoch: 1 },
            expiresAtUtc: new Date(Date.now() + 3_600_000).toISOString(), actor: "actor", state: "pending",
        });
        const frozen = freezeOperationRequest({
            operationId,
            intent: {
                name: "fixture.run", parameters: {},
                resourceKeys: ["fixture:1"], definitionDigest: sha("definition"),
                configurationDigest: sha("configuration"), preconditions: {},
            },
            authorizationBinding: { kind: "scope-grant", scopeId: "fixture", grantVersion: 1, approvedEpoch: 1 },
        });
        const record = OperationJournal.prepare(draft, frozen, "fixture", "actor", at);
        OperationJournal.authorize(record, at);
        OperationJournal.admit(draft, record, {
            operationId, requestDigest: frozen.requestDigest, currentPolicyEpochs: { fixture: 1 },
            principalIdentity: "alice", bindingRevision: 1, usedSecretVersion: 1,
            allow: true, reason: "Allowed", checkedAt: at,
        });
    });
    const contentStore = ContentStore.create(join(sourceRoot, "content"));
    const contentBytes = Buffer.from("sealed attachment bytes", "utf8");
    const contentRef = contentStore.put(contentBytes, {
        mimeType: "text/plain", sourceId: uuid(30), sourceRevision: "rev-1",
    });
    mkdirSync(join(sourceRoot, "events"), { recursive: true });
    const eventStore = SessionEventStore.create(join(sourceRoot, "events", "sessions.sqlite"), sourceBinding);
    eventStore.createSession(sessionId, { projectId: uuid(22), targetId: uuid(23), title: "restore fixture" });
    eventStore.append(sessionId, [{ kind: "ready", payload: { revision: 1, phase: "idle" } }]);
    const sourceEpoch = eventStore.inspect(sessionId).cursor.streamEpoch;

    const identity = capturePathIdentity(sourceRoot);
    assert.ok(identity);
    const sourceRootIdentity: DataRootIdentity = {
        schemaVersion: 1, rootId: sourceRootId, canonicalPath: identity.canonicalPath,
        volumeIdentity: identity.volumeIdentity, realPathIdentity: identity.realPathIdentity,
    };
    const externalOne = join(directory, "external-one.txt");
    const externalTwo = join(directory, "external-two.txt");
    writeFileSync(externalOne, "external reference one");
    writeFileSync(externalTwo, "external reference two");

    const piSessions = join(sourceRoot, "sessions");
    mkdirSync(join(piSessions, "context", sessionId), { recursive: true });
    const piSessionFiles = [
        { relativePath: "abc.jsonl", bytes: Buffer.from('{"type":"session"}\n{"type":"message"}\n', "utf8") },
        { relativePath: `context/${sessionId}/s.context.json`, bytes: Buffer.from('{"schemaVersion":1}\n', "utf8") },
    ];
    for (const file of piSessionFiles) writeFileSync(join(piSessions, ...file.relativePath.split("/")), file.bytes);
    const registry = createWorkbenchCheckpointRegistry({
        workspace: sourceStore, content: contentStore, events: eventStore, piSessionDirectory: piSessions,
    });
    const backupTarget = join(directory, "backups");
    const service = new BackupService({
        sourceRootIdentity, registry, stateDirectory: host,
        productVersion: "test-product", runtimeVersion: "test-runtime",
        permission: { permissionEpoch: 5, policyDigest: sha("policy-snapshot"), revokedSources: ["source:backup"] },
        credentialRefs: [{
            credentialRefId: credentialId, provider: "fixture", principalIdentity: "alice",
            secretStoreKind: "fixture", bindingRevision: 1,
        }],
        externalReferences: [
            { externalRefId: externalRefOne, sourcePath: externalOne, description: "one" },
            { externalRefId: externalRefTwo, sourcePath: externalTwo, description: "two" },
        ],
    });
    const plan = service.preview({
        scope: {
            rootId: sourceRootId, selectedDomains: ["workspace", "content", "sessions", "credentials"],
            selectedProjectIds: [uuid(22)], sourceInclusion: ["workspace", "content", "sessions"],
            externalReferencePolicy: "reference-only",
        },
        target: { path: backupTarget },
    });
    const backupReceipt = service.create({ planId: plan.id, planHash: plan.planHash });
    t.after(() => {
        try { sourceStore.close(); } catch { /* already closed */ }
        try { contentStore.close(); } catch { /* already closed */ }
        try { eventStore.close(); } catch { /* already closed */ }
        rmSync(directory, { recursive: true, force: true });
    });
    return {
        directory, host, sourceRoot, sourceRootIdentity, sourceBinding, sourceStore, contentStore, eventStore,
        contentRef, contentBytes, sessionId, sourceEpoch, operationId,
        backupTarget, backupReceipt, backupId: backupReceipt.backupId,
        externalRefs: [{ id: externalRefOne, path: externalOne }, { id: externalRefTwo, path: externalTwo }],
        credentialId, scopeRootId: sourceRootId, sourceRootId, piSessionFiles,
    };
}

function hostFacts(overrides: Partial<RestoreHostFacts> = {}): RestoreHostFacts {
    return {
        authorityId: uuid(50), authorityEpoch: uuid(51), machineIdentity: "fixture-machine",
        accounts: [{ credentialRefId: credentialId, provider: "fixture", principalIdentity: "alice" }],
        revokedSources: ["source:host-blocked"],
        ...overrides,
    };
}

function restoreService(host: string, options: {
    hostAuthority?: RestoreHostFacts;
    probe?: VolumeProbe;
    fault?: (point: string) => void;
} = {}): RestoreService {
    return new RestoreService({
        stateDirectory: host,
        hostAuthority: options.hostAuthority ?? hostFacts(),
        catalog: new FileBackupCatalog(host),
        rootRegistry: new FileRootRegistry(host),
        ...(options.probe === undefined ? {} : { probe: options.probe }),
        ...(options.fault === undefined ? {} : { fault: options.fault }),
    });
}

function mapping(fixture: Fixture): Array<{ externalRefId: string; targetPath: string | null }> {
    return [
        { externalRefId: fixture.externalRefs[0].id, targetPath: fixture.externalRefs[0].path },
        { externalRefId: fixture.externalRefs[1].id, targetPath: null },
    ];
}

function readGeneration(target: string): Record<string, unknown> {
    return JSON.parse(readFileSync(join(target, "generation.json"), "utf8")) as Record<string, unknown>;
}

function restoredBinding(receipt: RestoreReceipt): { rootId: string; restoreGeneration: string } {
    return { rootId: receipt.newRootIdentity.rootId, restoreGeneration: receipt.restoreGeneration };
}

test("F10 empty target becomes a new root with settled journal, new epochs and revoked egress", () => {
    const f = fixture({ after() {} });
    try {
        const target = join(f.directory, "restored");
        mkdirSync(target);
        const service = restoreService(f.host);
        const plan = service.preview({
            source: { kind: "catalog", backupId: f.backupId },
            target: { path: target },
            externalRefMapping: mapping(f),
        });
        assert.equal(plan.targetIdentity.kind, "empty-directory");
        assert.notEqual(plan.newRootId, f.sourceRootId);
        assert.notEqual(plan.newRootId, f.sourceBinding.rootId);
        assert.notEqual(plan.restoreGeneration, f.sourceBinding.restoreGeneration);
        assert.ok(plan.sourceSnapshot.currentReadAuthorization.digest.length === 64);

        const receipt = service.execute({ planId: plan.id, planHash: plan.planHash });
        assert.equal(receipt.state, "activated");
        assert.equal(receipt.backupId, f.backupId);
        assert.equal(receipt.operationId, plan.operationId);
        assert.equal(receipt.quarantined.approvals, 2);
        assert.equal(receipt.importedOperations, 1);
        assert.equal(receipt.replayedSessions, 1);
        assert.equal(existsSync(join(target, ".embit-staging.json")), false);

        const generation = readGeneration(target);
        assert.equal(generation.rootId, plan.newRootId);
        assert.equal(generation.restoreGeneration, plan.restoreGeneration);
        assert.equal(generation.streamEpoch, plan.newStreamEpoch);
        assert.equal(generation.restoredFromBackupId, f.backupId);
        assert.deepEqual(generation.revokedSources, ["source:backup", "source:host-blocked"]);

        const restored = WorkspaceStore.open(join(target, "workspace", "store.sqlite"), restoredBinding(receipt));
        try {
            const state = restored.read();
            assert.deepEqual(state.binding, restoredBinding(receipt));
            assert.equal(state.operations.length, 1);
            const operation = state.operations[0];
            assert.equal(operation.request.operationId, f.operationId);
            assert.equal(operation.phase, "effect-unknown");
            assert.equal(operation.receipt.state, "interrupted");
            assert.equal(operation.terminalClientId, undefined);
            assert.deepEqual(operation.history.map(entry => entry.kind),
                ["prepared", "authorized", "dispatching", "effect-unknown"]);
            assert.deepEqual(state.approvals, []);
            assert.deepEqual(state.holds, [{ resourceKey: "fixture:1", operationId: f.operationId }]);
            assert.equal(state.policies.length, 1);
            assert.equal(state.policies[0].canDispatch, false);
            assert.deepEqual(state.policies[0].revokedSources,
                ["source:backup", "source:blocked", "source:host-blocked"]);
            assert.equal(state.credentials.length, 1);
            assert.equal(state.credentials[0].valid, false);
            assert.equal(state.credentials[0].id, f.credentialId);
        } finally {
            restored.close();
        }

        const content = ContentStore.open(join(target, "content"));
        try {
            assert.deepEqual(Buffer.from(content.get(f.contentRef)), f.contentBytes);
            assert.equal(content.records().length, 1);
            assert.equal(content.records()[0].state, "sealed");
        } finally {
            content.close();
        }

        const events = SessionEventStore.open(join(target, "events", "sessions.sqlite"), restoredBinding(receipt));
        try {
            const snapshot = events.inspect(f.sessionId);
            assert.notEqual(snapshot.cursor.streamEpoch, f.sourceEpoch);
            assert.equal(events.sessions().length, 1);
            const page = events.read(f.sessionId, {
                streamId: snapshot.cursor.streamId, streamEpoch: snapshot.cursor.streamEpoch, sequence: 0,
            }, { limit: 64, maxBytes: 1_048_576 });
            assert.equal(page.events.length, 1);
        } finally {
            events.close();
        }

        const rootRegistry = new FileRootRegistry(f.host);
        assert.deepEqual(rootRegistry.find(plan.newRootId), receipt.newRootIdentity);
        assert.equal(rootRegistry.find(f.sourceRootId), undefined);

        for (const file of f.piSessionFiles) {
            assert.deepEqual(readFileSync(join(target, "sessions", ...file.relativePath.split("/"))), file.bytes,
                `restored Pi session ${file.relativePath} must round-trip the checkpoint bytes`);
        }

        assert.deepEqual(receipt.externalRefs.map(ref => ref.state), ["relocated", "unresolved"]);
        assert.equal(receipt.externalRefs[0].targetPath, f.externalRefs[0].path);

        // 原根仍在旧代/旧绑定下可读，恢复没有接管或重放它。
        assert.equal(f.sourceStore.read().binding.rootId, f.sourceRootId);
        assert.equal(f.sourceStore.read().operations[0].phase, "dispatching");

        assert.deepEqual(service.execute({ planId: plan.id, planHash: plan.planHash }), receipt);
    } finally {
        f.sourceStore.close();
        f.contentStore.close();
        f.eventStore.close();
        rmSync(f.directory, { recursive: true, force: true });
    }
});

test("F10 pending target is never created by preview and cross-volume destination restores", () => {
    const f = fixture({ after() {} });
    try {
        const probe: VolumeProbe = {
            identify(path: string) {
                const real = realpathSync.native(path);
                return {
                    volumeIdentity: real.includes("backups") || real.includes("source") ? "vol-source" : "vol-target",
                    realPathIdentity: `fake:${real}`,
                };
            },
            freeBytes() {
                return 1_000_000;
            },
        };
        const target = join(f.directory, "restored-cross-volume");
        const service = restoreService(f.host, { probe });
        const plan = service.preview({
            source: { kind: "catalog", backupId: f.backupId },
            target: { path: target },
            externalRefMapping: mapping(f),
        });
        assert.equal(plan.targetIdentity.kind, "pending");
        assert.equal(existsSync(target), false);
        assert.equal(plan.sourceSnapshot.manifestPathIdentity.volumeIdentity, "vol-source");
        const receipt = service.execute({ planId: plan.id, planHash: plan.planHash });
        assert.equal(receipt.state, "activated");
        assert.equal(receipt.newRootIdentity.volumeIdentity, "vol-target");
        assert.equal(existsSync(join(target, "manifest.json")), false);
        assert.equal(readGeneration(target).rootId, plan.newRootId);
    } finally {
        f.sourceStore.close();
        f.contentStore.close();
        f.eventStore.close();
        rmSync(f.directory, { recursive: true, force: true });
    }
});

test("F10 a complete external backup restores without any local catalog entry", () => {
    const f = fixture({ after() {} });
    try {
        const copy = join(f.directory, "external-copy");
        mkdirSync(copy);
        copyFixturePath(join(f.backupTarget, "manifest.json"), join(copy, "manifest.json"));
        copyFixturePath(join(f.backupTarget, "writers"), join(copy, "writers"));
        const manifestPath = join(copy, "manifest.json");
        assert.equal(readCommittedManifest(manifestPath).manifest.backupId, f.backupId);

        const target = join(f.directory, "external-restored");
        const service = restoreService(join(f.directory, "host-external"));
        const plan = service.preview({
            source: { kind: "external", manifestPath },
            target: { path: target },
            externalRefMapping: mapping(f),
        });
        const receipt = service.execute({ planId: plan.id, planHash: plan.planHash });
        assert.equal(receipt.state, "activated");
        assert.equal(readGeneration(target).restoredFromBackupId, f.backupId);
    } finally {
        f.sourceStore.close();
        f.contentStore.close();
        f.eventStore.close();
        rmSync(f.directory, { recursive: true, force: true });
    }
});

test("F10 mapping relocation, unresolved and missing external references are explicit", () => {
    const f = fixture({ after() {} });
    try {
        const relocated = join(f.directory, "relocated-one.txt");
        writeFileSync(relocated, "external reference one");
        const missing = join(f.directory, "not-there.txt");
        const service = restoreService(f.host);
        const target = join(f.directory, "mapped-restore");
        const plan = service.preview({
            source: { kind: "catalog", backupId: f.backupId },
            target: { path: target },
            externalRefMapping: [
                { externalRefId: f.externalRefs[0].id, targetPath: missing },
                { externalRefId: f.externalRefs[1].id, targetPath: null },
            ],
        });
        const receipt = service.execute({ planId: plan.id, planHash: plan.planHash });
        assert.deepEqual(receipt.externalRefs.map(ref => ref.state), ["missing", "unresolved"]);
        assert.deepEqual(JSON.parse(readFileSync(join(target, "external-refs.json"), "utf8")).resolved.map(
            (ref: { state: string }) => ref.state), ["missing", "unresolved"]);

        const relocatedTarget = join(f.directory, "relocated-restore");
        const relocatedPlan = service.preview({
            source: { kind: "catalog", backupId: f.backupId },
            target: { path: relocatedTarget },
            externalRefMapping: [
                { externalRefId: f.externalRefs[0].id, targetPath: relocated },
                { externalRefId: f.externalRefs[1].id, targetPath: null },
            ],
        });
        const relocatedReceipt = service.execute({ planId: relocatedPlan.id, planHash: relocatedPlan.planHash });
        assert.equal(relocatedReceipt.externalRefs[0].state, "relocated");
        assert.equal(relocatedReceipt.externalRefs[0].targetPath, relocated);
        assert.ok(existsSync(relocatedReceipt.externalRefs[0].targetIdentity?.canonicalPath ?? ""));

        assert.throws(() => service.preview({
            source: { kind: "catalog", backupId: f.backupId },
            target: { path: join(f.directory, "unknown-mapping") },
            externalRefMapping: [{ externalRefId: uuid(999), targetPath: null }],
        }), { code: "InvalidInput" });
    } finally {
        f.sourceStore.close();
        f.contentStore.close();
        f.eventStore.close();
        rmSync(f.directory, { recursive: true, force: true });
    }
});

test("F10 source replacement after preview is rejected before any target write", () => {
    const f = fixture({ after() {} });
    try {
        const target = join(f.directory, "replaced-source-restore");
        const service = restoreService(f.host);
        const plan = service.preview({
            source: { kind: "catalog", backupId: f.backupId },
            target: { path: target },
            externalRefMapping: mapping(f),
        });
        const statePath = join(f.backupTarget, "writers", "workspace-store", "state.json");
        const original = readFileSync(statePath);
        const bytes = Buffer.from(original);
        bytes[0] = bytes[0] === 0x7b ? 0x5b : 0x7b;
        writeFileSync(statePath, bytes);
        assert.throws(() => service.execute({ planId: plan.id, planHash: plan.planHash }), { code: "SourceChanged" });
        assert.equal(existsSync(target), false);
        writeFileSync(statePath, original);

        // manifest 被替换也是 SourceChanged，而不是用新快照继续。
        const foreign = readCommittedManifest(join(f.backupTarget, "manifest.json"));
        const planTwo = service.preview({
            source: { kind: "catalog", backupId: f.backupId },
            target: { path: join(f.directory, "manifest-replaced-restore") },
            externalRefMapping: mapping(f),
        });
        const manifestPath = join(f.backupTarget, "manifest.json");
        const envelope = JSON.parse(readFileSync(manifestPath, "utf8")) as { checksum: string; payload: Record<string, unknown> };
        envelope.payload.backupId = uuid(999);
        const { manifestHash: _claimed, ...withoutHash } = envelope.payload;
        envelope.payload.manifestHash = sha(canonicalize(withoutHash));
        envelope.checksum = envelope.payload.manifestHash as string;
        writeFileSync(manifestPath, canonicalize(envelope));
        assert.throws(() => service.execute({ planId: planTwo.id, planHash: planTwo.planHash }), { code: "SourceChanged" });
        assert.equal(foreign.manifest.backupId, f.backupId);
    } finally {
        f.sourceStore.close();
        f.contentStore.close();
        f.eventStore.close();
        rmSync(f.directory, { recursive: true, force: true });
    }
});

test("F10 target pre-creation and ancestor junction changes invalidate the preview", t => {
    const f = fixture({ after() {} });
    try {
        const service = restoreService(f.host);
        const target = join(f.directory, "pre-created");
        const plan = service.preview({
            source: { kind: "catalog", backupId: f.backupId },
            target: { path: target },
            externalRefMapping: mapping(f),
        });
        mkdirSync(target);
        assert.throws(() => service.execute({ planId: plan.id, planHash: plan.planHash }), { code: "PreviewStale" });
        assert.equal(existsSync(join(target, "workspace")), false);

        const ancestor = join(f.directory, "ancestor");
        mkdirSync(ancestor);
        const junctionTarget = join(ancestor, "newroot");
        const junctionPlan = service.preview({
            source: { kind: "catalog", backupId: f.backupId },
            target: { path: junctionTarget },
            externalRefMapping: mapping(f),
        });
        const original = join(f.directory, "ancestor-original");
        const other = join(f.directory, "ancestor-other");
        mkdirSync(other);
        renameSync(ancestor, original);
        try {
            symlinkSync(other, ancestor, "junction");
        } catch {
            t.skip("junction creation is unavailable in this environment");
            return;
        }
        assert.throws(() => copyFixturePath(ancestor, join(f.directory, "junction-copy")), /regular fixture/);
        assert.throws(() => service.execute({ planId: junctionPlan.id, planHash: junctionPlan.planHash }),
            { code: "PreviewStale" });
        assert.equal(existsSync(join(other, "newroot")), false);
    } finally {
        f.sourceStore.close();
        f.contentStore.close();
        f.eventStore.close();
        rmSync(f.directory, { recursive: true, force: true });
    }
});

test("F10 interrupted restore resumes on the original operation at every write boundary", () => {
    const f = fixture({ after() {} });
    try {
        const target = join(f.directory, "interrupted-restore");
        const service = restoreService(f.host);
        const plan = service.preview({
            source: { kind: "catalog", backupId: f.backupId },
            target: { path: target },
            externalRefMapping: mapping(f),
        });
        assert.equal(existsSync(target), false);

        const interrupted = (point: string): void => {
            const faulting = restoreService(f.host, {
                fault(value) {
                    if (value === point) throw new Error(`fixture crash at ${point}`);
                },
            });
            let thrown: unknown;
            try {
                faulting.execute({ planId: plan.id, planHash: plan.planHash });
            } catch (error) {
                thrown = error;
            }
            assert.match(String((thrown as Error | undefined)?.message), new RegExp(`fixture crash at ${point}`));
            assert.equal(existsSync(target), true);
        };

        interrupted("after-target-create");
        assert.equal(readGenerationFile(target), undefined);
        interrupted("after-store-write");
        assert.equal(existsSync(join(target, "workspace", "store.sqlite")), true);
        interrupted("after-event-replay");
        assert.equal(existsSync(join(target, "events", "sessions.sqlite")), true);
        interrupted("after-mapping");
        assert.equal(existsSync(join(target, "external-refs.json")), true);
        interrupted("before-root-registration");
        assert.equal(new FileRootRegistry(f.host).find(plan.newRootId), undefined);

        const receipt = service.execute({ planId: plan.id, planHash: plan.planHash });
        assert.equal(receipt.state, "activated");
        assert.equal(receipt.operationId, plan.operationId);
        assert.equal(new FileRootRegistry(f.host).find(plan.newRootId)?.canonicalPath,
            receipt.newRootIdentity.canonicalPath);
        // 同一操作再执行返回同一收据，不创建第二份目标。
        assert.deepEqual(service.execute({ planId: plan.id, planHash: plan.planHash }), receipt);
    } finally {
        f.sourceStore.close();
        f.contentStore.close();
        f.eventStore.close();
        rmSync(f.directory, { recursive: true, force: true });
    }
});

function readGenerationFile(target: string): unknown {
    const path = join(target, "generation.json");
    return existsSync(path) ? JSON.parse(readFileSync(path, "utf8")) : undefined;
}

test("F10 only committed manifests are restorable and interrupted backups publish nothing", () => {
    const f = fixture({ after() {} });
    try {
        const envelope = JSON.parse(readFileSync(join(f.backupTarget, "manifest.json"), "utf8")) as {
            checksum: string; payload: Record<string, unknown>;
        };
        envelope.payload.state = "staging";
        const { manifestHash: _claimed, ...withoutHash } = envelope.payload;
        envelope.payload.manifestHash = sha(canonicalize(withoutHash));
        envelope.checksum = envelope.payload.manifestHash as string;
        const stagingManifest = join(f.directory, "staging-manifest.json");
        writeFileSync(stagingManifest, canonicalize(envelope));
        const service = restoreService(f.host);
        assert.throws(() => service.preview({
            source: { kind: "external", manifestPath: stagingManifest },
            target: { path: join(f.directory, "staging-restore") },
            externalRefMapping: [],
        }), { code: "BackupIntegrityFailed" });
        assert.equal(existsSync(join(f.directory, "staging-restore")), false);

        const interruptedTarget = join(f.directory, "backups-interrupted");
        const registry = new CheckpointRegistry();
        registry.register(new WorkspaceStoreCheckpointWriter(f.sourceStore));
        registry.register(new OperationJournalCheckpointWriter(f.sourceStore));
        registry.register(new ContentLibraryCheckpointWriter(f.contentStore));
        registry.register(new SessionEventsCheckpointWriter(f.eventStore));
        const backup = new BackupService({
            sourceRootIdentity: f.sourceRootIdentity, registry, stateDirectory: f.host,
            productVersion: "test-product", runtimeVersion: "test-runtime",
            permission: { permissionEpoch: 6, policyDigest: sha("policy-2"), revokedSources: [] },
            fault(point) {
                if (point === "before-manifest-commit") throw new Error("fixture backup interruption");
            },
        });
        const plan = backup.preview({
            scope: {
                rootId: f.sourceRootId, selectedDomains: ["workspace"], selectedProjectIds: [],
                sourceInclusion: ["workspace"], externalReferencePolicy: "reference-only",
            },
            target: { path: interruptedTarget },
        });
        assert.throws(() => backup.create({ planId: plan.id, planHash: plan.planHash }));
        assert.equal(existsSync(join(interruptedTarget, "manifest.json")), false);
        assert.equal(existsSync(join(interruptedTarget, `.embit-staging-${plan.operationId}`)), true);
        assert.equal(new FileBackupCatalog(f.host).locate(uuid(999)), undefined);
        assert.throws(() => service.preview({
            source: { kind: "external", manifestPath: join(interruptedTarget, "manifest.json") },
            target: { path: join(f.directory, "never-restored") },
            externalRefMapping: [],
        }), { code: "InvalidInput" });

        const blockedTarget = join(f.directory, "backups-blocked");
        const blockedRegistry = new CheckpointRegistry();
        blockedRegistry.register({
            writerId: "blocked", schemaVersion: 1,
            checkpoint() { throw new ContractError("BackupCheckpointUnavailable", "fixture writer is blocked"); },
        });
        const blocked = new BackupService({
            sourceRootIdentity: f.sourceRootIdentity, registry: blockedRegistry, stateDirectory: f.host,
            productVersion: "test-product", runtimeVersion: "test-runtime",
            permission: { permissionEpoch: 7, policyDigest: sha("policy-3"), revokedSources: [] },
        });
        const blockedPlan = blocked.preview({
            scope: {
                rootId: f.sourceRootId, selectedDomains: ["workspace"], selectedProjectIds: [],
                sourceInclusion: ["workspace"], externalReferencePolicy: "reference-only",
            },
            target: { path: blockedTarget },
        });
        assert.throws(() => blocked.create({ planId: blockedPlan.id, planHash: blockedPlan.planHash }),
            { code: "BackupCheckpointUnavailable" });
        assert.equal(existsSync(join(blockedTarget, "manifest.json")), false);
    } finally {
        f.sourceStore.close();
        f.contentStore.close();
        f.eventStore.close();
        rmSync(f.directory, { recursive: true, force: true });
    }
});

test("F10 missing content chunk blocks restore before a target is created", () => {
    const f = fixture({ after() {} });
    try {
        const blob = join(f.backupTarget, "writers", "content", "blobs", f.contentRef.digest);
        unlinkSync(blob);
        const target = join(f.directory, "missing-chunk-restore");
        const service = restoreService(f.host);
        assert.throws(() => service.preview({
            source: { kind: "catalog", backupId: f.backupId },
            target: { path: target },
            externalRefMapping: mapping(f),
        }), { code: "SourceChanged" });
        assert.equal(existsSync(target), false);
    } finally {
        f.sourceStore.close();
        f.contentStore.close();
        f.eventStore.close();
        rmSync(f.directory, { recursive: true, force: true });
    }
});

test("F10 cross-account credentials require a rebind and keep original references", () => {
    const f = fixture({ after() {} });
    try {
        const target = join(f.directory, "rebind-restore");
        const bob = hostFacts({
            accounts: [{ credentialRefId: f.credentialId, provider: "fixture", principalIdentity: "bob" }],
        });
        const bobService = restoreService(f.host, { hostAuthority: bob });
        assert.throws(() => bobService.preview({
            source: { kind: "catalog", backupId: f.backupId },
            target: { path: target },
            externalRefMapping: mapping(f),
        }), { code: "CredentialRebindRequired" });
        assert.equal(existsSync(target), false);

        // preview 在当前账号下可用；执行时 Host 账号换成另一账号，仍必须拒绝。
        const aliceService = restoreService(f.host);
        const plan = aliceService.preview({
            source: { kind: "catalog", backupId: f.backupId },
            target: { path: target },
            externalRefMapping: mapping(f),
        });
        assert.equal(plan.credentialRebinds.length, 0);
        const bobExecute = restoreService(f.host, { hostAuthority: bob });
        assert.throws(() => bobExecute.execute({ planId: plan.id, planHash: plan.planHash }),
            { code: "CredentialRebindRequired" });
        assert.equal(existsSync(target), false);
        // 备份内的原始凭据引用没有被删除或改写。
        const manifest = readCommittedManifest(join(f.backupTarget, "manifest.json")).manifest;
        assert.deepEqual(manifest.credentialRefs.map(ref => ref.credentialRefId), [f.credentialId]);
        assert.deepEqual(manifest.credentialRefs.map(ref => ref.principalIdentity), ["alice"]);
    } finally {
        f.sourceStore.close();
        f.contentStore.close();
        f.eventStore.close();
        rmSync(f.directory, { recursive: true, force: true });
    }
});

test("F10 restore refuses a different Host authority epoch and does not seize the source root", () => {
    const f = fixture({ after() {} });
    try {
        const service = restoreService(f.host);
        const target = join(f.directory, "authority-restore");
        const plan = service.preview({
            source: { kind: "catalog", backupId: f.backupId },
            target: { path: target },
            externalRefMapping: mapping(f),
        });
        const changed = restoreService(f.host, {
            hostAuthority: hostFacts({ authorityEpoch: uuid(59) }),
        });
        assert.throws(() => changed.execute({ planId: plan.id, planHash: plan.planHash }),
            { code: "HostAuthorityConflict" });
        assert.equal(existsSync(target), false);

        assert.throws(() => service.preview({
            source: { kind: "catalog", backupId: f.backupId },
            target: { path: f.sourceRoot },
            externalRefMapping: mapping(f),
        }), { code: "HostAuthorityConflict" });
    } finally {
        f.sourceStore.close();
        f.contentStore.close();
        f.eventStore.close();
        rmSync(f.directory, { recursive: true, force: true });
    }
});

test("F10 canonical backup assembly rejects stores from different roots", () => {
    const f = fixture({ after() {} });
    let other: SessionEventStore | undefined;
    try {
        other = SessionEventStore.create(join(f.directory, "other-events.sqlite"), {
            rootId: uuid(901), restoreGeneration: uuid(902),
        });
        assert.throws(() => createWorkbenchCheckpointRegistry({
            workspace: f.sourceStore, content: f.contentStore, events: other!,
            piSessionDirectory: join(f.sourceRoot, "sessions"),
        }), { code: "OwnerIdentityMismatch" });
    } finally {
        other?.close();
        f.sourceStore.close();
        f.contentStore.close();
        f.eventStore.close();
        rmSync(f.directory, { recursive: true, force: true });
    }
});

test("F10 restore refuses an unknown writer instead of dropping its data", () => {
    const f = fixture({ after() {} });
    try {
        const copy = join(f.directory, "foreign-writer-backup");
        copyFixturePath(f.backupTarget, copy);
        const manifestPath = join(copy, "manifest.json");
        const envelope = JSON.parse(readFileSync(manifestPath, "utf8")) as {
            checksum: string;
            payload: ManifestEnvelopeBody;
        };
        const bytes = Buffer.from("knowledge state that this Host cannot restore", "utf8");
        const hash = sha256(bytes);
        mkdirSync(join(copy, "writers", "knowledge"), { recursive: true });
        writeFileSync(join(copy, "writers", "knowledge", "state.bin"), bytes);
        envelope.payload.checkpointSet.push({
            writerId: "knowledge",
            schemaVersion: 1,
            generation: 1,
            cursor: "knowledge-cursor",
            journalCommitId: hash,
            immutableFileRefs: [{ relativePath: "state.bin", hash, size: bytes.byteLength }],
            dependencyRefs: [],
            flushAcknowledged: true,
        });
        envelope.payload.files.push({
            relativePath: "writers/knowledge/state.bin", hash, size: bytes.byteLength,
        });
        const { manifestHash: _oldHash, ...body } = envelope.payload;
        const manifestHash = sha256(canonicalize(body));
        envelope.payload.manifestHash = manifestHash;
        envelope.checksum = manifestHash;
        writeFileSync(manifestPath, JSON.stringify(envelope));

        const target = join(f.directory, "foreign-writer-target");
        mkdirSync(target);
        assert.throws(
            () => restoreService(f.host).preview({
                source: { kind: "external", manifestPath },
                target: { path: target },
                externalRefMapping: mapping(f),
            }),
            (error: unknown) => error instanceof ContractError && error.code === "RestoreSchemaUnsupported",
        );
        assert.equal(pathExists(join(target, "workspace")), false, "preview must not create a partial target");
    } finally {
        f.sourceStore.close();
        f.contentStore.close();
        f.eventStore.close();
        rmSync(f.directory, { recursive: true, force: true });
    }
});

test("F10 restore refuses payload paths a known writer would drop", () => {
    const f = fixture({ after() {} });
    try {
        const cases: Array<{
            name: string;
            expected: string;
            mutate: (copy: string, payload: ManifestEnvelopeBody) => void;
        }> = [
            {
                name: "unknown content path",
                expected: "BackupIntegrityFailed",
                mutate(copy, payload) {
                    const checkpoint = payload.checkpointSet.find((candidate) => candidate.writerId === "content");
                    assert.ok(checkpoint);
                    const bytes = Buffer.from("journal bytes this Host does not materialize", "utf8");
                    const hash = sha256(bytes);
                    mkdirSync(join(copy, "writers", "content", "journal"), { recursive: true });
                    writeFileSync(join(copy, "writers", "content", "journal", "extra.bin"), bytes);
                    checkpoint.immutableFileRefs.push({
                        relativePath: "journal/extra.bin", hash, size: bytes.byteLength,
                    });
                    payload.files.push({
                        relativePath: "writers/content/journal/extra.bin", hash, size: bytes.byteLength,
                    });
                },
            },
            {
                name: "missing content reference list",
                expected: "BackupDependencyMissing",
                mutate(_copy, payload) {
                    const checkpoint = payload.checkpointSet.find((candidate) => candidate.writerId === "content");
                    assert.ok(checkpoint);
                    checkpoint.immutableFileRefs = checkpoint.immutableFileRefs
                        .filter((ref) => ref.relativePath !== "references.json");
                    payload.files = payload.files
                        .filter((file) => file.relativePath !== "writers/content/references.json");
                },
            },
        ];
        for (const [index, variant] of cases.entries()) {
            const copy = join(f.directory, `known-writer-${index}`);
            copyFixturePath(f.backupTarget, copy);
            const manifestPath = join(copy, "manifest.json");
            const envelope = JSON.parse(readFileSync(manifestPath, "utf8")) as {
                checksum: string;
                payload: ManifestEnvelopeBody;
            };
            variant.mutate(copy, envelope.payload);
            const { manifestHash: _oldHash, ...body } = envelope.payload;
            const manifestHash = sha256(canonicalize(body));
            envelope.payload.manifestHash = manifestHash;
            envelope.checksum = manifestHash;
            writeFileSync(manifestPath, JSON.stringify(envelope));

            const target = join(f.directory, `known-writer-target-${index}`);
            mkdirSync(target);
            assert.throws(
                () => restoreService(f.host).preview({
                    source: { kind: "external", manifestPath },
                    target: { path: target },
                    externalRefMapping: mapping(f),
                }),
                (error: unknown) => error instanceof ContractError && error.code === variant.expected,
                variant.name,
            );
            assert.equal(pathExists(join(target, "workspace")), false, "preview must not create a partial target");
        }
    } finally {
        f.sourceStore.close();
        f.contentStore.close();
        f.eventStore.close();
        rmSync(f.directory, { recursive: true, force: true });
    }
});

test("F10 restore plans remember the source locator and target identity for diagnostics", () => {
    const f = fixture({ after() {} });
    try {
        const target = join(f.directory, "plan-inspect");
        mkdirSync(target);
        const service = restoreService(f.host);
        const plan: RestorePlan = service.preview({
            source: { kind: "catalog", backupId: f.backupId },
            target: { path: target },
            externalRefMapping: mapping(f),
        });
        assert.equal(plan.sourceSnapshot.backupId, f.backupId);
        assert.equal(plan.sourceSnapshot.manifestPathIdentity.canonicalPath,
            realpathSync.native(join(f.backupTarget, "manifest.json")));
        assert.equal(plan.sourceSnapshot.files.length, 5 + f.piSessionFiles.length);
        assert.equal(plan.sourceSnapshot.scope.rootId, f.scopeRootId);
        assert.ok(plan.sourceSnapshot.fileManifestDigest.length === 64);
        assert.equal(plan.targetIdentity.kind, "empty-directory");
        assert.equal(existsSync(join(target, "generation.json")), false);
        assert.equal(pathExists(join(f.host, "restore-plans", `${plan.id}.json`)), true);
        assert.equal(existsSync(join(target, "workspace")), false);
    } finally {
        f.sourceStore.close();
        f.contentStore.close();
        f.eventStore.close();
        rmSync(f.directory, { recursive: true, force: true });
    }
});
