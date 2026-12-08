// AP22.01 / AP22.02：可用性由动作+草稿与本地服务事实计算，零副作用，回声身份可作废迟到响应。

import assert from "node:assert/strict";
import test from "node:test";
import { randomUUID } from "node:crypto";
import { ContractError, matchesCommandAvailability, validateContract } from "../../../packages/contracts/src/index.ts";
import type {
    CommandAvailabilityRequest, JsonValue, QueryContext, WorkMode,
} from "../../../packages/contracts/src/index.ts";
import {
    CommandRegistry, createCommandFixtures, fixtureCallerId, fixtureSessionId, fixtureWorkspaceId,
} from "../../../packages/workspace-service/src/commands/registry.ts";
import {
    CommandDispatcher, createFixtureSessionModeRuntime,
} from "../../../packages/workspace-service/src/commands/dispatcher.ts";
import type { FixtureSessionModeRuntime } from "../../../packages/workspace-service/src/commands/dispatcher.ts";
import { createFixtureCommandJournal } from "../../../packages/workspace-service/src/commands/preview.ts";
import { createDefaultModeState, SessionModeService } from "../../../packages/workspace-service/src/sessions/modes.ts";
import type { ModeDefinition } from "../../../packages/workspace-service/src/sessions/modes.ts";
import type { ImmutableReference } from "../../../packages/contracts/src/index.ts";

const sessionId = fixtureSessionId;
const capabilityPreviewRef: ImmutableReference = {
    id: "4b4b4b4b-4b4b-4b4b-8b4b-4b4b4b4b4b4b", version: "1", digest: "4c".repeat(32),
};
const fixedNow = new Date("2026-12-08T10:00:00.000Z");

function reference(id: string, digest: string): ImmutableReference {
    return { id, version: "1", digest };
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
};

interface Harness {
    registry: CommandRegistry;
    dispatcher: CommandDispatcher;
    runtime: FixtureSessionModeRuntime;
    journal: ReturnType<typeof createFixtureCommandJournal>;
    executed: { value: number };
    context: QueryContext;
}

function createHarness(options: { blockApply?: boolean } = {}): Harness {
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
    const service = new SessionModeService({ definitions, now: () => fixedNow });
    const state = createDefaultModeState(sessionId, definitions, { sessionRevision: 3, permissionEpoch: 1 });
    const runtime = createFixtureSessionModeRuntime({
        service,
        states: [state],
        capabilityPreviewRef,
        cursor: {
            streamId: "5b5b5b5b-5b5b-4b5b-8b5b-5b5b5b5b5b5b",
            streamEpoch: "6d6d6d6d-6d6d-4d6d-8d6d-6d6d6d6d6d6d",
            sequence: 7,
        },
        ...(options.blockApply === true
            ? { applyBlocked: () => ({ reasonCode: "ModeUnavailable", explanation: "当前构建尚未实现该模式变更；查询仍保持可用" }) }
            : {}),
    });
    const journal = createFixtureCommandJournal();
    const dispatcher = new CommandDispatcher({ registry, sessionModes: runtime, journal, now: () => fixedNow });
    const context: QueryContext = {
        callerId: fixtureCallerId,
        workspaceId: fixtureWorkspaceId,
        sessionId,
        contextRevision: 7,
        permissionEpoch: 2,
    };
    return { registry, dispatcher, runtime, journal, executed, context };
}

function availabilityRequest(
    harness: Harness, commandIdOrAlias: string, action: string | null,
    draft: Record<string, JsonValue> = {},
    overrides: Partial<CommandAvailabilityRequest> = {},
): CommandAvailabilityRequest {
    const entry = harness.registry.resolve(commandIdOrAlias);
    if (entry === undefined) throw new Error(`missing fixture command ${commandIdOrAlias}`);
    return {
        commandId: entry.definition.id,
        commandVersion: entry.definition.version,
        definitionDigest: entry.digest,
        action,
        parametersDraft: draft,
        context: harness.context,
        query: {
            queryId: "10000000-0000-4000-8000-000000000001",
            clientInstanceId: "20000000-0000-4000-8000-000000000002",
            viewId: "30000000-0000-4000-8000-000000000003",
            selectionRevision: harness.context.contextRevision,
            inputRevision: 1,
        },
        ...overrides,
    };
}

function assertSideEffectFree(harness: Harness): void {
    assert.deepEqual(harness.runtime.stats, { queries: 0, previews: 0, applies: 0 });
    assert.equal(harness.journal.size, 0);
    assert.equal(harness.executed.value, 0);
    assert.equal(harness.runtime.readState(sessionId)?.modeRevision, 0);
}

function unavailableReason(response: { state: string; reasonCode?: string; explanation?: string; issues: unknown[] }): void {
    assert.notEqual(response.state, "available");
    assert.equal(typeof response.reasonCode, "string");
    assert.equal(typeof response.explanation, "string");
    assert.ok((response.reasonCode ?? "").length > 0);
    assert.ok((response.explanation ?? "").length > 0);
    if (response.state === "unavailable") assert.ok(response.issues.length > 0);
}

test("AP22.01 availability is computed from action+draft with zero domain, journal or executor side effects", async () => {
    const harness = createHarness();
    const request = availabilityRequest(harness, "mode", "query", {}, {
        context: { ...harness.context, permissionEpoch: 2 },
    });
    const response = await harness.dispatcher.availability(request);
    assert.equal(response.state, "available");
    assert.deepEqual(response.issues, []);
    assert.deepEqual(response.remedies, []);
    assert.equal(response.reasonCode, undefined);
    assert.doesNotThrow(() => validateContract("CommandAvailability", response));
    assert.deepEqual(response.query, request.query);
    assert.equal(response.contextRevision, request.context.contextRevision);
    assert.equal(response.permissionEpoch, 2);
    assert.equal(response.registryRevision, harness.registry.revision);
    assertSideEffectFree(harness);
});

test("AP22.01 query stays available while apply is blocked and both echo the same query identity", async () => {
    const harness = createHarness({ blockApply: true });
    const queryRequest = availabilityRequest(harness, "mode", "query");
    const applyRequest = availabilityRequest(harness, "mode", "apply");
    const queryResponse = await harness.dispatcher.availability(queryRequest);
    const applyResponse = await harness.dispatcher.availability(applyRequest);
    assert.equal(queryResponse.state, "available");
    assert.equal(applyResponse.state, "unavailable");
    assert.equal(applyResponse.reasonCode, "ModeUnavailable");
    assert.match(applyResponse.explanation ?? "", /查询/u);
    assert.equal(matchesCommandAvailability(queryRequest, queryResponse), true);
    assert.equal(matchesCommandAvailability(applyRequest, applyResponse), true);
    assert.deepEqual(queryResponse.query, applyResponse.query);
    assert.equal(queryResponse.contextRevision, applyResponse.contextRevision);
    assert.equal(queryResponse.definitionDigest, applyResponse.definitionDigest);
    assertSideEffectFree(harness);
});

test("AP22.01 needs-input lists the missing fields with a non-executing remedy", async () => {
    const harness = createHarness();
    const draft = { input: "D:\\数据\\输入.txt" };
    const missingArtifact = await harness.dispatcher.availability(
        availabilityRequest(harness, "preview-only", "run", draft));
    assert.equal(missingArtifact.state, "needs-input");
    unavailableReason(missingArtifact);
    assert.ok(missingArtifact.issues.some(issue => issue.path === "artifact" && issue.code === "MissingInput"));
    assert.deepEqual(missingArtifact.remedies[0]?.parameters, draft);

    const missingAction = await harness.dispatcher.availability(availabilityRequest(harness, "mode", null));
    assert.equal(missingAction.state, "needs-input");
    unavailableReason(missingAction);
    assert.ok(missingAction.issues.some(issue => issue.path === "action" && issue.code === "MissingInput"));

    const validDraft = { input: "D:\\数据\\输入.txt", artifact: "art-1" };
    const available = await harness.dispatcher.availability(
        availabilityRequest(harness, "preview-only", "run", validDraft));
    assert.equal(available.state, "available");
    assertSideEffectFree(harness);
});

test("AP22.01 unknown actions, duplicated action fields, extra control-like fields and bad values are InvalidInput", async () => {
    const harness = createHarness();
    const unknownAction = await harness.dispatcher.availability(availabilityRequest(harness, "preview-only", "zap"));
    assert.equal(unknownAction.state, "unavailable");
    assert.equal(unknownAction.reasonCode, "InvalidInput");

    const duplicated = await harness.dispatcher.availability(
        availabilityRequest(harness, "preview-only", "run", { action: "run" }));
    assert.equal(duplicated.state, "unavailable");
    assert.equal(duplicated.reasonCode, "InvalidInput");
    assert.match(duplicated.issues[0]?.message ?? "", /顶层/u);

    const extraControl = await harness.dispatcher.availability(
        availabilityRequest(harness, "preview-only", "run", { input: "a", artifact: "b", approval: "x" }));
    assert.equal(extraControl.state, "unavailable");
    assert.equal(extraControl.reasonCode, "InvalidInput");

    const badValue = await harness.dispatcher.availability(
        availabilityRequest(harness, "preview-only", "run", { input: 5, artifact: "b" }));
    assert.equal(badValue.state, "unavailable");
    assert.equal(badValue.reasonCode, "InvalidInput");
    assert.ok(badValue.issues.some(issue => issue.path === "input"));

    const conflict = await harness.dispatcher.availability(
        availabilityRequest(harness, "mode", "query", { server: "mcp" }));
    assert.equal(conflict.state, "unavailable");
    assert.equal(conflict.reasonCode, "InvalidInput");
    assertSideEffectFree(harness);
});

test("AP22.02 version or digest mismatch is PreviewStale while unknown ids are UnknownCommand", async () => {
    const harness = createHarness();
    const staleDigest = availabilityRequest(harness, "mode", "query", {}, { definitionDigest: "00".repeat(32) });
    const digestResponse = await harness.dispatcher.availability(staleDigest);
    assert.equal(digestResponse.state, "unavailable");
    assert.equal(digestResponse.reasonCode, "PreviewStale");

    const staleVersion = availabilityRequest(harness, "mode", "query", {}, { commandVersion: "9.9.9" });
    const versionResponse = await harness.dispatcher.availability(staleVersion);
    assert.equal(versionResponse.state, "unavailable");
    assert.equal(versionResponse.reasonCode, "PreviewStale");

    await assert.rejects(harness.dispatcher.availability(availabilityRequest(harness, "mode", "query", {}, {
        commandId: "no.such-command",
    })), (error: unknown) => error instanceof ContractError && error.code === "UnknownCommand");

    const v1Entry = harness.registry.resolve("preview-only");
    assert.ok(v1Entry !== undefined);
    const v1Version = v1Entry.definition.version;
    const v1Digest = v1Entry.digest;
    const v2 = structuredClone(v1Entry.definition);
    v2.version = "2.0.0";
    harness.registry.register(v2, {
        executable: true,
        previewOnlyActions: ["prepare", "adopt", "pack", "ownership"],
        executor: () => ({
            kind: "ShellResult", summary: "第二版已执行", valueSchemaId: "test.preview-only.output.v1",
            value: {}, artifactIds: [], resourceRefs: [],
        }),
    });
    const staleCurrent = await harness.dispatcher.availability(
        availabilityRequest(harness, "preview-only", "run", { input: "a", artifact: "b" }, {
            commandVersion: v1Version, definitionDigest: v1Digest,
        }));
    assert.equal(staleCurrent.state, "unavailable");
    assert.equal(staleCurrent.reasonCode, "PreviewStale");
    assertSideEffectFree(harness);
});

test("AP22.01 availability requires matching revisions and a visible explicit session for session.mode", async () => {
    const harness = createHarness();
    await assert.rejects(harness.dispatcher.availability(availabilityRequest(harness, "mode", "query", {}, {
        context: { ...harness.context, contextRevision: 8 },
    })), (error: unknown) => error instanceof ContractError && error.code === "InvalidInput");

    const noSession = await harness.dispatcher.availability(availabilityRequest(harness, "mode", "query", {}, {
        context: {
            callerId: harness.context.callerId,
            workspaceId: harness.context.workspaceId,
            contextRevision: harness.context.contextRevision,
            permissionEpoch: harness.context.permissionEpoch,
        },
    }));
    assert.equal(noSession.state, "unavailable");
    assert.equal(noSession.reasonCode, "InvalidInput");
    assert.ok(noSession.issues.some(issue => issue.path === "context.sessionId"));

    const missingSession = await harness.dispatcher.availability(availabilityRequest(harness, "mode", "query", {}, {
        context: { ...harness.context, sessionId: "12121212-1212-4212-8212-121212121212" },
    }));
    assert.equal(missingSession.state, "unavailable");
    assert.equal(missingSession.reasonCode, "InvalidInput");
    assert.match(missingSession.explanation ?? "", /不猜最近会话/u);
    assertSideEffectFree(harness);
});

test("AP22.01 late responses are invalidated by the echoed query identity", async () => {
    const harness = createHarness();
    const requestA = availabilityRequest(harness, "mode", "query");
    const responseA = await harness.dispatcher.availability(requestA);
    assert.equal(matchesCommandAvailability(requestA, responseA), true);

    const requestB = availabilityRequest(harness, "mode", "query", {}, {
        query: { ...requestA.query, viewId: randomUUID(), inputRevision: 2 },
    });
    assert.equal(matchesCommandAvailability(requestB, responseA), false);

    const requestC = availabilityRequest(harness, "mode", "query", {}, {
        context: { ...harness.context, contextRevision: 8 },
        query: { ...requestA.query, selectionRevision: 8 },
    });
    const responseC = await harness.dispatcher.availability(requestC);
    assert.equal(responseC.contextRevision, 8);
    assert.equal(matchesCommandAvailability(requestA, responseC), false);
    assertSideEffectFree(harness);
});
