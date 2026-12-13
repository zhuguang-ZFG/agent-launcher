// F07 8d 停止整根编排：准入线性化、并发取消去重、跨账本操作身份、丢失回执只读核对、
// 不完整集合不能成功、writer 最后退出；真实临时 SQLite，受控 runtime 不访问模型。

import assert from "node:assert/strict";
import { createHash, randomUUID } from "node:crypto";
import { mkdtempSync, realpathSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test, { type TestContext } from "node:test";
import { canonicalize, ContractError } from "../../../packages/contracts/src/index.ts";
import type {
    OperationReceipt, RootOwnerBinding, SubmissionAssociation, TerminalControlState, TerminalSnapshot, TerminalTarget,
    TerminalWriteRequest, Uuid,
} from "../../../packages/contracts/src/index.ts";
import { SessionEventStore } from "../../../packages/workspace-service/src/events.ts";
import { recoverSessions } from "../../../packages/workspace-service/src/lifecycle/recovery.ts";
import { workspaceRootOperationLedger } from "../../../packages/workspace-service/src/lifecycle/operation-ledger.ts";
import type { BoundRootControl, RootChildStop, RootDrainIntent, RootWriterReady, RootWriterStop } from "../../../packages/workspace-service/src/lifecycle/root-drain.ts";
import {
    RootAdmissionGate, ShutdownCoordinator, terminalTailWatermarks, workspaceTerminalTails,
} from "../../../packages/workspace-service/src/lifecycle/shutdown.ts";
import type { RootOperationLedger, StopRootInput, TerminalTail } from "../../../packages/workspace-service/src/lifecycle/shutdown.ts";
import { OperationDispatcher, type DispatcherOptions } from "../../../packages/workspace-service/src/operations/dispatcher.ts";
import { freezeOperationRequest } from "../../../packages/workspace-service/src/operations/digests.ts";
import type { CommittedTerminalWrite } from "../../../packages/workspace-service/src/operations/terminal.ts";
import type { AuthorizationBinding, OperationIntent, OperationRequest } from "../../../packages/workspace-service/src/operations/types.ts";
import { SessionService, type PromptRuntime } from "../../../packages/workspace-service/src/sessions.ts";
import { WorkspaceStore } from "../../../packages/workspace-service/src/store.ts";
import { TerminalService } from "../../../packages/workspace-service/src/terminals/service.ts";

const binding: RootOwnerBinding = {
    rootId: "172f6310-4569-435d-9a22-c88dd4cc6f17",
    restoreGeneration: "44444444-4444-4444-8444-444444444444",
    ownerId: "55555555-5555-4555-8555-555555555555",
    ownerEpoch: "66666666-6666-4666-8666-666666666666",
    userSid: "S-1-5-21-9-9-9-1001",
    hostAuthorityId: "77777777-7777-4777-8777-777777777777",
    authorityEpoch: "88888888-8888-4888-8888-888888888888",
    rootClaimId: "99999999-9999-4999-8999-999999999999",
};
const digest = "a".repeat(64);

/** ES2023-compatible stand-in for Promise.withResolvers (the repository targets ES2023). */
function deferred<T>() {
    let resolve!: (value: T | PromiseLike<T>) => void;
    let reject!: (reason?: unknown) => void;
    const promise = new Promise<T>((resolvePromise, rejectPromise) => {
        resolve = resolvePromise;
        reject = rejectPromise;
    });
    return { promise, resolve, reject };
}

function stopInput(claimId: Uuid, operationId: Uuid = randomUUID()): StopRootInput {
    return { owner: binding, workspaceClaimId: claimId, operationId };
}

function terminalTarget(): TerminalTarget {
    return {
        rootId: binding.rootId, restoreGeneration: binding.restoreGeneration,
        terminalId: randomUUID(), terminalGeneration: 1, processClaimId: randomUUID(),
    };
}

interface AuthorityOptions {
    dropBegin?: boolean;
    dropStop?: boolean;
    dropWriter?: boolean;
    children?: "stopped" | "unresolved" | "none";
    writer?: "stopped" | "unresolved";
}

/** In-memory Host double in the style of tests/platform/host/root-drain.test.ts. */
function authority(t: TestContext, claimId: Uuid, target?: TerminalTarget, options: AuthorityOptions = {}) {
    const requests: string[] = [];
    const childClaims = target ? [target.processClaimId] : [randomUUID()];
    let intent: RootDrainIntent | undefined;
    let childStop: RootChildStop | undefined;
    let writerStop: RootWriterStop | undefined;
    let writerReady = false;
    let writerExited = false;
    let childEffects = 0;
    let writerEffects = 0;
    const stopWriter = () => {
        assert.equal(childStop?.state, "children-stopped", "writer stop requires a complete child receipt");
        if (!writerStop) {
            writerEffects++;
            writerStop = options.writer === "unresolved"
                ? {
                    schemaVersion: 1, state: "writer-unresolved", writerClaimId: claimId, parentExited: false,
                    exitCode: null, jobEmpty: false, fenceError: "OwnerRecoveryRequired", processRecordError: null,
                }
                : {
                    schemaVersion: 1, state: "writer-stopped", writerClaimId: claimId, parentExited: true,
                    exitCode: 0, jobEmpty: true, fenceError: null, processRecordError: null,
                };
            intent!.writerStop = structuredClone(writerStop);
        }
        return structuredClone(writerStop);
    };
    const control: BoundRootControl = {
        owner: structuredClone(binding),
        workspaceClaimId: claimId,
        async dispatch(input: unknown): Promise<RootDrainIntent | RootChildStop | RootWriterStop | RootWriterReady> {
            assert.equal(Object.keys(input as object).length, 2);
            const { name, operationId } = input as { name: string; operationId: string };
            assert.ok(["root.beginDrain", "root.queryDrain", "root.stopChildren", "root.queryChildren",
                "root.readyWriter", "root.stopWriter", "root.queryWriter"].includes(name), `unexpected ${name}`);
            requests.push(name);
            // Once the Host has confirmed the writer stop, the writer process is gone; the root
            // pipe's `RequireRootControlWorkspace` rejects every further command.
            if (writerExited) throw new ContractError("OperationConflict");
            if (name === "root.beginDrain") {
                if (!intent) {
                    intent = {
                        schemaVersion: 1, owner: structuredClone(binding), operationId, workspaceClaimId: claimId,
                        state: "draining", processClaimIds: [claimId, ...childClaims].sort(),
                        terminalTargets: target ? [structuredClone(target)] : [], resourceClaimIds: [],
                    };
                }
                assert.equal(intent.operationId, operationId);
                assert.deepEqual(intent.owner, binding);
                if (options.dropBegin) throw new ContractError("HostAuthorityUnavailable");
                return structuredClone(intent);
            }
            assert.ok(intent, `${name} requires a persisted intent`);
            assert.equal(intent.operationId, operationId);
            if (name === "root.queryDrain") return structuredClone(intent);
            if (name === "root.stopChildren") {
                childEffects++;
                const mode = options.children ?? "stopped";
                if (mode === "stopped") {
                    childStop = {
                        schemaVersion: 1, state: "children-stopped",
                        stoppedProcessClaimIds: [...childClaims].sort(), unresolvedProcessClaimIds: [],
                        stoppedTerminalTargets: target ? [structuredClone(target)] : [],
                        unresolvedTerminalTargets: [], processRecordError: null,
                    };
                } else if (mode === "unresolved") {
                    childStop = {
                        schemaVersion: 1, state: "children-unresolved",
                        stoppedProcessClaimIds: [], unresolvedProcessClaimIds: [...childClaims].sort(),
                        stoppedTerminalTargets: [], unresolvedTerminalTargets: target ? [structuredClone(target)] : [],
                        processRecordError: null,
                    };
                }
                if (childStop) intent.childStop = structuredClone(childStop);
                if (options.dropStop) throw new ContractError("HostAuthorityUnavailable");
                if (!childStop) throw new ContractError("OperationConflict");
                return structuredClone(childStop);
            }
            if (name === "root.queryChildren") {
                if (!childStop) throw new ContractError("OperationConflict");
                return structuredClone(childStop);
            }
            if (name === "root.readyWriter") {
                // Readiness is non-durable: the Host stops the writer only after this reply has
                // been consumed and the peer has closed. No receipt exists to query here.
                assert.equal(childStop?.state, "children-stopped", "writer readiness requires a complete child receipt");
                writerReady = true;
                if (options.dropWriter) throw new ContractError("HostAuthorityUnavailable");
                // The Host stops the writer after this ACK is consumed and the peer closes.
                writerExited = true;
                return { schemaVersion: 1, state: "writer-ready", writerClaimId: claimId } satisfies RootWriterReady;
            }
            if (name === "root.stopWriter") {
                const receipt = stopWriter();
                if (options.dropWriter) throw new ContractError("HostAuthorityUnavailable");
                return receipt;
            }
            if (name === "root.queryWriter") {
                if (!writerStop) throw new ContractError("OperationConflict");
                return structuredClone(writerStop);
            }
            throw new ContractError("InvalidContract");
        },
        resolveCredential: async () => { throw new ContractError("CredentialExpired", "fixture credential unavailable"); },
        dispose(): void { /* in-memory double */ },
    };
    t.after(() => undefined);
    return {
        control, requests, childEffects: () => childEffects, writerEffects: () => writerEffects,
        /** The Host stops the writer after the ready peer has closed; the writer cannot observe it. */
        stopWriterAfterReady() {
            assert.equal(writerReady, true, "the Host only stops a writer that reported readiness");
            return stopWriter();
        },
    };
}

interface SessionOptions {
    holdCancel?: boolean;
}

function openSessions(t: TestContext, options: SessionOptions = {}) {
    const directory = mkdtempSync(join(realpathSync(tmpdir()), "AgentLauncher-tests-f07-shutdown-"));
    const path = join(directory, "sessions.sqlite");
    const stores: SessionEventStore[] = [SessionEventStore.create(path, binding)];
    const store = () => stores[stores.length - 1];
    const started: Array<Parameters<PromptRuntime["start"]>[0]> = [];
    const pending = new Map<Uuid, (receipt: OperationReceipt) => void>();
    const order: string[] = [];
    let cancelCalls = 0;
    let releaseCancel: (() => void) | undefined;
    const runtime: PromptRuntime = {
        start(input) {
            started.push(input);
            return new Promise(resolve => pending.set(input.operationId, resolve));
        },
        async cancel({ operationId }) {
            cancelCalls++;
            order.push("cancel");
            if (options.holdCancel) await new Promise<void>(resolve => { releaseCancel = resolve; });
            return { operationId, state: "cancelled" };
        },
    };
    const gate = new RootAdmissionGate();
    const service = new SessionService(store(), runtime, gate);
    const sessionId = randomUUID();
    service.open(sessionId);
    t.after(() => {
        for (const item of stores) {
            try { item.close(); } catch { /* already closed as a crash simulation */ }
        }
        rmSync(directory, { recursive: true, force: true });
    });
    const submission = (operationId: Uuid): SubmissionAssociation => ({
        sessionId, draftId: randomUUID(), draftRevision: 1, submittedContentDigest: digest, operationId,
    });
    const submit = (operationId: Uuid) => service.submit({ sessionId, operationId, prompt: "核对工程", submission: submission(operationId) });
    const finish = (operationId: Uuid, receipt: OperationReceipt = { operationId, state: "succeeded" }) => {
        pending.get(operationId)!(receipt);
        pending.delete(operationId);
    };
    const reopen = () => {
        store().close();
        stores.push(SessionEventStore.open(path, binding));
        return store();
    };
    const release = () => {
        if (!releaseCancel) throw new Error("cancel was not held");
        releaseCancel();
    };
    return {
        path, store, gate, service, sessionId, started, order, submission, submit, finish, reopen, release,
        cancelCalls: () => cancelCalls,
    };
}

function coordinator(store: SessionEventStore, service: SessionService, gate: RootAdmissionGate,
    control: BoundRootControl, extra: { tail?: TerminalTail; ledger?: RootOperationLedger; omitLedger?: boolean } = {}): ShutdownCoordinator {
    const { tail, ledger, omitLedger = false } = extra;
    const emptyLedger: RootOperationLedger = {
        holds: () => false,
        pending: () => [],
        cancel: () => { throw new Error("empty ledger has no pending operations"); },
    };
    return new ShutdownCoordinator({ control, gate, sessions: store, service,
        ...(tail ? { tail } : {}), ...(omitLedger ? {} : { ledger: ledger ?? emptyLedger }) });
}

test("AP12.04 missing F05 ledger keeps the persisted root drain unresolved and writer alive", { timeout: 20_000 }, async t => {
    const f = openSessions(t);
    const claimId = randomUUID();
    const host = authority(t, claimId);
    const control = coordinator(f.store(), f.service, f.gate, host.control, { omitLedger: true });
    const operationId = randomUUID();

    const outcome = await control.stop(stopInput(claimId, operationId));

    assert.equal(outcome.complete, false);
    assert.ok(outcome.unresolved.includes("operation-ledger-unavailable"));
    assert.equal(f.gate.closed, true);
    assert.deepEqual(host.requests, ["root.beginDrain"]);
    assert.equal(host.childEffects(), 0);
    assert.equal(host.writerEffects(), 0);
    const intent = await host.control.dispatch({ name: "root.queryDrain", operationId }) as RootDrainIntent;
    assert.equal(intent.state, "draining");
    assert.equal(intent.childStop, undefined);
});

test("AP12.04 stopRootAndExit fences admission synchronously before the first await", { timeout: 20_000 }, async t => {
    const f = openSessions(t);
    const claimId = randomUUID();
    const host = authority(t, claimId);
    const control = coordinator(f.store(), f.service, f.gate, host.control);

    const replayed = randomUUID();
    const first = f.submit(replayed);
    f.finish(replayed);
    await first;

    const stopping = control.stop(stopInput(claimId));
    assert.equal(f.gate.closed, true);
    assert.throws(() => f.service.open(randomUUID()), { code: "ResourceBusy" });
    const blocked = randomUUID();
    await assert.rejects(f.submit(blocked), { code: "ResourceBusy" });
    assert.equal(f.started.length, 1);

    const outcome = await stopping;
    assert.equal(outcome.complete, false);
    assert.equal(outcome.writerReady, true);
    assert.deepEqual(outcome.unresolved, ["writer"]);
    assert.deepEqual(host.requests, ["root.beginDrain", "root.stopChildren", "root.readyWriter"]);

    // The original operation still replays read-only after the fence closed.
    const again = await f.service.submit({
        sessionId: f.sessionId, operationId: replayed, prompt: "核对工程", submission: f.submission(replayed),
    });
    assert.equal(again.resumed, true);
    assert.equal(again.receipt.state, "succeeded");
    assert.equal(f.started.length, 1);
});

test("AP12.04 concurrent user cancel and shutdown share one cancel and keep the first terminal state", { timeout: 20_000 }, async t => {
    const f = openSessions(t, { holdCancel: true });
    const claimId = randomUUID();
    const host = authority(t, claimId);
    const control = coordinator(f.store(), f.service, f.gate, host.control);

    const operationId = randomUUID();
    const running = f.submit(operationId);
    const userCancel = f.service.cancel(f.sessionId, operationId);
    const stopping = control.stop(stopInput(claimId));
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(f.cancelCalls(), 1);
    assert.equal((await Promise.resolve(f.gate.closed)), true);

    f.release();
    assert.equal((await userCancel)?.state, "cancelled");
    const outcome = await stopping;
    assert.equal(f.cancelCalls(), 1);
    assert.equal(outcome.complete, false);
    assert.equal(outcome.writerReady, true);
    assert.deepEqual(outcome.unresolved, ["writer"]);

    // A late successful start cannot overwrite the first durable terminal state or reopen input.
    f.finish(operationId, { operationId, state: "succeeded" });
    assert.equal((await running).receipt.state, "cancelled");
    assert.equal(f.store().receipt(operationId)?.state, "cancelled");
    const state = f.store().inspect(f.sessionId);
    assert.equal(state.phase, "idle");
    assert.equal(state.inputAccepting, false);
    await assert.rejects(f.submit(randomUUID()), { code: "ResourceBusy" });
});

test("AP12.04 cross-ledger operation ids are rejected before any Host exchange", { timeout: 20_000 }, async t => {
    const f = openSessions(t);
    const claimId = randomUUID();
    const host = authority(t, claimId);
    const ledgerId = randomUUID();
    const ledger: RootOperationLedger = {
        holds: operationId => operationId === ledgerId,
        pending: () => [],
        cancel: () => { throw new Error("must not cancel"); },
    };
    const control = coordinator(f.store(), f.service, f.gate, host.control, { ledger });

    const settledId = randomUUID();
    const first = f.submit(settledId);
    f.finish(settledId);
    await first;
    await assert.rejects(control.stop(stopInput(claimId, settledId)), { code: "OperationConflict" });

    const runningId = randomUUID();
    const running = f.submit(runningId);
    await assert.rejects(control.stop(stopInput(claimId, runningId)), { code: "OperationConflict" });
    await assert.rejects(control.stop(stopInput(claimId, ledgerId)), { code: "OperationConflict" });
    assert.deepEqual(host.requests, []);
    assert.equal(f.gate.closed, false);

    // Rejected conflicts leave ordinary admission untouched.
    f.finish(runningId);
    await running;
    const next = randomUUID();
    const admitted = f.submit(next);
    f.finish(next);
    await admitted;
    assert.equal(f.started.length, 3);

    // The first legitimate shutdown freezes its tuple; a foreign tuple or digest is a conflict.
    const frozenId = randomUUID();
    const firstStop = await control.stop(stopInput(claimId, frozenId));
    assert.equal(firstStop.complete, false);
    assert.equal(firstStop.writerReady, true);
    const exchanged = [...host.requests];
    await assert.rejects(control.stop({ ...stopInput(claimId, frozenId), owner: { ...binding, ownerId: randomUUID() } }),
        { code: "OperationConflict" });
    assert.deepEqual(host.requests, exchanged);
    // The same tuple replays read-only: no second begin, child stop or writer readiness.
    // The ready writer is already gone, so its root pipe rejects the query; only the surviving
    // Host record can answer, not this writer process.
    const replay = await control.stop(stopInput(claimId, frozenId));
    assert.equal(replay.complete, false);
    assert.ok(replay.errors.includes("OperationConflict"));
    assert.deepEqual(host.requests.slice(exchanged.length), ["root.queryDrain"]);
    assert.equal(host.requests.filter(name => name === "root.beginDrain").length, 1);
    assert.equal(host.requests.filter(name => name === "root.readyWriter").length, 1);
    assert.equal(host.childEffects(), 1);
    assert.equal(host.writerEffects(), 0);

    // The Host still publishes the durable receipt after the writer exited; the native
    // `InspectRootDrainWriter` harness reads it from the surviving Host.
    assert.equal(host.stopWriterAfterReady().state, "writer-stopped");
    assert.equal(host.writerEffects(), 1);
});

test("AP12.04 a durable F05 ledger settles pre-dispatch work before the writer stops", { timeout: 20_000 }, async t => {
    const f = openSessions(t);
    const claimId = randomUUID();
    const host = authority(t, claimId);
    const directory = mkdtempSync(join(realpathSync(tmpdir()), "AgentLauncher-tests-f07-ledger-"));
    const workspace = WorkspaceStore.create(join(directory, "workspace.sqlite"),
        { rootId: binding.rootId, restoreGeneration: binding.restoreGeneration });
    t.after(() => { workspace.close(); rmSync(directory, { recursive: true, force: true }); });
    workspace.transaction(state => state.policies.push({
        scopeId: "native-test", epoch: 1, grantVersion: 1, principals: ["fixture-operator"],
        allowedCapabilities: ["counter.increment"], allowedResourceKeys: ["counter"],
        revokedSources: [], revokedCapabilities: [], canRead: true, canDispatch: true,
    }));

    let enter!: () => void;
    let release!: () => void;
    const entered = new Promise<void>(resolve => { enter = resolve; });
    const held = new Promise<void>(resolve => { release = resolve; });
    let effects = 0;
    const at = "2026-12-09T12:00:00.000Z";
    const dispatcher = new OperationDispatcher(workspace, {
        now: () => at,
        checkCurrent: () => ({ definitionDigest: "a".repeat(64), configurationDigest: "b".repeat(64),
            resourceKeys: ["counter"], preconditions: {} }),
        effect: input => { effects++; return { operationId: input.operationId, state: "succeeded" }; },
        beforeAdmission: async () => { enter(); await held; },
    });
    const operationId = randomUUID();
    const submission = dispatcher.submit({ binding, scopeId: "native-test", actor: "fixture-operator" }, {
        operationId,
        intent: { name: "counter.increment", parameters: {}, resourceKeys: ["counter"],
            definitionDigest: "a".repeat(64), configurationDigest: "b".repeat(64), preconditions: {} },
        authorizationBinding: { kind: "scope-grant", scopeId: "native-test", grantVersion: 1, approvedEpoch: 1 },
    });
    submission.catch(() => undefined);
    await entered;

    const ledger = workspaceRootOperationLedger(workspace, () => at);
    const control = coordinator(f.store(), f.service, f.gate, host.control, { ledger });
    const outcome = await control.stop(stopInput(claimId));

    assert.equal(effects, 0);
    assert.equal(workspace.read().operations[0].receipt.state, "cancelled");
    assert.deepEqual(ledger.pending(), []);
    assert.equal(outcome.complete, false);
    assert.equal(outcome.writerReady, true);
    assert.deepEqual(outcome.unresolved, ["writer"]);
    assert.deepEqual(host.requests, ["root.beginDrain", "root.stopChildren", "root.readyWriter"]);
    release();
    assert.deepEqual(await submission, { operationId, state: "cancelled" });
});

test("AP12.04 a fresh foreign tuple neither fences the root nor sends a Host command", { timeout: 20_000 }, async t => {
    const f = openSessions(t);
    const claimId = randomUUID();
    const host = authority(t, claimId);
    const control = coordinator(f.store(), f.service, f.gate, host.control);
    await assert.rejects(control.stop({ owner: { ...binding, ownerId: randomUUID() }, workspaceClaimId: claimId,
        operationId: randomUUID() }), { code: "OwnerIdentityMismatch" });
    await assert.rejects(control.stop({ owner: binding, workspaceClaimId: randomUUID(),
        operationId: randomUUID() }), { code: "OwnerIdentityMismatch" });
    assert.equal(f.gate.closed, false);
    assert.deepEqual(host.requests, []);
    const outcome = await control.stop(stopInput(claimId));
    assert.equal(outcome.complete, false);
    assert.equal(outcome.writerReady, true);
    assert.equal(f.gate.closed, true);
});

test("AP12.04 a lost begin acknowledgement reconciles read-only without re-beginning", { timeout: 20_000 }, async t => {
    const f = openSessions(t);
    const claimId = randomUUID();
    const host = authority(t, claimId, undefined, { dropBegin: true });
    const control = coordinator(f.store(), f.service, f.gate, host.control);
    const outcome = await control.stop(stopInput(claimId));
    assert.equal(outcome.complete, false);
    assert.equal(outcome.writerReady, true);
    assert.deepEqual(outcome.reconciled, ["beginDrain"]);
    assert.deepEqual(outcome.unresolved, ["writer"]);
    assert.deepEqual(host.requests, ["root.beginDrain", "root.queryDrain", "root.stopChildren", "root.readyWriter"]);
});

test("AP12.04 a lost writer-ready acknowledgement never invents a durable stop", { timeout: 20_000 }, async t => {
    const f = openSessions(t);
    const claimId = randomUUID();
    const host = authority(t, claimId, undefined, { dropWriter: true });
    const control = coordinator(f.store(), f.service, f.gate, host.control);
    const outcome = await control.stop(stopInput(claimId));
    assert.equal(outcome.complete, false);
    assert.equal(outcome.writerReady, false);
    assert.deepEqual(outcome.reconciled, []);
    assert.deepEqual(outcome.unresolved, ["writer"]);
    // The miss is reconciled by reading the drain intent; the Host cannot have written the
    // receipt before the peer closes, and the writer never re-sends readiness or queries its
    // own post-mortem receipt.
    assert.deepEqual(host.requests, ["root.beginDrain", "root.stopChildren", "root.readyWriter", "root.queryDrain"]);
    assert.equal(host.requests.filter(name => name === "root.readyWriter").length, 1);
    assert.equal(host.requests.includes("root.queryWriter"), false);
    assert.equal(host.writerEffects(), 0);
});

test("AP12.04 an unresolved child receipt never stops the writer", { timeout: 20_000 }, async t => {
    const f = openSessions(t);
    const claimId = randomUUID();
    const host = authority(t, claimId, undefined, { children: "unresolved" });
    const control = coordinator(f.store(), f.service, f.gate, host.control);
    const outcome = await control.stop(stopInput(claimId));
    assert.equal(outcome.complete, false);
    assert.equal(outcome.childStop?.state, "children-unresolved");
    assert.ok(outcome.unresolved.some(label => label.startsWith("process:")));
    assert.equal(host.writerEffects(), 0);
    assert.equal(host.requests.includes("root.readyWriter"), false);
    assert.equal(host.requests.includes("root.stopWriter"), false);
});

test("AP12.04 a lost child-stop reply without a receipt stays draining", { timeout: 20_000 }, async t => {
    const f = openSessions(t);
    const claimId = randomUUID();
    const host = authority(t, claimId, undefined, { dropStop: true, children: "none" });
    const control = coordinator(f.store(), f.service, f.gate, host.control);
    const outcome = await control.stop(stopInput(claimId));
    assert.equal(outcome.complete, false);
    assert.equal(outcome.childStop, null);
    assert.ok(outcome.errors.includes("OperationConflict"));
    assert.equal(host.writerEffects(), 0);
    assert.deepEqual(host.requests, ["root.beginDrain", "root.stopChildren", "root.queryChildren"]);
    assert.equal(f.gate.closed, true);
});

test("AP12.04 a missing live terminal handle keeps the drain unresolved", { timeout: 20_000 }, async t => {
    const f = openSessions(t);
    const claimId = randomUUID();
    const target = terminalTarget();
    const host = authority(t, claimId, target);
    const terminals = new TerminalService();
    const tail = terminalTailWatermarks(terminals, () => { throw new Error("must not commit"); });
    const control = coordinator(f.store(), f.service, f.gate, host.control, { tail });
    const outcome = await control.stop(stopInput(claimId));
    assert.equal(outcome.complete, false);
    assert.equal(outcome.childStop?.state, "children-stopped");
    assert.ok(outcome.unresolved.includes(`terminal:${target.terminalId}`));
    assert.equal(host.writerEffects(), 0);
});

test("AP12.04 an incomplete tail watermark never lets the writer stop", { timeout: 20_000 }, async t => {
    const f = openSessions(t);
    const claimId = randomUUID();
    const target = terminalTarget();
    const host = authority(t, claimId, target);
    const tail: TerminalTail = {
        async commitTailWatermark() { throw new ContractError("StorageWriteFailed"); },
    };
    const control = coordinator(f.store(), f.service, f.gate, host.control, { tail });
    const outcome = await control.stop(stopInput(claimId));
    assert.equal(outcome.complete, false);
    assert.ok(outcome.unresolved.includes(`terminal:${target.terminalId}`));
    assert.equal(host.writerEffects(), 0);
});

test("AP12.04 a failed terminal output read cannot commit a partial tail or stop the writer", { timeout: 20_000 }, async t => {
    const f = openSessions(t);
    const claimId = randomUUID();
    const target = terminalTarget();
    const host = authority(t, claimId, target);
    const terminals = new TerminalService();
    const output = (async function* () {
        yield Buffer.from("partial");
        throw new Error("output source failed");
    })();
    terminals.attach({
        target: structuredClone(target), cols: 80, rows: 24, lastInputSequence: 0, resizeRevision: 0,
        inputFrozen: false, output,
    });
    const commits: TerminalTarget[] = [];
    const tail = terminalTailWatermarks(terminals, (committedTarget) => {
        commits.push(structuredClone(committedTarget));
    });
    const control = coordinator(f.store(), f.service, f.gate, host.control, { tail });
    await assert.rejects(terminals.drain(target), { code: "ProviderInterrupted" });
    // The chunk before the failed read was observed; the failure still blocks the tail.
    assert.equal(terminals.snapshot(target).outputCursor.sequence, Buffer.byteLength("partial"));

    const outcome = await control.stop(stopInput(claimId));
    assert.equal(outcome.complete, false);
    assert.equal(outcome.childStop?.state, "children-stopped");
    assert.ok(outcome.unresolved.includes(`terminal:${target.terminalId}`));
    assert.equal(commits.length, 0);
    assert.equal(host.requests.includes("root.readyWriter"), false);
    assert.equal(host.writerEffects(), 0);
    assert.notEqual(terminals.snapshot(target).phase, "exited");
});

test("AP12.04 recovery with an empty active map cannot settle an admitted prompt", { timeout: 20_000 }, async t => {
    const f = openSessions(t);
    const claimId = randomUUID();
    const operationId = randomUUID();
    const running = f.submit(operationId);
    const reopened = f.reopen();
    assert.deepEqual(recoverSessions(reopened), [{ sessionId: f.sessionId, from: "running", to: "interrupted" }]);
    const restartedService = new SessionService(reopened, {
        start() { throw new Error("must not start"); },
        async cancel() { throw new Error("must not cancel"); },
    }, f.gate);
    const host = authority(t, claimId);
    const control = coordinator(reopened, restartedService, f.gate, host.control);
    const outcome = await control.stop(stopInput(claimId));
    assert.equal(outcome.complete, false);
    assert.ok(outcome.unresolved.some(label => label.startsWith("session:")));
    assert.equal(host.writerEffects(), 0);
    assert.equal(reopened.receipt(operationId)?.state, "accepted");
    assert.equal(reopened.inspect(f.sessionId).inputAccepting, false);
    running.catch(() => undefined);
});

test("AP12.04 an unresolved writer receipt never reports completion", { timeout: 20_000 }, async t => {
    const f = openSessions(t);
    const claimId = randomUUID();
    const operationId = randomUUID();
    const host = authority(t, claimId, undefined, { writer: "unresolved" });
    const control = coordinator(f.store(), f.service, f.gate, host.control);
    const outcome = await control.stop(stopInput(claimId, operationId));
    assert.equal(outcome.complete, false);
    assert.equal(outcome.writerReady, true);
    assert.equal(outcome.writerStop, null);
    assert.deepEqual(outcome.unresolved, ["writer"]);
    assert.equal(host.writerEffects(), 0);

    // The surviving Host records the unresolved receipt after the writer is gone. The dead
    // writer's pipe cannot read it; the native `InspectRootDrainWriter` harness does.
    assert.equal(host.stopWriterAfterReady().state, "writer-unresolved");
    const observation = await control.inspect(stopInput(claimId, operationId));
    assert.equal(observation.found, true);
    assert.equal(observation.writerStop, null);
    assert.ok(observation.errors.includes("OperationConflict"));
    assert.equal(host.writerEffects(), 1);
});

test("AP12.04 the writer stops last, after settlements and the terminal tail watermark are durable", { timeout: 20_000 }, async t => {
    const f = openSessions(t);
    const claimId = randomUUID();
    const target = terminalTarget();
    const host = authority(t, claimId, target);
    const order = f.order;
    const wrapper: BoundRootControl = {
        owner: host.control.owner,
        workspaceClaimId: host.control.workspaceClaimId,
        dispatch(input: unknown) {
            order.push((input as { name: string }).name);
            return host.control.dispatch(input);
        },
        resolveCredential: async () => { throw new ContractError("CredentialExpired", "fixture credential unavailable"); },
        dispose(): void { /* in-memory double */ },
    };
    const terminals = new TerminalService();
    const output = (async function* () {
        yield Buffer.from("hello");
        yield Buffer.from(" world");
    })();
    terminals.attach({
        target: structuredClone(target), cols: 80, rows: 24, lastInputSequence: 0, resizeRevision: 0,
        inputFrozen: false, output,
    });
    const commits: Array<{ target: TerminalTarget; snapshot: TerminalSnapshot }> = [];
    const tail = terminalTailWatermarks(terminals, (committedTarget, snapshot) => {
        commits.push({ target: structuredClone(committedTarget), snapshot: structuredClone(snapshot) });
        order.push(`watermark:${committedTarget.terminalId}`);
    });
    const control = coordinator(f.store(), f.service, f.gate, wrapper, { tail });

    const operationId = randomUUID();
    const stopId = randomUUID();
    const running = f.submit(operationId);
    const outcome = await control.stop(stopInput(claimId, stopId));
    assert.equal(outcome.complete, false);
    assert.equal(outcome.writerReady, true);
    assert.deepEqual(outcome.unresolved, ["writer"]);

    const at = (label: string) => order.indexOf(label);
    assert.equal(order[order.length - 1], "root.readyWriter");
    assert.ok(at("root.stopChildren") < at("cancel"));
    assert.ok(at("cancel") < at(`watermark:${target.terminalId}`));
    assert.ok(at(`watermark:${target.terminalId}`) < at("root.readyWriter"));
    assert.equal(order.includes("root.queryWriter"), false);
    assert.equal(host.childEffects(), 1);
    assert.equal(host.writerEffects(), 0);

    // The final watermark was consumed before the commit and only then projected exited.
    assert.equal(commits.length, 1);
    assert.equal(commits[0].snapshot.phase, "running");
    assert.equal(commits[0].snapshot.outputCursor.sequence, Buffer.byteLength("hello world"));
    assert.deepEqual(commits[0].target, target);
    assert.equal(terminals.snapshot(target).phase, "exited");
    assert.equal(f.store().receipt(operationId)?.state, "cancelled");
    assert.equal(f.store().inspect(f.sessionId).inputAccepting, false);
    f.finish(operationId, { operationId, state: "succeeded" });
    assert.equal((await running).receipt.state, "cancelled");

    // The Host records the final receipt only after this writer is gone; the write-side outcome
    // cannot contain it. The native `InspectRootDrainWriter` harness proves the surviving read.
    assert.equal(host.stopWriterAfterReady().state, "writer-stopped");
    assert.equal(host.writerEffects(), 1);
});

test("AP12.04 the durable terminal tail reaches the session ledger before the writer stops", { timeout: 20_000 }, async t => {
    const f = openSessions(t);
    const claimId = randomUUID();
    const target = terminalTarget();
    const host = authority(t, claimId, target);
    const terminals = new TerminalService();
    const output = (async function* () {
        yield Buffer.from("durable ");
        yield Buffer.from("tail");
    })();
    terminals.attach({
        target: structuredClone(target), cols: 12, rows: 2, lastInputSequence: 0, resizeRevision: 0,
        inputFrozen: false, output,
    });
    const control = coordinator(f.store(), f.service, f.gate, host.control,
        { tail: workspaceTerminalTails(terminals, f.store()) });

    const outcome = await control.stop(stopInput(claimId, randomUUID()));
    assert.equal(outcome.complete, false);
    assert.equal(outcome.writerReady, true);
    assert.deepEqual(outcome.unresolved, ["writer"]);
    assert.equal(host.writerEffects(), 0);
    // Exit is projected only after the final watermark became durable.
    assert.equal(terminals.snapshot(target).phase, "exited");
    const record = f.store().readTerminalTail(target);
    assert.ok(record !== undefined);
    assert.equal(record.snapshot.phase, "running");
    assert.equal(record.snapshot.outputCursor.sequence, Buffer.byteLength("durable tail"));
    assert.equal(record.screen.main[0].join("").trimEnd(), "durable tail");
    assert.equal(record.screen.cols, 12);
    assert.equal(record.snapshot.screenStateRef.digest,
        createHash("sha256").update(canonicalize(record.screen)).digest("hex"));

    const reopened = f.reopen();
    assert.deepEqual(reopened.readTerminalTail(target), record);
});

test("AP12.04 reopen keeps the drain fence and inspection stays read-only", { timeout: 20_000 }, async t => {
    const f = openSessions(t);
    const claimId = randomUUID();
    const host = authority(t, claimId);
    const control = coordinator(f.store(), f.service, f.gate, host.control);
    const operationId = randomUUID();
    const outcome = await control.stop(stopInput(claimId, operationId));
    assert.equal(outcome.complete, false);
    assert.equal(outcome.writerReady, true);
    assert.deepEqual(outcome.unresolved, ["writer"]);
    const exchanged = host.requests.length;
    host.stopWriterAfterReady();

    // The writer process is gone after ready, so its pipe refuses the query; this inspection
    // must not invent a receipt. The surviving Host read is covered by the native harness.
    const observation = await control.inspect(stopInput(claimId, operationId));
    assert.equal(observation.found, true);
    assert.equal(observation.writerStop, null);
    assert.ok(observation.errors.includes("OperationConflict"));
    assert.deepEqual(host.requests.slice(exchanged), ["root.queryDrain"]);
    assert.equal(f.gate.closed, true);

    // Reopening the store and running crash recovery never lifts the fence or admits new input.
    const reopened = f.reopen();
    assert.deepEqual(recoverSessions(reopened), []);
    const restartedService = new SessionService(reopened, {
        start() { throw new Error("must not start"); },
        async cancel() { throw new Error("must not cancel"); },
    }, f.gate);
    assert.equal(restartedService.open(f.sessionId).phase, "idle");
    assert.throws(() => restartedService.open(randomUUID()), { code: "ResourceBusy" });
    const next = randomUUID();
    await assert.rejects(restartedService.submit({
        sessionId: f.sessionId, operationId: next, prompt: "重开", submission: f.submission(next),
    }), { code: "ResourceBusy" });
    assert.deepEqual(host.requests.slice(exchanged), ["root.queryDrain"]);
});

// F07 8d 根准入栅栏是 F05 与终端写的唯一线性化点：关闭后新提交同步拒绝、在途提交在准入事务内取消、
// 已有操作只读重放不受影响、终端写不再预留或调用适配器。真实临时 SQLite，不访问模型。

const fenceAt = "2026-12-09T12:00:00.000Z";
const fenceContext = {
    binding: { rootId: binding.rootId, restoreGeneration: binding.restoreGeneration },
    scopeId: "fence-session", actor: "fixture-user",
};
const fenceDefinition: OperationIntent = {
    name: "counter.increment", parameters: { count: 1 }, resourceKeys: ["counter:1", "counter:2"],
    definitionDigest: digest, configurationDigest: digest, preconditions: { document: 3 },
    credential: {
        id: "fixture-account", provider: "fixture", principalIdentity: "account-a", bindingRevision: 2,
        scope: ["counter.read", "counter.write"], storeKind: "fixture",
    },
};

/** Real F05 store/dispatcher wired to the same RootAdmissionGate as the shutdown coordinator. */
function fenceFixture(t: TestContext, overrides: Partial<DispatcherOptions> = {}) {
    const directory = mkdtempSync(join(realpathSync(tmpdir()), "AgentLauncher-tests-f07-fence-"));
    const database = join(directory, "workspace.sqlite");
    const store = WorkspaceStore.create(database, fenceContext.binding);
    const gate = new RootAdmissionGate();
    t.after(() => {
        store.close();
        rmSync(directory, { recursive: true, force: true });
    });
    store.transaction(state => {
        state.policies.push({
            scopeId: fenceContext.scopeId, epoch: 1, grantVersion: 1, principals: [fenceContext.actor],
            allowedCapabilities: [fenceDefinition.name, "counter-use"],
            allowedResourceKeys: ["counter:1", "counter:2", "counter:3"],
            revokedCapabilities: [], revokedSources: [], canRead: true, canDispatch: true,
        });
        state.credentials.push({ ...structuredClone(fenceDefinition.credential!), secretVersion: 1, valid: true });
    });
    let effects = 0;
    const trusted = structuredClone(fenceDefinition);
    const dispatcher = new OperationDispatcher(store, {
        now: () => fenceAt,
        checkCurrent: () => trusted,
        effect: input => ({ operationId: input.operationId, state: "succeeded", result: { count: ++effects } }),
        fence: gate,
        ...overrides,
    });
    function request(kind: "approval" | "scope-grant" = "approval"): OperationRequest {
        return {
            operationId: randomUUID(), intent: structuredClone(fenceDefinition),
            authorizationBinding: kind === "approval" ? { kind: "approval", approvalId: randomUUID() } :
                { kind: "scope-grant", scopeId: fenceContext.scopeId, grantVersion: 1, approvedEpoch: 1 },
        };
    }
    function approve(input: OperationRequest): void {
        const authorizationBinding = input.authorizationBinding;
        if (authorizationBinding.kind !== "approval") throw new Error("only approval bindings need an approval");
        const frozen = freezeOperationRequest(input);
        store.transaction(state => state.approvals.push({
            approvalId: authorizationBinding.approvalId, operationId: input.operationId, intentDigest: frozen.intentDigest,
            resourceKeys: frozen.intent.resourceKeys, permissionSnapshot: { scopeId: fenceContext.scopeId, epoch: 1 },
            expiresAtUtc: "2026-12-09T12:01:00.000Z", actor: fenceContext.actor, state: "approved",
        }));
    }
    return { store, gate, dispatcher, request, approve, effects: () => effects };
}

test("AP12.04 a closed root fence refuses a new F05 operation before any journal write", { timeout: 20_000 }, async t => {
    const f = fenceFixture(t);
    f.gate.close(randomUUID());
    const input = f.request("scope-grant");

    await assert.rejects(f.dispatcher.submit(fenceContext, input), { code: "ResourceBusy" });

    assert.equal(f.effects(), 0);
    assert.equal(f.dispatcher.status(fenceContext, input.operationId), undefined);
    assert.deepEqual(f.store.read().operations, []);
    assert.deepEqual(f.store.read().holds, []);
});

test("AP12.04 a persisted root-drain reservation refuses the operation before any journal write", { timeout: 20_000 }, async t => {
    let probed: Uuid | undefined;
    const f = fenceFixture(t, { reserved: id => { probed = id; return true; } });
    const input = f.request("scope-grant");

    await assert.rejects(f.dispatcher.submit(fenceContext, input), { code: "OperationConflict" });

    assert.equal(probed, input.operationId);
    assert.equal(f.effects(), 0);
    assert.equal(f.dispatcher.status(fenceContext, input.operationId), undefined);
    assert.deepEqual(f.store.read().operations, []);
});

test("AP12.04 a reservation observed during beforeAdmission cancels the held operation", { timeout: 20_000 }, async t => {
    let releaseHeld!: () => void;
    const held = new Promise<void>(resolve => { releaseHeld = resolve; });
    let signalReached!: () => void;
    const reached = new Promise<void>(resolve => { signalReached = resolve; });
    let calls = 0;
    const f = fenceFixture(t, {
        beforeAdmission: async () => { signalReached(); await held; },
        reserved: () => ++calls > 1,
    });
    const input = f.request("approval");
    f.approve(input);

    const pending = f.dispatcher.submit(fenceContext, input);
    await reached;
    releaseHeld();
    const receipt = await pending;

    assert.deepEqual(receipt, { operationId: input.operationId, state: "cancelled" });
    assert.equal(f.effects(), 0);
    const state = f.store.read();
    assert.equal(state.operations.length, 1);
    assert.equal(state.operations[0].phase, "result");
    assert.deepEqual(state.operations[0].history.map(entry => entry.kind),
        ["prepared", "authorized", "cancellation", "result"]);

    const replay = await f.dispatcher.submit(fenceContext, input);
    assert.deepEqual(replay, receipt);
    assert.equal(calls, 2);
    assert.equal(f.effects(), 0);
});

test("AP12.04 an admitted operation replays read-only after its id is reserved", { timeout: 20_000 }, async t => {
    let reserved = false;
    const f = fenceFixture(t, { reserved: () => reserved });
    const input = f.request("scope-grant");

    const first = await f.dispatcher.submit(fenceContext, input);
    assert.equal(first.state, "succeeded");
    reserved = true;
    const replay = await f.dispatcher.submit(fenceContext, input);

    assert.deepEqual(replay, first);
    assert.equal(f.effects(), 1);
    assert.equal(f.store.read().operations.length, 1);
});

test("AP12.04 a fence closed during beforeAdmission cancels the held operation and replays cancelled", { timeout: 20_000 }, async t => {
    const held = deferred<void>();
    const reached = deferred<void>();
    const f = fenceFixture(t, {
        beforeAdmission: async () => { reached.resolve(); await held.promise; },
    });
    const input = f.request("approval");
    f.approve(input);

    const pending = f.dispatcher.submit(fenceContext, input);
    await reached.promise;
    assert.equal(f.gate.closed, false);
    f.gate.close(randomUUID());
    held.resolve();

    const receipt = await pending;
    assert.deepEqual(receipt, { operationId: input.operationId, state: "cancelled" });
    assert.equal(f.effects(), 0);
    const state = f.store.read();
    assert.equal(state.operations.length, 1);
    assert.equal(state.operations[0].phase, "result");
    assert.deepEqual(state.operations[0].history.map(entry => entry.kind),
        ["prepared", "authorized", "cancellation", "result"]);
    assert.deepEqual(state.approvals.map(item => item.state), ["cancelled"]);
    assert.deepEqual(state.holds, []);

    // The frozen operation replays read-only after the fence closed; nothing re-executes.
    const replay = await f.dispatcher.submit(fenceContext, input);
    assert.deepEqual(replay, receipt);
    assert.equal(f.effects(), 0);
    assert.deepEqual(f.store.read().operations[0].receipt, receipt);
});

test("AP12.04 a closed root fence refuses terminal writes before reservation or adapter calls", { timeout: 20_000 }, async t => {
    const target: TerminalTarget = {
        rootId: binding.rootId, restoreGeneration: binding.restoreGeneration,
        terminalId: randomUUID(), terminalGeneration: 1, processClaimId: randomUUID(),
    };
    const writerLeaseId = randomUUID();
    const clientId = randomUUID();
    const resourceKey = `terminal:${target.rootId}:${target.restoreGeneration}:${target.terminalId}:` +
        `${target.terminalGeneration}:${target.processClaimId}`;
    let states = 0;
    const writes: Array<{ committed: CommittedTerminalWrite; clientId: string }> = [];
    const live: TerminalControlState = {
        target, writerLease: { id: writerLeaseId, epoch: 1, clientId },
        inputFrozen: false, lastInputSequence: 0, resizeRevision: 0,
    };
    const f = fenceFixture(t, {
        terminal: {
            getState: () => { states++; return live; },
            write(committed, _request, writeClientId) {
                writes.push({ committed, clientId: writeClientId });
                return { writeResult: "written", writtenBytes: committed.byteLength };
            },
        },
    });
    f.store.transaction(state => {
        state.policies[0].allowedCapabilities.push("terminal.write");
        state.policies[0].allowedResourceKeys.push(resourceKey);
    });
    const bytes = Buffer.from("hello", "utf8");
    const write: TerminalWriteRequest = {
        target, writerLeaseId, writerLeaseEpoch: 1, inputSequence: 1,
        bytesDigest: createHash("sha256").update(bytes).digest("hex"), bytesBase64: bytes.toString("base64"),
    };
    const authorizationBinding: AuthorizationBinding = {
        kind: "scope-grant", scopeId: fenceContext.scopeId, grantVersion: 1, approvedEpoch: 1,
    };
    f.gate.close(randomUUID());

    await assert.rejects(
        f.dispatcher.submitTerminalWrite({ ...fenceContext, clientId }, randomUUID(), write, authorizationBinding, digest, digest),
        { code: "ResourceBusy" });

    assert.equal(states, 0);
    assert.equal(writes.length, 0);
    assert.deepEqual(f.store.read().operations, []);
    assert.deepEqual(f.store.read().holds, []);
});
