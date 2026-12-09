// F09 工作台 Pi 会话：固定 vendor SDK、显式会话目录/文件、零发现资源、只有显式只读工具，
// SDK 事件经 F07 映射为 SessionEventInput；同会话单在途 prompt，busy 直接拒绝而不排队。

import { randomUUID } from "node:crypto";
import { existsSync, realpathSync, statSync } from "node:fs";
import { basename, dirname, isAbsolute, relative, resolve, sep } from "node:path";
import { ContractError, validateContract } from "../../contracts/src/index.ts";
import type { OperationErrorCode, OperationReceipt, Uuid } from "../../contracts/src/index.ts";
import { deriveModelChildOperationId, mapRuntimeEvent } from "../../workspace-service/src/runtime-events.ts";
import type { RuntimeEvent } from "../../workspace-service/src/runtime-events.ts";
import type { SessionEventInput } from "../../workspace-service/src/events.ts";
import { loadPiSdk } from "./sdk.ts";
import type { PiAgentMessage, PiAgentSession, PiResourceLoader, PiSessionEvent, PiToolDefinition } from "./sdk.ts";
import { boundAssistantText, realProjectRoot } from "./tools/read.ts";

const maxPathLength = 4096;
const maxPromptLength = 1024 * 1024;
const maxTools = 64;
const maxDetailLength = 512;
const toolNamePattern = /^[a-z][a-z0-9._-]{0,63}$/u;
/** 即使调用方传入同名 custom tool，也不允许冒充这些内置能力。 */
const forbiddenToolNames = new Set([
    "bash", "edit", "write", "read", "find", "grep", "ls", "apply_patch", "multi_edit", "glob", "shell",
]);

const thinkingLevels = new Set(["off", "minimal", "low", "medium", "high", "xhigh", "max"]);

export interface WorkbenchAgentSessionOptions {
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
}

export interface WorkbenchPromptIdentity {
    /** SessionService 分配的尝试身份。 */
    attemptId: Uuid;
    /** SessionService 分配的父 prompt 操作身份。 */
    operationId: Uuid;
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
}

interface ActiveAttempt {
    attemptId: Uuid;
    parentPromptOperationId: Uuid;
    requestOrdinal: number;
    cancelRequested: boolean;
    settled: boolean;
    failure?: unknown;
    toolOperations: Map<string, { operationId: Uuid; sourceModelOperationId: Uuid }>;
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

function failureMessage(error: unknown): string {
    if (error instanceof ContractError) return error.message.slice(0, maxDetailLength);
    if (error instanceof Error && typeof error.message === "string") return error.message.slice(0, maxDetailLength);
    return "the prompt failed";
}

class WorkbenchFacade implements WorkbenchAgentSession {
    readonly sessionId: Uuid = randomUUID();
    readonly #session: PiAgentSession;
    readonly #listeners = new Set<(event: SessionEventInput) => void>();
    readonly #unsubscribe: () => void;
    #active?: ActiveAttempt;
    #inflight?: Promise<string>;
    #busy = false;
    #disposed = false;

    constructor(session: PiAgentSession) {
        this.#session = session;
        this.#unsubscribe = session.subscribe((event: PiSessionEvent) => this.#handle(event));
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
        if (identity !== undefined) {
            if (identity === null || typeof identity !== "object" || Array.isArray(identity)) {
                invalid("prompt identity must be an object");
            }
            validateContract("Uuid", identity.attemptId);
            validateContract("Uuid", identity.operationId);
            attemptId = identity.attemptId;
            parentPromptOperationId = identity.operationId;
        }
        const attempt: ActiveAttempt = {
            attemptId,
            parentPromptOperationId,
            requestOrdinal: 0,
            cancelRequested: false,
            settled: false,
            toolOperations: new Map(),
        };
        this.#active = attempt;
        this.#busy = true;
        const run = this.#runPrompt(text, attempt);
        this.#inflight = run;
        // 调用方仍收到原 promise；这里只阻止未观察的 rejection 变成进程级未处理异常。
        void run.catch(() => {});
        return run;
    }

    async cancel(): Promise<void> {
        if (this.#disposed) return;
        const attempt = this.#active;
        if (attempt !== undefined) attempt.cancelRequested = true;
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
            if (attempt.failure !== undefined) throw attempt.failure;
            return this.#session.getLastAssistantText() ?? "";
        } catch (error) {
            if (attempt.failure === undefined) attempt.failure = error;
            // 正常 SDK 在 finally 中已发出 agent_settled；这里只补漏发的终态。
            this.#settle(attempt, false);
            throw error;
        } finally {
            // 同一时刻只有一个在途轮次；取消/失败清理后新 prompt 才允许准入。
            this.#busy = false;
            this.#inflight = undefined;
            if (this.#active === attempt) this.#active = undefined;
        }
    }

    #settle(attempt: ActiveAttempt, aborted: boolean): void {
        if (attempt.settled) return;
        attempt.settled = true;
        const state = aborted || attempt.cancelRequested ? "cancelled" : attempt.failure === undefined ? "succeeded" : "failed";
        const receipt: OperationReceipt = { operationId: attempt.parentPromptOperationId, state };
        if (state === "failed") {
            const code: OperationErrorCode = "ProviderInterrupted";
            receipt.error = {
                code,
                message: failureMessage(attempt.failure),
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
                    attempt.failure = new Error("the model response failed");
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
                    status: "running",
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
                    receipt.error = {
                        code: "ToolFailed",
                        message: `tool ${event.toolName ?? "unknown"} failed`.slice(0, maxDetailLength),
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
            case "agent_settled": {
                this.#settle(attempt, event.aborted === true || attempt.cancelRequested);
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

/**
 * 创建隔离工作台会话。
 * 固定 `noTools: "builtin"` 并以 custom tool 名称做 allowlist，确保内置 bash/edit/write 等不进入活动集。
 */
export async function createWorkbenchAgentSession(options: WorkbenchAgentSessionOptions): Promise<WorkbenchAgentSession> {
    if (options === null || typeof options !== "object" || Array.isArray(options)) {
        invalid("workbench session options are required");
    }
    const projectRoot = realProjectRoot(options.projectRoot);
    if (options.modelRuntime === null || typeof options.modelRuntime !== "object" || Array.isArray(options.modelRuntime)) {
        invalid("modelRuntime is required");
    }
    validateModel(options.model);
    const resourceLoader = validateResourceLoader(options.resourceLoader);
    const customTools = validateTools(options.customTools);
    const thinkingLevel = options.thinkingLevel ?? "off";
    if (!thinkingLevels.has(thinkingLevel)) invalid("thinkingLevel is invalid");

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

    const sdk = await loadPiSdk();
    const sessionManager = hasDirectory
        ? sdk.SessionManager.create(projectRoot, sessionTarget.path)
        : sdk.SessionManager.open(sessionTarget.path, dirname(sessionTarget.path), projectRoot);
    const settingsManager = sdk.SettingsManager.inMemory({
        compaction: { enabled: false },
        retry: { enabled: false },
    });

    let created: Awaited<ReturnType<typeof sdk.createAgentSession>>;
    try {
        created = await sdk.createAgentSession({
            cwd: projectRoot,
            agentDir: agent.path,
            modelRuntime: options.modelRuntime,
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
    return new WorkbenchFacade(created.session);
}
