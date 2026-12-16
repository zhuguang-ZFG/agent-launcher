// F11 轮 B/C：单次 UTF-8 输入边界、文本与 typed JSON 区别、冻结提交/响应丢失恢复、零重放与零副作用计数；
// 持久 accepted 任务、独立取消通道（真实 SIGINT）、等待超时保留 operationId。断管用“已冻结但无权威终态”的提交复现。

import assert from "node:assert/strict";
import test from "node:test";
import { spawn, spawnSync } from "node:child_process";
import { createHash } from "node:crypto";
import { existsSync, readFileSync, writeFileSync } from "node:fs";
import { createServer } from "node:http";
import { join } from "node:path";
import { fixture, repository } from "./harness.ts";
import { sharedExtensionPath } from "./runtime-assets.ts";
import { piEnv } from "../../../apps/cli/src/backends/pi.mjs";
import { killProcessTree, waitForExit } from "../../../apps/cli/src/task-store.mjs";

const piArgs = ["--print", "--stdin-raw", "--no-builtin-tools", "--no-extensions", "--no-skills",
    "--no-prompt-templates", "--no-context-files", "--no-mcp", "--extension", sharedExtensionPath()];

function receiptOf(stdout: string) {
    return JSON.parse(stdout) as { error?: { code: string; message: string }; state?: string; operationId?: string; data?: Record<string, unknown> };
}

function dataOf(stdout: string): Record<string, unknown> {
    return receiptOf(stdout).data ?? {};
}

test("explicit workspace cannot fall back to local model configuration or task records", t => {
    const { run } = fixture(t);
    const id = "e8acc43a-9fcc-4b64-b56c-850fd6edbf8b";
    for (const args of [["models", "--action", "list"], ["task.status", "--operation", id], ["cancel", "--operation", id]]) {
        const result = run(["command", ...args, "--workspace", id, "--json"]);
        assert.notEqual(result.status, 0);
        const receipt = receiptOf(result.stdout);
        assert.equal(receipt.error?.code, "CapabilityUnavailable", result.stderr);
        assert.match(receipt.error!.message, /--workspace/u);
        assert.equal(receipt.data, undefined);
    }
});

function sleep(milliseconds: number) {
    Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, milliseconds);
}

function waitForStatus(query: () => { status: number; stdout: string }, states: string[], timeoutMs = 20_000) {
    const deadline = Date.now() + timeoutMs;
    for (;;) {
        const result = query();
        if (result.status === 0) {
            const receipt = JSON.parse(result.stdout) as { state: string };
            if (states.includes(receipt.state)) return receipt;
        }
        if (Date.now() >= deadline) assert.fail(`operation did not reach ${states.join("/")}: ${result.stdout}`);
        sleep(100);
    }
}

test("AP25.02 prompt input rejects BOM, invalid UTF-8, oversize, empty and missing files without running", (t) => {
    const { root, run, fakeBundle, sideEffects } = fixture(t);
    const bundle = fakeBundle();
    const agent = ["agent", "run", "--json"];

    const bom = join(root, "bom.txt");
    writeFileSync(bom, "\uFEFF提示");
    const bomResult = run([...agent, "--input-file", bom], { env: { EMBIT_PI_BUNDLE: bundle } });
    assert.equal(bomResult.status, 2);
    assert.match(receiptOf(bomResult.stdout).error!.message, /BOM/);

    const illegal = join(root, "illegal.txt");
    writeFileSync(illegal, Buffer.from([0xc3, 0x28, 0x0a]));
    const illegalResult = run([...agent, "--input-file", illegal], { env: { EMBIT_PI_BUNDLE: bundle } });
    assert.equal(illegalResult.status, 2);
    assert.match(receiptOf(illegalResult.stdout).error!.message, /UTF-8/);

    const oversize = join(root, "oversize.txt");
    writeFileSync(oversize, Buffer.alloc(1024 * 1024 + 1, 0x61));
    const oversizeResult = run([...agent, "--input-file", oversize], { env: { EMBIT_PI_BUNDLE: bundle } });
    assert.equal(oversizeResult.status, 2);
    assert.match(receiptOf(oversizeResult.stdout).error!.message, /1048576/);

    const empty = run(agent, { input: "", env: { EMBIT_PI_BUNDLE: bundle } });
    assert.equal(empty.status, 2);
    assert.match(receiptOf(empty.stdout).error!.message, /提示为空/);

    const blank = join(root, "blank.txt");
    writeFileSync(blank, "  \r\n\t");
    const blankResult = run([...agent, "--input-file", blank], { env: { EMBIT_PI_BUNDLE: bundle } });
    assert.equal(blankResult.status, 2);
    assert.match(receiptOf(blankResult.stdout).error!.message, /提示为空/);

    const missing = run([...agent, "--input-file", join(root, "absent.txt")], { env: { EMBIT_PI_BUNDLE: bundle } });
    assert.equal(missing.status, 2);
    assert.match(receiptOf(missing.stdout).error!.message, /不可读/);

    const missingValue = run(["agent", "run", "--input-file"], { env: { EMBIT_PI_BUNDLE: bundle } });
    assert.equal(missingValue.status, 2);
    assert.match(missingValue.stderr, /缺少值/);

    assert.deepEqual(sideEffects(), [], "no Pi run may start for rejected input");
});

test("AP25.02 agent run treats input files as text while command input files stay typed JSON", (t) => {
    const { root, run, fakeBundle, sideEffects } = fixture(t);
    const bundle = fakeBundle();
    const typed = join(root, "typed.json");
    writeFileSync(typed, JSON.stringify({ schemaVersion: 1, requestType: "SystemBuildRequest", request: {} }));

    const text = run(["agent", "run", "--input-file", typed, "--json"], { env: { EMBIT_PI_BUNDLE: bundle } });
    assert.equal(text.status, 0);
    const effects = sideEffects();
    assert.equal(effects.length, 1);
    assert.deepEqual(effects[0].argv, piArgs);
    assert.equal(effects[0].stdin, JSON.stringify({ schemaVersion: 1, requestType: "SystemBuildRequest", request: {} }));

    const plain = join(root, "plain.txt");
    writeFileSync(plain, "不是 JSON 的正文");
    const typedPath = run(["command", "model.manage", "--action", "draft", "--input-file", plain, "--preview", "--json"]);
    assert.equal(typedPath.status, 2);
    assert.match(receiptOf(typedPath.stdout).error!.message, /不是合法 UTF-8 JSON/);
});

test("AP25.02 prompts larger than the Windows argv limit travel through stdin", (t) => {
    const { run, fakeBundle, sideEffects, write } = fixture(t);
    const prompt = "长提示".repeat(20_000);
    const file = write("long-prompt.txt", prompt);

    const result = run(["agent", "run", "--input-file", file, "--json"], { env: { EMBIT_PI_BUNDLE: fakeBundle() } });
    assert.equal(result.status, 0, result.stdout);
    assert.equal(receiptOf(result.stdout).state, "completed");
    const effects = sideEffects();
    assert.equal(effects.length, 1);
    assert.deepEqual(effects[0].argv, piArgs, "the prompt must not travel through argv");
    assert.equal(effects[0].stdin, prompt);
});

test("AP25.02 leading whitespace and the final newline reach Pi without trimming", (t) => {
    const { run, fakeBundle, sideEffects } = fixture(t);
    const prompt = "  /literal-command\nthis must stay a user message\n";

    const result = run(["agent", "run", "--json"], { input: prompt, env: { EMBIT_PI_BUNDLE: fakeBundle() } });
    assert.equal(result.status, 0, result.stdout);
    assert.equal(sideEffects().length, 1);
    assert.deepEqual(sideEffects()[0].argv, piArgs);
    assert.equal(sideEffects()[0].stdin, prompt);
});

test("AP25.02 the pinned Pi runtime preserves raw prompt bytes and its default trimming", async (t) => {
    const { root, runAsync, write, env } = fixture(t);
    const requests: Array<{ path: string; body: string }> = [];
    const server = createServer((request, response) => {
        let body = "";
        request.setEncoding("utf8");
        request.on("data", (chunk: string) => { body += chunk; });
        request.on("end", () => {
            requests.push({ path: request.url ?? "", body });
            response.writeHead(200, { "content-type": "text/event-stream", "cache-control": "no-cache" });
            const chunks = [
                { id: "probe", object: "chat.completion.chunk", created: 1, model: "mock-model",
                    choices: [{ index: 0, delta: { role: "assistant", content: "ok" }, finish_reason: null }] },
                { id: "probe", object: "chat.completion.chunk", created: 1, model: "mock-model",
                    choices: [{ index: 0, delta: {}, finish_reason: "stop" }], usage: { prompt_tokens: 1, completion_tokens: 1, total_tokens: 2 } },
            ];
            for (const chunk of chunks) response.write(`data: ${JSON.stringify(chunk)}\n\n`);
            response.end("data: [DONE]\n\n");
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
    write("agent/models.json", JSON.stringify({ providers: { mock: {
        baseUrl: `http://127.0.0.1:${address.port}/v1`, api: "openai-completions", apiKey: "test-key",
        models: [{ id: "mock-model", name: "Mock Model", contextWindow: 8192, maxTokens: 256 }],
    } } }));
    write("agent/settings.json", JSON.stringify({ defaultProvider: "mock", defaultModel: "mock-model" }));
    const bundle = join(repository, "vendor", "pi", "packages", "coding-agent", "dist", "bundle", "cli.js");
    const childEnv = { ...env, EMBIT_PI_BUNDLE: bundle, PI_OFFLINE: "1", PI_SKIP_VERSION_CHECK: "1",
        NO_PROXY: "127.0.0.1,localhost" };
    const prompt = "  /literal-command\r\n中文必须保持原样\n";
    function promptAt(index: number) {
        assert.match(requests[index].path, /\/v1\/chat\/completions$/);
        const body = JSON.parse(requests[index].body) as {
            messages: Array<{ role: string; content: string | Array<{ type: string; text: string }> }>;
        };
        const users = body.messages.filter((message) => message.role === "user");
        assert.equal(users.length, 1, "the model request must carry exactly one user prompt");
        const content = users[0].content;
        if (typeof content === "string") return content;
        assert.ok(content.every((block) => block.type === "text"));
        return content.map((block) => block.text).join("");
    }

    // The same pinned bundle must still trim ordinary Pi stdin without the opt-in flag.
    const directEnv = piEnv(childEnv);
    delete directEnv.NODE_TEST_CONTEXT;
    const direct = spawn(process.execPath, [bundle, "--print", "--no-session", "--no-tools",
        "--provider", "mock", "--model", "mock-model"], {
        cwd: root, env: directEnv, stdio: ["pipe", "pipe", "pipe"], timeout: 30_000, killSignal: "SIGKILL", windowsHide: true,
    });
    let directStderr = "";
    direct.stdout.resume();
    direct.stderr.setEncoding("utf8").on("data", (chunk: string) => { directStderr += chunk; });
    const directExit = new Promise<number | null>((resolve, reject) => {
        direct.once("error", reject);
        direct.once("close", (code) => resolve(code));
    });
    direct.stdin.on("error", () => { /* process close settles failed input */ });
    direct.stdin.end(prompt, "utf8");
    assert.equal(await directExit, 0, directStderr);
    assert.equal(requests.length, 1);
    assert.deepEqual(Buffer.from(promptAt(0)), Buffer.from(prompt.trim()));

    const operationId = "7eec06a2-41c6-4652-985b-4dfebedee362";
    const result = await runAsync(["agent", "run", "--operation-id", operationId, "--json"], { input: prompt, env: childEnv });
    assert.equal(result.status, 0, `${result.stdout}\n${result.stderr}`);
    assert.equal(receiptOf(result.stdout).state, "completed");
    assert.equal(dataOf(result.stdout).promptDigest, `sha256:${createHash("sha256").update(prompt).digest("hex")}`);
    assert.equal(requests.length, 2, "each invocation must issue one model request");
    assert.deepEqual(Buffer.from(promptAt(1)), Buffer.from(prompt));
});

test("AP25.02 async fixture timeout cancels its own durable task before cleanup", async (t) => {
    const { runAsync, run, fakeBundle, sideEffects, env } = fixture(t);
    const operationId = "f3b93b5d-feb2-43f0-bb8d-95c67351dd75";
    const startLog = env.FAKE_PI_SIDE_EFFECT!;
    await assert.rejects(runAsync(["agent", "run", "--operation-id", operationId, "--json"], {
        input: "bounded fixture timeout",
        startup: { timeoutMs: 20_000, ready: () => existsSync(startLog) && readFileSync(startLog, "utf8").endsWith("\n") },
        timeoutMs: 2_000,
        env: { EMBIT_PI_BUNDLE: fakeBundle({ sleepMs: 30_000 }) },
    }), /timed out after 2000ms/);
    const effects = sideEffects();
    assert.equal(effects.length, 1, "the running Pi fixture must have started before timeout");
    assert.equal(await waitForExit(effects[0].pid, 5_000), true, "the isolated Pi process must exit on cleanup");
    const status = run(["agent", "status", "--operation", operationId, "--json"]);
    assert.equal(status.status, 0);
    assert.equal(receiptOf(status.stdout).state, "cancelled");
});

test("AP25.02 stdin prompts are read once, detach persists accepted, and invalid operation ids never start a run", (t) => {
    const { run, fakeBundle, sideEffects, write } = fixture(t);

    const stdinRun = run(["agent", "run", "--json"], { input: "来自标准输入的提示", env: { EMBIT_PI_BUNDLE: fakeBundle() } });
    assert.equal(stdinRun.status, 0);
    assert.deepEqual(sideEffects()[0].argv, piArgs);
    assert.equal(sideEffects()[0].stdin, "来自标准输入的提示");

    const detachId = "3f2a7c58-6b1d-4e90-8a7c-5d4b3e2f1a09";
    const detachPrompt = write("detach-prompt.txt", "后台提示");
    const detach = run(["agent", "run", "--detach", "--input-file", detachPrompt, "--operation-id", detachId, "--json"],
        { env: { EMBIT_PI_BUNDLE: fakeBundle({ sleepMs: 1_500 }) } });
    assert.equal(detach.status, 0);
    assert.ok(["accepted", "running", "completed"].includes(receiptOf(detach.stdout).state!),
        `detach returns only after durable accepted: ${detach.stdout}`);
    try {
        const final = waitForStatus(() => run(["agent", "status", "--operation", detachId, "--json"]), ["completed"]);
        assert.equal(final.state, "completed");
    } finally {
        run(["agent", "cancel", "--operation", detachId, "--json"]);
    }
    assert.equal(sideEffects().length, 2, "detach must run Pi exactly once");

    const badId = run(["agent", "run", "--operation-id", "not-a-uuid", "--json"], { input: "提示", env: { EMBIT_PI_BUNDLE: fakeBundle() } });
    assert.equal(badId.status, 2);
    assert.match(receiptOf(badId.stdout).error!.message, /UUID/);

    assert.equal(sideEffects().length, 2, "refused runs must not spawn Pi");
});

test("AP02.05 frozen agent runs replay the original receipt and never re-run unknown operations", (t) => {
    const { root, run, fakeBundle, sideEffects } = fixture(t);
    const prompt = join(root, "prompt.txt");
    writeFileSync(prompt, "分析 UART 波特率配置");
    const operationId = "9f1c6b32-2c86-4a61-9a45-1d0e5f7a8bcd";
    const firstArgs = ["agent", "run", "--input-file", prompt, "--operation-id", operationId, "--json"];
    const recoveryArgs = ["agent", "run", "--operation-id", operationId, "--json"];

    const lost = run(firstArgs, { env: { EMBIT_PI_BUNDLE: fakeBundle({ exit: 7 }) } });
    assert.equal(lost.status, 1);
    assert.equal(sideEffects().length, 1);

    const recovered = run(recoveryArgs, { env: { EMBIT_PI_BUNDLE: fakeBundle() } });
    assert.equal(recovered.status, 1);
    assert.equal(receiptOf(recovered.stdout).error!.code, "OperationFailed");
    assert.equal(sideEffects().length, 1, "an authoritative failure must not be replayed");

    const conflictPrompt = join(root, "other.txt");
    writeFileSync(conflictPrompt, "另一份输入");
    const conflict = run(["agent", "run", "--input-file", conflictPrompt, "--operation-id", operationId, "--json"],
        { env: { EMBIT_PI_BUNDLE: fakeBundle() } });
    assert.equal(conflict.status, 2);
    assert.match(receiptOf(conflict.stdout).error!.message, /恢复不接受新的 --input-file/);
    assert.equal(sideEffects().length, 1);

    const completedId = "0b7d2f14-5c3a-4e8b-9f61-2a4d8c6e1f93";
    const completedArgs = ["agent", "run", "--input-file", prompt, "--operation-id", completedId, "--json"];
    const first = run(completedArgs, { env: { EMBIT_PI_BUNDLE: fakeBundle() } });
    assert.equal(first.status, 0);
    assert.equal(receiptOf(first.stdout).state, "completed");
    assert.equal(dataOf(first.stdout).resumed, false);
    const originalDigest = dataOf(first.stdout).promptDigest;

    // 修改输入文件后用原 ID 恢复：不读取新内容，原摘要与回执不变，副作用仍只有一次。
    writeFileSync(prompt, "已被修改的输入");
    const replay = run(["agent", "run", "--operation-id", completedId, "--json"], { env: { EMBIT_PI_BUNDLE: fakeBundle() } });
    assert.equal(replay.status, 0);
    assert.equal(dataOf(replay.stdout).resumed, true);
    assert.equal(dataOf(replay.stdout).promptDigest, originalDigest);
    assert.equal(sideEffects().length, 2, "a completed operation replays its receipt without a second run");
});

test("AP25.02 invalid worker identities never confirm tree termination", () => {
    for (const pid of [0, -1, Number.NaN, 1.5]) assert.equal(killProcessTree(pid), false);
});

test("AP25.02 cancel uses an independent channel, stops the process tree once, and replays 130", async (t) => {
    const { run, fakeBundle, sideEffects, write } = fixture(t);
    const prompt = write("cancel-prompt.txt", "取消正在运行的操作");
    const operationId = "5d9e2f31-7a4c-4b8d-9e6f-1c2a3b4d5e6f";
    const started = run(["agent", "run", "--detach", "--input-file", prompt, "--operation-id", operationId, "--json"],
        { env: { EMBIT_PI_BUNDLE: fakeBundle({ sleepMs: 20_000 }) } });
    assert.equal(started.status, 0);
    try {
        const running = waitForStatus(() => run(["agent", "status", "--operation", operationId, "--json"]), ["running"]);
        assert.equal(running.state, "running");
        const deadline = Date.now() + 10_000;
        while (sideEffects().length === 0 && Date.now() < deadline) sleep(50);
        assert.equal(sideEffects().length, 1, "the agent must have started before cancellation");

        const cancelled = run(["agent", "cancel", "--operation", operationId,
            "--operation-id", "8a7b6c5d-4e3f-4a2b-9c1d-0e9f8a7b6c5d", "--json"],
            process.platform === "win32" ? { env: { PATH: "", Path: "" } } : {});
        assert.equal(cancelled.status, 130, cancelled.stdout + cancelled.stderr);
        assert.equal(receiptOf(cancelled.stdout).state, "cancelled");
        assert.equal(dataOf(cancelled.stdout).cancelOutcome, "cancelled");
        assert.equal(await waitForExit(sideEffects()[0].pid, 5_000), true, "the agent child must have exited");

        const again = run(["agent", "cancel", "--operation", operationId,
            "--operation-id", "1a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d", "--json"]);
        assert.equal(again.status, 130);
        assert.equal(receiptOf(again.stdout).state, "cancelled");

        const viaCommand = run(["command", "task.cancel", "--operation", operationId, "--json"]);
        assert.equal(viaCommand.status, 130);
        assert.equal(receiptOf(viaCommand.stdout).state, "cancelled");

        const status = run(["command", "task.status", "--operation", operationId, "--json"]);
        assert.equal(status.status, 0);
        assert.equal(receiptOf(status.stdout).state, "cancelled");
        assert.equal(sideEffects().length, 1, "cancellation must not re-run the agent");
    } finally {
        run(["agent", "cancel", "--operation", operationId, "--json"]);
    }
});

test("AP25.02 a real SIGINT during follow cancels through the durable record and exits 130", (t) => {
    const { root, env, run, fakeBundle, sideEffects, write } = fixture(t);
    const prompt = write("interrupt-prompt.txt", "中断时取消正在运行的操作");
    const operationId = "4e8f1a27-9b3c-4d5e-8f60-7a1b2c3d4e5f";
    const argv = ["agent", "run", "--input-file", prompt, "--operation-id", operationId, "--json"];
    const mainUrl = new URL("../../../apps/cli/src/main.mjs", import.meta.url).href;
    const storeUrl = new URL("../../../apps/cli/src/task-store.mjs", import.meta.url).href;
    // 真实终端 Ctrl+C 在一个进程内送达：子进程跟随同一操作，运行中对自己发出 SIGINT，
    // 由 CLI 自己的取消通道终止进程树并返回 130，而不是被系统默认动作杀掉。
    const child = write("interrupt-child.mjs", [
        `import { main } from ${JSON.stringify(mainUrl)};`,
        `import { readTaskRecord } from ${JSON.stringify(storeUrl)};`,
        `const root = process.env.EMBIT_CLI_STATE_DIR;`,
        `const operationId = process.env.EMBIT_TEST_OPERATION;`,
        `const running = main(JSON.parse(process.env.EMBIT_TEST_ARGV));`,
        `// 等待条件来自另一个进程（工作进程）写入的持久记录，假时钟无法推进，因此按状态轮询而非猜时长。`,
        `const slice = (ms) => { const { promise, resolve } = Promise.withResolvers(); setTimeout(resolve, ms); return promise; };`,
        `let state;`,
        `for (let index = 0; index < 800; index++) {`,
        `    state = readTaskRecord(root, operationId)?.state;`,
        `    if (state === "running") break;`,
        `    await slice(25);`,
        `}`,
        `if (state !== "running") { console.error("child: never reached running: " + state); process.exit(9); }`,
        `process.emit("SIGINT");`,
        `process.exit(await running);`,
    ].join("\n"));

    const childEnv: Record<string, string | undefined> = { ...env, EMBIT_PI_BUNDLE: fakeBundle({ sleepMs: 30_000 }),
        EMBIT_TEST_OPERATION: operationId, EMBIT_TEST_ARGV: JSON.stringify(argv) };
    delete childEnv.NODE_TEST_CONTEXT;
    const started = spawnSync(process.execPath, [child], {
        cwd: root, env: childEnv, encoding: "utf8", timeout: 60_000, maxBuffer: 4 * 1024 * 1024, windowsHide: true,
    });
    try {
        assert.equal(started.error, undefined, started.error?.message);
        assert.equal(started.status, 130, `${started.stdout}\n${started.stderr}`);
        assert.match(started.stderr ?? "", /收到中断：取消操作/);

        const status = run(["agent", "status", "--operation", operationId, "--json"]);
        assert.equal(status.status, 0);
        assert.equal(receiptOf(status.stdout).state, "cancelled");
        assert.equal(sideEffects().length, 1, "interrupt cancels the started run instead of replaying it");
    } finally {
        run(["agent", "cancel", "--operation", operationId, "--json"]);
    }
});

test("AP25.02 cancel refuses to kill a reused pid and reports unknown instead", (t) => {
    const { run, write } = fixture(t);
    const operationId = "6f2b8d41-3c7e-4a90-b1d2-5e8f7a6c4b39";
    const sleeper = spawn(process.execPath, ["-e", "setTimeout(() => {}, 30000)"], { stdio: "ignore", windowsHide: true });
    t.after(() => sleeper.kill());
    const alive = () => { try { process.kill(sleeper.pid!, 0); return true; } catch { return false; } };
    const deadline = Date.now() + 10_000;
    while (!alive() && Date.now() < deadline) sleep(25);
    assert.ok(alive(), "the unrelated process must be running before the cancel probe");

    // running 记录 + 复用到的无关 PID：启动时刻对不上，取消只能拒绝，不能 taskkill 别人的进程树。
    const timestamp = new Date().toISOString();
    write(`state/CliState/tasks/${operationId}.json`, JSON.stringify({
        schemaVersion: 1, operationId, state: "running", createdAt: timestamp, updatedAt: timestamp,
        startedAt: timestamp, finishedAt: null, workerPid: sleeper.pid, workerStartedAt: "2020-01-01T00:00:00.000Z",
        cancelRequestedAt: null, cancelOperationId: null, commandId: "agent.run", promptDigest: "sha256:0",
    }));

    const cancelled = run(["agent", "cancel", "--operation", operationId, "--json"]);
    assert.equal(cancelled.status, 5);
    assert.equal(receiptOf(cancelled.stdout).error!.code, "ResultUnknown");
    assert.match(receiptOf(cancelled.stdout).error!.message, /PID/);
    assert.ok(alive(), "a cancel must never terminate a process it cannot prove is its own worker");

    const status = run(["agent", "status", "--operation", operationId, "--json"]);
    assert.equal(receiptOf(status.stdout).state, "running", "an unproven cancel must leave the record authoritative");

    const viaCommand = run(["command", "task.cancel", "--operation", operationId, "--json"]);
    assert.equal(viaCommand.status, 5);
    assert.ok(alive());
});

test("AP25.02 wait timeout retains the operation id, then explicit cancel stops it once", (t) => {
    const { run, fakeBundle, sideEffects, write } = fixture(t);
    const prompt = write("timeout-prompt.txt", "超时后仍在后台运行");
    const operationId = "2c4e6a80-1b3d-4f57-9a92-8e7d6c5b4a39";
    const result = run(["agent", "run", "--input-file", prompt, "--operation-id", operationId,
        "--wait-timeout", "1", "--json"], { env: { EMBIT_PI_BUNDLE: fakeBundle({ sleepMs: 15_000 }) } });
    try {
        assert.equal(result.status, 5);
        const receipt = receiptOf(result.stdout);
        assert.equal(receipt.error!.code, "ResultUnknown");
        assert.equal(receipt.operationId, operationId);
        assert.match(result.stderr, /不取消|仍可能运行/);

        const status = run(["agent", "status", "--operation", operationId, "--json"]);
        assert.equal(status.status, 0);
        assert.ok(["accepted", "running"].includes(receiptOf(status.stdout).state!),
            "a timed-out follow must not cancel or settle the original operation");

        const cancelled = run(["agent", "cancel", "--operation", operationId, "--json"]);
        assert.equal(cancelled.status, 130);
        assert.equal(sideEffects().length, 1);
    } finally {
        run(["agent", "cancel", "--operation", operationId, "--json"]);
    }
});

test("AP25.02 status and cancel fail closed for unknown or invalid operation ids", (t) => {
    const { run } = fixture(t);
    const unknownId = "7b1d9f42-3e5a-4c6b-8d70-9f2e1a3c4b5d";

    const status = run(["agent", "status", "--operation", unknownId, "--json"]);
    assert.equal(status.status, 5);
    assert.equal(receiptOf(status.stdout).error!.code, "ResultUnknown");

    const invalid = run(["agent", "status", "--operation", "x", "--json"]);
    assert.equal(invalid.status, 2);
    assert.match(receiptOf(invalid.stdout).error!.message, /UUID/);

    const cancelUnknown = run(["agent", "cancel", "--operation", unknownId, "--json"]);
    assert.equal(cancelUnknown.status, 5);
    assert.equal(receiptOf(cancelUnknown.stdout).error!.code, "ResultUnknown");

    const taskStatus = run(["command", "task.status", "--operation", unknownId, "--json"]);
    assert.equal(taskStatus.status, 5);
    const taskCancel = run(["command", "task.cancel", "--operation", unknownId, "--json"]);
    assert.equal(taskCancel.status, 5);
});
