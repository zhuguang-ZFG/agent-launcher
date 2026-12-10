// F07 会话准入：单在途 prompt、忙拒绝保留草稿、同 OperationId 回执、取消/迟到事件与输入代际同步。

import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { mkdtempSync, realpathSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test, { type TestContext } from "node:test";
import { canonicalize, SessionReceiver } from "../../../packages/contracts/src/index.ts";
import type { OperationReceipt, SubmissionAssociation, Uuid } from "../../../packages/contracts/src/index.ts";
import { SessionEventStore } from "../../../packages/workspace-service/src/events.ts";
import { SessionService } from "../../../packages/workspace-service/src/sessions.ts";
import type { PromptRuntime, SessionModeResolver } from "../../../packages/workspace-service/src/sessions.ts";

const binding = { rootId: "172f6310-4569-435d-9a22-c88dd4cc6f17", restoreGeneration: "44444444-4444-4444-8444-444444444444" };
const digestA = "a".repeat(64);
const digestB = "b".repeat(64);

function setup(t: TestContext, mode?: SessionModeResolver) {
    const directory = mkdtempSync(join(realpathSync(tmpdir()), "AgentLauncher-tests-f07-admission-"));
    const store = SessionEventStore.create(join(directory, "sessions.sqlite"), binding);
    const started: Array<{ sessionId: Uuid; attemptId: Uuid; operationId: Uuid; prompt: string; emit: (event: Parameters<PromptRuntime["start"]>[0]["emit"] extends (event: infer E) => void ? E : never) => void }> = [];
    const pending = new Map<Uuid, (receipt: OperationReceipt) => void>();
    const runtime: PromptRuntime = {
        start(input) {
            started.push(input);
            return new Promise(resolve => pending.set(input.operationId, resolve));
        },
        async cancel({ operationId }) {
            const receipt: OperationReceipt = { operationId, state: "cancelled" };
            pending.get(operationId)?.(receipt);
            pending.delete(operationId);
            return receipt;
        },
    };
    const service = new SessionService(store, runtime, undefined, mode);
    const sessionId = randomUUID();
    service.open(sessionId);
    t.after(() => {
        store.close();
        rmSync(directory, { recursive: true, force: true });
    });
    const submission = (operationId: Uuid, digest = digestA): SubmissionAssociation => ({
        sessionId, draftId: randomUUID(), draftRevision: 1, submittedContentDigest: digest, operationId,
    });
    const finish = (operationId: Uuid, receipt: OperationReceipt) => {
        pending.get(operationId)!(receipt);
        pending.delete(operationId);
    };
    return { store, service, sessionId, started, submission, finish };
}

test("AP02.02 two clients admit exactly one in-flight prompt and busy keeps the draft", async (t) => {
    const { store, service, sessionId, started, submission, finish } = setup(t);
    await assert.rejects(
        service.submit({ sessionId, operationId: randomUUID(), prompt: "坏提交", submission: submission(randomUUID()) }),
        (error: unknown) => (error as { code?: string }).code === "InvalidContract");
    assert.equal(started.length, 0);
    assert.equal(store.read(sessionId, service.snapshot(sessionId).cursor).events.length, 0);

    const operationId = randomUUID();
    const running = service.submit({ sessionId, operationId, prompt: "分析串口配置", submission: submission(operationId) });
    const admitted = service.snapshot(sessionId);
    assert.equal(admitted.phase, "running");
    assert.equal(admitted.inputAccepting, false);
    const secondId = randomUUID();
    await assert.rejects(
        service.submit({ sessionId, operationId: secondId, prompt: "second", submission: submission(secondId) }),
        { code: "ResourceBusy" });
    assert.equal(started.length, 1);
    assert.deepEqual(service.snapshot(sessionId).cursor, admitted.cursor);
    finish(operationId, { operationId, state: "succeeded", result: { ok: true } });
    const done = await running;
    assert.equal(done.receipt.state, "succeeded");
    assert.equal(done.receipt.result === undefined, false);
    assert.equal(service.snapshot(sessionId).phase, "idle");
});

test("AP02.02 duplicate operation ids query the original receipt and reject a different submission", async (t) => {
    const { service, sessionId, started, submission, finish } = setup(t);
    const operationId = randomUUID();
    const running = service.submit({ sessionId, operationId, prompt: "分析 UART", submission: submission(operationId) });
    const duplicate = await service.submit({ sessionId, operationId, prompt: "分析 UART", submission: submission(operationId) });
    assert.equal(duplicate.resumed, true);
    assert.equal(duplicate.receipt.state, "accepted");
    assert.equal(started.length, 1);
    await assert.rejects(service.submit({ sessionId, operationId, prompt: "另一份", submission: submission(operationId, digestB) }),
        { code: "OperationConflict" });
    finish(operationId, { operationId, state: "succeeded" });
    await running;
    const replay = await service.submit({ sessionId, operationId, prompt: "分析 UART", submission: submission(operationId) });
    assert.equal(replay.resumed, true);
    assert.equal(replay.receipt.state, "succeeded");
    assert.equal(started.length, 1);
});

test("AP16.04 a stale mode binding is rejected before admission or runtime start", async (t) => {
    const current = {
        revision: 2,
        bindingRef: { id: randomUUID(), version: "2", digest: "c".repeat(64) },
    };
    const { service, sessionId, started, submission, finish } = setup(t, () => current);
    const staleOperation = randomUUID();
    await assert.rejects(service.submit({
        sessionId, operationId: staleOperation, prompt: "旧模式输入", submission: submission(staleOperation),
        modeRevision: 1, modeBindingRef: { ...current.bindingRef, version: "1", digest: "d".repeat(64) },
    }), { code: "ModeBindingStale" });
    assert.equal(started.length, 0);
    assert.equal(service.snapshot(sessionId).phase, "idle");

    const operationId = randomUUID();
    const running = service.submit({
        sessionId, operationId, prompt: "当前模式输入", submission: submission(operationId),
        modeRevision: current.revision, modeBindingRef: current.bindingRef,
    });
    assert.equal(started.length, 1);
    finish(operationId, { operationId, state: "succeeded" });
    assert.equal((await running).receipt.state, "succeeded");
});

test("AP16.04 mode-bound prompt without a current projection fails closed", async (t) => {
    const { service, sessionId, started, submission } = setup(t);
    const operationId = randomUUID();
    await assert.rejects(service.submit({
        sessionId, operationId, prompt: "无模式投影", submission: submission(operationId),
        modeRevision: 0, modeBindingRef: { id: randomUUID(), version: "0", digest: "c".repeat(64) },
    }), { code: "ModeUnavailable" });
    await assert.rejects(service.submit({
        sessionId, operationId, prompt: "半套绑定", submission: submission(operationId),
        modeRevision: 0,
    }), { code: "InvalidContract" });
    assert.equal(started.length, 0);
});

test("AP02.03 a tool receipt settles only that operation and late attempts cannot revive a run", async (t) => {
    const { service, sessionId, started, submission, finish } = setup(t);
    const operationId = randomUUID();
    const toolOperationId = randomUUID();
    const running = service.submit({ sessionId, operationId, prompt: "读取工程", submission: submission(operationId) });
    const attemptId = started[0].attemptId;
    started[0].emit({
        kind: "tool-result", attemptId, operationId: toolOperationId,
        payload: {
            source: { kind: "agent-runtime", bridgeCallRef: { id: randomUUID(), version: "1", digest: "c".repeat(64) } },
            toolCallId: "call-1", receipt: { operationId: toolOperationId, state: "succeeded", result: { bytes: 12 } },
        },
    });
    const during = service.snapshot(sessionId);
    assert.equal(during.phase, "running");
    assert.ok(during.currentOperations.items.some(receipt => receipt.operationId === operationId));
    assert.ok(during.terminalReceipts.items.some(receipt => receipt.operationId === toolOperationId));
    finish(operationId, { operationId, state: "succeeded" });
    await running;

    const secondId = randomUUID();
    const second = service.submit({ sessionId, operationId: secondId, prompt: "再读取", submission: submission(secondId) });
    const newAttempt = started[1].attemptId;
    assert.notEqual(newAttempt, attemptId);
    started[0].emit({ kind: "text", attemptId, operationId: randomUUID(), payload: { parentPromptOperationId: operationId, messageId: randomUUID(), text: "迟到文本" } });
    assert.equal(service.snapshot(sessionId).phase, "running");
    finish(secondId, { operationId: secondId, state: "succeeded" });
    await second;
    assert.equal(started.length, 2);
});

test("AP02.03 cancel is an independent control that settles only on the authoritative receipt", async (t) => {
    const { service, sessionId, started, submission } = setup(t);
    const operationId = randomUUID();
    const running = service.submit({ sessionId, operationId, prompt: "长任务", submission: submission(operationId) });
    const receipt = await service.cancel(sessionId, operationId);
    assert.equal(receipt?.state, "cancelled");
    const settled = await running;
    assert.equal(settled.receipt.state, "cancelled");
    assert.equal(service.snapshot(sessionId).phase, "idle");
    assert.equal(started.length, 1);
    assert.deepEqual(await service.cancel(sessionId, operationId), receipt);
});

test("AP02.03 a failed attempt releases its input generation and keeps one receipt", async (t) => {
    const { store, service, sessionId, started, submission, finish } = setup(t);
    const initial = service.snapshot(sessionId);
    const operationId = randomUUID();
    const running = service.submit({ sessionId, operationId, prompt: "失败轮次", submission: submission(operationId) });
    assert.equal(service.snapshot(sessionId).inputAccepting, false);
    finish(operationId, { operationId, state: "failed", error: { code: "ToolFailed", message: "fixture failure", retryable: false, diagnosticId: randomUUID() } });
    const failed = await running;
    assert.equal(failed.receipt.state, "failed");

    const idle = service.snapshot(sessionId);
    assert.equal(idle.phase, "idle");
    assert.equal(idle.inputAccepting, true);
    assert.ok(idle.admissionEpoch > initial.admissionEpoch);
    const events = store.read(sessionId, initial.cursor).events;
    assert.equal(events.filter(event => event.kind === "settled").length, 1);

    const replay = await service.submit({ sessionId, operationId, prompt: "失败轮次", submission: submission(operationId) });
    assert.equal(replay.resumed, true);
    assert.equal(replay.receipt.state, "failed");
    assert.equal(started.length, 1);

    const nextId = randomUUID();
    const next = service.submit({ sessionId, operationId: nextId, prompt: "下一轮", submission: submission(nextId) });
    assert.equal(started.length, 2);
    assert.equal(service.snapshot(sessionId).phase, "running");
    finish(nextId, { operationId: nextId, state: "succeeded" });
    assert.equal((await next).receipt.state, "succeeded");
});

test("AP02.03 an interrupted attempt freezes input and never fabricates a terminal receipt", async (t) => {
    const { service, sessionId, started, submission, finish } = setup(t);
    const operationId = randomUUID();
    const running = service.submit({ sessionId, operationId, prompt: "结果未知", submission: submission(operationId) });
    finish(operationId, { operationId, state: "interrupted" });
    const unsettled = await running;
    assert.equal(unsettled.receipt.state, "interrupted");

    const frozen = service.snapshot(sessionId);
    assert.equal(frozen.phase, "interrupted");
    assert.equal(frozen.inputAccepting, false);
    const nextId = randomUUID();
    await assert.rejects(
        service.submit({ sessionId, operationId: nextId, prompt: "新轮次", submission: submission(nextId) }),
        { code: "ResourceBusy" });
    await assert.rejects(service.cancel(sessionId, operationId), { code: "OperationConflict" });
    assert.equal(started.length, 1);

    const replay = await service.submit({ sessionId, operationId, prompt: "结果未知", submission: submission(operationId) });
    assert.equal(replay.resumed, true);
    // The session projection stays interrupted; replay must not start the attempt again.
    assert.equal(service.snapshot(sessionId).phase, "interrupted");
    assert.equal(service.snapshot(sessionId).inputAccepting, false);
    assert.equal(started.length, 1);
});

test("AP12.07 input invalidation forces a receiver resync and advances the admission epoch", async (t) => {
    const { store, service, sessionId, started, submission, finish } = setup(t);
    const initial = service.snapshot(sessionId);
    const receiver = new SessionReceiver(initial);

    const operationId = randomUUID();
    const running = service.submit({ sessionId, operationId, prompt: "首轮", submission: submission(operationId) });
    const events = store.read(sessionId, initial.cursor).events;
    assert.deepEqual(events.map(event => event.kind), ["state", "accepted", "input-invalidated"]);
    receiver.receive(canonicalize(events[0]));
    receiver.receive(canonicalize(events[1]));
    assert.throws(() => receiver.receive(canonicalize(events[2])), { code: "CursorExpired" });
    assert.equal(receiver.connectionState, "resyncing");

    const busy = service.snapshot(sessionId);
    assert.equal(busy.inputAccepting, false);
    assert.ok(busy.admissionEpoch > initial.admissionEpoch);
    receiver.install(busy);
    assert.equal(receiver.connectionState, "connected");

    finish(operationId, { operationId, state: "succeeded" });
    await running;
    const after = store.read(sessionId, busy.cursor).events;
    assert.deepEqual(after.map(event => event.kind), ["settled", "state", "input-invalidated"]);
    receiver.receive(canonicalize(after[0]));
    receiver.receive(canonicalize(after[1]));
    assert.throws(() => receiver.receive(canonicalize(after[2])), { code: "CursorExpired" });
    const idle = service.snapshot(sessionId);
    assert.equal(idle.inputAccepting, true);
    assert.equal(idle.phase, "idle");
    assert.ok(idle.admissionEpoch > busy.admissionEpoch);
    assert.equal(started.length, 1);
});
