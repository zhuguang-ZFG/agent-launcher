// F07 崩溃恢复：无主活动会话冻结为 interrupted、旧批准过期、断线重投影与零重放。

import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { mkdtempSync, realpathSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test, { type TestContext } from "node:test";
import { canonicalize, SessionReceiver } from "../../../packages/contracts/src/index.ts";
import type { OperationReceipt, SubmissionAssociation, Uuid } from "../../../packages/contracts/src/index.ts";
import { SessionEventStore } from "../../../packages/workspace-service/src/events.ts";
import { recoverSessions } from "../../../packages/workspace-service/src/lifecycle/recovery.ts";
import { SessionService } from "../../../packages/workspace-service/src/sessions.ts";
import type { PromptRuntime } from "../../../packages/workspace-service/src/sessions.ts";

const binding = { rootId: "172f6310-4569-435d-9a22-c88dd4cc6f17", restoreGeneration: "44444444-4444-4444-8444-444444444444" };
const digest = "a".repeat(64);
const expiresAtUtc = "2026-12-09T00:00:00.000Z";

function setup(t: TestContext) {
    const directory = mkdtempSync(join(realpathSync(tmpdir()), "AgentLauncher-tests-f07-recovery-"));
    const path = join(directory, "sessions.sqlite");
    const stores: SessionEventStore[] = [];
    const start = () => {
        const store = SessionEventStore.create(path, binding);
        stores.push(store);
        return store;
    };
    const reopen = () => {
        const store = SessionEventStore.open(path, binding);
        stores.push(store);
        return store;
    };
    t.after(() => {
        for (const store of stores) {
            try { store.close(); } catch { /* already closed as a crash simulation */ }
        }
        rmSync(directory, { recursive: true, force: true });
    });
    return { start, reopen };
}

const runtime: PromptRuntime = {
    start: () => new Promise<OperationReceipt>(() => undefined),
    cancel: () => Promise.resolve(undefined),
};

function submissionOf(sessionId: Uuid, operationId: Uuid): SubmissionAssociation {
    return { sessionId, draftId: randomUUID(), draftRevision: 1, submittedContentDigest: digest, operationId };
}

test("AP16.02 a restarted host freezes an unowned running session without replaying it", async (t) => {
    const { start, reopen } = setup(t);
    const store = start();
    const service = new SessionService(store, runtime);
    const sessionId = randomUUID();
    service.open(sessionId);
    const operationId = randomUUID();
    const submission = submissionOf(sessionId, operationId);
    const running = service.submit({ sessionId, operationId, prompt: "烧录前核对", submission });
    const attemptId = store.inspect(sessionId).attemptId!;
    const approvalId = randomUUID();
    store.append(sessionId, [{
        kind: "approval", attemptId, operationId,
        payload: { approval: { approvalId, operationId, intentDigest: digest, expiresAtUtc, state: "pending" } },
    }]);
    const before = store.inspect(sessionId);
    assert.equal(before.phase, "running");
    assert.equal(before.pendingApprovals.items.length, 1);
    store.close();

    const recovered = reopen();
    assert.equal(recovered.inspect(sessionId).phase, "running");
    const report = recoverSessions(recovered);
    assert.deepEqual(report, [{ sessionId, from: "running", to: "interrupted" }]);
    const after = recovered.inspect(sessionId);
    assert.equal(after.phase, "interrupted");
    assert.equal(after.inputAccepting, false);
    assert.ok(after.admissionEpoch > before.admissionEpoch);
    assert.equal(after.attemptId, attemptId);
    assert.ok(after.currentOperations.items.some(receipt => receipt.operationId === operationId));
    assert.equal(after.terminalReceipts.items.length, 0);
    assert.equal(after.pendingApprovals.items.length, 0);
    const events = recovered.read(sessionId, before.cursor).events;
    assert.deepEqual(events.map(event => event.kind), ["approval", "state", "input-invalidated"]);
    assert.equal((events[0].payload as { approval: { state: string } }).approval.state, "expired");

    const second = recoverSessions(recovered);
    assert.deepEqual(second, []);
    assert.deepEqual(recovered.inspect(sessionId).cursor, after.cursor);

    const second_service = new SessionService(recovered, runtime);
    const nextId = randomUUID();
    await assert.rejects(second_service.submit({ sessionId, operationId: nextId, prompt: "继续", submission: submissionOf(sessionId, nextId) }),
        { code: "ResourceBusy" });
    running.catch(() => undefined);
});

test("AP02.06 a pre-crash client resyncs to the interrupted snapshot and old snapshots are rejected", (t) => {
    const { start, reopen } = setup(t);
    const store = start();
    const service = new SessionService(store, runtime);
    const sessionId = randomUUID();
    service.open(sessionId);
    const operationId = randomUUID();
    service.submit({ sessionId, operationId, prompt: "长任务", submission: submissionOf(sessionId, operationId) }).catch(() => undefined);
    const before = store.inspect(sessionId);
    const receiver = new SessionReceiver(before);
    store.close();

    const recovered = reopen();
    recoverSessions(recovered);
    const events = recovered.read(sessionId, before.cursor).events;
    assert.deepEqual(events.map(event => event.kind), ["state", "input-invalidated"]);
    receiver.receive(canonicalize(events[0]));
    assert.throws(() => receiver.receive(canonicalize(events[1])), { code: "CursorExpired" });
    assert.equal(receiver.connectionState, "resyncing");
    assert.throws(() => receiver.install(before), { code: "CursorExpired" });

    const after = recovered.inspect(sessionId);
    receiver.install(after);
    assert.equal(receiver.connectionState, "connected");
    assert.equal(receiver.snapshot.phase, "interrupted");
    assert.equal(receiver.inputAccepting, false);
});

test("AP02.06 recovery leaves idle sessions and authoritative receipts read-only", async (t) => {
    const { start, reopen } = setup(t);
    const store = start();
    const pending = new Map<Uuid, (receipt: OperationReceipt) => void>();
    const service = new SessionService(store, {
        start: input => new Promise<OperationReceipt>(resolve => pending.set(input.operationId, resolve)),
        cancel: ({ operationId }) => Promise.resolve({ operationId, state: "cancelled" }),
    });
    const sessionId = randomUUID();
    service.open(sessionId);
    const operationId = randomUUID();
    const running = service.submit({ sessionId, operationId, prompt: "完成", submission: submissionOf(sessionId, operationId) });
    pending.get(operationId)!({ operationId, state: "succeeded", result: { ok: true } });
    const done = await running;
    assert.equal(done.receipt.state, "succeeded");
    const before = store.inspect(sessionId);
    assert.equal(before.phase, "idle");
    store.close();

    const recovered = reopen();
    assert.deepEqual(recoverSessions(recovered), []);
    const after = recovered.inspect(sessionId);
    assert.deepEqual(after, before);
    assert.equal(recovered.receipt(operationId)!.state, "succeeded");
});

test("AP16.02 a session that crashed before its ready event recovers to idle", (t) => {
    const { start, reopen } = setup(t);
    const store = start();
    const sessionId = randomUUID();
    store.createSession(sessionId);
    assert.equal(store.inspect(sessionId).phase, "starting");
    store.close();

    const recovered = reopen();
    const report = recoverSessions(recovered);
    assert.deepEqual(report, [{ sessionId, from: "starting", to: "idle" }]);
    const state = recovered.inspect(sessionId);
    assert.equal(state.phase, "idle");
    assert.equal(state.inputAccepting, true);
    assert.equal(state.cursor.sequence, 1);
});
