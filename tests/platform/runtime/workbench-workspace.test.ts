// F07/F09 产品组装：共享会话账本/栅栏、多会话 Pi 代理、终端尾部与根停止的真实组合回归。
// 受控 WorkbenchAgentSession 只替代模型循环；SessionService、TerminalService、F05 账本与协调器均为真实实现。

import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { mkdtempSync, realpathSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { ContractError } from "../../../packages/contracts/src/index.ts";
import type {
    OperationReceipt, RootOwnerBinding, SubmissionAssociation, TerminalTarget, Uuid,
} from "../../../packages/contracts/src/index.ts";
import { WorkbenchWorkspace } from "../../../packages/agent-runtime/src/workbench-workspace.ts";
import type { WorkbenchAgentSession, WorkbenchModeBinding, WorkbenchPromptIdentity } from "../../../packages/agent-runtime/src/pi-session.ts";
import { SessionEventStore } from "../../../packages/workspace-service/src/events.ts";
import type { SessionEventInput } from "../../../packages/workspace-service/src/events.ts";
import { workspaceRootOperationLedger } from "../../../packages/workspace-service/src/lifecycle/operation-ledger.ts";
import type {
    BoundRootControl, RootChildStop, RootDrainIntent, RootWriterReady, RootWriterStop,
} from "../../../packages/workspace-service/src/lifecycle/root-drain.ts";
import type { StopRootInput } from "../../../packages/workspace-service/src/lifecycle/shutdown.ts";
import { WorkspaceStore } from "../../../packages/workspace-service/src/store.ts";
import type { SessionModeResolver } from "../../../packages/workspace-service/src/sessions.ts";
import { TerminalService } from "../../../packages/workspace-service/src/terminals/service.ts";

const binding: RootOwnerBinding = {
    rootId: randomUUID(),
    restoreGeneration: randomUUID(),
    ownerId: randomUUID(),
    ownerEpoch: randomUUID(),
    userSid: "S-1-5-21-9-9-9-1001",
    hostAuthorityId: randomUUID(),
    authorityEpoch: randomUUID(),
    rootClaimId: randomUUID(),
};
const storeBinding = { rootId: binding.rootId, restoreGeneration: binding.restoreGeneration };

type SettledEvent = Extract<SessionEventInput, { kind: "settled" }>;

interface InflightPrompt {
    attemptId: Uuid;
    operationId: Uuid;
    resolve: (text: string) => void;
}

/** 受控代理：prompt 挂起直到 cancel；终态只经 settled 事件广播。 */
class ControlledAgentSession implements WorkbenchAgentSession {
    readonly sessionId = randomUUID();
    prompts: string[] = [];
    cancelCalls = 0;
    disposeCalls = 0;
    modeGuard?: (binding: WorkbenchModeBinding) => void;
    readonly #listeners = new Set<(event: SessionEventInput) => void>();
    #inflight: InflightPrompt | undefined;

    prompt(text: string, identity?: WorkbenchPromptIdentity): Promise<string> {
        if (this.#inflight !== undefined) throw new ContractError("OperationConflict");
        if (identity === undefined) throw new ContractError("InvalidInput");
        this.prompts.push(text);
        return new Promise<string>(resolve => {
            this.#inflight = { attemptId: identity.attemptId, operationId: identity.operationId, resolve };
        });
    }

    async cancel(): Promise<void> {
        this.cancelCalls += 1;
        const inflight = this.#inflight;
        if (inflight === undefined) return;
        this.#settle(inflight, { operationId: inflight.operationId, state: "cancelled" });
        inflight.resolve("");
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

    setModeGuard(guard: (binding: WorkbenchModeBinding) => void): void {
        this.modeGuard = guard;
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

interface ControlOptions {
    /** Simulate a Host that already persisted the final writer receipt. */
    durable?: boolean;
    stopCalls?: string[];
    readyCalls?: string[];
}

function control(workspaceClaimId: Uuid, target: TerminalTarget, options: ControlOptions = {}): BoundRootControl {
    const childClaimId = target.processClaimId;
    const processClaimIds = [workspaceClaimId, childClaimId].sort();
    const childStop: RootChildStop = {
        schemaVersion: 1,
        state: "children-stopped",
        stoppedProcessClaimIds: [childClaimId],
        unresolvedProcessClaimIds: [],
        stoppedTerminalTargets: [structuredClone(target)],
        unresolvedTerminalTargets: [],
        processRecordError: null,
    };
    const writerStop: RootWriterStop = {
        schemaVersion: 1,
        state: "writer-stopped",
        writerClaimId: workspaceClaimId,
        parentExited: true,
        exitCode: 0,
        jobEmpty: true,
        fenceError: null,
        processRecordError: null,
    };
    let intent: RootDrainIntent = {
        schemaVersion: 1,
        owner: structuredClone(binding),
        operationId: randomUUID(),
        workspaceClaimId,
        state: "draining",
        processClaimIds,
        terminalTargets: [structuredClone(target)],
        resourceClaimIds: [],
        ...(options.durable ? { childStop: structuredClone(childStop), writerStop: structuredClone(writerStop) } : {}),
    };
    const ready: RootWriterReady = { schemaVersion: 1, state: "writer-ready", writerClaimId: workspaceClaimId };
    const control: BoundRootControl = {
        owner: structuredClone(binding),
        workspaceClaimId,
        async dispatch(input: unknown): Promise<RootDrainIntent | RootChildStop | RootWriterStop | RootWriterReady> {
            const { name, operationId } = input as { name: string; operationId: Uuid };
            assert.equal(Object.keys(input as object).length, 2);
            options.stopCalls?.push(name);
            if (name === "root.beginDrain") {
                intent = { ...intent, operationId };
                return structuredClone(intent);
            }
            if (name === "root.queryDrain") {
                assert.equal(intent.operationId, operationId);
                return structuredClone(intent);
            }
            assert.equal(intent.operationId, operationId);
            if (name === "root.stopChildren" || name === "root.queryChildren") {
                intent = { ...intent, childStop: structuredClone(childStop) };
                return structuredClone(childStop);
            }
            if (name === "root.readyWriter") {
                options.readyCalls?.push(name);
                return structuredClone(ready);
            }
            if (name === "root.queryWriter") return structuredClone(writerStop);
            throw new ContractError("InvalidContract");
        },
        resolveCredential: async () => { throw new ContractError("CredentialExpired", "fixture credential unavailable"); },
        dispose(): void { /* in-memory fixture */ },
    };
    return control;
}

function stopInput(workspaceClaimId: Uuid, operationId: Uuid = randomUUID()): StopRootInput {
    return { owner: structuredClone(binding), workspaceClaimId, operationId };
}

async function* tailOutput(): AsyncGenerator<Uint8Array> {
    yield Buffer.from("tail output\n", "utf8");
}

interface Harness {
    workspace: WorkbenchWorkspace;
    store: SessionEventStore;
    operations: WorkspaceStore;
    terminals: TerminalService;
    target: TerminalTarget;
    workspaceClaimId: Uuid;
    close(): void;
}

function harness(options: ControlOptions & { mode?: SessionModeResolver } = {}): Harness {
    const directory = mkdtempSync(join(realpathSync.native(tmpdir()), "AgentLauncher-tests-workbench-workspace-"));
    const store = SessionEventStore.create(join(directory, "events.sqlite"), storeBinding);
    const operations = WorkspaceStore.create(join(directory, "workspace.sqlite"), storeBinding);
    const terminals = new TerminalService();
    const workspaceClaimId = randomUUID();
    const target: TerminalTarget = {
        rootId: binding.rootId,
        restoreGeneration: binding.restoreGeneration,
        terminalId: randomUUID(),
        terminalGeneration: 1,
        processClaimId: randomUUID(),
    };
    const workspace = new WorkbenchWorkspace({
        store,
        control: control(workspaceClaimId, target, options),
        terminals,
        ledger: workspaceRootOperationLedger(operations),
        ...(options.mode === undefined ? {} : { mode: options.mode }),
    });
    return {
        workspace, store, operations, terminals, target, workspaceClaimId,
        close() {
            try { workspace.close(); } finally {
                try { store.close(); } catch { /* already closed */ }
                try { operations.close(); } catch { /* already closed */ }
                rmSync(directory, { recursive: true, force: true });
            }
        },
    };
}

test("F09 workspace refuses a root control from another owner before admitting a session", () => {
    const directory = mkdtempSync(join(realpathSync.native(tmpdir()), "AgentLauncher-tests-workbench-owner-"));
    const store = SessionEventStore.create(join(directory, "events.sqlite"), storeBinding);
    const withSid = SessionEventStore.create(join(directory, "sid-events.sqlite"), { ...storeBinding, userSid: binding.userSid });
    const foreign = (owner: RootOwnerBinding): BoundRootControl => ({
        owner: structuredClone(owner),
        workspaceClaimId: randomUUID(),
        async dispatch(): Promise<RootDrainIntent | RootChildStop | RootWriterStop | RootWriterReady> {
            throw new ContractError("InvalidContract");
        },
        resolveCredential: async () => { throw new ContractError("CredentialExpired", "fixture credential unavailable"); },
        dispose(): void { /* in-memory fixture */ },
    });
    try {
        assert.throws(
            () => new WorkbenchWorkspace({ store, control: foreign({ ...binding, rootId: randomUUID() }) }),
            (error: unknown) => error instanceof ContractError && error.code === "OwnerIdentityMismatch",
        );
        assert.throws(
            () => new WorkbenchWorkspace({ store: withSid, control: foreign({ ...binding, userSid: "S-1-5-21-9-9-9-2002" }) }),
            (error: unknown) => error instanceof ContractError && error.code === "OwnerIdentityMismatch",
        );
    } finally {
        store.close();
        withSid.close();
        rmSync(directory, { recursive: true, force: true });
    }
});

test("AP16.04 workspace installs the current-mode guard on every attached session", () => {
    const bindingRef = { id: randomUUID(), version: "1", digest: "a".repeat(64) };
    let revision = 1;
    const f = harness({ mode: () => ({ revision, bindingRef }) });
    try {
        const session = new ControlledAgentSession();
        f.workspace.attach(session);
        assert.equal(typeof session.modeGuard, "function");
        session.modeGuard?.({ bindingRef, revision: 1 });
        revision = 2;
        assert.throws(
            () => session.modeGuard?.({ bindingRef, revision: 1 }),
            (error: unknown) => error instanceof ContractError && error.code === "ModeBindingStale",
        );
    } finally {
        f.close();
    }
});

test("AP12.04 workspace stop cancels every attached session and commits terminal tails before writer readiness", async () => {
    const calls: string[] = [];
    const ready: string[] = [];
    const f = harness({ stopCalls: calls, readyCalls: ready });
    try {
        const first = new ControlledAgentSession();
        const second = new ControlledAgentSession();
        f.workspace.attach(first);
        f.workspace.attach(second);
        f.terminals.attach({
            target: f.target, cols: 80, rows: 24, lastInputSequence: 0, resizeRevision: 0,
            inputFrozen: false, output: tailOutput(),
        });

        const firstOperation = randomUUID();
        const secondOperation = randomUUID();
        const firstPrompt = f.workspace.prompt(first.sessionId, {
            operationId: firstOperation, prompt: "first", submission: submission(first.sessionId, firstOperation),
        });
        const secondPrompt = f.workspace.prompt(second.sessionId, {
            operationId: secondOperation, prompt: "second", submission: submission(second.sessionId, secondOperation),
        });

        const outcome = await f.workspace.stopRoot(stopInput(f.workspaceClaimId));

        await firstPrompt;
        await secondPrompt;
        assert.equal(first.cancelCalls, 1);
        assert.equal(second.cancelCalls, 1);
        assert.equal(f.workspace.gate.closed, true);
        assert.deepEqual(outcome.unresolved, ["writer"]);
        assert.equal(outcome.writerReady, true);
        assert.equal(outcome.complete, false);
        assert.deepEqual(ready, ["root.readyWriter"]);
        assert.deepEqual(calls, ["root.beginDrain", "root.stopChildren", "root.readyWriter"]);
        assert.equal(f.terminals.snapshot(f.target).phase, "exited");
        assert.equal(f.workspace.snapshot(first.sessionId).phase, "idle");
        assert.equal(f.workspace.snapshot(second.sessionId).phase, "idle");
        assert.equal(f.workspace.snapshot(first.sessionId).terminalReceipts.items[0]?.state, "cancelled");
        assert.equal(f.workspace.snapshot(second.sessionId).terminalReceipts.items[0]?.state, "cancelled");

        // The fence is monotonic: a new operation is rejected without starting the agent.
        const blocked = randomUUID();
        await assert.rejects(
            f.workspace.prompt(first.sessionId, {
                operationId: blocked, prompt: "late", submission: submission(first.sessionId, blocked),
            }),
            (error: unknown) => error instanceof ContractError && error.code === "ResourceBusy",
        );
        assert.equal(first.prompts.length, 1);

        // The original operation remains a read-only replay after the fence closed.
        const replay = await f.workspace.prompt(first.sessionId, {
            operationId: firstOperation, prompt: "first", submission: submission(first.sessionId, firstOperation),
        });
        assert.equal(replay.resumed, true);
        assert.equal(replay.receipt.operationId, firstOperation);
        assert.equal(replay.receipt.state, "cancelled");
        assert.equal(first.prompts.length, 1);
    } finally {
        f.close();
    }
});

test("AP12.04 a durable writer receipt completes the stop without a live readiness acknowledgement", async () => {
    const ready: string[] = [];
    const f = harness({ durable: true, readyCalls: ready });
    try {
        f.terminals.attach({
            target: f.target, cols: 80, rows: 24, lastInputSequence: 0, resizeRevision: 0,
            inputFrozen: false, output: tailOutput(),
        });
        const outcome = await f.workspace.stopRoot(stopInput(f.workspaceClaimId));
        assert.equal(outcome.complete, true);
        assert.equal(outcome.writerReady, false);
        assert.deepEqual(outcome.unresolved, []);
        assert.deepEqual(ready, []);
        assert.equal(outcome.writerStop?.state, "writer-stopped");
    } finally {
        f.close();
    }
});

test("AP12.04 stopRootAndExit validates the public root tuple before fencing", async () => {
    const f = harness({ durable: true });
    try {
        const request = { rootId: binding.rootId, restoreGeneration: binding.restoreGeneration };
        await assert.rejects(
            f.workspace.stopRootAndExit({ ...request, rootId: randomUUID() }, randomUUID()),
            { code: "OwnerIdentityMismatch" },
        );
        await assert.rejects(
            f.workspace.stopRootAndExit({ ...request, restoreGeneration: randomUUID() }, randomUUID()),
            { code: "OwnerIdentityMismatch" },
        );
        assert.equal(f.workspace.gate.closed, false, "a foreign tuple must not fence the real root");
        await assert.rejects(
            f.workspace.stopRootAndExit({ rootId: "not-a-uuid", restoreGeneration: request.restoreGeneration }, randomUUID()),
            { code: "InvalidContract" },
        );
        assert.equal(f.workspace.gate.closed, false);

        f.terminals.attach({
            target: f.target, cols: 80, rows: 24, lastInputSequence: 0, resizeRevision: 0,
            inputFrozen: false, output: tailOutput(),
        });
        const outcome = await f.workspace.stopRootAndExit(request, randomUUID());
        assert.equal(outcome.complete, true);
        assert.equal(f.workspace.gate.closed, true);
    } finally {
        f.close();
    }
});

test("AP12.04 a stopped terminal without a tail owner keeps the writer unresolved", async () => {
    const ready: string[] = [];
    const f = harness({ readyCalls: ready });
    try {
        const outcome = await f.workspace.stopRoot(stopInput(f.workspaceClaimId));
        assert.equal(outcome.complete, false);
        assert.equal(outcome.writerReady, false);
        assert.ok(outcome.unresolved.includes(`terminal:${f.target.terminalId}`));
        assert.deepEqual(ready, []);
    } finally {
        f.close();
    }
});

test("AP12.04 stop replay is read-only and a different operation cannot reuse the fence", async () => {
    const calls: string[] = [];
    const f = harness({ durable: true, stopCalls: calls });
    try {
        f.terminals.attach({
            target: f.target, cols: 80, rows: 24, lastInputSequence: 0, resizeRevision: 0,
            inputFrozen: false, output: tailOutput(),
        });
        const input = stopInput(f.workspaceClaimId);
        const first = await f.workspace.stopRoot(input);
        assert.equal(first.complete, true);
        const before = calls.length;

        const replay = await f.workspace.stopRoot(input);
        assert.deepEqual(replay, first);
        assert.deepEqual(calls.slice(before), ["root.queryDrain"]);

        await assert.rejects(
            f.workspace.stopRoot(stopInput(f.workspaceClaimId)),
            (error: unknown) => error instanceof ContractError && error.code === "OperationConflict",
        );
    } finally {
        f.close();
    }
});

test("AP12.04 closing the workspace disposes every agent once and closes the shared store only when owned", () => {
    const f = harness();
    try {
        const first = new ControlledAgentSession();
        const second = new ControlledAgentSession();
        f.workspace.attach(first);
        f.workspace.attach(second);
        f.workspace.close();
        f.workspace.close();
        assert.equal(first.disposeCalls, 1);
        assert.equal(second.disposeCalls, 1);
        assert.equal(f.store.isClosed, false);
    } finally {
        f.close();
    }
});
