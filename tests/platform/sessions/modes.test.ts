// F09-B 会话模式：默认 ask+suggest+local、query 同水位快照、preview/apply CAS、限额解析与队列项复核。

import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import test from "node:test";
import { canonicalize, ContractError, validateContract } from "../../../packages/contracts/src/index.ts";
import type {
    AutoRunLimits, ImmutableReference, ModeSelection, SessionModeChangeRequest, WorkMode,
} from "../../../packages/contracts/src/index.ts";
import {
    classifyPendingInputs, createDefaultModeState, SessionModeService,
} from "../../../packages/workspace-service/src/sessions/modes.ts";
import type {
    ModeDefinition, ModePreviewContext, PendingModeInput, SessionModeServiceOptions, SessionModeState,
} from "../../../packages/workspace-service/src/sessions/modes.ts";

const sessionId = "9a9a9a9a-9a9a-4a9a-8a9a-9a9a9a9a9a9a";
const streamId = "5b5b5b5b-5b5b-4b5b-8b5b-5b5b5b5b5b5b";
const streamEpoch = "6c6c6c6c-6c6c-4c6c-8c6c-6c6c6c6c6c6c";
const operationId = "0a0a0a0a-0a0a-4a0a-8a0a-0a0a0a0a0a0a";
const otherOperationId = "0b0b0b0b-0b0b-4b0b-8b0b-0b0b0b0b0b0b";
const askDefinitionId = "a0a0a0a0-a0a0-4a0a-8a0a-a0a0a0a0a0a0";
const planDefinitionId = "b0b0b0b0-b0b0-4b0b-8b0b-b0b0b0b0b0b0";
const buildDefinitionId = "c0c0c0c0-c0c0-4c0c-8c0c-c0c0c0c0c0c0";
const debugDefinitionId = "d0d0d0d0-d0d0-4d0d-8d0d-d0d0d0d0d0d0";
const roleTemplateId = "1e1e1e1e-1e1e-4e1e-8e1e-1e1e1e1e1e1e";
const capabilityCeilingId = "2f2f2f2f-2f2f-4f2f-8f2f-2f2f2f2f2f2f";
const completionCriteriaId = "3a3a3a3a-3a3a-4a3a-8a3a-3a3a3a3a3a3a";
const capabilityPreviewId = "4b4b4b4b-4b4b-4b4b-8b4b-4b4b4b4b4b4b";
const executionGraphId = "5c5c5c5c-5c5c-4c5c-8c5c-5c5c5c5c5c5c";
const limitsId = "6d6d6d6d-6d6d-4d6d-8d6d-6d6d6d6d6d6d";
const budgetId = "7e7e7e7e-7e7e-4e7e-8e7e-7e7e7e7e7e7e";
const stopRuleId = "8f8f8f8f-8f8f-4f8f-8f8f-8f8f8f8f8f8f";
const foreignBindingId = "fe0fe0fe-0fe0-4fe0-8fe0-fe0fe0fe0fe0";
const runningOperationId = "aa0aa0aa-0aa0-4aa0-8aa0-aa0aa0aa0aa0";
const pendingOperationA = "ab0ab0ab-0ab0-4ab0-8ab0-ab0ab0ab0ab0";
const pendingOperationB = "ac0ac0ac-0ac0-4ac0-8ac0-ac0ac0ac0ac0";
const pendingOperationC = "ad0ad0ad-0ad0-4ad0-8ad0-ad0ad0ad0ad0";
const pendingEntryA = "ba0ba0ba-0ba0-4ba0-8ba0-ba0ba0ba0ba0";
const pendingEntryB = "bb0bb0bb-0bb0-4bb0-8bb0-bb0bb0bb0bb0";
const pendingEntryC = "bc0bc0bc-0bc0-4bc0-8bc0-bc0bc0bc0bc0";

function reference(id: string, digest: string, version = "1"): ImmutableReference {
    return { id, version, digest };
}

const roleTemplateRef = reference(roleTemplateId, "1f".repeat(32));
const capabilityCeilingRef = reference(capabilityCeilingId, "2a".repeat(32));
const completionCriteriaRef = reference(completionCriteriaId, "3b".repeat(32));
const capabilityPreviewRef = reference(capabilityPreviewId, "4c".repeat(32));
const executionGraphRef = reference(executionGraphId, "5d".repeat(32));

const definitions: Readonly<Partial<Record<WorkMode, ModeDefinition>>> = {
    ask: {
        definitionRef: reference(askDefinitionId, "a1".repeat(32)),
        promptRole: "plan",
        roleTemplateRef,
        capabilityCeilingRef,
        completionCriteriaRef,
        implemented: true,
    },
    plan: {
        definitionRef: reference(planDefinitionId, "b2".repeat(32)),
        promptRole: "plan",
        roleTemplateRef,
        capabilityCeilingRef,
        completionCriteriaRef,
        implemented: true,
    },
    build: {
        definitionRef: reference(buildDefinitionId, "c3".repeat(32)),
        promptRole: "build",
        roleTemplateRef,
        capabilityCeilingRef,
        completionCriteriaRef,
        implemented: true,
    },
    debug: {
        definitionRef: reference(debugDefinitionId, "d4".repeat(32)),
        promptRole: "debug",
        roleTemplateRef,
        capabilityCeilingRef,
        completionCriteriaRef,
        implemented: false,
    },
};

const limitsRef = reference(limitsId, "6a".repeat(32));
const autoRunLimits: AutoRunLimits = {
    modelCalls: 6,
    toolOperations: 20,
    maxRepairRounds: 3,
    maxElapsedMs: 900000,
    budgetRef: reference(budgetId, "7b".repeat(32)),
    noProgressRounds: 2,
    stopRuleRefs: [reference(stopRuleId, "8c".repeat(32))],
};
const fixedNow = new Date("2026-12-08T10:00:00.000Z");
const cursor = { streamId, streamEpoch, sequence: 7 };

function definitionOf(workMode: WorkMode): ModeDefinition {
    const definition = definitions[workMode];
    if (definition === undefined) throw new Error(`missing fixture definition ${workMode}`);
    return definition;
}

function createService(overrides: Partial<SessionModeServiceOptions> = {}): SessionModeService {
    return new SessionModeService({
        definitions,
        now: () => fixedNow,
        resolveAutoRunLimits: ref => ref.id === limitsRef.id && ref.digest === limitsRef.digest ? autoRunLimits : undefined,
        ...overrides,
    });
}

function selectionFor(workMode: WorkMode, overrides: Partial<ModeSelection> = {}): ModeSelection {
    return {
        workMode,
        executionPolicy: "suggest",
        environment: { kind: "single", target: { kind: "local" } },
        definitionRef: definitionOf(workMode).definitionRef,
        ...overrides,
    };
}

function requestFor(
    state: SessionModeState, selection: ModeSelection, expected: { session?: number; mode?: number } = {},
): SessionModeChangeRequest {
    return {
        sessionId: state.sessionId,
        expectedSessionRevision: expected.session ?? state.sessionRevision,
        expectedModeRevision: expected.mode ?? state.modeRevision,
        selection,
    };
}

function previewContext(overrides: Partial<ModePreviewContext> = {}): ModePreviewContext {
    return { effectiveCapabilityPreviewRef: capabilityPreviewRef, ...overrides };
}

function contractError(code: string, field?: string) {
    return (error: unknown): boolean => error instanceof ContractError && error.code === code &&
        (field === undefined || error.message.includes(field));
}

function digestOf(value: unknown): string {
    return createHash("sha256").update(canonicalize(value), "utf8").digest("hex");
}

test("AP16.04 default mode state is ask+suggest+local with no binding yet", () => {
    const state = createDefaultModeState(sessionId, definitions);
    assert.equal(state.modeRevision, 0);
    assert.equal(state.binding, null);
    assert.equal(state.selection.workMode, "ask");
    assert.equal(state.selection.executionPolicy, "suggest");
    assert.deepEqual(state.selection.environment, { kind: "single", target: { kind: "local" } });
    assert.deepEqual(state.selection.definitionRef, definitionOf("ask").definitionRef);
    assert.equal("autoRunLimitsRef" in state.selection, false);
    assert.throws(() => createDefaultModeState(sessionId, { plan: definitionOf("plan") }),
        contractError("ModeUnavailable"));
});

test("AP16.04 queryMode returns a contract-valid snapshot at the caller watermark", () => {
    const service = createService();
    const state = createDefaultModeState(sessionId, definitions, { sessionRevision: 4, permissionEpoch: 2 });
    const operationRef = reference(runningOperationId, "ae".repeat(32));
    const snapshot = service.queryMode(state, {
        cursor,
        currentOperationModeRefs: [operationRef],
        pendingInputEntryRefs: [],
        capabilityPreviewRef,
    });
    assert.doesNotThrow(() => validateContract("SessionModeSnapshot", snapshot));
    assert.equal(snapshot.sessionRevision, 4);
    assert.deepEqual(snapshot.cursor, cursor);
    assert.equal(snapshot.modeBinding, null);
    assert.deepEqual(snapshot.currentOperationModeRefs, [operationRef]);
    assert.deepEqual(snapshot.pendingInputEntryRefs, []);
});

test("AP16.04 preview then apply binds revision 1 with stable plan and recomputable binding digest", () => {
    const service = createService();
    const state = createDefaultModeState(sessionId, definitions, { sessionRevision: 2 });
    const request = requestFor(state, selectionFor("build"));
    const first = service.previewModeChange(state, request, previewContext());
    const second = service.previewModeChange(state, request, previewContext());
    assert.notEqual(first.id, second.id);
    assert.equal(first.digest, second.digest);
    assert.equal(first.expiresAt, "2026-12-08T10:05:00.000Z");
    assert.equal(first.beforeRef, null);
    assert.equal(first.expectedSessionRevision, 2);
    assert.equal(first.expectedModeRevision, 0);
    assert.equal(state.binding, null);
    assert.equal(state.modeRevision, 0);

    const expectedContextDigest = digestOf({
        beforeRef: null,
        afterSelection: first.afterSelection,
        expectedSessionRevision: 2,
        expectedModeRevision: 0,
        permissionEpoch: 0,
    });
    assert.equal(first.contextBindingDigest, expectedContextDigest);
    assert.equal(first.digest, digestOf({
        sessionId: first.sessionId,
        action: first.action,
        beforeRef: first.beforeRef,
        afterSelection: first.afterSelection,
        expectedSessionRevision: first.expectedSessionRevision,
        expectedModeRevision: first.expectedModeRevision,
        affectedPendingOperationRefs: first.affectedPendingOperationRefs,
        affectedInputEntryRefs: first.affectedInputEntryRefs,
        runningOperationRefs: first.runningOperationRefs,
        effectiveCapabilityPreviewRef: first.effectiveCapabilityPreviewRef,
        contextBindingDigest: first.contextBindingDigest,
        permissionEpoch: first.permissionEpoch,
    }));

    const applied = service.applyModeChange(state, {
        plan: first, planRef: { id: first.id, digest: first.digest }, operationId,
    });
    assert.equal(applied.receipt.state, "succeeded");
    assert.equal(applied.receipt.operationId, operationId);
    assert.deepEqual(applied.receipt.result, applied.binding);
    assert.equal(applied.binding.revision, 1);
    assert.equal(applied.binding.sessionId, sessionId);
    assert.equal(applied.binding.promptRole, "build");
    assert.equal(applied.binding.createdByOperationId, operationId);
    assert.deepEqual(applied.binding.selection, first.afterSelection);
    assert.equal(applied.state.modeRevision, 1);
    assert.equal(applied.state.sessionRevision, 2);
    assert.deepEqual(applied.state.selection, first.afterSelection);
    assert.match(applied.binding.id, /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/u);
    assert.equal(applied.binding.digest, digestOf({
        id: applied.binding.id,
        revision: 1,
        sessionId,
        selection: applied.binding.selection,
        promptRole: applied.binding.promptRole,
        roleTemplateRef: applied.binding.roleTemplateRef,
        capabilityCeilingRef: applied.binding.capabilityCeilingRef,
        completionCriteriaRef: applied.binding.completionCriteriaRef,
        createdByOperationId: operationId,
    }));
    const snapshot = service.queryMode(applied.state, { cursor, capabilityPreviewRef });
    assert.deepEqual(snapshot.modeBinding, applied.binding);
});

test("AP16.04 apply rejects stale watermarks, changed permission epochs and replayed plans", () => {
    const service = createService();
    const state = createDefaultModeState(sessionId, definitions, { sessionRevision: 3 });
    const sessionStale = service.previewModeChange(state, requestFor(state, selectionFor("plan"), { session: 9 }), previewContext());
    assert.throws(() => service.applyModeChange(state, { plan: sessionStale, operationId }),
        contractError("PreviewStale", "expectedSessionRevision"));
    const modeStale = service.previewModeChange(state, requestFor(state, selectionFor("plan"), { mode: 4 }), previewContext());
    assert.throws(() => service.applyModeChange(state, { plan: modeStale, operationId }),
        contractError("PreviewStale", "expectedModeRevision"));

    const fresh = service.previewModeChange(state, requestFor(state, selectionFor("plan")), previewContext());
    const applied = service.applyModeChange(state, { plan: fresh, operationId });
    assert.equal(applied.binding.revision, 1);
    assert.throws(() => service.applyModeChange(applied.state, { plan: fresh, operationId }),
        contractError("PreviewStale", "expectedModeRevision"));

    const epochPreview = service.previewModeChange(state, requestFor(state, selectionFor("plan")), previewContext());
    const revoked: SessionModeState = { ...state, permissionEpoch: state.permissionEpoch + 1 };
    assert.throws(() => service.applyModeChange(revoked, { plan: epochPreview, operationId }),
        contractError("PreviewStale", "permissionEpoch"));
});

test("AP16.04 within-grant-auto requires a resolvable AutoRunLimits reference", () => {
    const service = createService();
    const state = createDefaultModeState(sessionId, definitions);
    const missing = selectionFor("build", { executionPolicy: "within-grant-auto" });
    assert.throws(() => service.previewModeChange(state, requestFor(state, missing), previewContext()),
        contractError("InvalidInput", "autoRunLimitsRef"));
    const unexpected = selectionFor("build", { autoRunLimitsRef: limitsRef });
    assert.throws(() => service.previewModeChange(state, requestFor(state, unexpected), previewContext()),
        contractError("InvalidInput", "autoRunLimitsRef"));

    const unregistered = selectionFor("build", {
        executionPolicy: "within-grant-auto", autoRunLimitsRef: reference(limitsId, "9d".repeat(32)),
    });
    assert.throws(() => service.previewModeChange(state, requestFor(state, unregistered), previewContext()),
        contractError("InvalidInput", "autoRunLimitsRef"));
    const broken = createService({ resolveAutoRunLimits: () => ({ ...autoRunLimits, modelCalls: 0 }) });
    const resolvable = selectionFor("build", {
        executionPolicy: "within-grant-auto", autoRunLimitsRef: limitsRef,
    });
    assert.throws(() => broken.previewModeChange(state, requestFor(state, resolvable), previewContext()),
        contractError("InvalidInput", "AutoRunLimits"));

    const applied = service.applyModeChange(state, {
        plan: service.previewModeChange(state, requestFor(state, resolvable), previewContext()), operationId,
    });
    assert.equal(applied.binding.selection.executionPolicy, "within-grant-auto");
    assert.deepEqual(applied.binding.selection.autoRunLimitsRef, limitsRef);
});

test("AP16.04 multi-target environments reject duplicate ids and enforce 2..16 targets", () => {
    const service = createService();
    const state = createDefaultModeState(sessionId, definitions);
    const multi = (ids: string[]): ModeSelection => selectionFor("build", {
        environment: {
            kind: "multi-target",
            targets: ids.map(id => ({ id, target: { kind: "local" } })),
            executionGraphRef,
        },
    });
    assert.throws(() => service.previewModeChange(state, requestFor(state, multi(["dut-a", "dut-a"])), previewContext()),
        contractError("InvalidInput", "dut-a"));
    assert.throws(() => service.previewModeChange(state, requestFor(state, multi(["dut-a"])), previewContext()),
        contractError("InvalidContract"));
    const seventeen = Array.from({ length: 17 }, (_, index) => `dut-${index}`);
    assert.throws(() => service.previewModeChange(state, requestFor(state, multi(seventeen)), previewContext()),
        contractError("InvalidContract"));

    const accepted = service.previewModeChange(state, requestFor(state, multi(["dut-a", "dut-b"])), previewContext());
    assert.equal(accepted.afterSelection.environment.kind, "multi-target");
});

test("AP16.04 unknown, unimplemented or mismatched mode definitions are ModeUnavailable", () => {
    const service = createService();
    const state = createDefaultModeState(sessionId, definitions);
    const unknownReview: ModeSelection = {
        workMode: "review",
        executionPolicy: "suggest",
        environment: { kind: "single", target: { kind: "local" } },
        definitionRef: reference(roleTemplateId, "ac".repeat(32)),
    };
    assert.throws(() => service.previewModeChange(state, requestFor(state, unknownReview), previewContext()),
        contractError("ModeUnavailable", "review"));
    assert.throws(() => service.previewModeChange(state, requestFor(state, selectionFor("debug")), previewContext()),
        contractError("ModeUnavailable", "debug"));
    const mismatched = selectionFor("build", { definitionRef: definitionOf("ask").definitionRef });
    assert.throws(() => service.previewModeChange(state, requestFor(state, mismatched), previewContext()),
        contractError("ModeUnavailable", "definitionRef"));
});

test("AP16.04 two windows preview from one watermark and only the first apply wins", () => {
    const service = createService();
    const state = createDefaultModeState(sessionId, definitions, { sessionRevision: 1 });
    const windowA = service.previewModeChange(state, requestFor(state, selectionFor("plan")), previewContext());
    const windowB = service.previewModeChange(state, requestFor(state, selectionFor("build")), previewContext());
    assert.equal(windowA.digest === windowB.digest, false);
    const first = service.applyModeChange(state, { plan: windowA, operationId });
    assert.equal(first.binding.revision, 1);
    assert.throws(() => service.applyModeChange(first.state, { plan: windowB, operationId: otherOperationId }),
        contractError("PreviewStale", "expectedModeRevision"));
});

test("AP16.04 historical sessions bind explicitly at modeRevision 0 with matching snapshot watermark", () => {
    const service = createService();
    const historical = createDefaultModeState(sessionId, definitions, { sessionRevision: 12 });
    assert.equal(historical.binding, null);
    const snapshot = service.queryMode(historical, { cursor: { ...cursor, sequence: 12 }, capabilityPreviewRef });
    assert.equal(snapshot.sessionRevision, 12);
    assert.equal(snapshot.modeBinding, null);

    const plan = service.previewModeChange(historical, requestFor(historical, selectionFor("plan")), previewContext());
    assert.equal(plan.beforeRef, null);
    assert.equal(plan.expectedModeRevision, 0);
    assert.equal(plan.expectedSessionRevision, 12);
    const applied = service.applyModeChange(historical, { plan, operationId });
    assert.equal(applied.binding.revision, 1);
    assert.equal(applied.state.modeRevision, 1);
    const bound = service.queryMode(applied.state, { cursor: { ...cursor, sequence: 12 }, capabilityPreviewRef });
    assert.deepEqual(bound.modeBinding, applied.binding);
});

test("AP16.04 preview lists pending work that no longer matches the requested selection", () => {
    const service = createService();
    const state = createDefaultModeState(sessionId, definitions);
    const bound = service.applyModeChange(state, {
        plan: service.previewModeChange(state, requestFor(state, selectionFor("plan")), previewContext()), operationId,
    });
    const currentRef = reference(bound.binding.id, bound.binding.digest, String(bound.binding.revision));
    const context = previewContext({
        runningOperationRefs: [reference(runningOperationId, "ae".repeat(32))],
        pendingOperations: [
            { ref: reference(pendingOperationA, "af".repeat(32)), modeBindingRef: currentRef },
            { ref: reference(pendingOperationB, "b1".repeat(32)), modeBindingRef: null },
            { ref: reference(pendingOperationC, "b2".repeat(32)), modeBindingRef: reference(foreignBindingId, currentRef.digest) },
        ],
        pendingInputEntries: [
            { ref: reference(pendingEntryA, "b3".repeat(32)), workMode: "plan", modeBindingRef: currentRef },
            { ref: reference(pendingEntryB, "b4".repeat(32)), workMode: "ask", modeBindingRef: currentRef },
            { ref: reference(pendingEntryC, "b5".repeat(32)), workMode: "plan", modeBindingRef: null },
        ],
    });
    const plan = service.previewModeChange(bound.state, requestFor(bound.state, selectionFor("plan")), context);
    assert.deepEqual(plan.affectedPendingOperationRefs.map(ref => ref.id), [pendingOperationB, pendingOperationC]);
    assert.deepEqual(plan.affectedInputEntryRefs.map(ref => ref.id), [pendingEntryB]);
    assert.deepEqual(plan.runningOperationRefs.map(ref => ref.id), [runningOperationId]);
});

test("AP16.04 classifyPendingInputs flags mismatched entries and keeps matching ones", () => {
    const service = createService();
    const state = createDefaultModeState(sessionId, definitions);
    const applied = service.applyModeChange(state, {
        plan: service.previewModeChange(state, requestFor(state, selectionFor("plan")), previewContext()), operationId,
    });
    const bindingRef = reference(applied.binding.id, applied.binding.digest, String(applied.binding.revision));
    const entries: PendingModeInput[] = [
        { ref: reference(pendingEntryA, "b3".repeat(32)), workMode: "plan", modeBindingRef: bindingRef },
        { ref: reference(pendingEntryB, "b4".repeat(32)), workMode: "build", modeBindingRef: bindingRef },
        { ref: reference(pendingEntryC, "b5".repeat(32)), workMode: "plan", modeBindingRef: { ...bindingRef, digest: "b6".repeat(32) } },
        { ref: reference(foreignBindingId, "b7".repeat(32)), workMode: "plan", modeBindingRef: null },
        { ref: reference(roleTemplateId, "b8".repeat(32)), modeBindingRef: null },
    ];
    const flagged = classifyPendingInputs(entries, applied.binding);
    assert.deepEqual(new Set(flagged.map(item => item.ref.id)),
        new Set([pendingEntryB, pendingEntryC, roleTemplateId]));
    assert.ok(flagged.every(item => item.reason === "mode-changed"));
    assert.deepEqual(classifyPendingInputs(entries.slice(3), null), []);
});
