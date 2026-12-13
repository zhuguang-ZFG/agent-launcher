// F09 工作台 Pi 会话：固定 vendor SDK、显式会话目录/文件、零发现资源、只有显式只读工具，
// SDK 事件经 F07 映射为 SessionEventInput；同会话单在途 prompt，busy 直接拒绝而不排队。

import { randomUUID } from "node:crypto";
import { existsSync, mkdirSync, realpathSync, statSync } from "node:fs";
import { basename, dirname, isAbsolute, join, relative, resolve, sep } from "node:path";
import { canonicalDigest, canonicalize, ContractError, validateContract } from "../../contracts/src/index.ts";
import type {
    ContentRef, ContextSnapshot, ImmutableReference, ModelRequestLink, OperationErrorCode, OperationReceipt, Sha256, Uuid,
} from "../../contracts/src/index.ts";
import { deriveModelChildOperationId, mapRuntimeEvent } from "../../workspace-service/src/runtime-events.ts";
import type { RuntimeEvent } from "../../workspace-service/src/runtime-events.ts";
import type { SessionEventInput } from "../../workspace-service/src/events.ts";
import { ModelRequestLedger, requestDigestOf } from "./model-requests.ts";
import type { ModelRequestOutcome } from "./model-requests.ts";
import type { ModelEgressGate } from "./model-egress.ts";
import type { ModelBudgetGate } from "./model-budget.ts";
import type { BudgetUsage } from "../../workspace-service/src/budgets/ledger.ts";
import { ContentStore } from "../../workspace-service/src/content/store.ts";
import type { ContentRecord } from "../../workspace-service/src/content/store.ts";
import { ContextService } from "./context/prepare.ts";
import { digestValue, sha256Hex } from "./context/manifest.ts";
import { freezeModelContext, persistContextSnapshot, restoreContextSnapshotHead } from "./model-context.ts";
import { loadPiSdk } from "./sdk.ts";
import type { PiAgentMessage, PiAgentSession, PiResourceLoader, PiSessionEvent, PiToolDefinition } from "./sdk.ts";
import { boundAssistantText, realProjectRoot } from "./tools/read.ts";
import { ToolCallAdmission } from "./tools/bridge.ts";

const maxPathLength = 4096;
const maxPromptLength = 1024 * 1024;
const maxTools = 64;
const maxDetailLength = 512;
const contextReservedOutput = 2048;
const contextSafetyMargin = 512;
const toolNamePattern = /^[a-z][a-z0-9._-]{0,63}$/u;
/** 即使调用方传入同名 custom tool，也不允许冒充这些内置能力。 */
const forbiddenToolNames = new Set([
    "bash", "edit", "write", "read", "find", "grep", "ls", "apply_patch", "multi_edit", "glob", "shell",
]);

const thinkingLevels = new Set(["off", "minimal", "low", "medium", "high", "xhigh", "max"]);

const openAiCompletionsApi = "openai-completions";
const openAiSseDone = "[DONE]";

function isOpenAiSseDoneLine(line: string): boolean {
    const payload = /^data:[ \t]?(.*)$/u.exec(line);
    return payload !== null && payload[1].trim() === openAiSseDone;
}

/**
 * OpenAI-compatible SSE must end with `data: [DONE]`. EOF alone is not a terminal:
 * a truncated stream can carry `finish_reason=tool_calls`, and Pi would otherwise treat
 * that unverified frame as an executable tool contract.
 */
class OpenAiSseTerminalGuard {
    #decoder = new TextDecoder();
    #buffer = "";
    #sawDone = false;

    transform(chunk: Uint8Array, controller: { enqueue(value: Uint8Array): void }): void {
        this.#buffer += this.#decoder.decode(chunk, { stream: true });
        this.#consumeLines();
        controller.enqueue(chunk);
    }

    flush(controller: { error(reason?: unknown): void }): void {
        this.#buffer += this.#decoder.decode();
        this.#consumeLines();
        if (this.#buffer.length > 0 && isOpenAiSseDoneLine(this.#buffer.replace(/\r$/u, ""))) {
            this.#sawDone = true;
        }
        if (!this.#sawDone) {
            controller.error(new Error("OpenAI stream ended without [DONE]"));
        }
    }

    #consumeLines(): void {
        let newline = this.#buffer.indexOf("\n");
        while (newline >= 0) {
            const line = this.#buffer.slice(0, newline).replace(/\r$/u, "");
            this.#buffer = this.#buffer.slice(newline + 1);
            if (isOpenAiSseDoneLine(line)) this.#sawDone = true;
            newline = this.#buffer.indexOf("\n");
        }
    }
}

/** Only OpenAI-compatible streaming responses get the stricter terminal; other providers have their own framing. */
function withOpenAiTerminalGuard(model: unknown, options: unknown): unknown {
    if (model === null || typeof model !== "object" || Reflect.get(model, "api") !== openAiCompletionsApi) {
        return options;
    }
    const source = options !== null && typeof options === "object" ? options : {};
    const configuredFetch = Reflect.get(source, "fetch");
    const fetchImpl = typeof configuredFetch === "function" ? configuredFetch : globalThis.fetch;
    if (typeof fetchImpl !== "function") return options;
    const guardedFetch = async (input: unknown, init?: unknown): Promise<unknown> => {
        const response = await (fetchImpl as (input: unknown, init?: unknown) => Promise<unknown>)(input, init);
        if (response === null || typeof response !== "object") return response;
        if (Reflect.get(response, "ok") !== true) return response;
        const body = Reflect.get(response, "body");
        if (body === null || typeof body !== "object") return response;
        const guardedBody = (body as { pipeThrough(stream: unknown): unknown })
            .pipeThrough(new TransformStream(new OpenAiSseTerminalGuard()));
        const original = response as Response;
        return new Response(guardedBody as ReadableStream, {
            status: original.status,
            statusText: original.statusText,
            headers: original.headers,
        });
    };
    return Object.assign({}, source, { fetch: guardedFetch });
}

export interface WorkbenchAgentSessionOptions {
    /**
     * Stable F07 identity. A restart must pass the original id so the persisted context head
     * (stored under context/<sessionId>) belongs to this session; omitted creates a new id.
     */
    sessionId?: Uuid;
    /** 物理项目根；工具只能读其真实路径以内。 */
    projectRoot: string;
    /** 显式隔离的 agent 目录（模型配置、认证、会话），不得位于项目根内。 */
    agentDir: string;
    /** 必需的 SDK ModelRuntime；调用方须先经 F08 装配。 */
    modelRuntime: unknown;
    /** SDK 模型描述符（provider/id/baseUrl 等）。 */
    model: unknown;
    resourceLoader: PiResourceLoader;
    customTools: PiToolDefinition[];
    /** 与 sessionFile 二选一。 */
    sessionDirectory?: string;
    /** 与 sessionDirectory 二选一；缺省文件由 SDK 在显式路径惰性创建。 */
    sessionFile?: string;
    thinkingLevel?: string;
    /** F08 model-send gate; product assembly must provide one, low-level tests may omit it. */
    egress?: ModelEgressGate;
    /** F08 budget gate; when present every allocated model request reserves before sending. */
    budget?: ModelBudgetGate;
    /** F08 Pi compaction thresholds; defaults to Pi's in-memory settings with compaction enabled. */
    compaction?: WorkbenchCompactionOptions;
}

export interface WorkbenchCompactionOptions {
    /** Tokens reserved for the next reply before compaction triggers. */
    reserveTokens?: number;
    /** Recent conversation tokens kept verbatim after compaction. */
    keepRecentTokens?: number;
}

export interface WorkbenchModeBinding {
    /** Mode binding frozen at prompt admission; the mid-turn gate compares it with the current projection. */
    bindingRef: ImmutableReference;
    revision: number;
}

export interface WorkbenchPromptIdentity {
    /** SessionService 分配的尝试身份。 */
    attemptId: Uuid;
    /** SessionService 分配的父 prompt 操作身份。 */
    operationId: Uuid;
    /** 当前输入准入代际；缺省按 0 记录，真实会话由 SessionService 提供。 */
    admissionEpoch?: number;
    /** 准入时冻结的模式绑定；两者必须同时出现。 */
    modeBindingRef?: ImmutableReference;
    modeRevision?: number;
}

export interface WorkbenchAgentSession {
    readonly sessionId: Uuid;
    /** 运行一轮文本 prompt，返回最终 assistant 文本；busy 时同步抛 OperationConflict。 */
    prompt(text: string, identity?: WorkbenchPromptIdentity): Promise<string>;
    /** 停止当前轮并等待 SDK 空闲；不改写为后续队列。 */
    cancel(): Promise<void>;
    dispose(): void;
    getMessages(): readonly PiAgentMessage[];
    getActiveToolNames(): string[];
    getLastAssistantText(): string | undefined;
    /** 订阅经 mapRuntimeEvent 映射后的 F07 SessionEventInput。 */
    subscribe(listener: (event: SessionEventInput) => void): () => void;
    /**
     * Install the current-mode projection used before every tool execution and model request.
     * The callback throws ModeBindingStale/ModeUnavailable; the session then blocks the old turn.
     */
    setModeGuard?(guard: (binding: WorkbenchModeBinding) => void): void;
}

interface ActiveAttempt {
    attemptId: Uuid;
    parentPromptOperationId: Uuid;
    admissionEpoch: number;
    requestOrdinal: number;
    cancelRequested: boolean;
    agentSettled: boolean;
    agentAborted: boolean;
    settled: boolean;
    failure?: unknown;
    modeBinding?: WorkbenchModeBinding;
    modeFailure?: ContractError;
    /** Set when the prompt carries a mode binding; the bridge runs it before every model send. */
    guard?: () => void;
    toolOperations: Map<string, { operationId: Uuid; sourceModelOperationId: Uuid }>;
}

/** A per-session tool latch: once the frozen mode binding goes stale, no tool body may run. */
class ToolExecutionGate {
    #blocked?: ContractError;
    #currentGuard?: () => void;
    #callGuard?: (toolCallId: string) => void;
    #recordResult?: (toolCallId: string, result: unknown) => void;
    #recordFailure?: (toolCallId: string, error: unknown) => void;

    block(error: ContractError): void {
        this.#blocked ??= error;
    }

    assert(toolCallId?: string): void {
        if (this.#blocked !== undefined) throw this.#blocked;
        // Re-resolve the active mode binding synchronously at the execution boundary. The Pi
        // `tool_execution_start` event is advisory: subscribers may advance the revision before
        // the tool body reaches `execute`.
        this.#currentGuard?.();
        if (this.#callGuard === undefined) return;
        if (toolCallId === undefined) {
            throw new ContractError("PermissionDenied", "tool execution requires an admitted tool call id");
        }
        this.#callGuard(toolCallId);
    }

    setCurrentGuard(guard: (() => void) | undefined): void {
        this.#currentGuard = guard;
    }

    setCallGuard(guard: ((toolCallId: string) => void) | undefined): void {
        this.#callGuard = guard;
    }

    setResultRecorder(recorder: (toolCallId: string, result: unknown) => void): void {
        this.#recordResult = recorder;
    }

    recordResult(toolCallId: string, result: unknown): void {
        this.#recordResult?.(toolCallId, result);
    }

    setFailureRecorder(recorder: (toolCallId: string, error: unknown) => void): void {
        this.#recordFailure = recorder;
    }

    recordFailure(toolCallId: string, error: unknown): void {
        this.#recordFailure?.(toolCallId, error);
    }

    reset(): void {
        this.#blocked = undefined;
    }
}

function contentRefOf(record: ContentRecord): ContentRef {
    return {
        artifactId: record.artifactId,
        digest: record.digest,
        mimeType: record.mimeType,
        byteLength: record.byteLength,
        sourceId: record.sourceId,
        sourceRevision: record.sourceRevision,
        ...(record.range === undefined ? {} : { range: structuredClone(record.range) }),
        ...(record.derivedFrom === undefined ? {} : { derivedFrom: structuredClone(record.derivedFrom) }),
    };
}

function invalid(message: string): never {
    throw new ContractError("InvalidInput", message);
}

function requiredString(value: unknown, label: string, maxLength = maxPathLength): string {
    if (typeof value !== "string" || value.length === 0 || value.length > maxLength) {
        return invalid(`${label} must be a bounded non-empty string`);
    }
    return value;
}

function isWithin(root: string, target: string): boolean {
    const rel = relative(root, target);
    if (rel.length === 0) return true;
    if (isAbsolute(rel) || rel === ".." || rel.startsWith(".." + sep)) return false;
    return rel !== "..";
}

interface PhysicalPath {
    path: string;
    exists: boolean;
}

function physicalPath(value: unknown, label: string, kind: "directory" | "file"): PhysicalPath {
    const requested = resolve(requiredString(value, label));
    if (existsSync(requested)) {
        const real = realpathSync.native(requested);
        const stats = statSync(real);
        if (kind === "directory" && !stats.isDirectory()) invalid(`${label} must be a directory`);
        if (kind === "file" && !stats.isFile()) invalid(`${label} must be a file`);
        return { path: real, exists: true };
    }
    const parent = resolve(dirname(requested));
    if (!existsSync(parent)) invalid(`${label} parent directory must exist`);
    const parentReal = realpathSync.native(parent);
    if (!statSync(parentReal).isDirectory()) invalid(`${label} parent must be a directory`);
    return { path: resolve(parentReal, basename(requested)), exists: false };
}

interface SessionStorage {
    readonly agentDir: string;
    readonly sessionDirectory: string;
}

function assertBackupStorage(storage: SessionStorage, backupDirectory: string): void {
    if (relative(backupDirectory, storage.sessionDirectory) !== "" || isWithin(backupDirectory, storage.agentDir)) {
        throw new ContractError("OwnerIdentityMismatch", "Pi session storage must match the backup directory and exclude agent configuration");
    }
}

function validateResourceLoader(value: unknown): PiResourceLoader {
    if (value === null || typeof value !== "object" || Array.isArray(value)) {
        invalid("resourceLoader is required");
    }
    const methods = [
        "getExtensions", "getSkills", "getPrompts", "getThemes", "getAgentsFiles", "getSystemPrompt",
        "getSystemPromptSource", "getAppendSystemPrompt", "getAppendSystemPromptSources", "extendResources", "reload",
    ] as const;
    for (const method of methods) {
        if (typeof (value as Record<string, unknown>)[method] !== "function") {
            invalid(`resourceLoader.${method} must be a function`);
        }
    }
    return value as PiResourceLoader;
}

function validateTools(value: unknown): PiToolDefinition[] {
    if (!Array.isArray(value) || value.length === 0 || value.length > maxTools) {
        invalid("customTools must be a non-empty bounded array");
    }
    const names = new Set<string>();
    const tools: PiToolDefinition[] = [];
    for (const raw of value) {
        if (raw === null || typeof raw !== "object" || Array.isArray(raw)) invalid("each custom tool must be an object");
        const tool = raw as Partial<PiToolDefinition> & Record<string, unknown>;
        if (typeof tool.name !== "string" || !toolNamePattern.test(tool.name)) invalid("custom tool name is invalid");
        if (names.has(tool.name)) invalid("custom tool names must be unique");
        if (forbiddenToolNames.has(tool.name)) invalid(`custom tool name "${tool.name}" is reserved for built-in tools`);
        names.add(tool.name);
        requiredString(tool.label, `custom tool ${tool.name} label`, 128);
        requiredString(tool.description, `custom tool ${tool.name} description`, 4096);
        if (tool.parameters === null || typeof tool.parameters !== "object" || Array.isArray(tool.parameters)) {
            invalid(`custom tool ${tool.name} parameters must be a JSON Schema object`);
        }
        if (typeof tool.execute !== "function") invalid(`custom tool ${tool.name} execute must be a function`);
        tools.push(tool as PiToolDefinition);
    }
    return tools;
}

function validateModel(value: unknown): void {
    if (value === null || typeof value !== "object" || Array.isArray(value)) {
        invalid("model must be the SDK model descriptor");
    }
    const model = value as { id?: unknown; provider?: unknown };
    if (typeof model.id !== "string" || model.id.length === 0) invalid("model.id is required");
    if (typeof model.provider !== "string" || model.provider.length === 0) invalid("model.provider is required");
}

function assistantText(message: PiAgentMessage): string {
    const content = message.content;
    if (typeof content === "string") return content;
    if (!Array.isArray(content)) return "";
    const parts: string[] = [];
    for (const block of content) {
        if (block !== null && typeof block === "object" && block.type === "text" && typeof block.text === "string") {
            parts.push(block.text);
        }
    }
    return parts.join("");
}

function failureMessage(error: unknown, fallback = "the prompt failed"): string {
    if (error instanceof ContractError) return error.message.slice(0, maxDetailLength);
    if (error instanceof Error && typeof error.message === "string") return error.message.slice(0, maxDetailLength);
    return fallback;
}

function modeFailureCode(error: ContractError): OperationErrorCode {
    return error.code === "ModeUnavailable" ? "ModeUnavailable" : "ModeBindingStale";
}

function uuidFromDigest(digest: Sha256): Uuid {
    return `${digest.slice(0, 8)}-${digest.slice(8, 12)}-${digest.slice(12, 16)}-${digest.slice(16, 20)}-${digest.slice(20, 32)}`;
}

function digestOf(value: unknown): Sha256 {
    // 模型消息可能带 undefined 字段或非枚举品牌；JSON 往返后再做规范摘要。
    const text = JSON.stringify(value);
    if (typeof text !== "string") invalid("value cannot be represented as JSON");
    return canonicalDigest(text);
}

function messagesOf(context: unknown): unknown[] {
    if (context === null || typeof context !== "object") return [];
    const messages = Reflect.get(context, "messages");
    return Array.isArray(messages) ? messages : [];
}

function systemMessagesOf(context: unknown): unknown[] {
    return messagesOf(context).filter(message => {
        if (message === null || typeof message !== "object") return false;
        return Reflect.get(message, "role") === "system";
    });
}

function stopReasonOf(value: unknown): string | undefined {
    if (value === null || typeof value !== "object") return undefined;
    const reason = Reflect.get(value, "stopReason");
    return typeof reason === "string" ? reason : undefined;
}

/** 只接受 SDK 报告的精确 token 用量；缺失或非法时保留为 unknown，不伪造结算。 */
function usageOf(value: unknown): BudgetUsage {
    if (value === null || typeof value !== "object") return { outcome: "unknown" };
    const usage = Reflect.get(value, "usage");
    if (usage === null || typeof usage !== "object") return { outcome: "unknown" };
    const input = Reflect.get(usage, "input");
    const output = Reflect.get(usage, "output");
    if (!Number.isSafeInteger(input) || input < 0 || !Number.isSafeInteger(output) || output < 0) {
        return { outcome: "unknown" };
    }
    return { outcome: "exact", inputTokens: input, outputTokens: output, billingUnit: "token" };
}

interface ModelRequestAttempt {
    readonly attemptId: Uuid;
    readonly parentPromptOperationId: Uuid;
    readonly admissionEpoch: number;
    /** Runs before every model send; a stale mode binding stops the request before allocation. */
    readonly guard?: () => void;
}

type ModelEgressDecision = ReturnType<ModelEgressGate["authorize"]>;

interface AllocatedModelRequest {
    link: ModelRequestLink;
    manifestDigest: Sha256;
    decision?: ModelEgressDecision;
    snapshot?: ContextSnapshot;
}

/**
 * F09 模型请求子操作桥：在每次模型发送前按当前 prompt 身份持久分配序号/ID/冻结摘要，
 * 发送结果（含取消）再按权威终态结清；未进入 prompt 的调用直接透传。
 */
class ModelRequestBridge {
    readonly #directory: string;
    readonly #egress?: ModelEgressGate;
    readonly #budget?: ModelBudgetGate;
    readonly #bindings = new Map<string, ImmutableReference>();
    readonly #settled = new Set<Uuid>();
    readonly #reserved = new Set<Uuid>();
    readonly #pending = new Set<Promise<void>>();
    #ledger?: ModelRequestLedger;
    #attempt?: ModelRequestAttempt;
    #sessionId?: Uuid;
    #content?: ContentStore;
    #contextService?: ContextService;
    #lastSnapshot?: ContextSnapshot;
    /** Last persisted snapshot survives prompt scopes so the next turn keeps its lineage. */
    #contextHead?: ContextSnapshot;
    #compactionParent?: ContextSnapshot;
    #cancelled = false;
    #admittedToolCalls?: ReadonlySet<string>;
    #failure?: unknown;
    #closing = false;

    constructor(directory: string, egress?: ModelEgressGate, budget?: ModelBudgetGate) {
        this.#directory = directory;
        this.#egress = egress;
        this.#budget = budget;
    }

    begin(sessionId: Uuid, attempt: ModelRequestAttempt): void {
        if (this.#attempt !== undefined) {
            throw new ContractError("OperationConflict", "a model request scope is already active");
        }
        mkdirSync(this.#directory, { recursive: true });
        this.#ledger = new ModelRequestLedger({
            directory: this.#directory,
            sessionId,
            attemptId: attempt.attemptId,
            parentPromptOperationId: attempt.parentPromptOperationId,
        });
        this.#attempt = attempt;
        this.#sessionId = sessionId;
        this.#failure = undefined;
        this.#closing = false;
        this.#settled.clear();
        this.#reserved.clear();
        this.#compactionParent = undefined;
        this.#cancelled = false;
        this.#admittedToolCalls = undefined;
        if (this.#egress !== undefined) {
            const contentDirectory = join(this.#directory, "context", sessionId);
            try {
                mkdirSync(join(this.#directory, "context"), { recursive: true });
                this.#content = existsSync(join(contentDirectory, "blobs"))
                    ? ContentStore.open(contentDirectory)
                    : ContentStore.create(contentDirectory);
                this.#contextService = new ContextService(this.#content);
                if (this.#contextHead === undefined) {
                    this.#contextHead = restoreContextSnapshotHead(
                        join(contentDirectory, "snapshots"), sessionId, this.#content,
                    );
                }
            } catch (error) {
                try { this.#content?.close(); } catch { /* keep the restore failure */ }
                this.#content = undefined;
                this.#contextService = undefined;
                this.#contextHead = undefined;
                this.#ledger = undefined;
                this.#attempt = undefined;
                this.#sessionId = undefined;
                throw error;
            }
        }
        this.#lastSnapshot = this.#contextHead;
    }

    /** 等待本轮所有模型流给出权威终态并结清，再关闭父范围。 */
    async finish(attempt?: ModelRequestAttempt): Promise<unknown> {
        if (attempt !== undefined && this.#attempt !== attempt) return undefined;
        this.#closing = true;
        await Promise.allSettled([...this.#pending]);
        return this.end(attempt);
    }

    /**
     * Persist a successful tool result as a child ContextSnapshot. The next model request
     * inherits it as parent. A recording failure latches the turn: no later request is sent,
     * while the tool's own receipt remains authoritative.
     */
    recordToolResult(toolCallId: string, result: unknown): void {
        this.#recordToolOutcome(toolCallId, result);
    }

    /** Persist the paired failure payload as a child so the next request inherits its lineage. */
    recordToolFailure(toolCallId: string, error: unknown): void {
        this.#recordToolOutcome(toolCallId, {
            error: { message: failureMessage(error, "tool execution failed") },
        });
    }

    /** Latch cancellation before a late model terminal can admit tool calls. */
    markCancelled(): void {
        this.#cancelled = true;
    }

    /**
     * Freeze the pre-compaction snapshot before Pi sends its summarization request.
     * The summary request itself is a model request and must not become the child parent.
     */
    beginCompaction(): void {
        this.#compactionParent = this.#lastSnapshot;
    }

    /** A successful compaction creates a child snapshot; a failed one leaves the old context current. */
    recordCompaction(summary: unknown): void {
        const parent = this.#compactionParent;
        this.#compactionParent = undefined;
        if (typeof summary !== "string" || summary.length === 0) return;
        try {
            this.#recordCompactionUnsafe(parent, summary);
        } catch (error) {
            if (this.#failure === undefined) this.#failure = error;
        }
    }

    abortCompaction(): void {
        // A failed summary request must not become the next turn's parent; the old context stays current.
        if (this.#compactionParent !== undefined) this.#lastSnapshot = this.#compactionParent;
        this.#compactionParent = undefined;
    }

    #recordCompactionUnsafe(parent: ContextSnapshot | undefined, summary: string): void {
        if (this.#failure !== undefined || parent === undefined ||
            this.#content === undefined || this.#contextService === undefined) return;
        const methodVersion = "pi-compaction-v1";
        const summaryDigest = sha256Hex(new TextEncoder().encode(summary));
        const snapshot = this.#contextService.createChildSnapshot(parent, {
            kind: "compaction",
            snapshotId: uuidFromDigest(digestValue({
                kind: "context-compaction-child",
                parentContextId: parent.id,
                summaryDigest,
                methodVersion,
            })),
            piCheckpointRef: uuidFromDigest(digestValue({
                kind: "pi-compaction-checkpoint",
                parentCheckpointRef: parent.piCheckpointRef,
                summaryDigest,
                methodVersion,
            })),
            summaryText: summary,
            methodVersion,
        });
        persistContextSnapshot(join(this.#directory, "context", parent.sessionId, "snapshots"), snapshot);
        this.#lastSnapshot = snapshot;
    }

    #recordToolOutcome(toolCallId: string, payload: unknown): void {
        try {
            this.#recordToolOutcomeUnsafe(toolCallId, payload);
        } catch (error) {
            if (this.#failure === undefined) this.#failure = error;
        }
    }

    /** A tool body may run only when the completed model response admitted this exact call. */
    assertToolCallAdmitted(toolCallId: string): void {
        if (this.#admittedToolCalls?.has(toolCallId) === true) return;
        throw new ContractError("PermissionDenied",
            "tool execution requires a completed model response that contains this tool call");
    }

    /** Feed Pi's final assistant message into the fail-closed tool admission frame. */
    #recordModelToolCalls(message: unknown): void {
        const attempt = this.#attempt;
        if (attempt === undefined) return;
        this.#admittedToolCalls = new Set();
        if (message === null || typeof message !== "object") return;
        const reason = stopReasonOf(message);
        // Truncated, aborted, deferred, errored or still-pending responses never admit a call.
        if (reason !== "toolUse" && reason !== "stop") return;
        const content = Reflect.get(message, "content");
        if (!Array.isArray(content)) return;
        const admission = new ToolCallAdmission();
        let index = 0;
        try {
            for (const block of content) {
                if (block === null || typeof block !== "object" || Reflect.get(block, "type") !== "toolCall") continue;
                const argumentsError = Reflect.get(block, "argumentsError");
                if (typeof argumentsError === "string" && argumentsError.length > 0) {
                    admission.terminal("error");
                    return;
                }
                admission.push({
                    index: index++,
                    id: Reflect.get(block, "id") as string,
                    name: Reflect.get(block, "name") as string,
                    // Pi already parsed the complete arguments object; re-encode it without merging
                    // partial deltas, so the bridge checks a single complete call frame.
                    argumentsDelta: JSON.stringify(Reflect.get(block, "arguments") ?? {}),
                });
            }
            admission.terminal("complete");
            const calls = admission.commit({
                admissionEpoch: attempt.admissionEpoch,
                currentEpoch: attempt.admissionEpoch,
                cancelled: this.#cancelled,
            });
            this.#admittedToolCalls = new Set(calls.map(call => call.toolCallId));
        } catch {
            admission.terminal("error");
        }
    }

    #recordToolOutcomeUnsafe(toolCallId: string, payload: unknown): void {
        if (this.#failure !== undefined || this.#lastSnapshot === undefined ||
            this.#content === undefined || this.#contextService === undefined) return;
        if (typeof toolCallId !== "string" || toolCallId.length === 0 || toolCallId.length > 128) {
            throw new ContractError("InvalidInput", "tool call id is not a bounded identifier");
        }
        const parent = this.#lastSnapshot;
        const bytes = new TextEncoder().encode(canonicalize(payload));
        const digest = sha256Hex(bytes);
        const sourceRevision = String(parent.sessionRevision);
        const existing = this.#content.records().find(record =>
            record.state === "sealed" && record.digest === digest && record.byteLength === bytes.byteLength &&
            record.mimeType === "application/json" && record.sourceId === parent.sessionId &&
            record.sourceRevision === sourceRevision);
        const resultRef = existing === undefined
            ? this.#content.put(bytes, {
                mimeType: "application/json",
                sourceId: parent.sessionId,
                sourceRevision,
            })
            : contentRefOf(existing);
        const snapshot = this.#contextService.createChildSnapshot(parent, {
            kind: "tool-result",
            snapshotId: uuidFromDigest(digestValue({
                kind: "context-tool-child",
                parentContextId: parent.id,
                toolCallId,
                resultDigest: digest,
            })),
            piCheckpointRef: uuidFromDigest(digestValue({
                kind: "pi-tool-checkpoint",
                parentCheckpointRef: parent.piCheckpointRef,
                toolCallId,
                resultDigest: digest,
            })),
            toolCallId,
            resultRef,
        });
        persistContextSnapshot(join(this.#directory, "context", parent.sessionId, "snapshots"), snapshot);
        this.#lastSnapshot = snapshot;
    }

    /** 关闭本次 prompt 的请求范围；返回结算/持久化失败，由 prompt 轮次转为 failed。 */
    end(attempt?: ModelRequestAttempt): unknown {
        if (attempt !== undefined && this.#attempt !== attempt) return undefined;
        const ledger = this.#ledger;
        const active = this.#attempt;
        this.#ledger = undefined;
        this.#attempt = undefined;
        if (ledger !== undefined && active !== undefined) {
            try {
                ledger.cancelParent(active.parentPromptOperationId);
            } catch (error) {
                if (this.#failure === undefined) this.#failure = error;
            }
        }
        if (this.#lastSnapshot !== undefined) this.#contextHead = this.#lastSnapshot;
        const content = this.#content;
        this.#content = undefined;
        this.#contextService = undefined;
        this.#sessionId = undefined;
        this.#lastSnapshot = undefined;
        this.#compactionParent = undefined;
        this.#cancelled = false;
        this.#admittedToolCalls = undefined;
        if (content !== undefined) {
            try {
                content.close();
            } catch (error) {
                if (this.#failure === undefined) this.#failure = error;
            }
        }
        const failure = this.#failure;
        this.#failure = undefined;
        this.#closing = false;
        this.#settled.clear();
        this.#reserved.clear();
        this.#pending.clear();
        return failure;
    }

    /** 只覆盖模型发送入口；其余 ModelRuntime 成员保持原宿主与 this 绑定。 */
    wrap(modelRuntime: object): object {
        const bridge = this;
        return new Proxy(modelRuntime, {
            get(target, property) {
                const value = Reflect.get(target, property, target);
                if (property === "stream" || property === "streamSimple") {
                    return (model: unknown, context: unknown, options?: unknown) =>
                        bridge.#stream(target, property, model, context, options);
                }
                if (property === "complete" || property === "completeSimple") {
                    return (model: unknown, context: unknown, options?: unknown) =>
                        bridge.#complete(target, property, model, context, options);
                }
                return typeof value === "function" ? (value as (...args: unknown[]) => unknown).bind(target) : value;
            },
        });
    }

    #stream(target: object, method: "stream" | "streamSimple", model: unknown, context: unknown, options: unknown): unknown {
        const original = Reflect.get(target, method, target);
        if (typeof original !== "function") throw new ContractError("RuntimeUnavailable", `modelRuntime.${method} is unavailable`);
        const guardedOptions = withOpenAiTerminalGuard(model, options);
        const ledger = this.#ledger;
        const active = this.#attempt;
        if (ledger === undefined || active === undefined) {
            return (original as (...args: unknown[]) => unknown).call(target, model, context, guardedOptions);
        }
        if (this.#closing) throw new ContractError("OperationConflict", "the prompt is closing; no new model request can start");
        active.guard?.();
        const allocated = this.#allocate(ledger, active, model, context);
        let stream: unknown;
        try {
            this.#recheck(allocated);
            stream = (original as (...args: unknown[]) => unknown).call(target, model, context, guardedOptions);
            if (allocated.snapshot !== undefined) this.#lastSnapshot = allocated.snapshot;
        } catch (error) {
            this.#settle(ledger, allocated.link.operationId, "failed");
            throw error;
        }
        this.#watchResult(stream, ledger, allocated.link.operationId);
        return stream;
    }

    async #complete(target: object, method: "complete" | "completeSimple", model: unknown, context: unknown, options: unknown): Promise<unknown> {
        const original = Reflect.get(target, method, target);
        if (typeof original !== "function") throw new ContractError("RuntimeUnavailable", `modelRuntime.${method} is unavailable`);
        const ledger = this.#ledger;
        const active = this.#attempt;
        if (ledger === undefined || active === undefined) {
            return (original as (...args: unknown[]) => unknown).call(target, model, context, options);
        }
        if (this.#closing) throw new ContractError("OperationConflict", "the prompt is closing; no new model request can start");
        active.guard?.();
        const allocated = this.#allocate(ledger, active, model, context);
        try {
            this.#recheck(allocated);
            const result = await (original as (...args: unknown[]) => unknown).call(target, model, context, options);
            if (allocated.snapshot !== undefined) this.#lastSnapshot = allocated.snapshot;
            this.#recordModelToolCalls(result);
            const reason = stopReasonOf(result);
            this.#settle(ledger, allocated.link.operationId,
                reason === "aborted" ? "cancelled" : reason === "error" ? "failed" : "settled", usageOf(result));
            return result;
        } catch (error) {
            this.#settle(ledger, allocated.link.operationId, "failed");
            throw error;
        }
    }

    #allocate(ledger: ModelRequestLedger, attempt: ModelRequestAttempt, model: unknown, context: unknown): AllocatedModelRequest {
        this.#admittedToolCalls = undefined;
        if (this.#failure !== undefined) throw this.#failure;
        if (model === null || typeof model !== "object") invalid("model is required for a model request");
        const provider = Reflect.get(model, "provider");
        const modelId = Reflect.get(model, "id");
        const modelVersionValue = Reflect.get(model, "version");
        const version = typeof modelVersionValue === "string" && modelVersionValue.length > 0 ? modelVersionValue : "1";
        const identity = {
            id: modelId,
            provider,
            version,
            api: Reflect.get(model, "api") ?? null,
            baseUrl: Reflect.get(model, "baseUrl") ?? null,
            name: Reflect.get(model, "name") ?? null,
        };
        const modelDigest = digestOf(identity);
        const bindingKey = `${String(provider)}\u0000${String(modelId)}\u0000${version}\u0000${String(identity.api)}\u0000${String(identity.baseUrl)}`;
        let modelBindingRef = this.#bindings.get(bindingKey);
        if (modelBindingRef === undefined) {
            modelBindingRef = { id: uuidFromDigest(modelDigest), version, digest: modelDigest };
            this.#bindings.set(bindingKey, modelBindingRef);
        }
        const latest = ledger.findLatest(attempt.parentPromptOperationId);
        const requestOrdinal = (latest?.requestOrdinal ?? 0) + 1;
        const authorized: { decision?: ModelEgressDecision } = {};
        let contextDigest: Sha256;
        let contextSnapshotRef: { id: Uuid; digest: Sha256 };
        let frozenSnapshot: ReturnType<typeof freezeModelContext>["snapshot"] | undefined;
        if (this.#egress !== undefined && this.#contextService !== undefined &&
            this.#content !== undefined && this.#sessionId !== undefined) {
            const egress = this.#egress;
            const sessionId = this.#sessionId;
            const frozen = freezeModelContext({
                service: this.#contextService,
                store: this.#content,
                snapshotDirectory: join(this.#directory, "context", sessionId, "snapshots"),
                snapshotId: uuidFromDigest(digestOf({
                    kind: "context-snapshot",
                    parentPromptOperationId: attempt.parentPromptOperationId,
                    requestOrdinal,
                })),
                sessionId,
                sessionRevision: attempt.admissionEpoch,
                ...(this.#lastSnapshot === undefined ? {} : { parentContextId: this.#lastSnapshot.id }),
                piCheckpointRef: uuidFromDigest(digestOf({
                    kind: "pi-checkpoint",
                    parentPromptOperationId: attempt.parentPromptOperationId,
                    requestOrdinal,
                })),
                model,
                context,
                reservedOutput: contextReservedOutput,
                safetyMargin: contextSafetyMargin,
                authorize: digest => {
                    const decided = egress.authorize(digest);
                    authorized.decision = decided;
                    return decided.decisionId;
                },
            });
            contextDigest = frozen.manifestDigest;
            contextSnapshotRef = { id: frozen.snapshot.id, digest: frozen.snapshot.digest };
            frozenSnapshot = frozen.snapshot;
        } else {
            contextDigest = digestOf(messagesOf(context));
            contextSnapshotRef = { id: uuidFromDigest(contextDigest), digest: contextDigest };
        }
        const decision = authorized.decision;
        const frozenInput = {
            parentPromptOperationId: attempt.parentPromptOperationId,
            requestOrdinal,
            contextSnapshotRef,
            modelBindingRef,
            ...(decision === undefined ? {} : { egressDecisionId: decision.decisionId }),
            requestManifest: {
                messageManifestDigest: contextDigest,
                toolSchemaDigest: frozenSnapshot?.toolSchemaDigest ?? digestOf(systemMessagesOf(context)),
            },
        };
        const link = ledger.allocate({
            contextSnapshotRef,
            modelBindingRef,
            admissionEpoch: attempt.admissionEpoch,
            requestDigest: requestDigestOf(frozenInput),
        });
        if (this.#budget !== undefined) {
            try {
                // 预算拒绝发生在任何网络发送之前；已分配的请求记录仍以 failed 收尾。
                this.#budget.reserve(link, context, frozenSnapshot?.tokenBudget);
            } catch (error) {
                this.#settle(ledger, link.operationId, "failed");
                throw error;
            }
            this.#reserved.add(link.operationId);
        }
        return {
            link,
            manifestDigest: contextDigest,
            ...(decision === undefined ? {} : { decision }),
            ...(frozenSnapshot === undefined ? {} : { snapshot: frozenSnapshot }),
        };
    }

    #recheck(request: AllocatedModelRequest): void {
        if (request.decision === undefined) return;
        this.#egress?.recheck(request.decision, request.manifestDigest);
    }

    /** 通过流自身的 result() 观察权威终态，不替换流对象、不消费迭代器。 */
    #watchResult(stream: unknown, ledger: ModelRequestLedger, operationId: Uuid): void {
        if (stream === null || typeof stream !== "object") return;
        const result = Reflect.get(stream, "result");
        if (typeof result !== "function") return;
        let pending: unknown;
        try {
            pending = (result as (...args: unknown[]) => unknown).call(stream);
        } catch {
            return;
        }
        if (pending === null || typeof pending !== "object") return;
        const then = Reflect.get(pending, "then");
        if (typeof then !== "function") return;
        const completion = new Promise<void>(resolve => {
            try {
                (then as (...args: unknown[]) => unknown).call(
                    pending,
                    (message: unknown) => {
                        this.#recordModelToolCalls(message);
                        const reason = stopReasonOf(message);
                        this.#settle(ledger, operationId,
                            reason === "aborted" ? "cancelled" : reason === "error" ? "failed" : "settled", usageOf(message));
                        resolve();
                    },
                    () => {
                        this.#settle(ledger, operationId, "failed");
                        resolve();
                    },
                );
            } catch {
                // 终态观察尽力而为；prompt 本身仍会以 SDK 的终态为准。
                resolve();
            }
        });
        this.#pending.add(completion);
        void completion.then(() => this.#pending.delete(completion));
    }

    #settle(ledger: ModelRequestLedger, operationId: Uuid, state: ModelRequestOutcome, usage?: BudgetUsage): void {
        if (this.#settled.has(operationId)) return;
        this.#settled.add(operationId);
        try {
            ledger.settle(operationId, { state });
        } catch (error) {
            if (this.#failure === undefined) this.#failure = error;
        }
        if (!this.#reserved.delete(operationId) || this.#budget === undefined) return;
        try {
            // 取消与失败都不释放预留；只有精确 usage 才把 held 换成 charged。
            if (state === "cancelled") this.#budget.cancel(operationId);
            else this.#budget.settle(operationId, state === "settled" && usage !== undefined ? usage : { outcome: "unknown" });
        } catch (error) {
            if (this.#failure === undefined) this.#failure = error;
        }
    }
}

class WorkbenchFacade implements WorkbenchAgentSession {
    readonly sessionId: Uuid;
    readonly #storage: SessionStorage;
    readonly #session: PiAgentSession;
    readonly #modelRequests: ModelRequestBridge;
    readonly #toolGate: ToolExecutionGate;
    readonly #listeners = new Set<(event: SessionEventInput) => void>();
    readonly #unsubscribe: () => void;
    #modeGuard?: (binding: WorkbenchModeBinding) => void;
    #active?: ActiveAttempt;
    #inflight?: Promise<string>;
    #busy = false;
    #disposed = false;

    constructor(session: PiAgentSession, modelRequests: ModelRequestBridge, toolGate: ToolExecutionGate, sessionId: Uuid, storage: SessionStorage) {
        this.#session = session;
        this.sessionId = sessionId;
        this.#storage = storage;
        this.#modelRequests = modelRequests;
        this.#toolGate = toolGate;
        this.#unsubscribe = session.subscribe((event: PiSessionEvent) => this.#handle(event));
    }

    assertBackupStorage(backupDirectory: string): void {
        assertBackupStorage(this.#storage, backupDirectory);
    }

    prompt(text: string, identity?: WorkbenchPromptIdentity): Promise<string> {
        if (this.#disposed) throw new ContractError("OperationConflict", "the session is disposed");
        if (this.#busy) {
            throw new ContractError("OperationConflict", "a prompt is already in flight");
        }
        if (typeof text !== "string" || text.trim().length === 0 || text.length > maxPromptLength) {
            throw new ContractError("InvalidInput", "prompt must be bounded non-empty text");
        }
        let attemptId: Uuid = randomUUID();
        let parentPromptOperationId: Uuid = randomUUID();
        let admissionEpoch = 0;
        let modeBinding: WorkbenchModeBinding | undefined;
        if (identity !== undefined) {
            if (identity === null || typeof identity !== "object" || Array.isArray(identity)) {
                invalid("prompt identity must be an object");
            }
            validateContract("Uuid", identity.attemptId);
            validateContract("Uuid", identity.operationId);
            attemptId = identity.attemptId;
            parentPromptOperationId = identity.operationId;
            if (identity.admissionEpoch !== undefined) {
                if (!Number.isSafeInteger(identity.admissionEpoch) || identity.admissionEpoch < 0) {
                    invalid("admissionEpoch must be a non-negative safe integer");
                }
                admissionEpoch = identity.admissionEpoch;
            }
            if (identity.modeBindingRef !== undefined || identity.modeRevision !== undefined) {
                if (identity.modeBindingRef === undefined || identity.modeRevision === undefined ||
                    !Number.isSafeInteger(identity.modeRevision) || identity.modeRevision < 0) {
                    invalid("mode binding requires both a reference and a non-negative revision");
                }
                if (this.#modeGuard === undefined) {
                    throw new ContractError("ModeUnavailable",
                        "a prompt with a mode binding requires a current mode projection");
                }
                modeBinding = {
                    bindingRef: validateContract("ImmutableReference", structuredClone(identity.modeBindingRef)),
                    revision: identity.modeRevision,
                };
            }
        }
        const attempt: ActiveAttempt = {
            attemptId,
            parentPromptOperationId,
            admissionEpoch,
            requestOrdinal: 0,
            cancelRequested: false,
            agentSettled: false,
            agentAborted: false,
            settled: false,
            ...(modeBinding === undefined ? {} : { modeBinding }),
            toolOperations: new Map(),
        };
        if (modeBinding !== undefined) {
            attempt.guard = () => {
                const failure = this.#modeFailure(attempt);
                if (failure !== undefined) throw failure;
            };
        }
        this.#toolGate.reset();
        this.#toolGate.setCurrentGuard(attempt.guard);
        // 先在发送前建立持久请求范围；失败即拒绝本次 prompt，不启动 SDK。
        // 必须传入同一个 attempt 对象：finish(attempt) 以身份判断是否关闭当前请求范围。
        this.#modelRequests.begin(this.sessionId, attempt);
        this.#active = attempt;
        this.#busy = true;
        const run = this.#runPrompt(text, attempt);
        this.#inflight = run;
        // 调用方仍收到原 promise；这里只阻止未观察的 rejection 变成进程级未处理异常。
        void run.catch(() => {});
        return run;
    }

    setModeGuard(guard: (binding: WorkbenchModeBinding) => void): void {
        if (this.#disposed) throw new ContractError("OperationConflict", "the session is disposed");
        if (typeof guard !== "function") invalid("mode guard must be a function");
        this.#modeGuard = guard;
    }

    /** Cache the first stale/unavailable projection for the active turn and block every tool body. */
    #modeFailure(attempt: ActiveAttempt): ContractError | undefined {
        if (attempt.modeFailure !== undefined) return attempt.modeFailure;
        const binding = attempt.modeBinding;
        if (binding === undefined || this.#modeGuard === undefined) return undefined;
        try {
            this.#modeGuard(binding);
            return undefined;
        } catch (error) {
            const failure = error instanceof ContractError
                ? error
                : new ContractError("ModeBindingStale", failureMessage(error));
            attempt.modeFailure = failure;
            this.#toolGate.block(failure);
            return failure;
        }
    }

    async cancel(): Promise<void> {
        if (this.#disposed) return;
        const attempt = this.#active;
        if (attempt !== undefined) {
            attempt.cancelRequested = true;
            this.#modelRequests.markCancelled();
            // Cancellation wins over a model terminal that arrives later: block every tool body
            // synchronously before abort settles, while Pi still emits paired failure results.
            this.#toolGate.block(new ContractError("PermissionDenied", "the prompt was cancelled"));
        }
        try {
            await this.#session.abort();
        } catch {
            // abort 失败仍要等待在途轮次落定；不能把取消改写为新的成功轮。
        }
        const pending = this.#inflight;
        if (pending !== undefined) {
            try {
                await pending;
            } catch {
                // 取消路径以 settled 事件为准，prompt 本身的 rejection 不再上抛。
            }
        }
    }

    dispose(): void {
        if (this.#disposed) return;
        this.#disposed = true;
        this.#listeners.clear();
        this.#unsubscribe();
        this.#modelRequests.end(this.#active);
        try {
            this.#session.dispose();
        } catch {
            // dispose 必须幂等完成。
        }
        this.#active = undefined;
    }

    getMessages(): readonly PiAgentMessage[] {
        return this.#session.messages;
    }

    getActiveToolNames(): string[] {
        return [...this.#session.getActiveToolNames()];
    }

    getLastAssistantText(): string | undefined {
        return this.#session.getLastAssistantText();
    }

    subscribe(listener: (event: SessionEventInput) => void): () => void {
        if (typeof listener !== "function") invalid("event listener must be a function");
        this.#listeners.add(listener);
        return () => {
            this.#listeners.delete(listener);
        };
    }

    async #runPrompt(text: string, attempt: ActiveAttempt): Promise<string> {
        try {
            await this.#session.prompt(text, { expandPromptTemplates: false });
            const modelFailure = await this.#modelRequests.finish(attempt);
            if (modelFailure !== undefined && attempt.failure === undefined) attempt.failure = modelFailure;
            if (attempt.modeFailure !== undefined) {
                this.#settle(attempt, false);
                throw attempt.modeFailure;
            }
            if (attempt.agentSettled) this.#settle(attempt, attempt.agentAborted || attempt.cancelRequested);
            if (attempt.failure !== undefined) throw attempt.failure;
            return this.#session.getLastAssistantText() ?? "";
        } catch (error) {
            if (attempt.failure === undefined) attempt.failure = error;
            // 子请求先结清，父回执才能按最终结果落定。
            const modelFailure = await this.#modelRequests.finish(attempt);
            if (modelFailure !== undefined && attempt.failure === undefined) attempt.failure = modelFailure;
            this.#settle(attempt, attempt.agentAborted || attempt.cancelRequested);
            throw attempt.modeFailure ?? error;
        } finally {
            await this.#modelRequests.finish(attempt);
            // 同一时刻只有一个在途轮次；取消/失败清理后新 prompt 才允许准入。
            this.#busy = false;
            this.#inflight = undefined;
            if (this.#active === attempt) this.#active = undefined;
        }
    }

    #settle(attempt: ActiveAttempt, aborted: boolean): void {
        if (attempt.settled) return;
        attempt.settled = true;
        let state: OperationReceipt["state"];
        if (attempt.cancelRequested) state = "cancelled";
        else if (attempt.modeFailure !== undefined || attempt.failure !== undefined) state = "failed";
        else if (aborted) state = "cancelled";
        else state = "succeeded";
        const receipt: OperationReceipt = { operationId: attempt.parentPromptOperationId, state };
        if (state === "failed") {
            const code: OperationErrorCode = attempt.modeFailure === undefined
                ? "ProviderInterrupted" : modeFailureCode(attempt.modeFailure);
            receipt.error = {
                code,
                message: failureMessage(attempt.modeFailure ?? attempt.failure),
                retryable: false,
                diagnosticId: randomUUID(),
            };
        }
        this.#emit(attempt, {
            type: "settled",
            attemptId: attempt.attemptId,
            receipt,
        });
    }

    #emit(attempt: ActiveAttempt, event: RuntimeEvent): void {
        let mapped: SessionEventInput;
        try {
            mapped = mapRuntimeEvent({
                sessionId: this.sessionId,
                attemptId: attempt.attemptId,
                parentPromptOperationId: attempt.parentPromptOperationId,
                event,
            });
        } catch {
            return;
        }
        for (const listener of [...this.#listeners]) {
            try {
                listener(mapped);
            } catch {
                // 业务订阅者失败不能中断模型循环。
            }
        }
    }

    #toolOperation(attempt: ActiveAttempt, toolCallId: string): {
        operationId: Uuid;
        sourceModelOperationId: Uuid;
    } {
        const existing = attempt.toolOperations.get(toolCallId);
        if (existing !== undefined) return existing;
        const sourceModelOperationId = deriveModelChildOperationId(
            attempt.parentPromptOperationId, Math.max(1, attempt.requestOrdinal),
        );
        const created = { operationId: randomUUID(), sourceModelOperationId };
        attempt.toolOperations.set(toolCallId, created);
        return created;
    }

    #handle(event: PiSessionEvent): void {
        const attempt = this.#active;
        if (attempt === undefined || attempt.settled) return;
        switch (event.type) {
            case "agent_start": {
                // SDK preflight 期间 abort 不会记录；run 真正建立后在此用本轮取消状态补一次，
                // 确保取消发生在首发模型请求之前时不发送请求。
                if (attempt.cancelRequested) {
                    void this.#session.abort().catch(() => {});
                }
                return;
            }
            case "message_start": {
                if (event.message?.role === "assistant") attempt.requestOrdinal++;
                return;
            }
            case "message_end": {
                const message = event.message;
                if (message?.role !== "assistant") return;
                if (message.stopReason === "error") {
                    attempt.failure = new Error(message.errorMessage ?? "the model response failed");
                    return;
                }
                if (message.stopReason === "aborted") return;
                const text = assistantText(message);
                if (text.length === 0) return;
                this.#emit(attempt, {
                    type: "text",
                    attemptId: attempt.attemptId,
                    requestOrdinal: Math.max(1, attempt.requestOrdinal),
                    text: boundAssistantText(text),
                    messageId: randomUUID(),
                });
                return;
            }
            case "tool_execution_start": {
                const toolCallId = this.#toolCallId(event);
                const operation = this.#toolOperation(attempt, toolCallId);
                const modeFailure = this.#modeFailure(attempt);
                if (modeFailure !== undefined) {
                    // The Pi loop emits every start before executing a parallel batch. Latch the
                    // failure synchronously so each wrapped tool body refuses before touching disk.
                    void this.#session.abort().catch(() => {});
                }
                this.#emit(attempt, {
                    type: "tool-start",
                    attemptId: attempt.attemptId,
                    operationId: operation.operationId,
                    source: {
                        kind: "model",
                        sourceModelOperationId: operation.sourceModelOperationId,
                        parentPromptOperationId: attempt.parentPromptOperationId,
                    },
                    toolCallId,
                    status: modeFailure === undefined ? "running" : "blocked",
                });
                return;
            }
            case "tool_execution_update": {
                const toolCallId = this.#toolCallId(event);
                const operation = this.#toolOperation(attempt, toolCallId);
                this.#emit(attempt, {
                    type: "tool-update",
                    attemptId: attempt.attemptId,
                    operationId: operation.operationId,
                    source: {
                        kind: "model",
                        sourceModelOperationId: operation.sourceModelOperationId,
                        parentPromptOperationId: attempt.parentPromptOperationId,
                    },
                    toolCallId,
                    status: "running",
                });
                return;
            }
            case "tool_execution_end": {
                const toolCallId = this.#toolCallId(event);
                const operation = this.#toolOperation(attempt, toolCallId);
                const failed = event.isError === true;
                const receipt: OperationReceipt = {
                    operationId: operation.operationId,
                    state: failed ? "failed" : "succeeded",
                };
                if (failed) {
                    const modeFailure = attempt.modeFailure;
                    receipt.error = {
                        code: modeFailure === undefined ? "ToolFailed" : modeFailureCode(modeFailure),
                        message: (modeFailure?.message ?? `tool ${event.toolName ?? "unknown"} failed`).slice(0, maxDetailLength),
                        retryable: false,
                        diagnosticId: randomUUID(),
                    };
                }
                this.#emit(attempt, {
                    type: "tool-result",
                    attemptId: attempt.attemptId,
                    operationId: operation.operationId,
                    source: {
                        kind: "model",
                        sourceModelOperationId: operation.sourceModelOperationId,
                        parentPromptOperationId: attempt.parentPromptOperationId,
                    },
                    toolCallId,
                    receipt,
                });
                return;
            }
            case "compaction_start": {
                // 摘要请求本身也会经过模型桥；先冻结压缩前的会话快照作为 child 父。
                this.#modelRequests.beginCompaction();
                return;
            }
            case "compaction_end": {
                const result = event.result;
                const summary = result !== null && typeof result === "object"
                    ? Reflect.get(result, "summary") : undefined;
                if (event.aborted === true || typeof summary !== "string" || summary.length === 0) {
                    this.#modelRequests.abortCompaction();
                } else {
                    this.#modelRequests.recordCompaction(summary);
                }
                return;
            }
            case "agent_settled": {
                // 父回执必须等模型请求子操作全部结清后再发；这里只记 SDK 的终态。
                attempt.agentSettled = true;
                attempt.agentAborted = event.aborted === true;
                return;
            }
            default:
                return;
        }
    }

    #toolCallId(event: PiSessionEvent): string {
        if (typeof event.toolCallId !== "string" || event.toolCallId.length === 0) {
            return "unknown-tool-call";
        }
        return event.toolCallId;
    }
}

/** Verify that an attached real Pi session writes inside the registered checkpoint scope. */
export function assertWorkbenchSessionBackupStorage(session: WorkbenchAgentSession, backupDirectory: string): void {
    if (!(session instanceof WorkbenchFacade)) throw new ContractError("OwnerIdentityMismatch", "Pi session storage identity is unavailable");
    session.assertBackupStorage(backupDirectory);
}

/**
 * 创建隔离工作台会话。
 * 固定 `noTools: "builtin"` 并以 custom tool 名称做 allowlist，确保内置 bash/edit/write 等不进入活动集。
 */
export async function createWorkbenchAgentSession(options: WorkbenchAgentSessionOptions, backupDirectory?: string): Promise<WorkbenchAgentSession> {
    if (options === null || typeof options !== "object" || Array.isArray(options)) {
        invalid("workbench session options are required");
    }
    const projectRoot = realProjectRoot(options.projectRoot);
    const sessionId = options.sessionId === undefined ? randomUUID() : validateContract("Uuid", options.sessionId);
    if (options.modelRuntime === null || typeof options.modelRuntime !== "object" || Array.isArray(options.modelRuntime)) {
        invalid("modelRuntime is required");
    }
    validateModel(options.model);
    const resourceLoader = validateResourceLoader(options.resourceLoader);
    const toolGate = new ToolExecutionGate();
    const customTools = validateTools(options.customTools).map(tool => ({
        ...tool,
        async execute(
            toolCallId: string,
            params: Record<string, unknown>,
            signal: AbortSignal | undefined,
            onUpdate: ((partial: unknown) => void) | undefined,
            ctx: Record<string, unknown>,
        ): Promise<unknown> {
            // Applies to project tools and caller-supplied tools alike: a stale mode binding or
            // an unadmitted call is rejected before the tool body, while Pi still records a
            // paired error result.
            toolGate.assert(toolCallId);
            try {
                const result = await tool.execute(toolCallId, params, signal, onUpdate, ctx);
                toolGate.recordResult(toolCallId, result);
                return result;
            } catch (error) {
                toolGate.recordFailure(toolCallId, error);
                throw error;
            }
        },
    }));
    const thinkingLevel = options.thinkingLevel ?? "off";
    if (!thinkingLevels.has(thinkingLevel)) invalid("thinkingLevel is invalid");
    let compactionSettings: WorkbenchCompactionOptions = {};
    if (options.compaction !== undefined) {
        if (options.compaction === null || typeof options.compaction !== "object" || Array.isArray(options.compaction)) {
            invalid("compaction settings must be an object");
        }
        for (const [key, value] of Object.entries(options.compaction)) {
            if (key !== "reserveTokens" && key !== "keepRecentTokens") invalid(`unknown compaction setting ${key}`);
            if (!Number.isSafeInteger(value) || (value as number) < 0) {
                invalid(`compaction ${key} must be a non-negative safe integer`);
            }
        }
        compactionSettings = { ...options.compaction };
    }

    const agent = physicalPath(options.agentDir, "agentDir", "directory");
    if (!agent.exists) invalid("agentDir must already exist");
    if (isWithin(projectRoot, agent.path)) invalid("agentDir must be outside the project root");

    const hasDirectory = options.sessionDirectory !== undefined;
    const hasFile = options.sessionFile !== undefined;
    if (hasDirectory === hasFile) invalid("exactly one of sessionDirectory or sessionFile is required");
    const sessionTarget = hasDirectory
        ? physicalPath(options.sessionDirectory, "sessionDirectory", "directory")
        : physicalPath(options.sessionFile, "sessionFile", "file");
    if (isWithin(projectRoot, sessionTarget.path)) invalid("session storage must be outside the project root");
    const modelRequestDirectory = hasDirectory ? sessionTarget.path : dirname(sessionTarget.path);
    const storage = { agentDir: agent.path, sessionDirectory: modelRequestDirectory };
    if (backupDirectory !== undefined) assertBackupStorage(storage, backupDirectory);
    const modelRequests = new ModelRequestBridge(modelRequestDirectory, options.egress, options.budget);
    toolGate.setResultRecorder((toolCallId, result) => modelRequests.recordToolResult(toolCallId, result));
    toolGate.setFailureRecorder((toolCallId, error) => modelRequests.recordToolFailure(toolCallId, error));
    toolGate.setCallGuard(toolCallId => modelRequests.assertToolCallAdmitted(toolCallId));

    const sdk = await loadPiSdk();
    // Loading the SDK is the last suspension point before storage is opened, so
    // re-resolve here: a directory swapped for a junction in between must not
    // redirect transcripts, and the expected store must still match exactly.
    const resolvedAgain = hasDirectory
        ? physicalPath(options.sessionDirectory, "sessionDirectory", "directory").path
        : physicalPath(options.sessionFile, "sessionFile", "file").path;
    if (resolvedAgain !== sessionTarget.path || isWithin(projectRoot, resolvedAgain))
        invalid("session storage changed during creation");
    if (backupDirectory !== undefined && relative(backupDirectory, resolvedAgain) !== "")
        throw new ContractError("OwnerIdentityMismatch", "the Pi session directory changed during creation");
    const sessionManager = hasDirectory
        ? sdk.SessionManager.create(projectRoot, sessionTarget.path)
        : sdk.SessionManager.open(sessionTarget.path, dirname(sessionTarget.path), projectRoot);
    const settingsManager = sdk.SettingsManager.inMemory({
        compaction: { enabled: true, ...compactionSettings },
        retry: { enabled: false },
    });

    let created: Awaited<ReturnType<typeof sdk.createAgentSession>>;
    try {
        created = await sdk.createAgentSession({
            cwd: projectRoot,
            agentDir: agent.path,
            modelRuntime: modelRequests.wrap(options.modelRuntime),
            model: options.model,
            thinkingLevel,
            noTools: "builtin",
            tools: customTools.map(tool => tool.name),
            customTools,
            resourceLoader,
            sessionManager,
            settingsManager,
        });
    } catch (error) {
        if (error instanceof ContractError) throw error;
        throw new ContractError("RuntimeUnavailable", `Pi session creation failed: ${failureMessage(error)}`);
    }
    // fail closed：活动工具必须恰好等于显式工具集，且扩展发现必须为空。
    const expectedTools = new Set(customTools.map(tool => tool.name));
    const activeTools = created.session.getActiveToolNames();
    if (activeTools.length !== expectedTools.size || activeTools.some(name => !expectedTools.has(name))) {
        try {
            created.session.dispose();
        } catch {
            // 初始化失败仍要尽力释放。
        }
        throw new ContractError("RuntimeUnavailable", "the Pi session activated tools outside the explicit read-only set");
    }
    const extensionsResult = created.extensionsResult as { extensions?: unknown[]; errors?: unknown[] } | undefined;
    if (extensionsResult !== undefined &&
        ((extensionsResult.extensions?.length ?? 0) > 0 || (extensionsResult.errors?.length ?? 0) > 0)) {
        try {
            created.session.dispose();
        } catch {
            // 初始化失败仍要尽力释放。
        }
        throw new ContractError("RuntimeUnavailable", "the Pi session discovered extensions instead of launching empty");
    }
    return new WorkbenchFacade(created.session, modelRequests, toolGate, sessionId, storage);
}
