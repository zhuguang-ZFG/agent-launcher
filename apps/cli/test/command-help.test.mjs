import assert from "node:assert/strict";
import { mkdtempSync, readdirSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { validateContract } from "../../../packages/contracts/src/index.ts";
import { commandHelp, validateCommandInput } from "../src/command-help.mjs";
import { parseFlags } from "../src/args.mjs";
import { main } from "../src/main.mjs";
import { findCommand, InvalidCommandDefinition, validateRegistry } from "../src/registry.mjs";

function fixture(t) {
    const cwd = mkdtempSync(join(tmpdir(), "Embit 帮助 "));
    t.after(() => {
        const files = readdirSync(cwd);
        rmSync(cwd, { recursive: true, force: true });
        assert.deepEqual(files, [], "help and rejected requests must leave no state");
    });
    const env = { EMBIT_CLI_STATE_DIR: join(cwd, "state"), EMBIT_CODING_AGENT_DIR: join(cwd, "agent"),
        EMBIT_SESSION_DIR: join(cwd, "sessions"), EMBIT_PI_BUNDLE: join(cwd, "absent.js") };
    return async (argv, expected = 0) => {
        let stdout = "", stderr = "";
        const exit = await main(argv, { env, cwd, stdinIsTTY: false,
            stdout: { write(text) { stdout += text; } }, stderr: { write(text) { stderr += text; } } });
        assert.equal(exit, expected, stderr || argv.join(" "));
        return argv.includes("--json") ? JSON.parse(stdout) : stdout;
    };
}

test("AP25.02 every catalog entry, alias and human help share one validated offline definition", async t => {
    const run = fixture(t);
    const { data: catalog } = await run(["command", "command.help", "--json"]);
    for (const entry of catalog.commands) {
        const { data, action, kind } = await run(["command", "command.help", "--command", entry.id, "--json"]);
        assert.equal(kind, "QueryResult");
        assert.equal(action, entry.id);
        validateContract("CommandHelpResult", data);
        assert.deepEqual(data.overview, entry.overview);
        assert.equal(data.commandId, entry.id);
        assert.equal(data.commandVersion, catalog.version);
        assert.deepEqual(data.overview.actionNames, entry.actions ?? []);
        assert.equal(data.overview.explanation, entry.availability.reason);
        assert.equal(data.help.summary, entry.summary);
        const human = await run(["help", "--command", entry.aliases[0]]);
        for (const alias of entry.aliases) assert.deepEqual((await run(["--help", "--command=" + alias, "--json"])).data, data);
        for (const { name, help } of entry.params) {
            assert.equal(data.help.parameterDescriptions[name], help);
            assert.ok(human.includes("--" + name));
        }
        const help = data.help;
        for (const text of [help.summary, ...Object.values(help.parameterDescriptions), ...help.prerequisites, ...help.effects,
            help.outputDescription, help.cancellation.description, ...help.errors.flatMap(e => [e.meaning, e.recovery])]) {
            assert.match(text, /[一-鿿]/u);
            assert.ok(human.includes(text), text);
        }
        assert.ok(help.examples.length);
        for (const { invocation, title, expected } of help.examples) {
            assert.match(title, /[一-鿿]/u);
            assert.match(expected, /[一-鿿]/u);
            const [bin, verb, id, ...args] = invocation.split(" ");
            assert.deepEqual([bin, verb, id], ["embit", "command", entry.id]);
            const definition = findCommand(id);
            const { values, flags } = parseFlags(args, definition);
            validateCommandInput(definition, values, flags);
        }
    }
});

test("AP25.02 schema refuses stale identities and malformed help, parser or text edits change the digest", () => {
    const command = findCommand("mcp");
    const result = commandHelp(command, "0.1.0");
    for (const change of [{ commandId: "task.status" }, { commandVersion: "old" }, { definitionDigest: "0".repeat(64) }]) {
        assert.throws(() => validateContract("CommandHelpResult", { ...result, overview: { ...result.overview, ...change } }));
    }
    assert.throws(() => validateContract("CommandHelpResult", { ...result, help: { ...result.help, extra: true } }));
    for (const change of [{ summary: "其他中文说明" }, { aliases: ["new-alias"] }, { rules: [{ whenAction: { login: ["server"] } }] }]) {
        assert.notEqual(result.definitionDigest, commandHelp({ ...command, ...change }, "0.1.0").definitionDigest);
    }
    for (const change of [{ example: ["title", "--action list", "中文"] }, { example: ["示例", "--action bogus", "中文"] },
        { example: ["示例", "--action list", "expected"] }, { prerequisite: "English" }, { effect: "" }]) {
        assert.throws(() => validateRegistry([{ ...command, ...change }]), InvalidCommandDefinition);
    }
});

test("AP25.01 typed history, fork, answer, Git and managed MCP refuse execution without providers", async t => {
    const run = fixture(t);
    for (const args of [["session.history", "--action", "search", "--query", "中文 示例"],
        ["session.fork", "--session", "demo"], ["session.answer", "--session", "demo", "--question", "example", "--revision", "1", "--answer", "答复"],
        ["project.git", "--action", "stage"], ["extension.mcp", "--action", "discover"],
        ["extension.mcp", "--action", "login", "--server", "demo", "--preview"],
        ["extension.mcp", "--action", "logout", "--server", "demo", "--preview"]]) {
        const receipt = await run(["command", ...args, "--json"], 4);
        assert.equal(receipt.state, "unavailable");
        assert.equal(receipt.error.code, "CapabilityUnavailable");
        assert.equal(receipt.operationId, undefined);
        assert.doesNotMatch(receipt.error.message, /Pi 运行时未构建/);
    }
    const help = await run(["help", "--command", "plugin"]);
    assert.match(help, /enable .*--id.*--scope.*不可用/);
    assert.match(help, /list .*核对/);
});

test("AP25.02 rejects empty, duplicate and unknown help requests with the same typed error at both entries", async t => {
    const run = fixture(t);
    for (const head of [["help"], ["command", "command.help"]]) {
        for (const flags of [["--command"], ["--command="], ["--command", " "], ["--command", "mcp", "--command=mcp"], ["--json"]]) {
            const error = await run([...head, ...flags, "--json"], 2);
            assert.equal(error.error.code, "InvalidInput");
            assert.equal(error.commandId, "command.help");
        }
        const unknown = await run([...head, "--command", '中文 "带 空格"', "--json"], 2);
        assert.equal(unknown.error.code, "UnknownCommand");
    }
});
