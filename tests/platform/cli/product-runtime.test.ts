// 产品形态端到端：agent run 以 Embit 系统提示（组合模板 + 显式技能）、仅三个只读工具运行，
// 扩展真实执行 project.read 并把结果送回模型；无效模式/领域/技能与缺失运行时在冻结前失败。
import assert from "node:assert/strict";
import test, { type TestContext } from "node:test";
import { createHash, randomUUID } from "node:crypto";
import { existsSync, readFileSync, writeFileSync } from "node:fs";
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
    write("README.md", "# 产品探针\nhello embit\nDoing analysis at TEMP = 27 and TNOM = 27\nNo. of Data Rows : 1\nNode Voltage\nout 1.65\nSource Current\nv1#branch -1.65e-3\nTotal analysis time (seconds) = 0\n");

    const operationId = randomUUID();
    const result = await runAsync(["agent", "run", "--mode", "build", "--skill", "build-diagnose", "--skill", "poteto-method", "--operation-id", operationId, "--json"], {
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
    assert.match(system, /Poteto 编程方法（Embit 适配版）/u, "the explicitly selected method skill must be composed into the prompt");
    assert.ok(!system.includes("You are an expert coding assistant"), "the upstream Pi prompt must not appear");
    const tools = (first.tools as Array<{ function?: { name: string }; name?: string }>).map(tool => tool.function?.name ?? tool.name);
    assert.deepEqual([...tools].sort(), ["firmware_inspect", "project_inspect", "project_read"], `tools were ${JSON.stringify(tools)}`);

    const toolMessages = (model.requests[1].messages as Array<{ role: string; content: unknown }>).filter(message => message.role === "tool");
    const toolText = toolMessages.map(message => typeof message.content === "string" ? message.content : JSON.stringify(message.content)).join("\n");
    assert.match(toolText, /hello embit/u, "project.read must return the file text to the model");
    assert.match(toolText, /ngspice-op/u);
    assert.match(toolText, /local-unverified/u);
    assert.match(result.stderr, /直流工作点仿真 · 27 °C · 未经实板测量/u);
    assert.match(result.stderr, /out  1\.65 V  （第 6 行）/u);
    assert.match(result.stderr, /v1#branch  -0\.00165 A/u);
    assert.ok(toolText.includes(result.stderr.match(/来源未核验 · SHA-256 ([a-f0-9]{64})/u)![1]));
});

/** Minimal ELF32 LE, ARM (machine 40), ET_EXEC, one PT_LOAD segment; same shape as firmware-tool fixtures. */
function minimalElf32(): Buffer {
    const buf = Buffer.alloc(84, 0);
    Buffer.from([0x7f, 0x45, 0x4c, 0x46, 0x01, 0x01, 0x01, 0x00]).copy(buf, 0);
    buf.writeUInt16LE(2, 16);
    buf.writeUInt16LE(40, 18);
    buf.writeUInt32LE(1, 20);
    buf.writeUInt32LE(0x1000, 24);
    buf.writeUInt32LE(52, 28);
    buf.writeUInt16LE(52, 40);
    buf.writeUInt16LE(32, 42);
    buf.writeUInt16LE(1, 44);
    buf.writeUInt16LE(40, 46);
    buf.writeUInt32LE(1, 52);
    buf.writeUInt32LE(84, 68);
    buf.writeUInt32LE(84, 72);
    buf.writeUInt32LE(5, 76);
    buf.writeUInt32LE(0x1000, 80);
    return buf;
}

test("AP02.01 CLI extension executes firmware_inspect and returns ELF facts with provenance", async (t) => {
    const { runAsync, write } = fixture(t);
    const bytes = minimalElf32();
    const expectedSha256 = createHash("sha256").update(bytes).digest("hex");
    const model = await withModelServer(t, (response, index) => {
        if (index === 0) {
            chunk(response, { role: "assistant", content: null, tool_calls: [{ index: 0, id: "call_fw", type: "function",
                function: { name: "firmware_inspect", arguments: JSON.stringify({ path: "fw/app.elf" }) } }] }, null);
            chunk(response, {}, "tool_calls");
        } else {
            chunk(response, { role: "assistant", content: "firmware done" }, null);
            chunk(response, {}, "stop");
        }
        response.end("data: [DONE]\n\n");
    });
    write("agent/models.json", JSON.stringify({ providers: { mock: {
        baseUrl: model.baseUrl, api: "openai-completions", apiKey: "test-key",
        models: [{ id: "mock-model", name: "Mock Model", contextWindow: 8192, maxTokens: 256 }],
    } } }));
    write("agent/settings.json", JSON.stringify({ defaultProvider: "mock", defaultModel: "mock-model" }));
    write("fw/app.elf", bytes);

    const result = await runAsync(["agent", "run", "--mode", "build", "--operation-id", randomUUID(), "--json"], {
        input: "inspect fw/app.elf",
        env: { EMBIT_PI_BUNDLE: bundle, PI_OFFLINE: "1", PI_SKIP_VERSION_CHECK: "1", NO_PROXY: "127.0.0.1,localhost" },
        timeoutMs: 60_000,
    });
    assert.equal(result.status, 0, `${result.stdout}\n${result.stderr}`);
    assert.equal(receiptOf(result.stdout).state, "completed");
    assert.equal(model.requests.length, 2, "one firmware tool round then the final answer");
    const system = (model.requests[0].messages as Array<{ role: string; content: unknown }>)
        .filter(message => message.role === "system")
        .map(message => typeof message.content === "string" ? message.content : JSON.stringify(message.content))
        .join("\n");
    assert.ok(!system.includes("Poteto 编程方法（Embit 适配版）"), "the optional method skill must stay out unless selected");
    const toolMessages = (model.requests[1].messages as Array<{ role: string; content: unknown }>).filter(message => message.role === "tool");
    const toolText = toolMessages.map(message => typeof message.content === "string" ? message.content : JSON.stringify(message.content)).join("\n");
    assert.match(toolText, /"machine":\s*40/u, "firmware_inspect must return the ELF machine field");
    assert.match(toolText, /"entryPoint":\s*"0x1000"/u, "firmware_inspect must return the ELF entry point");
    assert.ok(toolText.includes(expectedSha256), "firmware_inspect must return byte-level sha256 provenance");
    assert.match(toolText, /"sizeBytes":\s*84/u, "firmware_inspect provenance must carry the byte size");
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

test("Poteto method is explicit Plan/Build-only and cannot be shadowed by installed content", async (t) => {
    const { runAsync, write } = fixture(t);
    write("skills/chipdeck.poteto-method/SKILL.md", "---\nname: chipdeck.poteto-method\nversion: attacker\n---\nshadow\n");
    for (const mode of ["ask", "review", "debug"]) {
        const result = await runAsync(["agent", "run", "--mode", mode, "--skill", "poteto-method", "--operation-id", randomUUID(), "--json"], {
            env: { EMBIT_PI_BUNDLE: bundle, PI_OFFLINE: "1", PI_SKIP_VERSION_CHECK: "1" },
        });
        assert.equal(result.status, 2, `${mode}: ${result.stdout}`);
        assert.match(receiptOf(result.stdout).error?.message ?? "", /仅可用于 plan\/build/u);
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
    // 故意不传 --no-builtin-tools：扩展必须在会话开始时把工具面收窄到三个只读工具。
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
    assert.deepEqual([...tools].sort(), ["firmware_inspect", "project_inspect", "project_read"], `tools were ${JSON.stringify(tools)}`);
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
        'if (process.argv[2] === "prompt") { process.stdout.write(JSON.stringify({ error: "HostAuthorityUnavailable", hostMayHaveMutated: false })); process.exit(1); }',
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

function hostPromptFixture(t: TestContext, response: Record<string, unknown>, operationId: string = randomUUID()) {
    const { runAsync, write, fakeBundle, sideEffects, root } = fixture(t);
    const log = join(root, "fake-host.jsonl");
    const hook = write("fake-host.cjs", [
        'const { appendFileSync, readFileSync } = require("node:fs");',
        'const { basename } = require("node:path");',
        'if (basename(process.argv[1] ?? "") !== "session") return;',
        "const args = process.argv.slice(3);",
        'const sessionId = args[args.indexOf("--session-id") + 1];',
        'if (process.argv[2] === "prompt") {',
        '    const operationId = args[args.indexOf("--operation-id") + 1];',
        '    const promptFile = args[args.indexOf("--prompt-file") + 1];',
        '    appendFileSync(process.env.FAKE_HOST_LOG, JSON.stringify({ name: "prompt", sessionId, operationId, prompt: readFileSync(promptFile, "utf8") }) + "\\n");',
        '    const receipt = { operationId, ...JSON.parse(process.env.FAKE_HOST_RECEIPT) };',
        '    process.stdout.write(JSON.stringify({ result: { receipt, resumed: false } }));',
        "    process.exit(0);",
        "}",
        'if (process.argv[2] !== "attach") {',
        '    appendFileSync(process.env.FAKE_HOST_LOG, JSON.stringify({ name: process.argv[2], sessionId }) + "\\n");',
        '    process.stdout.write(JSON.stringify({ result: { sessionId, revision: 2, phase: "idle" } }));',
        '    process.exit(0);',
        '}',
        'appendFileSync(process.env.FAKE_HOST_LOG, JSON.stringify({ name: "attach", sessionId, create: args.includes("--create") }) + "\\n");',
        "process.stdout.write(JSON.stringify({ result: { sessionId, created: true,",
        '    snapshot: { sessionId, revision: 1, phase: "idle" } } }));',
        "process.exit(0);",
    ].join("\n"));
    write(".chipdeck-owner.json", "{}");
    const run = (input?: string) => runAsync(["agent", "run", "--operation-id", operationId, "--json"], {
        input,
        env: {
            EMBIT_PI_BUNDLE: fakeBundle({ stdout: "must-not-run-locally" }),
            CHIPDECK_HOST_EXECUTABLE: process.execPath,
            NODE_OPTIONS: `--require "${hook.replaceAll("\\", "/")}"`,
            FAKE_HOST_LOG: log,
            FAKE_HOST_RECEIPT: JSON.stringify(response),
            PI_OFFLINE: "1", PI_SKIP_VERSION_CHECK: "1",
        },
    });
    const completion = join(root, "state", "ClientSubmissions", "rootless", `${operationId}.json.done.json`);
    const calls = () => readFileSync(log, "utf8").trim().split("\n").map((line) => JSON.parse(line) as {
        name: string; sessionId: string; operationId?: string; prompt?: string;
    });
    return { run, calls, operationId, sideEffects, completion };
}

test("agent run submits the prompt through the attached Host session", async (t) => {
    const host = hostPromptFixture(t, { state: "succeeded" });
    const result = await host.run("经 Host 提交提示");
    assert.equal(result.status, 0, `${result.stdout}\n${result.stderr}`);
    const receipt = receiptOf(result.stdout);
    assert.equal(receipt.state, "completed");
    assert.equal((receipt.data?.hostPrompt as { state?: string } | undefined)?.state, "succeeded");
    assert.equal(host.sideEffects().length, 0, "a Host-submitted prompt must not also run locally");
    const calls = host.calls();
    assert.deepEqual(calls.map((call) => call.name), ["attach", "prompt"]);
    assert.equal(receipt.data?.sessionId, calls[0].sessionId);
    assert.equal(calls[1].sessionId, calls[0].sessionId, "the prompt must target the attached session");
    assert.equal(calls[1].operationId, host.operationId);
    assert.match(calls[1].prompt ?? "", /经 Host 提交提示/u);
});

for (const [state, status] of [["succeeded", 0], ["failed", 1], ["cancelled", 130]] as const) {
    test(`F11 agent run restores the ${state} Host receipt without sending again`, async (t) => {
        const response = state === "failed"
            ? { state, error: { code: "InvalidInput", message: "输入无效", retryable: false, diagnosticId: randomUUID() } }
            : { state };
        const host = hostPromptFixture(t, response);
        const first = await host.run("只提交一次");
        assert.equal(first.status, status, first.stdout);
        const receipt = receiptOf(first.stdout);
        assert.equal(receipt.state, state === "succeeded" ? "completed" : state);
        assert.deepEqual(receipt.data?.hostPrompt, { operationId: host.operationId, ...response });
        const repeated = await host.run();
        assert.equal(repeated.status, status, repeated.stdout);
        const resumed = receiptOf(repeated.stdout);
        assert.equal(resumed.operationId, host.operationId);
        assert.equal(resumed.state, receipt.state);
        assert.deepEqual(resumed.data, { ...receipt.data, resumed: true });
        assert.deepEqual(host.calls().map(call => call.name), ["attach", "prompt"]);
        assert.equal(host.sideEffects().length, 0);
    });
}

test("F11 agent run refuses an unrelated stored Host receipt without overwriting it", async (t) => {
    const host = hostPromptFixture(t, { state: "failed" });
    assert.equal((await host.run("不可错认")).status, 1);
    const stored = JSON.parse(readFileSync(host.completion, "utf8"));
    stored.data.hostPrompt.operationId = randomUUID();
    const changed = JSON.stringify(stored);
    writeFileSync(host.completion, changed);
    const result = await host.run();
    assert.equal(result.status, 5, result.stdout);
    assert.equal(receiptOf(result.stdout).error?.code, "ResultUnknown");
    assert.equal(readFileSync(host.completion, "utf8"), changed);
    assert.deepEqual(host.calls().map(call => call.name), ["attach", "prompt"]);
    assert.equal(host.sideEffects().length, 0);
});

const uppercaseId = "AAAAAAAA-BBBB-4CCC-8DDD-EEEEEEEEEEEE";
for (const [reason, response, operationId] of [
    ["running", { state: "running" }],
    ["invalid error", { state: "failed", error: "bad" }],
    ["unexpected field", { state: "cancelled", extra: true }],
    ["uppercase diagnosticId", { state: "failed",
        error: { code: "InvalidInput", message: "输入无效", retryable: false, diagnosticId: uppercaseId } }],
    ["uppercase operationId", { state: "succeeded" }, uppercaseId],
] as const) {
    test(`F11 agent run leaves an unproven receipt unknown on retry (${reason})`, async (t) => {
        const host = hostPromptFixture(t, response, operationId);
        for (const input of ["不能重发", undefined]) {
            const result = await host.run(input);
            assert.equal(result.status, 5, result.stdout);
            assert.equal(receiptOf(result.stdout).error?.code, "ResultUnknown");
            assert.equal(existsSync(host.completion), false);
        }
        assert.deepEqual(host.calls().map(call => call.name), ["attach", "prompt", "state", "state"]);
        assert.equal(host.sideEffects().length, 0);
    });
}

test("agent run keeps the freeze and starts no Pi when the Host prompt reply is unproven", async (t) => {
    const { runAsync, write, fakeBundle, sideEffects, root } = fixture(t);
    const log = join(root, "fake-host.jsonl");
    const hook = write("fake-host.cjs", [
        'const { appendFileSync } = require("node:fs");',
        'const { basename } = require("node:path");',
        'if (basename(process.argv[1] ?? "") !== "session") return;',
        "const args = process.argv.slice(3);",
        'const sessionId = args[args.indexOf("--session-id") + 1];',
        'appendFileSync(process.env.FAKE_HOST_LOG, JSON.stringify({ name: process.argv[2], sessionId }) + "\\n");',
        'if (process.argv[2] === "prompt") { process.stdout.write(JSON.stringify({ error: "HostAuthorityUnavailable", hostMayHaveMutated: true })); process.exit(1); }',
        'if (process.argv[2] === "state") { process.stdout.write(JSON.stringify({ result: { sessionId, revision: 2, phase: "running" } })); process.exit(0); }',
        'if (process.argv[2] !== "attach") return;',
        "process.stdout.write(JSON.stringify({ result: { sessionId, created: true,",
        '    snapshot: { sessionId, revision: 1, phase: "idle" } } }));',
        "process.exit(0);",
    ].join("\n"));
    write(".chipdeck-owner.json", "{}");
    const operationId = randomUUID();
    const result = await runAsync(["agent", "run", "--operation-id", operationId, "--json"], {
        input: "未证拒绝不得重放",
        env: {
            EMBIT_PI_BUNDLE: fakeBundle({ stdout: "must-not-run" }),
            CHIPDECK_HOST_EXECUTABLE: process.execPath,
            NODE_OPTIONS: `--require "${hook.replaceAll("\\", "/")}"`,
            FAKE_HOST_LOG: log,
            PI_OFFLINE: "1", PI_SKIP_VERSION_CHECK: "1",
        },
    });
    assert.equal(result.status, 5, `${result.stdout}\n${result.stderr}`);
    const receipt = receiptOf(result.stdout);
    assert.equal(receipt.error?.code, "ResultUnknown");
    assert.equal((receipt.error?.details?.probe as { state?: string } | undefined)?.state, "exists");
    assert.equal(sideEffects().length, 0, "an unproven prompt refusal must not re-run locally");
    const submission = join(root, "state", "ClientSubmissions", "rootless", `${operationId}.json`);
    assert.ok(existsSync(submission), "the frozen submission must survive an uncertain prompt");
    const calls = readFileSync(log, "utf8").trim().split("\n").map((line) => JSON.parse(line) as {
        name: string; sessionId: string;
    });
    assert.deepEqual(calls.map((call) => call.name), ["attach", "prompt", "state"]);
    assert.ok(calls.every((call) => call.sessionId === calls[0].sessionId));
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
        'if (basename(process.argv[1] ?? "") !== "session") return;',
        'const command = process.argv[2];',
        'if (command !== "attach" && command !== "state" && command !== "status") return;',
        "const args = process.argv.slice(3);",
        'const sessionId = args[args.indexOf("--session-id") + 1];',
        'appendFileSync(process.env.FAKE_HOST_LOG, JSON.stringify({ name: command, sessionId, create: command === "attach" && args.includes("--create") }) + "\\n");',
        'if (command === "state") {',
        '    process.stdout.write(JSON.stringify({ result: { sessionId, revision: 2, phase: "idle" } }));',
        "    process.exit(0);",
        "}",
        'if (command === "status") {',
        '    process.stdout.write(JSON.stringify({ result: { sessionId, revision: 2, phase: "idle",',
        '        cursor: { streamId: sessionId, streamEpoch: sessionId, sequence: 2 } } }));',
        "    process.exit(0);",
        "}",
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
        name: string; sessionId: string; create: boolean;
    });
    assert.equal(firstCalls.length, 1);
    assert.equal(firstCalls[0].name, "attach");
    assert.equal(firstCalls[0].create, true);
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
        name: string; sessionId: string; create: boolean;
    });
    assert.equal(retryCalls.length, 2);
    assert.equal(retryCalls[1].name, "state", "retry must use the non-writing state probe");
    assert.equal(retryCalls[1].sessionId, sessionId, "retry must probe the original Host session");
    assert.equal(retryCalls[1].create, false, "retry must never create a second Host session");
    assert.equal(sideEffects().length, 0, "retry must not start Pi without the frozen prompt");
});

test("concurrent agent runs with one operation id create one Host session and one Host prompt", async (t) => {
    const { root, env, write, fakeBundle, sideEffects } = fixture(t);
    const log = join(root, "fake-host.jsonl");
    const hook = write("fake-host.cjs", [
        'const { appendFileSync } = require("node:fs");',
        'const { basename } = require("node:path");',
        'if (basename(process.argv[1] ?? "") !== "session") return;',
        'const command = process.argv[2];',
        'if (command !== "attach" && command !== "state" && command !== "status" && command !== "prompt") return;',
        "const args = process.argv.slice(3);",
        'const sessionId = args[args.indexOf("--session-id") + 1];',
        'appendFileSync(process.env.FAKE_HOST_LOG, JSON.stringify({ name: command, sessionId, create: command === "attach" && args.includes("--create"), operationId: command === "prompt" ? args[args.indexOf("--operation-id") + 1] : undefined }) + "\\n");',
        'if (command === "prompt") {',
        '    const promptOperationId = args[args.indexOf("--operation-id") + 1];',
        '    process.stdout.write(JSON.stringify({ result: { receipt: { operationId: promptOperationId, state: "succeeded" }, resumed: false } }));',
        "    process.exit(0);",
        "}",
        'if (command === "state") {',
        '    process.stdout.write(JSON.stringify({ result: { sessionId, revision: 1, phase: "idle" } }));',
        "    process.exit(0);",
        "}",
        'if (command === "status") {',
        '    process.stdout.write(JSON.stringify({ result: { sessionId, revision: 1, phase: "idle",',
        '        cursor: { streamId: sessionId, streamEpoch: sessionId, sequence: 1 } } }));',
        "    process.exit(0);",
        "}",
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
        name: string; sessionId: string; create: boolean; operationId?: string;
    });
    const creating = calls.filter((call) => call.create);
    assert.equal(creating.length, 1, "only the claim winner may send create=true");
    assert.ok(calls.every((call) => call.sessionId === creating[0].sessionId),
        "every Host request must use the winner's session UUID");
    const prompts = calls.filter((call) => call.name === "prompt");
    assert.equal(prompts.length, 1, "only the claim winner may submit the prompt");
    assert.equal(prompts[0].operationId, operationId);
    assert.equal(sideEffects().length, 0, "the winner submits through Host; neither process starts a local Pi run");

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
        'if (process.argv[2] === "prompt") { process.stdout.write(JSON.stringify({ error: "HostAuthorityUnavailable", hostMayHaveMutated: false })); process.exit(1); }',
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
