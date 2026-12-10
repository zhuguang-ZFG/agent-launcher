// F09 工作台会话装配入口：显式校验隔离路径/模型/资源，只注册 project.inspect 与 project.read。
// 读工具保持纯函数，SDK custom tool 包装仅负责错误映射、toolCallId 透传和模型可见结果。

import { ContractError } from "../../contracts/src/index.ts";
import type { ModeSelection, SessionSnapshot } from "../../contracts/src/index.ts";
import type { SessionEventStore, SessionAttributes } from "../../workspace-service/src/events.ts";
import type { RootOperationLedger, RootAdmissionGate } from "../../workspace-service/src/lifecycle/shutdown.ts";
import type { BoundRootControl } from "../../workspace-service/src/lifecycle/root-drain.ts";
import type { TerminalService } from "../../workspace-service/src/terminals/service.ts";
import type { SessionModeResolver } from "../../workspace-service/src/sessions.ts";
import { createWorkbenchAgentSession } from "./pi-session.ts";
import type { WorkbenchAgentSession, WorkbenchAgentSessionOptions } from "./pi-session.ts";
import { evaluateToolCeiling, modeDefinition, validateSelectionForDefinition } from "./modes.ts";
import type { ModelEgressGate } from "./model-egress.ts";
import type { ModelBudgetGate } from "./model-budget.ts";
import { createWorkbenchPromptRuntime } from "./prompt-runtime.ts";
import type { PiToolDefinition } from "./sdk.ts";
import { inspectTool } from "./tools/inspect.ts";
import { readTool } from "./tools/read.ts";
import { WorkbenchWorkspace } from "./workbench-workspace.ts";
import type { WorkbenchSessionPrompt, WorkbenchWorkspaceOptions } from "./workbench-workspace.ts";

export interface WorkbenchToolPolicy {
    /** Mode selection frozen for this session. */
    selection: ModeSelection;
    /** Current grants; the registered set is allowlist ∩ grants ∩ adapter. */
    grants: { toolIds: string[] };
}

export interface CreateWorkbenchSessionOptions extends Omit<WorkbenchAgentSessionOptions, "customTools"> {
    /** 可选显式工具集；只允许 project.inspect/project.read，缺省由本模块构建。 */
    customTools?: PiToolDefinition[];
    /** Optional F09 effective-tool policy; absent keeps the full read-only adapter set. */
    toolPolicy?: WorkbenchToolPolicy;
}

const allowedToolNames = new Set(["project.inspect", "project.read"]);

function invalid(message: string): never {
    throw new ContractError("InvalidInput", message);
}

function toolError(toolCallId: string, error: unknown): unknown {
    const code = error instanceof ContractError ? error.code : "ToolFailed";
    const message = error instanceof ContractError ? error.message : "the tool failed";
    const bounded = message.slice(0, 512);
    return {
        content: [{ type: "text", text: JSON.stringify({ toolCallId, error: { code, message: bounded } }) }],
        details: { toolCallId, code, message: bounded },
        structuredContent: { toolCallId, error: { code, message: bounded } },
        isError: true,
    };
}

function aborted(signal: AbortSignal | undefined): void {
    if (signal?.aborted === true) throw new ContractError("OperationConflict", "tool execution was cancelled");
}

/** 构建受限只读工具定义；参数 schema 是纯 JSON Schema，由 vendored pi-schema 校验。 */
export function createProjectTools(projectRoot: string): PiToolDefinition[] {
    const inspect: PiToolDefinition = {
        name: "project.inspect",
        label: "Inspect project path",
        description: "Inspect metadata for a path inside the project root and list at most 200 direct directory entries.",
        promptSnippet: "project.inspect {path} - show project path metadata and a shallow directory listing",
        parameters: {
            type: "object",
            properties: {
                path: { type: "string", minLength: 1, maxLength: 4096, description: "Path relative to the project root." },
            },
            required: ["path"],
            additionalProperties: false,
        },
        async execute(toolCallId, params, signal) {
            try {
                aborted(signal);
                const result = inspectTool(projectRoot, { path: params.path as string });
                const structuredContent = { toolCallId, ...result };
                return {
                    content: [{ type: "text", text: JSON.stringify(structuredContent) }],
                    details: structuredContent,
                    structuredContent,
                };
            } catch (error) {
                return toolError(toolCallId, error);
            }
        },
    };
    const read: PiToolDefinition = {
        name: "project.read",
        label: "Read project file",
        description: "Read a UTF-8/UTF-16/GBK text file inside the project root, optionally limited to a line range.",
        promptSnippet: "project.read {path, startLine?, endLine?} - read a text file inside the project root",
        parameters: {
            type: "object",
            properties: {
                path: { type: "string", minLength: 1, maxLength: 4096, description: "Path relative to the project root." },
                startLine: { type: "integer", minimum: 1, description: "First line to return (1-based)." },
                endLine: { type: "integer", minimum: 1, description: "Last line to return (inclusive)." },
            },
            required: ["path"],
            additionalProperties: false,
        },
        async execute(toolCallId, params, signal) {
            try {
                aborted(signal);
                const result = readTool(projectRoot, {
                    path: params.path as string,
                    startLine: params.startLine as number | undefined,
                    endLine: params.endLine as number | undefined,
                });
                const structuredContent = { toolCallId, ...result };
                const metadata = {
                    toolCallId,
                    path: result.path,
                    byteFormat: result.byteFormat,
                    truncated: result.truncated,
                    ...(result.truncationNote === undefined ? {} : { truncationNote: result.truncationNote }),
                    byteLength: result.byteLength,
                    ...(result.startLine === undefined ? {} : { startLine: result.startLine }),
                    ...(result.endLine === undefined ? {} : { endLine: result.endLine }),
                    lineCount: result.lineCount,
                };
                return {
                    content: [{ type: "text", text: `${JSON.stringify(metadata)}\n---\n${result.text}` }],
                    details: structuredContent,
                    structuredContent,
                };
            } catch (error) {
                return toolError(toolCallId, error);
            }
        },
    };
    return [inspect, read];
}

function validateExplicitTools(value: PiToolDefinition[]): PiToolDefinition[] {
    if (!Array.isArray(value) || value.length !== allowedToolNames.size) {
        invalid("customTools must contain exactly project.inspect and project.read");
    }
    const names = new Set(value.map(tool => tool.name));
    if (names.size !== allowedToolNames.size || [...names].some(name => !allowedToolNames.has(name))) {
        invalid("customTools may only contain project.inspect and project.read");
    }
    return value;
}

/** Register only the intersection of the read-only adapter, the mode ceiling and current grants. */
function applyToolPolicy(tools: PiToolDefinition[], policy: WorkbenchToolPolicy): PiToolDefinition[] {
    if (policy === null || typeof policy !== "object" || Array.isArray(policy)) invalid("toolPolicy is required");
    const ceiling = evaluateToolCeiling({
        selection: policy.selection,
        grants: policy.grants,
        adapterTools: tools.map(tool => tool.name),
    });
    const definition = modeDefinition(policy.selection.workMode);
    if (definition === undefined) {
        throw new ContractError("ModeUnavailable", `work mode ${policy.selection.workMode} has no implemented definition`);
    }
    validateSelectionForDefinition(policy.selection, definition);
    const allowed = new Set(ceiling.allowed);
    const effective = tools.filter(tool => allowed.has(tool.name));
    if (effective.length === 0) {
        throw new ContractError("PermissionDenied", "the mode and grants admit none of the explicit read-only tools");
    }
    return effective;
}

/** F09 PromptRuntime 适配；父 settled 回执由 SessionService 持久化。 */
export { createWorkbenchPromptRuntime };

/** 创建固定 vendor SDK 的只读工作台会话；路径/模型/资源验证由适配器统一执行。 */
export async function createWorkbenchSession(options: CreateWorkbenchSessionOptions): Promise<WorkbenchAgentSession> {
    if (options === null || typeof options !== "object" || Array.isArray(options)) {
        invalid("workbench session options are required");
    }
    const { customTools: requestedTools, toolPolicy, ...sessionOptions } = options;
    const customTools = requestedTools === undefined
        ? createProjectTools(options.projectRoot)
        : validateExplicitTools(requestedTools);
    const effectiveTools = toolPolicy === undefined ? customTools : applyToolPolicy(customTools, toolPolicy);
    return createWorkbenchAgentSession({ ...sessionOptions, customTools: effectiveTools });
}

export interface CreateWorkbenchWorkspaceOptions extends CreateWorkbenchSessionOptions {
    /** Durable session event ledger shared with the workspace. Caller owns it unless ownsStore is true. */
    store: SessionEventStore;
    /** Authenticated F06 root control for the same root as the ledger binding. */
    control: BoundRootControl;
    /** F08 send gate; the product assembly requires an explicit policy decision per model request. */
    egress: ModelEgressGate;
    /** F08 shared budget gate; required so one token pool admits every attached session. */
    budget: ModelBudgetGate;
    terminals?: TerminalService;
    ledger?: RootOperationLedger;
    gate?: RootAdmissionGate;
    /** Optional current mode projection; prompts with a mode binding are checked before admission. */
    mode?: SessionModeResolver;
    attributes?: SessionAttributes;
    /** Close the caller-provided store with the workspace. */
    ownsStore?: boolean;
}

export interface CreatedWorkbenchWorkspace {
    workspace: WorkbenchWorkspace;
    session: WorkbenchAgentSession;
    snapshot: SessionSnapshot;
}

/**
 * F07/F09 app-layer assembly: create the real Pi agent, attach it to the root's shared
 * session ledger/fence, and return the one workspace owner. A failed attach disposes the
 * agent and any workspace state instead of leaving a half-attached runtime.
 */
export async function createWorkbenchWorkspace(
    options: CreateWorkbenchWorkspaceOptions,
): Promise<CreatedWorkbenchWorkspace> {
    if (options === null || typeof options !== "object" || Array.isArray(options)) {
        invalid("workbench workspace options are required");
    }
    const { store, control, terminals, ledger, gate, mode, attributes, ownsStore, ...sessionOptions } = options;
    if (store === null || typeof store !== "object" || Array.isArray(store) ||
        control === null || typeof control !== "object" || Array.isArray(control)) {
        invalid("store and control are required");
    }
    if (!store.belongsTo(control.owner)) {
        throw new ContractError("OwnerIdentityMismatch", "the session ledger and root control belong to different roots");
    }
    const session = await createWorkbenchSession(sessionOptions);
    let workspace: WorkbenchWorkspace | undefined;
    try {
        workspace = new WorkbenchWorkspace({
            store,
            control,
            ...(terminals === undefined ? {} : { terminals }),
            ...(ledger === undefined ? {} : { ledger }),
            ...(gate === undefined ? {} : { gate }),
            ...(mode === undefined ? {} : { mode }),
            ...(ownsStore === undefined ? {} : { ownsStore }),
        });
        const snapshot = workspace.attach(session, attributes);
        return { workspace, session, snapshot };
    } catch (error) {
        // The attach/construction failure is authoritative; cleanup must not replace it.
        try { session.dispose(); } catch { /* keep the original failure */ }
        try { workspace?.close(); } catch { /* keep the original failure */ }
        throw error;
    }
}

/** F08 模型发送闸门：产品装配必须传入显式策略。 */
export { createModelEgressGate } from "./model-egress.ts";
export type { ModelEgressGate, ModelEgressGateOptions } from "./model-egress.ts";

/** F08 模型预算闸门：每个子请求先预留、再按权威终态结算。 */
export { createModelBudgetGate } from "./model-budget.ts";
export type { ModelBudgetGate, ModelBudgetGateOptions, ModelBudgetLedger } from "./model-budget.ts";

/** F07/F09 多会话产品组装：共享根栅栏、逐会话 Pi 代理与根停止编排。 */
export { WorkbenchWorkspace };
export type { WorkbenchSessionPrompt, WorkbenchWorkspaceOptions };
