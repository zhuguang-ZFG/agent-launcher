import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { mkdtempSync, realpathSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test, { type TestContext } from "node:test";
import { canonicalize, MAX_FRAME_BYTES } from "../../../packages/contracts/src/index.ts";
import type { OperationReceipt } from "../../../packages/contracts/src/index.ts";
import { WorkspaceStore } from "../../../packages/workspace-service/src/store.ts";
import { OperationDispatcher } from "../../../packages/workspace-service/src/operations/dispatcher.ts";
import { OperationJournal } from "../../../packages/workspace-service/src/operations/journal.ts";
import type { OperationRequest } from "../../../packages/workspace-service/src/operations/types.ts";

const at = "2026-12-05T12:00:00.000Z";
const sha = "a".repeat(64);
const context = { binding: { rootId: "172f6310-4569-435d-9a22-c88dd4cc6f17", restoreGeneration: "44444444-4444-4444-8444-444444444444" }, scopeId: "counter", actor: "fixture-user" };

function request(resource: string, padding = ""): OperationRequest {
    return { operationId: randomUUID(), intent: { name: "counter.increment", resourceKeys: [resource], parameters: { padding },
        definitionDigest: sha, configurationDigest: sha, preconditions: {} },
    authorizationBinding: { kind: "scope-grant", scopeId: context.scopeId, grantVersion: 1, approvedEpoch: 1 } };
}

function setup(t: TestContext) {
    const directory = mkdtempSync(join(realpathSync(tmpdir()), "AgentLauncher-tests-f05-capacity-"));
    const path = join(directory, "workspace.sqlite");
    const store = WorkspaceStore.create(path, context.binding);
    t.after(() => { store.close(); rmSync(directory, { recursive: true, force: true }); });
    store.transaction(state => state.policies.push({ scopeId: context.scopeId, epoch: 1, grantVersion: 1,
        principals: [context.actor], allowedCapabilities: ["counter.increment"], allowedResourceKeys: ["counter:1", "counter:2"],
        revokedCapabilities: [], revokedSources: [], canRead: true, canDispatch: true }));
    return { store, path };
}

test("F05 low projection capacity refuses admission before the counter effect", async t => {
    const { store, path } = setup(t);
    let count = 0;
    const input = request("counter:1", "x".repeat(MAX_FRAME_BYTES - 4_096));
    const dispatcher = new OperationDispatcher(store, {
        now: () => at, checkCurrent: intent => intent,
        effect: frozen => ({ operationId: frozen.operationId, state: "succeeded", result: ++count }),
    });
    await assert.rejects(dispatcher.submit(context, input), { code: "StorageCapacityExceeded" });
    assert.equal(count, 0);
    assert.deepEqual(store.read().holds, []);
    assert.equal(dispatcher.requestCancellation(context, input.operationId).state, "cancelled");
    store.close();
    const reopened = WorkspaceStore.open(path, context.binding);
    try {
        new OperationJournal(reopened).recover(at);
        assert.equal(reopened.read().operations[0].receipt.state, "cancelled");
        assert.equal(count, 0);
    } finally { reopened.close(); }
});

test("F05 one large result cannot consume another admitted operation recovery budget", async t => {
    const { store, path } = setup(t);
    const inputs = [request("counter:1"), request("counter:2")];
    const complete = new Map<string, (receipt: OperationReceipt) => void>();
    let count = 0;
    const dispatcher = new OperationDispatcher(store, {
        now: () => at, checkCurrent: intent => intent,
        effect: frozen => {
            count++;
            return new Promise(resolve => complete.set(frozen.operationId, resolve));
        },
    });
    const submissions = inputs.map(input => dispatcher.submit(context, input));
    try {
        assert.equal(count, 2);
        store.transaction(state => {
            let available = MAX_FRAME_BYTES - 14_500 - Buffer.byteLength(canonicalize(state));
            while (available > 3) {
                const principals = state.policies[0].principals;
                const label = `${principals.length}:`.padEnd(Math.min(1_024, available - 3), "x");
                principals.push(label);
                available -= 3 + label.length;
            }
        });
        complete.get(inputs[0].operationId)!({ operationId: inputs[0].operationId, state: "succeeded", result: "x".repeat(10_000) });
        assert.equal((await submissions[0]).state, "interrupted");
        dispatcher.requestCancellation(context, inputs[1].operationId);
        dispatcher.acknowledgeCancellation(inputs[1].operationId);
        complete.get(inputs[1].operationId)!({ operationId: inputs[1].operationId, state: "running" });
        assert.equal((await submissions[1]).state, "interrupted");
        assert.equal(count, 2);
        assert.equal(store.read().holds.length, 2);
    } finally {
        for (const input of inputs) complete.get(input.operationId)?.({ operationId: input.operationId, state: "running" });
        await Promise.allSettled(submissions);
    }
    store.close();
    const reopened = WorkspaceStore.open(path, context.binding);
    try {
        new OperationJournal(reopened).recover(at);
        assert.deepEqual(reopened.read().operations.map(record => record.receipt.state), ["interrupted", "interrupted"]);
        assert.equal(reopened.read().holds.length, 2);
        const recovered = new OperationDispatcher(reopened, {
            now: () => at, checkCurrent: intent => intent, verifyEvidence: () => "completed",
            effect: () => assert.fail("replayed an uncertain effect"),
        });
        for (const input of inputs) {
            assert.equal((await recovered.submit(context, input)).state, "interrupted");
            recovered.verify(context, input.operationId, sha);
        }
        assert.deepEqual(reopened.read().holds, []);
        assert.equal(reopened.read().operations[1].history.at(-1)?.kind, "cancellation");
    } finally { reopened.close(); }
});

test("F05 protected capacity permits revocation and cancellation before uncertain recovery", async t => {
    const { store } = setup(t);
    const source = "\u0000".repeat(1_024);
    const caller = { ...context, source };
    const input = request("counter:1");
    let complete!: (receipt: OperationReceipt) => void;
    const dispatcher = new OperationDispatcher(store, {
        now: () => at, checkCurrent: intent => intent,
        effect: () => new Promise(resolve => { complete = resolve; }),
    });
    const submission = dispatcher.submit(caller, input);
    try {
        store.transaction(state => {
            let available = MAX_FRAME_BYTES - 13_000 - Buffer.byteLength(canonicalize(state));
            while (available > 3) {
                const principals = state.policies[0].principals;
                const label = `${principals.length}:`.padEnd(Math.min(1_024, available - 3), "x");
                principals.push(label);
                available -= 3 + label.length;
            }
        });
        const before = store.read();
        assert.throws(() => store.transaction(state => { state.policies[0].principals.push("x".repeat(1_024)); }),
            { code: "StorageCapacityExceeded" });
        assert.deepEqual(store.read(), before);
        assert.equal(dispatcher.revoke({ scopeId: caller.scopeId, revokedSources: [source], revokedCapabilities: [input.intent.name] }), 2);
        dispatcher.acknowledgeCancellation(input.operationId);
        complete({ operationId: input.operationId, state: "running" });
        assert.equal((await submission).state, "interrupted");
        const after = store.read();
        assert.deepEqual(after.policies[0].revokedSources, [source]);
        assert.equal(after.holds.length, 1);
        assert.deepEqual(after.operations[0].history.filter(entry => entry.kind === "cancellation").map(entry => entry.state),
            ["requested", "acknowledged"]);
    } finally {
        complete({ operationId: input.operationId, state: "running" });
        await Promise.allSettled([submission]);
    }
});
