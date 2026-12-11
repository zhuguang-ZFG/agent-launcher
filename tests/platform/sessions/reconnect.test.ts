// F07 会话事件与断管重放：快照游标原子、回放→实时、慢消费者有界断开、分页同水位与接收端去重/缺口。

import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { mkdtempSync, realpathSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test, { type TestContext } from "node:test";
import { canonicalize, SessionReceiver } from "../../../packages/contracts/src/index.ts";
import type { OperationReceipt, Uuid } from "../../../packages/contracts/src/index.ts";
import { SessionEventStore } from "../../../packages/workspace-service/src/events.ts";
import { SessionService } from "../../../packages/workspace-service/src/sessions.ts";

const binding = { rootId: "172f6310-4569-435d-9a22-c88dd4cc6f17", restoreGeneration: "44444444-4444-4444-8444-444444444444" };
const sha = "a".repeat(64);

function setup(t: TestContext) {
    const directory = mkdtempSync(join(realpathSync(tmpdir()), "AgentLauncher-tests-f07-reconnect-"));
    const store = SessionEventStore.create(join(directory, "sessions.sqlite"), binding);
    t.after(() => {
        store.close();
        rmSync(directory, { recursive: true, force: true });
    });
    return store;
}

function succeeded(operationId: Uuid): OperationReceipt {
    return { operationId, state: "succeeded", result: { ok: true } };
}

test("AP02.06 a snapshot taken before subscribe still replays events written in between", (t) => {
    const store = setup(t);
    const sessionId = randomUUID();
    store.createSession(sessionId);
    store.append(sessionId, [{ kind: "ready", payload: { revision: 1, phase: "idle" } }]);
    const snapshot = store.serve(sessionId);
    assert.equal(snapshot.cursor.sequence, 1);

    const attemptId = randomUUID();
    const operationId = randomUUID();
    store.append(sessionId, [
        { kind: "state", attemptId, payload: { revision: 2, phase: "running" } },
        { kind: "accepted", attemptId, operationId, payload: { receipt: { operationId, state: "accepted" } } },
    ]);

    const subscription = store.subscribe(sessionId, snapshot.cursor);
    assert.equal(subscription.status, "live");
    const replay = subscription.poll();
    assert.deepEqual(replay.map(event => event.kind), ["state", "accepted"]);
    assert.equal(replay.at(-1)!.sequence, snapshot.cursor.sequence + 2);

    const approvalId = randomUUID();
    store.append(sessionId, [{
        kind: "approval", attemptId, operationId,
        payload: { approval: { approvalId, operationId, intentDigest: sha, expiresAtUtc: "2026-12-08T00:00:00.000Z", state: "pending" } },
    }]);
    assert.deepEqual(subscription.poll().map(event => event.kind), ["approval"]);
    subscription.close();
});

test("AP02.06 a slow subscriber disconnects with a recovery cursor instead of growing", (t) => {
    const store = setup(t);
    const sessionId = randomUUID();
    store.createSession(sessionId);
    store.append(sessionId, [{ kind: "ready", payload: { revision: 1, phase: "idle" } }]);
    const snapshot = store.serve(sessionId);

    const subscription = store.subscribe(sessionId, snapshot.cursor, 1);
    const attemptId = randomUUID();
    const operationId = randomUUID();
    store.append(sessionId, [
        { kind: "state", attemptId, payload: { revision: 2, phase: "running" } },
        { kind: "accepted", attemptId, operationId, payload: { receipt: { operationId, state: "accepted" } } },
    ]);
    assert.equal(subscription.status, "expired");
    const delivered = subscription.poll();
    assert.equal(delivered.length, 1);
    assert.equal(subscription.recoveryCursor.sequence, delivered.at(-1)!.sequence);

    const resumed = store.subscribe(sessionId, subscription.recoveryCursor);
    const remaining = resumed.poll();
    assert.equal(remaining.length, 1);
    assert.equal(remaining[0].kind, "accepted");
    assert.equal(remaining[0].sequence, delivered.at(-1)!.sequence + 1);
    resumed.close();
});

test("AP02.06 one client expiring does not disturb another live subscriber", (t) => {
    const store = setup(t);
    const sessionId = randomUUID();
    store.createSession(sessionId);
    store.append(sessionId, [{ kind: "ready", payload: { revision: 1, phase: "idle" } }]);
    const early = store.serve(sessionId);
    const attemptId = randomUUID();
    const slow = store.subscribe(sessionId, early.cursor, 1);
    const healthy = store.subscribe(sessionId, early.cursor);

    store.append(sessionId, [
        { kind: "state", attemptId, payload: { revision: 2, phase: "running" } },
        { kind: "state", attemptId, payload: { revision: 3, phase: "running" } },
    ]);
    assert.equal(slow.status, "expired");
    assert.equal(healthy.status, "live");
    assert.deepEqual(slow.poll().map(event => event.sequence), [2]);
    assert.deepEqual(healthy.poll().map(event => event.sequence), [2, 3]);
    assert.equal(slow.recoveryCursor.sequence, 2);

    const resumed = store.subscribe(sessionId, slow.recoveryCursor);
    assert.deepEqual(resumed.poll().map(event => event.sequence), [3]);
    store.append(sessionId, [{ kind: "state", attemptId, payload: { revision: 4, phase: "running" } }]);
    assert.deepEqual(healthy.poll().map(event => event.sequence), [4]);
    assert.deepEqual(resumed.poll().map(event => event.sequence), [4]);
    slow.close();
    healthy.close();
    resumed.close();
});

test("AP02.06 replay is contiguous, byte-bounded and never yields a gap to the receiver", (t) => {
    const store = setup(t);
    const sessionId = randomUUID();
    store.createSession(sessionId);
    store.append(sessionId, [{ kind: "ready", payload: { revision: 1, phase: "idle" } }]);
    const early = store.serve(sessionId);
    const attemptId = randomUUID();
    for (let index = 0; index < 12; index++) {
        store.append(sessionId, [{ kind: "state", attemptId, payload: { revision: index + 2, phase: "idle" } }]);
    }

    const receiver = new SessionReceiver(early);
    assert.throws(() => new SessionReceiver(early).receive(canonicalize(store.read(sessionId, early.cursor, { limit: 2 }).events[1])),
        { code: "EventGap" });

    let cursor = early.cursor;
    let applied = 0;
    let first = true;
    for (;;) {
        const page = store.read(sessionId, cursor, { limit: 3, maxBytes: 16 * 1024 });
        if (page.events.length === 0) break;
        for (const event of page.events) {
            if (first) {
                receiver.receive(canonicalize(event));
                assert.equal(receiver.receive(canonicalize(event)), "ignored");
                first = false;
            } else {
                receiver.receive(canonicalize(event));
            }
            applied++;
        }
        cursor = page.cursor;
    }
    assert.equal(applied, 12);
    assert.equal(receiver.snapshot.revision, 13);
});

test("F11 attach returns a bounded first page for an existing session with many receipts", (t) => {
    const store = setup(t);
    const sessionId = randomUUID();
    store.createSession(sessionId);
    store.append(sessionId, [{ kind: "ready", payload: { revision: 1, phase: "idle" } }]);
    const attemptId = randomUUID();
    store.append(sessionId, [{ kind: "state", attemptId, payload: { revision: 2, phase: "running" } }]);
    for (let index = 0; index < 130; index++) {
        const operationId = randomUUID();
        store.append(sessionId, [{ kind: "settled", attemptId, operationId, payload: { receipt: succeeded(operationId) } }]);
    }
    const service = new SessionService(store, {
        start: async () => { throw new Error("attach must not start a prompt"); },
        cancel: async () => undefined,
    });
    const attached = service.attach(sessionId, false);
    assert.equal(attached.created, false);
    assert.equal(attached.snapshot.terminalReceipts.items.length, 64);
    let next = attached.snapshot.terminalReceipts.nextPage;
    assert.ok(next);
    assert.deepEqual(next.atCursor, attached.snapshot.cursor);
    let total = attached.snapshot.terminalReceipts.items.length;
    while (next) {
        const page = service.page(next.ref, next.digest);
        total += page.items.length;
        next = page.nextPage;
    }
    assert.equal(total, 130);
    assert.ok(Buffer.byteLength(canonicalize(attached.snapshot), "utf8") <= 1024 * 1024);
});

test("AP02.06 terminal receipts past one page freeze at the same cursor and each frame stays bounded", (t) => {
    const store = setup(t);
    const sessionId = randomUUID();
    store.createSession(sessionId);
    store.append(sessionId, [{ kind: "ready", payload: { revision: 1, phase: "idle" } }]);
    const attemptId = randomUUID();
    store.append(sessionId, [{ kind: "state", attemptId, payload: { revision: 2, phase: "running" } }]);
    for (let index = 0; index < 130; index++) {
        const operationId = randomUUID();
        store.append(sessionId, [{ kind: "settled", attemptId, operationId, payload: { receipt: succeeded(operationId) } }]);
    }
    const snapshot = store.serve(sessionId, 50);
    assert.equal(snapshot.terminalReceipts.items.length, 50);
    const first = snapshot.terminalReceipts.nextPage;
    assert.ok(first);
    assert.deepEqual(first.atCursor, snapshot.cursor);
    const page = store.page(first.ref, first.digest);
    assert.equal(page.items.length, 50);
    assert.deepEqual(page.atCursor, snapshot.cursor);
    const last = page.nextPage;
    assert.ok(last);
    const page2 = store.page(last.ref, last.digest);
    assert.equal(page2.items.length, 30);
    assert.equal(page2.nextPage, undefined);
    assert.ok(Buffer.byteLength(canonicalize(snapshot), "utf8") <= 1024 * 1024);
    assert.ok(Buffer.byteLength(canonicalize(page), "utf8") <= 1024 * 1024);
    assert.throws(() => store.page(first.ref, last.digest), { code: "StateCorrupt" });
});
