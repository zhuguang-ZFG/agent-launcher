import assert from "node:assert/strict";
import { once } from "node:events";
import { createServer } from "node:net";
import { mkdtempSync, readFileSync, realpathSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test, { type TestContext } from "node:test";
import { createHash, createHmac, randomUUID } from "node:crypto";
import { canonicalize, ContractError, MAX_FRAME_BYTES } from "../../../packages/contracts/src/index.ts";
import type { TerminalControlState, TerminalWriteRequest, TerminalWriteResult } from "../../../packages/contracts/src/index.ts";
import { WorkspaceStore, type StoreOptions } from "../../../packages/workspace-service/src/store.ts";
import { freezeOperationRequest } from "../../../packages/workspace-service/src/operations/digests.ts";
import { OperationDispatcher, type DispatcherOptions } from "../../../packages/workspace-service/src/operations/dispatcher.ts";
import { OperationJournal } from "../../../packages/workspace-service/src/operations/journal.ts";
import { AuthorityTerminalPipe } from "../../../packages/workspace-service/src/operations/authority-terminal-pipe.ts";
import type { CommittedTerminalWrite } from "../../../packages/workspace-service/src/operations/terminal.ts";
import type { OperationRequest } from "../../../packages/workspace-service/src/operations/types.ts";

const fixed = "2026-12-05T12:00:00.000Z";
const sha = "a".repeat(64);
const context = { binding: { rootId: "172f6310-4569-435d-9a22-c88dd4cc6f17", restoreGeneration: "44444444-4444-4444-8444-444444444444" }, scopeId: "test", actor: "fixture-user" };
const current = { definitionDigest: sha, configurationDigest: sha, preconditions: { document: 1 }, resourceKeys: ["counter"] };

function request(): OperationRequest {
    return { operationId: randomUUID(), intent: { ...structuredClone(current), name: "counter.increment", parameters: { count: 1 } },
        authorizationBinding: { kind: "scope-grant", scopeId: context.scopeId, grantVersion: 1, approvedEpoch: 1 } };
}

function setup(t: TestContext, overrides: Partial<DispatcherOptions>, storeOptions?: StoreOptions) {
    const directory = mkdtempSync(join(realpathSync(tmpdir()), "AgentLauncher-tests-f05-dispatch-"));
    const database = join(directory, "workspace.sqlite");
    const store = WorkspaceStore.create(database, context.binding, storeOptions);
    let activeStore = store;
    t.after(() => {
        activeStore.close();
        rmSync(directory, { recursive: true, force: true });
    });
    store.transaction(state => state.policies.push({ scopeId: context.scopeId, epoch: 1, grantVersion: 1, principals: [context.actor],
        allowedCapabilities: ["counter.increment", "counter-use"], allowedResourceKeys: ["counter"],
        revokedCapabilities: [], revokedSources: [], canRead: true, canDispatch: true }));
    const dispatcher = new OperationDispatcher(store, {
        now: () => fixed,
        checkCurrent: () => current,
        effect: input => ({ operationId: input.operationId, state: "succeeded", result: { count: 1 } }),
        ...overrides,
    });
    return { database, dispatcher, store, reopen() {
        activeStore.close();
        activeStore = WorkspaceStore.open(database, context.binding);
        return activeStore;
    } };
}

function terminalCase(t: TestContext, result: TerminalWriteResult | ((request: TerminalWriteRequest) => TerminalWriteResult),
    storeOptions?: StoreOptions) {
    const ctx = { ...context, clientId: randomUUID() };
    const target = { rootId: context.binding.rootId, restoreGeneration: context.binding.restoreGeneration,
        terminalId: randomUUID(), terminalGeneration: 1, processClaimId: randomUUID() };
    const writerLease = { id: randomUUID(), epoch: 1, clientId: ctx.clientId };
    const live: TerminalControlState = { target, writerLease, inputFrozen: false, lastInputSequence: 0, resizeRevision: 0 };
    const writes: Array<{ reservation: CommittedTerminalWrite; request: TerminalWriteRequest; clientId: string }> = [];
    const { database, dispatcher, store, reopen } = setup(t, {
        checkCurrent: intent => ({ definitionDigest: intent.definitionDigest, configurationDigest: intent.configurationDigest,
            contentDigest: intent.contentDigest, resourceKeys: [...intent.resourceKeys], preconditions: { ...intent.preconditions } }),
        verifyEvidence: (_request, evidence) => evidence === sha ? "completed" : undefined,
        terminal: {
            getState: () => live,
            write(reservation, request, clientId) {
                const persisted = store.read().operations.find(record => record.request.operationId === reservation.operationId);
                assert.equal(persisted?.phase, "dispatching");
                assert.equal(persisted?.request.intent.contentDigest, reservation.bytesDigest);
                writes.push({ reservation, request, clientId });
                return typeof result === "function" ? result(request) : result;
            },
        },
    }, storeOptions);
    const resourceKey = `terminal:${target.rootId}:${target.restoreGeneration}:${target.terminalId}:${target.terminalGeneration}:${target.processClaimId}`;
    store.transaction(state => {
        state.policies[0].allowedCapabilities.push("terminal.write");
        state.policies[0].allowedResourceKeys.push(resourceKey);
    });
    const binding = { kind: "scope-grant" as const, scopeId: context.scopeId, grantVersion: 1, approvedEpoch: 1 };
    return { ctx, target, writerLease, live, writes, resourceKey, binding, database, dispatcher, store, reopen };
}

function writeOf(target: TerminalWriteRequest["target"], writerLease: NonNullable<TerminalControlState["writerLease"]>,
    inputSequence: number, text: string): TerminalWriteRequest {
    const bytes = Buffer.from(text, "utf8");
    return { target, writerLeaseId: writerLease.id, writerLeaseEpoch: writerLease.epoch, inputSequence,
        bytesDigest: createHash("sha256").update(bytes).digest("hex"), bytesBase64: bytes.toString("base64") };
}

test("F06 terminal write journals target identity and replays its original receipt after restart", async t => {
    const bytes = Buffer.from("hello", "utf8");
    const { ctx, target, writerLease, writes, resourceKey, binding, database, dispatcher, store } =
        terminalCase(t, { writeResult: "written", writtenBytes: bytes.length });
    const operationId = randomUUID();
    const write = writeOf(target, writerLease, 1, "hello");
    await assert.rejects(dispatcher.submitTerminalWrite({ ...ctx, clientId: randomUUID() }, operationId, write, binding, sha, sha),
        { code: "WriterLeaseStale" });
    assert.equal(store.read().operations.length, 0);
    const receipt = await dispatcher.submitTerminalWrite(ctx, operationId, write, binding, sha, sha);
    assert.deepEqual(receipt, { operationId, state: "succeeded", result: { writeResult: "written", writtenBytes: bytes.length } });
    const state = store.read();
    assert.deepEqual(state.holds, []);
    assert.equal(state.operations.length, 1);
    const { intent } = state.operations[0].request;
    assert.equal(intent.name, "terminal.write");
    assert.deepEqual(intent.resourceKeys, [resourceKey]);
    assert.deepEqual(intent.preconditions, { writerLeaseEpoch: 1, inputSequence: 1 });
    assert.equal(intent.contentDigest, write.bytesDigest);
    assert.equal(intent.definitionDigest, sha);
    assert.equal(intent.configurationDigest, sha);
    assert.deepEqual(intent.parameters, { writerLeaseId: writerLease.id, byteLength: bytes.length });
    assert.equal(writes.length, 1);
    assert.deepEqual(writes[0].reservation, { target, writerLeaseId: writerLease.id, writerLeaseEpoch: 1,
        operationId, inputSequence: 1, bytesDigest: write.bytesDigest, byteLength: bytes.length });
    assert.equal(writes[0].clientId, ctx.clientId);
    assert.equal(canonicalize(state).includes(write.bytesBase64), false);
    assert.equal(readFileSync(database, "utf8").includes(write.bytesBase64), false);
    store.close();

    const reopened = WorkspaceStore.open(database, context.binding);
    try {
        const replay = new OperationDispatcher(reopened, {
            now: () => fixed, checkCurrent: () => undefined,
            effect: () => assert.fail("terminal replay dispatched"),
            terminal: { getState: () => { throw new Error("terminal replay inspected live state"); },
                write: () => assert.fail("terminal replay wrote") },
        });
        assert.deepEqual(await replay.submitTerminalWrite(ctx, operationId, write, binding, sha, sha), receipt);
        assert.equal(reopened.read().operations.length, 1);
        assert.deepEqual(reopened.read().operations[0].receipt, receipt);
    } finally {
        reopened.close();
    }
});

test("F06 terminal partial write freezes input and rejects the next write before dispatch", async t => {
    const { ctx, target, writerLease, writes, binding, dispatcher, store } =
        terminalCase(t, { writeResult: "partial", writtenBytes: 2 });
    const operationId = randomUUID();
    const receipt = await dispatcher.submitTerminalWrite(ctx, operationId, writeOf(target, writerLease, 1, "partial"), binding, sha, sha);
    assert.equal(receipt.state, "failed");
    assert.deepEqual(receipt.result, { writeResult: "partial", writtenBytes: 2 });
    assert.deepEqual(store.read().holds, []);

    await assert.rejects(
        dispatcher.submitTerminalWrite(ctx, randomUUID(), writeOf(target, writerLease, 2, "more"), binding, sha, sha),
        { code: "TerminalInputFrozen" });
    assert.equal(writes.length, 1);
    assert.equal(store.read().operations.length, 1);
    assert.deepEqual(store.read().holds, []);
    assert.throws(() => dispatcher.verify(ctx, operationId, "b".repeat(64)), { code: "EvidenceIncomplete" });
    assert.deepEqual(dispatcher.verify(ctx, operationId, sha), receipt);
    const next = await dispatcher.submitTerminalWrite(ctx, randomUUID(), writeOf(target, writerLease, 2, "more"), binding, sha, sha);
    assert.equal(next.state, "failed");
    assert.equal(writes.length, 2);
});

test("F06 terminal unknown write retains the target hold", async t => {
    const { ctx, target, writerLease, writes, resourceKey, binding, dispatcher, store } =
        terminalCase(t, { writeResult: "unknown" });
    const operationId = randomUUID();
    const receipt = await dispatcher.submitTerminalWrite(ctx, operationId, writeOf(target, writerLease, 1, "uncertain"), binding, sha, sha);
    assert.equal(receipt.state, "interrupted");
    assert.deepEqual(receipt.result, { writeResult: "unknown" });
    const state = store.read();
    assert.deepEqual(state.holds, [{ resourceKey, operationId }]);
    assert.equal(state.operations[0].phase, "effect-unknown");
    assert.deepEqual(state.operations[0].receipt, receipt);

    await assert.rejects(
        dispatcher.submitTerminalWrite(ctx, randomUUID(), writeOf(target, writerLease, 2, "later"), binding, sha, sha),
        { code: "TerminalInputFrozen" });
    assert.equal(writes.length, 1);
    assert.deepEqual(store.read().holds, [{ resourceKey, operationId }]);
    assert.deepEqual(dispatcher.verify(ctx, operationId, sha), receipt);
    assert.deepEqual(store.read().holds, []);
    const next = await dispatcher.submitTerminalWrite(ctx, randomUUID(), writeOf(target, writerLease, 2, "later"), binding, sha, sha);
    assert.equal(next.state, "interrupted");
    assert.equal(writes.length, 2);
});

test("F06 terminal result commit survives lost acknowledgement without another write", async t => {
    let loseAcknowledgement = false;
    const { ctx, target, writerLease, writes, binding, database, dispatcher, store } = terminalCase(t, () => {
        loseAcknowledgement = true;
        return { writeResult: "written", writtenBytes: 1 };
    }, {
        fault(point) {
            if (point === "after-commit" && loseAcknowledgement) throw new Error("fixture reply lost after result commit");
        },
    });
    const operationId = randomUUID();
    const write = writeOf(target, writerLease, 1, "x");
    await assert.rejects(dispatcher.submitTerminalWrite(ctx, operationId, write, binding, sha, sha), { code: "StorageWriteFailed" });
    assert.equal(store.isClosed, true);
    const reopened = WorkspaceStore.open(database, ctx.binding);
    try {
        const recovered = new OperationDispatcher(reopened, {
            checkCurrent: () => undefined, effect: () => assert.fail("replay dispatched"),
        });
        const expected = { operationId, state: "succeeded", result: { writeResult: "written", writtenBytes: 1 } };
        assert.deepEqual(recovered.status(ctx, operationId), expected);
        assert.deepEqual(await recovered.submitTerminalWrite(ctx, operationId, write, binding, sha, sha), expected);
        assert.equal(writes.length, 1);
        assert.deepEqual(reopened.read().holds, []);
    } finally { reopened.close(); }
});

test("F06 original terminal reservation reconciles after lost reply and workspace reopen without a second write", async t => {
    const { ctx, target, writerLease, writes, binding, reopen, dispatcher } = terminalCase(t, () => {
        throw new ContractError("HostAuthorityUnavailable");
    });
    const operationId = randomUUID();
    const write = writeOf(target, writerLease, 1, "x");
    const interrupted = await dispatcher.submitTerminalWrite(ctx, operationId, write, binding, sha, sha);
    assert.deepEqual(interrupted, { operationId, state: "interrupted", result: { writeResult: "unknown" } });
    const reopened = reopen();
    let queries = 0;
    let effect: () => TerminalWriteResult | Promise<TerminalWriteResult> = () => { throw new ContractError("EvidenceIncomplete"); };
    let additionalWrites = 0;
    const recovered = new OperationDispatcher(reopened, {
        now: () => fixed, checkCurrent: intent => intent, effect: () => assert.fail("terminal reconciliation dispatched a general effect"),
        terminal: {
            getState: () => ({ target, writerLease, lastInputSequence: 1, resizeRevision: 0, inputFrozen: false }),
            write(reservation) {
                additionalWrites++;
                assert.equal(reservation.inputSequence, 2);
                return { writeResult: "written", writtenBytes: 1 };
            },
            queryWrite(reservation, clientId) {
                queries++;
                assert.deepEqual(reservation, writes[0].reservation);
                assert.equal(clientId, ctx.clientId);
                return effect();
            },
        },
    });
    await assert.rejects(recovered.reconcileTerminalWrite({ ...context, actor: "another-principal" }, operationId), { code: "PermissionDenied" });
    assert.equal(queries, 0);
    await assert.rejects(recovered.reconcileTerminalWrite(context, operationId), { code: "EvidenceIncomplete" });
    effect = () => ({ writeResult: "unknown", writtenBytes: 1 });
    await assert.rejects(recovered.reconcileTerminalWrite(context, operationId), { code: "EvidenceIncomplete" });
    effect = () => ({ writeResult: "written", writtenBytes: 2 });
    await assert.rejects(recovered.reconcileTerminalWrite(context, operationId), { code: "InvalidContract" });
    const next = writeOf(target, writerLease, 2, "y");
    await assert.rejects(recovered.submitTerminalWrite(ctx, randomUUID(), next, binding, sha, sha), { code: "TerminalInputFrozen" });
    assert.equal(reopened.read().holds[0].operationId, operationId);
    const written = { writeResult: "written", writtenBytes: 1 } as const;
    effect = () => written;
    assert.deepEqual(await recovered.reconcileTerminalWrite(context, operationId), written);
    assert.deepEqual(reopened.read().holds, []);
    assert.deepEqual(await recovered.submitTerminalWrite(ctx, operationId, write, binding, sha, sha), interrupted);
    assert.equal((await recovered.submitTerminalWrite(ctx, randomUUID(), next, binding, sha, sha)).state, "succeeded");
    const final = reopen();
    const status = new OperationDispatcher(final, { checkCurrent: () => undefined, effect: () => assert.fail("recovery dispatched") });
    assert.deepEqual(await status.reconcileTerminalWrite(context, operationId), written);
    assert.deepEqual(status.status(ctx, operationId), interrupted);
    assert.equal(queries, 4);
    assert.equal(writes.length, 1);
    assert.equal(additionalWrites, 1);
});

for (const revokeRead of [false, true]) test(`F06 terminal query preserves unknown hold after ${revokeRead ? "read and control" : "control-only"} revocation`, async t => {
    const { ctx, target, writerLease, writes, binding, dispatcher, store } = terminalCase(t, { writeResult: "unknown", writtenBytes: 1 });
    const operationId = randomUUID();
    await dispatcher.submitTerminalWrite(ctx, operationId, writeOf(target, writerLease, 1, "xy"), binding, sha, sha);
    let reply: TerminalWriteResult = { writeResult: "rejected", writtenBytes: 0 };
    const recovery = new OperationDispatcher(store, { checkCurrent: () => undefined, effect: () => assert.fail("recovery dispatched"),
        terminal: { getState: () => undefined, write: () => assert.fail("recovery wrote"), async queryWrite() {
            const result = reply;
            await 0;
            return result;
        } },
    });
    await assert.rejects(recovery.reconcileTerminalWrite(context, operationId), { code: "EvidenceIncomplete" });
    reply = { writeResult: "partial", writtenBytes: 1 };
    await assert.rejects(recovery.reconcileTerminalWrite(context, operationId), { code: "EvidenceIncomplete" });
    reply = { writeResult: "written", writtenBytes: 2 };
    const settling = recovery.reconcileTerminalWrite(context, operationId);
    dispatcher.revoke({ scopeId: context.scopeId, revokedSources: [], revokedCapabilities: [] }, { revokeRead });
    await assert.rejects(settling, { code: "PermissionDenied" });
    if (!revokeRead) assert.equal(recovery.status(context, operationId)?.state, "interrupted");
    assert.equal(store.read().holds[0].operationId, operationId);
    assert.equal(writes.length, 1);
});

test("F06 exact Host zero-write evidence clears the original unknown hold", async t => {
    const { ctx, target, writerLease, writes, binding, dispatcher, store } = terminalCase(t, { writeResult: "unknown" });
    const operationId = randomUUID();
    const original = await dispatcher.submitTerminalWrite(ctx, operationId, writeOf(target, writerLease, 1, "x"), binding, sha, sha);
    const rejected = { writeResult: "rejected", writtenBytes: 0 } as const;
    const recovery = new OperationDispatcher(store, { checkCurrent: () => undefined, effect: () => assert.fail("recovery dispatched"),
        terminal: { getState: () => undefined, write: () => assert.fail("recovery wrote"), queryWrite: () => rejected },
    });
    assert.deepEqual(await recovery.reconcileTerminalWrite(context, operationId), rejected);
    assert.deepEqual(recovery.status(context, operationId), original);
    assert.deepEqual(store.read().holds, []);
    assert.equal(writes.length, 1);
});

test("F06 terminal transport fails closed on a wrong proof or a disposed capability", { timeout: 5_000 }, async () => {
    const endpoint = `ChipDeck-Test-${randomUUID()}`;
    const key = Buffer.alloc(32, 1);
    const target = { ...context.binding, terminalId: randomUUID(), terminalGeneration: 1, processClaimId: randomUUID() };
    const payload = writeOf(target, { id: randomUUID(), epoch: 1, clientId: randomUUID() }, 1, "x");
    const { bytesBase64: _, ...identity } = payload;
    const reservation = { ...identity, operationId: randomUUID(), byteLength: 1 };
    const client = new AuthorityTerminalPipe(endpoint, randomUUID(), randomUUID(), key);
    let connections = 0;
    let received = 0;
    const server = createServer(socket => {
        connections++;
        let challenge = Buffer.alloc(0);
        socket.on("data", (bytes: Buffer) => {
            received += bytes.length;
            if (challenge.length >= 36) return;
            challenge = Buffer.concat([challenge, bytes]);
            if (challenge.length < 36) return;
            const frame = Buffer.alloc(36);
            frame.writeUInt32LE(32);
            createHmac("sha256", Buffer.alloc(32)).update(challenge.subarray(4, 36)).digest().copy(frame, 4);
            socket.write(frame);
        });
    });
    server.listen(`\\\\.\\pipe\\${endpoint}`);
    await once(server, "listening");
    try {
        await assert.rejects(client.write(reservation, payload), { code: "OwnerIdentityMismatch" });
        assert.equal(received, 36, "The unauthenticated peer received terminal input.");
        client.dispose();
        await assert.rejects(client.write(reservation, payload), { code: "HostAuthorityUnavailable" });
        assert.equal(connections, 1, "A disposed capability opened a second connection.");
    } finally {
        client.dispose();
        const closed = once(server, "close");
        server.close();
        await closed;
    }
});

test("F05 effect sees frozen inputs only after approval consumption and holds are committed", async t => {
    const input = request();
    const approvalId = randomUUID();
    input.authorizationBinding = { kind: "approval", approvalId };
    const { dispatcher, store } = setup(t, {
        effect(frozen, decision) {
            const state = store.read();
            assert.equal(state.operations[0].phase, "dispatching");
            assert.equal(state.approvals[0].state, "consumed");
            assert.deepEqual(state.holds, [{ resourceKey: "counter", operationId: frozen.operationId }]);
            assert.ok(Object.isFrozen(frozen.intent.parameters));
            assert.ok(Object.isFrozen(decision.currentPolicyEpochs));
            return { operationId: frozen.operationId, state: "succeeded", result: { count: 1 } };
        },
    });
    store.transaction(state => state.approvals.push({ approvalId, operationId: input.operationId, intentDigest: freezeOperationRequest(input).intentDigest,
        resourceKeys: ["counter"], permissionSnapshot: { scopeId: context.scopeId, epoch: 1 }, expiresAtUtc: "2026-12-05T12:01:00.000Z",
        actor: context.actor, state: "approved" }));
    const result = await dispatcher.submit(context, input);
    assert.equal(result.state, "succeeded");
    assert.deepEqual(store.read().holds, []);
    assert.deepEqual(store.read().operations[0].history.map(entry => entry.kind), ["prepared", "authorized", "dispatching", "result"]);
});

test("F05 historical exact replay rechecks reading rights and keeps transport out of operation identity", async t => {
    let executions = 0;
    let available = true;
    const { dispatcher, store } = setup(t, {
        checkCurrent: () => available ? current : undefined,
        effect: input => ({ operationId: input.operationId, state: "succeeded", result: { count: ++executions } }),
    });
    const input = request();
    const receipt = await dispatcher.submit({ ...context, source: "cli" }, input);
    available = false;
    store.transaction(state => { state.policies[0].epoch++; state.policies[0].grantVersion++; });
    assert.deepEqual(await dispatcher.submit({ ...context, capability: "counter.increment" }, freezeOperationRequest(input)), receipt);
    assert.equal(executions, 1);
    const changed = { ...input, intent: { ...input.intent, parameters: { count: 2 } } };
    await assert.rejects(dispatcher.submit(context, changed), { code: "OperationConflict" });
    await assert.rejects(dispatcher.submit(context, { ...freezeOperationRequest(input), intent: changed.intent }), { code: "OperationConflict" });
    await assert.rejects(dispatcher.submit({ ...context, actor: "other" }, changed), { code: "PermissionDenied" });
    await assert.rejects(dispatcher.submit({ ...context, binding: { ...context.binding, restoreGeneration: "55555555-5555-4555-8555-555555555555" } }, input), { code: "PermissionDenied" });
    assert.equal(executions, 1);
});

test("F05 revoke between authorization and admission rejects without effect", async t => {
    const { dispatcher, store } = setup(t, {
        beforeAdmission: () => { dispatcher.revoke({ scopeId: context.scopeId, revokedCapabilities: ["counter.increment"], revokedSources: [] }); },
        effect: () => assert.fail("dispatched after revocation"),
    });
    const result = await dispatcher.submit(context, request());
    assert.equal(result.error?.code, "PermissionDenied");
    const state = store.read();
    assert.equal(state.operations[0].dispatchDecision?.allow, false);
    assert.deepEqual(state.operations[0].dispatchDecision?.currentPolicyEpochs, { test: 2 });
    assert.deepEqual(state.holds, []);
});

test("F05 capability-only context cannot bypass capability revocation", async t => {
    const { dispatcher, store } = setup(t, {
        effect: () => assert.fail("dispatched a revoked capability"),
    });
    const epoch = dispatcher.revoke({ scopeId: context.scopeId, revokedCapabilities: ["counter-use"], revokedSources: [] });
    const input = request();
    input.authorizationBinding = { kind: "scope-grant", scopeId: context.scopeId, grantVersion: 1, approvedEpoch: epoch };
    assert.equal((await dispatcher.submit({ ...context, capability: "counter-use" }, input)).error?.code, "PermissionDenied");
    assert.equal(store.read().operations[0].capability, "counter-use");
});

test("F05 current scope limits operation names, caller capabilities, and resources", async t => {
    let effects = 0;
    const { dispatcher, store } = setup(t, {
        checkCurrent: () => current,
        effect: input => ({ operationId: input.operationId, state: "succeeded", result: ++effects }),
    });

    const wrongOperation = request();
    wrongOperation.intent.name = "counter.reset";
    assert.equal((await dispatcher.submit({ ...context, capability: "counter-use" }, wrongOperation)).error?.code, "PermissionDenied");
    assert.equal((await dispatcher.submit({ ...context, capability: "ungranted" }, request())).error?.code, "PermissionDenied");

    const wrongResource = request();
    wrongResource.intent.resourceKeys = ["counter", "outside-scope"];
    assert.equal((await dispatcher.submit(context, wrongResource)).error?.code, "PermissionDenied");

    const approvedWrongResource = { ...wrongResource, operationId: randomUUID() };
    const approvalId = randomUUID();
    approvedWrongResource.authorizationBinding = { kind: "approval", approvalId };
    store.transaction(state => state.approvals.push({ approvalId, operationId: approvedWrongResource.operationId,
        intentDigest: freezeOperationRequest(approvedWrongResource).intentDigest, resourceKeys: approvedWrongResource.intent.resourceKeys,
        permissionSnapshot: { scopeId: context.scopeId, epoch: 1 }, expiresAtUtc: "2026-12-05T12:01:00.000Z", actor: context.actor, state: "approved" }));
    assert.equal((await dispatcher.submit(context, approvedWrongResource)).error?.code, "PermissionDenied");
    assert.equal(effects, 0);
    assert.equal(store.read().approvals[0].state, "approved");
    assert.deepEqual(store.read().holds, []);
});

test("F05 trusted resource and credential bindings cannot be omitted or replaced by the caller", async t => {
    let effects = 0;
    const boundCredential = { id: "ref", provider: "fixture", principalIdentity: "account-a", bindingRevision: 2, scope: ["write"], storeKind: "fixture" };
    const { dispatcher, store } = setup(t, {
        checkCurrent: () => ({ ...current, credential: boundCredential }),
        effect: input => ({ operationId: input.operationId, state: "succeeded", result: ++effects }),
    });
    store.transaction(state => {
        state.policies[0].allowedResourceKeys.push("other-counter");
        state.credentials.push({ ...boundCredential, secretVersion: 1, valid: true });
    });

    for (const resourceKeys of [[], ["other-counter"], ["counter", "other-counter"]]) {
        const input = request();
        input.intent.resourceKeys = resourceKeys;
        input.intent.credential = boundCredential;
        assert.equal((await dispatcher.submit(context, input)).error?.code, "PreviewStale");
    }
    assert.equal((await dispatcher.submit(context, request())).error?.code, "CredentialRebindRequired");
    const otherCredential = request();
    otherCredential.intent.credential = { ...boundCredential, id: "other-ref" };
    assert.equal((await dispatcher.submit(context, otherCredential)).error?.code, "CredentialRebindRequired");
    assert.equal(effects, 0);
    assert.deepEqual(store.read().holds, []);
});

test("F05 a cancelled authorized operation cannot enter dispatch", async t => {
    const { dispatcher, store } = setup(t, {
        beforeAdmission: input => { assert.equal(dispatcher.requestCancellation(context, input.operationId).state, "cancelled"); },
        effect: () => assert.fail("dispatched a known cancellation"),
    });
    const input = request();
    const receipt = await dispatcher.submit(context, input);
    assert.equal(receipt.state, "cancelled");
    assert.deepEqual(await dispatcher.submit(context, input), receipt);
    assert.deepEqual(store.read().holds, []);
});

test("F05 an uncertain effect retains holds until current control rights and trusted proof", async t => {
    let executions = 0;
    const { dispatcher, store } = setup(t, {
        effect: () => { executions++; throw new Error("fixture effect interrupted"); },
        verifyEvidence: (_, evidence) => evidence === sha ? "completed" : undefined,
    });
    const input = request();
    const first = await dispatcher.submit(context, input);
    assert.equal(first.state, "interrupted");
    assert.deepEqual(await dispatcher.submit(context, input), first);
    assert.equal((await dispatcher.submit(context, request())).error?.code, "ResourceBusy");
    assert.equal(executions, 1);
    dispatcher.revoke({ scopeId: context.scopeId, revokedCapabilities: ["counter.increment"], revokedSources: ["revoked-source"] });
    assert.throws(() => dispatcher.verify({ ...context, actor: "other" }, input.operationId, sha), { code: "PermissionDenied" });
    assert.throws(() => dispatcher.verify({ ...context, source: "revoked-source" }, input.operationId, sha), { code: "PermissionDenied" });
    assert.throws(() => dispatcher.verify(context, input.operationId, "b".repeat(64)), { code: "EvidenceIncomplete" });
    assert.equal(store.read().holds.length, 1);
    assert.deepEqual(dispatcher.verify(context, input.operationId, sha), first);
    assert.deepEqual(store.read().holds, []);
    assert.deepEqual(store.read().operations[0].history.at(-1), { kind: "verified", outcome: "completed", evidence: sha, actor: context.actor, at: fixed });
});

test("F05 oversized authoritative receipt persists an unknown hold through restart", async t => {
    let effects = 0;
    const { database, dispatcher, store } = setup(t, { effect: input => {
        effects++;
        return { operationId: input.operationId, state: "succeeded", result: "x".repeat(MAX_FRAME_BYTES - 128) };
    } });
    const input = request();
    const receipt = await dispatcher.submit(context, input);
    assert.equal(receipt.state, "interrupted");
    assert.equal(store.read().operations[0].phase, "effect-unknown");
    store.close();

    const reopened = WorkspaceStore.open(database, context.binding);
    try {
        new OperationJournal(reopened).recover(fixed);
        const recovery = new OperationDispatcher(reopened, {
            now: () => fixed, checkCurrent: () => current,
            effect: input => ({ operationId: input.operationId, state: "succeeded", result: ++effects }),
        });
        assert.deepEqual(await recovery.submit(context, input), receipt);
        assert.equal((await recovery.submit(context, request())).error?.code, "ResourceBusy");
        assert.deepEqual(reopened.read().holds, [{ resourceKey: "counter", operationId: input.operationId }]);
        assert.equal(effects, 1);
    } finally {
        reopened.close();
    }
});

test("F05 a result commit with a lost acknowledgement is recovered from the durable receipt", async t => {
    let loseAcknowledgement = false;
    const { database, dispatcher } = setup(t, { effect: input => {
        loseAcknowledgement = true;
        return { operationId: input.operationId, state: "succeeded", result: 1 };
    } }, {
        fault(point) {
            if (point === "after-commit" && loseAcknowledgement) throw new ContractError("StorageCapacityExceeded");
        },
    });
    const input = request();
    await assert.rejects(dispatcher.submit(context, input), { code: "StorageWriteFailed" });

    const reopened = WorkspaceStore.open(database, context.binding);
    try {
        new OperationJournal(reopened).recover(fixed);
        const recovery = new OperationDispatcher(reopened, {
            now: () => fixed, checkCurrent: () => current,
            effect: () => assert.fail("dispatched after committed result"),
        });
        assert.deepEqual(await recovery.submit(context, input), { operationId: input.operationId, state: "succeeded", result: 1 });
        assert.deepEqual(reopened.read().holds, []);
    } finally {
        reopened.close();
    }
});

test("F05 a rolled-back result write persists unknown without repeating the effect", async t => {
    let effects = 0;
    let failNextWrite = false;
    const { database, dispatcher, store } = setup(t, { effect: input => {
        failNextWrite = true;
        return { operationId: input.operationId, state: "succeeded", result: ++effects };
    } }, {
        fault(point) {
            if (point === "before-write" && failNextWrite) {
                failNextWrite = false;
                throw new Error("fixture transient result write failure");
            }
        },
    });
    const input = request();
    const receipt = await dispatcher.submit(context, input);
    assert.equal(receipt.state, "interrupted");
    assert.equal(store.read().operations[0].phase, "effect-unknown");
    assert.deepEqual(await dispatcher.submit(context, input), receipt);
    assert.equal((await dispatcher.submit(context, request())).error?.code, "ResourceBusy");
    assert.equal(effects, 1);
    store.close();

    const reopened = WorkspaceStore.open(database, context.binding);
    try {
        const recovery = new OperationDispatcher(reopened, {
            now: () => fixed, checkCurrent: () => current,
            effect: () => assert.fail("replayed after a transient result write failure"),
            verifyEvidence: (_, evidence) => evidence === sha ? "completed" : undefined,
        });
        assert.deepEqual(recovery.status(context, input.operationId), receipt);
        assert.equal(reopened.read().holds.length, 1);
        assert.deepEqual(recovery.verify(context, input.operationId, sha), receipt);
        assert.deepEqual(reopened.read().holds, []);
    } finally {
        reopened.close();
    }
});

test("F05 persistent result write failure attempts unknown once and recovers after restart", async t => {
    let writes = 0;
    let effects = 0;
    let unavailable = false;
    const { database, dispatcher, store } = setup(t, { effect: input => {
        unavailable = true;
        return { operationId: input.operationId, state: "succeeded", result: ++effects };
    } }, {
        fault(point) {
            if (point === "before-write" && unavailable) {
                writes++;
                throw new Error("fixture persistent result write failure");
            }
        },
    });
    const input = request();
    await assert.rejects(dispatcher.submit(context, input), { code: "StorageWriteFailed" });
    assert.equal(writes, 2);
    assert.equal(effects, 1);
    assert.equal(store.read().operations[0].phase, "dispatching");
    assert.equal(store.read().holds.length, 1);
    store.close();

    const reopened = WorkspaceStore.open(database, context.binding);
    try {
        new OperationJournal(reopened).recover(fixed);
        const recovery = new OperationDispatcher(reopened, {
            now: () => fixed, checkCurrent: () => current,
            effect: () => assert.fail("replayed after persistent result write failure"),
        });
        assert.equal((await recovery.submit(context, input)).state, "interrupted");
        assert.equal((await recovery.submit(context, request())).error?.code, "ResourceBusy");
        assert.equal(reopened.read().holds.length, 1);
        assert.equal(effects, 1);
    } finally {
        reopened.close();
    }
});

test("F05 cancellation acknowledgement keeps running state and the held resource", async t => {
    let finish!: () => void;
    const pending = new Promise<void>(resolve => { finish = resolve; });
    const { dispatcher, store } = setup(t, { effect: async input => {
        await pending;
        return { operationId: input.operationId, state: "cancelled" };
    } });
    const input = request();
    const submission = dispatcher.submit(context, input);
    dispatcher.revoke({ scopeId: context.scopeId, revokedSources: [], revokedCapabilities: ["counter.increment"] });
    dispatcher.acknowledgeCancellation(input.operationId);
    assert.equal(dispatcher.status(context, input.operationId)?.state, "running");
    assert.equal(store.read().holds.length, 1);
    finish();
    assert.equal((await submission).state, "cancelled");
    assert.deepEqual(store.read().holds, []);
});
