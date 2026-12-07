import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { createHash } from "node:crypto";
import { existsSync, mkdtempSync, readFileSync, realpathSync, renameSync, rmSync, unlinkSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { DatabaseSync } from "node:sqlite";
import { test, type TestContext } from "node:test";
import { pathToFileURL } from "node:url";
import { canonicalize, MAX_FRAME_BYTES } from "../../../packages/contracts/src/index.ts";
import { WorkspaceStore } from "../../../packages/workspace-service/src/store.ts";
import { freezeOperationRequest } from "../../../packages/workspace-service/src/operations/digests.ts";
import { OperationJournal } from "../../../packages/workspace-service/src/operations/journal.ts";
import type { PermissionScope, StoreState } from "../../../packages/workspace-service/src/operations/types.ts";

const binding = { rootId: "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa", restoreGeneration: "44444444-4444-4444-8444-444444444444" };
const policy: PermissionScope = {
    scopeId: "counter", epoch: 1, grantVersion: 1, principals: ["actor"], allowedCapabilities: ["counter.increment"],
    allowedResourceKeys: ["counter:1", "counter:2", "counter:3"], revokedSources: [],
    revokedCapabilities: [], canRead: true, canDispatch: true,
};
const storeModule = new URL("../../../packages/workspace-service/src/store.ts", import.meta.url).href;

function fixture(t: TestContext): string {
    const dir = mkdtempSync(join(realpathSync.native(tmpdir()), "AgentLauncher-tests-F05-store-"));
    t.after(() => rmSync(dir, { recursive: true, force: true }));
    return join(dir, "operation state #1.db");
}

function child(path: string, program: string) {
    const result = spawnSync(process.execPath, ["--no-warnings", "--input-type=module", "-e", `
        import { WorkspaceStore } from ${JSON.stringify(storeModule)};
        const binding = ${JSON.stringify(binding)};
        const path = process.argv[1];
        ${program}
    `, path], { timeout: 10_000, encoding: "utf8", windowsHide: true });
    assert.ifError(result.error);
    return result;
}

test("F05 namespaces store by established root and never recreates a missing ledger", t => {
    const path = fixture(t);
    assert.throws(() => WorkspaceStore.open(path, binding), { code: "StorageUnavailable" });
    assert.equal(existsSync(path), false);
    WorkspaceStore.create(path, binding).close();
    assert.throws(() => WorkspaceStore.create(path, binding), { code: "StorageUnavailable" });
    assert.throws(() => WorkspaceStore.open(path, { ...binding, restoreGeneration: "55555555-5555-4555-8555-555555555555" }), { code: "StateCorrupt" });
    unlinkSync(path);
    assert.throws(() => WorkspaceStore.open(path, binding), { code: "StorageUnavailable" });
    assert.equal(existsSync(path), false);
});

test("F05 another process cannot acquire writer authority before the first process closes", t => {
    const path = fixture(t);
    const store = WorkspaceStore.create(path, binding);
    try {
        assert.throws(() => WorkspaceStore.open(path, binding), { code: "WriterLeaseStale" });
        const rival = child(path, `
            try { WorkspaceStore.open(path, binding); }
            catch(error) { process.stdout.write(error.code); process.exitCode = 14; }
        `);
        assert.equal(rival.status, 14, rival.stderr);
        assert.equal(rival.stdout, "WriterLeaseStale");
    } finally {
        store.close();
    }
    const reopened = WorkspaceStore.open(path, binding);
    try {
        const rival = child(path, `
            try { WorkspaceStore.open(path, binding); }
            catch(error) { process.stdout.write(error.code); process.exitCode = 14; }
        `);
        assert.equal(rival.status, 14, rival.stderr);
        assert.equal(rival.stdout, "WriterLeaseStale");
    } finally {
        reopened.close();
    }
});

for (const [point, persisted] of [["before-write", false], ["before-commit", false], ["after-commit", true]] as const) {
    test(`F05 process exit at ${point} preserves the last durable projection`, t => {
        const path = fixture(t);
        WorkspaceStore.create(path, binding).close();
        const crash = child(path, `
            const store = WorkspaceStore.open(path, binding, {
                fault(point) {
                    if (point !== ${JSON.stringify(point)}) return;
                    process.stderr.write('fixture crash boundary crossed');
                    process.kill(process.pid, 'SIGKILL');
                }
            });
            store.transaction(draft => {
                draft.policies.push(${JSON.stringify(policy)});
                draft.credentials.push({ id: 'fixture', provider: 'fixture', principalIdentity: 'actor',
                    bindingRevision: 1, scope: ['counter'], storeKind: 'fixture', secretVersion: 1, valid: true });
            });
        `);
        assert.match(crash.stderr, /fixture crash boundary crossed/u);
        if (process.platform === "win32") assert.equal(crash.status, 1, crash.stderr);
        else assert.equal(crash.signal, "SIGKILL", crash.stderr);
        const store = WorkspaceStore.open(path, binding);
        try {
            assert.deepEqual(store.read().policies, persisted ? [policy] : []);
            assert.equal(store.read().credentials.length, persisted ? 1 : 0);
        } finally {
            store.close();
        }
    });
}

test("F05 invalid, asynchronous and failed transactions leave the committed state intact", t => {
    const path = fixture(t);
    let failAtCommit = false;
    const store = WorkspaceStore.create(path, binding, { fault(point) {
        if (failAtCommit && point === "before-commit") throw new Error("fixture interruption");
    } });
    try {
        assert.throws(() => store.transaction(async draft => { draft.policies.push(policy); }), TypeError);
        assert.throws(() => store.transaction(draft => { draft.policies.push({ ...policy, epoch: -1 }); }), { code: "StateCorrupt" });
        assert.throws(() => store.transaction(draft => {
            draft.policies.push({ ...policy, principals: ["x".repeat(1024 * 1024)] });
        }), { code: "StorageCapacityExceeded" });
        assert.throws(() => store.transaction(() => store.transaction(() => null)), TypeError);
        failAtCommit = true;
        assert.throws(() => store.transaction(draft => draft.policies.push(policy)), { code: "StorageWriteFailed" });
    } finally {
        store.close();
    }
    const reopened = WorkspaceStore.open(path, binding);
    try { assert.deepEqual(reopened.read().policies, []); } finally { reopened.close(); }
});

test("F05 reading or keeping a successful draft cannot rewrite committed state", t => {
    const store = WorkspaceStore.create(fixture(t), binding);
    try {
        let retained!: StoreState;
        const returned = store.transaction(draft => {
            retained = draft;
            draft.policies.push(structuredClone(policy));
            return draft.policies[0];
        });
        retained.policies[0].epoch = 10;
        returned.epoch = 9;
        store.read().policies[0].epoch = 8;
        assert.deepEqual(store.read().policies, [policy]);
    } finally { store.close(); }
});

test("F05 new writes cannot erase unresolved history or its hold", t => {
    const store = WorkspaceStore.create(fixture(t), binding);
    const at = "2026-12-05T12:00:00.000Z";
    const operationId = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
    const digest = "a".repeat(64);
    const request = freezeOperationRequest({ operationId,
        intent: { name: "counter.increment", parameters: { amount: 1 }, resourceKeys: ["counter:1"],
            definitionDigest: digest, configurationDigest: digest, preconditions: {} },
        authorizationBinding: { kind: "scope-grant", scopeId: policy.scopeId, grantVersion: 1, approvedEpoch: 1 },
    });
    try {
        store.transaction(draft => {
            draft.policies.push(structuredClone(policy));
            OperationJournal.prepare(draft, request, policy.scopeId, "actor", at);
        });
        store.transaction(draft => OperationJournal.authorize(draft.operations[0], at));
        store.transaction(draft => OperationJournal.admit(draft, draft.operations[0], {
            operationId, requestDigest: request.requestDigest, currentPolicyEpochs: { [policy.scopeId]: 1 },
            allow: true, reason: "allowed", checkedAt: at,
        }));
        new OperationJournal(store).recover(at);
        const snapshot = store.read();
        assert.equal(snapshot.operations[0].receipt.state, "interrupted");
        assert.deepEqual(snapshot.holds, [{ operationId, resourceKey: "counter:1" }]);
        assert.throws(() => store.transaction(draft => { draft.holds = []; }), { code: "StateCorrupt" });
        assert.throws(() => store.transaction(draft => { draft.holds = []; draft.operations = []; }), { code: "StateCorrupt" });
        assert.deepEqual(store.read(), snapshot);
    } finally { store.close(); }
});

test("F05 moving the database during a commit cannot establish a second live writer at the original path", t => {
    const path = fixture(t);
    const moved = `${path}.moved`;
    let renamed = false;
    const store = WorkspaceStore.create(path, binding, { fault(point) {
        if (point !== "before-commit") return;
        try {
            renameSync(path, moved);
            renamed = true;
        } catch (error) {
            if (!(error instanceof Error && "code" in error && ["EPERM", "EBUSY", "EACCES"].includes(String(error.code)))) throw error;
        }
    } });
    try {
        const commit = () => store.transaction(draft => draft.policies.push(policy));
        try { commit(); } catch (error) {
            assert.ok(renamed);
            assert.equal((error as { code?: string }).code, "WriterLeaseStale");
        }
        if (renamed) {
            assert.throws(() => store.read(), { code: "StorageUnavailable" });
            assert.throws(() => WorkspaceStore.open(path, binding), { code: "StorageUnavailable" });
            assert.equal(existsSync(path), false);
        } else {
            assert.deepEqual(store.read().policies, [policy]);
            assert.throws(() => WorkspaceStore.open(path, binding), { code: "WriterLeaseStale" });
        }
    } finally { store.close(); }
});

test("F05 rejects corrupt database, future schema and invalid authenticated projection without rewriting", t => {
    const path = fixture(t);
    writeFileSync(path, "invalid database");
    const corrupt = readFileSync(path);
    assert.throws(() => WorkspaceStore.open(path, binding), { code: "StateCorrupt" });
    assert.deepEqual(readFileSync(path), corrupt);
    unlinkSync(path);
    WorkspaceStore.create(path, binding).close();

    const db = new DatabaseSync(pathToFileURL(path).href + "?mode=rw");
    db.exec("PRAGMA user_version = 2");
    db.close();
    const future = readFileSync(path);
    assert.throws(() => WorkspaceStore.open(path, binding), { code: "RestoreSchemaUnsupported" });
    assert.deepEqual(readFileSync(path), future);

    const invalid = new DatabaseSync(pathToFileURL(path).href + "?mode=rw");
    invalid.exec("PRAGMA user_version = 1");
    const payload = canonicalize({ approvals: [], binding, credentials: [], holds: [], operations: [], policies: ["invalid"], schemaVersion: 1 });
    invalid.prepare("UPDATE workspace_state SET payload = ?, checksum = ?").run(payload, createHash("sha256").update(payload).digest("hex"));
    invalid.close();
    const malformed = readFileSync(path);
    assert.throws(() => WorkspaceStore.open(path, binding), { code: "StateCorrupt" });
    assert.deepEqual(readFileSync(path), malformed);
});

test("F05 capacity protects recovery of several admitted effects from new work", t => {
    const path = fixture(t);
    const at = "2026-12-05T12:00:00.000Z";
    const digest = "a".repeat(64);
    const approvalId = "dddddddd-dddd-4ddd-8ddd-dddddddddddd";
    const request = (index: number, parameters = {}) => freezeOperationRequest({
        operationId: `bbbbbbbb-bbbb-4bbb-8bbb-${index.toString().padStart(12, "0")}`,
        intent: { name: "counter.increment", parameters, resourceKeys: [`counter:${index}`], definitionDigest: digest,
            configurationDigest: digest, preconditions: {} },
        authorizationBinding: index === 3 ? { kind: "approval", approvalId } :
            { kind: "scope-grant", scopeId: policy.scopeId, grantVersion: 1, approvedEpoch: 1 },
    });
    const reserveCandidate = request(3);
    function admit(draft: StoreState, index: number) {
        const record = draft.operations[index];
        OperationJournal.admit(draft, record, { operationId: record.request.operationId, requestDigest: record.request.requestDigest,
            currentPolicyEpochs: { [policy.scopeId]: 1 }, allow: true, reason: "allowed", checkedAt: at });
    }
    const store = WorkspaceStore.create(path, binding);
    try {
        store.transaction(draft => {
            draft.policies.push(structuredClone(policy));
            for (const frozen of [request(1), request(2), reserveCandidate]) {
                OperationJournal.authorize(OperationJournal.prepare(draft, frozen, policy.scopeId, "actor", at), at);
            }
            draft.approvals.push({ approvalId, operationId: reserveCandidate.operationId, intentDigest: reserveCandidate.intentDigest,
                resourceKeys: reserveCandidate.intent.resourceKeys, permissionSnapshot: { scopeId: policy.scopeId, epoch: 1 },
                expiresAtUtc: "2026-12-06T12:00:00.000Z", actor: "actor", state: "approved" });
            admit(draft, 0);
            admit(draft, 1);
            const target = MAX_FRAME_BYTES - 14_500;
            let remaining = target - Buffer.byteLength(canonicalize(draft), "utf8");
            const labels = draft.policies[0].principals;
            while (remaining > 3) {
                const label = `${labels.length}:`.padEnd(Math.min(1_024, remaining - 3), "x");
                labels.push(label);
                remaining -= 3 + label.length;
            }
        });
        assert.throws(() => store.transaction(draft => admit(draft, 2)), { code: "StorageCapacityExceeded" });
        const unprepared = request(4, { padding: "x".repeat(3_000) });
        assert.throws(() => store.transaction(draft => OperationJournal.prepare(draft, unprepared, policy.scopeId, "actor", at)),
            { code: "StorageCapacityExceeded" });
        const active = store.read();
        assert.equal(active.operations.length, 3);
        assert.equal(active.approvals[0].state, "approved");
        assert.equal(active.holds.length, 2);
        store.transaction(draft => {
            OperationJournal.cancellation(draft.operations[0], "requested", at);
            OperationJournal.cancellation(draft.operations[1], "requested", at);
            OperationJournal.cancellation(draft.operations[1], "acknowledged", at);
            OperationJournal.cancelBeforeDispatch(draft, draft.operations[2], at);
        });
    } finally { store.close(); }

    const reopened = WorkspaceStore.open(path, binding);
    try {
        new OperationJournal(reopened).recover(at);
        const recovered = reopened.read();
        assert.deepEqual(recovered.operations.map(item => item.receipt.state), ["interrupted", "interrupted", "cancelled"]);
        assert.equal(recovered.approvals[0].state, "cancelled");
        assert.equal(recovered.holds.length, 2);
        reopened.transaction(draft => {
            OperationJournal.cancellation(draft.operations[0], "acknowledged", at);
            for (const record of draft.operations.slice(0, 2)) {
                OperationJournal.verify(draft, record, "unexecuted", digest, "\u0000".repeat(1_024), at);
                OperationJournal.cancellation(record, "settled", at);
            }
        });
        assert.deepEqual(reopened.read().holds, []);
    } finally { reopened.close(); }
});

test("F05 old bounded recovery evidence remains readable while new proofs require a digest", t => {
    const path = fixture(t);
    const at = "2026-12-05T12:00:00.000Z";
    const digest = "a".repeat(64);
    const store = WorkspaceStore.create(path, binding);
    let snapshot!: StoreState;
    try {
        store.transaction(state => {
            const request = freezeOperationRequest({ operationId: "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb",
                intent: { name: "counter.increment", parameters: {}, resourceKeys: ["counter:1"],
                    definitionDigest: digest, configurationDigest: digest, preconditions: {} },
                authorizationBinding: { kind: "scope-grant", scopeId: policy.scopeId, grantVersion: 1, approvedEpoch: 1 } });
            state.policies.push(structuredClone(policy));
            const record = OperationJournal.prepare(state, request, policy.scopeId, "actor", at);
            OperationJournal.authorize(record, at);
            OperationJournal.admit(state, record, { operationId: request.operationId, requestDigest: request.requestDigest,
                currentPolicyEpochs: { [policy.scopeId]: 1 }, allow: true, reason: "allowed", checkedAt: at });
        });
        new OperationJournal(store).recover(at);
        snapshot = store.read();
        assert.throws(() => store.transaction(state => OperationJournal.verify(state, state.operations[0], "completed", "legacy-proof", "actor", at)));
        assert.deepEqual(store.read(), snapshot);
    } finally { store.close(); }
    OperationJournal.verify(snapshot, snapshot.operations[0], "completed", "legacy-proof", "actor", at);
    const payload = canonicalize(snapshot);
    const database = new DatabaseSync(pathToFileURL(path).href + "?mode=rw");
    database.prepare("UPDATE workspace_state SET payload = ?, checksum = ?").run(payload, createHash("sha256").update(payload).digest("hex"));
    database.close();
    const reopened = WorkspaceStore.open(path, binding);
    try {
        assert.deepEqual(reopened.read(), snapshot);
        reopened.transaction(state => { state.policies[0].epoch++; });
        assert.deepEqual(reopened.read().operations, snapshot.operations);
    } finally { reopened.close(); }
});
