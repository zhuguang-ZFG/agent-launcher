// AP22.01 / AP25.01 / AP25.02：斜杠 v1 语法、引号/反斜杠、保留控制 flag、行内错误定位与本地补全。

import assert from "node:assert/strict";
import test from "node:test";
import {
    CommandRegistry, createCommandFixtures, fixtureCallerId, fixtureSessionId, fixtureWorkspaceId,
} from "../../../packages/workspace-service/src/commands/registry.ts";
import {
    parseSlashText, suggestCompletion, MAX_COMPLETION_ITEMS,
} from "../../../packages/workspace-service/src/commands/parser.ts";
import type { ParsedCommand, ParsedInvalid } from "../../../packages/workspace-service/src/commands/parser.ts";

function createRegistry(): CommandRegistry {
    const fixtures = createCommandFixtures();
    const registry = new CommandRegistry(fixtures.catalog);
    registry.register(fixtures.sessionMode, { executable: true, internal: "session-mode" });
    registry.registerExtensionContribution(fixtures.extensionMcp);
    registry.register(fixtures.previewOnlyShell, {
        executable: true,
        previewOnlyActions: ["prepare", "adopt", "pack", "ownership"],
        executor: () => {
            throw new Error("解析测试不得执行命令");
        },
    });
    return registry;
}

function parse(registry: CommandRegistry, text: string): ReturnType<typeof parseSlashText> {
    return parseSlashText(text, {
        resolveCommand: alias => registry.resolveForParse(alias),
        suggestAliases: prefix => registry.suggestAliases(prefix),
    });
}

function commandOf(registry: CommandRegistry, text: string): ParsedCommand {
    const outcome = parse(registry, text);
    assert.equal(outcome.kind, "command", JSON.stringify(outcome));
    return outcome as ParsedCommand;
}

function invalidOf(registry: CommandRegistry, text: string): ParsedInvalid {
    const outcome = parse(registry, text);
    assert.equal(outcome.kind, "invalid", Json(outcome));
    return outcome as ParsedInvalid;
}

function Json(value: unknown): string {
    return JSON.stringify(value, null, 1);
}

test("AP22.01 v1 grammar groups quotes and separates reserved control flags from business parameters", () => {
    const registry = createRegistry();
    const text = `/preview-only --action prepare --input "D:\\工程 A\\说明.txt" --artifact manifest-1 --dry-run ` +
        `--session ${fixtureSessionId} --preview --operation-id 11111111-1111-4111-8111-111111111111 --wait-timeout=30`;
    const command = commandOf(registry, text);
    assert.equal(command.action, "prepare");
    assert.equal(command.parameters.input, "D:\\工程 A\\说明.txt");
    assert.equal(command.parameters.artifact, "manifest-1");
    assert.equal(command.parameters.dryRun, true);
    assert.equal(command.parameters.action, "prepare");
    assert.equal(command.controls.sessionId, fixtureSessionId);
    assert.equal(command.controls.preview, true);
    assert.equal(command.controls.operationId, "11111111-1111-4111-8111-111111111111");
    assert.equal(command.controls.waitTimeout, 30);
    assert.equal(Object.hasOwn(command.parameters, "sessionId"), false);
    assert.equal(Object.hasOwn(command.parameters, "preview"), false);
    assert.equal(Object.hasOwn(command.parameters, "operationId"), false);
    assert.equal(command.source, "slash");
    assert.equal(command.text, text);
});

test("AP22.01 doubled quotes are literal, backslashes never escape, and negative numbers are values", () => {
    const registry = createRegistry();
    const trailingBackslash = commandOf(registry,
        "/preview-only --action prepare --input \"C:\\temp\\\" --artifact x");
    assert.equal(trailingBackslash.parameters.input, "C:\\temp\\");
    const doubled = commandOf(registry,
        "/preview-only --action prepare --input \"a\"\"b\" --artifact 'art \"one\"'");
    assert.equal(doubled.parameters.input, "a\"b");
    assert.equal(doubled.parameters.artifact, "art \"one\"");
    const negative = commandOf(registry,
        "/preview-only --action prepare --input a --artifact b --offset -5");
    assert.equal(negative.parameters.offset, -5);
    const floatValue = commandOf(registry,
        "/preview-only --action pack --input=D:\\a\\b.txt --artifact=art-1 --offset=-2.5 --dry-run=false --preview=true");
    assert.equal(floatValue.parameters.input, "D:\\a\\b.txt");
    assert.equal(floatValue.parameters.offset, -2.5);
    assert.equal(floatValue.parameters.dryRun, false);
    assert.equal(floatValue.controls.preview, true);
});

test("AP22.01 JSON values stay a single string token with literal backslashes", () => {
    const registry = createRegistry();
    const command = commandOf(registry,
        "/mcp --action prompt --server mcp-filesystem --prompt review --arguments '{\"depth\": 2, \"paths\": [\"D:\\\\a\"]}'");
    assert.equal(command.action, "prompt");
    assert.deepEqual(command.parameters.arguments, { depth: 2, paths: ["D:\\a"] });
});

test("AP25.01 every parser failure returns inline ranges and never a partial command", () => {
    const registry = createRegistry();
    const cases: { text: string; code: string; path?: string }[] = [
        { text: "/preview-only --action prepare --input a --artifact b --wat", code: "UnknownFlag" },
        { text: "/preview-only --action prepare --input a --input b --artifact c", code: "DuplicateFlag" },
        { text: "/preview-only --action prepare --artifact b --input", code: "MissingValue" },
        { text: "/preview-only stray --action prepare --input a --artifact b", code: "UndeclaredArgument" },
        { text: "/preview-only --action prepare --input \"abc", code: "MissingClosingQuote" },
        { text: "/preview-only --action zap --input a --artifact b", code: "InvalidValue", path: "action" },
        { text: "/preview-only --action run --input a --artifact b --offset abc", code: "InvalidValue", path: "offset" },
        { text: "/preview-only --action prepare --input https://example.com/a --artifact b", code: "InvalidValue", path: "input" },
        { text: "/mcp --action prompt --server s --prompt p --arguments '{bad}'", code: "InvalidValue", path: "arguments" },
        { text: "/preview-only --action prepare --input a --artifact b --approval not-a-uuid", code: "InvalidControlValue", path: "approval" },
        { text: "/unknown-command --action query", code: "UnknownCommand", path: "command" },
    ];
    for (const entry of cases) {
        const outcome = invalidOf(registry, entry.text);
        const issue = outcome.issues.find(candidate => candidate.code === entry.code);
        assert.ok(issue !== undefined, `缺少 ${entry.code}：${Json(outcome)}`);
        if (entry.path !== undefined) assert.equal(issue.path, entry.path);
        assert.ok(issue.range.start >= 0 && issue.range.start <= issue.range.end && issue.range.end <= entry.text.length);
    }
    const unknown = invalidOf(registry, "/preview --action prepare --input a --artifact b");
    assert.ok((unknown.suggestions ?? []).includes("preview-only"));
});

test("AP25.02 business --operation is not a control flag and controls cannot be smuggled into parameters", () => {
    const registry = createRegistry();
    const unknown = invalidOf(registry,
        "/preview-only --action prepare --input a --artifact b --operation 11111111-1111-4111-8111-111111111111");
    assert.equal(unknown.issues[0].code, "UnknownFlag");
    const command = commandOf(registry,
        "/preview-only --action prepare --input a --artifact b --approval 22222222-2222-4222-8222-222222222222 --data-root \"D:\\数据根\"");
    assert.equal(command.controls.approvalId, "22222222-2222-4222-8222-222222222222");
    assert.equal(command.controls.dataRoot, "D:\\数据根");
    for (const key of ["approvalId", "dataRoot", "inputFile", "previewId"]) {
        assert.equal(Object.hasOwn(command.parameters, key), false);
    }
});

test("AP22.01 ordinary text, code blocks, escaped slash and IME composition never trigger actions", () => {
    const registry = createRegistry();
    const resolve = { resolveCommand: (alias: string) => registry.resolveForParse(alias) };
    assert.deepEqual(parseSlashText("hello /mode", resolve), { kind: "text", text: "hello /mode", reason: "not-command" });
    const multiline = parseSlashText("/mode --action query\n--session x", resolve);
    assert.equal(multiline.kind, "text");
    assert.equal((multiline as { reason: string }).reason, "not-command");
    const fenced = parseSlashText("```/mode --action query```", resolve);
    assert.equal(fenced.kind, "text");
    assert.equal((fenced as { reason: string }).reason, "code-block");
    const escaped = parseSlashText("//mode --action query", resolve);
    assert.deepEqual(escaped, { kind: "text", text: "/mode --action query", reason: "escaped-slash" });
    const composing = parseSlashText("/mode --action query", { ...resolve, compositionActive: true });
    assert.equal(composing.kind, "text");
    assert.equal((composing as { reason: string }).reason, "ime-composition");
});

test("AP25.01 completion offers alias and flag text only, disables duplicate non-repeatable flags, and never executes", () => {
    const registry = createRegistry();
    const catalog = registry.completionCommands();
    const aliasResult = suggestCompletion("/m", 2, 9, catalog);
    assert.equal(aliasResult.bufferRevision, 9);
    assert.equal(aliasResult.cursor, 2);
    assert.deepEqual(aliasResult.replacementRange, { start: 1, end: 2 });
    const aliasLabels = aliasResult.items.map(item => item.label);
    assert.ok(aliasLabels.includes("/mode"));
    assert.ok(aliasLabels.includes("/mcp"));
    assert.ok(aliasLabels.every(label => /^\/[a-z-]+$/u.test(label)));
    for (const item of aliasResult.items) {
        assert.match(item.description, /[\u4e00-\u9fff]/u);
        assert.equal(item.enabled, true);
    }
    const flagResult = suggestCompletion("/preview-only --art", "/preview-only --art".length, 10, catalog);
    const artifact = flagResult.items.find(item => item.label === "--artifact");
    assert.ok(artifact !== undefined);
    assert.equal(artifact.parameterName, "artifact");
    assert.match(artifact.description, /[\u4e00-\u9fff]/u);
    const duplicate = suggestCompletion("/preview-only --action run --input a --artifact b --art",
        "/preview-only --action run --input a --artifact b --art".length, 11, catalog);
    const disabled = duplicate.items.find(item => item.label === "--artifact");
    assert.ok(disabled !== undefined);
    assert.equal(disabled.enabled, false);
    assert.match(disabled.reason ?? "", /不可重复/u);
    const controls = suggestCompletion("/preview-only --prev", "/preview-only --prev".length, 12, catalog);
    assert.ok(controls.items.some(item => item.label === "--preview"));
    assert.ok(controls.items.some(item => item.label === "--preview-id"));
    assert.ok(controls.items.length <= MAX_COMPLETION_ITEMS);
    const plain = suggestCompletion("hello", 5, 13, catalog);
    assert.deepEqual(plain.items, []);
    assert.deepEqual(plain.replacementRange, { start: 5, end: 5 });
});

test("AP25.02 session.mode query parses without generating preview state", () => {
    const registry = createRegistry();
    const command = commandOf(registry,
        `/mode --action query --session ${fixtureSessionId} --workspace ${fixtureWorkspaceId}`);
    assert.equal(command.commandId, "session.mode");
    assert.equal(command.parameters.action, "query");
    assert.equal(command.controls.sessionId, fixtureSessionId);
    assert.equal(command.controls.workspaceId, fixtureWorkspaceId);
    assert.equal(fixtureCallerId.length, 36);
});
