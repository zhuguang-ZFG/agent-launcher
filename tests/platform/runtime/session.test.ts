// F09 真实 Pi SDK 回合：本地 OpenAI 兼容接收器，文本→工具→工具结果→最终文本与取消。

import assert from "node:assert/strict";
import { existsSync, mkdirSync, mkdtempSync, readdirSync, realpathSync, rmSync, writeFileSync } from "node:fs";
import { createServer } from "node:http";
import type { IncomingMessage, Server, ServerResponse } from "node:http";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test, { after } from "node:test";
import { ContractError } from "../../../packages/contracts/src/index.ts";
import type { SessionEventInput } from "../../../packages/workspace-service/src/events.ts";

const workspaceRoot = mkdtempSync(join(realpathSync.native(tmpdir()), "AgentLauncher-tests-session-"));
const isolated = {
    home: join(workspaceRoot, "env", "home"),
    appData: join(workspaceRoot, "env", "appdata"),
    localAppData: join(workspaceRoot, "env", "localappdata"),
    agentDir: join(workspaceRoot, "env", "pi-agent"),
};
for (const directory of Object.values(isolated)) mkdirSync(directory, { recursive: true });
const previousEnv = {
    HOME: process.env.HOME,
    USERPROFILE: process.env.USERPROFILE,
    APPDATA: process.env.APPDATA,
    LOCALAPPDATA: process.env.LOCALAPPDATA,
    PI_CODING_AGENT_DIR: process.env.PI_CODING_AGENT_DIR,
};
process.env.HOME = isolated.home;
process.env.USERPROFILE = isolated.home;
process.env.APPDATA = isolated.appData;
process.env.LOCALAPPDATA = isolated.localAppData;
process.env.PI_CODING_AGENT_DIR = isolated.agentDir;

after(() => {
    for (const [name, value] of Object.entries(previousEnv)) {
        if (value === undefined) delete process.env[name];
        else process.env[name] = value;
    }
    rmSync(workspaceRoot, { recursive: true, force: true });
});

const { createWorkbenchSession } = await import("../../../packages/agent-runtime/src/main.ts");
const { createWorkbenchResourceLoader } = await import("../../../packages/agent-runtime/src/resources.ts");
const { loadPiSdk } = await import("../../../packages/agent-runtime/src/sdk.ts");
type PiSdk = Awaited<ReturnType<typeof loadPiSdk>>;
type WorkbenchSession = Awaited<ReturnType<typeof createWorkbenchSession>>;

const systemPrompt = "You are a read-only workbench assistant. Use project.read and project.inspect only.";

interface CapturedRequest {
    url: string;
    raw: string;
    body: Record<string, any>;
}

interface CapturedRun {
    requests: CapturedRequest[];
    urls: string[];
    session: WorkbenchSession;
    loader: ReturnType<typeof createWorkbenchResourceLoader>;
    projectRoot: string;
    agentDir: string;
}

interface ModelRuntimeLike {
    getModel(provider: string, id: string): unknown;
}

function writeProject(projectRoot: string): void {
    mkdirSync(projectRoot);
    writeFileSync(join(projectRoot, "hello.txt"), "hello world\n");
}

function readBody(request: IncomingMessage): Promise<string> {
    return new Promise((resolve, reject) => {
        let raw = "";
        request.setEncoding("utf8");
        request.on("data", chunk => {
            raw += chunk;
        });
        request.on("end", () => resolve(raw));
        request.on("error", reject);
    });
}

function listen(server: Server): Promise<number> {
    return new Promise((resolve, reject) => {
        server.once("error", reject);
        server.listen(0, "127.0.0.1", () => {
            const address = server.address();
            if (address === null || typeof address === "string") {
                reject(new Error("the model receiver did not bind a TCP port"));
                return;
            }
            resolve(address.port);
        });
    });
}

function closeServer(server: Server): Promise<void> {
    server.closeAllConnections();
    return new Promise((resolve, reject) => {
        server.close(error => (error === undefined ? resolve() : reject(error)));
    });
}

function sse(res: ServerResponse, payload: unknown): void {
    res.write(`data: ${JSON.stringify(payload)}\n\n`);
}

const chunkBase = { id: "chatcmpl-chipdeck", object: "chat.completion.chunk", created: 1, model: "test-model" };

function toolCallResponse(res: ServerResponse, toolName: string, toolCallId: string, argumentsJson: string): void {
    res.writeHead(200, { "content-type": "text/event-stream", "cache-control": "no-cache" });
    sse(res, {
        ...chunkBase,
        choices: [{
            index: 0,
            delta: {
                role: "assistant",
                tool_calls: [{ index: 0, id: toolCallId, type: "function", function: { name: toolName, arguments: argumentsJson } }],
            },
            finish_reason: null,
        }],
    });
    sse(res, {
        ...chunkBase,
        choices: [{ index: 0, delta: { tool_calls: [{ index: 0, function: { arguments: "" } }] }, finish_reason: "tool_calls" }],
    });
    res.write("data: [DONE]\n\n");
    res.end();
}

function textResponse(res: ServerResponse, text: string): void {
    res.writeHead(200, { "content-type": "text/event-stream", "cache-control": "no-cache" });
    sse(res, { ...chunkBase, choices: [{ index: 0, delta: { role: "assistant", content: text }, finish_reason: null }] });
    sse(res, { ...chunkBase, choices: [{ index: 0, delta: { content: "" }, finish_reason: "stop" }] });
    res.write("data: [DONE]\n\n");
    res.end();
}

async function createRuntime(agentDir: string, port: number): Promise<{ sdk: PiSdk; modelRuntime: ModelRuntimeLike; model: unknown }> {
    writeFileSync(join(agentDir, "models.json"), JSON.stringify({
        providers: {
            local: {
                baseUrl: `http://127.0.0.1:${port}/v1`,
                api: "openai-completions",
                apiKey: "chipdeck-test-key",
                models: [{ id: "test-model", name: "ChipDeck Test Model", reasoning: false, contextWindow: 8192, maxTokens: 1024 }],
            },
        },
    }));
    const sdk = await loadPiSdk();
    const modelRuntime = await sdk.ModelRuntime.create({
        authPath: join(agentDir, "auth.json"),
        modelsPath: join(agentDir, "models.json"),
        refreshOnCreate: false,
    }) as ModelRuntimeLike;
    const model = modelRuntime.getModel("local", "test-model");
    assert.ok(model, "the custom provider model must be resolvable");
    return { sdk, modelRuntime, model };
}

async function startRun(port: number, name: string): Promise<CapturedRun> {
    const caseRoot = mkdtempSync(join(workspaceRoot, `${name}-`));
    const projectRoot = join(caseRoot, "project");
    const agentDir = join(caseRoot, "agent");
    mkdirSync(agentDir);
    writeProject(projectRoot);
    const { modelRuntime, model } = await createRuntime(agentDir, port);
    const loader = createWorkbenchResourceLoader({ systemPromptSections: [{ id: "workbench", text: systemPrompt }] });
    const session = await createWorkbenchSession({
        projectRoot,
        agentDir,
        modelRuntime,
        model,
        resourceLoader: loader,
        sessionDirectory: join(agentDir, "sessions"),
    });
    return { requests: [], urls: [], session, loader, projectRoot, agentDir };
}

interface ModelToolSourceShape {
    kind: "model";
    sourceModelOperationId: string;
    parentPromptOperationId: string;
}

interface MappedToolStart {
    kind: "tool-start";
    operationId: string;
    payload: { toolCallId: string; status: string; source: ModelToolSourceShape };
}

interface MappedToolResult {
    kind: "tool-result";
    operationId: string;
    payload: { toolCallId: string; source: ModelToolSourceShape; receipt: { state: string; operationId: string } };
}

interface MappedSettled {
    kind: "settled";
    operationId: string;
    payload: { receipt: { state: string; operationId: string } };
}

interface MappedText {
    kind: "text";
    payload: { text: string };
}

function eventsOfKind(events: SessionEventInput[], kind: SessionEventInput["kind"]): SessionEventInput[] {
    return events.filter(event => event.kind === kind);
}

function withTimeout<T>(promise: Promise<T>, milliseconds: number, label: string): Promise<T> {
    return new Promise((resolve, reject) => {
        const timer = setTimeout(() => reject(new Error(`${label} timed out`)), milliseconds);
        promise.then(
            value => {
                clearTimeout(timer);
                resolve(value);
            },
            error => {
                clearTimeout(timer);
                reject(error);
            },
        );
    });
}

test("real Pi turn: prompt -> tool call -> tool result -> final text", { timeout: 120_000 }, async (t) => {
    const requests: CapturedRequest[] = [];
    const server = createServer((request, response) => {
        void readBody(request).then(raw => {
            const body = JSON.parse(raw) as Record<string, any>;
            requests.push({ url: request.url ?? "", raw, body });
            if (requests.length === 1) {
                toolCallResponse(response, "project.read", "call_1", JSON.stringify({ path: "hello.txt" }));
            } else {
                textResponse(response, "final answer");
            }
        });
    });
    const port = await listen(server);
    t.after(() => closeServer(server));
    const run = await startRun(port, "turn");
    t.after(() => run.session.dispose());

    const events: SessionEventInput[] = [];
    let busyError: unknown;
    run.session.subscribe(event => {
        events.push(event);
        if (event.kind === "tool-start") {
            try {
                const unexpected = run.session.prompt("second prompt");
                void unexpected.catch(() => {});
            } catch (error) {
                busyError = error;
            }
        }
    });

    const finalText = await run.session.prompt("read hello.txt");
    assert.equal(finalText, "final answer");
    assert.equal(run.session.getLastAssistantText(), "final answer");
    assert.deepEqual(run.session.getActiveToolNames().sort(), ["project.inspect", "project.read"]);
    assert.equal(busyError instanceof ContractError, true);
    assert.equal((busyError as ContractError).code, "OperationConflict");

    assert.equal(requests.length, 2);
    assert.deepEqual(requests.map(request => request.url), ["/v1/chat/completions", "/v1/chat/completions"]);
    const declaredTools = requests[0].body.tools as Array<{ function?: { name?: string }; name?: string }>;
    const toolNames = declaredTools.map(tool => tool.function?.name ?? tool.name).sort();
    assert.deepEqual(toolNames, ["project.inspect", "project.read"]);
    const systemMessages = (requests[0].body.messages as Array<Record<string, any>>)
        .filter(message => message.role === "system");
    assert.equal(systemMessages.length, 1);
    assert.match(String(systemMessages[0].content), new RegExp(systemPrompt.replace(/[.*+?^${}()|[\]\\]/gu, "\\$&")));
    for (const builtin of ["bash", "edit", "write", "find", "grep", "ls", "read"]) {
        assert.equal(toolNames.includes(builtin), false, `built-in tool ${builtin} must not be declared`);
    }
    const secondToolMessages = (requests[1].body.messages as Array<Record<string, any>>)
        .filter(message => message.role === "tool");
    assert.equal(secondToolMessages.length, 1);
    assert.equal(secondToolMessages[0].tool_call_id, "call_1");
    assert.match(String(secondToolMessages[0].content), /hello world/u);
    assert.match(String(secondToolMessages[0].content), /call_1/u);

    const starts = eventsOfKind(events, "tool-start") as unknown as MappedToolStart[];
    const results = eventsOfKind(events, "tool-result") as unknown as MappedToolResult[];
    const settled = eventsOfKind(events, "settled") as unknown as MappedSettled[];
    const texts = eventsOfKind(events, "text") as unknown as MappedText[];
    assert.equal(starts.length, 1);
    assert.equal(results.length, 1);
    assert.equal(settled.length, 1);
    assert.equal(starts[0].payload.toolCallId, "call_1");
    assert.equal(results[0].payload.toolCallId, "call_1");
    assert.equal(starts[0].operationId, results[0].operationId);
    assert.notEqual(starts[0].operationId, starts[0].payload.source.sourceModelOperationId);
    assert.equal(starts[0].payload.source.sourceModelOperationId, results[0].payload.source.sourceModelOperationId);
    assert.equal(starts[0].payload.source.parentPromptOperationId, settled[0].operationId);
    assert.equal(results[0].payload.receipt.state, "succeeded");
    assert.equal(settled[0].payload.receipt.state, "succeeded");
    assert.equal(settled[0].payload.receipt.operationId, settled[0].operationId);
    assert.ok(texts.some(event => event.payload.text === "final answer"));

    const messages = run.session.getMessages();
    assert.ok(messages.some(message => message.role === "toolResult" && message.toolCallId === "call_1"));
    assert.ok(messages.some(message => message.role === "assistant"));

    const extensions = run.loader.getExtensions() as { extensions: unknown[]; errors: unknown[] };
    assert.equal(extensions.extensions.length, 0);
    assert.equal(extensions.errors.length, 0);
    assert.equal((run.loader.getSkills() as { skills: unknown[] }).skills.length, 0);
    assert.equal((run.loader.getPrompts() as { prompts: unknown[] }).prompts.length, 0);
    assert.equal((run.loader.getThemes() as { themes: unknown[] }).themes.length, 0);
    assert.equal((run.loader.getAgentsFiles() as { agentsFiles: unknown[] }).agentsFiles.length, 0);
    assert.equal(run.loader.getSystemPrompt(), systemPrompt);
    for (const discovered of ["extensions", "skills", "prompts", "themes"]) {
        assert.equal(existsSync(join(run.agentDir, discovered)), false, `${discovered} must not be discovered`);
    }
    assert.equal(existsSync(join(run.projectRoot, ".pi")), false);
    assert.equal(existsSync(join(run.agentDir, "AGENTS.md")), false);
    assert.deepEqual(readdirSync(run.projectRoot), ["hello.txt"]);
});

test("real Pi cancel stops the next model request and settles cancelled", { timeout: 120_000 }, async (t) => {
    const requests: CapturedRequest[] = [];
    let secondSeenResolve: (() => void) | undefined;
    const secondSeen = new Promise<void>(resolve => {
        secondSeenResolve = resolve;
    });
    const server = createServer((request, response) => {
        void readBody(request).then(raw => {
            const body = JSON.parse(raw) as Record<string, any>;
            requests.push({ url: request.url ?? "", raw, body });
            if (requests.length === 1) {
                toolCallResponse(response, "project.read", "call_cancel", JSON.stringify({ path: "hello.txt" }));
                return;
            }
            if (requests.length === 2) {
                // 保留响应，等待取消；取消后连接应关闭且不再出现第三次请求。
                secondSeenResolve?.();
                return;
            }
            textResponse(response, "late answer");
        });
    });
    const port = await listen(server);
    t.after(() => closeServer(server));
    const run = await startRun(port, "cancel");
    t.after(() => run.session.dispose());

    const events: SessionEventInput[] = [];
    run.session.subscribe(event => events.push(event));
    const promptPromise = run.session.prompt("read hello.txt");
    promptPromise.catch(() => {});
    await withTimeout(secondSeen, 60_000, "second model request");
    assert.equal(requests.length, 2);

    await withTimeout(run.session.cancel(), 30_000, "session cancel");
    await promptPromise.catch(() => undefined);
    await new Promise(resolve => setTimeout(resolve, 500));
    assert.equal(requests.length, 2, "cancellation must not start another model request");

    const settled = eventsOfKind(events, "settled") as unknown as MappedSettled[];
    assert.equal(settled.length, 1);
    assert.equal(settled[0].payload.receipt.state, "cancelled");
    run.session.dispose();
});
