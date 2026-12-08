// F07 8d 停止整根编排：准入线性化、并发取消去重、跨账本操作身份、丢失回执只读核对、
// 不完整集合不能成功、writer 最后退出；真实临时 SQLite，受控 runtime 不访问模型。

import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { mkdtempSync, realpathSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test, { type TestContext } from "node:test";
import { ContractError } from "../../../packages/contracts/src/index.ts";
import type {
    OperationReceipt, RootOwnerBinding, SubmissionAssociation, TerminalSnapshot, TerminalTarget, Uuid,
} from "../../../packages/contracts/src/index.ts";
import { SessionEventStore } from "../../../packages/workspace-service/src/events.ts";
import { recoverSessions } from "../../../packages/workspace-service/src/lifecycle/recovery.ts";
import type { BoundRootControl, RootChildStop, RootDrainIntent, RootWriterStop } from "../../../packages/workspace-service/src/lifecycle/root-drain.ts";
import {
    RootAdmissionGate, ShutdownCoordinator, terminalTailWatermarks,
} from "../../../packages/workspace-service/src/lifecycle/shutdown.ts";
import type { RootOperationLedger, StopRootInput, TerminalTail } from "../../../packages/workspace-service/src/lifecycle/shutdown.ts";
import { SessionService, type PromptRuntime } from "../../../packages/workspace-service/src/sessions.ts";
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
    let childEffects = 0;
    let writerEffects = 0;
    const control: BoundRootControl = {
        async dispatch(input: unknown): Promise<RootDrainIntent | RootChildStop | RootWriterStop> {
            assert.equal(Object.keys(input as object).length, 2);
            const { name, operationId } = input as { name: string; operationId: string };
            assert.ok(["root.beginDrain", "root.queryDrain", "root.stopChildren", "root.queryChildren",
                "root.stopWriter", "root.queryWriter"].includes(name), `unexpected ${name}`);
            requests.push(name);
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
            if (name === "root.stopWriter") {
                assert.equal(childStop?.state, "children-stopped", "writer stop requires a complete child receipt");
                writerEffects++;
                if (!writerStop) {
                    writerStop = options.writer === "unresolved"
                        ? {
                            schemaVersion: 1, state: "writer-unresolved", writerClaimId: claimId, parentExited: false,
                            exitCode: null, jobEmpty: false, fenceError: "OwnerRecoveryRequired", processRecordError: null,
                        }
                        : {
                            schemaVersion: 1, state: "writer-stopped", writerClaimId: claimId, parentExited: true,
                            exitCode: 0, jobEmpty: true, fenceError: null, processRecordError: null,
                        };
                    intent.writerStop = structuredClone(writerStop);
                }
                if (options.dropWriter) throw new ContractError("HostAuthorityUnavailable");
                return structuredClone(writerStop);
            }
            if (name === "root.queryWriter") {
                if (!writerStop) throw new ContractError("OperationConflict");
                return structuredClone(writerStop);
            }
            throw new ContractError("InvalidContract");
        },
        dispose(): void { /* in-memory double */ },
    };
    t.after(() => undefined);
    return { control, requests, childEffects: () => childEffects, writerEffects: () => writerEffects };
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
    assert.equal(outcome.complete, true);
    assert.deepEqual(host.requests, ["root.beginDrain", "root.stopChildren", "root.stopWriter"]);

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
    assert.equal(outcome.complete, true);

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
    assert.equal((await control.stop(stopInput(claimId, frozenId))).complete, true);
    const exchanged = [...host.requests];
    await assert.rejects(control.stop({ ...stopInput(claimId, frozenId), owner: { ...binding, ownerId: randomUUID() } }),
        { code: "OperationConflict" });
    assert.deepEqual(host.requests, exchanged);
    // The same tuple replays read-only: no second begin, child stop or writer stop.
    assert.equal((await control.stop(stopInput(claimId, frozenId))).complete, true);
    assert.deepEqual(host.requests.slice(exchanged.length), ["root.queryDrain"]);
    assert.equal(host.requests.filter(name => name === "root.beginDrain").length, 1);
    assert.equal(host.childEffects(), 1);
    assert.equal(host.writerEffects(), 1);
});

test("AP12.04 a lost begin acknowledgement reconciles read-only without re-beginning", { timeout: 20_000 }, async t => {
    const f = openSessions(t);
    const claimId = randomUUID();
    const host = authority(t, claimId, undefined, { dropBegin: true });
    const control = coordinator(f.store(), f.service, f.gate, host.control);
    const outcome = await control.stop(stopInput(claimId));
    assert.equal(outcome.complete, true);
    assert.deepEqual(outcome.reconciled, ["beginDrain"]);
    assert.deepEqual(host.requests, ["root.beginDrain", "root.queryDrain", "root.stopChildren", "root.stopWriter"]);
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
    const host = authority(t, claimId, undefined, { writer: "unresolved" });
    const control = coordinator(f.store(), f.service, f.gate, host.control);
    const outcome = await control.stop(stopInput(claimId));
    assert.equal(outcome.complete, false);
    assert.equal(outcome.writerStop?.state, "writer-unresolved");
    assert.ok(outcome.unresolved.includes("writer"));
    assert.ok(outcome.errors.includes("OwnerRecoveryRequired"));
    assert.equal(host.writerEffects(), 1);
});

test("AP12.04 the writer stops last, after settlements and the terminal tail watermark are durable", { timeout: 20_000 }, async t => {
    const f = openSessions(t);
    const claimId = randomUUID();
    const target = terminalTarget();
    const host = authority(t, claimId, target);
    const order = f.order;
    const wrapper: BoundRootControl = {
        dispatch(input: unknown) {
            order.push((input as { name: string }).name);
            return host.control.dispatch(input);
        },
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
    const running = f.submit(operationId);
    const outcome = await control.stop(stopInput(claimId));
    assert.equal(outcome.complete, true);

    const at = (label: string) => order.indexOf(label);
    assert.equal(order[order.length - 1], "root.stopWriter");
    assert.ok(at("root.stopChildren") < at("cancel"));
    assert.ok(at("cancel") < at(`watermark:${target.terminalId}`));
    assert.ok(at(`watermark:${target.terminalId}`) < at("root.stopWriter"));
    assert.equal(host.childEffects(), 1);
    assert.equal(host.writerEffects(), 1);
    assert.deepEqual(outcome.unresolved, []);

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
    assert.deepEqual(outcome.writerStop, {
        schemaVersion: 1, state: "writer-stopped", writerClaimId: claimId, parentExited: true,
        exitCode: 0, jobEmpty: true, fenceError: null, processRecordError: null,
    });
});

test("AP12.04 reopen keeps the drain fence and inspection stays read-only", { timeout: 20_000 }, async t => {
    const f = openSessions(t);
    const claimId = randomUUID();
    const host = authority(t, claimId);
    const control = coordinator(f.store(), f.service, f.gate, host.control);
    const operationId = randomUUID();
    const outcome = await control.stop(stopInput(claimId, operationId));
    assert.equal(outcome.complete, true);
    const exchanged = host.requests.length;

    const observation = await control.inspect(stopInput(claimId, operationId));
    assert.equal(observation.found, true);
    assert.deepEqual(observation.writerStop, outcome.writerStop);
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
