import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { mkdtempSync, realpathSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test, { type TestContext } from "node:test";
import type { OperationReceipt, UtcTimestamp } from "../../../packages/contracts/src/index.ts";
import { workspaceRootOperationLedger } from "../../../packages/workspace-service/src/lifecycle/operation-ledger.ts";
import { OperationDispatcher, type DispatcherOptions } from "../../../packages/workspace-service/src/operations/dispatcher.ts";
import type { OperationRequest, StoreBinding } from "../../../packages/workspace-service/src/operations/types.ts";
import { WorkspaceStore } from "../../../packages/workspace-service/src/store.ts";

const at: UtcTimestamp = "2026-12-09T12:00:00.000Z";
const definitionDigest = "a".repeat(64);
const configurationDigest = "b".repeat(64);
const binding: StoreBinding = { rootId: randomUUID(), restoreGeneration: randomUUID() };
const context = { binding, scopeId: "root-ledger-test", actor: "fixture-user" };
const current = { definitionDigest, configurationDigest, resourceKeys: ["counter"], preconditions: {} };

function deferred<T = void>() {
    let resolve!: (value: T | PromiseLike<T>) => void;
    let reject!: (reason?: unknown) => void;
    const promise = new Promise<T>((accept, refuse) => { resolve = accept; reject = refuse; });
    return { promise, resolve, reject };
}

function request(operationId: string): OperationRequest {
    return {
        operationId,
        intent: {
            name: "counter.increment", parameters: {}, resourceKeys: ["counter"],
            definitionDigest, configurationDigest, preconditions: {},
        },
        authorizationBinding: { kind: "scope-grant", scopeId: context.scopeId, grantVersion: 1, approvedEpoch: 1 },
    };
}

function openStore(t: TestContext) {
    const directory = mkdtempSync(join(realpathSync(tmpdir()), "AgentLauncher-tests-root-ledger-"));
    const database = join(directory, "workspace.sqlite");
    const store = WorkspaceStore.create(database, binding);
    t.after(() => { store.close(); rmSync(directory, { recursive: true, force: true }); });
    store.transaction(state => state.policies.push({
        scopeId: context.scopeId, epoch: 1, grantVersion: 1, principals: [context.actor],
        allowedCapabilities: ["counter.increment"], allowedResourceKeys: ["counter"],
        revokedSources: [], revokedCapabilities: [], canRead: true, canDispatch: true,
    }));
    return { database, store };
}

function dispatcher(store: WorkspaceStore, overrides: Partial<DispatcherOptions> = {}): OperationDispatcher {
    return new OperationDispatcher(store, {
        now: () => at,
        checkCurrent: () => current,
        effect: input => ({ operationId: input.operationId, state: "succeeded" }),
        ...overrides,
    });
}

test("F07 root ledger cancels authorized work before dispatch and replays the durable cancellation", async t => {
    const { database, store } = openStore(t);
    const entered = deferred();
    const release = deferred();
    let effects = 0;
    const dispatch = dispatcher(store, {
        effect: input => { effects++; return { operationId: input.operationId, state: "succeeded" }; },
        beforeAdmission: async () => { entered.resolve(); await release.promise; },
    });
    const ledger = workspaceRootOperationLedger(store, () => at);
    const operationId = randomUUID();
    const submission = dispatch.submit(context, request(operationId));
    submission.catch(() => undefined);
    await entered.promise;
    assert.equal(store.read().operations[0].phase, "authorized");

    assert.equal(ledger.holds(operationId), true);
    assert.deepEqual(ledger.pending(), [operationId]);
    assert.deepEqual(ledger.cancel(operationId), { operationId, state: "cancelled" });
    assert.deepEqual(ledger.pending(), []);
    const history = store.read().operations[0].history.length;
    assert.deepEqual(ledger.cancel(operationId), { operationId, state: "cancelled" });
    assert.equal(store.read().operations[0].history.length, history);

    release.resolve();
    assert.deepEqual(await submission, { operationId, state: "cancelled" });
    assert.equal(effects, 0);

    store.close();
    const reopened = WorkspaceStore.open(database, binding);
    try {
        const durable = workspaceRootOperationLedger(reopened, () => at);
        assert.equal(durable.holds(operationId), true);
        assert.deepEqual(durable.pending(), []);
        assert.deepEqual(durable.cancel(operationId), { operationId, state: "cancelled" });
    } finally { reopened.close(); }
});

test("F07 root ledger requests cancellation without fabricating a dispatching settlement", async t => {
    const { store } = openStore(t);
    const started = deferred();
    const effect = deferred<OperationReceipt>();
    const dispatch = dispatcher(store, {
        effect: () => { started.resolve(); return effect.promise; },
    });
    const ledger = workspaceRootOperationLedger(store, () => at);
    const operationId = randomUUID();
    const submission = dispatch.submit(context, request(operationId));
    submission.catch(() => undefined);
    await started.promise;
    assert.equal(store.read().operations[0].phase, "dispatching");

    assert.deepEqual(ledger.cancel(operationId), { operationId, state: "running" });
    assert.deepEqual(ledger.cancel(operationId), { operationId, state: "running" });
    const recorded = store.read().operations[0].history
        .filter(entry => entry.kind === "cancellation")
        .map(entry => entry.kind === "cancellation" ? entry.state : undefined);
    assert.deepEqual(recorded, ["requested"]);

    dispatch.acknowledgeCancellation(operationId);
    effect.resolve({ operationId, state: "succeeded" });
    assert.deepEqual(await submission, { operationId, state: "succeeded" });
    assert.deepEqual(store.read().operations[0].history
        .filter(entry => entry.kind === "cancellation")
        .map(entry => entry.kind === "cancellation" ? entry.state : undefined), ["requested", "acknowledged", "settled"]);
    assert.deepEqual(ledger.pending(), []);
});

test("F07 root ledger keeps unknown effects pending and rejects missing ids", async t => {
    const { store } = openStore(t);
    const ledger = workspaceRootOperationLedger(store, () => at);
    const unknownId = randomUUID();
    const unknown = dispatcher(store, { effect: () => { throw new Error("effect exploded"); } });
    const interrupted = await unknown.submit(context, request(unknownId));
    assert.deepEqual(interrupted, { operationId: unknownId, state: "interrupted" });
    assert.equal(store.read().operations[0].phase, "effect-unknown");
    assert.deepEqual(ledger.pending(), [unknownId]);
    assert.deepEqual(ledger.cancel(unknownId), interrupted);
    assert.deepEqual(ledger.pending(), [unknownId]);

    const settledId = randomUUID();
    const terminal = openStore(t);
    const terminalLedger = workspaceRootOperationLedger(terminal.store, () => at);
    const settled = await dispatcher(terminal.store).submit(context, request(settledId));
    assert.equal(settled.state, "succeeded");
    const settledHistory = terminal.store.read().operations.find(record => record.request.operationId === settledId)!.history.length;
    assert.deepEqual(terminalLedger.cancel(settledId), settled);
    assert.equal(terminal.store.read().operations.find(record => record.request.operationId === settledId)!.history.length, settledHistory);
    assert.deepEqual(terminalLedger.pending(), []);
    assert.equal(terminalLedger.holds(settledId), true);

    assert.throws(() => ledger.cancel(randomUUID()), { code: "OperationConflict" });
    assert.throws(() => ledger.holds("not-a-uuid"), { code: "InvalidContract" });
});
