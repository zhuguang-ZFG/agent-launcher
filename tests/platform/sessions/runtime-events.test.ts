// F07 运行时事件映射：模型子操作/工具/批准身份、退场 attempt 拒绝、断管回放与恢复时批准过期。
// 真实 SQLite + 受控 runtime，不访问模型或网络。

import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { mkdtempSync, realpathSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test, { type TestContext } from "node:test";
import { canonicalize, SessionReceiver } from "../../../packages/contracts/src/index.ts";
import type { ImmutableReference, OperationReceipt, SubmissionAssociation, Uuid } from "../../../packages/contracts/src/index.ts";
import type { SessionEventInput } from "../../../packages/workspace-service/src/events.ts";
import { SessionEventStore } from "../../../packages/workspace-service/src/events.ts";
import { recoverSessions } from "../../../packages/workspace-service/src/lifecycle/recovery.ts";
import { deriveModelChildOperationId, mapRuntimeEvent } from "../../../packages/workspace-service/src/runtime-events.ts";
import type { RuntimeEventContext } from "../../../packages/workspace-service/src/runtime-events.ts";
import { SessionService } from "../../../packages/workspace-service/src/sessions.ts";
import type { PromptRuntime } from "../../../packages/workspace-service/src/sessions.ts";

const binding = { rootId: "172f6310-4569-435d-9a22-c88dd4cc6f17", restoreGeneration: "44444444-4444-4444-8444-444444444444" };
const digest = "a".repeat(64);
const expiresAtUtc = "2026-12-09T00:00:00.000Z";

function setup(t: TestContext) {
    const directory = mkdtempSync(join(realpathSync(tmpdir()), "AgentLauncher-tests-f07-runtime-events-"));
    const path = join(directory, "sessions.sqlite");
    const stores: SessionEventStore[] = [];
    let store = SessionEventStore.create(path, binding);
    stores.push(store);
    const started: Array<Parameters<PromptRuntime["start"]>[0]> = [];
    const pending = new Map<Uuid, (receipt: OperationReceipt) => void>();
    const runtime: PromptRuntime = {
        start(input) {
            started.push(input);
            return new Promise(resolve => pending.set(input.operationId, resolve));
        },
        cancel: ({ operationId }) => Promise.resolve({ operationId, state: "cancelled" }),
    };
    const service = new SessionService(store, runtime);
    const sessionId = randomUUID();
    service.open(sessionId);
    const submission = (operationId: Uuid): SubmissionAssociation => ({
        sessionId, operationId, draftId: randomUUID(), draftRevision: 1, submittedContentDigest: digest,
    });
    const submit = (operationId: Uuid) => service.submit({
        sessionId, operationId, prompt: "核对串口配置", submission: submission(operationId),
    });
    const finish = (operationId: Uuid, receipt: OperationReceipt) => {
        pending.get(operationId)!(receipt);
        pending.delete(operationId);
    };
    const reopen = () => {
        store.close();
        store = SessionEventStore.open(path, binding);
        stores.push(store);
        return store;
    };
    t.after(() => {
        for (const opened of stores) {
            try { opened.close(); } catch { /* 已作为崩溃模拟关闭 */ }
        }
        rmSync(directory, { recursive: true, force: true });
    });
    return { store, service, sessionId, started, submit, finish, reopen };
}

function reference(): ImmutableReference {
    return { id: randomUUID(), version: "1", digest: "b".repeat(64) };
}

function identity(mapped: SessionEventInput): Uuid {
    if (!("operationId" in mapped)) assert.fail("expected an operation identity");
    return mapped.operationId;
}

test("F07 runtime event mapping assigns model-child and tool identities without reusing the parent prompt", async (t) => {
    const f = setup(t);
    const operationId = randomUUID();
    const running = f.submit(operationId);
    const attemptId = f.started[0].attemptId;
    const context: RuntimeEventContext = { sessionId: f.sessionId, attemptId, parentPromptOperationId: operationId };

    const text = mapRuntimeEvent({ ...context, event: { type: "text", attemptId, text: "UART1 配置完成" } });
    if (text.kind !== "text") assert.fail("expected text event");
    assert.notEqual(text.operationId, operationId);
    assert.equal(text.payload.parentPromptOperationId, operationId);
    assert.equal(text.operationId, deriveModelChildOperationId(operationId, 1));
    assert.deepEqual(Object.keys(text), ["kind", "attemptId", "operationId", "payload"]);
    assert.equal("sequence" in text, false);
    assert.equal("streamId" in text, false);
    assert.equal("eventId" in text, false);

    const repeated = mapRuntimeEvent({ ...context, event: { type: "text", attemptId, text: "UART1 配置完成" } });
    if (repeated.kind !== "text") assert.fail("expected text event");
    assert.equal(repeated.operationId, text.operationId);
    assert.notEqual(repeated.payload.messageId, text.payload.messageId);

    // 同一次模型生成的 text/candidate/terminal/usage 共享同一子操作；下一次请求由序号区分。
    const candidate = mapRuntimeEvent({ ...context, event: { type: "candidate", attemptId, candidateArtifactRef: reference() } });
    assert.equal(candidate.kind, "tool-candidate");
    assert.equal(identity(candidate), text.operationId);
    const terminal = mapRuntimeEvent({ ...context, event: { type: "model-terminal", attemptId, completionRef: reference() } });
    assert.equal(terminal.kind, "model-terminal");
    assert.equal(identity(terminal), text.operationId);
    const usage = mapRuntimeEvent({ ...context, event: { type: "model-usage", attemptId, usageEvidenceRef: reference() } });
    assert.equal(usage.kind, "model-usage");
    assert.equal(identity(usage), text.operationId);
    const secondRequest = mapRuntimeEvent({ ...context, event: { type: "text", attemptId, requestOrdinal: 2, text: "第二轮" } });
    assert.equal(secondRequest.kind, "text");
    assert.notEqual(identity(secondRequest), text.operationId);

    const toolOperationId = randomUUID();
    const source = { kind: "model" as const, sourceModelOperationId: text.operationId, parentPromptOperationId: operationId };
    const start = mapRuntimeEvent({ ...context, event: { type: "tool-start", attemptId, operationId: toolOperationId, source, toolCallId: "call-1", status: "running" } });
    if (start.kind !== "tool-start") assert.fail("expected tool-start event");
    assert.equal(start.operationId, toolOperationId);
    assert.deepEqual(start.payload.source, source);
    const update = mapRuntimeEvent({ ...context, event: { type: "tool-update", attemptId, operationId: toolOperationId, source, toolCallId: "call-1", status: "streaming" } });
    assert.equal(update.kind, "tool-update");
    const result = mapRuntimeEvent({ ...context, event: { type: "tool-result", attemptId, operationId: toolOperationId, source, toolCallId: "call-1", receipt: { operationId: toolOperationId, state: "succeeded", result: { bytes: 12 } } } });
    if (result.kind !== "tool-result") assert.fail("expected tool-result event");
    assert.equal(result.operationId, toolOperationId);
    assert.equal(result.payload.receipt.operationId, toolOperationId);
    assert.equal(new Set([text.operationId, operationId, toolOperationId]).size, 3);

    const state = mapRuntimeEvent({ ...context, event: { type: "state", attemptId, revision: 4, phase: "awaiting-approval" } });
    assert.equal(state.kind, "state");
    assert.equal(state.payload.phase, "awaiting-approval");

    const errorOperationId = randomUUID();
    const error = mapRuntimeEvent({ ...context, event: { type: "error", attemptId, operationId: errorOperationId, code: "ToolFailed", message: "工具执行失败", retryable: true } });
    if (error.kind !== "error") assert.fail("expected error event");
    assert.equal(error.operationId, errorOperationId);
    assert.equal(error.payload.code, "ToolFailed");
    assert.deepEqual(error.payload.receipt.error, {
        code: "ToolFailed", message: "工具执行失败", retryable: true, diagnosticId: error.payload.diagnosticId,
    });

    // 映射结果按 Store 编号写入；sequence/stream/eventId 等信封字段仍由 append 分配。
    const appended = f.store.append(f.sessionId, [text, candidate, terminal, usage, start, update, result]);
    assert.deepEqual(appended.map(event => event.kind),
        ["text", "tool-candidate", "model-terminal", "model-usage", "tool-start", "tool-update", "tool-result"]);
    assert.deepEqual(appended.map(event => event.sequence), [5, 6, 7, 8, 9, 10, 11]);

    // 旧 agent-runtime 来源、模型子操作复用父 prompt、工具操作复用模型/父身份均拒绝。
    assert.throws(() => mapRuntimeEvent({ ...context, event: { type: "tool-start", attemptId, operationId: toolOperationId,
        source: { kind: "agent-runtime", bridgeCallRef: reference() }, toolCallId: "call-2", status: "running" } }),
        { code: "InvalidContract" });
    assert.throws(() => mapRuntimeEvent({ ...context, event: { type: "text", attemptId, operationId, text: "冒充父操作" } }),
        { code: "InvalidContract" });
    assert.throws(() => mapRuntimeEvent({ ...context, event: { type: "tool-start", attemptId, operationId: text.operationId, source, toolCallId: "call-3", status: "running" } }),
        { code: "InvalidContract" });
    assert.throws(() => mapRuntimeEvent({ ...context, event: { type: "tool-start", attemptId, operationId: toolOperationId,
        source: { kind: "model", sourceModelOperationId: text.operationId, parentPromptOperationId: randomUUID() },
        toolCallId: "call-4", status: "running" } }),
        { code: "InvalidContract" });
    assert.throws(() => mapRuntimeEvent({ ...context, event: { type: "error", attemptId, operationId: randomUUID(), code: "NotAContractCode" } }),
        { code: "InvalidContract" });
    assert.throws(() => mapRuntimeEvent({ ...context, event: { type: "approval", attemptId, operationId: randomUUID(),
        approval: { approvalId: randomUUID(), operationId: toolOperationId, intentDigest: digest, expiresAtUtc, state: "pending" } } }),
        { code: "OperationConflict" });

    f.finish(operationId, { operationId, state: "succeeded" });
    await running;
});

test("F07 runtime event mapping drops late attempt events and preserves the first terminal receipt", async (t) => {
    const f = setup(t);
    const firstId = randomUUID();
    const running = f.submit(firstId);
    const first = f.started[0];
    const context: RuntimeEventContext = { sessionId: f.sessionId, attemptId: first.attemptId, parentPromptOperationId: firstId };
    first.emit(mapRuntimeEvent({ ...context, event: { type: "text", attemptId: first.attemptId, text: "首轮文本" } }));

    const firstReceipt: OperationReceipt = { operationId: firstId, state: "succeeded", result: { original: true } };
    f.finish(firstId, firstReceipt);
    await running;
    assert.deepEqual(f.store.receipt(firstId), firstReceipt);

    // 同 attempt 的迟到 settled 可映射，但权威回执保留第一次终态投影。
    const late = mapRuntimeEvent({ ...context, event: { type: "settled", attemptId: first.attemptId, receipt: { operationId: firstId, state: "cancelled" } } });
    if (late.kind !== "settled") assert.fail("expected settled event");
    first.emit(late);
    assert.deepEqual(f.store.receipt(firstId), firstReceipt);
    const terminal = f.store.inspect(f.sessionId).terminalReceipts.items.filter(item => item.operationId === firstId);
    assert.equal(terminal.length, 1);
    assert.deepEqual(terminal[0], firstReceipt);

    // 新 prompt 使第一个 attempt 退场：其事件在进入账本前即被拒绝。
    const secondId = randomUUID();
    const second = f.submit(secondId);
    const secondAttempt = f.started[1].attemptId;
    assert.notEqual(secondAttempt, first.attemptId);
    const secondContext: RuntimeEventContext = { sessionId: f.sessionId, attemptId: secondAttempt, parentPromptOperationId: secondId };
    const cursor = f.store.inspect(f.sessionId).cursor;
    assert.throws(() => mapRuntimeEvent({ ...secondContext, event: { type: "text", attemptId: first.attemptId, text: "迟到文本" } }),
        { code: "OperationConflict" });
    assert.throws(() => mapRuntimeEvent({ ...secondContext, event: { type: "settled", attemptId: first.attemptId,
        receipt: { operationId: firstId, state: "cancelled" } } }), { code: "OperationConflict" });
    assert.deepEqual(f.store.inspect(f.sessionId).cursor, cursor);
    assert.throws(() => mapRuntimeEvent({ ...secondContext, event: { type: "settled", attemptId: secondAttempt,
        receipt: { operationId: secondId, state: "running" } } }), { code: "InvalidContract" });

    f.finish(secondId, { operationId: secondId, state: "succeeded" });
    await second;
    assert.deepEqual(f.reopen().receipt(firstId), firstReceipt);
});

test("F07 runtime event mapping replays text tool and approval after reconnect without replaying tools", async (t) => {
    const f = setup(t);
    const operationId = randomUUID();
    const running = f.submit(operationId);
    const first = f.started[0];
    const attemptId = first.attemptId;
    const context: RuntimeEventContext = { sessionId: f.sessionId, attemptId, parentPromptOperationId: operationId };
    const early = f.store.serve(f.sessionId);

    const toolOperationId = randomUUID();
    const source = { kind: "model" as const, sourceModelOperationId: deriveModelChildOperationId(operationId, 1), parentPromptOperationId: operationId };
    const approvalId = randomUUID();
    f.store.append(f.sessionId, [
        mapRuntimeEvent({ ...context, event: { type: "text", attemptId, text: "配置 UART1" } }),
        mapRuntimeEvent({ ...context, event: { type: "tool-start", attemptId, operationId: toolOperationId, source, toolCallId: "call-1", status: "running" } }),
        mapRuntimeEvent({ ...context, event: { type: "tool-update", attemptId, operationId: toolOperationId, source, toolCallId: "call-1", status: "streaming" } }),
        mapRuntimeEvent({ ...context, event: { type: "tool-result", attemptId, operationId: toolOperationId, source, toolCallId: "call-1", receipt: { operationId: toolOperationId, state: "succeeded", result: { bytes: 12 } } } }),
        mapRuntimeEvent({ ...context, event: { type: "approval", attemptId,
            approval: { approvalId, operationId: toolOperationId, intentDigest: digest, expiresAtUtc, state: "pending" } } }),
    ]);
    const written = f.store.inspect(f.sessionId).cursor;

    // 断管重连：先回放已持久事件，再转实时；回放不写入任何新事件或第二份工具回执。
    const subscription = f.store.subscribe(f.sessionId, early.cursor);
    const replay = subscription.poll();
    assert.deepEqual(replay.map(event => event.kind), ["text", "tool-start", "tool-update", "tool-result", "approval"]);
    subscription.close();
    const repeated = f.store.read(f.sessionId, early.cursor).events;
    assert.deepEqual(repeated.map(event => event.eventId), replay.map(event => event.eventId));
    assert.deepEqual(repeated.map(event => event.sequence), replay.map(event => event.sequence));
    assert.deepEqual(f.store.inspect(f.sessionId).cursor, written);
    assert.deepEqual(f.store.receipt(toolOperationId), { operationId: toolOperationId, state: "succeeded", result: { bytes: 12 } });
    assert.equal(f.store.listHistory({ text: "配置 UART1" }).sessions.length, 1);

    const approvalEvent = repeated.find(event => event.kind === "approval");
    if (!approvalEvent || approvalEvent.kind !== "approval") assert.fail("expected replayed approval");
    assert.equal(approvalEvent.operationId, toolOperationId);
    assert.equal(approvalEvent.payload.approval.operationId, toolOperationId);

    const receiver = new SessionReceiver(early);
    for (const event of replay) receiver.receive(canonicalize(event));
    assert.equal(receiver.receive(canonicalize(replay[0])), "ignored");
    const snapshot = receiver.snapshot;
    assert.equal(snapshot.phase, "running");
    assert.equal(snapshot.pendingApprovals.items.length, 1);
    assert.equal(snapshot.pendingApprovals.items[0].operationId, toolOperationId);
    const tools = snapshot.terminalReceipts.items.filter(item => item.operationId === toolOperationId);
    assert.equal(tools.length, 1);
    assert.equal(tools[0].state, "succeeded");
    assert.equal(f.store.read(f.sessionId, early.cursor).events.length, replay.length);

    f.finish(operationId, { operationId, state: "succeeded" });
    await running;
});

test("F07 runtime event mapping expires approvals on recovery", (t) => {
    const f = setup(t);
    const operationId = randomUUID();
    const running = f.submit(operationId);
    running.catch(() => undefined);
    const attemptId = f.store.inspect(f.sessionId).attemptId!;
    const context: RuntimeEventContext = { sessionId: f.sessionId, attemptId, parentPromptOperationId: operationId };
    const approvalId = randomUUID();
    const mapped = mapRuntimeEvent({ ...context, event: { type: "approval", attemptId,
        approval: { approvalId, operationId, intentDigest: digest, expiresAtUtc, state: "pending" } } });
    const beforeApproval = f.store.inspect(f.sessionId).cursor;
    f.store.append(f.sessionId, [mapped]);

    const before = f.store.inspect(f.sessionId);
    assert.equal(before.pendingApprovals.items.length, 1);
    assert.equal(before.pendingApprovals.items[0].operationId, operationId);
    const appended = f.store.read(f.sessionId, beforeApproval).events;
    assert.equal(appended.length, 1);
    if (appended[0].kind !== "approval") assert.fail("expected approval event");
    assert.equal(appended[0].operationId, operationId);
    assert.deepEqual(appended[0].payload.approval,
        { approvalId, operationId, intentDigest: digest, expiresAtUtc, state: "pending" });

    const reopened = f.reopen();
    const report = recoverSessions(reopened);
    assert.deepEqual(report, [{ sessionId: f.sessionId, from: "running", to: "interrupted" }]);
    const after = reopened.inspect(f.sessionId);
    assert.equal(after.phase, "interrupted");
    assert.equal(after.attemptId, attemptId);
    assert.equal(after.inputAccepting, false);
    assert.equal(after.pendingApprovals.items.length, 0);
    const recoveryEvents = reopened.read(f.sessionId, beforeApproval).events;
    assert.deepEqual(recoveryEvents.map(event => event.kind), ["approval", "approval", "state", "input-invalidated"]);
    const expired = recoveryEvents[1];
    if (expired.kind !== "approval") assert.fail("expected expired approval");
    assert.equal(expired.operationId, operationId);
    assert.equal(expired.payload.approval.approvalId, approvalId);
    assert.equal(expired.payload.approval.operationId, operationId);
    assert.equal(expired.payload.approval.state, "expired");
    assert.deepEqual(recoverSessions(reopened), []);
});
