// F07 操作身份、权威回执与损坏日志恢复；真实 SQLite，受控 runtime 不访问模型。
import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { mkdtempSync, realpathSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { DatabaseSync } from "node:sqlite";
import test, { type TestContext } from "node:test";
import type { OperationReceipt, SubmissionAssociation } from "../../../packages/contracts/src/index.ts";
import { SessionEventStore } from "../../../packages/workspace-service/src/events.ts";
import { RootAdmissionGate } from "../../../packages/workspace-service/src/lifecycle/shutdown.ts";
import { SessionService, type PromptRuntime } from "../../../packages/workspace-service/src/sessions.ts";

const binding = { rootId: "172f6310-4569-435d-9a22-c88dd4cc6f17", restoreGeneration: "44444444-4444-4444-8444-444444444444" };
const digest = "a".repeat(64);

function setup(t: TestContext) {
    const directory = mkdtempSync(join(realpathSync(tmpdir()), "AgentLauncher-tests-f07-receipts-"));
    const path = join(directory, "sessions.sqlite");
    let store = SessionEventStore.create(path, binding);
    const started: Array<Parameters<PromptRuntime["start"]>[0]> = [];
    const pending = new Map<string, (receipt: OperationReceipt) => void>();
    let cancelReceipt: OperationReceipt | undefined;
    let cancellations = 0;
    const service = new SessionService(store, {
        start(input) { started.push(input); return new Promise(resolve => pending.set(input.operationId, resolve)); },
        async cancel() { cancellations++; return cancelReceipt; },
    });
    const sessionId = randomUUID();
    service.open(sessionId);
    const submission = (operationId: string, session = sessionId): SubmissionAssociation => ({
        sessionId: session, operationId, draftId: randomUUID(), draftRevision: 1, submittedContentDigest: digest,
    });
    const submit = (operationId: string, session = sessionId) => service.submit({
        sessionId: session, operationId, prompt: "核对工程", submission: submission(operationId, session),
    });
    const finish = (operationId: string, receipt: OperationReceipt = { operationId, state: "succeeded" }) => pending.get(operationId)!(receipt);
    const reopen = () => { store.close(); store = SessionEventStore.open(path, binding); return store; };
    t.after(() => { store.close(); rmSync(directory, { recursive: true, force: true }); });
    return { path, store, service, sessionId, started, submission, submit, finish, reopen,
        setCancel: (receipt: OperationReceipt) => { cancelReceipt = receipt; }, cancellationCount: () => cancellations };
}

test("AP02.02 prompt replay and cancel remain bound to the original session before and after settlement", async t => {
    const f = setup(t);
    const other = randomUUID();
    f.service.open(other);
    const operationId = randomUUID();
    const running = f.submit(operationId);
    for (const completed of [false, true]) {
        if (completed) { f.finish(operationId, { operationId, state: "succeeded", result: { private: "session A" } }); await running; }
        const cursor = f.store.inspect(other).cursor;
        await assert.rejects(f.submit(operationId, other), { code: "OperationConflict" });
        await assert.rejects(f.service.cancel(other, operationId), { code: "OperationConflict" });
        assert.deepEqual(f.store.inspect(other).cursor, cursor);
        assert.equal(f.started.length, 1);
        assert.equal(f.cancellationCount(), 0);
    }
    const reopened = new SessionService(f.reopen(), { start() { throw new Error("must not start"); }, async cancel() { throw new Error("must not cancel"); } });
    await assert.rejects(reopened.submit({ sessionId: other, operationId, prompt: "核对工程", submission: f.submission(operationId, other) }), { code: "OperationConflict" });
    await assert.rejects(reopened.cancel(other, operationId), { code: "OperationConflict" });
});

test("AP02.02 metadata and prompt operations cannot reuse one another's identity or result shape", async t => {
    const f = setup(t);
    const metadataId = randomUUID();
    f.service.renameSession(f.sessionId, metadataId, 1, "原标题");
    const before = f.store.inspect(f.sessionId);
    const collision = f.submit(metadataId);
    if (f.started.length) f.finish(metadataId);
    await assert.rejects(collision, { code: "OperationConflict" });
    assert.equal(f.started.length, 0);
    assert.deepEqual(f.store.inspect(f.sessionId), before);

    const operationId = randomUUID();
    const running = f.submit(operationId);
    f.finish(operationId, { operationId, state: "succeeded", result: { sessionId: f.sessionId, title: "伪装元数据", revision: 99 } });
    await running;
    assert.throws(() => f.service.renameSession(f.sessionId, operationId, f.store.inspect(f.sessionId).revision, "伪装元数据"), { code: "OperationConflict" });
    assert.equal(f.store.listHistory().sessions[0].title, "原标题");
    assert.throws(() => f.service.renameSession(f.sessionId, metadataId, 2, "原标题"), { code: "OperationConflict" });
});

test("AP12.04 a closed root fence refuses new metadata operations and replays committed ones", { timeout: 20_000 }, async t => {
    const directory = mkdtempSync(join(realpathSync(tmpdir()), "AgentLauncher-tests-f07-metadata-fence-"));
    const store = SessionEventStore.create(join(directory, "sessions.sqlite"), binding);
    const gate = new RootAdmissionGate();
    const service = new SessionService(store, {
        start() { throw new Error("metadata operations must not start prompts"); },
        async cancel() { throw new Error("metadata operations must not cancel prompts"); },
    }, gate);
    t.after(() => { store.close(); rmSync(directory, { recursive: true, force: true }); });
    const sessionId = randomUUID();
    service.open(sessionId);
    const renameId = randomUUID();
    const renamed = service.renameSession(sessionId, renameId, 1, "原标题");
    gate.close(randomUUID());

    assert.throws(() => service.renameSession(sessionId, randomUUID(), 2, "新标题"), { code: "ResourceBusy" });
    assert.throws(() => service.setSessionArchived(sessionId, randomUUID(), 2, true), { code: "ResourceBusy" });
    assert.deepEqual(service.renameSession(sessionId, renameId, 1, "原标题"), renamed);
    assert.equal(store.receipt(renameId)?.state, "succeeded");
    assert.equal(store.inspect(sessionId).revision, 2);
    assert.throws(() => service.open(randomUUID()), { code: "ResourceBusy" });
});

test("AP02.03 late and duplicate receipts preserve the first terminal projection through reopen", async t => {
    const f = setup(t);
    const operationId = randomUUID();
    const association = f.submission(operationId);
    const running = f.service.submit({ sessionId: f.sessionId, operationId, prompt: "核对工程", submission: association });
    const first = f.started[0];
    const receipt: OperationReceipt = { operationId, state: "succeeded", result: { original: true } };
    f.finish(operationId, receipt);
    await running;
    first.emit({ kind: "settled", attemptId: first.attemptId, operationId, payload: { receipt: { operationId, state: "cancelled" } } });
    first.emit({ kind: "accepted", attemptId: first.attemptId, operationId, payload: { receipt: { operationId, state: "accepted" }, submission: association } });
    assert.deepEqual(f.store.receipt(operationId), receipt);
    assert.deepEqual(f.store.inspect(f.sessionId).terminalReceipts.items.find(item => item.operationId === operationId), receipt);

    const secondId = randomUUID();
    const second = f.submit(secondId);
    first.emit({ kind: "settled", attemptId: first.attemptId, operationId: secondId, payload: { receipt: { operationId: secondId, state: "failed" } } });
    assert.equal(f.store.receipt(secondId)?.state, "accepted");
    const staleId = randomUUID();
    first.emit({ kind: "settled", attemptId: first.attemptId, operationId: staleId, payload: { receipt: { operationId: staleId, state: "succeeded" } } });
    assert.equal(f.store.receipt(staleId), undefined);
    f.finish(secondId);
    await second;
    const reopened = f.reopen();
    assert.deepEqual(reopened.receipt(operationId), receipt);
    assert.equal(reopened.receipt(secondId)?.state, "succeeded");
    assert.equal(reopened.receipt(staleId), undefined);
});

test("AP02.03 a runtime start receipt for another operation freezes the original without false settlement", async t => {
    const f = setup(t);
    const operationId = randomUUID();
    const unrelated = randomUUID();
    const running = f.submit(operationId);
    f.finish(operationId, { operationId: unrelated, state: "succeeded" });
    await assert.rejects(running, { code: "OperationConflict" });
    assert.equal(f.store.inspect(f.sessionId).phase, "interrupted");
    assert.equal(f.store.inspect(f.sessionId).inputAccepting, false);
    assert.equal(f.store.receipt(operationId)?.state, "accepted");
    assert.equal(f.store.receipt(unrelated), undefined);
});

test("AP02.03 a mismatched cancel receipt cannot reopen admission or settle an unrelated operation", async t => {
    const f = setup(t);
    const operationId = randomUUID();
    const unrelated = randomUUID();
    const running = f.submit(operationId);
    f.setCancel({ operationId: unrelated, state: "cancelled" });
    await assert.rejects(f.service.cancel(f.sessionId, operationId), { code: "OperationConflict" });
    assert.equal(f.store.inspect(f.sessionId).phase, "cancelling");
    assert.equal(f.store.inspect(f.sessionId).inputAccepting, false);
    assert.equal(f.store.receipt(operationId)?.state, "accepted");
    assert.equal(f.store.receipt(unrelated), undefined);
    f.finish(operationId);
    assert.equal((await running).receipt.state, "succeeded");
});

test("AP02.03 tool receipts cannot overwrite an operation owned by another session", async t => {
    const f = setup(t);
    const other = randomUUID();
    f.service.open(other);
    const firstId = randomUUID();
    const secondId = randomUUID();
    const first = f.submit(firstId);
    const second = f.submit(secondId, other);
    const operationId = randomUUID();
    const source = { kind: "agent-runtime" as const, bridgeCallRef: { id: randomUUID(), version: "1", digest } };
    const receipt: OperationReceipt = { operationId, state: "succeeded", result: { owner: f.sessionId } };
    f.started[0].emit({ kind: "tool-result", attemptId: f.started[0].attemptId, operationId,
        payload: { source, toolCallId: "first-tool", receipt } });
    const before = f.store.inspect(other);
    assert.throws(() => f.started[1].emit({ kind: "tool-result", attemptId: f.started[1].attemptId, operationId,
        payload: { source, toolCallId: "other-tool", receipt: { operationId, state: "failed" } } }), { code: "OperationConflict" });
    assert.deepEqual(f.store.inspect(other), before);
    assert.deepEqual(f.store.receipt(operationId), receipt);
    f.finish(firstId);
    f.finish(secondId);
    await Promise.all([first, second]);
});

test("AP02.03 an ignored old attempt cannot claim ownership of a future authoritative operation", async t => {
    const f = setup(t);
    const other = randomUUID();
    f.service.open(other);
    const operationId = randomUUID();
    f.store.append(other, [{ kind: "settled", attemptId: randomUUID(), operationId,
        payload: { receipt: { operationId, state: "succeeded" } } }]);
    assert.equal(f.store.receipt(operationId), undefined);
    const running = f.submit(operationId);
    f.finish(operationId);
    assert.equal((await running).receipt.state, "succeeded");
    assert.equal(f.store.inspect(f.sessionId).phase, "idle");
    assert.equal(f.store.inspect(other).terminalReceipts.items.length, 0);
    assert.equal((await f.submit(operationId)).receipt.state, "succeeded");
    const otherId = randomUUID();
    const otherRunning = f.submit(otherId, other);
    assert.throws(() => f.started[1].emit({ kind: "tool-result", attemptId: f.started[1].attemptId, operationId,
        payload: { toolCallId: "fake-owner", source: { kind: "agent-runtime", bridgeCallRef: { id: randomUUID(), version: "1", digest } },
            receipt: { operationId, state: "cancelled" } } }), { code: "OperationConflict" });
    assert.equal(f.store.receipt(operationId)?.state, "succeeded");
    f.finish(otherId);
    await otherRunning;
    assert.equal(f.reopen().receipt(operationId)?.state, "succeeded");
});

test("AP02.03 cancel returns the first durable terminal result when runtime reports another terminal state", async t => {
    const f = setup(t);
    const operationId = randomUUID();
    const running = f.submit(operationId);
    const receipt: OperationReceipt = { operationId, state: "succeeded", result: { completed: true } };
    f.started[0].emit({ kind: "settled", attemptId: f.started[0].attemptId, operationId, payload: { receipt } });
    f.setCancel({ operationId, state: "cancelled" });
    assert.deepEqual(await f.service.cancel(f.sessionId, operationId), receipt);
    f.finish(operationId);
    assert.deepEqual((await running).receipt, receipt);
    assert.deepEqual(f.reopen().receipt(operationId), receipt);
});

for (const damage of ["middle-gap", "missing-tail", "wrong-session", "wrong-stream"] as const) {
    test(`AP02.06 index rebuild rejects ${damage} without publishing a new index`, async t => {
        const f = setup(t);
        const operationId = randomUUID();
        const running = f.submit(operationId);
        const first = f.started[0];
        first.emit({ kind: "text", attemptId: first.attemptId, operationId: randomUUID(), payload: { parentPromptOperationId: operationId, messageId: randomUUID(), text: "可检索的原文" } });
        f.finish(operationId);
        await running;
        const before = f.store.listHistory({ text: "可检索的原文" });
        const revision = f.store.historyIndexRevision();
        f.store.close();
        const db = new DatabaseSync(f.path);
        if (damage === "middle-gap") db.exec("DELETE FROM events WHERE kind = 'text'");
        else if (damage === "missing-tail") db.exec("DELETE FROM events WHERE sequence = (SELECT MAX(sequence) FROM events)");
        else db.prepare(`UPDATE events SET payload = json_set(payload, '$.${damage === "wrong-session" ? "sessionId" : "streamId"}', ?) WHERE kind = 'text'`).run(randomUUID());
        db.close();
        const reopened = f.reopen();
        assert.throws(() => reopened.rebuildIndex(), { code: "StateCorrupt" });
        assert.equal(reopened.historyIndexRevision(), revision);
        assert.deepEqual(reopened.listHistory({ text: "可检索的原文" }), before);
    });
}
