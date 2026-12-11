import assert from "node:assert/strict";
import { createHash, randomUUID } from "node:crypto";
import { existsSync, mkdtempSync, readFileSync, realpathSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { DatabaseSync } from "node:sqlite";
import test, { type TestContext } from "node:test";
import { canonicalize, validateContract } from "../../../packages/contracts/src/index.ts";
import { OperationDispatcher } from "../../../packages/workspace-service/src/operations/dispatcher.ts";
import { freezeOperationRequest } from "../../../packages/workspace-service/src/operations/digests.ts";
import type { OperationRequest, StoreBinding } from "../../../packages/workspace-service/src/operations/types.ts";
import { WorkspaceStore } from "../../../packages/workspace-service/src/store.ts";

const owner = validateContract("RootOwnerBinding", {
    rootId: "11111111-1111-4111-8111-111111111111",
    restoreGeneration: "22222222-2222-4222-8222-222222222222",
    ownerId: "33333333-3333-4333-8333-333333333333",
    ownerEpoch: "44444444-4444-4444-8444-444444444444",
    userSid: "S-1-5-21-1-2-3-1001",
    hostAuthorityId: "55555555-5555-4555-8555-555555555555",
    authorityEpoch: "66666666-6666-4666-8666-666666666666",
    rootClaimId: "77777777-7777-4777-8777-777777777777",
});
const binding: StoreBinding = { rootId: owner.rootId, restoreGeneration: owner.restoreGeneration };
const context = { binding, scopeId: "counter", actor: "fixture-user" };
const at = "2026-12-06T00:00:00.000Z";
const sha = "a".repeat(64);
const current = { definitionDigest: sha, configurationDigest: sha, preconditions: {}, resourceKeys: ["fixture:counter"] };

function directory(t: TestContext): string {
    const path = mkdtempSync(join(realpathSync(tmpdir()), "AgentLauncher-tests-owner-binding-"));
    t.after(() => rmSync(path, { recursive: true, force: true }));
    return path;
}


test("F06 RootOwnerBinding optionally binds the authenticated owner logon session", () => {
    assert.equal(validateContract("RootOwnerBinding", owner).rootId, owner.rootId,
        "legacy roots without a logon-session field remain readable");
    const bound = validateContract("RootOwnerBinding", { ...owner, ownerLogonSessionId: "1234567890" });
    assert.equal(bound.ownerLogonSessionId, "1234567890");
    for (const ownerLogonSessionId of ["", "interactive-session", "1".repeat(21)]) {
        assert.throws(() => validateContract("RootOwnerBinding", { ...owner, ownerLogonSessionId }),
            { code: "InvalidContract" });
    }
});
test("F06 validated RootOwnerBinding shares the F05 durable operation identity across owner epochs", async t => {
    const path = join(directory(t), "workspace.sqlite");
    const request: OperationRequest = {
        operationId: randomUUID(), intent: { ...current, name: "counter.increment", parameters: { count: 1 } },
        authorizationBinding: { kind: "scope-grant", scopeId: context.scopeId, grantVersion: 1, approvedEpoch: 1 },
    };
    const frozen = freezeOperationRequest(request);
    let count = 0;
    const store = WorkspaceStore.create(path, binding);
    let receipt;
    try {
        store.transaction(state => state.policies.push({ scopeId: context.scopeId, epoch: 1, grantVersion: 1, principals: [context.actor],
            allowedCapabilities: [request.intent.name], allowedResourceKeys: current.resourceKeys,
            revokedCapabilities: [], revokedSources: [], canRead: true, canDispatch: true }));
        const dispatcher = new OperationDispatcher(store, {
            now: () => at, checkCurrent: () => current,
            effect: input => ({ operationId: input.operationId, state: "succeeded", result: { count: ++count } }),
        });
        receipt = await dispatcher.submit(context, frozen);
        assert.equal(receipt.state, "succeeded");
        assert.equal(count, 1);
    } finally { store.close(); }

    const newOwner = validateContract("RootOwnerBinding", { ...owner, ownerId: randomUUID(), ownerEpoch: randomUUID(), rootClaimId: randomUUID() });
    const rebound: StoreBinding = { rootId: newOwner.rootId, restoreGeneration: newOwner.restoreGeneration };
    const reopened = WorkspaceStore.open(path, rebound);
    try {
        reopened.transaction(state => { state.policies[0].epoch++; state.policies[0].grantVersion++; });
        const dispatcher = new OperationDispatcher(reopened, {
            now: () => at, checkCurrent: () => assert.fail("historical request resolved a new definition"),
            effect: () => assert.fail("historical request executed again"),
        });
        assert.deepEqual(await dispatcher.submit({ ...context, binding: rebound }, frozen), receipt);
        assert.deepEqual(dispatcher.status({ ...context, binding: rebound }, frozen.operationId), receipt);
        const otherRestore = { ...rebound, restoreGeneration: randomUUID() };
        assert.throws(() => dispatcher.status({ ...context, binding: otherRestore }, frozen.operationId), { code: "PermissionDenied" });
        await assert.rejects(dispatcher.submit({ ...context, binding: otherRestore }, frozen), { code: "PermissionDenied" });
        assert.equal(reopened.read().operations[0].request.requestDigest, frozen.requestDigest);
        assert.equal(count, 1);
    } finally { reopened.close(); }
    const before = readFileSync(path);
    assert.throws(() => WorkspaceStore.open(path, { ...binding, restoreGeneration: randomUUID() }), { code: "StateCorrupt" });
    assert.deepEqual(readFileSync(path), before);
});

test("F06 numeric restore generation cannot create or open a workspace ledger", t => {
    const root = directory(t);
    for (const restoreGeneration of [1, 2, "1", null]) {
        const candidate = { ...binding, restoreGeneration } as unknown as StoreBinding;
        assert.throws(() => validateContract("RootOwnerBinding", { ...owner, restoreGeneration }), { code: "InvalidContract" });
        const path = join(root, `invalid-${String(restoreGeneration)}.sqlite`);
        assert.throws(() => { const store = WorkspaceStore.create(path, candidate); store.close(); }, { code: "InvalidContract" });
        assert.equal(existsSync(path), false);
        assert.throws(() => WorkspaceStore.open(path, candidate), { code: "InvalidContract" });
        assert.equal(existsSync(path), false);
    }
});

test("F06 legacy numeric ledger is refused without rewriting or inventing a restore UUID", t => {
    const path = join(directory(t), "legacy-workspace.sqlite");
    // Frozen pre-integration F05 fixture format, built independently of current
    // WorkspaceStore.create so accepting the old format cannot make this pass.
    const legacy = { ...binding, restoreGeneration: 1 };
    const payload = canonicalize({ schemaVersion: 1, binding: legacy, operations: [], approvals: [], policies: [], credentials: [], holds: [] });
    const database = new DatabaseSync(path);
    database.exec(`CREATE TABLE workspace_state (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    payload TEXT NOT NULL,
    checksum TEXT NOT NULL
) STRICT; PRAGMA application_id = 1128550224; PRAGMA user_version = 1`);
    database.prepare("INSERT INTO workspace_state VALUES (1, ?, ?)").run(payload, createHash("sha256").update(payload).digest("hex"));
    database.close();
    const before = readFileSync(path);
    assert.throws(() => WorkspaceStore.open(path, binding), { code: "StateCorrupt" });
    assert.deepEqual(readFileSync(path), before);
    assert.throws(() => { const store = WorkspaceStore.open(path, legacy as unknown as StoreBinding); store.close(); }, { code: "InvalidContract" });
    assert.deepEqual(readFileSync(path), before);
});
