// AP16.04 / AP16.06：冻结预览摘要稳定性、批准一次性消费、OperationId 幂等/冲突、仅预览动作拒绝执行、模式变更单次提交且旧计划不重绑。

import assert from "node:assert/strict";
import test from "node:test";
import { randomUUID } from "node:crypto";
import { ContractError } from "../../../packages/contracts/src/index.ts";
import type {
    CommandInvocation, CommandPreview, ImmutableReference, JsonValue, ModeSelection, QueryContext,
    SessionModeChangeRequest, WorkMode,
} from "../../../packages/contracts/src/index.ts";
import {
    CommandRegistry, createCommandFixtures, fixtureCallerId, fixtureSessionId, fixtureWorkspaceId,
} from "../../../packages/workspace-service/src/commands/registry.ts";
import {
    CommandDispatcher, createFixtureSessionModeRuntime, createCommandInvocation,
} from "../../../packages/workspace-service/src/commands/dispatcher.ts";
import type { FixtureSessionModeRuntime } from "../../../packages/workspace-service/src/commands/dispatcher.ts";
import {
    createFixtureApprovalLedger, createFixtureCommandJournal, prepareCommandInput, verifyPreparedCommandInput,
} from "../../../packages/workspace-service/src/commands/preview.ts";
import type {
    FixtureApprovalLedger, FixtureCommandSubmissionJournal, PreparedCommandInput,
} from "../../../packages/workspace-service/src/commands/preview.ts";
import {
    createDefaultModeState, SessionModeService,
} from "../../../packages/workspace-service/src/sessions/modes.ts";
import type { ModeDefinition } from "../../../packages/workspace-service/src/sessions/modes.ts";

const workspaceId = fixtureWorkspaceId;
const callerId = fixtureCallerId;
const sessionId = fixtureSessionId;
const streamId = "5b5b5b5b-5b5b-4b5b-8b5b-5b5b5b5b5b5b";
const streamEpoch = "6d6d6d6d-6d6d-4d6d-8d6d-6d6d6d6d6d6d";
const capabilityPreviewRef: ImmutableReference = {
    id: "4b4b4b4b-4b4b-4b4b-8b4b-4b4b4b4b4b4b", version: "1", digest: "4c".repeat(32),
};
const approvalA = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
const approvalB = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
const approvalC = "cccccccc-cccc-4ccc-8ccc-cccccccccccc";
const fixedNow = new Date("2026-12-08T10:00:00.000Z");

function reference(id: string, digest: string, version = "1"): ImmutableReference {
    return { id, version, digest };
}

const definitions: Readonly<Partial<Record<WorkMode, ModeDefinition>>> = {
    ask: {
        definitionRef: reference("a0a0a0a0-a0a0-4a0a-8a0a-a0a0a0a0a0a0", "a1".repeat(32)),
        promptRole: "plan",
        roleTemplateRef: reference("1e1e1e1e-1e1e-4e1e-8e1e-1e1e1e1e1e1e", "1f".repeat(32)),
        capabilityCeilingRef: reference("2f2f2f2f-2f2f-4f2f-8f2f-2f2f2f2f2f2f", "2a".repeat(32)),
        completionCriteriaRef: reference("3a3a3a3a-3a3a-4a3a-8a3a-3a3a3a3a3a3a", "3b".repeat(32)),
        implemented: true,
    },
    build: {
        definitionRef: reference("c0c0c0c0-c0c0-4c0c-8c0c-c0c0c0c0c0c0", "c3".repeat(32)),
        promptRole: "build",
        roleTemplateRef: reference("1e1e1e1e-1e1e-4e1e-8e1e-1e1e1e1e1e1e", "1f".repeat(32)),
        capabilityCeilingRef: reference("2f2f2f2f-2f2f-4f2f-8f2f-2f2f2f2f2f2f", "2a".repeat(32)),
        completionCriteriaRef: reference("3a3a3a3a-3a3a-4a3a-8a3a-3a3a3a3a3a3a", "3b".repeat(32)),
        implemented: true,
    },
};

interface Harness {
    registry: CommandRegistry;
    dispatcher: CommandDispatcher;
    runtime: FixtureSessionModeRuntime;
    approvals: FixtureApprovalLedger;
    journal: FixtureCommandSubmissionJournal;
    executed: { value: number };
    clock: { value: Date };
    context: QueryContext;
}

function createHarness(): Harness {
    const clock = { value: new Date(fixedNow) };
    const fixtures = createCommandFixtures();
    const registry = new CommandRegistry(fixtures.catalog);
    registry.register(fixtures.sessionMode, { executable: true, internal: "session-mode" });
    const executed = { value: 0 };
    registry.register(fixtures.previewOnlyShell, {
        executable: true,
        previewOnlyActions: ["prepare", "adopt", "pack", "ownership"],
        executor: () => {
            executed.value += 1;
            return {
                kind: "ShellResult", summary: "已执行外壳动作", valueSchemaId: "test.preview-only.output.v1",
                value: {}, artifactIds: [], resourceRefs: [],
            };
        },
    });
    const service = new SessionModeService({ definitions, now: () => clock.value });
    const state = createDefaultModeState(sessionId, definitions, { sessionRevision: 3, permissionEpoch: 1 });
    const runtime = createFixtureSessionModeRuntime({
        service,
        states: [state],
        capabilityPreviewRef,
        cursor: { streamId, streamEpoch, sequence: 7 },
    });
    const approvals = createFixtureApprovalLedger();
    const journal = createFixtureCommandJournal();
    const dispatcher = new CommandDispatcher({
        registry, sessionModes: runtime, approvals, journal, now: () => clock.value,
    });
    const context: QueryContext = {
        callerId, workspaceId, sessionId, contextRevision: 7, permissionEpoch: 1,
    };
    return { registry, dispatcher, runtime, approvals, journal, executed, clock, context };
}

function modeRequest(expectedModeRevision = 0): SessionModeChangeRequest {
    const build = definitions.build as ModeDefinition;
    const selection: ModeSelection = {
        workMode: "build",
        executionPolicy: "suggest",
        environment: { kind: "single", target: { kind: "local" } },
        definitionRef: build.definitionRef,
    };
    return {
        sessionId,
        expectedSessionRevision: 3,
        expectedModeRevision,
        selection,
    };
}

function prepareModeInput(request: SessionModeChangeRequest): PreparedCommandInput {
    return prepareCommandInput({
        schemaId: "SessionModeChangeRequest",
        requestType: "SessionModeChangeRequest",
        request: request as unknown as JsonValue,
    });
}

async function previewRun(harness: Harness, artifact = "art-1"): Promise<{
    invocation: CommandInvocation;
    preview: CommandPreview;
}> {
    const parsed = await harness.dispatcher.parse(
        `/preview-only --action run --input "D:\\数据\\输入.txt" --artifact ${artifact}`, harness.context);
    const preview = await harness.dispatcher.preview({ invocation: parsed.invocation, context: harness.context });
    return { invocation: parsed.invocation, preview };
}

async function previewMode(harness: Harness, prepared: PreparedCommandInput): Promise<{
    invocation: CommandInvocation;
    preview: CommandPreview;
}> {
    const parsed = await harness.dispatcher.parse(`/mode --action apply --session ${sessionId}`, harness.context);
    const preview = await harness.dispatcher.preview({
        invocation: parsed.invocation, context: harness.context, controls: { inputFile: prepared },
    });
    return { invocation: parsed.invocation, preview };
}

test("AP16.04 preview digest freezes semantic intent and ignores invocation id, source and client time", async () => {
    const harness = createHarness();
    const parameters = { action: "run", input: "D:\\数据\\输入.txt", artifact: "art-1" };
    const first = createCommandInvocation(harness.registry, {
        commandIdOrAlias: "preview-only", context: harness.context, parameters, source: "slash",
        invocationId: "11111111-1111-4111-8111-111111111111",
    });
    const second = createCommandInvocation(harness.registry, {
        commandIdOrAlias: "preview-only", context: harness.context, parameters, source: "cli",
        invocationId: "22222222-2222-4222-8222-222222222222",
    });
    assert.notEqual(first.invocationId, second.invocationId);
    const firstPreview = await harness.dispatcher.preview({ invocation: first, context: harness.context });
    const secondPreview = await harness.dispatcher.preview({ invocation: second, context: harness.context });
    assert.notEqual(firstPreview.previewId, secondPreview.previewId);
    assert.equal(firstPreview.digest, secondPreview.digest);
    assert.equal(firstPreview.intentDigest, secondPreview.intentDigest);
    assert.deepEqual(firstPreview.effectiveParameters, parameters);
    assert.deepEqual(firstPreview.authorizationRequirements, ["test.write"]);
    harness.clock.value = new Date(fixedNow.getTime() + 60_000);
    const laterPreview = await harness.dispatcher.preview({ invocation: first, context: harness.context });
    assert.equal(laterPreview.intentDigest, firstPreview.intentDigest);
    assert.notEqual(laterPreview.expiresAt, firstPreview.expiresAt);
    assert.equal(harness.executed.value, 0);
});

test("AP16.04 approvals are consumed once and must match the frozen request digest", async () => {
    const harness = createHarness();
    const { preview } = await previewRun(harness);
    harness.approvals.allow(approvalA);
    const receipt = await harness.dispatcher.execute({
        operationId: "33333333-3333-4333-8333-333333333333",
        context: harness.context, previewId: preview.previewId, previewDigest: preview.digest, approvalId: approvalA,
    });
    assert.equal(receipt.state, "succeeded");
    assert.equal(harness.executed.value, 1);
    await assert.rejects(harness.dispatcher.execute({
        operationId: "44444444-4444-4444-8444-444444444444",
        context: harness.context, previewId: preview.previewId, previewDigest: preview.digest, approvalId: approvalA,
    }), (error: unknown) => error instanceof ContractError && error.code === "PermissionDenied" && error.message.includes("已被消费"));
    harness.approvals.allow(approvalB, "00".repeat(32));
    await assert.rejects(harness.dispatcher.execute({
        operationId: "55555555-5555-4555-8555-555555555555",
        context: harness.context, previewId: preview.previewId, previewDigest: preview.digest, approvalId: approvalB,
    }), (error: unknown) => error instanceof ContractError && error.code === "PermissionDenied" && error.message.includes("绑定"));
    await assert.rejects(harness.dispatcher.execute({
        operationId: "66666666-6666-4666-8666-666666666666",
        context: harness.context, previewId: preview.previewId, previewDigest: preview.digest,
    }), (error: unknown) => error instanceof ContractError && error.code === "PermissionDenied");
    assert.equal(harness.executed.value, 1);
});

test("AP16.04 the same operation id returns the original receipt; changed parameters or approval binding conflict", async () => {
    const harness = createHarness();
    const first = await previewRun(harness, "art-1");
    harness.approvals.allow(approvalA);
    const operationId = "77777777-7777-4777-8777-777777777777";
    const receipt = await harness.dispatcher.execute({
        operationId, context: harness.context,
        previewId: first.preview.previewId, previewDigest: first.preview.digest, approvalId: approvalA,
    });
    const replay = await harness.dispatcher.execute({
        operationId, context: harness.context,
        previewId: first.preview.previewId, previewDigest: first.preview.digest, approvalId: approvalA,
    });
    assert.deepEqual(replay, receipt);
    assert.equal(harness.executed.value, 1);

    const changed = await previewRun(harness, "art-2");
    await assert.rejects(harness.dispatcher.execute({
        operationId, context: harness.context,
        previewId: changed.preview.previewId, previewDigest: changed.preview.digest, approvalId: approvalA,
    }), (error: unknown) => error instanceof ContractError && error.code === "OperationConflict");

    harness.approvals.allow(approvalB);
    await assert.rejects(harness.dispatcher.execute({
        operationId, context: harness.context,
        previewId: first.preview.previewId, previewDigest: first.preview.digest, approvalId: approvalB,
    }), (error: unknown) => error instanceof ContractError && error.code === "OperationConflict");
    assert.equal(harness.executed.value, 1);
});

test("AP16.04 prepare, adopt, pack and ownership refuse execution and approval with zero executor calls", async () => {
    const harness = createHarness();
    for (const action of ["prepare", "adopt", "pack", "ownership"]) {
        harness.approvals.allow(approvalA);
        const parsed = await harness.dispatcher.parse(
            `/preview-only --action ${action} --input "D:\\共享\\输入.txt" --artifact art-${action}`, harness.context);
        const preview = await harness.dispatcher.preview({ invocation: parsed.invocation, context: harness.context });
        assert.equal(preview.domainPlanRef, undefined);
        await assert.rejects(harness.dispatcher.execute({
            operationId: randomUUID(), context: harness.context,
            previewId: preview.previewId, previewDigest: preview.digest, approvalId: approvalA,
        }), (error: unknown) => error instanceof ContractError && error.code === "InvalidInput" && error.message.includes("只允许预览"));
    }
    assert.equal(harness.executed.value, 0);
    // 被拒绝的提交未消费批准：同一批准仍可用于可执行动作。
    const run = await previewRun(harness);
    const receipt = await harness.dispatcher.execute({
        operationId: randomUUID(), context: harness.context,
        previewId: run.preview.previewId, previewDigest: run.preview.digest, approvalId: approvalA,
    });
    assert.equal(receipt.state, "succeeded");
    assert.equal(harness.executed.value, 1);
});

test("AP16.04 session.mode preview → approval → execute increments modeRevision exactly once and replays without duplicates", async () => {
    const harness = createHarness();
    const prepared = prepareModeInput(modeRequest());
    const { invocation, preview } = await previewMode(harness, prepared);
    assert.equal(preview.domainPlanRef?.kind, "SessionModeChangePlan");
    assert.equal(preview.preparedInputRef?.schemaId, "SessionModeChangeRequest");
    assert.ok(preview.resources.some(resource => resource.id === preview.domainPlanRef?.id &&
        resource.digest === preview.domainPlanRef?.digest));
    assert.ok(preview.resources.some(resource => resource.id === sessionId && resource.version === "0"));
    assert.deepEqual(preview.authorizationRequirements, ["session.mode.write"]);
    assert.equal(harness.runtime.stats.previews, 1);
    assert.equal(harness.runtime.stats.applies, 0);

    harness.approvals.allow(approvalA);
    const operationId = "88888888-8888-4888-8888-888888888888";
    const receipt = await harness.dispatcher.execute({
        operationId, invocation, context: harness.context,
        previewId: preview.previewId, previewDigest: preview.digest, approvalId: approvalA,
        asserted: { commandId: "session.mode", action: "apply", sessionId },
    });
    assert.equal(receipt.state, "succeeded");
    assert.equal(receipt.result?.kind, "SessionModeChange");
    assert.equal(harness.runtime.readState(sessionId)?.modeRevision, 1);
    assert.equal(harness.runtime.readState(sessionId)?.selection.workMode, "build");
    assert.equal(harness.runtime.stats.applies, 1);

    const replay = await harness.dispatcher.execute({
        operationId, invocation, context: harness.context,
        previewId: preview.previewId, previewDigest: preview.digest, approvalId: approvalA,
    });
    assert.deepEqual(replay, receipt);
    assert.equal(harness.runtime.readState(sessionId)?.modeRevision, 1);
    assert.equal(harness.runtime.stats.applies, 1);

    harness.approvals.allow(approvalB);
    await assert.rejects(harness.dispatcher.execute({
        operationId: "99999999-9999-4999-8999-999999999999", invocation, context: harness.context,
        previewId: preview.previewId, previewDigest: preview.digest, approvalId: approvalB,
    }), (error: unknown) => error instanceof ContractError && error.code === "PreviewStale");
    assert.equal(harness.runtime.readState(sessionId)?.modeRevision, 1);
    assert.equal(harness.runtime.stats.applies, 1);
});

test("AP16.06 a committed mode switch never rebinds older frozen plans and does not burn approvals", async () => {
    const harness = createHarness();
    const buildPlan = await previewMode(harness, prepareModeInput(modeRequest()));
    const askRequest = modeRequest();
    askRequest.selection.workMode = "ask";
    askRequest.selection.definitionRef = (definitions.ask as ModeDefinition).definitionRef;
    const askPlan = await previewMode(harness, prepareModeInput(askRequest));
    assert.notEqual(buildPlan.preview.domainPlanRef?.id, askPlan.preview.domainPlanRef?.id);
    assert.equal(harness.runtime.stats.previews, 2);

    harness.approvals.allow(approvalA);
    const operationA = "8a8a8a8a-8a8a-4a8a-8a8a-8a8a8a8a8a8a";
    const receipt = await harness.dispatcher.execute({
        operationId: operationA, invocation: buildPlan.invocation, context: harness.context,
        previewId: buildPlan.preview.previewId, previewDigest: buildPlan.preview.digest, approvalId: approvalA,
    });
    assert.equal(receipt.state, "succeeded");
    assert.equal(harness.runtime.readState(sessionId)?.modeRevision, 1);
    assert.equal(harness.runtime.stats.applies, 1);

    harness.approvals.allow(approvalB);
    await assert.rejects(harness.dispatcher.execute({
        operationId: "9b9b9b9b-9b9b-4b9b-8b9b-9b9b9b9b9b9b", invocation: askPlan.invocation, context: harness.context,
        previewId: askPlan.preview.previewId, previewDigest: askPlan.preview.digest, approvalId: approvalB,
    }), (error: unknown) => error instanceof ContractError && error.code === "PreviewStale" &&
        error.message.includes("模式版本"));
    assert.equal(harness.runtime.readState(sessionId)?.modeRevision, 1);
    assert.equal(harness.runtime.stats.applies, 1);
    assert.equal(harness.journal.size, 1);
    assert.deepEqual(await harness.dispatcher.status(operationA), receipt);

    // 旧计划被拒时批准未被烧掉：可继续授权基于新水位的合法冻结提交。
    const freshAsk = await previewMode(harness, prepareModeInput({ ...askRequest, expectedModeRevision: 1 }));
    const freshReceipt = await harness.dispatcher.execute({
        operationId: "9c9c9c9c-9c9c-4c9c-8c9c-9c9c9c9c9c9c", invocation: freshAsk.invocation, context: harness.context,
        previewId: freshAsk.preview.previewId, previewDigest: freshAsk.preview.digest, approvalId: approvalB,
    });
    assert.equal(freshReceipt.state, "succeeded");
    assert.equal(harness.runtime.readState(sessionId)?.modeRevision, 2);
    assert.equal(harness.runtime.readState(sessionId)?.selection.workMode, "ask");
    assert.equal(harness.runtime.stats.applies, 2);
    assert.equal(harness.journal.size, 2);
    assert.deepEqual(await harness.dispatcher.status(operationA), receipt);
});

test("AP16.04 stale, tampered or expired preview references are refused", async () => {
    const harness = createHarness();
    const { preview } = await previewRun(harness);
    harness.approvals.allow(approvalA);
    await assert.rejects(harness.dispatcher.execute({
        operationId: randomUUID(), context: harness.context,
        previewId: preview.previewId, previewDigest: "00".repeat(32), approvalId: approvalA,
    }), (error: unknown) => error instanceof ContractError && error.code === "PreviewStale");
    await assert.rejects(harness.dispatcher.execute({
        operationId: randomUUID(), context: harness.context,
        previewId: randomUUID(), previewDigest: preview.digest, approvalId: approvalA,
    }), (error: unknown) => error instanceof ContractError && error.code === "PreviewStale");

    const upgraded = structuredClone(createCommandFixtures().previewOnlyShell);
    upgraded.version = "2.0.0";
    harness.registry.register(upgraded, {
        executable: true,
        previewOnlyActions: ["prepare", "adopt", "pack", "ownership"],
        executor: () => ({
            kind: "ShellResult", summary: "第二版已执行", valueSchemaId: "test.preview-only.output.v1",
            value: {}, artifactIds: [], resourceRefs: [],
        }),
    });
    await assert.rejects(harness.dispatcher.execute({
        operationId: randomUUID(), context: harness.context,
        previewId: preview.previewId, previewDigest: preview.digest, approvalId: approvalA,
    }), (error: unknown) => error instanceof ContractError && error.code === "PreviewStale" && error.message.includes("当前版本"));

    const freshHarness = createHarness();
    const fresh = await previewRun(freshHarness);
    freshHarness.approvals.allow(approvalA);
    freshHarness.clock.value = new Date(fixedNow.getTime() + 6 * 60 * 1000);
    await assert.rejects(freshHarness.dispatcher.execute({
        operationId: randomUUID(), context: freshHarness.context,
        previewId: fresh.preview.previewId, previewDigest: fresh.preview.digest, approvalId: approvalA,
    }), (error: unknown) => error instanceof ContractError && error.code === "PreviewStale" && error.message.includes("过期"));
    assert.equal(harness.executed.value + freshHarness.executed.value, 0);
});

test("AP16.04 prepared input sealing rejects tampering and undeclared input schemas", async () => {
    const harness = createHarness();
    const prepared = prepareModeInput(modeRequest());
    assert.doesNotThrow(() => verifyPreparedCommandInput(prepared));
    const tampered: PreparedCommandInput = { ...prepared };
    const request = structuredClone(modeRequest());
    request.selection.workMode = "ask";
    request.selection.definitionRef = definitions.ask?.definitionRef as ImmutableReference;
    tampered.request = request as unknown as JsonValue;
    assert.throws(() => verifyPreparedCommandInput(tampered), (error: unknown) =>
        error instanceof ContractError && error.code === "InvalidInput" && error.message.includes("摘要"));
    const parsedApply = await harness.dispatcher.parse(`/mode --action apply --session ${sessionId}`, harness.context);
    await assert.rejects(harness.dispatcher.preview({
        invocation: parsedApply.invocation, context: harness.context, controls: { inputFile: tampered },
    }), (error: unknown) => error instanceof ContractError && error.code === "InvalidInput");

    const wrongSchema = prepareCommandInput({ schemaId: "OtherRequest", requestType: "OtherRequest", request: { ok: true } });
    const parsedShell = await harness.dispatcher.parse(
        `/preview-only --action prepare --input "D:\\a.txt" --artifact art-1`, harness.context);
    await assert.rejects(harness.dispatcher.preview({
        invocation: parsedShell.invocation, context: harness.context, controls: { inputFile: wrongSchema },
    }), (error: unknown) => error instanceof ContractError && error.code === "InvalidInput" && error.message.includes("input-file"));

    const foreignSession = prepareModeInput({ ...modeRequest(), sessionId: "12121212-1212-4212-8212-121212121212" });
    await assert.rejects(harness.dispatcher.preview({
        invocation: parsedApply.invocation, context: harness.context, controls: { inputFile: foreignSession },
    }), (error: unknown) => error instanceof ContractError && error.code === "InvalidInput" && error.message.includes("sessionId"));
});
