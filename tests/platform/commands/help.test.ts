// AP22.02 / AP25.02：中文帮助强制、别名与内置保护、动作策略一致性、示例只解析不执行、扩展元数据与多版本帮助。

import assert from "node:assert/strict";
import test from "node:test";
import { randomUUID } from "node:crypto";
import { ContractError } from "../../../packages/contracts/src/index.ts";
import type { CommandDefinition, CommandAvailabilityRequest, QueryContext } from "../../../packages/contracts/src/index.ts";
import {
    CommandRegistry, createCommandFixtures, fixtureCallerId, fixtureSessionId, fixtureWorkspaceId,
} from "../../../packages/workspace-service/src/commands/registry.ts";
import { CommandDispatcher } from "../../../packages/workspace-service/src/commands/dispatcher.ts";

const context: QueryContext = {
    callerId: fixtureCallerId,
    workspaceId: fixtureWorkspaceId,
    contextRevision: 7,
    permissionEpoch: 2,
};

function invalidDefinition(message: string) {
    return (error: unknown): boolean => error instanceof ContractError &&
        error.code === "InvalidCommandDefinition" && error.message.includes(message);
}

function registerShell(registry: CommandRegistry, definition: CommandDefinition, executeCount?: { value: number }): void {
    registry.register(definition, {
        executable: true,
        previewOnlyActions: ["prepare", "adopt", "pack", "ownership"],
        executor: () => {
            if (executeCount !== undefined) executeCount.value += 1;
            return {
                kind: "ShellResult", summary: "已执行外壳动作", valueSchemaId: "test.preview-only.output.v1",
                value: {}, artifactIds: [], resourceRefs: [],
            };
        },
    });
}

test("AP22.02 builtin and extension contributions must both provide Chinese help for every mandatory field", () => {
    const fixtures = createCommandFixtures();
    const englishSummary = structuredClone(fixtures.previewOnlyShell);
    englishSummary.help.summary = "English only summary without Chinese text";
    const registry = new CommandRegistry(fixtures.catalog);
    assert.throws(() => registerShell(registry, englishSummary), invalidDefinition("help.summary"));
    assert.equal(registry.resolve("test.preview-only"), undefined);

    const englishParameter = structuredClone(fixtures.extensionMcp);
    englishParameter.definition.help.parameterDescriptions.server = "MCP server id";
    assert.throws(() => registry.registerExtensionContribution(englishParameter), invalidDefinition("parameterDescriptions"));
    assert.equal(registry.resolve("extension.mcp"), undefined);

    const englishExample = structuredClone(fixtures.previewOnlyShell);
    englishExample.help.examples[0].expected = "Returns a frozen preview";
    assert.throws(() => registerShell(registry, englishExample), invalidDefinition("expected"));

    const englishCancellation = structuredClone(fixtures.previewOnlyShell);
    englishCancellation.help.cancellation.description = "not supported";
    assert.throws(() => registerShell(registry, englishCancellation), invalidDefinition("cancellation"));
});

test("AP22.02 alias conflicts list the owner and builtin ids cannot be overridden by extensions", () => {
    const fixtures = createCommandFixtures();
    const registry = new CommandRegistry(fixtures.catalog);
    registry.register(fixtures.sessionMode, { executable: true, internal: "session-mode" });

    const conflicting = structuredClone(fixtures.previewOnlyShell);
    conflicting.id = "demo.conflicting";
    conflicting.owner = { kind: "builtin", id: "demo.conflicting", digest: fixtures.previewOnlyShell.owner.digest };
    conflicting.aliases = ["mode", "preview-only"];
    assert.throws(() => registerShell(registry, conflicting), (error: unknown) => {
        return error instanceof ContractError && error.code === "InvalidCommandDefinition" &&
            error.message.includes("mode") && error.message.includes("session.mode");
    });

    const extensionOverride = structuredClone(fixtures.sessionMode);
    extensionOverride.version = "2.0.0";
    extensionOverride.owner = { kind: "extension", id: "mcp", digest: fixtures.extensionMcp.definition.owner.digest };
    extensionOverride.aliases = ["mode2"];
    assert.throws(() => registry.register(extensionOverride, { executable: false, unavailability: { reasonCode: "CapabilityUnavailable", explanation: "扩展不能覆盖内置命令" } }),
        invalidDefinition("内置命令 ID"));
    assert.equal(registry.resolve("mode")?.definition.version, "1.0.0");
});

test("AP22.02 actionPolicies.cases must exactly match the schema action set and effect must be action-dependent", () => {
    const fixtures = createCommandFixtures();
    const missing = structuredClone(fixtures.previewOnlyShell);
    delete missing.actionPolicies?.cases.prepare;
    assert.throws(() => registerShell(new CommandRegistry(fixtures.catalog), missing), invalidDefinition("缺少 prepare"));

    const extra = structuredClone(fixtures.previewOnlyShell);
    if (extra.actionPolicies !== undefined) {
        extra.actionPolicies.cases.zap = { effects: ["query"], permissionScopes: [], contextRequirements: [], cancellable: false };
    }
    assert.throws(() => registerShell(new CommandRegistry(fixtures.catalog), extra), invalidDefinition("多余 zap"));

    const noPolicies = structuredClone(fixtures.sessionMode);
    delete noPolicies.actionPolicies;
    assert.throws(() => new CommandRegistry(fixtures.catalog).register(noPolicies, { executable: true, internal: "session-mode" }),
        invalidDefinition("CommandDefinition"));

    const notDependent = structuredClone(fixtures.previewOnlyShell);
    notDependent.effect = "query";
    assert.throws(() => registerShell(new CommandRegistry(fixtures.catalog), notDependent), invalidDefinition("CommandDefinition"));
});

test("AP22.02 parameterDescriptions must match the same-version schema keys exactly", () => {
    const fixtures = createCommandFixtures();
    const missing = structuredClone(fixtures.previewOnlyShell);
    delete missing.help.parameterDescriptions.offset;
    assert.throws(() => registerShell(new CommandRegistry(fixtures.catalog), missing), invalidDefinition("parameterDescriptions"));

    const extra = structuredClone(fixtures.previewOnlyShell);
    extra.help.parameterDescriptions.owner = "不是 schema 属性";
    assert.throws(() => registerShell(new CommandRegistry(fixtures.catalog), extra), invalidDefinition("parameterDescriptions"));
});

test("AP22.02 examples are parsed against the same definition but never executed", () => {
    const fixtures = createCommandFixtures();
    const executed = { value: 0 };
    const registry = new CommandRegistry(fixtures.catalog);
    registerShell(registry, fixtures.previewOnlyShell, executed);
    assert.equal(executed.value, 0);
    const help = registry.help("preview-only");
    assert.match(help.help.summary, /[\u4e00-\u9fff]/u);
    assert.equal(executed.value, 0);

    const broken = structuredClone(fixtures.previewOnlyShell);
    broken.help.examples.push({ title: "坏示例", invocation: "/preview-only --action run --input a", expected: "不应注册" });
    assert.throws(() => registerShell(new CommandRegistry(fixtures.catalog), broken), invalidDefinition("examples"));
});

test("AP25.02 extension.mcp registers browsable metadata only and execution is CapabilityUnavailable", async () => {
    const fixtures = createCommandFixtures();
    const registry = new CommandRegistry(fixtures.catalog);
    registry.registerExtensionContribution(fixtures.extensionMcp);
    const dispatcher = new CommandDispatcher({ registry, now: () => new Date("2026-12-08T10:00:00.000Z") });

    const help = await dispatcher.help("mcp", context);
    assert.match(help.help.summary, /[\u4e00-\u9fff]/u);
    assert.equal(help.overview.status, "unavailable");
    assert.equal(help.overview.reasonCode, "CapabilityUnavailable");
    assert.deepEqual(help.overview.actionNames, fixtures.extensionMcp.definition.actionPolicies === undefined
        ? []
        : Object.keys(fixtures.extensionMcp.definition.actionPolicies.cases));

    const snapshot = await dispatcher.snapshot(context);
    const overview = snapshot.overviews.find(candidate => candidate.commandId === "extension.mcp");
    assert.ok(overview !== undefined);
    assert.equal(overview.status, "unavailable");
    const definition = snapshot.definitions.find(candidate => candidate.id === "extension.mcp");
    assert.ok(definition !== undefined);
    assert.equal(Object.hasOwn(definition as object, "enabled"), false);
    assert.equal(Object.hasOwn(help.overview as object, "enabled"), false);

    const entry = registry.resolve("extension.mcp");
    assert.ok(entry !== undefined);
    const availabilityRequest: CommandAvailabilityRequest = {
        commandId: "extension.mcp",
        commandVersion: "1.0.0",
        definitionDigest: entry.digest,
        action: "list",
        parametersDraft: {},
        context,
        query: {
            queryId: randomUUID(), clientInstanceId: randomUUID(), viewId: randomUUID(),
            selectionRevision: context.contextRevision, inputRevision: 1,
        },
    };
    const availability = await dispatcher.availability(availabilityRequest);
    assert.equal(availability.state, "unavailable");
    assert.equal(availability.reasonCode, "CapabilityUnavailable");
    assert.equal(availability.issues.length > 0, true);

    const invocation = {
        invocationId: randomUUID(),
        commandId: "extension.mcp",
        commandVersion: "1.0.0",
        registryRevision: registry.revision,
        source: "slash" as const,
        workspaceId: context.workspaceId,
        parameters: { action: "list" },
        contextRevision: context.contextRevision,
        intentDigest: entry.digest,
    };
    await assert.rejects(
        dispatcher.execute({ operationId: randomUUID(), invocation, context }),
        (error: unknown) => error instanceof ContractError && error.code === "CapabilityUnavailable",
    );
});

test("AP22.02 exact versions keep their own help digest while only the current version is executable", () => {
    const fixtures = createCommandFixtures();
    const registry = new CommandRegistry(fixtures.catalog);
    registerShell(registry, fixtures.previewOnlyShell);
    const versionOneDigest = registry.require("preview-only", "1.0.0").digest;

    const versionTwo = structuredClone(fixtures.previewOnlyShell);
    versionTwo.version = "2.0.0";
    versionTwo.help.summary = "第二个版本的中文帮助：保留同版摘要与可浏览元数据。";
    registerShell(registry, versionTwo);

    const oldHelp = registry.help("preview-only", { version: "1.0.0" });
    const newHelp = registry.help("preview-only");
    assert.equal(oldHelp.definitionDigest, versionOneDigest);
    assert.notEqual(newHelp.definitionDigest, versionOneDigest);
    assert.equal(oldHelp.commandVersion, "1.0.0");
    assert.equal(newHelp.commandVersion, "2.0.0");
    assert.equal(oldHelp.help.summary, fixtures.previewOnlyShell.help.summary);
    assert.equal(registry.snapshot().definitions.length, 1);
    assert.equal(registry.snapshot().definitions[0].version, "2.0.0");
    assert.equal(registry.require("preview-only", "1.0.0").current, false);
    assert.equal(registry.require("preview-only", "1.0.0").executable, true);
});

test("AP22.02 deprecated aliases resolve with a notice without executing", async () => {
    const fixtures = createCommandFixtures();
    const registry = new CommandRegistry(fixtures.catalog);
    const executed = { value: 0 };
    registerShell(registry, fixtures.previewOnlyShell, executed);
    const versionTwo = structuredClone(fixtures.previewOnlyShell);
    versionTwo.version = "2.0.0";
    versionTwo.aliases = ["preview-only", "shell-v2"];
    registerShell(registry, versionTwo);
    const withNotice = structuredClone(versionTwo);
    withNotice.version = "2.0.1";
    registry.register(withNotice, {
        executable: true,
        previewOnlyActions: ["prepare", "adopt", "pack", "ownership"],
        executor: () => {
            executed.value += 1;
            return { kind: "ShellResult", summary: "已执行外壳动作", valueSchemaId: "test.preview-only.output.v1", value: {}, artifactIds: [], resourceRefs: [] };
        },
        deprecatedAliases: [{ alias: "preview-only", replacement: "shell-v2", sinceVersion: "2.0.1" }],
    });
    const dispatcher = new CommandDispatcher({ registry });
    const parsed = await dispatcher.parse(`/preview-only --action prepare --input a --artifact b --session ${fixtureSessionId}`, context);
    assert.equal(parsed.deprecated?.alias, "preview-only");
    assert.equal(parsed.deprecated?.replacement, "shell-v2");
    assert.equal(parsed.invocation.commandVersion, "2.0.1");
    assert.equal(executed.value, 0);
});
