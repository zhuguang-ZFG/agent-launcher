// F09 会话宿主组合：真 SessionService/真适配器 + 受控 WorkbenchAgentSession（无模型、无网络）。

import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test, { type TestContext } from "node:test";
import { ContractError } from "../../../packages/contracts/src/index.ts";
import type { OperationReceipt, SubmissionAssociation, Uuid } from "../../../packages/contracts/src/index.ts";
import { WorkbenchSessionHost } from "../../../packages/agent-runtime/src/session-host.ts";
import type { WorkbenchAgentSession, WorkbenchPromptIdentity } from "../../../packages/agent-runtime/src/pi-session.ts";
import { SessionEventStore } from "../../../packages/workspace-service/src/events.ts";
import type { SessionEventInput } from "../../../packages/workspace-service/src/events.ts";

type SettledEvent = Extract<SessionEventInput, { kind: "settled" }>;

interface InflightPrompt {
    attemptId: Uuid;
    operationId: Uuid;
    resolve: (text: string) => void;
    reject: (error: unknown) => void;
}

/** 受控运行时：prompt 挂起直到测试显式 complete/cancel；终态只经 settled 事件广播。 */
class ControlledAgentSession implements WorkbenchAgentSession {
    readonly sessionId = randomUUID();
    readonly prompts: string[] = [];
    cancelCalls = 0;
    disposeCalls = 0;
    readonly #listeners = new Set<(event: SessionEventInput) => void>();
    #inflight: InflightPrompt | undefined;

    prompt(text: string, identity?: WorkbenchPromptIdentity): Promise<string> {
        if (this.#inflight !== undefined) {
            throw new ContractError("OperationConflict", "a prompt is already in flight");
        }
        if (identity === undefined) throw new ContractError("InvalidInput", "a prompt requires an identity");
        this.prompts.push(text);
        return new Promise<string>((resolve, reject) => {
            this.#inflight = { attemptId: identity.attemptId, operationId: identity.operationId, resolve, reject };
        });
    }

    /** 取消在同一调用栈内广播权威 cancelled 回执，再让 prompt 返回。 */
    async cancel(): Promise<void> {
        this.cancelCalls += 1;
        const inflight = this.#inflight;
        if (inflight === undefined) return;
        this.#settle(inflight, { operationId: inflight.operationId, state: "cancelled" });
        inflight.resolve("");
    }

    complete(state: "succeeded" | "failed" = "succeeded"): void {
        const inflight = this.#inflight;
        if (inflight === undefined) throw new Error("no prompt is in flight");
        this.#settle(inflight, {
            operationId: inflight.operationId,
            state,
            ...(state === "succeeded" ? { result: "done" } : { error: { code: "ProviderInterrupted", message: "fake failure", retryable: false, diagnosticId: randomUUID() } }),
        });
        inflight.resolve("done");
    }

    #settle(inflight: InflightPrompt, receipt: OperationReceipt): void {
        this.#inflight = undefined;
        const event: SettledEvent = {
            kind: "settled",
            attemptId: inflight.attemptId,
            operationId: inflight.operationId,
            payload: { receipt },
        };
        for (const listener of [...this.#listeners]) listener(event);
    }

    dispose(): void {
        this.disposeCalls += 1;
    }

    getMessages() {
        return [];
    }

    getActiveToolNames() {
        return [];
    }

    getLastAssistantText() {
        return undefined;
    }

    subscribe(listener: (event: SessionEventInput) => void): () => void {
        this.#listeners.add(listener);
        return () => { this.#listeners.delete(listener); };
    }
}

function submission(sessionId: Uuid, operationId: Uuid): SubmissionAssociation {
    return {
        sessionId,
        operationId,
        draftId: randomUUID(),
        draftRevision: 1,
        submittedContentDigest: "a".repeat(64),
    };
}

function harness(t: TestContext) {
    const directory = mkdtempSync(join(tmpdir(), "AgentLauncher-session-host-"));
    const store = SessionEventStore.create(join(directory, "sessions.sqlite"), {
        rootId: randomUUID(),
        restoreGeneration: randomUUID(),
    });
    const agent = new ControlledAgentSession();
    const host = new WorkbenchSessionHost({ store, session: agent });
    t.after(() => {
        if (!store.isClosed) store.close();
        rmSync(directory, { recursive: true, force: true });
    });
    return { agent, host, store };
}

test("host open is idempotent and never duplicates the ready event", t => {
    const { agent, host, store } = harness(t);

    const first = host.open({ title: "Session host" });
    const second = host.open();

    assert.equal(first.sessionId, agent.sessionId);
    assert.equal(first.phase, "idle");
    assert.equal(second.sessionId, agent.sessionId);
    assert.equal(second.revision, first.revision);
    assert.equal(second.phase, "idle");
    assert.equal(store.hasSession(agent.sessionId), true);
});

test("a single prompt settles once and reopens input", async t => {
    const { agent, host } = harness(t);
    host.open();
    const operationId = randomUUID();

    const pending = host.prompt({ operationId, prompt: "hello", submission: submission(agent.sessionId, operationId) });
    const running = host.snapshot();
    assert.equal(running.phase, "running");
    assert.equal(running.inputAccepting, false);

    agent.complete("succeeded");
    const result = await pending;

    assert.equal(result.resumed, false);
    assert.equal(result.receipt.operationId, operationId);
    assert.equal(result.receipt.state, "succeeded");
    const settled = host.snapshot();
    assert.equal(settled.phase, "idle");
    assert.equal(settled.inputAccepting, true);
    assert.deepEqual(settled.terminalReceipts.items.map(receipt => receipt.operationId), [operationId]);
});

test("a second prompt is rejected busy without starting the runtime or appending events", async t => {
    const { agent, host, store } = harness(t);
    host.open();
    const firstOperation = randomUUID();
    const secondOperation = randomUUID();

    const pending = host.prompt({
        operationId: firstOperation,
        prompt: "first",
        submission: submission(agent.sessionId, firstOperation),
    });
    const beforeBusy = host.snapshot();

    await assert.rejects(
        host.prompt({ operationId: secondOperation, prompt: "second", submission: submission(agent.sessionId, secondOperation) }),
        (error: unknown) => error instanceof ContractError && error.code === "ResourceBusy",
    );

    assert.equal(agent.prompts.length, 1);
    assert.equal(host.snapshot().revision, beforeBusy.revision);
    assert.equal(store.receipt(secondOperation), undefined);

    agent.complete("succeeded");
    await pending;
});

test("a cancellation that arrives before settlement is reported as the authoritative cancelled receipt", async t => {
    const { agent, host } = harness(t);
    host.open();
    const operationId = randomUUID();

    const pending = host.prompt({ operationId, prompt: "hello", submission: submission(agent.sessionId, operationId) });
    const settled = await host.cancel(operationId);

    assert.equal(agent.cancelCalls, 1);
    assert.notEqual(settled, undefined);
    assert.equal(settled?.operationId, operationId);
    assert.equal(settled?.state, "cancelled");

    const result = await pending;
    assert.equal(result.receipt.operationId, operationId);
    assert.equal(result.receipt.state, "cancelled");

    const snapshot = host.snapshot();
    assert.equal(snapshot.phase, "idle");
    assert.equal(snapshot.inputAccepting, true);
    assert.equal(snapshot.terminalReceipts.items.filter(receipt => receipt.operationId === operationId).length, 1);
});

test("close is idempotent, disposes the session and closes the store exactly once", t => {
    const { agent, host, store } = harness(t);
    host.open();

    host.close();
    host.close();

    assert.equal(agent.disposeCalls, 1);
    assert.equal(store.isClosed, true);
});
