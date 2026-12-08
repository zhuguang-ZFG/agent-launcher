// F09 逐模型请求子操作账本：R1→工具→R2 的序号/摘要/父关联、重复查询零新建、迟到结算不串项、
// 崩溃重放续号与父取消阻止新一轮。

import assert from "node:assert/strict";
import { createHash, randomUUID } from "node:crypto";
import { mkdtempSync, readdirSync, realpathSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test, { type TestContext } from "node:test";
import { validateContract } from "../../../packages/contracts/src/index.ts";
import type { DigestReference, ImmutableReference, Uuid } from "../../../packages/contracts/src/index.ts";
import { ModelRequestLedger, requestDigestOf } from "../../../packages/agent-runtime/src/model-requests.ts";

const fixedClock = () => "2026-12-08T00:00:00.000Z";

function sha(text: string): string {
    return createHash("sha256").update(text, "utf8").digest("hex");
}

function setup(t: TestContext): string {
    const directory = mkdtempSync(join(realpathSync(tmpdir()), "AgentLauncher-tests-f09-model-requests-"));
    t.after(() => rmSync(directory, { recursive: true, force: true }));
    return directory;
}

function filesIn(directory: string): string[] {
    return readdirSync(directory).sort();
}

function contextRef(label: string): DigestReference {
    return { id: randomUUID(), digest: sha(label) };
}

function modelBinding(): ImmutableReference {
    return { id: randomUUID(), version: "1.0.0", digest: sha("model-binding") };
}

function frozenInput(
    parent: Uuid, ordinal: number, context: DigestReference, binding: ImmutableReference, extra: Record<string, unknown> = {},
): unknown {
    return {
        parentPromptOperationId: parent,
        requestOrdinal: ordinal,
        contextSnapshotRef: context,
        modelBindingRef: binding,
        requestManifest: { messageManifestDigest: sha(`messages-${ordinal}`), toolSchemaDigest: sha("tools"), ...extra },
    };
}

test("F09 request digest is canonical and sensitive to the frozen ordinal/context", () => {
    const parent = randomUUID();
    const context = contextRef("context");
    const binding = modelBinding();
    const input = frozenInput(parent, 1, context, binding);
    assert.equal(requestDigestOf(input), requestDigestOf(structuredClone(input)));
    assert.match(requestDigestOf(input), /^[0-9a-f]{64}$/u);

    // 键顺序不影响规范化摘要；序号、Context 或工具结果改变即换摘要。
    const reordered = {
        requestManifest: (input as { requestManifest: unknown }).requestManifest,
        modelBindingRef: binding,
        contextSnapshotRef: context,
        requestOrdinal: 1,
        parentPromptOperationId: parent,
    };
    assert.equal(requestDigestOf(reordered), requestDigestOf(input));
    assert.notEqual(requestDigestOf(frozenInput(parent, 2, context, binding)), requestDigestOf(input));
    assert.notEqual(requestDigestOf(frozenInput(parent, 1, contextRef("other"), binding)), requestDigestOf(input));
    assert.notEqual(
        requestDigestOf(frozenInput(parent, 1, context, binding, { toolResults: [sha("tool-result")] })),
        requestDigestOf(input),
    );
});

test("F09 R1→tool→R2 allocate distinct sub-operations with ordinals 1/2 on the same parent", (t) => {
    const directory = setup(t);
    const parent = randomUUID();
    const sessionId = randomUUID();
    const attemptId = randomUUID();
    const ledger = new ModelRequestLedger({ directory, sessionId, attemptId, parentPromptOperationId: parent, now: fixedClock });
    const binding = modelBinding();

    const r1Context = contextRef("context-r1");
    const r1 = ledger.allocate({
        contextSnapshotRef: r1Context,
        modelBindingRef: binding,
        admissionEpoch: 4,
        requestDigest: requestDigestOf(frozenInput(parent, 1, r1Context, binding)),
    });
    validateContract("ModelRequestLink", r1);
    assert.equal(r1.schemaVersion, 1);
    assert.equal(r1.parentPromptOperationId, parent);
    assert.equal(r1.sessionId, sessionId);
    assert.equal(r1.attemptId, attemptId);
    assert.equal(r1.requestOrdinal, 1);
    assert.equal(r1.previousModelOperationId, undefined);
    assert.equal(r1.admissionEpoch, 4);
    assert.deepEqual(r1.contextSnapshotRef, r1Context);

    // 工具结果后封存新的 child ContextSnapshot，再登记 R2。
    const r2Context = contextRef("context-r2-after-tool");
    const r2 = ledger.allocate({
        contextSnapshotRef: r2Context,
        modelBindingRef: binding,
        admissionEpoch: 4,
        requestDigest: requestDigestOf(frozenInput(parent, 2, r2Context, binding, { toolResultDigest: sha("tool-result-1") })),
    });
    validateContract("ModelRequestLink", r2);
    assert.notEqual(r2.operationId, r1.operationId);
    assert.notEqual(r2.requestDigest, r1.requestDigest);
    assert.equal(r2.requestOrdinal, 2);
    assert.equal(r2.previousModelOperationId, r1.operationId);
    assert.equal(r2.parentPromptOperationId, parent);
    assert.equal(filesIn(directory).length, 2);

    // 已持久化的链接可原样读回。
    assert.deepEqual(ledger.query(r1.operationId), r1);
    assert.deepEqual(ledger.query(r2.operationId), r2);
    assert.equal(ledger.query(randomUUID()), undefined);
});

test("F09 duplicate parent query is read-only and duplicate allocate replays the original link", (t) => {
    const directory = setup(t);
    const parent = randomUUID();
    const ledger = new ModelRequestLedger({
        directory, sessionId: randomUUID(), attemptId: randomUUID(), parentPromptOperationId: parent, now: fixedClock,
    });
    const binding = modelBinding();
    const context = contextRef("context-r1");
    const digest = requestDigestOf(frozenInput(parent, 1, context, binding));
    const r1 = ledger.allocate({ contextSnapshotRef: context, modelBindingRef: binding, admissionEpoch: 1, requestDigest: digest });

    const before = filesIn(directory);
    assert.deepEqual(ledger.findLatest(parent), r1);
    assert.deepEqual(ledger.query(r1.operationId), r1);
    assert.equal(ledger.findLatest(randomUUID()), undefined);
    assert.deepEqual(filesIn(directory), before, "queries must not create or rewrite files");

    // 同一冻结输入的重放不得重建记录或占用新序号。
    const replay = ledger.allocate({ contextSnapshotRef: context, modelBindingRef: binding, admissionEpoch: 1, requestDigest: digest });
    assert.equal(replay.operationId, r1.operationId);
    assert.equal(replay.requestOrdinal, 1);
    assert.deepEqual(filesIn(directory), before);
});

test("F09 late settle of R1 does not touch R2 and conflicting re-settle is rejected", (t) => {
    const directory = setup(t);
    const parent = randomUUID();
    const ledger = new ModelRequestLedger({
        directory, sessionId: randomUUID(), attemptId: randomUUID(), parentPromptOperationId: parent, now: fixedClock,
    });
    const binding = modelBinding();
    const r1Context = contextRef("context-r1");
    const r1 = ledger.allocate({
        contextSnapshotRef: r1Context, modelBindingRef: binding, admissionEpoch: 2,
        requestDigest: requestDigestOf(frozenInput(parent, 1, r1Context, binding)),
    });
    const r2Context = contextRef("context-r2");
    const r2 = ledger.allocate({
        contextSnapshotRef: r2Context, modelBindingRef: binding, admissionEpoch: 2,
        requestDigest: requestDigestOf(frozenInput(parent, 2, r2Context, binding)),
    });

    const settlement = ledger.settle(r1.operationId, { state: "settled", resultDigest: sha("r1-result") });
    assert.equal(settlement.state, "settled");
    assert.equal(settlement.resultDigest, sha("r1-result"));
    assert.equal(settlement.settledAt, fixedClock());
    // 迟到事件只结算原 Operation：R2 保持未结。
    assert.equal(ledger.settlementOf(r2.operationId), null);
    assert.equal(ledger.settlementOf(r1.operationId)?.state, "settled");

    // 幂等重复结清不抛；换终态或换结果摘要按 OperationConflict 拒绝。
    assert.equal(ledger.settle(r1.operationId, { state: "settled", resultDigest: sha("r1-result") }).state, "settled");
    assert.throws(() => ledger.settle(r1.operationId, { state: "failed" }), { code: "OperationConflict" });
    assert.throws(() => ledger.settle(r1.operationId, { state: "settled", resultDigest: sha("other") }), { code: "OperationConflict" });
    assert.throws(() => ledger.settle(randomUUID(), { state: "settled" }), { code: "OperationConflict" });
    assert.equal(ledger.settlementOf(r2.operationId), null);
});

test("F09 crash replay reloads the same links and continues at the next ordinal", (t) => {
    const directory = setup(t);
    const parent = randomUUID();
    const sessionId = randomUUID();
    const attemptId = randomUUID();
    const binding = modelBinding();
    const first = new ModelRequestLedger({ directory, sessionId, attemptId, parentPromptOperationId: parent, now: fixedClock });
    const r1Context = contextRef("context-r1");
    const r1 = first.allocate({
        contextSnapshotRef: r1Context, modelBindingRef: binding, admissionEpoch: 1,
        requestDigest: requestDigestOf(frozenInput(parent, 1, r1Context, binding)),
    });
    const r2Context = contextRef("context-r2");
    const r2 = first.allocate({
        contextSnapshotRef: r2Context, modelBindingRef: binding, admissionEpoch: 1,
        requestDigest: requestDigestOf(frozenInput(parent, 2, r2Context, binding)),
    });
    first.settle(r1.operationId, { state: "failed" });

    // 模拟进程重启：同一目录重建账本。
    const reopened = new ModelRequestLedger({ directory, sessionId, attemptId, parentPromptOperationId: parent, now: fixedClock });
    assert.deepEqual(reopened.query(r1.operationId), r1);
    assert.deepEqual(reopened.query(r2.operationId), r2);
    assert.equal(reopened.settlementOf(r1.operationId)?.state, "failed");
    assert.deepEqual(reopened.findLatest(parent), r2);

    const r3Context = contextRef("context-r3");
    const r3 = reopened.allocate({
        contextSnapshotRef: r3Context, modelBindingRef: binding, admissionEpoch: 2,
        requestDigest: requestDigestOf(frozenInput(parent, 3, r3Context, binding)),
    });
    validateContract("ModelRequestLink", r3);
    assert.equal(r3.requestOrdinal, 3);
    assert.equal(r3.previousModelOperationId, r2.operationId);
    assert.equal(filesIn(directory).length, 3);
});

test("F09 parent cancel closes the prompt and blocks further allocation across reopen", (t) => {
    const directory = setup(t);
    const parent = randomUUID();
    const sessionId = randomUUID();
    const ledger = new ModelRequestLedger({
        directory, sessionId, attemptId: randomUUID(), parentPromptOperationId: parent, now: fixedClock,
    });
    const binding = modelBinding();
    const context = contextRef("context-r1");
    const r1 = ledger.allocate({
        contextSnapshotRef: context, modelBindingRef: binding, admissionEpoch: 1,
        requestDigest: requestDigestOf(frozenInput(parent, 1, context, binding)),
    });
    ledger.cancelParent(parent);
    ledger.cancelParent(parent);
    const filesAfterCancel = filesIn(directory);
    assert.equal(filesAfterCancel.filter(name => name.endsWith(".closed.json")).length, 1);
    assert.throws(() => ledger.allocate({
        contextSnapshotRef: contextRef("context-r2"), modelBindingRef: binding, admissionEpoch: 1,
        requestDigest: requestDigestOf(frozenInput(parent, 2, contextRef("context-r2"), binding)),
    }), { code: "OperationConflict" });
    // 已分配子请求仍可按权威结果结清。
    assert.equal(ledger.settle(r1.operationId, { state: "cancelled" }).state, "cancelled");

    const reopened = new ModelRequestLedger({
        directory, sessionId, attemptId: randomUUID(), parentPromptOperationId: parent, now: fixedClock,
    });
    assert.throws(() => reopened.allocate({
        contextSnapshotRef: contextRef("context-r3"), modelBindingRef: binding, admissionEpoch: 1,
        requestDigest: requestDigestOf(frozenInput(parent, 3, contextRef("context-r3"), binding)),
    }), { code: "OperationConflict" });
    // 其他父 prompt 在自己的账本实例中不受影响。
    const otherParent = randomUUID();
    const other = new ModelRequestLedger({
        directory, sessionId, attemptId: randomUUID(), parentPromptOperationId: otherParent, now: fixedClock,
    });
    const otherContext = contextRef("context-other");
    const otherLink = other.allocate({
        contextSnapshotRef: otherContext, modelBindingRef: binding, admissionEpoch: 1,
        requestDigest: requestDigestOf(frozenInput(otherParent, 1, otherContext, binding)),
    });
    assert.equal(otherLink.requestOrdinal, 1);
    assert.throws(() => other.cancelParent(parent), { code: "InvalidInput" });
});

test("F09 ledger refuses invalid options and malformed inputs", (t) => {
    const directory = setup(t);
    const parent = randomUUID();
    assert.throws(() => new ModelRequestLedger({
        directory: join(directory, "missing"), sessionId: randomUUID(), attemptId: randomUUID(),
        parentPromptOperationId: parent, now: fixedClock,
    }), { code: "InvalidInput" });
    assert.throws(() => new ModelRequestLedger({
        directory, sessionId: "not-a-uuid", attemptId: randomUUID(), parentPromptOperationId: parent, now: fixedClock,
    }), { code: "InvalidInput" });

    const ledger = new ModelRequestLedger({
        directory, sessionId: randomUUID(), attemptId: randomUUID(), parentPromptOperationId: parent, now: fixedClock,
    });
    const binding = modelBinding();
    const context = contextRef("context-r1");
    assert.throws(() => ledger.allocate({
        contextSnapshotRef: context, modelBindingRef: binding, admissionEpoch: -1,
        requestDigest: requestDigestOf(frozenInput(parent, 1, context, binding)),
    }), { code: "InvalidInput" });
    assert.throws(() => ledger.allocate({
        contextSnapshotRef: context, modelBindingRef: binding, admissionEpoch: 1, requestDigest: "not-a-digest",
    }), { code: "InvalidInput" });
    assert.throws(() => ledger.settle(randomUUID(), { state: "bogus" as "settled" }), { code: "InvalidInput" });
    assert.equal(filesIn(directory).length, 0);
});
