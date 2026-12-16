// F09 真实 Pi SDK 回合：本地 OpenAI 兼容接收器，文本→工具→工具结果→最终文本与取消。

import assert from "node:assert/strict";
import { createHash, createHmac, randomBytes, randomUUID } from "node:crypto";
import {
    existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, realpathSync, renameSync, rmSync, rmdirSync, symlinkSync, writeFileSync,
} from "node:fs";
import { createServer } from "node:http";
import { createServer as createPipeServer, type Socket } from "node:net";
import { DatabaseSync } from "node:sqlite";
import type { IncomingMessage, Server, ServerResponse } from "node:http";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import test, { after } from "node:test";
import type { TestContext } from "node:test";
import { ContractError, canonicalize, validateContract } from "../../../packages/contracts/src/index.ts";
import type {
    ContextSnapshot, DataRootIdentity, EgressPolicy, ModelRequestLink, RootOwnerBinding, Uuid,
} from "../../../packages/contracts/src/index.ts";
import type { EgressDecision } from "../../../packages/workspace-service/src/policies/egress.ts";
import { EgressPolicyEngine } from "../../../packages/workspace-service/src/policies/egress.ts";
import { bindRootControl, type BoundRootControl } from "../../../packages/workspace-service/src/lifecycle/root-drain.ts";
import type {
    RootChildStop, RootDrainIntent, RootWriterReady, RootWriterStop,
} from "../../../packages/workspace-service/src/lifecycle/root-drain.ts";
import type { PiToolDefinition } from "../../../packages/agent-runtime/src/sdk.ts";
import type { WorkbenchCompactionOptions } from "../../../packages/agent-runtime/src/pi-session.ts";
import type { WorkbenchToolPolicy } from "../../../packages/agent-runtime/src/main.ts";
import { modeDefinition } from "../../../packages/agent-runtime/src/modes.ts";
import { SessionEventStore } from "../../../packages/workspace-service/src/events.ts";
import type { SessionEventInput } from "../../../packages/workspace-service/src/events.ts";
import { deriveModelChildOperationId } from "../../../packages/workspace-service/src/runtime-events.ts";
import { SessionService } from "../../../packages/workspace-service/src/sessions.ts";
import { BudgetLedger } from "../../../packages/workspace-service/src/budgets/ledger.ts";
import { WorkspaceStore } from "../../../packages/workspace-service/src/store.ts";
import { ContentStore } from "../../../packages/workspace-service/src/content/store.ts";
import { capturePathIdentity, readCommittedManifest } from "../../../packages/workspace-service/src/backup/manifest.ts";
import { workspaceRootOperationLedger } from "../../../packages/workspace-service/src/lifecycle/operation-ledger.ts";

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

// Pi resolves its agent paths at module load; isolate HOME/PI_CODING_AGENT_DIR before importing it.
const {
    createModelBudgetGate, createModelEgressGate, createWorkbenchPromptRuntime, createWorkbenchSession,
    createWorkbenchWorkspace,
} = await import("../../../packages/agent-runtime/src/main.ts");
const { createWorkbenchResourceLoader } = await import("../../../packages/agent-runtime/src/resources.ts");
const { loadPiSdk } = await import("../../../packages/agent-runtime/src/sdk.ts");
type PiSdk = Awaited<ReturnType<typeof loadPiSdk>>;
type WorkbenchSession = Awaited<ReturnType<typeof createWorkbenchSession>>;

const systemPrompt = "You are a read-only workbench assistant. Use project_read and project_inspect only.";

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

interface ReportedUsage {
    input: number;
    output: number;
}

function reportUsage(res: ServerResponse, usage: ReportedUsage): void {
    sse(res, {
        ...chunkBase,
        choices: [],
        usage: {
            prompt_tokens: usage.input,
            completion_tokens: usage.output,
            total_tokens: usage.input + usage.output,
        },
    });
}

function toolCallResponse(
    res: ServerResponse, toolName: string, toolCallId: string, argumentsJson: string,
    usage: ReportedUsage = { input: 7, output: 2 }, terminal = true,
): void {
    twoToolCallResponse(res, [{ toolName, toolCallId, argumentsJson }], usage, terminal);
}

function twoToolCallResponse(
    res: ServerResponse,
    calls: Array<{ toolName: string; toolCallId: string; argumentsJson: string }>,
    usage: ReportedUsage = { input: 7, output: 2 }, terminal = true,
): void {
    res.writeHead(200, { "content-type": "text/event-stream", "cache-control": "no-cache" });
    sse(res, {
        ...chunkBase,
        choices: [{
            index: 0,
            delta: {
                role: "assistant",
                tool_calls: calls.map((call, index) => ({
                    index, id: call.toolCallId, type: "function",
                    function: { name: call.toolName, arguments: call.argumentsJson },
                })),
            },
            finish_reason: null,
        }],
    });
    sse(res, {
        ...chunkBase,
        choices: [{
            index: 0,
            delta: { tool_calls: calls.map((_call, index) => ({ index, function: { arguments: "" } })) },
            finish_reason: "tool_calls",
        }],
    });
    reportUsage(res, usage);
    if (terminal) res.write("data: [DONE]\n\n");
    res.end();
}

function textResponse(res: ServerResponse, text: string, usage: ReportedUsage = { input: 11, output: 3 }): void {
    res.writeHead(200, { "content-type": "text/event-stream", "cache-control": "no-cache" });
    sse(res, { ...chunkBase, choices: [{ index: 0, delta: { role: "assistant", content: text }, finish_reason: null }] });
    sse(res, { ...chunkBase, choices: [{ index: 0, delta: { content: "" }, finish_reason: "stop" }] });
    reportUsage(res, usage);
    res.write("data: [DONE]\n\n");
    res.end();
}

/** Minimal ELF32 LE, ARM, ET_EXEC, one PT_LOAD segment covering the whole file. */
function minimalElf32(): Buffer {
    const buf = Buffer.alloc(84, 0);
    // ident
    Buffer.from([0x7f, 0x45, 0x4c, 0x46, 0x01, 0x01, 0x01, 0x00]).copy(buf, 0);
    // type ET_EXEC=2, machine ARM=40
    buf.writeUInt16LE(2, 16);
    buf.writeUInt16LE(40, 18);
    // version
    buf.writeUInt32LE(1, 20);
    // entry
    buf.writeUInt32LE(0x1000, 24);
    // phoff
    buf.writeUInt32LE(52, 28);
    // shoff
    buf.writeUInt32LE(0, 32);
    // flags
    buf.writeUInt32LE(0, 36);
    // ehsize, phentsize, phnum, shentsize, shnum, shstrndx
    buf.writeUInt16LE(52, 40);
    buf.writeUInt16LE(32, 42);
    buf.writeUInt16LE(1, 44);
    buf.writeUInt16LE(40, 46);
    buf.writeUInt16LE(0, 48);
    buf.writeUInt16LE(0, 50);
    // program header (PT_LOAD)
    buf.writeUInt32LE(1, 52);      // type
    buf.writeUInt32LE(0, 56);      // offset
    buf.writeUInt32LE(0, 60);      // vaddr
    buf.writeUInt32LE(0, 64);      // paddr
    buf.writeUInt32LE(84, 68);     // filesz
    buf.writeUInt32LE(84, 72);     // memsz
    buf.writeUInt32LE(5, 76);      // flags PF_R|PF_X
    buf.writeUInt32LE(0x1000, 80); // align
    return buf;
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

async function startRun(
    port: number,
    name: string,
    transformModelRuntime?: (runtime: ModelRuntimeLike) => ModelRuntimeLike,
    toolPolicy?: WorkbenchToolPolicy,
    compaction?: WorkbenchCompactionOptions,
): Promise<CapturedRun> {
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
        modelRuntime: transformModelRuntime?.(modelRuntime) ?? modelRuntime,
        model,
        resourceLoader: loader,
        sessionDirectory: join(agentDir, "sessions"),
        ...(toolPolicy === undefined ? {} : { toolPolicy }),
        ...(compaction === undefined ? {} : { compaction }),
    });
    return { requests: [], urls: [], session, loader, projectRoot, agentDir };
}

async function startWorkspaceRun(
    port: number, name: string, customTools?: PiToolDefinition[], compaction?: WorkbenchCompactionOptions,
) {
    const caseRoot = mkdtempSync(join(workspaceRoot, `${name}-`));
    const projectRoot = join(caseRoot, "project");
    const agentDir = join(caseRoot, "agent");
    mkdirSync(agentDir);
    writeProject(projectRoot);
    const { modelRuntime, model } = await createRuntime(agentDir, port);
    const loader = createWorkbenchResourceLoader({
        systemPromptSections: [{ id: "workbench", text: systemPrompt }],
    });
    const destination = { providerId: "local", endpointIdentity: `http://127.0.0.1:${port}/v1` };
    const policy: EgressPolicy = {
        id: randomUUID(),
        revision: 1,
        projectId: randomUUID(),
        mode: "allowed-destinations",
        destinations: [{ ...destination, purposes: ["chat"] }],
        allowedSourceScopes: ["project:test"],
        permissionEpoch: 1,
    };
    const decisions: EgressDecision[] = [];
    const egress = createModelEgressGate({
        engine: new EgressPolicyEngine(policy, [], [destination]),
        destination,
        sourceScopes: ["project:test"],
        persist: decision => decisions.push(decision),
    });
    const owner: RootOwnerBinding = {
        rootId: randomUUID(),
        restoreGeneration: randomUUID(),
        ownerId: randomUUID(),
        ownerEpoch: randomUUID(),
        userSid: "S-1-5-21-9-9-9-1001",
        hostAuthorityId: randomUUID(),
        authorityEpoch: randomUUID(),
        rootClaimId: randomUUID(),
    };
    const store = SessionEventStore.create(join(agentDir, "workspace.sqlite"), {
        rootId: owner.rootId,
        restoreGeneration: owner.restoreGeneration,
    });
    const control: BoundRootControl = {
        owner,
        workspaceClaimId: randomUUID(),
        dispatch: async () => { throw new ContractError("HostAuthorityUnavailable"); },
        resolveCredential: async () => { throw new ContractError("CredentialExpired", "fixture credential unavailable"); },
        dispose: () => {},
    };
    const budgetLedger = new BudgetLedger({
        directory: join(agentDir, "budget"),
        limitTokens: 1_000_000,
        pricingVersion: "pricing-test",
    });
    const budget = createModelBudgetGate({ ledger: budgetLedger, reservedOutput: 100, safetyMargin: 10 });
    const created = await createWorkbenchWorkspace({
        projectRoot,
        agentDir,
        modelRuntime,
        model,
        resourceLoader: loader,
        sessionDirectory: join(agentDir, "sessions"),
        egress,
        budget,
        store,
        control,
        ...(customTools === undefined ? {} : { customTools }),
        ...(compaction === undefined ? {} : { compaction }),
    });
    return { caseRoot, projectRoot, agentDir, created, store, budgetLedger, decisions };
}

/**
 * Expose the tool-call list only on the second `result()` read. The request bridge reads first;
 * Pi's agent loop reads second and therefore attempts a call the bridge never admitted.
 */
function hideToolCallsFromFirstResult(runtime: ModelRuntimeLike): ModelRuntimeLike {
    return new Proxy(runtime, {
        get(target, property, receiver) {
            if (property !== "stream" && property !== "streamSimple") return Reflect.get(target, property, receiver);
            const stream = Reflect.get(target, property, target) as (...args: unknown[]) => unknown;
            return (...args: unknown[]) => {
                const actual = stream.apply(target, args);
                if (actual === null || typeof actual !== "object") return actual;
                let reads = 0;
                return new Proxy(actual, {
                    get(streamTarget, streamProperty, streamReceiver) {
                        if (streamProperty === "result") {
                            const result = Reflect.get(streamTarget, streamProperty, streamTarget) as (...args: unknown[]) => unknown;
                            return async (...resultArgs: unknown[]) => {
                                const message = await result.apply(streamTarget, resultArgs) as Record<string, unknown>;
                                reads++;
                                if (reads > 1) return message;
                                const content = Array.isArray(message.content) ? message.content : [];
                                return {
                                    ...message,
                                    content: content.filter(block =>
                                        block === null || typeof block !== "object" || Reflect.get(block, "type") !== "toolCall"),
                                    stopReason: "stop",
                                };
                            };
                        }
                        const value = Reflect.get(streamTarget, streamProperty, streamReceiver);
                        return typeof value === "function" ? value.bind(streamTarget) : value;
                    },
                });
            };
        },
    });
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
    payload: { toolCallId: string; source: ModelToolSourceShape; receipt: { state: string; operationId: string; error?: { code: string } } };
}

interface MappedSettled {
    kind: "settled";
    operationId: string;
    payload: { receipt: { state: string; operationId: string; error?: { code: string } } };
}

interface MappedText {
    kind: "text";
    payload: { text: string };
}

function eventsOfKind(events: SessionEventInput[], kind: SessionEventInput["kind"]): SessionEventInput[] {
    return events.filter(event => event.kind === kind);
}

interface StoredModelRequest {
    link: ModelRequestLink;
    settlement: { state: string } | null;
}

function storedModelRequests(directory: string): StoredModelRequest[] {
    return readdirSync(directory)
        .filter(name => name.endsWith(".model-request.json"))
        .map(name => {
            const raw: unknown = JSON.parse(readFileSync(join(directory, name), "utf8"));
            if (raw === null || typeof raw !== "object") throw new Error("invalid model request record");
            const link = validateContract("ModelRequestLink", Reflect.get(raw, "link"));
            const settlementRaw = Reflect.get(raw, "settlement");
            if (settlementRaw === null) return { link, settlement: null };
            if (typeof settlementRaw !== "object") throw new Error("invalid model request settlement");
            const state = Reflect.get(settlementRaw, "state");
            if (typeof state !== "string") throw new Error("invalid model request settlement state");
            return { link, settlement: { state } };
        })
        .sort((left, right) => left.link.requestOrdinal - right.link.requestOrdinal);
}

function storedSnapshot(directory: string, ref: { id: string }): ContextSnapshot {
    const raw: unknown = JSON.parse(readFileSync(join(directory, `${ref.id}.context.json`), "utf8"));
    return validateContract("ContextSnapshot", raw);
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

test("host credential store projects only the bound provider credential", async () => {
    const { createHostCredentialStore } = await import("../../../packages/agent-runtime/src/main.ts");
    let calls = 0;
    const store = createHostCredentialStore({
        providerId: "provider-chat",
        credentialId: randomUUID(),
        resolve: async () => { calls += 1; return "secret-1"; },
    });
    assert.deepEqual(await store.read("provider-chat"), { type: "api_key", key: "secret-1" });
    assert.equal(await store.read("other-provider"), undefined);
    assert.equal(calls, 1, "other providers must not trigger resolution");
    assert.deepEqual(await store.list(), [{ providerId: "provider-chat", type: "api_key" }]);
    assert.equal(calls, 1, "listing must not resolve the secret");
    await assert.rejects(store.modify("provider-chat", async () => undefined), /read-only/u);
    await assert.rejects(store.delete("provider-chat"), /read-only/u);

    const missing = createHostCredentialStore({
        providerId: "provider-chat",
        credentialId: randomUUID(),
        resolve: async () => { throw new ContractError("CredentialExpired", "not found"); },
    });
    await assert.rejects(missing.read("provider-chat"),
        (error: unknown) => error instanceof ContractError && error.code === "CredentialExpired");
});

class TestFrameReader {
    #buffer: Buffer = Buffer.alloc(0);
    readonly #iterator: AsyncIterator<unknown>;
    constructor(socket: Socket) { this.#iterator = socket[Symbol.asyncIterator](); }
    async frame(): Promise<Buffer> {
        await this.#fill(4);
        const length = this.#buffer.readUInt32LE(0);
        await this.#fill(4 + length);
        const frame = this.#buffer.subarray(4, 4 + length);
        this.#buffer = this.#buffer.subarray(4 + length);
        return Buffer.from(frame);
    }
    async #fill(count: number): Promise<void> {
        while (this.#buffer.length < count) {
            const next = await this.#iterator.next();
            if (next.done) throw new Error("pipe closed");
            this.#buffer = Buffer.concat([this.#buffer, next.value as Buffer]);
        }
    }
}

function writePipeFrame(socket: Socket, bytes: Buffer): void {
    const header = Buffer.alloc(4);
    header.writeUInt32LE(bytes.length);
    socket.write(Buffer.concat([header, bytes]));
}

test("bound root control resolves the pinned credential over the pipe", async (t) => {
    const key = randomBytes(32);
    const claimId = randomUUID();
    const credentialId = randomUUID();
    const owner: RootOwnerBinding = {
        rootId: randomUUID(), restoreGeneration: randomUUID(), ownerId: randomUUID(), ownerEpoch: randomUUID(),
        userSid: "S-1-5-21-1-1-1-1001", hostAuthorityId: randomUUID(), authorityEpoch: randomUUID(), rootClaimId: randomUUID(),
    };
    let mode: "valid" | "revoked" | "mismatch" = "valid";
    const seen: Record<string, unknown>[] = [];
    const endpoint = `ChipDeck-Root-Test-${randomUUID()}`;
    const pipePath = `\\\\.\\pipe\\${endpoint}`;
    const server = createPipeServer((socket) => {
        void (async () => {
            const reader = new TestFrameReader(socket);
            const challenge = await reader.frame();
            const proof = createHmac("sha256", key).update(challenge).digest();
            const proofHeader = Buffer.alloc(4);
            proofHeader.writeUInt32LE(proof.length);
            socket.write(Buffer.concat([proofHeader, proof]));
            const request = JSON.parse((await reader.frame()).toString("utf8")) as Record<string, unknown>;
            seen.push(request);
            const base = { protocolVersion: 1, nonce: request.nonce, operationId: request.operationId };
            const response = mode === "revoked"
                ? { ...base, result: null, error: "CredentialExpired" }
                : mode === "mismatch"
                    ? { ...base, result: { credentialId: randomUUID(), providerId: "provider-chat", bindingRevision: 1, secretVersion: 1, secret: "pipe-secret" }, error: null }
                    : { ...base, result: { credentialId, providerId: "provider-chat", bindingRevision: 1, secretVersion: 3, secret: "pipe-secret" }, error: null };
            writePipeFrame(socket, Buffer.from(canonicalize(response)));
        })().catch(() => socket.destroy());
    });
    await new Promise<void>((resolveListen, reject) => {
        server.once("error", reject);
        server.listen(pipePath, () => resolveListen());
    });
    t.after(() => server.close());
    const control = bindRootControl({ name: "root.attach", endpoint, launchKey: key.toString("hex"), workspaceClaimId: claimId }, owner, claimId);
    t.after(() => control.dispose());

    assert.equal(await control.resolveCredential(credentialId, "provider-chat", 1), "pipe-secret");
    assert.equal(seen[0]?.name, "credential.resolve");
    assert.equal(seen[0]?.credentialId, credentialId);
    assert.equal(seen[0]?.providerId, "provider-chat");
    assert.equal(seen[0]?.bindingRevision, 1);
    assert.notEqual(seen[0]?.operationId, credentialId, "operation id must stay independent of the credential id");

    mode = "revoked";
    await assert.rejects(
        control.resolveCredential(credentialId, "provider-chat", 1),
        (error: unknown) => error instanceof ContractError && error.code === "CredentialExpired");

    mode = "mismatch";
    await assert.rejects(
        control.resolveCredential(credentialId, "provider-chat", 1),
        (error: unknown) => error instanceof ContractError && error.code === "OwnerIdentityMismatch");
});

test("real Pi turn: prompt -> tool call -> tool result -> final text", { timeout: 120_000 }, async (t) => {
    const requests: CapturedRequest[] = [];
    const server = createServer((request, response) => {
        void readBody(request).then(raw => {
            const body = JSON.parse(raw) as Record<string, any>;
            requests.push({ url: request.url ?? "", raw, body });
            if (requests.length === 1) {
                toolCallResponse(response, "project_read", "call_1", JSON.stringify({ path: "hello.txt" }));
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

    const parentOperationId = randomUUID();
    const attemptId = randomUUID();
    const finalText = await run.session.prompt("read hello.txt", {
        attemptId,
        operationId: parentOperationId,
        admissionEpoch: 11,
    });
    assert.equal(finalText, "final answer");
    assert.equal(run.session.getLastAssistantText(), "final answer");
    assert.deepEqual(run.session.getActiveToolNames().sort(), ["firmware_inspect", "project_inspect", "project_read"]);
    assert.equal(busyError instanceof ContractError, true);
    assert.equal((busyError as ContractError).code, "OperationConflict");

    assert.equal(requests.length, 2);
    assert.deepEqual(requests.map(request => request.url), ["/v1/chat/completions", "/v1/chat/completions"]);
    const declaredTools = requests[0].body.tools as Array<{ function?: { name?: string }; name?: string }>;
    const toolNames = declaredTools.map(tool => tool.function?.name ?? tool.name).sort();
    assert.deepEqual(toolNames, ["firmware_inspect", "project_inspect", "project_read"]);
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
    assert.equal(settled[0].operationId, parentOperationId);
    assert.ok(texts.some(event => event.payload.text === "final answer"));

    // F09 6a：两次模型发送各自先落盘一个子操作，同父、序号递增、摘要不同且均结清。
    const modelRequests = storedModelRequests(join(run.agentDir, "sessions"));
    assert.equal(modelRequests.length, 2);
    assert.deepEqual(modelRequests.map(record => record.link.requestOrdinal), [1, 2]);
    assert.deepEqual(modelRequests.map(record => record.link.parentPromptOperationId), [parentOperationId, parentOperationId]);
    assert.deepEqual(modelRequests.map(record => record.link.attemptId), [attemptId, attemptId]);
    assert.deepEqual(modelRequests.map(record => record.link.admissionEpoch), [11, 11]);
    assert.equal(modelRequests[1].link.previousModelOperationId, modelRequests[0].link.operationId);
    assert.notEqual(modelRequests[0].link.requestDigest, modelRequests[1].link.requestDigest);
    assert.deepEqual(modelRequests.map(record => record.settlement?.state), ["settled", "settled"]);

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

test("F09 tool bodies require the admitted final model response", { timeout: 120_000 }, async (t) => {
    const requests: CapturedRequest[] = [];
    const server = createServer((request, response) => {
        void readBody(request).then(raw => {
            requests.push({ url: request.url ?? "", raw, body: JSON.parse(raw) as Record<string, any> });
            if (requests.length === 1) {
                toolCallResponse(response, "project_read", "call_unadmitted", JSON.stringify({ path: "hello.txt" }));
            } else {
                textResponse(response, "the rejected call was reported");
            }
        });
    });
    const port = await listen(server);
    t.after(() => closeServer(server));
    const run = await startRun(port, "tool-admission", hideToolCallsFromFirstResult);
    t.after(() => run.session.dispose());

    const events: SessionEventInput[] = [];
    run.session.subscribe(event => events.push(event));
    const text = await run.session.prompt("read hello.txt", {
        attemptId: randomUUID(),
        operationId: randomUUID(),
    });
    assert.equal(text, "the rejected call was reported");
    assert.equal(requests.length, 2, "the paired tool error must allow the next model request");

    const starts = eventsOfKind(events, "tool-start") as unknown as MappedToolStart[];
    const results = eventsOfKind(events, "tool-result") as unknown as MappedToolResult[];
    assert.equal(starts.length, 1);
    assert.equal(starts[0].payload.toolCallId, "call_unadmitted");
    assert.equal(results.length, 1);
    assert.equal(results[0].payload.receipt.state, "failed");
    assert.equal(results[0].payload.receipt.error?.code, "ToolFailed");
    const toolMessage = run.session.getMessages().find(message => message.role === "toolResult");
    assert.ok(toolMessage);
    assert.equal(toolMessage?.toolCallId, "call_unadmitted");
    assert.doesNotMatch(JSON.stringify(toolMessage?.content), /hello world/u,
        "a tool call missing from the admitted final response must not read project content");
});

test("F09 tool policy registers only the granted mode tools", { timeout: 120_000 }, async (t) => {
    const server = createServer((_request, response) => {
        response.statusCode = 500;
        response.end("no model request is expected");
    });
    const port = await listen(server);
    t.after(() => closeServer(server));
    const definition = modeDefinition("ask");
    assert.ok(definition);
    const policy: WorkbenchToolPolicy = {
        selection: {
            workMode: "ask",
            executionPolicy: "suggest",
            environment: { kind: "single", target: { kind: "local" } },
            definitionRef: definition.definitionRef,
        },
        grants: { toolIds: ["project.inspect"] },
    };
    const run = await startRun(port, "tool-policy", undefined, policy);
    t.after(() => run.session.dispose());
    assert.deepEqual(run.session.getActiveToolNames(), ["project_inspect"],
        "the granted intersection must exclude project.read before Pi starts");

    await assert.rejects(
        startRun(port, "tool-policy-empty", undefined, { ...policy, grants: { toolIds: ["shell"] } }),
        (error: unknown) => error instanceof ContractError && error.code === "PermissionDenied",
    );
});

test("F09 stale mode binding blocks undispatched tools and the next model request", { timeout: 120_000 }, async (t) => {
    const requests: CapturedRequest[] = [];
    let currentRevision = 1;
    const server = createServer((request, response) => {
        void readBody(request).then(raw => {
            requests.push({ url: request.url ?? "", raw, body: JSON.parse(raw) as Record<string, any> });
            if (requests.length === 1) {
                // The binding becomes stale while the first model response is in flight.
                currentRevision = 2;
                toolCallResponse(response, "project_read", "call_stale", JSON.stringify({ path: "hello.txt" }));
            } else {
                textResponse(response, "must not be requested");
            }
        });
    });
    const port = await listen(server);
    t.after(() => closeServer(server));
    const run = await startRun(port, "stale-mode");
    t.after(() => run.session.dispose());
    assert.equal(typeof run.session.setModeGuard, "function");

    const bindingRef = { id: randomUUID(), version: "1", digest: "a".repeat(64) };
    run.session.setModeGuard?.(binding => {
        if (binding.revision !== currentRevision || binding.bindingRef.id !== bindingRef.id ||
            binding.bindingRef.version !== bindingRef.version || binding.bindingRef.digest !== bindingRef.digest) {
            throw new ContractError("ModeBindingStale", "the mode binding changed during the turn");
        }
    });
    const events: SessionEventInput[] = [];
    run.session.subscribe(event => events.push(event));

    let failure: unknown;
    try {
        await run.session.prompt("read hello.txt", {
            attemptId: randomUUID(),
            operationId: randomUUID(),
            modeBindingRef: bindingRef,
            modeRevision: 1,
        });
    } catch (error) {
        failure = error;
    }
    assert.equal(failure instanceof ContractError, true);
    assert.equal((failure as ContractError).code, "ModeBindingStale");
    // The stale check runs before the first tool body and again before any follow-up model send.
    assert.equal(requests.length, 1);

    const starts = eventsOfKind(events, "tool-start") as unknown as MappedToolStart[];
    const results = eventsOfKind(events, "tool-result") as unknown as MappedToolResult[];
    const settled = eventsOfKind(events, "settled") as unknown as MappedSettled[];
    assert.equal(starts.length, 1);
    assert.equal(starts[0].payload.toolCallId, "call_stale");
    assert.equal(starts[0].payload.status, "blocked");
    assert.equal(results.length, 1);
    assert.equal(results[0].payload.receipt.state, "failed");
    assert.equal(results[0].payload.receipt.error?.code, "ModeBindingStale");
    assert.equal(settled.length, 1);
    assert.equal(settled[0].payload.receipt.state, "failed");
    assert.equal(settled[0].payload.receipt.error?.code, "ModeBindingStale");

    const toolMessage = run.session.getMessages().find(message => message.role === "toolResult");
    assert.ok(toolMessage);
    assert.equal(toolMessage?.toolCallId, "call_stale");
    assert.doesNotMatch(JSON.stringify(toolMessage?.content), /hello world/u);

    // The stale turn releases busyship: a prompt bound to the new current revision is admitted
    // and the per-turn tool latch no longer blocks it.
    const nextText = await run.session.prompt("continue with the new mode", {
        attemptId: randomUUID(),
        operationId: randomUUID(),
        modeBindingRef: bindingRef,
        modeRevision: 2,
    });
    assert.equal(nextText, "must not be requested");
    assert.equal(requests.length, 2);
});

test("F09 mode change after tool-start blocks the tool body", { timeout: 120_000 }, async (t) => {
    const requests: CapturedRequest[] = [];
    const server = createServer((request, response) => {
        void readBody(request).then(raw => {
            requests.push({ url: request.url ?? "", raw, body: JSON.parse(raw) as Record<string, any> });
            if (requests.length === 1) {
                toolCallResponse(response, "project_read", "call_start_race", JSON.stringify({ path: "hello.txt" }));
            } else {
                textResponse(response, "must not be requested");
            }
        });
    });
    const port = await listen(server);
    t.after(() => closeServer(server));
    const run = await startRun(port, "mode-start-race");
    t.after(() => run.session.dispose());

    const bindingRef = { id: randomUUID(), version: "1", digest: "a".repeat(64) };
    let currentRevision = 1;
    run.session.setModeGuard?.(binding => {
        if (binding.revision !== currentRevision) {
            throw new ContractError("ModeBindingStale", "the mode binding changed before the tool body");
        }
    });
    const events: SessionEventInput[] = [];
    let advanced = false;
    run.session.subscribe(event => {
        events.push(event);
        // The start event has already passed the advisory check; advance only here so the
        // synchronous execution-boundary check is the sole thing that can reject the body.
        if (event.kind === "tool-start" && !advanced) {
            advanced = true;
            currentRevision = 2;
        }
    });

    let failure: unknown;
    try {
        await run.session.prompt("read hello.txt", {
            attemptId: randomUUID(),
            operationId: randomUUID(),
            modeBindingRef: bindingRef,
            modeRevision: 1,
        });
    } catch (error) {
        failure = error;
    }
    assert.equal(failure instanceof ContractError, true);
    assert.equal((failure as ContractError).code, "ModeBindingStale");
    assert.equal(advanced, true);
    assert.equal(requests.length, 1, "the stale turn must not start a follow-up model request");

    const starts = eventsOfKind(events, "tool-start") as unknown as MappedToolStart[];
    const results = eventsOfKind(events, "tool-result") as unknown as MappedToolResult[];
    const settled = eventsOfKind(events, "settled") as unknown as MappedSettled[];
    assert.equal(starts.length, 1);
    assert.equal(starts[0].payload.toolCallId, "call_start_race");
    assert.equal(starts[0].payload.status, "running");
    assert.equal(results.length, 1);
    assert.equal(results[0].payload.receipt.state, "failed");
    assert.equal(results[0].payload.receipt.error?.code, "ModeBindingStale");
    assert.equal(settled.length, 1);
    assert.equal(settled[0].payload.receipt.state, "failed");
    assert.equal(settled[0].payload.receipt.error?.code, "ModeBindingStale");

    const toolMessage = run.session.getMessages().find(message => message.role === "toolResult");
    assert.ok(toolMessage);
    assert.equal(toolMessage?.toolCallId, "call_start_race");
    assert.doesNotMatch(JSON.stringify(toolMessage?.content), /hello world/u,
        "the stale tool body must not read project content");

    // The blocked turn releases busyship; the now-current revision admits a legal prompt.
    const nextText = await run.session.prompt("continue with the new mode", {
        attemptId: randomUUID(),
        operationId: randomUUID(),
        modeBindingRef: bindingRef,
        modeRevision: 2,
    });
    assert.equal(nextText, "must not be requested");
    assert.equal(requests.length, 2);
});

test("F09 already-dispatched parallel tools finish before the stale binding blocks the next request", { timeout: 120_000 }, async (t) => {
    const requests: CapturedRequest[] = [];
    const server = createServer((request, response) => {
        void readBody(request).then(raw => {
            requests.push({ url: request.url ?? "", raw, body: JSON.parse(raw) as Record<string, any> });
            if (requests.length === 1) {
                twoToolCallResponse(response, [
                    { toolName: "project_read", toolCallId: "call_first", argumentsJson: JSON.stringify({ path: "hello.txt" }) },
                    { toolName: "project_read", toolCallId: "call_second", argumentsJson: JSON.stringify({ path: "hello.txt" }) },
                ]);
            } else {
                textResponse(response, "must not be requested");
            }
        });
    });
    const port = await listen(server);
    t.after(() => closeServer(server));
    const run = await startRun(port, "mode-partial-batch");
    t.after(() => run.session.dispose());

    const bindingRef = { id: randomUUID(), version: "1", digest: "a".repeat(64) };
    let currentRevision = 1;
    run.session.setModeGuard?.(binding => {
        if (binding.revision !== currentRevision) {
            throw new ContractError("ModeBindingStale", "the mode binding changed during the batch");
        }
    });
    const events: SessionEventInput[] = [];
    let advanced = false;
    run.session.subscribe(event => {
        events.push(event);
        // The first body has already completed. Invalidate before Pi can execute the second
        // call so this exercises a genuinely partial batch, not two pre-execution blocks.
        if (!advanced && event.kind === "tool-result" &&
            (event.payload as { toolCallId?: string }).toolCallId === "call_first") {
            advanced = true;
            currentRevision = 2;
        }
    });

    let failure: unknown;
    try {
        await run.session.prompt("read hello.txt twice", {
            attemptId: randomUUID(),
            operationId: randomUUID(),
            modeBindingRef: bindingRef,
            modeRevision: 1,
        });
    } catch (error) {
        failure = error;
    }
    assert.equal(failure instanceof ContractError, true);
    assert.equal((failure as ContractError).code, "ModeBindingStale");
    assert.equal(advanced, true);
    assert.equal(requests.length, 1, "the stale batch must not start a follow-up model request");

    const starts = eventsOfKind(events, "tool-start") as unknown as MappedToolStart[];
    const results = eventsOfKind(events, "tool-result") as unknown as MappedToolResult[];
    const settled = eventsOfKind(events, "settled") as unknown as MappedSettled[];
    assert.deepEqual(starts.map(start => start.payload.toolCallId), ["call_first", "call_second"]);
    assert.deepEqual(starts.map(start => start.payload.status), ["running", "running"]);
    assert.deepEqual(results.map(result => result.payload.toolCallId), ["call_first", "call_second"]);
    assert.deepEqual(results.map(result => result.payload.receipt.state), ["succeeded", "succeeded"],
        "Pi dispatches a parallel batch before the first result event; both admitted bodies may finish");
    assert.equal(settled.length, 1);
    assert.equal(settled[0].payload.receipt.state, "failed");
    assert.equal(settled[0].payload.receipt.error?.code, "ModeBindingStale");

    const toolMessages = run.session.getMessages().filter(message => message.role === "toolResult");
    assert.equal(toolMessages.length, 2);
    assert.match(JSON.stringify(toolMessages[0]?.content), /hello world/u);
    assert.match(JSON.stringify(toolMessages[1]?.content), /hello world/u);

    const nextText = await run.session.prompt("continue with the new mode", {
        attemptId: randomUUID(),
        operationId: randomUUID(),
        modeBindingRef: bindingRef,
        modeRevision: 2,
    });
    assert.equal(nextText, "must not be requested");
    assert.equal(requests.length, 2, "the partial batch releases busyship for the new revision");
});

test("F09 mode change after a tool result blocks the next model request", { timeout: 120_000 }, async (t) => {
    const requests: CapturedRequest[] = [];
    const server = createServer((request, response) => {
        void readBody(request).then(raw => {
            requests.push({ url: request.url ?? "", raw, body: JSON.parse(raw) as Record<string, any> });
            if (requests.length === 1) {
                toolCallResponse(response, "project_read", "call_between", JSON.stringify({ path: "hello.txt" }));
            } else {
                textResponse(response, "the follow-up request must not be sent");
            }
        });
    });
    const port = await listen(server);
    t.after(() => closeServer(server));
    const run = await startRun(port, "mode-between");
    t.after(() => run.session.dispose());

    const bindingRef = { id: randomUUID(), version: "1", digest: "a".repeat(64) };
    let currentRevision = 1;
    run.session.setModeGuard?.(binding => {
        if (binding.revision !== currentRevision) {
            throw new ContractError("ModeBindingStale", "the mode binding changed before the next model request");
        }
    });
    const events: SessionEventInput[] = [];
    run.session.subscribe(event => {
        events.push(event);
        // The tool has completed; invalidate the turn before Pi asks the model again.
        if (event.kind === "tool-result") currentRevision = 2;
    });

    let failure: unknown;
    try {
        await run.session.prompt("read hello.txt", {
            attemptId: randomUUID(),
            operationId: randomUUID(),
            modeBindingRef: bindingRef,
            modeRevision: 1,
        });
    } catch (error) {
        failure = error;
    }
    assert.equal(failure instanceof ContractError, true);
    assert.equal((failure as ContractError).code, "ModeBindingStale");
    assert.equal(requests.length, 1, "the stale check must stop the model request after the tool result");

    const results = eventsOfKind(events, "tool-result") as unknown as MappedToolResult[];
    const settled = eventsOfKind(events, "settled") as unknown as MappedSettled[];
    assert.equal(results.length, 1);
    assert.equal(results[0].payload.receipt.state, "succeeded");
    assert.equal(settled.length, 1);
    assert.equal(settled[0].payload.receipt.state, "failed");
    assert.equal(settled[0].payload.receipt.error?.code, "ModeBindingStale");
    const toolMessage = run.session.getMessages().find(message => message.role === "toolResult");
    assert.match(JSON.stringify(toolMessage?.content), /hello world/u);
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
                toolCallResponse(response, "project_read", "call_cancel", JSON.stringify({ path: "hello.txt" }));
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
    const modelRequests = storedModelRequests(join(run.agentDir, "sessions"));
    assert.deepEqual(modelRequests.map(record => record.settlement?.state), ["settled", "cancelled"]);
    run.session.dispose();
});

test("F11 session.state never persists paging artifacts for an oversized projection", (t) => {
    const directory = mkdtempSync(join(tmpdir(), "AgentLauncher-tests-state-"));
    t.after(() => rmSync(directory, { recursive: true, force: true }));
    const path = join(directory, "sessions.sqlite");
    const store = SessionEventStore.create(path, { rootId: randomUUID(), restoreGeneration: randomUUID() });
    const service = new SessionService(store, {
        async start() { throw new Error("state must not start a runtime"); },
        async cancel() { throw new Error("state must not cancel a runtime"); },
    });
    const sessionId = randomUUID();
    const attemptId = randomUUID();
    service.open(sessionId);
    store.append(sessionId, [{ kind: "state", attemptId, payload: { revision: 2, phase: "idle" } }]);
    store.append(sessionId, Array.from({ length: 65 }, () => {
        const operationId = randomUUID();
        return {
            kind: "accepted" as const,
            attemptId,
            operationId,
            payload: { receipt: { operationId, state: "accepted" as const } },
        };
    }));

    const paged = service.snapshot(sessionId, 64);
    assert.ok(paged.currentOperations.nextPage, "the fixture must exceed one snapshot page");
    const first = service.state(sessionId);
    assert.deepEqual(service.state(sessionId), first, "repeated probes must agree");
    assert.deepEqual(first, { sessionId, revision: paged.revision, phase: paged.phase });
    store.close();

    const database = new DatabaseSync(path);
    try {
        const row = database.prepare("SELECT COUNT(*) AS count FROM artifacts").get() as { count: number };
        assert.equal(Number(row.count), 1, "only the explicit paged snapshot may persist a page artifact");
    } finally {
        database.close();
    }
});

test("F09 SessionService supplies Pi identities and owns the parent settled receipt", { timeout: 120_000 }, async (t) => {
    const requests: CapturedRequest[] = [];
    const server = createServer((request, response) => {
        void readBody(request).then(raw => {
            const body = JSON.parse(raw) as Record<string, any>;
            requests.push({ url: request.url ?? "", raw, body });
            if (requests.length === 1) {
                toolCallResponse(response, "project_read", "call_session_service", JSON.stringify({ path: "hello.txt" }));
            } else {
                textResponse(response, "bridge answer");
            }
        });
    });
    const port = await listen(server);
    t.after(() => closeServer(server));
    const run = await startRun(port, "session-service");
    t.after(() => run.session.dispose());

    const store = SessionEventStore.create(join(run.agentDir, "sessions.sqlite"), {
        rootId: randomUUID(),
        restoreGeneration: randomUUID(),
    });
    t.after(() => store.close());
    const piRuntime = createWorkbenchPromptRuntime(run.session);
    const forwarded: SessionEventInput[] = [];
    const service = new SessionService(store, {
        start(input) {
            return piRuntime.start({
                ...input,
                emit: event => {
                    forwarded.push(event);
                    input.emit(event);
                },
            });
        },
        cancel: input => piRuntime.cancel(input),
    });
    // SessionService 的 durable 会话身份必须与 Pi 事件中的 sessionId 一致。
    const sessionId = run.session.sessionId;
    service.open(sessionId);
    const afterOpen = service.snapshot(sessionId).cursor;
    const operationId = randomUUID();
    const result = await service.submit({
        sessionId,
        operationId,
        prompt: "read hello.txt",
        submission: {
            sessionId,
            operationId,
            draftId: randomUUID(),
            draftRevision: 1,
            submittedContentDigest: "a".repeat(64),
        },
    });

    assert.equal(result.resumed, false);
    assert.equal(result.receipt.state, "succeeded");
    assert.equal(result.receipt.operationId, operationId);
    assert.equal(requests.length, 2);

    const events = store.read(sessionId, afterOpen).events;
    const accepted = events.find(event => event.kind === "accepted") as unknown as { attemptId: string } | undefined;
    assert.ok(accepted, "the accepted event must carry SessionService's attempt identity");
    assert.equal(forwarded.some(event => event.kind === "settled"), false,
        "the Pi bridge must not persist the parent settled receipt");
    const settled = events.filter(event => event.kind === "settled") as unknown as
        Array<MappedSettled & { attemptId: string }>;
    assert.equal(settled.length, 1);
    assert.equal(settled[0].attemptId, accepted.attemptId);
    assert.equal(settled[0].operationId, operationId);
    assert.deepEqual(settled[0].payload.receipt, result.receipt);

    const modelRequests = storedModelRequests(join(run.agentDir, "sessions"));
    assert.equal(modelRequests.length, 2);
    assert.deepEqual(modelRequests.map(record => record.link.parentPromptOperationId), [operationId, operationId]);
    assert.deepEqual(modelRequests.map(record => record.link.attemptId), [accepted.attemptId, accepted.attemptId]);
    assert.deepEqual(modelRequests.map(record => record.link.admissionEpoch), [1, 1]);
    assert.deepEqual(modelRequests.map(record => record.settlement?.state), ["settled", "settled"]);

    const text = events.find(event => event.kind === "text") as unknown as
        (MappedText & { attemptId: string; operationId: string; payload: { parentPromptOperationId: string } }) | undefined;
    assert.ok(text, "the second model request must emit text");
    assert.equal(text.attemptId, accepted.attemptId);
    assert.equal(text.payload.parentPromptOperationId, operationId);
    assert.equal(text.operationId, deriveModelChildOperationId(operationId, 2));

    const toolStart = events.find(event => event.kind === "tool-start") as unknown as
        (MappedToolStart & { attemptId: string }) | undefined;
    assert.ok(toolStart, "the first model request must start the tool operation");
    assert.equal(toolStart.attemptId, accepted.attemptId);
    assert.equal(toolStart.payload.source.parentPromptOperationId, operationId);
    assert.equal(toolStart.payload.source.sourceModelOperationId, deriveModelChildOperationId(operationId, 1));
    assert.notEqual(toolStart.operationId, operationId);
    assert.deepEqual(store.receipt(operationId), result.receipt);
});

test("F09 SessionService cancellation persists Pi's settled receipt once", { timeout: 120_000 }, async (t) => {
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
                toolCallResponse(response, "project_read", "call_session_cancel", JSON.stringify({ path: "hello.txt" }));
                return;
            }
            if (requests.length === 2) {
                secondSeenResolve?.();
                return;
            }
            textResponse(response, "late answer");
        });
    });
    const port = await listen(server);
    t.after(() => closeServer(server));
    const run = await startRun(port, "session-service-cancel");
    t.after(() => run.session.dispose());

    const store = SessionEventStore.create(join(run.agentDir, "sessions.sqlite"), {
        rootId: randomUUID(),
        restoreGeneration: randomUUID(),
    });
    t.after(() => store.close());
    const piRuntime = createWorkbenchPromptRuntime(run.session);
    const forwarded: SessionEventInput[] = [];
    const service = new SessionService(store, {
        start(input) {
            return piRuntime.start({
                ...input,
                emit: event => {
                    forwarded.push(event);
                    input.emit(event);
                },
            });
        },
        cancel: input => piRuntime.cancel(input),
    });
    const sessionId = run.session.sessionId;
    service.open(sessionId);
    const afterOpen = service.snapshot(sessionId).cursor;
    const operationId = randomUUID();
    const running = service.submit({
        sessionId,
        operationId,
        prompt: "read hello.txt",
        submission: {
            sessionId,
            operationId,
            draftId: randomUUID(),
            draftRevision: 1,
            submittedContentDigest: "a".repeat(64),
        },
    });

    await withTimeout(secondSeen, 60_000, "second model request");
    assert.equal(requests.length, 2);
    const cancelled = await withTimeout(service.cancel(sessionId, operationId), 30_000, "session cancel");
    const submitted = await running;
    assert.equal(cancelled?.state, "cancelled");
    assert.equal(submitted.receipt.state, "cancelled");
    // 真实 Pi 没有“不会再有请求”的可等待信号；保留有界观察窗捕获迟发请求。
    await new Promise(resolve => setTimeout(resolve, 500));
    assert.equal(requests.length, 2, "cancellation must not start another model request");

    const events = store.read(sessionId, afterOpen).events;
    const accepted = events.find(event => event.kind === "accepted") as unknown as { attemptId: string } | undefined;
    assert.ok(accepted);
    const settled = events.filter(event => event.kind === "settled") as unknown as
        Array<MappedSettled & { attemptId: string }>;
    assert.equal(settled.length, 1);
    assert.equal(settled[0].attemptId, accepted.attemptId);
    assert.equal(settled[0].operationId, operationId);
    assert.equal(settled[0].payload.receipt.state, "cancelled");
    assert.equal(forwarded.some(event => event.kind === "settled"), false,
        "the Pi bridge must not persist the parent settled receipt");
    assert.deepEqual(store.receipt(operationId), cancelled);
    const modelRequests = storedModelRequests(join(run.agentDir, "sessions"));
    assert.deepEqual(modelRequests.map(record => record.settlement?.state), ["settled", "cancelled"]);
});

test("F09 same-tick cancel prevents the first model request", { timeout: 120_000 }, async (t) => {
    const requests: CapturedRequest[] = [];
    const server = createServer((request, response) => {
        void readBody(request).then(raw => {
            const body = JSON.parse(raw) as Record<string, any>;
            requests.push({ url: request.url ?? "", raw, body });
            textResponse(response, "must not be sent");
        });
    });
    const port = await listen(server);
    t.after(() => closeServer(server));
    const run = await startRun(port, "session-service-preflight-cancel");
    t.after(() => run.session.dispose());

    const store = SessionEventStore.create(join(run.agentDir, "sessions.sqlite"), {
        rootId: randomUUID(),
        restoreGeneration: randomUUID(),
    });
    t.after(() => store.close());
    const piRuntime = createWorkbenchPromptRuntime(run.session);
    const forwarded: SessionEventInput[] = [];
    const service = new SessionService(store, {
        start(input) {
            return piRuntime.start({
                ...input,
                emit: event => {
                    forwarded.push(event);
                    input.emit(event);
                },
            });
        },
        cancel: input => piRuntime.cancel(input),
    });
    const sessionId = run.session.sessionId;
    service.open(sessionId);
    const afterOpen = service.snapshot(sessionId).cursor;
    const operationId = randomUUID();
    const running = service.submit({
        sessionId,
        operationId,
        prompt: "read hello.txt",
        submission: {
            sessionId,
            operationId,
            draftId: randomUUID(),
            draftRevision: 1,
            submittedContentDigest: "a".repeat(64),
        },
    });
    const cancelled = await withTimeout(service.cancel(sessionId, operationId), 30_000, "same-tick cancel");
    const submitted = await running;

    assert.equal(requests.length, 0, "a cancelled preflight must not send the first model request");
    assert.equal(cancelled?.state, "cancelled");
    assert.equal(submitted.receipt.state, "cancelled");
    const events = store.read(sessionId, afterOpen).events;
    const accepted = events.find(event => event.kind === "accepted") as unknown as { attemptId: string } | undefined;
    assert.ok(accepted);
    const settled = events.filter(event => event.kind === "settled") as unknown as
        Array<MappedSettled & { attemptId: string }>;
    assert.equal(settled.length, 1);
    assert.equal(settled[0].attemptId, accepted.attemptId);
    assert.equal(settled[0].operationId, operationId);
    assert.equal(settled[0].payload.receipt.state, "cancelled");
    assert.equal(forwarded.some(event => event.kind === "settled"), false);
    assert.deepEqual(store.receipt(operationId), cancelled);
});

test("F08 failed tool result becomes the next request's context parent", { timeout: 120_000 }, async (t) => {
    const requests: CapturedRequest[] = [];
    const server = createServer((request, response) => {
        void readBody(request).then(raw => {
            requests.push({ url: request.url ?? "", raw, body: JSON.parse(raw) as Record<string, any> });
            if (requests.length === 1) {
                toolCallResponse(response, "project_read", "call_missing", JSON.stringify({ path: "missing.txt" }));
            } else {
                textResponse(response, "the missing file was reported");
            }
        });
    });
    const port = await listen(server);
    t.after(() => closeServer(server));
    const tools: PiToolDefinition[] = [
        {
            name: "project_inspect", label: "Inspect", description: "unused in this test",
            parameters: { type: "object" }, execute: async () => ({ ok: true }),
        },
        {
            name: "project_read", label: "Read", description: "fails for this test",
            parameters: { type: "object" },
            execute: async () => {
                throw new ContractError("PermissionDenied", "the test read failed");
            },
        },
        {
            name: "firmware_inspect", label: "Firmware inspect", description: "unused in this test",
            parameters: { type: "object" }, execute: async () => ({ ok: true }),
        },
    ];
    const run = await startWorkspaceRun(port, "failed-tool-child", tools);
    t.after(() => run.created.workspace.close());
    t.after(() => run.store.close());
    t.after(() => run.budgetLedger.close());

    const operationId = randomUUID();
    const result = await run.created.workspace.prompt(run.created.session.sessionId, {
        operationId,
        prompt: "read missing.txt",
        submission: {
            sessionId: run.created.session.sessionId,
            operationId,
            draftId: randomUUID(),
            draftRevision: 1,
            submittedContentDigest: "a".repeat(64),
        },
    });
    assert.equal(result.receipt.state, "succeeded");
    assert.equal(requests.length, 2);

    const modelRequests = storedModelRequests(join(run.agentDir, "sessions"));
    assert.equal(modelRequests.length, 2);
    assert.deepEqual(modelRequests.map(record => record.settlement?.state), ["settled", "settled"]);
    const snapshotDirectory = join(run.agentDir, "sessions", "context", run.created.session.sessionId, "snapshots");
    const snapshots = modelRequests.map(record => storedSnapshot(snapshotDirectory, record.link.contextSnapshotRef));
    assert.notEqual(snapshots[1].parentContextId, snapshots[0].id,
        "the next model send must descend from the failed tool-result child, not directly from R1");
    const childId = snapshots[1].parentContextId;
    if (childId === undefined) assert.fail("R2 must descend from a persisted failed-tool child");
    const child = storedSnapshot(snapshotDirectory, { id: childId });
    assert.equal(child.parentContextId, snapshots[0].id);
    assert.equal(child.sessionId, snapshots[0].sessionId);
    assert.ok(child.sourceRefs.length > snapshots[0].sourceRefs.length);
    const lastSource = child.sourceRefs[child.sourceRefs.length - 1];
    assert.equal(lastSource.mimeType, "application/json");
    assert.equal(lastSource.sourceId, run.created.session.sessionId);
    const toolMessage = run.created.session.getMessages().find(message => message.role === "toolResult");
    assert.ok(toolMessage);
    assert.equal(toolMessage?.toolCallId, "call_missing");
});

test("F07 workspace factory closes only owned storage when Pi session creation fails", async (t) => {
    const caseRoot = mkdtempSync(join(workspaceRoot, "workspace-create-failure-"));
    const stores: SessionEventStore[] = [];
    t.after(() => {
        for (const store of stores) if (!store.isClosed) store.close();
        rmSync(caseRoot, { recursive: true, force: true });
    });
    const owner: RootOwnerBinding = {
        rootId: randomUUID(), restoreGeneration: randomUUID(), ownerId: randomUUID(), ownerEpoch: randomUUID(),
        userSid: "S-1-5-21-9-9-9-1001", hostAuthorityId: randomUUID(), authorityEpoch: randomUUID(), rootClaimId: randomUUID(),
    };
    const control: BoundRootControl = {
        owner, workspaceClaimId: randomUUID(),
        dispatch: async () => { throw new ContractError("HostAuthorityUnavailable"); },
        resolveCredential: async () => { throw new ContractError("CredentialExpired", "fixture credential unavailable"); },
        dispose: () => {},
    };

    for (const ownsStore of [true, false]) {
        const store = SessionEventStore.create(join(caseRoot, `${ownsStore}.sqlite`), owner);
        stores.push(store);
        const options = {
            projectRoot: workspaceRoot,
            agentDir: isolated.agentDir,
            modelRuntime: null,
            model: {},
            resourceLoader: {},
            sessionDirectory: join(caseRoot, "sessions"),
            store,
            control,
            egress: {},
            budget: {},
            ownsStore,
        } as Parameters<typeof createWorkbenchWorkspace>[0];

        await assert.rejects(createWorkbenchWorkspace(options), { code: "InvalidInput" });
        assert.equal(store.isClosed, ownsStore, "factory failure must close owned storage and preserve caller-owned storage");
        if (!ownsStore) assert.deepEqual(store.sessions(), [], "caller-owned storage remains usable after factory failure");
    }
});

test("F09 app-layer workspace gates Pi egress and owns the parent receipt", { timeout: 120_000 }, async (t) => {
    const requests: CapturedRequest[] = [];
    const server = createServer((request, response) => {
        void readBody(request).then(raw => {
            const body = JSON.parse(raw) as Record<string, any>;
            requests.push({ url: request.url ?? "", raw, body });
            if (requests.length === 1) {
                toolCallResponse(response, "project_read", "call_workspace_assembly", JSON.stringify({ path: "hello.txt" }));
            } else {
                textResponse(response, "workspace assembly answer");
            }
        });
    });
    const port = await listen(server);
    t.after(() => closeServer(server));
    const destination = { providerId: "local", endpointIdentity: `http://127.0.0.1:${port}/v1` };
    const policy: EgressPolicy = {
        id: randomUUID(),
        revision: 1,
        projectId: randomUUID(),
        mode: "allowed-destinations",
        destinations: [{ ...destination, purposes: ["chat"] }],
        allowedSourceScopes: ["project:test"],
        permissionEpoch: 1,
    };
    const decisions: EgressDecision[] = [];
    const egress = createModelEgressGate({
        engine: new EgressPolicyEngine(policy, [], [destination]),
        destination,
        sourceScopes: ["project:test"],
        persist: decision => decisions.push(decision),
    });

    const caseRoot = mkdtempSync(join(workspaceRoot, "workspace-assembly-"));
    const projectRoot = join(caseRoot, "project");
    const agentDir = join(caseRoot, "agent");
    mkdirSync(agentDir);
    writeProject(projectRoot);
    const { modelRuntime, model } = await createRuntime(agentDir, port);
    const loader = createWorkbenchResourceLoader({
        systemPromptSections: [{ id: "workbench", text: systemPrompt }],
    });

    const owner: RootOwnerBinding = {
        rootId: randomUUID(),
        restoreGeneration: randomUUID(),
        ownerId: randomUUID(),
        ownerEpoch: randomUUID(),
        userSid: "S-1-5-21-9-9-9-1001",
        hostAuthorityId: randomUUID(),
        authorityEpoch: randomUUID(),
        rootClaimId: randomUUID(),
    };
    const store = SessionEventStore.create(join(agentDir, "workspace.sqlite"), {
        rootId: owner.rootId,
        restoreGeneration: owner.restoreGeneration,
    });
    t.after(() => store.close());
    const control: BoundRootControl = {
        owner,
        workspaceClaimId: randomUUID(),
        dispatch: async () => { throw new ContractError("HostAuthorityUnavailable"); },
        resolveCredential: async () => { throw new ContractError("CredentialExpired", "fixture credential unavailable"); },
        dispose: () => {},
    };
    const budgetLedger = new BudgetLedger({
        directory: join(agentDir, "budget"),
        limitTokens: 1_000_000,
        pricingVersion: "pricing-test",
    });
    t.after(() => budgetLedger.close());
    const budget = createModelBudgetGate({ ledger: budgetLedger, reservedOutput: 100, safetyMargin: 10 });
    const { workspace, session, snapshot } = await createWorkbenchWorkspace({
        projectRoot,
        agentDir,
        modelRuntime,
        model,
        resourceLoader: loader,
        sessionDirectory: join(agentDir, "sessions"),
        egress,
        budget,
        store,
        control,
    });
    t.after(() => workspace.close());

    assert.equal(snapshot.sessionId, session.sessionId);
    assert.deepEqual(workspace.sessionIds, [session.sessionId]);
    const afterAttach = workspace.snapshot(session.sessionId).cursor;
    const operationId = randomUUID();
    const result = await workspace.prompt(session.sessionId, {
        operationId,
        prompt: "read hello.txt",
        submission: {
            sessionId: session.sessionId,
            operationId,
            draftId: randomUUID(),
            draftRevision: 1,
            submittedContentDigest: "a".repeat(64),
        },
    });

    assert.equal(result.resumed, false);
    assert.equal(result.receipt.state, "succeeded");
    assert.equal(result.receipt.operationId, operationId);
    assert.equal(requests.length, 2);
    assert.deepEqual(store.receipt(operationId), result.receipt);
    const state = store.inspect(session.sessionId);
    assert.equal(state.phase, "idle");
    assert.equal(state.inputAccepting, true);
    const settled = store.read(session.sessionId, afterAttach).events.filter(event => event.kind === "settled");
    assert.equal(settled.length, 1);
    assert.equal((settled[0] as unknown as { operationId: string }).operationId, operationId);

    const modelRequests = storedModelRequests(join(agentDir, "sessions"));
    assert.deepEqual(modelRequests.map(record => record.link.parentPromptOperationId), [operationId, operationId]);
    assert.deepEqual(modelRequests.map(record => record.link.requestOrdinal), [1, 2]);
    assert.deepEqual(modelRequests.map(record => record.link.admissionEpoch), [1, 1]);
    assert.deepEqual(modelRequests.map(record => record.settlement?.state), ["settled", "settled"]);
    const budgetSummary = budgetLedger.byParent(operationId);
    assert.deepEqual(budgetSummary.children.map(child => child.requestOrdinal), [1, 2]);
    assert.deepEqual(budgetSummary.children.map(child => child.state), ["settled", "settled"]);
    assert.deepEqual(budgetSummary.children.map(child => child.cost), [9, 14],
        "each model request settles its own reported usage");
    assert.equal(budgetSummary.totalCost, 23);
    const snapshotDirectory = join(agentDir, "sessions", "context", session.sessionId, "snapshots");
    const snapshots = modelRequests.map(record => storedSnapshot(snapshotDirectory, record.link.contextSnapshotRef));
    for (const [index, snapshot] of snapshots.entries()) {
        assert.equal(snapshot.id, modelRequests[index].link.contextSnapshotRef.id);
        assert.equal(snapshot.digest, modelRequests[index].link.contextSnapshotRef.digest);
        assert.equal(snapshot.messageManifestDigest, decisions[index].manifestDigest,
            "the egress decision is bound to the frozen message manifest");
        assert.equal(snapshot.egressDecisionId, decisions[index].decisionId);
        assert.equal(snapshot.tokenBudget.inputEstimate > 0, true);
        assert.equal(snapshot.tokenBudget.reservedOutput, 2048);
        assert.equal(snapshot.tokenBudget.safetyMargin, 512);
    }
    assert.notEqual(snapshots[0].digest, snapshots[1].digest);
    assert.equal(snapshots[0].parentContextId, undefined);
    assert.notEqual(snapshots[1].parentContextId, snapshots[0].id,
        "the next model send descends from the tool-result child, not directly from R1");
    const toolChildId = snapshots[1].parentContextId;
    if (toolChildId === undefined) assert.fail("R2 must descend from a persisted tool-result child");
    const toolChild = storedSnapshot(snapshotDirectory, { id: toolChildId });
    assert.equal(toolChild.parentContextId, snapshots[0].id);
    assert.equal(toolChild.sessionId, snapshots[0].sessionId);
    assert.equal(toolChild.egressDecisionId, snapshots[0].egressDecisionId,
        "the local tool-result child inherits R1's egress decision");
    assert.notEqual(toolChild.piCheckpointRef, snapshots[0].piCheckpointRef);
    assert.notEqual(toolChild.messageManifestDigest, snapshots[0].messageManifestDigest);
    assert.ok(toolChild.sourceRefs.length > snapshots[0].sourceRefs.length,
        "the tool result is sealed as a new source reference");
    assert.equal(decisions.length, 2);
    assert.equal(decisions.every(decision => decision.decision === "allowed" && decision.purpose === "chat"), true);
    assert.notEqual(decisions[0].decisionId, decisions[1].decisionId);

    // A policy that has not verified the local endpoint must deny before allocation or network.
    workspace.close();
    const deniedPolicy: EgressPolicy = { ...policy, mode: "local-only", destinations: [] };
    const deniedDecisions: EgressDecision[] = [];
    const deniedGate = createModelEgressGate({
        engine: new EgressPolicyEngine(deniedPolicy, [], [destination]),
        destination,
        sourceScopes: ["project:test"],
        persist: decision => deniedDecisions.push(decision),
    });
    const deniedLedger = new BudgetLedger({
        directory: join(agentDir, "denied-budget"),
        limitTokens: 1_000_000,
        pricingVersion: "pricing-test",
    });
    t.after(() => deniedLedger.close());
    const deniedBudget = createModelBudgetGate({ ledger: deniedLedger, reservedOutput: 100, safetyMargin: 10 });
    const denied = await createWorkbenchSession({
        projectRoot,
        agentDir,
        modelRuntime,
        model,
        resourceLoader: loader,
        sessionDirectory: join(agentDir, "denied-sessions"),
        egress: deniedGate,
        budget: deniedBudget,
    });
    t.after(() => denied.dispose());
    const deniedOperationId = randomUUID();
    await assert.rejects(
        denied.prompt("this request must be denied before the network", {
            attemptId: randomUUID(),
            operationId: deniedOperationId,
            admissionEpoch: 1,
        }),
        (error: unknown) => error instanceof Error &&
            error.message === "local-only policy admits only verified local inference endpoints",
    );
    assert.equal(requests.length, 2, "a denied model request must not reach the receiver");
    assert.equal(storedModelRequests(join(agentDir, "denied-sessions")).length, 0,
        "a denied request must not allocate a model-request record");
    assert.equal(deniedLedger.byParent(deniedOperationId).children.length, 0,
        "a denied request must not reserve budget");
    assert.equal(deniedDecisions.length, 0, "a denied request must not persist an allowed decision");

    // Revoke between decision and dispatch: the record is allocated, then settled failed, with no bytes sent.
    const racingEngine = new EgressPolicyEngine(policy, [], [destination]);
    const racingGate = createModelEgressGate({
        engine: racingEngine,
        destination,
        sourceScopes: ["project:test"],
        persist: () => racingEngine.invalidate({ ...policy, revision: 2, permissionEpoch: 2 }),
    });
    const racingLedger = new BudgetLedger({
        directory: join(agentDir, "racing-budget"),
        limitTokens: 1_000_000,
        pricingVersion: "pricing-test",
    });
    t.after(() => racingLedger.close());
    const racingBudget = createModelBudgetGate({ ledger: racingLedger, reservedOutput: 100, safetyMargin: 10 });
    const racing = await createWorkbenchSession({
        projectRoot,
        agentDir,
        modelRuntime,
        model,
        resourceLoader: loader,
        sessionDirectory: join(agentDir, "recheck-sessions"),
        egress: racingGate,
        budget: racingBudget,
    });
    t.after(() => racing.dispose());
    const racingOperationId = randomUUID();
    await assert.rejects(
        racing.prompt("this request must be rechecked before the network", {
            attemptId: randomUUID(),
            operationId: racingOperationId,
            admissionEpoch: 1,
        }),
        (error: unknown) => error instanceof Error &&
            error.message === "decision revision or permission epoch is stale",
    );
    assert.equal(requests.length, 2, "a revoked decision must not reach the receiver");
    const racingRecords = storedModelRequests(join(agentDir, "recheck-sessions"));
    assert.equal(racingRecords.length, 1);
    assert.equal(racingRecords[0].settlement?.state, "failed");
    const racingSummary = racingLedger.byParent(racingOperationId);
    assert.equal(racingSummary.children.length, 1);
    assert.equal(racingSummary.children[0].state, "usage-unknown",
        "an unsent request keeps its reservation instead of releasing it");
    assert.equal(racingSummary.children[0].cost > 0, true);
});

test("truncated OpenAI SSE without [DONE] never admits a tool call", { timeout: 120_000 }, async (t) => {
    const requests: CapturedRequest[] = [];
    const server = createServer((request, response) => {
        void readBody(request).then(raw => {
            const body = JSON.parse(raw) as Record<string, any>;
            requests.push({ url: request.url ?? "", raw, body });
            if (requests.length === 1) {
                toolCallResponse(
                    response, "project_read", "call_truncated", JSON.stringify({ path: "hello.txt" }),
                    { input: 7, output: 2 }, false,
                );
            } else {
                textResponse(response, "should never be reached");
            }
        });
    });
    const port = await listen(server);
    t.after(() => closeServer(server));
    const run = await startRun(port, "truncated-sse");
    t.after(() => run.session.dispose());

    const events: SessionEventInput[] = [];
    run.session.subscribe(event => events.push(event));

    await assert.rejects(run.session.prompt("read hello.txt", {
        attemptId: randomUUID(),
        operationId: randomUUID(),
        admissionEpoch: 1,
    }));
    assert.equal(requests.length, 1, "the truncated stream must not produce a follow-up model request");
    assert.equal(requests[0].body.messages.length > 0, true);
    assert.equal(eventsOfKind(events, "tool-start").length, 0, "the unconfirmed tool call must not start");
    assert.equal(run.session.getMessages().some(message => message.role === "toolResult"), false);
    const records = storedModelRequests(join(run.agentDir, "sessions"));
    assert.equal(records.length, 1);
    assert.equal(records[0].settlement?.state, "failed", "the truncated model request must settle as failed");
});

test("F09 new prompt after truncated tool SSE keeps the failed receipt and never replays the call", { timeout: 120_000 }, async (t) => {
    const requests: CapturedRequest[] = [];
    const server = createServer((request, response) => {
        void readBody(request).then(raw => {
            requests.push({ url: request.url ?? "", raw, body: JSON.parse(raw) });
            if (requests.length === 1) {
                toolCallResponse(response, "project_read", "call_interrupted", JSON.stringify({ path: "hello.txt" }),
                    { input: 7, output: 2 }, false);
            } else {
                textResponse(response, "fresh answer");
            }
        });
    });
    const port = await listen(server);
    t.after(() => closeServer(server));
    const run = await startWorkspaceRun(port, "truncated-recovery");
    const { workspace, session } = run.created;
    t.after(() => workspace.close());
    t.after(() => run.store.close());
    t.after(() => run.budgetLedger.close());
    const sessionId = session.sessionId;
    const events: SessionEventInput[] = [];
    session.subscribe(event => events.push(event));
    const promptInput = (prompt: string) => {
        const operationId = randomUUID();
        return {
            operationId, prompt,
            submission: {
                sessionId, operationId, draftId: randomUUID(), draftRevision: 1,
                submittedContentDigest: createHash("sha256").update(prompt).digest("hex"),
            },
        };
    };
    const broken = promptInput("read hello.txt");
    const { receipt: failed } = await workspace.prompt(sessionId, broken);
    assert.equal(failed.state, "failed");
    assert.equal(failed.error?.code, "ProviderInterrupted");
    assert.deepEqual(await workspace.prompt(sessionId, broken), { receipt: failed, resumed: true });
    assert.equal(requests.length, 1);

    const fresh = promptInput("say hello without tools");
    const result = await workspace.prompt(sessionId, fresh);
    assert.equal(result.receipt.state, "succeeded", JSON.stringify(result.receipt.error));
    assert.equal(session.getLastAssistantText(), "fresh answer");
    assert.equal(requests.length, 2);
    assert.ok(requests[1].raw.includes(fresh.prompt));
    assert.ok(!requests[1].raw.includes("call_interrupted"));
    assert.equal(eventsOfKind(events, "tool-start").length, 0);
    assert.equal(session.getMessages().some(message => message.role === "toolResult"), false);
    assert.deepEqual(run.store.receipt(broken.operationId), failed);
    const records = storedModelRequests(join(run.agentDir, "sessions"));
    assert.equal(records.length, 2);
    const outcome = (id: string) => records.find(record => record.link.parentPromptOperationId === id)?.settlement?.state;
    assert.equal(outcome(broken.operationId), "failed");
    assert.equal(outcome(fresh.operationId), "settled");
});

test("F08 real Pi compaction creates a child snapshot and carries lineage forward", { timeout: 120_000 }, async (t) => {
    const requests: CapturedRequest[] = [];
    const server = createServer((request, response) => {
        void readBody(request).then(raw => {
            const body = JSON.parse(raw) as Record<string, any>;
            requests.push({ url: request.url ?? "", raw, body });
            if (requests.length === 1) {
                textResponse(response, "first answer", { input: 9000, output: 2 });
            } else if (requests.length === 2) {
                textResponse(response, "the first turn was summarized", { input: 500, output: 6 });
            } else {
                textResponse(response, "second answer", { input: 20, output: 3 });
            }
        });
    });
    const port = await listen(server);
    t.after(() => closeServer(server));
    const run = await startWorkspaceRun(port, "compaction", undefined, { reserveTokens: 0, keepRecentTokens: 0 });
    t.after(() => run.created.workspace.close());
    t.after(() => run.store.close());
    t.after(() => run.budgetLedger.close());
    const sessionId = run.created.session.sessionId;

    const prompt = async (text: string) => {
        const operationId = randomUUID();
        const result = await run.created.workspace.prompt(sessionId, {
            operationId,
            prompt: text,
            submission: {
                sessionId,
                operationId,
                draftId: randomUUID(),
                draftRevision: 1,
                submittedContentDigest: "b".repeat(64),
            },
        });
        assert.equal(result.receipt.state, "succeeded");
        return { result, operationId };
    };
    const firstTurn = await prompt("first prompt");
    assert.equal(run.created.session.getLastAssistantText(), "first answer");
    assert.equal(requests.length, 2, "overflowing usage must trigger one Pi summarization request");

    const secondTurn = await prompt("second prompt");
    assert.equal(run.created.session.getLastAssistantText(), "second answer");
    assert.equal(requests.length, 3);

    const records = storedModelRequests(join(run.agentDir, "sessions"));
    const firstRecords = records
        .filter(record => record.link.parentPromptOperationId === firstTurn.operationId)
        .sort((left, right) => left.link.requestOrdinal - right.link.requestOrdinal);
    const secondRecords = records.filter(record => record.link.parentPromptOperationId === secondTurn.operationId);
    assert.equal(firstRecords.length, 2);
    assert.equal(secondRecords.length, 1);
    assert.equal(records.length, 3);
    const snapshotDirectory = join(run.agentDir, "sessions", "context", sessionId, "snapshots");
    const firstSnapshot = storedSnapshot(snapshotDirectory, firstRecords[0].link.contextSnapshotRef);
    const secondTurnSnapshot = storedSnapshot(snapshotDirectory, secondRecords[0].link.contextSnapshotRef);
    assert.notEqual(secondTurnSnapshot.parentContextId, firstSnapshot.id,
        "the second turn must descend from the compaction child, not directly from the overflowing request");
    const compactionId = secondTurnSnapshot.parentContextId;
    if (compactionId === undefined) assert.fail("the second turn must have a compaction parent");
    const compaction = storedSnapshot(snapshotDirectory, { id: compactionId });
    assert.equal(compaction.compaction?.parentContextId, firstSnapshot.id);
    assert.equal(compaction.compaction?.methodVersion, "pi-compaction-v1");
    assert.ok(compaction.sourceRefs.some(ref => ref.digest === compaction.compaction?.summaryDigest),
        "the compacted summary must be sealed as a source reference");
    const summary = readFileSync(join(
        run.agentDir, "sessions", "context", sessionId, "blobs", compaction.compaction?.summaryDigest ?? "",
    ), "utf8");
    assert.match(summary, /the first turn was summarized/u);
});

test("F08 failed Pi compaction keeps the last successful context as parent", { timeout: 120_000 }, async (t) => {
    const requests: CapturedRequest[] = [];
    const server = createServer((request, response) => {
        void readBody(request).then(raw => {
            const body = JSON.parse(raw) as Record<string, any>;
            requests.push({ url: request.url ?? "", raw, body });
            if (requests.length === 1) {
                textResponse(response, "first answer", { input: 9000, output: 2 });
            } else if (requests.length === 2) {
                response.writeHead(500, { "content-type": "application/json" });
                response.end(JSON.stringify({ error: { message: "summary unavailable" } }));
            } else {
                textResponse(response, "second answer", { input: 20, output: 3 });
            }
        });
    });
    const port = await listen(server);
    t.after(() => closeServer(server));
    const run = await startWorkspaceRun(port, "compaction-failure", undefined, { reserveTokens: 0, keepRecentTokens: 0 });
    t.after(() => run.created.workspace.close());
    t.after(() => run.store.close());
    t.after(() => run.budgetLedger.close());
    const sessionId = run.created.session.sessionId;

    const prompt = async (text: string) => {
        const operationId = randomUUID();
        return run.created.workspace.prompt(sessionId, {
            operationId,
            prompt: text,
            submission: {
                sessionId,
                operationId,
                draftId: randomUUID(),
                draftRevision: 1,
                submittedContentDigest: "c".repeat(64),
            },
        });
    };
    await prompt("first prompt");
    assert.equal(requests.length, 2, "the overflow must attempt one summarization request");

    const afterFirst = storedModelRequests(join(run.agentDir, "sessions"));
    const snapshotDirectory = join(run.agentDir, "sessions", "context", sessionId, "snapshots");
    const firstSnapshot = storedSnapshot(snapshotDirectory, afterFirst.find(record => record.link.requestOrdinal === 1)!.link.contextSnapshotRef);
    const failedSummary = afterFirst.find(record => record.link.requestOrdinal === 2);
    assert.ok(failedSummary, "the failed summary request must still have a model record");
    assert.equal(failedSummary.settlement?.state, "failed");

    await prompt("second prompt");
    const records = storedModelRequests(join(run.agentDir, "sessions"));
    const secondTurn = records.find(record => record.link.parentPromptOperationId !== afterFirst[0].link.parentPromptOperationId);
    assert.ok(secondTurn, "the second prompt must send at least one model request");
    const secondTurnSnapshot = storedSnapshot(snapshotDirectory, secondTurn.link.contextSnapshotRef);
    let ancestorId = secondTurnSnapshot.parentContextId;
    if (ancestorId === undefined) assert.fail("the second turn must keep a context parent");
    if (ancestorId !== firstSnapshot.id) {
        const compaction = storedSnapshot(snapshotDirectory, { id: ancestorId });
        assert.equal(compaction.compaction?.parentContextId, firstSnapshot.id,
            "a retried compaction must descend from the last successful context, not the failed summary");
        ancestorId = compaction.compaction?.parentContextId;
    }
    assert.equal(ancestorId, firstSnapshot.id);
    const failedSummarySnapshot = storedSnapshot(snapshotDirectory, failedSummary.link.contextSnapshotRef);
    assert.notEqual(failedSummarySnapshot.id, firstSnapshot.id);
});

function durableStopControl(owner: RootOwnerBinding, workspaceClaimId: Uuid): BoundRootControl {
    const childStop: RootChildStop = {
        schemaVersion: 1,
        state: "children-stopped",
        stoppedProcessClaimIds: [],
        unresolvedProcessClaimIds: [],
        stoppedTerminalTargets: [],
        unresolvedTerminalTargets: [],
        processRecordError: null,
    };
    const writerStop: RootWriterStop = {
        schemaVersion: 1,
        state: "writer-stopped",
        writerClaimId: workspaceClaimId,
        parentExited: true,
        exitCode: 0,
        jobEmpty: true,
        fenceError: null,
        processRecordError: null,
    };
    const ready: RootWriterReady = { schemaVersion: 1, state: "writer-ready", writerClaimId: workspaceClaimId };
    return {
        owner: structuredClone(owner),
        workspaceClaimId,
        async dispatch(input: unknown) {
            const { name, operationId } = input as { name: string; operationId: Uuid };
            if (name === "root.beginDrain") {
                // The Host has already persisted both durable receipts for this fixture, so the
                // coordinator can prove a complete stop without pretending readiness.
                const intent: RootDrainIntent = {
                    schemaVersion: 1, owner: structuredClone(owner), operationId, workspaceClaimId,
                    state: "draining", processClaimIds: [workspaceClaimId], terminalTargets: [], resourceClaimIds: [],
                    childStop: structuredClone(childStop), writerStop: structuredClone(writerStop),
                };
                return structuredClone(intent);
            }
            if (name === "root.stopChildren") return structuredClone(childStop);
            if (name === "root.readyWriter") return structuredClone(ready);
            throw new ContractError("InvalidContract");
        },
        resolveCredential: async () => { throw new ContractError("CredentialExpired", "fixture credential unavailable"); },
        dispose(): void { /* in-memory fixture */ },
    };
}

test("F09 a normal workspace stop restores the same Pi session on reopen", { timeout: 120_000 }, async (t) => {
    const requests: CapturedRequest[] = [];
    const server = createServer((request, response) => {
        void readBody(request).then(raw => {
            requests.push({ url: request.url ?? "", raw, body: JSON.parse(raw) as Record<string, any> });
            textResponse(response, requests.length === 1 ? "first answer" : "second answer");
        });
    });
    const port = await listen(server);
    t.after(() => closeServer(server));

    const caseRoot = mkdtempSync(join(workspaceRoot, "workspace-restart-"));
    const projectRoot = join(caseRoot, "project");
    const agentDir = join(caseRoot, "agent");
    mkdirSync(agentDir);
    writeProject(projectRoot);
    const { modelRuntime, model } = await createRuntime(agentDir, port);
    const loader = createWorkbenchResourceLoader({
        systemPromptSections: [{ id: "workbench", text: systemPrompt }],
    });
    const destination = { providerId: "local", endpointIdentity: `http://127.0.0.1:${port}/v1` };
    const policy: EgressPolicy = {
        id: randomUUID(),
        revision: 1,
        projectId: randomUUID(),
        mode: "allowed-destinations",
        destinations: [{ ...destination, purposes: ["chat"] }],
        allowedSourceScopes: ["project:test"],
        permissionEpoch: 1,
    };
    const egress = createModelEgressGate({
        engine: new EgressPolicyEngine(policy, [], [destination]),
        destination,
        sourceScopes: ["project:test"],
    });
    const budgetLedger = new BudgetLedger({
        directory: join(agentDir, "budget"),
        limitTokens: 1_000_000,
        pricingVersion: "pricing-test",
    });
    t.after(() => budgetLedger.close());
    const budget = createModelBudgetGate({ ledger: budgetLedger, reservedOutput: 100, safetyMargin: 10 });
    const owner: RootOwnerBinding = {
        rootId: randomUUID(),
        restoreGeneration: randomUUID(),
        ownerId: randomUUID(),
        ownerEpoch: randomUUID(),
        userSid: "S-1-5-21-9-9-9-1001",
        hostAuthorityId: randomUUID(),
        authorityEpoch: randomUUID(),
        rootClaimId: randomUUID(),
    };
    const storeBinding = { rootId: owner.rootId, restoreGeneration: owner.restoreGeneration };
    const store = SessionEventStore.create(join(agentDir, "workspace.sqlite"), storeBinding);
    const operations = WorkspaceStore.create(join(agentDir, "operations.sqlite"), storeBinding);
    t.after(() => {
        try { store.close(); } catch { /* already closed */ }
        try { operations.close(); } catch { /* already closed */ }
    });
    const sessionId = randomUUID();
    const sessionDirectory = join(agentDir, "sessions");
    const workspaceClaimId = randomUUID();
    const first = await createWorkbenchWorkspace({
        store,
        control: durableStopControl(owner, workspaceClaimId),
        ledger: workspaceRootOperationLedger(operations),
        sessionId,
        projectRoot,
        agentDir,
        modelRuntime,
        model,
        resourceLoader: loader,
        sessionDirectory,
        egress,
        budget,
    });
    t.after(() => first.workspace.close());

    const prompt = async (workspace: typeof first.workspace, text: string) => {
        const operationId = randomUUID();
        return workspace.prompt(sessionId, {
            operationId,
            prompt: text,
            submission: {
                sessionId,
                operationId,
                draftId: randomUUID(),
                draftRevision: 1,
                submittedContentDigest: "c".repeat(64),
            },
        });
    };

    await prompt(first.workspace, "first turn");
    const sessionFile = readdirSync(sessionDirectory).find(name => name.endsWith(".jsonl"));
    assert.ok(sessionFile, "the first Pi session must persist a session file");

    const outcome = await first.workspace.stopRoot({
        owner: structuredClone(owner),
        workspaceClaimId,
        operationId: randomUUID(),
    });
    assert.equal(outcome.complete, true);
    assert.deepEqual(outcome.unresolved, []);
    assert.equal(outcome.writerStop?.state, "writer-stopped");
    first.workspace.close();

    const second = await createWorkbenchWorkspace({
        store,
        control: durableStopControl(owner, workspaceClaimId),
        ledger: workspaceRootOperationLedger(operations),
        sessionId,
        projectRoot,
        agentDir,
        modelRuntime,
        model,
        resourceLoader: loader,
        sessionFile: join(sessionDirectory, sessionFile),
        egress,
        budget,
    });
    t.after(() => second.workspace.close());
    await prompt(second.workspace, "second turn");
    assert.equal(requests.length, 2);

    const snapshotDirectory = join(sessionDirectory, "context", sessionId, "snapshots");
    const snapshots = readdirSync(snapshotDirectory)
        .filter(name => name.endsWith(".context.json"))
        .map(name => storedSnapshot(snapshotDirectory, { id: name.slice(0, -".context.json".length) }));
    assert.equal(snapshots.length, 2);
    const child = snapshots.find(snapshot => snapshot.parentContextId !== undefined);
    assert.ok(child, "the reopened request must descend from the persisted head");
    const parent = snapshots.find(snapshot => snapshot.id === child.parentContextId);
    assert.ok(parent, "the restored parent snapshot must be present");
    assert.equal(parent.parentContextId, undefined, "the stopped session's root must remain the parent");
});

test("F09 restores the persisted context head after a process restart", { timeout: 120_000 }, async (t) => {
    const requests: CapturedRequest[] = [];
    const server = createServer((request, response) => {
        void readBody(request).then(raw => {
            const body = JSON.parse(raw) as Record<string, any>;
            requests.push({ url: request.url ?? "", raw, body });
            textResponse(response, requests.length === 1 ? "first answer" : "second answer");
        });
    });
    const port = await listen(server);
    t.after(() => closeServer(server));

    const caseRoot = mkdtempSync(join(workspaceRoot, "context-restart-"));
    const projectRoot = join(caseRoot, "project");
    const agentDir = join(caseRoot, "agent");
    mkdirSync(agentDir);
    writeProject(projectRoot);
    const { modelRuntime, model } = await createRuntime(agentDir, port);
    const loader = createWorkbenchResourceLoader({
        systemPromptSections: [{ id: "workbench", text: systemPrompt }],
    });
    const destination = { providerId: "local", endpointIdentity: `http://127.0.0.1:${port}/v1` };
    const policy: EgressPolicy = {
        id: randomUUID(),
        revision: 1,
        projectId: randomUUID(),
        mode: "allowed-destinations",
        destinations: [{ ...destination, purposes: ["chat"] }],
        allowedSourceScopes: ["project:test"],
        permissionEpoch: 1,
    };
    const egress = createModelEgressGate({
        engine: new EgressPolicyEngine(policy, [], [destination]),
        destination,
        sourceScopes: ["project:test"],
    });
    const sessionId = randomUUID();
    const sessionDirectory = join(agentDir, "sessions");
    const first = await createWorkbenchSession({
        sessionId,
        projectRoot,
        agentDir,
        modelRuntime,
        model,
        resourceLoader: loader,
        sessionDirectory,
        egress,
    });
    t.after(() => first.dispose());
    await first.prompt("first turn");
    const sessionFile = readdirSync(sessionDirectory).find(name => name.endsWith(".jsonl"));
    assert.ok(sessionFile, "the first Pi session must persist a session file");
    first.dispose();

    const second = await createWorkbenchSession({
        sessionId,
        projectRoot,
        agentDir,
        modelRuntime,
        model,
        resourceLoader: loader,
        sessionFile: join(sessionDirectory, sessionFile),
        egress,
    });
    t.after(() => second.dispose());
    await second.prompt("second turn");
    assert.equal(requests.length, 2);

    const snapshotDirectory = join(sessionDirectory, "context", sessionId, "snapshots");
    const snapshots = readdirSync(snapshotDirectory)
        .filter(name => name.endsWith(".context.json"))
        .map(name => storedSnapshot(snapshotDirectory, { id: name.slice(0, -".context.json".length) }));
    assert.equal(snapshots.length, 2);
    assert.ok(snapshots.every(snapshot => snapshot.sessionId === sessionId));
    const child = snapshots.find(snapshot => snapshot.parentContextId !== undefined);
    assert.ok(child, "the restarted request must descend from the persisted head");
    const parent = snapshots.find(snapshot => snapshot.id === child.parentContextId);
    assert.ok(parent, "the restored parent snapshot must be present");
    assert.equal(parent.parentContextId, undefined, "the restored head must be the original root");
});

test("F09 cancellation at tool-start blocks the tool body and the next model request", { timeout: 120_000 }, async (t) => {
    const requests: CapturedRequest[] = [];
    const server = createServer((request, response) => {
        void readBody(request).then(raw => {
            const body = JSON.parse(raw) as Record<string, any>;
            requests.push({ url: request.url ?? "", raw, body });
            if (requests.length === 1) {
                toolCallResponse(response, "project_read", "call_cancel_body", JSON.stringify({ path: "hello.txt" }));
            } else {
                textResponse(response, "cancel did not win");
            }
        });
    });
    const port = await listen(server);
    t.after(() => closeServer(server));
    const run = await startRun(port, "cancel-tool-body");
    t.after(() => run.session.dispose());

    const events: SessionEventInput[] = [];
    let cancelPromise: Promise<void> | undefined;
    run.session.subscribe(event => {
        events.push(event);
        if (event.kind === "tool-start" && cancelPromise === undefined) {
            cancelPromise = run.session.cancel();
        }
    });

    const promptPromise = run.session.prompt("read hello.txt");
    promptPromise.catch(() => {});
    await withTimeout(promptPromise.catch(() => undefined), 60_000, "cancelled prompt");
    if (cancelPromise !== undefined) await withTimeout(cancelPromise, 30_000, "cancel promise");
    assert.equal(requests.length, 1, "cancellation must not send a follow-up model request");
    const settled = eventsOfKind(events, "settled") as unknown as MappedSettled[];
    assert.equal(settled.length, 1);
    assert.equal(settled[0].payload.receipt.state, "cancelled");
    const toolResult = run.session.getMessages().find(message => message.role === "toolResult");
    assert.ok(toolResult, "Pi must record one paired failure result");
    assert.doesNotMatch(JSON.stringify(toolResult.content), /hello world/u,
        "the cancelled tool body must not read the project file");
});

const backupWriterIds = ["content", "operation-journal", "pi-session", "session-events", "workspace-store"];

async function backupWorkspace(t: TestContext, port: number) {
    const directory = mkdtempSync(join(workspaceRoot, "workbench-backup-"));
    const projectRoot = join(directory, "project");
    const agentDir = join(directory, "agent");
    const dataRoot = join(directory, "data");
    const sessionDirectory = join(dataRoot, "sessions");
    mkdirSync(agentDir);
    mkdirSync(join(dataRoot, "workspace"), { recursive: true });
    mkdirSync(sessionDirectory);
    writeProject(projectRoot);
    const owner: RootOwnerBinding = {
        rootId: randomUUID(), restoreGeneration: randomUUID(), ownerId: randomUUID(), ownerEpoch: randomUUID(),
        userSid: "S-1-5-21-9-9-9-1001", hostAuthorityId: randomUUID(), authorityEpoch: randomUUID(), rootClaimId: randomUUID(),
    };
    const binding = { rootId: owner.rootId, restoreGeneration: owner.restoreGeneration, userSid: owner.userSid };
    const store = SessionEventStore.create(join(dataRoot, "workspace", "events.sqlite"), binding);
    t.after(() => store.close());
    const workspaceStore = WorkspaceStore.create(join(dataRoot, "workspace", "store.sqlite"), binding);
    t.after(() => workspaceStore.close());
    const contentStore = ContentStore.create(join(dataRoot, "content"));
    t.after(() => contentStore.close());
    const budgetLedger = new BudgetLedger({ directory: join(agentDir, "budget"), limitTokens: 1_000_000, pricingVersion: "pricing-test" });
    t.after(() => budgetLedger.close());
    const identity = capturePathIdentity(dataRoot);
    assert.ok(identity);
    const sourceRootIdentity: DataRootIdentity = { schemaVersion: 1, rootId: owner.rootId, ...identity };
    const destination = { providerId: "local", endpointIdentity: `http://127.0.0.1:${port}/v1` };
    const policy: EgressPolicy = {
        id: randomUUID(), revision: 1, projectId: randomUUID(), mode: "allowed-destinations",
        destinations: [{ ...destination, purposes: ["chat"] }], allowedSourceScopes: ["project:test"], permissionEpoch: 1,
    };
    const decisions: EgressDecision[] = [];
    const { modelRuntime, model } = await createRuntime(agentDir, port);
    const options = {
        projectRoot, agentDir, sessionDirectory, modelRuntime, model, store,
        control: durableStopControl(owner, randomUUID()),
        resourceLoader: createWorkbenchResourceLoader({ systemPromptSections: [{ id: "workbench", text: systemPrompt }] }),
        egress: createModelEgressGate({
            engine: new EgressPolicyEngine(policy, [], [destination]), destination, sourceScopes: ["project:test"],
            persist: decision => decisions.push(decision),
        }),
        budget: createModelBudgetGate({ ledger: budgetLedger, reservedOutput: 100, safetyMargin: 10 }),
        backup: {
            sourceRootIdentity, workspaceStore, contentStore, stateDirectory: join(directory, "backup-state"),
            permission: { permissionEpoch: 1, policyDigest: "a".repeat(64), revokedSources: [] as string[] },
            productVersion: "test-product", runtimeVersion: "test-runtime",
        },
    };
    const scope = {
        rootId: owner.rootId, selectedDomains: ["workspace", "content", "sessions"], selectedProjectIds: [],
        sourceInclusion: ["workspace", "content", "sessions"], externalReferencePolicy: "reference-only" as const,
    };
    return { directory, sessionDirectory, binding, options, scope, decisions, contentStore };
}

test("F10 AP13.05 a real workbench backup freezes the Pi transcript and sealed content", { timeout: 30_000 }, async (t) => {
    let requests = 0;
    const server = createServer((_request, response) => {
        if (++requests === 1) toolCallResponse(response, "project_read", "call_backup_transcript", JSON.stringify({ path: "hello.txt" }));
        else textResponse(response, "backup transcript answer");
    });
    const port = await listen(server);
    t.after(() => closeServer(server));
    const f = await backupWorkspace(t, port);
    const { workspace, session } = await createWorkbenchWorkspace(f.options);
    t.after(() => workspace.close());
    const bytes = Buffer.from("sealed workbench attachment bytes", "utf8");
    const contentRef = f.contentStore.put(bytes, { mimeType: "text/plain", sourceId: randomUUID(), sourceRevision: "backup-test" });

    const operationId = randomUUID();
    const prompt = "read hello.txt";
    const { receipt: turn } = await workspace.prompt(session.sessionId, {
        operationId, prompt,
        submission: { sessionId: session.sessionId, operationId, draftId: randomUUID(), draftRevision: 1, submittedContentDigest: "a".repeat(64) },
    });
    assert.equal(turn.state, "succeeded");
    assert.equal(requests, 2);
    assert.equal(f.decisions.length, 2);
    const transcript = readdirSync(f.sessionDirectory).find(name => name.endsWith(".jsonl"));
    assert.ok(transcript, "the real Pi SDK must persist a transcript");
    const authoritative = readFileSync(join(f.sessionDirectory, transcript));
    const end = authoritative.lastIndexOf(0x0a);
    assert.ok(end >= 0);

    const target = join(f.directory, "backup-target");
    const plan = workspace.previewBackup({ scope: f.scope, target: { path: target } });
    assert.equal(existsSync(target), false, "preview must not create the target");
    assert.deepEqual(plan.writers, backupWriterIds);
    const receipt = workspace.createBackup({ planId: plan.id, planHash: plan.planHash });
    assert.equal(receipt.state, "committed");
    const { manifest, manifestHash } = readCommittedManifest(receipt.manifestPath);
    assert.equal(manifestHash, receipt.completeManifestHash);
    assert.deepEqual(manifest.checkpointSet.map(writer => writer.writerId).sort(), backupWriterIds);
    assert.ok(manifest.checkpointSet.every(writer => writer.flushAcknowledged));
    const transcriptPath = `writers/pi-session/pi/${transcript}`;
    const blobPath = `writers/content/blobs/${contentRef.digest}`;
    const output = dirname(receipt.manifestPath);
    const backedTranscript = readFileSync(join(output, transcriptPath));
    assert.deepEqual(backedTranscript, authoritative.subarray(0, end + 1));
    assert.match(backedTranscript.toString("utf8"), /read hello\.txt/u);
    assert.deepEqual(readFileSync(join(output, blobPath)), bytes);
    assert.equal(manifest.files.find(file => file.relativePath === blobPath)?.hash, contentRef.digest);
});

test("F10 AP13.05 backup refuses foreign writers, a replaced source and new work after drain", { timeout: 30_000 }, async (t) => {
    const server = createServer((_request, response) => { response.writeHead(500).end(); });
    const port = await listen(server);
    t.after(() => closeServer(server));
    const f = await backupWorkspace(t, port);
    const { workspace } = await createWorkbenchWorkspace(f.options);
    t.after(() => workspace.close());
    const foreignDirectory = join(f.directory, "foreign");
    mkdirSync(foreignDirectory);
    const foreignStore = WorkspaceStore.create(join(foreignDirectory, "store.sqlite"), f.binding);
    t.after(() => foreignStore.close());
    const identities = {
        ...f.options.backup.sourceRootIdentity, rootId: randomUUID(),
    };
    await assert.rejects(createWorkbenchWorkspace({ ...f.options, backup: { ...f.options.backup, sourceRootIdentity: identities } }),
        { code: "OwnerIdentityMismatch" });
    await assert.rejects(createWorkbenchWorkspace({
        ...f.options, ledger: workspaceRootOperationLedger(foreignStore),
    }), { code: "InvalidContract" });
    await assert.rejects(createWorkbenchWorkspace({ ...f.options, backup: { ...f.options.backup, workspaceStore: foreignStore } }),
        { code: "OwnerIdentityMismatch" });
    await assert.rejects(createWorkbenchWorkspace({ ...f.options, sessionDirectory: foreignDirectory }), { code: "OwnerIdentityMismatch" });
    assert.deepEqual(readdirSync(foreignDirectory).filter(name => name.endsWith(".jsonl")), []);
    const nestedConfig = join(f.sessionDirectory, "config");
    mkdirSync(nestedConfig);
    await assert.rejects(createWorkbenchWorkspace({ ...f.options, agentDir: nestedConfig }), { code: "OwnerIdentityMismatch" });
    rmdirSync(nestedConfig);

    const target = join(f.directory, "backup-target");
    const request = { scope: f.scope, target: { path: target } };
    assert.throws(() => workspace.previewBackup({ ...request, scope: { ...f.scope, rootId: randomUUID() } }), { code: "InvalidInput" });
    assert.throws(() => workspace.previewBackup({ ...request, target: { path: f.sessionDirectory } }), { code: "InvalidInput" });
    const alias = join(f.directory, "root-alias");
    symlinkSync(dirname(f.sessionDirectory), alias, process.platform === "win32" ? "junction" : "dir");
    const aliasedTarget = join(alias, "sessions", "backup");
    assert.throws(() => workspace.previewBackup({ ...request, target: { path: aliasedTarget } }), { code: "InvalidInput" });
    assert.equal(existsSync(join(f.sessionDirectory, "backup")), false);
    const plan = workspace.previewBackup(request);
    const command = { planId: plan.id, planHash: plan.planHash };
    const original = `${f.sessionDirectory}-original`;
    renameSync(f.sessionDirectory, original);
    mkdirSync(f.sessionDirectory);
    try {
        assert.throws(() => workspace.createBackup(command), { code: "BackupCheckpointUnavailable" });
        assert.equal(existsSync(target), false, "a replacement Pi directory must not be published as the same source");
    } finally {
        rmdirSync(f.sessionDirectory);
        renameSync(original, f.sessionDirectory);
    }

    const other = await backupWorkspace(t, port);
    const { workspace: otherWorkspace } = await createWorkbenchWorkspace({
        ...other.options,
        backup: { ...other.options.backup, stateDirectory: f.options.backup.stateDirectory },
    });
    t.after(() => otherWorkspace.close());
    assert.throws(() => otherWorkspace.createBackup(command), { code: "OwnerIdentityMismatch" });
    assert.equal(existsSync(target), false, "a persisted plan cannot capture another root's writers");

    const stop = workspace.stopRoot({
        owner: f.options.control.owner, workspaceClaimId: f.options.control.workspaceClaimId, operationId: randomUUID(),
    });
    assert.throws(() => workspace.previewBackup(request), { code: "ResourceBusy" });
    assert.throws(() => workspace.createBackup(command), { code: "ResourceBusy" });
    assert.equal(existsSync(target), false, "the fenced create must leave the target absent");
    assert.equal((await stop).complete, true, "the test Host receipts and the shared F05 ledger allow the drain to complete");
});

test("scripted Pi receiver round-trips firmware_inspect result and provenance", { timeout: 120_000 }, async (t) => {
    const fixtureBytes = minimalElf32();
    const fixtureSha256 = createHash("sha256").update(fixtureBytes).digest("hex");
    const requests: CapturedRequest[] = [];
    const server = createServer((request, response) => {
        void readBody(request).then(raw => {
            const body = JSON.parse(raw) as Record<string, any>;
            requests.push({ url: request.url ?? "", raw, body });
            if (requests.length === 1) {
                toolCallResponse(response, "firmware_inspect", "call_fw_1", JSON.stringify({ path: "fw/app.elf" }));
            } else {
                const toolMessages = (body.messages as Array<Record<string, any>>).filter(message => message.role === "tool");
                const toolText = String(toolMessages[0]?.content ?? "");
                const parsed = JSON.parse(toolText) as {
                    provenance?: { sha256?: string; sizeBytes?: number; path?: string };
                    machine?: number;
                    entryPoint?: string;
                    format?: string;
                };
                textResponse(response, `firmware inspected machine=${String(parsed.machine)} entryPoint=${String(parsed.entryPoint)} sha256=${String(parsed.provenance?.sha256)}`);
            }
        });
    });
    const port = await listen(server);
    t.after(() => closeServer(server));
    const run = await startRun(port, "ap02-01-firmware-roundtrip");
    t.after(() => run.session.dispose());
    mkdirSync(join(run.projectRoot, "fw"), { recursive: true });
    writeFileSync(join(run.projectRoot, "fw", "app.elf"), fixtureBytes);

    const finalText = await run.session.prompt("inspect fw/app.elf", {
        attemptId: randomUUID(),
        operationId: randomUUID(),
    });

    assert.equal(requests.length, 2);
    assert.deepEqual(requests.map(request => request.url), ["/v1/chat/completions", "/v1/chat/completions"]);
    const declaredTools = (requests[0].body.tools as Array<{ function?: { name?: string }; name?: string }>)
        .map(tool => tool.function?.name ?? tool.name);
    assert.equal(declaredTools.includes("firmware_inspect"), true, "firmware_inspect must be declared to model");

    const secondToolMessages = (requests[1].body.messages as Array<Record<string, any>>).filter(message => message.role === "tool");
    assert.equal(secondToolMessages.length, 1);
    assert.equal(secondToolMessages[0].tool_call_id, "call_fw_1");
    const toolResult = JSON.parse(String(secondToolMessages[0].content)) as {
        toolCallId: string;
        format: string;
        machine: number;
        entryPoint: string;
        provenance: { sha256: string; sizeBytes: number; path: string };
    };
    assert.equal(toolResult.toolCallId, "call_fw_1");
    assert.equal(toolResult.format, "elf");
    assert.equal(toolResult.machine, 40);
    assert.equal(toolResult.entryPoint, "0x1000");
    assert.deepEqual(toolResult.provenance, {
        sha256: fixtureSha256,
        sizeBytes: fixtureBytes.byteLength,
        path: "fw/app.elf",
    });

    assert.equal(finalText, `firmware inspected machine=40 entryPoint=0x1000 sha256=${fixtureSha256}`);
    assert.equal(run.session.getLastAssistantText(), finalText);

    const messages = run.session.getMessages();
    assert.ok(messages.some(message => message.role === "toolResult" && message.toolCallId === "call_fw_1"));
    assert.ok(messages.some(message => message.role === "assistant"));
});
