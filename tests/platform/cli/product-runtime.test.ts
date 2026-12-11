// 产品形态端到端：agent run 以 Embit 系统提示（组合模板 + 显式技能）、仅两个只读工具运行，
// 扩展真实执行 project.read 并把结果送回模型；无效模式/领域/技能与缺失运行时在冻结前失败。
import assert from "node:assert/strict";
import test, { type TestContext } from "node:test";
import { randomUUID } from "node:crypto";
import { existsSync, readFileSync } from "node:fs";
import { spawn } from "node:child_process";
import { createServer, type ServerResponse } from "node:http";
import { join } from "node:path";
import { cliEntry, fixture, repository, runInProcess } from "./harness.ts";
import { sharedExtensionPath, sharedRuntime } from "./runtime-assets.ts";
import { piEnv } from "../../../apps/cli/src/backends/pi.mjs";

const bundle = join(repository, "vendor", "pi", "packages", "coding-agent", "dist", "bundle", "cli.js");

function receiptOf(stdout: string) {
    return JSON.parse(stdout) as { error?: { code: string; message: string; details?: Record<string, unknown> };
        state?: string; operationId?: string; data?: Record<string, unknown> };
}

async function withModelServer(t: TestContext, onRequest: (response: ServerResponse, index: number) => void) {
    const requests: Array<Record<string, unknown>> = [];
    const server = createServer((request, response) => {
        let body = "";
        request.setEncoding("utf8");
        request.on("data", (chunk: string) => { body += chunk; });
        request.on("end", () => {
            const parsed = JSON.parse(body) as Record<string, unknown>;
            requests.push(parsed);
            // 与真实 OpenAI 兼容 provider 一致：函数名只接受 [A-Za-z0-9_-]，点号会被 400 拒绝。
            const tools = Array.isArray(parsed.tools) ? parsed.tools as Array<{ function?: { name?: string } }> : [];
            const invalidIndex = tools.findIndex(tool => !/^[A-Za-z0-9_-]+$/u.test(tool.function?.name ?? ""));
            if (invalidIndex >= 0) {
                const name = tools[invalidIndex]?.function?.name ?? "";
                response.writeHead(400, { "content-type": "application/json" });
                response.end(JSON.stringify({
                    message: `Validation: Function at index ${invalidIndex} has an invalid name: "${name}". Only a-z, A-Z, 0-9, underscores, and dashes are allowed.`,
                    type: "Bad Request", code: 400,
                }));
                return;
            }
            response.writeHead(200, { "content-type": "text/event-stream", "cache-control": "no-cache" });
            onRequest(response, requests.length - 1);
        });
    });
    await new Promise<void>((resolve, reject) => {
        server.once("error", reject);
        server.listen(0, "127.0.0.1", () => resolve());
    });
    t.after(() => new Promise<void>((resolve, reject) => {
        server.close((error) => error ? reject(error) : resolve());
        server.closeAllConnections();
    }));
    const address = server.address();
    if (!address || typeof address === "string") assert.fail("local model server did not bind a TCP port");
    return { requests, baseUrl: `http://127.0.0.1:${address.port}/v1` };
}

function chunk(response: ServerResponse, delta: Record<string, unknown>, finishReason: string | null) {
    response.write(`data: ${JSON.stringify({ id: "probe", object: "chat.completion.chunk", created: 1, model: "mock-model",
        choices: [{ index: 0, delta, finish_reason: finishReason }] })}\n\n`);
}

test("CLI product runtime forces the composed Embit prompt and executes read-only tools", async (t) => {
    const { runAsync, write } = fixture(t);
    const model = await withModelServer(t, (response, index) => {
        if (index === 0) {
            chunk(response, { role: "assistant", content: null, tool_calls: [{ index: 0, id: "call_1", type: "function",
                function: { name: "project_read", arguments: JSON.stringify({ path: "README.md" }) } }] }, null);
            chunk(response, {}, "tool_calls");
        } else {
            chunk(response, { role: "assistant", content: "产品路径完成" }, null);
            chunk(response, {}, "stop");
        }
        response.end("data: [DONE]\n\n");
    });
    write("agent/models.json", JSON.stringify({ providers: { mock: {
        baseUrl: model.baseUrl, api: "openai-completions", apiKey: "test-key",
        models: [{ id: "mock-model", name: "Mock Model", contextWindow: 8192, maxTokens: 256 }],
    } } }));
    write("agent/settings.json", JSON.stringify({ defaultProvider: "mock", defaultModel: "mock-model" }));
    write("README.md", "# 产品探针\nhello embit\n");

    const operationId = randomUUID();
    const result = await runAsync(["agent", "run", "--mode", "build", "--skill", "build-diagnose", "--operation-id", operationId, "--json"], {
        input: "读一下 README，并说明当前角色。",
        env: { EMBIT_PI_BUNDLE: bundle, PI_OFFLINE: "1", PI_SKIP_VERSION_CHECK: "1", NO_PROXY: "127.0.0.1,localhost" },
        timeoutMs: 60_000,
    });
    const receipt = receiptOf(result.stdout);
    assert.equal(result.status, 0, `${result.stdout}\n${result.stderr}`);
    assert.equal(receipt.state, "completed");
    assert.equal(model.requests.length, 2, "one tool round then the final answer");

    const first = model.requests[0];
    const system = (first.messages as Array<{ role: string; content: unknown }>)
        .filter(message => message.role === "system")
        .map(message => typeof message.content === "string" ? message.content : JSON.stringify(message.content))
        .join("\n");
    assert.match(system, /你是Embit的工程协作者/u, "the composed Embit core prompt must replace the upstream prompt");
    assert.match(system, /构建失败定位/u, "the explicitly selected skill must be composed into the prompt");
    assert.ok(!system.includes("You are an expert coding assistant"), "the upstream Pi prompt must not appear");
    const tools = (first.tools as Array<{ function?: { name: string }; name?: string }>).map(tool => tool.function?.name ?? tool.name);
    assert.deepEqual([...tools].sort(), ["project_inspect", "project_read"], `tools were ${JSON.stringify(tools)}`);

    const toolMessages = (model.requests[1].messages as Array<{ role: string; content: unknown }>).filter(message => message.role === "tool");
    const toolText = toolMessages.map(message => typeof message.content === "string" ? message.content : JSON.stringify(message.content)).join("\n");
    assert.match(toolText, /hello embit/u, "project.read must return the file text to the model");
});

test("agent run rejects unknown modes, domains and skills before freezing any operation", async (t) => {
    const { runAsync } = fixture(t);
    const attempts = [
        { args: ["--mode", "ship"], match: /--mode 只支持/u },
        { args: ["--domain", "gpu"], match: /--domain 只支持/u },
        { args: ["--skill", "no-such-skill"], match: /不在随包清单/u },
    ];
    for (const attempt of attempts) {
        const operationId = randomUUID();
        const result = await runAsync(["agent", "run", ...attempt.args, "--operation-id", operationId, "--json"], {
            env: { EMBIT_PI_BUNDLE: bundle, PI_OFFLINE: "1", PI_SKIP_VERSION_CHECK: "1" },
        });
        assert.equal(result.status, 2, result.stdout);
        assert.equal(receiptOf(result.stdout).error?.code, "InvalidInput");
        assert.match(receiptOf(result.stdout).error!.message, attempt.match);
    }
});

test("agent run fails closed when the runtime payload is missing", async (t) => {
    const { runAsync } = fixture(t);
    const result = await runAsync(["agent", "run", "--operation-id", randomUUID(), "--json"], {
        env: { EMBIT_PI_BUNDLE: bundle, EMBIT_CLI_RUNTIME_ROOT: join(repository, "artifacts", "missing-runtime") },
    });
    assert.equal(result.status, 4, result.stdout);
    assert.equal(receiptOf(result.stdout).error?.code, "CapabilityUnavailable");
    assert.match(receiptOf(result.stdout).error!.message, /scripts\/build-cli\.ps1/u);
});

test("the extension narrows the tool surface even when Pi builtin tools are enabled", async (t) => {
    const { write, env } = fixture(t);
    const model = await withModelServer(t, (response) => {
        chunk(response, { role: "assistant", content: "ok" }, null);
        chunk(response, {}, "stop");
        response.end("data: [DONE]\n\n");
    });
    write("agent/models.json", JSON.stringify({ providers: { mock: {
        baseUrl: model.baseUrl, api: "openai-completions", apiKey: "test-key",
        models: [{ id: "mock-model", name: "Mock Model", contextWindow: 8192, maxTokens: 256 }],
    } } }));
    write("agent/settings.json", JSON.stringify({ defaultProvider: "mock", defaultModel: "mock-model" }));
    const cwd = join(env.EMBIT_CODING_AGENT_DIR!, "..");
    // 故意不传 --no-builtin-tools：扩展必须在会话开始时把工具面收窄到两个只读工具。
    const childEnv = {
        ...piEnv({ ...env, EMBIT_CLI_RUNTIME_ROOT: sharedRuntime(), EMBIT_CLI_PROFILE: JSON.stringify({ workMode: "ask", projectRoot: cwd }) }),
        PI_OFFLINE: "1", PI_SKIP_VERSION_CHECK: "1", NO_PROXY: "127.0.0.1,localhost",
    };
    const child = spawn(process.execPath, [bundle, "--print", "--no-session", "--no-extensions", "--no-skills",
        "--no-prompt-templates", "--no-context-files", "--no-mcp", "--extension", sharedExtensionPath(),
        "--provider", "mock", "--model", "mock-model"], { cwd, env: childEnv, stdio: ["pipe", "pipe", "pipe"], windowsHide: true });
    let stderr = "";
    child.stderr.setEncoding("utf8").on("data", (chunk: string) => { stderr += chunk; });
    child.stdout.resume();
    child.stdin.on("error", () => {});
    child.stdin.end("读一下项目");
    const code = await new Promise<number | null>((resolve, reject) => {
        child.once("error", reject);
        child.once("close", resolve);
    });
    assert.equal(code, 0, stderr);
    assert.equal(model.requests.length, 1);
    const tools = (model.requests[0].tools as Array<{ function?: { name: string }; name?: string }>)
        .map(tool => tool.function?.name ?? tool.name);
    assert.deepEqual([...tools].sort(), ["project_inspect", "project_read"], `tools were ${JSON.stringify(tools)}`);
});

test("interactive entries inherit or select the product runtime profile", async (t) => {
    const { root, env, write } = fixture(t);
    const record = join(root, "fake-pi-calls.jsonl");
    const fake = write("fake-pi.mjs", [
        'import { appendFileSync } from "node:fs";',
        "appendFileSync(process.env.FAKE_PI_ARGS,",
        '    JSON.stringify({ argv: process.argv.slice(2), profile: process.env.EMBIT_CLI_PROFILE ?? null }) + "\\n");',
    ].join("\n"));
    const sessionId = "01JRESUME0000000000000000";
    const sessionFile = write(`sessions/2026-12-10_${sessionId}.jsonl`,
        `${JSON.stringify({ type: "session", id: sessionId, cwd: root })}\n`);
    const childEnv = { ...env, EMBIT_PI_BUNDLE: fake, FAKE_PI_ARGS: record };
    const run = async (argv: string[]) => {
        const result = await runInProcess(childEnv, root, argv, { stdinIsTTY: true });
        assert.equal(result.status, 0, `${result.stdout}\n${result.stderr}`);
    };

    await run(["command", "session.resume", "--session", sessionId,
        "--mode", "build", "--domain", "mcu", "--skill", "build-diagnose", "--skill", "project-inspect"]);
    await run(["agent", "resume", "--session", sessionId]);
    await run(["--print", "hi"]);
    await run(["--print", "hi", "--runtime-mode", "review", "--runtime-domain", "plc", "--runtime-skill", "project-inspect"]);
    // Pi 自己的 --mode/--skill 必须原样透传，不能被产品选择参数劫持。
    await run(["--mode", "json", "--print", "hi"]);

    const calls = readFileSync(record, "utf8").trim().split("\n").map((line) => JSON.parse(line) as {
        argv: string[]; profile: string | null;
    });
    assert.equal(calls.length, 5);
    const prefix = ["--no-builtin-tools", "--no-extensions", "--no-skills", "--no-prompt-templates",
        "--no-context-files", "--no-mcp", "--extension", sharedExtensionPath()];
    const profileOf = (index: number) => JSON.parse(calls[index].profile ?? "null") as {
        workMode: string; projectRoot: string; domain: string | null; skills: string[];
    };
    assert.deepEqual(calls[0].argv, [...prefix, "--session", sessionFile]);
    assert.deepEqual(calls[1].argv, [...prefix, "--session", sessionFile]);
    assert.deepEqual(calls[2].argv, [...prefix, "--print", "hi"]);
    assert.deepEqual(calls[3].argv, [...prefix, "--print", "hi"]);
    assert.deepEqual(calls[4].argv, [...prefix, "--mode", "json", "--print", "hi"]);

    const selected = profileOf(0);
    assert.equal(selected.workMode, "build");
    assert.equal(selected.domain, "mcu");
    assert.deepEqual(selected.skills, ["build-diagnose", "project-inspect"]);
    assert.equal(selected.projectRoot, root);
    const fallback = profileOf(1);
    assert.equal(fallback.workMode, "ask");
    assert.equal(fallback.domain, null);
    assert.deepEqual(fallback.skills, []);
    assert.equal(profileOf(2).workMode, "ask");
    const passedSelection = profileOf(3);
    assert.equal(passedSelection.workMode, "review");
    assert.equal(passedSelection.domain, "plc");
    assert.deepEqual(passedSelection.skills, ["project-inspect"]);
    assert.equal(profileOf(4).workMode, "ask");

    const rejected = await runInProcess(childEnv, root,
        ["agent", "resume", "--session", sessionId, "--mode", "bogus"], { stdinIsTTY: true });
    assert.equal(rejected.status, 2, `${rejected.stdout}\n${rejected.stderr}`);
    assert.match(rejected.stderr, /--mode/u);
    assert.equal(readFileSync(record, "utf8").trim().split("\n").length, 5, "invalid selection must not launch Pi");
});

test("agent run attaches a Host session and binds Pi to that same session", async (t) => {
    const { runAsync, write, fakeBundle, sideEffects, root } = fixture(t);
    const log = join(root, "fake-host.jsonl");
    const hook = write("fake-host.cjs", [
        'const { appendFileSync } = require("node:fs");',
        'const { basename } = require("node:path");',
        'if (basename(process.argv[1] ?? "") !== "session" || process.argv[2] !== "attach") return;',
        "const args = process.argv.slice(3);",
        'const sessionId = args[args.indexOf("--session-id") + 1];',
        'appendFileSync(process.env.FAKE_HOST_LOG, JSON.stringify({ sessionId, create: args.includes("--create") }) + "\\n");',
        "process.stdout.write(JSON.stringify({ result: { sessionId, created: true,",
        '    snapshot: { sessionId, revision: 1, phase: "idle" } } }));',
        "process.exit(0);",
    ].join("\n"));
    write(".chipdeck-owner.json", "{}");
    const bundle = fakeBundle({ stdout: "host-session-output" });
    const operationId = randomUUID();
    const result = await runAsync(["agent", "run", "--operation-id", operationId, "--json"], {
        input: "绑定 Host 会话",
        env: {
            EMBIT_PI_BUNDLE: bundle,
            CHIPDECK_HOST_EXECUTABLE: process.execPath,
            NODE_OPTIONS: `--require "${hook.replaceAll("\\", "/")}"`,
            FAKE_HOST_LOG: log,
            PI_OFFLINE: "1", PI_SKIP_VERSION_CHECK: "1",
        },
    });
    assert.equal(result.status, 0, `${result.stdout}\n${result.stderr}`);
    const receipt = receiptOf(result.stdout);
    const request = JSON.parse(readFileSync(log, "utf8").trim()) as { sessionId: string; create: boolean };
    assert.equal(request.create, true);
    assert.equal(receipt.data?.sessionId, request.sessionId);
    assert.equal(receipt.data?.hostSessionCreated, true);
    assert.equal(receipt.data?.hostSessionRevision, 1);
    assert.equal(receipt.data?.hostSessionPhase, "idle");
    assert.match(result.stderr, /Host 会话：/u);
    const call = sideEffects()[0];
    assert.ok(call, "the task runtime must still execute the prompt");
    assert.deepEqual(call.argv.slice(-2), ["--session-id", request.sessionId]);
});

test("agent run falls back to task-runtime only when the Host owner is unavailable", async (t) => {
    const { runAsync, fakeBundle, sideEffects } = fixture(t);
    const result = await runAsync(["agent", "run", "--operation-id", randomUUID(), "--json"], {
        input: "无 Host 的本地运行",
        env: { EMBIT_PI_BUNDLE: fakeBundle({ stdout: "local-fallback" }), PI_OFFLINE: "1", PI_SKIP_VERSION_CHECK: "1" },
    });
    assert.equal(result.status, 0, `${result.stdout}\n${result.stderr}`);
    assert.equal(receiptOf(result.stdout).data?.sessionId, null);
    assert.match(result.stderr, /回退 task-runtime/u);
    assert.equal(sideEffects()[0]?.argv.includes("--session-id"), false);
});

test("agent run keeps the freeze and starts no Pi when the Host attach reply is lost", async (t) => {
    const { runAsync, write, fakeBundle, sideEffects, root } = fixture(t);
    const log = join(root, "fake-host.jsonl");
    const hook = write("fake-host.cjs", [
        'const { appendFileSync } = require("node:fs");',
        'const { basename } = require("node:path");',
        'if (basename(process.argv[1] ?? "") !== "session" || process.argv[2] !== "attach") return;',
        "const args = process.argv.slice(3);",
        'const sessionId = args[args.indexOf("--session-id") + 1];',
        'appendFileSync(process.env.FAKE_HOST_LOG, JSON.stringify({ sessionId, create: args.includes("--create") }) + "\\n");',
        'if (process.env.FAKE_HOST_MODE === "ack-loss") process.exit(0);',
        "process.stdout.write(JSON.stringify({ result: { sessionId, created: false,",
        '    snapshot: { sessionId, revision: 2, phase: "idle" } } }));',
        "process.exit(0);",
    ].join("\n"));
    write(".chipdeck-owner.json", "{}");
    const operationId = randomUUID();
    const env = {
        EMBIT_PI_BUNDLE: fakeBundle({ stdout: "must-not-run" }),
        CHIPDECK_HOST_EXECUTABLE: process.execPath,
        NODE_OPTIONS: `--require "${hook.replaceAll("\\", "/")}"`,
        FAKE_HOST_LOG: log,
        FAKE_HOST_MODE: "ack-loss",
        PI_OFFLINE: "1", PI_SKIP_VERSION_CHECK: "1",
    };
    const first = await runAsync(["agent", "run", "--operation-id", operationId, "--json"], {
        input: "回执丢失", env,
    });
    assert.equal(first.status, 5, `${first.stdout}\n${first.stderr}`);
    const firstReceipt = receiptOf(first.stdout);
    assert.equal(firstReceipt.error?.code, "ResultUnknown");
    assert.equal(sideEffects().length, 0, "a lost attach reply must not start a local Pi run");
    const firstCalls = readFileSync(log, "utf8").trim().split("\n").map((line) => JSON.parse(line) as {
        sessionId: string; create: boolean;
    });
    assert.equal(firstCalls.length, 1);
    const sessionId = firstCalls[0].sessionId;
    assert.equal(firstReceipt.error?.details?.sessionId, sessionId);
    const submission = join(root, "state", "ClientSubmissions", "rootless", `${operationId}.json`);
    assert.ok(existsSync(submission), "the frozen submission must survive an uncertain attach");
    assert.equal(existsSync(`${submission}.host.json`), false, "new claims must not write a sidecar");
    const claim = JSON.parse(readFileSync(submission, "utf8")) as { hostSessionId: string; frozen: unknown };
    assert.equal(claim.hostSessionId, sessionId, "the candidate UUID must be part of the atomic claim");
    assert.equal(firstReceipt.error?.details?.submission, submission);
    assert.equal(firstReceipt.error?.details?.hostSession, undefined);

    const second = await runAsync(["agent", "run", "--operation-id", operationId, "--json"], {
        env: { ...env, FAKE_HOST_MODE: "recover" },
    });
    assert.equal(second.status, 5, `${second.stdout}\n${second.stderr}`);
    const secondReceipt = receiptOf(second.stdout);
    assert.equal(secondReceipt.error?.code, "ResultUnknown");
    assert.equal(secondReceipt.error?.details?.sessionId, sessionId);
    assert.deepEqual((secondReceipt.error?.details?.probe as { state: string }).state, "exists");
    const retryCalls = readFileSync(log, "utf8").trim().split("\n").map((line) => JSON.parse(line) as {
        sessionId: string; create: boolean;
    });
    assert.equal(retryCalls.length, 2);
    assert.equal(retryCalls[1].sessionId, sessionId, "retry must probe the original Host session");
    assert.equal(retryCalls[1].create, false, "retry must never create a second Host session");
    assert.equal(sideEffects().length, 0, "retry must not start Pi without the frozen prompt");
});

test("concurrent agent runs with one operation id create one Host session and one Pi run", async (t) => {
    const { root, env, write, fakeBundle, sideEffects } = fixture(t);
    const log = join(root, "fake-host.jsonl");
    const hook = write("fake-host.cjs", [
        'const { appendFileSync } = require("node:fs");',
        'const { basename } = require("node:path");',
        'if (basename(process.argv[1] ?? "") !== "session" || process.argv[2] !== "attach") return;',
        "const args = process.argv.slice(3);",
        'const sessionId = args[args.indexOf("--session-id") + 1];',
        'appendFileSync(process.env.FAKE_HOST_LOG, JSON.stringify({ sessionId, create: args.includes("--create") }) + "\\n");',
        "Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 500);",
        "process.stdout.write(JSON.stringify({ result: { sessionId, created: true,",
        '    snapshot: { sessionId, revision: 1, phase: "idle" } } }));',
        "process.exit(0);",
    ].join("\n"));
    write(".chipdeck-owner.json", "{}");
    const operationId = randomUUID();
    const childEnv: Record<string, string | undefined> = {
        ...env,
        EMBIT_PI_BUNDLE: fakeBundle({ stdout: "dual-claim" }),
        CHIPDECK_HOST_EXECUTABLE: process.execPath,
        NODE_OPTIONS: `--require "${hook.replaceAll("\\", "/")}"`,
        FAKE_HOST_LOG: log,
        PI_OFFLINE: "1", PI_SKIP_VERSION_CHECK: "1",
    };
    delete childEnv.NODE_TEST_CONTEXT;

    function launch() {
        const child = spawn(process.execPath, [cliEntry, "agent", "run", "--operation-id", operationId, "--json"], {
            cwd: root, env: childEnv, stdio: ["pipe", "pipe", "pipe"], windowsHide: true,
        });
        let stdout = "";
        let stderr = "";
        child.stdout.setEncoding("utf8");
        child.stderr.setEncoding("utf8");
        child.stdout.on("data", (chunk: string) => { stdout += chunk; });
        child.stderr.on("data", (chunk: string) => { stderr += chunk; });
        child.stdin.on("error", () => { /* close supplies the authoritative outcome */ });
        child.stdin.end("并发认领");
        const closed = new Promise<{ status: number; stdout: string; stderr: string }>((resolve) => {
            child.once("close", (code) => resolve({ status: code ?? -1, stdout, stderr }));
        });
        return { child, closed };
    }

    const children = [launch(), launch()];
    t.after(() => {
        for (const { child } of children) {
            if (child.exitCode === null && child.signalCode === null) child.kill("SIGKILL");
        }
    });
    const results = await Promise.all(children.map(({ closed }) => closed));
    const statuses = results.map(({ status }) => status);
    const report = results.map(({ status, stdout, stderr }) => `${status}\n${stdout}\n${stderr}`).join("\n---\n");
    assert.ok(statuses.every((status) => status === 0 || status === 5), report);
    assert.ok(statuses.includes(0), report);

    const calls = readFileSync(log, "utf8").trim().split("\n").map((line) => JSON.parse(line) as {
        sessionId: string; create: boolean;
    });
    const creating = calls.filter((call) => call.create);
    assert.equal(creating.length, 1, "only the claim winner may send create=true");
    assert.ok(calls.every((call) => call.sessionId === creating[0].sessionId),
        "every Host request must use the winner's session UUID");
    const effects = sideEffects();
    assert.equal(effects.length, 1, "the losing process must not start a second Pi run");
    assert.deepEqual(effects[0].argv.slice(-2), ["--session-id", creating[0].sessionId]);

    const claim = JSON.parse(readFileSync(
        join(root, "state", "ClientSubmissions", "rootless", `${operationId}.json`), "utf8")) as {
        hostSessionId: string; frozen: { commandId: string };
    };
    assert.equal(claim.hostSessionId, creating[0].sessionId, "the frozen claim must keep the winning UUID");
    assert.equal(claim.frozen.commandId, "agent.run");
});

test("agent run fails closed for an explicit Host session without a trusted owner", async (t) => {
    const { runAsync, write, fakeBundle, sideEffects, root } = fixture(t);
    const hook = write("fake-host.cjs", [
        'const { basename } = require("node:path");',
        'if (basename(process.argv[1] ?? "") !== "session" || process.argv[2] !== "attach") return;',
        'process.stdout.write(JSON.stringify({ error: process.env.FAKE_HOST_ERROR, hostMayHaveMutated: false }));',
        "process.exit(0);",
    ].join("\n"));
    write(".chipdeck-owner.json", "{}");
    const result = await runAsync(["agent", "run", "--session", randomUUID(), "--operation-id", randomUUID(), "--json"], {
        input: "不得回退",
        env: {
            EMBIT_PI_BUNDLE: fakeBundle({ stdout: "must-not-run" }),
            CHIPDECK_HOST_EXECUTABLE: process.execPath,
            NODE_OPTIONS: `--require "${hook.replaceAll("\\", "/")}"`,
            FAKE_HOST_ERROR: "OwnerIdentityMismatch",
            PI_OFFLINE: "1", PI_SKIP_VERSION_CHECK: "1",
        },
    });
    assert.equal(result.status, 4, `${result.stdout}\n${result.stderr}`);
    assert.equal(receiptOf(result.stdout).error?.code, "OwnerIdentityMismatch");
    assert.equal(sideEffects().length, 0, "an untrusted Host must not fall back to a local run");
});
