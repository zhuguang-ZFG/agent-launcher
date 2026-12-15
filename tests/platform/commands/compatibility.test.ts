// AP22.02 兼容性：旧客户端按精确版本取帮助；弃用别名只加提示；历史版本只保留帮助；
// 未知命令不泄漏其他贡献；缺少中文帮助的贡献不注册也不可见。

import assert from "node:assert/strict";
import test from "node:test";
import { randomUUID } from "node:crypto";
import { ContractError } from "../../../packages/contracts/src/index.ts";
import type {
    CommandAvailabilityRequest, CommandDefinition, ImmutableReference, QueryContext, WorkMode,
} from "../../../packages/contracts/src/index.ts";
import {
    CommandRegistry, createCommandFixtures, fixtureCallerId, fixtureSessionId, fixtureWorkspaceId,
} from "../../../packages/workspace-service/src/commands/registry.ts";
import { CommandDispatcher, createFixtureSessionModeRuntime } from "../../../packages/workspace-service/src/commands/dispatcher.ts";
import type { FixtureSessionModeRuntime } from "../../../packages/workspace-service/src/commands/dispatcher.ts";
import {
    computeInvocationIntentDigest, createFixtureCommandJournal,
} from "../../../packages/workspace-service/src/commands/preview.ts";
import { createDefaultModeState, SessionModeService } from "../../../packages/workspace-service/src/sessions/modes.ts";
import type { ModeDefinition } from "../../../packages/workspace-service/src/sessions/modes.ts";

const fixedNow = new Date("2026-12-08T10:00:00.000Z");
const capabilityPreviewRef: ImmutableReference = {
    id: "4b4b4b4b-4b4b-4b4b-8b4b-4b4b4b4b4b4b", version: "1", digest: "4c".repeat(32),
};

function reference(id: string, digest: string): ImmutableReference {
    return { id, version: "1", digest };
}

const definitions: Readonly<Partial<Record<WorkMode, ModeDefinition>>> = {
    ask: {
        definitionRef: reference("a0a0a0a0-a0a0-4a0a-8a0a-a0a0a0a0a0a0", "a1".repeat(32)),
        promptRole: "plan",
        roleTemplateRef: reference("1e1e1e1e-1e1e-4e1e-8e1e-1e1e1e1e1e1e", "1f".repeat(32)),
        capabilityCeilingRef: reference("2f2f2f2f-2f2f-4f2f-8f2f-2f2f2f2f2f2", "2a".repeat(32)),
        completionCriteriaRef: reference("3a3a3a3a-3a3a-4a3a-8a3a-3a3a3a3a3a3a", "3b".repeat(32)),
        implemented: true,
    },
};

interface Harness {
    fixtures: ReturnType<typeof createCommandFixtures>;
    registry: CommandRegistry;
    dispatcher: CommandDispatcher;
    runtime: FixtureSessionModeRuntime;
    journal: ReturnType<typeof createFixtureCommandJournal>;
    executed: { value: number };
    context: QueryContext;
}

function createHarness(): Harness {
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
    const state = createDefaultModeState(fixtureSessionId, definitions, { sessionRevision: 3, permissionEpoch: 1 });
    const runtime = createFixtureSessionModeRuntime({
        service,
        states: [state],
        capabilityPreviewRef,
        cursor: {
            streamId: "5b5b5b5b-5b5b-4b5b-8b5b-5b5b5b5b5b5b",
            streamEpoch: "6d6d6d6d-6d6d-4d6d-8d6d-6d6d6d6d6d6d",
            sequence: 7,
        },
    });
    const journal = createFixtureCommandJournal();
    const dispatcher = new CommandDispatcher({ registry, sessionModes: runtime, journal, now: () => fixedNow });
    const context: QueryContext = {
        callerId: fixtureCallerId,
        workspaceId: fixtureWorkspaceId,
        sessionId: fixtureSessionId,
        contextRevision: 7,
        permissionEpoch: 2,
    };
    return { fixtures, registry, dispatcher, runtime, journal, executed, context };
}

function unknownCommand(message: string) {
    return (error: unknown): boolean => error instanceof ContractError &&
        error.code === "UnknownCommand" && error.message.includes(message);
}

test("AP22.02 old clients keep exact-versioned help and receipts while stale execution is refused", async () => {
    const harness = createHarness();
    const parsed = await harness.dispatcher.parse(`/mode --action query --session ${fixtureSessionId}`, harness.context);
    const oldInvocation = parsed.invocation;
    const operationId = randomUUID();
    const oldReceipt = await harness.dispatcher.execute({ operationId, invocation: oldInvocation, context: harness.context });
    assert.equal(oldReceipt.state, "succeeded");
    assert.equal(harness.runtime.stats.queries, 1);

    const oldHelpBefore = await harness.dispatcher.help("mode", harness.context, { version: "1.0.0" });
    const upgrade = structuredClone(harness.fixtures.sessionMode);
    upgrade.version = "2.0.0";
    upgrade.help.summary = "第二个版本的中文帮助：旧客户端仍可按 1.0.0 读取原版说明与示例。";
    harness.registry.register(upgrade, { executable: true, internal: "session-mode" });

    const oldHelpAfter = await harness.dispatcher.help("mode", harness.context, { version: "1.0.0" });
    const newHelp = await harness.dispatcher.help("mode", harness.context);
    assert.equal(oldHelpAfter.commandVersion, "1.0.0");
    assert.equal(oldHelpAfter.definitionDigest, oldHelpBefore.definitionDigest);
    assert.match(oldHelpAfter.help.summary, /[\u4e00-\u9fff]/u);
    assert.match(oldHelpAfter.usage.slash ?? "", /mode/u);
    assert.equal(newHelp.commandVersion, "2.0.0");
    assert.notEqual(newHelp.definitionDigest, oldHelpAfter.definitionDigest);

    const snapshot = await harness.dispatcher.snapshot(harness.context);
    assert.equal(snapshot.definitions.length, 2);
    assert.deepEqual(snapshot.definitions.filter(item => item.id === "session.mode").map(item => item.version), ["2.0.0"]);

    assert.deepEqual(await harness.dispatcher.status(operationId), oldReceipt);
    await assert.rejects(
        harness.dispatcher.execute({ operationId: randomUUID(), invocation: oldInvocation, context: harness.context }),
        (error: unknown) => error instanceof ContractError && error.code === "PreviewStale",
    );
    assert.equal(harness.runtime.stats.queries, 1);
    assert.equal(harness.runtime.stats.applies, 0);
    assert.equal(harness.journal.size, 1);
    assert.deepEqual(await harness.dispatcher.status(randomUUID()), undefined);
});

test("AP22.02 deprecated aliases only add a notice and unsupported versions or actions dispatch nothing", async () => {
    const harness = createHarness();
    const withDeprecatedAlias = structuredClone(harness.fixtures.previewOnlyShell);
    withDeprecatedAlias.aliases = ["preview-only", "shell"];
    const registry = new CommandRegistry(harness.fixtures.catalog);
    registry.register(withDeprecatedAlias, {
        executable: true,
        previewOnlyActions: ["prepare", "adopt", "pack", "ownership"],
        executor: () => {
            harness.executed.value += 1;
            return {
                kind: "ShellResult", summary: "已执行外壳动作", valueSchemaId: "test.preview-only.output.v1",
                value: {}, artifactIds: [], resourceRefs: [],
            };
        },
        deprecatedAliases: [{ alias: "preview-only", replacement: "shell", sinceVersion: "1.0.0" }],
    });
    const dispatcher = new CommandDispatcher({ registry, journal: harness.journal, now: () => fixedNow });
    const text = `/preview-only --action prepare --input a --artifact b --session ${fixtureSessionId}`;
    const parsed = await dispatcher.parse(text, harness.context);
    assert.equal(parsed.deprecated?.alias, "preview-only");
    assert.equal(parsed.deprecated?.replacement, "shell");
    assert.equal(parsed.invocation.commandVersion, "1.0.0");
    assert.equal(harness.executed.value, 0);

    const viaReplacement = await dispatcher.parse(
        `/shell --action prepare --input a --artifact b --session ${fixtureSessionId}`, harness.context);
    assert.equal(viaReplacement.deprecated, undefined);

    await assert.rejects(
        dispatcher.parse(`/preview-only --action zap --input a --artifact b --session ${fixtureSessionId}`, harness.context),
        (error: unknown) => error instanceof ContractError && error.code === "InvalidInput" &&
            error.message.includes("action") && error.message.includes("prepare / adopt / pack / ownership / run"),
    );
    assert.equal(harness.executed.value, 0);
    assert.equal(harness.journal.size, 0);

    const unsupported = { ...parsed.invocation, commandVersion: "9.9.9" };
    await assert.rejects(
        dispatcher.execute({ operationId: randomUUID(), invocation: unsupported, context: harness.context }),
        (error: unknown) => error instanceof ContractError && error.code === "PreviewStale",
    );
    assert.equal(harness.executed.value, 0);
    assert.equal(harness.journal.size, 0);
});

test("AP22.02 historical versions keep readable help while availability and execution refuse them", async () => {
    const harness = createHarness();
    const fixtures = harness.fixtures;
    const registry = new CommandRegistry(fixtures.catalog);
    registry.register(fixtures.previewOnlyShell, { historical: true });
    const entry = registry.require("preview-only", "1.0.0");
    const dispatcher = new CommandDispatcher({ registry, journal: harness.journal, now: () => fixedNow });

    const help = await dispatcher.help("preview-only", harness.context, { version: "1.0.0" });
    assert.match(help.help.summary, /[\u4e00-\u9fff]/u);
    assert.equal(help.overview.status, "unavailable");
    assert.equal(help.overview.reasonCode, "CommandRetired");
    assert.equal(entry.current, false);
    assert.equal(entry.executable, false);
    assert.equal(registry.resolve("preview-only"), undefined);
    const snapshot = await dispatcher.snapshot(harness.context);
    assert.deepEqual(snapshot.definitions, []);
    assert.deepEqual(snapshot.overviews, []);
    await assert.rejects(dispatcher.help("preview-only", harness.context), unknownCommand("preview-only"));

    const retried = structuredClone(fixtures.previewOnlyShell);
    retried.version = "1.1.0";
    assert.throws(() => registry.register(retried, { historical: true, executable: true }),
        (error: unknown) => error instanceof ContractError && error.code === "InvalidCommandDefinition" &&
            error.message.includes("历史版本"));

    const request: CommandAvailabilityRequest = {
        commandId: entry.definition.id,
        commandVersion: entry.definition.version,
        definitionDigest: entry.digest,
        action: "run",
        parametersDraft: {},
        context: harness.context,
        query: {
            queryId: randomUUID(), clientInstanceId: randomUUID(), viewId: randomUUID(),
            selectionRevision: harness.context.contextRevision, inputRevision: 1,
        },
    };
    const availability = await dispatcher.availability(request);
    assert.equal(availability.state, "unavailable");
    assert.equal(availability.reasonCode, "PreviewStale");

    const parameters = { action: "prepare", input: "a", artifact: "b" };
    const invocation = {
        invocationId: randomUUID(),
        commandId: entry.definition.id,
        commandVersion: entry.definition.version,
        registryRevision: registry.revision,
        source: "slash" as const,
        workspaceId: harness.context.workspaceId,
        parameters,
        contextRevision: harness.context.contextRevision,
        intentDigest: computeInvocationIntentDigest({
            definition: entry.definition,
            definitionDigest: entry.digest,
            schema: entry.schema,
            action: "prepare",
            parameters,
            workspaceId: harness.context.workspaceId,
        }),
    };
    const operationId = randomUUID();
    await assert.rejects(
        dispatcher.execute({ operationId, invocation, context: harness.context }),
        (error: unknown) => error instanceof ContractError && error.code === "PreviewStale",
    );
    assert.equal(harness.executed.value, 0);
    assert.equal(harness.journal.size, 0);
    assert.deepEqual(await dispatcher.status(operationId), undefined);
});

test("AP22.02 unknown commands never leak other command contributions", async () => {
    const harness = createHarness();
    await assert.rejects(harness.dispatcher.help("no.such-command", harness.context), (error: unknown) => {
        if (!(error instanceof ContractError) || error.code !== "UnknownCommand") return false;
        assert.match(error.message, /no\.such-command/u);
        assert.doesNotMatch(error.message, /session\.mode|test\.preview-only|preview-only/u);
        return true;
    });
    await assert.rejects(harness.dispatcher.parse("/no-such-command --action prepare", harness.context), (error: unknown) => {
        if (!(error instanceof ContractError) || error.code !== "UnknownCommand") return false;
        assert.doesNotMatch(error.message, /session\.mode|test\.preview-only|preview-only/u);
        return true;
    });

    const completion = await harness.dispatcher.complete("/no", 3, 11, harness.context);
    assert.deepEqual(completion.items, []);
    assert.equal(completion.nextCursor, undefined);
    assert.deepEqual(completion.replacementRange, { start: 1, end: 3 });
    assert.equal(completion.bufferRevision, 11);

    const snapshot = await harness.dispatcher.snapshot(harness.context);
    assert.deepEqual(snapshot.overviews.map(item => item.commandId).sort(), ["session.mode", "test.preview-only"]);
    assert.equal(snapshot.overviews.some(item => item.commandId === "no.such-command"), false);
    assert.equal(harness.journal.size, 0);
});

test("AP25.04 restoring historical metadata never rebinds the live slash alias", () => {
    const fixtures = createCommandFixtures();
    const registry = new CommandRegistry(fixtures.catalog);
    const live = registry.registerExtensionContribution(fixtures.extensionMcp);
    const history = structuredClone(live.definition);
    history.version = "0.8.0";
    history.aliases.push("oldmcp");
    registry.register(history, { historical: true });
    assert.equal(registry.resolve("oldmcp"), undefined);
    assert.equal(registry.help("oldmcp", { version: "0.8.0" }).commandId, live.definition.id);
    assert.equal(registry.resolve("oldmcp", live.definition.version), undefined);
    assert.equal(registry.resolve("mcp"), live);
    assert.equal(registry.help(history.id, { version: history.version }).commandVersion, history.version);
});

test("AP25.04 a broken provider upgrade retires its aliases but preserves exact-version help", () => {
    const fixtures = createCommandFixtures();
    const registry = new CommandRegistry(fixtures.catalog);
    const live = registry.registerExtensionContribution(fixtures.extensionMcp);
    const oldHelp = registry.help("mcp");
    const upgrade = structuredClone(fixtures.extensionMcp);
    upgrade.definition.version = "2.0.0";
    upgrade.definition.owner.digest = "be".repeat(32);
    upgrade.definition.help.summary = "Incomplete help";
    const other = structuredClone(upgrade);
    other.definition.owner.id = "other";
    assert.throws(() => registry.registerExtensionContribution(other), ContractError);
    assert.equal(registry.resolve("mcp"), live);
    const revision = registry.revision;
    assert.throws(() => registry.registerExtensionContribution(upgrade), ContractError);
    assert.equal(registry.currentEntries().length, 0);
    assert.equal(registry.resolve("mcp"), undefined);
    assert.equal(registry.revision, revision + 1);
    assert.equal(live.current, false);
    assert.deepEqual(registry.help(oldHelp.commandId, { version: oldHelp.commandVersion }).help, oldHelp.help);
    const delayed = structuredClone(fixtures.extensionMcp);
    delayed.definition.version = "0.5.0";
    assert.throws(() => registry.registerExtensionContribution(delayed), ContractError);
    assert.equal(registry.resolve("mcp"), undefined);
    upgrade.definition.help.summary = "已修订的中文帮助";
    registry.registerExtensionContribution(upgrade);
    assert.equal(registry.help("mcp").commandVersion, "2.0.0");
    assert.equal(live.current, false);
});

test("AP25.04 consecutive withdrawals raise the minimum version, including prereleases", () => {
    const fixtures = createCommandFixtures();
    const registry = new CommandRegistry(fixtures.catalog);
    registry.registerExtensionContribution(fixtures.extensionMcp);
    const update = structuredClone(fixtures.extensionMcp);
    update.definition.help.summary = "Missing translation";
    for (const version of ["2.0.0", "3.0.0"]) {
        update.definition.version = version;
        assert.throws(() => registry.registerExtensionContribution(update), ContractError);
    }
    update.definition.help.summary = "修复后的中文帮助";
    for (const version of ["2.5.0", "3.0.0-rc.1"]) {
        update.definition.version = version;
        assert.throws(() => registry.registerExtensionContribution(update), ContractError);
        assert.equal(registry.resolve("mcp"), undefined);
    }
    update.definition.version = "3.0.0";
    registry.registerExtensionContribution(update);
    assert.equal(registry.help("mcp").commandVersion, "3.0.0");
});

test("AP25.04 alias collisions and malformed upgrades leave the original provider in place", () => {
    const { fixtures, registry } = createHarness();
    const live = registry.registerExtensionContribution(fixtures.extensionMcp);
    const revision = registry.revision;
    for (const version of ["2.0.0", "9".repeat(129)]) {
        const upgrade = structuredClone(fixtures.extensionMcp);
        upgrade.definition.version = version;
        if (version === "2.0.0") upgrade.definition.aliases.push("mode");
        assert.throws(() => registry.registerExtensionContribution(upgrade), ContractError);
        assert.equal(registry.resolve("mcp"), live);
        assert.equal(registry.revision, revision);
    }
});

test("AP22.02 contributions missing Chinese help stay unregistered and invisible", async () => {
    const fixtures = createCommandFixtures();
    const registry = new CommandRegistry(fixtures.catalog);
    const dispatcher = new CommandDispatcher({ registry, journal: createFixtureCommandJournal(), now: () => fixedNow });
    const context: QueryContext = {
        callerId: fixtureCallerId,
        workspaceId: fixtureWorkspaceId,
        contextRevision: 7,
        permissionEpoch: 2,
    };

    const englishExtension = structuredClone(fixtures.extensionMcp);
    englishExtension.definition.help.summary = "English-only MCP summary without Chinese help text";
    assert.throws(() => registry.registerExtensionContribution(englishExtension),
        (error: unknown) => error instanceof ContractError && error.code === "InvalidCommandDefinition" &&
            error.message.includes("help.summary"));
    assert.equal(registry.hasId("extension.mcp"), false);
    assert.equal(registry.resolve("mcp"), undefined);

    const englishShell = structuredClone(fixtures.previewOnlyShell);
    englishShell.help.summary = "English-only shell summary without Chinese help text";
    assert.throws(() => registry.register(englishShell, { executable: true, executor: () => {
        throw new Error("不应注册或执行");
    } }), (error: unknown) => error instanceof ContractError && error.code === "InvalidCommandDefinition");
    assert.equal(registry.hasId("test.preview-only"), false);

    const snapshot = await dispatcher.snapshot(context);
    assert.deepEqual(snapshot.definitions, []);
    assert.deepEqual(snapshot.overviews, []);
    const completion = await dispatcher.complete("/mcp", 4, 1, context);
    assert.deepEqual(completion.items, []);
    await assert.rejects(dispatcher.help("mcp", context), unknownCommand("mcp"));
    await assert.rejects(dispatcher.parse("/mcp --action list", context), unknownCommand("mcp"));
});
