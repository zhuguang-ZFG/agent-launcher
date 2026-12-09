// F11 命令分发器：统一入口 help/snapshot/availability/parse/complete/validate/preview/execute/status/cancel。
// 可用性查询零领域准备；预览冻结语义；批准只消费一次；相同 OperationId 重放返回原回执，语义变化返回 OperationConflict。

import { randomUUID } from "node:crypto";
import { ContractError, commandQueryDigests, validateContract } from "../../../contracts/src/index.ts";
import type {
    CommandAvailability, CommandAvailabilityRequest, CommandDefinition, CommandHelpResult, CommandInvocation,
    CommandPreview, CommandResult, ImmutableReference, JsonValue, OperationReceipt, QueryContext, RegistrySnapshot,
    SessionModeChangePlan, SessionModeChangeRequest, SessionModeSnapshot, Sha256, Uuid,
} from "../../../contracts/src/index.ts";
import {
    CommandRegistry, effectivePolicy, sha256Hex, validateCommandParameters, validateParameterDraft,
} from "./registry.ts";
import type {
    ParameterIssue, RegisteredCommand, UnavailableReason,
} from "./registry.ts";
import { parseSlashText, suggestCompletion } from "./parser.ts";
import type {
    CompletionResult, DeprecatedAliasNotice, ParseIssue, ParsedControlFlags, ParsedCommand,
} from "./parser.ts";
import {
    buildCommandPreview, computeInvocationIntentDigest, computeRequestDigest, computePreparedInputDigest,
    createFixtureCommandJournal, verifyPreparedCommandInput,
} from "./preview.ts";
import type {
    CommandApprovalLedger, CommandSubmissionJournal, FrozenCommandSubmission, PreparedCommandInput, ResolvedDomainPlan,
} from "./preview.ts";
import { SessionModeService } from "../sessions/modes.ts";
import type {
    ModePreviewContext, SessionModeQueryContext, SessionModeState,
} from "../sessions/modes.ts";

function invalidInput(message: string): never {
    throw new ContractError("InvalidInput", message);
}

function errorMessage(error: unknown): string {
    return error instanceof Error ? error.message : String(error);
}

function formatIssues(issues: readonly { path: string; code: string; message: string }[]): string {
    return issues.map(issue => `${issue.path}: ${issue.message}`).join("；");
}

export interface SubcommandControls {
    /** 已封存的受控本地输入（读取、1 MiB/JSON/UTF-8 限制由调用方完成）；不接受路径或 URL。 */
    inputFile?: PreparedCommandInput;
    /** 同一份冻结域计划：id+digest+本体。 */
    plan?: { id: Uuid; digest: Sha256; value: JsonValue };
    /** CLI 的 --preview；只在预览请求中有意义。 */
    preview?: boolean;
    approvalId?: Uuid;
    previewId?: Uuid;
    previewDigest?: Sha256;
}

export interface CommandPreviewRequest {
    invocation: CommandInvocation;
    context: QueryContext;
    controls?: SubcommandControls;
}

export interface CommandExecutionRequest {
    operationId: Uuid;
    context: QueryContext;
    invocation?: CommandInvocation;
    controls?: SubcommandControls;
    previewId?: Uuid;
    previewDigest?: Sha256;
    approvalId?: Uuid;
    /** 调用方断言；与冻结预览不一致时返回 PreviewStale，不执行。 */
    asserted?: { commandId?: string; action?: string | null; sessionId?: Uuid };
}

export interface CommandValidationIssue {
    code: string;
    path: string;
    message: string;
}

export interface CommandValidationResult {
    valid: boolean;
    action: string | null;
    issues: CommandValidationIssue[];
    normalizedInvocation?: CommandInvocation;
}

export interface ParsedCommandInvocation {
    invocation: CommandInvocation;
    controls: ParsedControlFlags;
    deprecated?: DeprecatedAliasNotice;
}

export interface SessionModeCommandRuntime {
    service: SessionModeService;
    readState(sessionId: Uuid): SessionModeState | undefined;
    commitState(previous: SessionModeState, next: SessionModeState): void;
    queryContext(state: SessionModeState): SessionModeQueryContext;
    previewContext(state: SessionModeState): ModePreviewContext;
    /** 当前本地事实阻断 apply 时返回原因；query 不受影响。 */
    applyBlocked?(state: SessionModeState): UnavailableReason | undefined;
}

export interface SessionModeRuntimeStats {
    queries: number;
    previews: number;
    applies: number;
}

export interface FixtureSessionModeRuntime extends SessionModeCommandRuntime {
    stats: SessionModeRuntimeStats;
}

export interface FixtureSessionModeRuntimeOptions {
    service: SessionModeService;
    states: Iterable<SessionModeState>;
    capabilityPreviewRef: ImmutableReference;
    cursor: { streamId: Uuid; streamEpoch: Uuid; sequence: number };
    applyBlocked?: (state: SessionModeState) => UnavailableReason | undefined;
    pendingOperations?: ModePreviewContext["pendingOperations"];
    pendingInputEntries?: ModePreviewContext["pendingInputEntries"];
    runningOperationRefs?: readonly ImmutableReference[];
}

/** 夹具运行时：领域状态由调用方持有；stats 只用于证明可用性查询零领域副作用。 */
export function createFixtureSessionModeRuntime(options: FixtureSessionModeRuntimeOptions): FixtureSessionModeRuntime {
    const states = new Map<Uuid, SessionModeState>();
    for (const state of options.states) states.set(state.sessionId, state);
    const stats: SessionModeRuntimeStats = { queries: 0, previews: 0, applies: 0 };
    const runtime: FixtureSessionModeRuntime = {
        service: options.service,
        stats,
        readState: sessionId => states.get(sessionId),
        commitState: (previous, next) => {
            if (next.sessionId !== previous.sessionId) invalidInput("会话模式运行时不能跨会话提交");
            states.set(next.sessionId, next);
            stats.applies += 1;
        },
        queryContext: () => {
            stats.queries += 1;
            return {
                cursor: { ...options.cursor },
                capabilityPreviewRef: options.capabilityPreviewRef,
            };
        },
        previewContext: () => {
            stats.previews += 1;
            return {
                effectiveCapabilityPreviewRef: options.capabilityPreviewRef,
                pendingOperations: options.pendingOperations ?? [],
                pendingInputEntries: options.pendingInputEntries ?? [],
                runningOperationRefs: options.runningOperationRefs ?? [],
            };
        },
    };
    if (options.applyBlocked !== undefined) runtime.applyBlocked = options.applyBlocked;
    return runtime;
}

export interface CommandDispatcherOptions {
    registry: CommandRegistry;
    sessionModes?: SessionModeCommandRuntime;
    journal?: CommandSubmissionJournal;
    approvals?: CommandApprovalLedger;
    now?: () => Date;
    /** 无批准时的授权判定；缺省只有空权限范围通过。 */
    isAuthorized?: (requirements: readonly string[], context: QueryContext) => boolean;
    previewLifetimeMs?: number;
}

interface FrozenPreviewRecord {
    preview: CommandPreview;
    definitionId: string;
    definitionVersion: string;
    definitionDigest: Sha256;
    action: string | null;
    parameters: Record<string, JsonValue>;
    context: QueryContext;
    identity: {
        workspaceId: Uuid;
        projectId?: Uuid;
        targetId?: Uuid;
        sessionId?: Uuid;
    };
    preparedInput?: PreparedCommandInput;
    domainPlan?: ResolvedDomainPlan;
    previewOnly: boolean;
}

const sessionModeRequestSchemaId = "SessionModeChangeRequest";

function definitionIntentInput(entry: RegisteredCommand, invocation: CommandInvocation, action: string | null): {
    definition: CommandDefinition;
    definitionDigest: Sha256;
    schema: RegisteredCommand["schema"];
    action: string | null;
    parameters: Record<string, JsonValue>;
    workspaceId: Uuid;
    projectId?: Uuid;
    targetId?: Uuid;
    sessionId?: Uuid;
} {
    return {
        definition: entry.definition,
        definitionDigest: entry.digest,
        schema: entry.schema,
        action,
        parameters: invocation.parameters,
        workspaceId: invocation.workspaceId,
        ...(invocation.projectId === undefined ? {} : { projectId: invocation.projectId }),
        ...(invocation.targetId === undefined ? {} : { targetId: invocation.targetId }),
        ...(invocation.sessionId === undefined ? {} : { sessionId: invocation.sessionId }),
    };
}

export function createCommandInvocation(registry: CommandRegistry, input: {
    commandIdOrAlias: string;
    context: QueryContext;
    parameters: Record<string, JsonValue>;
    source?: CommandInvocation["source"];
    invocationId?: Uuid;
    registryRevision?: number;
}): CommandInvocation {
    const entry = registry.require(input.commandIdOrAlias);
    const checked = validateCommandParameters(entry.schema, input.parameters);
    if (checked.issues.length > 0) {
        throw new ContractError("InvalidInput", `参数校验失败：${formatIssues(checked.issues)}`);
    }
    const invocation: CommandInvocation = {
        invocationId: input.invocationId ?? randomUUID(),
        commandId: entry.definition.id,
        commandVersion: entry.definition.version,
        registryRevision: input.registryRevision ?? registry.revision,
        source: input.source ?? "slash",
        workspaceId: input.context.workspaceId,
        ...(input.context.projectId === undefined ? {} : { projectId: input.context.projectId }),
        ...(input.context.targetId === undefined ? {} : { targetId: input.context.targetId }),
        ...(input.context.sessionId === undefined ? {} : { sessionId: input.context.sessionId }),
        parameters: input.parameters,
        contextRevision: input.context.contextRevision,
        intentDigest: computeInvocationIntentDigest({
            definition: entry.definition,
            definitionDigest: entry.digest,
            schema: entry.schema,
            action: checked.action,
            parameters: input.parameters,
            workspaceId: input.context.workspaceId,
            ...(input.context.projectId === undefined ? {} : { projectId: input.context.projectId }),
            ...(input.context.targetId === undefined ? {} : { targetId: input.context.targetId }),
            ...(input.context.sessionId === undefined ? {} : { sessionId: input.context.sessionId }),
        }),
    };
    return validateContract("CommandInvocation", invocation);
}

export class CommandDispatcher {
    readonly #registry: CommandRegistry;
    readonly #sessionModes: SessionModeCommandRuntime | undefined;
    readonly #journal: CommandSubmissionJournal;
    readonly #approvals: CommandApprovalLedger | undefined;
    readonly #now: () => Date;
    readonly #isAuthorized: ((requirements: readonly string[], context: QueryContext) => boolean) | undefined;
    readonly #previewLifetimeMs: number;
    readonly #previews = new Map<Uuid, FrozenPreviewRecord>();

    constructor(options: CommandDispatcherOptions) {
        this.#registry = options.registry;
        this.#sessionModes = options.sessionModes;
        this.#journal = options.journal ?? createFixtureCommandJournal();
        this.#approvals = options.approvals;
        this.#now = options.now ?? (() => new Date());
        this.#isAuthorized = options.isAuthorized;
        this.#previewLifetimeMs = options.previewLifetimeMs ?? 5 * 60 * 1000;
    }

    get registry(): CommandRegistry {
        return this.#registry;
    }

    get journal(): CommandSubmissionJournal {
        return this.#journal;
    }

    /** 帮助只读目录与同版定义；没有全局 enabled 开关，状态来自 CommandOverview。 */
    async help(commandIdOrAlias: string, context: QueryContext, options: { version?: string } = {}): Promise<CommandHelpResult> {
        validateContract("QueryContext", context);
        return this.#registry.help(commandIdOrAlias, options);
    }

    /** 目录快照：当前可见贡献 + overview 状态；历史版本仍可按版本取帮助。 */
    async snapshot(context: QueryContext): Promise<RegistrySnapshot> {
        validateContract("QueryContext", context);
        return this.#registry.snapshot(this.#now);
    }

    /**
     * 可用性：只依据请求草稿、同版定义与当前本地服务事实计算。
     * 不构造计划/批准/OperationId，不调用领域 prepare、扫描、模型、网络或设备。
     */
    async availability(request: CommandAvailabilityRequest): Promise<CommandAvailability> {
        let validated: CommandAvailabilityRequest;
        let digests: { contextDigest: Sha256; parametersDigest: Sha256 };
        // 契约禁止 parametersDraft 内出现 action（动作只属于请求顶层）。先把这类请求归为
        // unavailable/InvalidInput，而不是在剥壳校验里变成外壳异常。
        const duplicateAction = request !== undefined && request !== null && typeof request === "object" &&
            request.parametersDraft !== null && typeof request.parametersDraft === "object" &&
            !Array.isArray(request.parametersDraft) && Object.hasOwn(request.parametersDraft, "action");
        try {
            if (duplicateAction) {
                const rawDraft = request.parametersDraft;
                const { action: _duplicateAction, ...remainingDraft } = rawDraft;
                validated = validateContract("CommandAvailabilityRequest", {
                    ...request,
                    parametersDraft: remainingDraft,
                });
                digests = {
                    contextDigest: sha256Hex(validated.context),
                    parametersDigest: sha256Hex({ action: validated.action, parametersDraft: rawDraft }),
                };
            } else {
                validated = validateContract("CommandAvailabilityRequest", request);
                digests = commandQueryDigests(validated);
            }
        } catch (error) {
            invalidInput(`可用性请求外壳不合法：${errorMessage(error)}`);
        }
        if (validated.context.contextRevision !== validated.query.selectionRevision) {
            invalidInput("context.contextRevision 必须等于 query.selectionRevision；过期视图的响应会被丢弃");
        }
        if (duplicateAction) {
            return this.#availability(validated, digests, "unavailable", {
                reasonCode: "InvalidInput",
                explanation: "action 必须放在请求顶层，不能重复出现在 parametersDraft",
                issues: [{ path: "action", code: "InvalidInput", message: "顶层 action 与参数内 action 重复" }],
            });
        }
        const entry = this.#registry.resolve(validated.commandId, validated.commandVersion);
        if (entry === undefined) {
            if (!this.#registry.hasId(validated.commandId)) {
                throw new ContractError("UnknownCommand", `未知命令「${validated.commandId}」；不会执行任何动作`);
            }
            return this.#availability(validated, digests, "unavailable", {
                reasonCode: "PreviewStale",
                explanation: `命令版本 ${validated.commandVersion} 已不是当前版本；请重新发现并刷新定义`,
                issues: [{ path: "commandVersion", code: "PreviewStale", message: "定义版本不匹配" }],
            });
        }
        if (entry.digest !== validated.definitionDigest) {
            return this.#availability(validated, digests, "unavailable", {
                reasonCode: "PreviewStale",
                explanation: "definitionDigest 与当前注册定义不一致；请重新获取定义后再查询",
                issues: [{ path: "definitionDigest", code: "PreviewStale", message: "定义摘要不匹配" }],
            });
        }
        if (!entry.current) {
            return this.#availability(validated, digests, "unavailable", {
                reasonCode: "PreviewStale",
                explanation: "该命令版本已不是当前版本；仅保留帮助与历史回执查询",
                issues: [{ path: "commandVersion", code: "PreviewStale", message: "版本已退役" }],
            });
        }
        if (!entry.executable) {
            const reason = entry.unavailability ?? {
                reasonCode: "CapabilityUnavailable",
                explanation: "该命令当前只登记元数据，没有可执行实现",
            };
            return this.#availability(validated, digests, "unavailable", {
                reasonCode: reason.reasonCode,
                explanation: reason.explanation,
                issues: [{ path: "commandId", code: reason.reasonCode, message: reason.explanation }],
            });
        }

        const draft = validated.parametersDraft;
        const schema = entry.schema;
        if (schema.actionProperty !== undefined && Object.hasOwn(draft, schema.actionProperty)) {
            return this.#availability(validated, digests, "unavailable", {
                reasonCode: "InvalidInput",
                explanation: "action 必须放在请求顶层，不能重复出现在 parametersDraft",
                issues: [{ path: schema.actionProperty, code: "InvalidInput", message: "顶层 action 与参数内 action 重复" }],
            });
        }
        if (schema.actionProperty !== undefined && validated.action !== null &&
            !(schema.actionValues ?? []).includes(validated.action)) {
            return this.#availability(validated, digests, "unavailable", {
                reasonCode: "InvalidInput",
                explanation: `未知动作 ${validated.action}；可选 ${(schema.actionValues ?? []).join(" / ")}`,
                issues: [{ path: "action", code: "InvalidInput", message: "动作不在同版 schema 中" }],
            });
        }
        if (schema.actionProperty === undefined && validated.action !== null) {
            return this.#availability(validated, digests, "unavailable", {
                reasonCode: "InvalidInput",
                explanation: "该命令不声明动作分支，请求顶层 action 必须为 null",
                issues: [{ path: "action", code: "InvalidInput", message: "不接受动作" }],
            });
        }
        const draftValidation = validateParameterDraft(schema, draft, validated.action);
        if (draftValidation.invalid.length > 0) {
            return this.#availability(validated, digests, "unavailable", {
                reasonCode: "InvalidInput",
                explanation: `参数与当前动作或同版 schema 冲突：${formatIssues(draftValidation.invalid)}`,
                issues: draftValidation.invalid,
            });
        }
        if (schema.actionProperty !== undefined && validated.action === null) {
            return this.#availability(validated, digests, "needs-input", {
                reasonCode: "MissingInput",
                explanation: "需要选择动作后才能继续；查询不会执行任何动作",
                issues: draftValidation.missing,
                remedies: [{ commandId: entry.definition.id, parameters: { ...draft } }],
            });
        }
        const policy = effectivePolicy(entry, validated.action);
        const contextIssues: ParameterIssue[] = [];
        if (policy.contextRequirements.includes("project") && validated.context.projectId === undefined) {
            contextIssues.push({ path: "context.projectId", code: "InvalidInput", message: "该命令需要显式工程上下文" });
        }
        if (policy.contextRequirements.includes("target") && validated.context.targetId === undefined) {
            contextIssues.push({ path: "context.targetId", code: "InvalidInput", message: "该命令需要显式目标上下文" });
        }
        if (policy.contextRequirements.includes("session") && validated.context.sessionId === undefined) {
            contextIssues.push({ path: "context.sessionId", code: "InvalidInput", message: "该命令需要显式会话上下文" });
        }
        if (policy.contextRequirements.includes("device")) {
            contextIssues.push({ path: "context", code: "InvalidInput", message: "当前上下文不携带设备身份，无法满足设备要求" });
        }
        if (contextIssues.length > 0) {
            return this.#availability(validated, digests, "unavailable", {
                reasonCode: "InvalidInput",
                explanation: `上下文缺少必需身份：${formatIssues(contextIssues)}`,
                issues: contextIssues,
            });
        }
        if (entry.internal === "session-mode") {
            if (this.#sessionModes === undefined) {
                return this.#availability(validated, digests, "unavailable", {
                    reasonCode: "CapabilityUnavailable",
                    explanation: "当前进程没有会话模式运行时；查询不会启动模型、工具或设备",
                    issues: [{ path: "commandId", code: "CapabilityUnavailable", message: "会话模式服务不可用" }],
                });
            }
            const sessionId = validated.context.sessionId as Uuid;
            const state = this.#sessionModes.readState(sessionId);
            if (state === undefined) {
                return this.#availability(validated, digests, "unavailable", {
                    reasonCode: "InvalidInput",
                    explanation: "显式会话不存在或不可见；不猜最近会话",
                    issues: [{ path: "context.sessionId", code: "InvalidInput", message: "会话不存在或不可见" }],
                });
            }
            if (validated.action === "apply") {
                const blocked = this.#sessionModes.applyBlocked?.(state);
                if (blocked !== undefined) {
                    return this.#availability(validated, digests, "unavailable", {
                        reasonCode: blocked.reasonCode,
                        explanation: blocked.explanation,
                        issues: [{ path: "action", code: blocked.reasonCode, message: blocked.explanation }],
                    });
                }
            }
        }
        if (draftValidation.missing.length > 0) {
            return this.#availability(validated, digests, "needs-input", {
                reasonCode: "MissingInput",
                explanation: "缺少必填输入；补全后重新查询或生成预览，查询本身不执行动作",
                issues: draftValidation.missing,
                remedies: [{ commandId: entry.definition.id, parameters: { ...draft } }],
            });
        }
        return this.#availability(validated, digests, "available", {});
    }

    #availability(
        request: CommandAvailabilityRequest,
        digests: { contextDigest: Sha256; parametersDigest: Sha256 },
        state: CommandAvailability["state"],
        detail: {
            reasonCode?: string;
            explanation?: string;
            issues?: readonly ParameterIssue[];
            remedies?: CommandAvailability["remedies"];
        },
    ): CommandAvailability {
        const response: CommandAvailability = {
            commandId: request.commandId,
            commandVersion: request.commandVersion,
            definitionDigest: request.definitionDigest,
            action: request.action,
            query: request.query,
            contextRevision: request.context.contextRevision,
            contextDigest: digests.contextDigest,
            parametersDigest: digests.parametersDigest,
            registryRevision: this.#registry.revision,
            permissionEpoch: request.context.permissionEpoch,
            state,
            issues: (detail.issues ?? []).map(issue => ({ path: issue.path, code: issue.code, message: issue.message })),
            remedies: detail.remedies ?? [],
        };
        if (detail.reasonCode !== undefined) response.reasonCode = detail.reasonCode;
        if (detail.explanation !== undefined) response.explanation = detail.explanation;
        if (state === "available" && (response.reasonCode !== undefined || response.issues.length > 0)) {
            throw new ContractError("InvalidContract", "可用结果不能携带未解决问题或原因");
        }
        return validateContract("CommandAvailability", response);
    }

    /** 解析斜杠输入并构造 invocation；普通文本/代码块/IME 永不触发动作。 */
    async parse(
        text: string, context: QueryContext,
        options: { source?: "slash" | "cli"; compositionActive?: boolean } = {},
    ): Promise<ParsedCommandInvocation> {
        validateContract("QueryContext", context);
        const outcome = parseSlashText(text, {
            resolveCommand: alias => this.#registry.resolveForParse(alias),
            suggestAliases: prefix => this.#registry.suggestAliases(prefix),
            source: options.source ?? "slash",
            ...(options.compositionActive === undefined ? {} : { compositionActive: options.compositionActive }),
        });
        if (outcome.kind === "text") {
            invalidInput("普通文本、代码块或输入法组合状态不会触发命令动作；输入保留为草稿");
        }
        if (outcome.kind === "invalid") {
            const unknown = outcome.issues.find(issue => issue.code === "UnknownCommand");
            if (unknown !== undefined) throw new ContractError("UnknownCommand", unknown.message);
            throw new ContractError("InvalidInput", outcome.issues.map(issue => formatParseIssue(text, issue)).join("；"));
        }
        const parsed = this.#invocationFromParsed(outcome, context);
        const checked = this.#validateEntry(parsed.entry, parsed.invocation);
        if (!checked.valid) throw new ContractError("InvalidInput", `参数校验失败：${formatIssues(checked.issues)}`);
        const result: ParsedCommandInvocation = { invocation: parsed.invocation, controls: outcome.controls };
        if (outcome.deprecated !== undefined) result.deprecated = outcome.deprecated;
        return result;
    }

    #invocationFromParsed(command: ParsedCommand, context: QueryContext): { entry: RegisteredCommand; invocation: CommandInvocation } {
        const entry = this.#registry.require(command.commandId, command.commandVersion);
        const controls = command.controls;
        if (controls.workspaceId !== undefined && controls.workspaceId !== context.workspaceId) {
            invalidInput("--workspace 与调用上下文工作区不一致");
        }
        if (controls.projectId !== undefined && context.projectId !== undefined && controls.projectId !== context.projectId) {
            invalidInput("--project 与调用上下文工程不一致；不接受跨工程猜测");
        }
        if (controls.sessionId !== undefined && context.sessionId !== undefined && controls.sessionId !== context.sessionId) {
            invalidInput("--session 与调用上下文会话不一致；不接受跨会话猜测");
        }
        if (controls.targetId !== undefined && context.targetId !== undefined && controls.targetId !== context.targetId) {
            invalidInput("--target 与调用上下文目标不一致");
        }
        const workspaceId = context.workspaceId;
        const projectId = controls.projectId ?? context.projectId;
        const targetId = controls.targetId ?? context.targetId;
        const sessionId = controls.sessionId ?? context.sessionId;
        const invocation: CommandInvocation = {
            invocationId: randomUUID(),
            commandId: entry.definition.id,
            commandVersion: entry.definition.version,
            registryRevision: this.#registry.revision,
            source: command.source,
            workspaceId,
            ...(projectId === undefined ? {} : { projectId }),
            ...(targetId === undefined ? {} : { targetId }),
            ...(sessionId === undefined ? {} : { sessionId }),
            parameters: command.parameters,
            contextRevision: context.contextRevision,
            intentDigest: computeInvocationIntentDigest({
                definition: entry.definition,
                definitionDigest: entry.digest,
                schema: entry.schema,
                action: command.action,
                parameters: command.parameters,
                workspaceId,
                ...(projectId === undefined ? {} : { projectId }),
                ...(targetId === undefined ? {} : { targetId }),
                ...(sessionId === undefined ? {} : { sessionId }),
            }),
        };
        return { entry, invocation: validateContract("CommandInvocation", invocation) };
    }

    async complete(text: string, cursor: number, bufferRevision: number, context: QueryContext): Promise<CompletionResult> {
        validateContract("QueryContext", context);
        return suggestCompletion(text, cursor, bufferRevision, this.#registry.completionCommands());
    }

    /** 结构校验：只报告问题，不执行、不生成计划或批准。 */
    async validate(invocation: CommandInvocation): Promise<CommandValidationResult> {
        try {
            validateContract("CommandInvocation", invocation);
        } catch (error) {
            return {
                valid: false,
                action: null,
                issues: [{ code: "InvalidInput", path: "invocation", message: `调用外壳不合法：${errorMessage(error)}` }],
            };
        }
        const entry = this.#registry.resolve(invocation.commandId, invocation.commandVersion);
        if (entry === undefined) {
            const code = this.#registry.hasId(invocation.commandId) ? "PreviewStale" : "UnknownCommand";
            return {
                valid: false,
                action: null,
                issues: [{ code, path: "commandId", message: `命令 ${invocation.commandId}@${invocation.commandVersion} 不可用` }],
            };
        }
        const checked = this.#validateEntry(entry, invocation);
        const result: CommandValidationResult = {
            valid: checked.valid,
            action: checked.action,
            issues: checked.issues,
        };
        if (checked.valid) {
            result.normalizedInvocation = {
                ...invocation,
                intentDigest: checked.expectedIntentDigest as Sha256,
            };
        }
        return result;
    }

    #validateEntry(entry: RegisteredCommand, invocation: CommandInvocation): {
        valid: boolean;
        action: string | null;
        issues: CommandValidationIssue[];
        expectedIntentDigest?: Sha256;
    } {
        const parameterResult = validateCommandParameters(entry.schema, invocation.parameters);
        const issues: CommandValidationIssue[] = parameterResult.issues.map(issue => ({ ...issue }));
        const expectedIntentDigest = computeInvocationIntentDigest(definitionIntentInput(entry, invocation, parameterResult.action));
        if (issues.length === 0 && expectedIntentDigest !== invocation.intentDigest) {
            issues.push({
                code: "PreviewStale",
                path: "intentDigest",
                message: "invocation.intentDigest 与冻结语义不一致；请重新解析或重新预览",
            });
        }
        return {
            valid: issues.length === 0,
            action: parameterResult.action,
            issues,
            expectedIntentDigest,
        };
    }

    /** 生成冻结预览；预览不接受批准或既有 preview 引用，input-file 与 plan 互斥。 */
    async preview(request: CommandPreviewRequest): Promise<CommandPreview> {
        let invocation: CommandInvocation;
        let context: QueryContext;
        try {
            invocation = validateContract("CommandInvocation", request.invocation);
            context = validateContract("QueryContext", request.context);
        } catch (error) {
            invalidInput(`预览请求外壳不合法：${errorMessage(error)}`);
        }
        this.#requireMatchingContext(invocation, context);
        const controls = request.controls ?? {};
        const entry = this.#registry.resolve(invocation.commandId, invocation.commandVersion);
        if (entry === undefined) {
            if (!this.#registry.hasId(invocation.commandId)) {
                throw new ContractError("UnknownCommand", `未知命令「${invocation.commandId}」`);
            }
            throw new ContractError("PreviewStale", "命令版本已不是当前版本；请重新发现");
        }
        if (!entry.current) throw new ContractError("PreviewStale", "命令定义已升级；旧预览必须重新生成");
        if (!entry.executable) {
            throw new ContractError(entry.unavailability?.reasonCode ?? "CapabilityUnavailable",
                entry.unavailability?.explanation ?? "该命令没有可执行实现");
        }
        const checked = this.#validateEntry(entry, invocation);
        if (!checked.valid) throw new ContractError("InvalidInput", `参数校验失败：${formatIssues(checked.issues)}`);
        if (controls.previewId !== undefined || controls.previewDigest !== undefined) {
            invalidInput("预览请求不接受 preview-id/preview-digest；这些引用只在提交冻结预览时使用");
        }
        if (controls.approvalId !== undefined) {
            invalidInput("预览请求不接受批准；批准在提交时一次性消费");
        }
        if (controls.inputFile !== undefined && controls.plan !== undefined) {
            invalidInput("input-file 与 plan/digest 互斥；只能引用一种冻结输入");
        }
        const action = checked.action;
        if (entry.internal === "session-mode") {
            return this.#previewSessionMode(entry, invocation, context, action, controls);
        }
        return this.#previewGeneric(entry, invocation, context, action, controls);
    }

    #requireMatchingContext(invocation: CommandInvocation, context: QueryContext): void {
        if (invocation.workspaceId !== context.workspaceId) {
            invalidInput("invocation.workspaceId 与 QueryContext.workspaceId 不一致");
        }
        if (invocation.projectId !== undefined && context.projectId !== undefined && invocation.projectId !== context.projectId) {
            invalidInput("invocation.projectId 与 QueryContext.projectId 不一致");
        }
        if (invocation.targetId !== undefined && context.targetId !== undefined && invocation.targetId !== context.targetId) {
            invalidInput("invocation.targetId 与 QueryContext.targetId 不一致");
        }
        if (invocation.sessionId !== undefined && context.sessionId !== undefined && invocation.sessionId !== context.sessionId) {
            invalidInput("invocation.sessionId 与 QueryContext.sessionId 不一致");
        }
        if (invocation.contextRevision !== context.contextRevision) {
            invalidInput("invocation.contextRevision 与 QueryContext.contextRevision 不一致");
        }
    }

    #verifyPreparedInput(entry: RegisteredCommand, action: string | null, input: PreparedCommandInput): PreparedCommandInput {
        verifyPreparedCommandInput(input);
        if (entry.internal === "session-mode" && action === "apply") {
            if (input.schemaId !== sessionModeRequestSchemaId || input.requestType !== sessionModeRequestSchemaId) {
                invalidInput("session.mode apply 只接受 schemaId/requestType 为 SessionModeChangeRequest 的受控输入");
            }
            return input;
        }
        const declared = action === null ? undefined : entry.typedRequests[action];
        if (declared === undefined || declared.schemaId !== input.schemaId) {
            invalidInput(`动作 ${action ?? "<none>"} 不接受 input-file；输入 schema 未由该动作声明`);
        }
        if (input.digest !== computePreparedInputDigest(input.requestType, input.request)) {
            invalidInput("输入文件摘要不一致");
        }
        return input;
    }

    #acceptDomainPlan(
        entry: RegisteredCommand, action: string | null,
        plan: { id: Uuid; digest: Sha256; value: JsonValue },
        expectedKind: NonNullable<CommandPreview["domainPlanRef"]>["kind"],
    ): ResolvedDomainPlan {
        const value = plan.value;
        if (typeof value !== "object" || value === null || Array.isArray(value)) {
            invalidInput("domain plan 必须是 JSON 对象");
        }
        const record = value as Record<string, JsonValue>;
        const kind = record.kind;
        if (kind !== expectedKind) {
            invalidInput(`域计划类型必须是 ${expectedKind}；不接受其他分支计划`);
        }
        if (record.id !== plan.id) invalidInput("域计划 id 与计划引用不一致");
        if (record.digest !== plan.digest) invalidInput("域计划 digest 与计划引用不一致");
        if (typeof record.action !== "string") invalidInput("域计划缺少 action");
        if (record.action !== action) invalidInput(`域计划 action ${record.action} 与所选动作 ${action ?? "<none>"} 不一致`);
        if (typeof record.contextBindingDigest !== "string" || !/^[0-9a-f]{64}$/u.test(record.contextBindingDigest)) {
            invalidInput("域计划缺少 contextBindingDigest");
        }
        return {
            kind: expectedKind,
            id: plan.id,
            digest: plan.digest,
            action: record.action,
            contextBindingDigest: record.contextBindingDigest as Sha256,
            value,
        };
    }

    #previewGeneric(
        entry: RegisteredCommand, invocation: CommandInvocation, context: QueryContext,
        action: string | null, controls: SubcommandControls,
    ): CommandPreview {
        const policy = effectivePolicy(entry, action);
        const preparedInput = controls.inputFile === undefined ? undefined : this.#verifyPreparedInput(entry, action, controls.inputFile);
        if (controls.inputFile !== undefined && preparedInput === undefined) invalidInput("input-file 校验失败");
        if (controls.plan !== undefined) {
            invalidInput("通用命令不接受外部域计划；域计划只能由对应领域服务生成（如 SessionModeChangePlan）");
        }
        const resources: ImmutableReference[] = [];
        if (preparedInput !== undefined) {
            resources.push({ id: preparedInput.artifactId, version: "1", digest: preparedInput.digest });
        }
        const preview = buildCommandPreview({
            definition: entry.definition,
            definitionDigest: entry.digest,
            schema: entry.schema,
            action,
            parameters: invocation.parameters,
            workspaceId: invocation.workspaceId,
            ...(invocation.projectId === undefined ? {} : { projectId: invocation.projectId }),
            ...(invocation.targetId === undefined ? {} : { targetId: invocation.targetId }),
            ...(invocation.sessionId === undefined ? {} : { sessionId: invocation.sessionId }),
            ...(preparedInput === undefined ? {} : {
                preparedInputRef: { schemaId: preparedInput.schemaId, artifactId: preparedInput.artifactId, digest: preparedInput.digest },
            }),
            resources,
            permissionEpoch: context.permissionEpoch,
            authorizationRequirements: policy.permissionScopes,
            expiresAt: new Date(this.#now().getTime() + this.#previewLifetimeMs).toISOString(),
        });
        this.#previews.set(preview.previewId, {
            preview,
            definitionId: entry.definition.id,
            definitionVersion: entry.definition.version,
            definitionDigest: entry.digest,
            action,
            parameters: invocation.parameters,
            context,
            identity: {
                workspaceId: invocation.workspaceId,
                ...(invocation.projectId === undefined ? {} : { projectId: invocation.projectId }),
                ...(invocation.targetId === undefined ? {} : { targetId: invocation.targetId }),
                ...(invocation.sessionId === undefined ? {} : { sessionId: invocation.sessionId }),
            },
            ...(preparedInput === undefined ? {} : { preparedInput }),
            previewOnly: action !== null && entry.previewOnlyActions.includes(action),
        });
        return preview;
    }

    #previewSessionMode(
        entry: RegisteredCommand, invocation: CommandInvocation, context: QueryContext,
        action: string | null, controls: SubcommandControls,
    ): CommandPreview {
        if (action === "query") {
            invalidInput("session.mode query 是只读动作，直接执行即可；不生成预览");
        }
        if (action !== "apply") invalidInput("session.mode 只支持 query 与 apply 动作");
        const runtime = this.#sessionModes;
        if (runtime === undefined) {
            throw new ContractError("CapabilityUnavailable", "当前进程没有会话模式运行时，无法预览模式变更");
        }
        const sessionId = invocation.sessionId;
        if (sessionId === undefined) invalidInput("session.mode apply 需要显式会话上下文（--session）");
        const state = runtime.readState(sessionId);
        if (state === undefined) invalidInput("显式会话不存在或不可见；不猜最近会话");
        const policy = effectivePolicy(entry, action);
        const preparedInput = controls.inputFile === undefined
            ? undefined
            : this.#verifyPreparedInput(entry, action, controls.inputFile);
        if (controls.inputFile !== undefined && preparedInput === undefined) invalidInput("input-file 校验失败");
        if (controls.inputFile !== undefined && controls.plan !== undefined) {
            invalidInput("input-file 与 plan/digest 互斥；apply 只接受一种冻结输入");
        }
        let plan: SessionModeChangePlan;
        let domainPlan: ResolvedDomainPlan;
        if (preparedInput !== undefined) {
            let request: SessionModeChangeRequest;
            try {
                request = validateContract("SessionModeChangeRequest", preparedInput.request);
            } catch (error) {
                invalidInput(`输入文件请求不符合同版 SessionModeChangeRequest：${errorMessage(error)}`);
            }
            if (request.sessionId !== state.sessionId) {
                invalidInput("输入文件请求的 sessionId 与会话模式状态不一致");
            }
            plan = runtime.service.previewModeChange(state, request, runtime.previewContext(state));
            domainPlan = {
                kind: "SessionModeChangePlan",
                id: plan.id,
                digest: plan.digest,
                action: plan.action,
                contextBindingDigest: plan.contextBindingDigest,
                value: plan as unknown as JsonValue,
            };
        } else if (controls.plan !== undefined) {
            domainPlan = this.#acceptDomainPlan(entry, action, controls.plan, "SessionModeChangePlan");
            let validated: SessionModeChangePlan;
            try {
                validated = validateContract("SessionModeChangePlan", domainPlan.value);
            } catch (error) {
                invalidInput(`域计划不符合同版 SessionModeChangePlan：${errorMessage(error)}`);
            }
            if (validated.sessionId !== state.sessionId) {
                invalidInput("域计划的 sessionId 与会话模式状态不一致；不接受跨会话计划");
            }
            if (validated.action !== "apply") invalidInput("域计划 action 必须是 apply");
            if (controls.plan.id !== validated.id || controls.plan.digest !== validated.digest) {
                throw new ContractError("PreviewStale", "plan/digest 与域计划本体不一致");
            }
            plan = validated;
            domainPlan = {
                kind: "SessionModeChangePlan",
                id: plan.id,
                digest: plan.digest,
                action: plan.action,
                contextBindingDigest: plan.contextBindingDigest,
                value: plan as unknown as JsonValue,
            };
        } else {
            invalidInput("session.mode apply 需要 input-file+preview，或同一 plan/digest+preview；两者互斥");
        }
        if (Date.parse(plan.expiresAt) <= this.#now().getTime()) {
            throw new ContractError("PreviewStale", "域计划已经过期；请重新查询并生成新计划");
        }
        const stateRef: ImmutableReference = {
            id: state.sessionId,
            version: String(state.modeRevision),
            digest: sha256Hex({ sessionId: state.sessionId, sessionRevision: state.sessionRevision, modeRevision: state.modeRevision }),
        };
        const preview = buildCommandPreview({
            definition: entry.definition,
            definitionDigest: entry.digest,
            schema: entry.schema,
            action,
            parameters: invocation.parameters,
            workspaceId: invocation.workspaceId,
            ...(invocation.projectId === undefined ? {} : { projectId: invocation.projectId }),
            ...(invocation.targetId === undefined ? {} : { targetId: invocation.targetId }),
            sessionId: state.sessionId,
            ...(preparedInput === undefined ? {} : {
                preparedInputRef: { schemaId: preparedInput.schemaId, artifactId: preparedInput.artifactId, digest: preparedInput.digest },
            }),
            domainPlanRef: {
                kind: "SessionModeChangePlan",
                id: plan.id,
                digest: plan.digest,
                action: plan.action,
                contextBindingDigest: plan.contextBindingDigest,
            },
            resources: [
                stateRef,
                { id: plan.id, version: "1", digest: plan.digest },
            ],
            permissionEpoch: context.permissionEpoch,
            authorizationRequirements: policy.permissionScopes,
            expiresAt: plan.expiresAt,
        });
        this.#previews.set(preview.previewId, {
            preview,
            definitionId: entry.definition.id,
            definitionVersion: entry.definition.version,
            definitionDigest: entry.digest,
            action,
            parameters: invocation.parameters,
            context,
            identity: {
                workspaceId: invocation.workspaceId,
                ...(invocation.projectId === undefined ? {} : { projectId: invocation.projectId }),
                ...(invocation.targetId === undefined ? {} : { targetId: invocation.targetId }),
                sessionId: state.sessionId,
            },
            ...(preparedInput === undefined ? {} : { preparedInput }),
            domainPlan,
            previewOnly: false,
        });
        return preview;
    }

    /**
     * 执行：有 preview 引用时只走冻结提交（批准/幂等/领域应用）；
     * 无 preview 引用时只允许只读 query 动作直接执行。
     */
    async execute(request: CommandExecutionRequest): Promise<OperationReceipt<CommandResult>> {        try {
            validateContract("Uuid", request.operationId);
            validateContract("QueryContext", request.context);
        } catch (error) {
            invalidInput(`执行请求外壳不合法：${errorMessage(error)}`);
        }
        const controls = request.controls ?? {};
        const previewId = request.previewId ?? controls.previewId;
        const previewDigest = request.previewDigest ?? controls.previewDigest;
        if (previewId !== undefined || previewDigest !== undefined) {
            if (previewId === undefined || previewDigest === undefined) {
                invalidInput("preview-id 与 preview-digest 必须同时提供；只接受同一冻结预览");
            }
            return this.#executeFrozen(request, previewId, previewDigest);
        }
        return this.#executeDirect(request);
    }

    #checkJournal(operationId: Uuid, requestDigest: Sha256): OperationReceipt<CommandResult> | undefined {
        const existing = this.#journal.find(operationId);
        if (existing === undefined) return undefined;
        if (existing.requestDigest !== requestDigest) {
            throw new ContractError("OperationConflict", "同一操作 ID 已经绑定不同冻结提交；拒绝覆盖");
        }
        return existing.receipt;
    }

    #recordReceipt(request: CommandExecutionRequest, record: FrozenPreviewRecord, requestDigest: Sha256,
        receipt: OperationReceipt<CommandResult>): OperationReceipt<CommandResult> {
        const validated = validateContract("OperationReceipt", receipt) as unknown as OperationReceipt<CommandResult>;
        const submission: FrozenCommandSubmission = {
            operationId: request.operationId,
            commandId: record.definitionId,
            commandVersion: record.definitionVersion,
            previewId: record.preview.previewId,
            previewDigest: record.preview.digest,
            intentDigest: record.preview.intentDigest,
            requestDigest,
            receipt: validated,
        };
        this.#journal.record(submission);
        return validated;
    }

    #executeDirect(request: CommandExecutionRequest): Promise<OperationReceipt<CommandResult>> {
        if (request.invocation === undefined) invalidInput("直接执行只接受 invocation；写入动作必须引用冻结预览");
        const controls = request.controls ?? {};
        if (controls.inputFile !== undefined || controls.plan !== undefined || controls.preview === true || controls.approvalId !== undefined) {
            invalidInput("只读直接执行不接受 input-file、plan、--preview 或批准");
        }
        const invocation = request.invocation;
        const entry = this.#registry.resolve(invocation.commandId, invocation.commandVersion);
        if (entry === undefined) {
            if (!this.#registry.hasId(invocation.commandId)) {
                throw new ContractError("UnknownCommand", `未知命令「${invocation.commandId}」`);
            }
            throw new ContractError("PreviewStale", "命令版本已不是当前版本");
        }
        if (!entry.current) throw new ContractError("PreviewStale", "命令定义已升级；请重新解析");
        if (!entry.executable) {
            throw new ContractError(entry.unavailability?.reasonCode ?? "CapabilityUnavailable",
                entry.unavailability?.explanation ?? "该命令没有可执行实现");
        }
        const checked = this.#validateEntry(entry, invocation);
        if (!checked.valid) throw new ContractError("InvalidInput", `参数校验失败：${formatIssues(checked.issues)}`);
        const policy = effectivePolicy(entry, checked.action);
        if (policy.effect !== "query") {
            invalidInput("写入、进程、硬件或配置动作必须先取得冻结预览，并以 preview-id/preview-digest 提交");
        }
        this.#requireMatchingContext(invocation, request.context);
        const directDigest = sha256Hex({ intentDigest: invocation.intentDigest, authorizationBinding: null });
        const replayed = this.#checkJournal(request.operationId, directDigest);
        if (replayed !== undefined) return Promise.resolve(replayed);
        if (policy.permissionScopes.length > 0 && (this.#isAuthorized === undefined ||
            !this.#isAuthorized(policy.permissionScopes, request.context))) {
            throw new ContractError("PermissionDenied", `只读动作需要授权范围：${policy.permissionScopes.join(", ")}`);
        }
        if (entry.internal === "session-mode") {
            if (checked.action !== "query") invalidInput("session.mode apply 必须先预览并引用冻结预览");
            return Promise.resolve(this.#executeSessionModeQuery(request, entry, invocation));
        }
        if (entry.executor === undefined) {
            throw new ContractError("CapabilityUnavailable", "该命令没有可执行实现");
        }
        return Promise.resolve(entry.executor({
            entry,
            invocation,
            context: request.context,
            preview: null,
            operationId: request.operationId,
            action: checked.action,
            parameters: invocation.parameters,
        })).then(result => {
            const receipt = validateContract("OperationReceipt", {
                operationId: request.operationId,
                state: "succeeded",
                result,
            }) as unknown as OperationReceipt<CommandResult>;
            this.#journal.record({
                operationId: request.operationId,
                commandId: entry.definition.id,
                commandVersion: entry.definition.version,
                previewId: request.operationId,
                previewDigest: sha256Hex({ direct: request.operationId }),
                intentDigest: invocation.intentDigest,
                requestDigest: directDigest,
                receipt,
            });
            return receipt;
        });
    }

    #executeSessionModeQuery(
        request: CommandExecutionRequest, entry: RegisteredCommand, invocation: CommandInvocation,
    ): OperationReceipt<CommandResult> {
        const runtime = this.#sessionModes;
        if (runtime === undefined) throw new ContractError("CapabilityUnavailable", "当前进程没有会话模式运行时");
        const sessionId = invocation.sessionId;
        if (sessionId === undefined) invalidInput("session.mode query 需要显式会话上下文（--session）");
        const state = runtime.readState(sessionId);
        if (state === undefined) invalidInput("显式会话不存在或不可见；不猜最近会话");
        const snapshot: SessionModeSnapshot = runtime.service.queryMode(state, runtime.queryContext(state));
        const result: CommandResult = {
            kind: "SessionModeSnapshot",
            summary: `会话模式快照：${snapshot.modeBinding === null ? "未绑定" : snapshot.modeBinding.selection.workMode}`,
            valueSchemaId: "SessionModeSnapshot",
            value: snapshot as unknown as JsonValue,
            artifactIds: [],
            resourceRefs: [],
        };
        const requestDigest = sha256Hex({ intentDigest: invocation.intentDigest, authorizationBinding: null });
        const receipt = validateContract("OperationReceipt", {
            operationId: request.operationId,
            state: "succeeded",
            result,
        }) as unknown as OperationReceipt<CommandResult>;
        this.#journal.record({
            operationId: request.operationId,
            commandId: entry.definition.id,
            commandVersion: entry.definition.version,
            previewId: request.operationId,
            previewDigest: sha256Hex({ direct: request.operationId }),
            intentDigest: invocation.intentDigest,
            requestDigest,
            receipt,
        });
        return receipt;
    }

    async #executeFrozen(request: CommandExecutionRequest, previewId: Uuid, previewDigest: Sha256): Promise<OperationReceipt<CommandResult>> {
        const controls = request.controls ?? {};
        if (controls.inputFile !== undefined || controls.plan !== undefined || controls.preview === true) {
            invalidInput("冻结提交不接受 input-file、plan 或 --preview；这些只在预览阶段使用");
        }
        if (request.approvalId !== undefined && controls.approvalId !== undefined && request.approvalId !== controls.approvalId) {
            invalidInput("顶层批准与 controls.approvalId 不一致");
        }
        const record = this.#previews.get(previewId);
        if (record === undefined) throw new ContractError("PreviewStale", "冻结预览不存在；请重新生成预览");
        if (record.preview.digest !== previewDigest) throw new ContractError("PreviewStale", "preview-digest 与冻结预览不一致");
        if (record.preview.expiresAt !== undefined && Date.parse(record.preview.expiresAt) <= this.#now().getTime()) {
            throw new ContractError("PreviewStale", "冻结预览已经过期；请重新生成");
        }
        const entry = this.#registry.resolve(record.definitionId, record.definitionVersion);
        if (entry === undefined || entry.digest !== record.definitionDigest) {
            throw new ContractError("PreviewStale", "命令定义已升级或移除；旧预览必须重新生成");
        }
        if (!entry.current) throw new ContractError("PreviewStale", "命令定义已不是当前版本；旧预览必须重新生成");
        if (request.context.permissionEpoch !== record.preview.permissionEpoch) {
            throw new ContractError("PreviewStale", "权限代际已变化；旧预览必须重新生成");
        }
        if (request.context.workspaceId !== record.context.workspaceId) {
            throw new ContractError("PreviewStale", "工作区上下文与冻结预览不一致");
        }
        if ((request.context.projectId !== undefined && record.identity.projectId !== undefined &&
            request.context.projectId !== record.identity.projectId) ||
            (request.context.targetId !== undefined && record.identity.targetId !== undefined &&
                request.context.targetId !== record.identity.targetId) ||
            (request.context.sessionId !== undefined && record.identity.sessionId !== undefined &&
                request.context.sessionId !== record.identity.sessionId)) {
            throw new ContractError("PreviewStale", "工程、目标或会话上下文与冻结预览不一致");
        }
        if (request.invocation !== undefined) {
            const invocationEntry = this.#registry.resolve(request.invocation.commandId, request.invocation.commandVersion);
            if (invocationEntry === undefined || invocationEntry.digest !== record.definitionDigest) {
                throw new ContractError("PreviewStale", "invocation 引用的定义与冻结预览不一致");
            }
            const expected = computeInvocationIntentDigest({
                definition: entry.definition,
                definitionDigest: entry.digest,
                schema: entry.schema,
                action: record.action,
                parameters: record.parameters,
                workspaceId: record.identity.workspaceId,
                ...(record.identity.projectId === undefined ? {} : { projectId: record.identity.projectId }),
                ...(record.identity.targetId === undefined ? {} : { targetId: record.identity.targetId }),
                ...(record.identity.sessionId === undefined ? {} : { sessionId: record.identity.sessionId }),
            });
            if (request.invocation.intentDigest !== expected) {
                throw new ContractError("PreviewStale", "invocation 语义与冻结预览不一致");
            }
        }
        const asserted = request.asserted;
        if (asserted !== undefined) {
            if (asserted.commandId !== undefined && asserted.commandId !== record.definitionId) {
                throw new ContractError("PreviewStale", "断言命令与冻结预览不一致");
            }
            if (asserted.action !== undefined && asserted.action !== record.action) {
                throw new ContractError("PreviewStale", "断言动作与冻结预览不一致");
            }
            if (asserted.sessionId !== undefined && asserted.sessionId !== record.identity.sessionId) {
                throw new ContractError("PreviewStale", "断言会话与冻结预览不一致");
            }
        }
        const approvalId = request.approvalId ?? request.controls?.approvalId;
        const requestDigest = computeRequestDigest(record.preview, approvalId);
        const replayed = this.#checkJournal(request.operationId, requestDigest);
        if (replayed !== undefined) return replayed;
        if (record.previewOnly) {
            invalidInput(`动作 ${record.action ?? "<none>"} 只允许预览；拒绝执行、批准与提交`);
        }
        if (entry.internal === "session-mode") {
            return this.#executeSessionModeApply(request, entry, record, requestDigest, approvalId);
        }
        if (entry.executor === undefined) {
            throw new ContractError("CapabilityUnavailable", "该命令没有可执行实现");
        }
        this.#authorize(record.preview, approvalId, requestDigest, request.context);
        let result: CommandResult;
        try {
            result = await entry.executor({
                entry,
                ...(request.invocation === undefined ? {} : { invocation: request.invocation }),
                context: request.context,
                preview: record.preview,
                operationId: request.operationId,
                action: record.action,
                parameters: record.parameters,
                ...(record.preparedInput === undefined ? {} : { preparedInput: record.preparedInput }),
                ...(record.domainPlan === undefined ? {} : { domainPlan: record.domainPlan }),
            });
        } catch (error) {
            throw error instanceof ContractError ? error : new ContractError("OperationFailed", errorMessage(error));
        }
        const validatedResult = validateContract("CommandResult", result) as CommandResult;
        const receipt: OperationReceipt<CommandResult> = {
            operationId: request.operationId,
            state: "succeeded",
            result: validatedResult,
        };
        return this.#recordReceipt(request, record, requestDigest, receipt);
    }

    #authorize(preview: CommandPreview, approvalId: Uuid | undefined, requestDigest: Sha256, context: QueryContext): void {
        if (approvalId !== undefined) {
            if (this.#approvals === undefined) throw new ContractError("PermissionDenied", "当前进程没有批准账本");
            this.#approvals.consume(approvalId, requestDigest);
            return;
        }
        const requirements = preview.authorizationRequirements;
        if (requirements.length === 0) return;
        if (this.#isAuthorized !== undefined && this.#isAuthorized(requirements, context)) return;
        throw new ContractError("PermissionDenied", `需要授权范围：${requirements.join(", ")}；请提供批准或提升授权`);
    }

    #executeSessionModeApply(
        request: CommandExecutionRequest, entry: RegisteredCommand, record: FrozenPreviewRecord,
        requestDigest: Sha256, approvalId: Uuid | undefined,
    ): OperationReceipt<CommandResult> {
        const runtime = this.#sessionModes;
        if (runtime === undefined) throw new ContractError("CapabilityUnavailable", "当前进程没有会话模式运行时");
        if (record.domainPlan === undefined || record.domainPlan.kind !== "SessionModeChangePlan") {
            throw new ContractError("InvalidInput", "session.mode apply 缺少 SessionModeChangePlan");
        }
        let plan: SessionModeChangePlan;
        try {
            plan = validateContract("SessionModeChangePlan", record.domainPlan.value);
        } catch (error) {
            throw new ContractError("InvalidInput", `域计划不再符合契约：${errorMessage(error)}`);
        }
        if (plan.id !== record.domainPlan.id || plan.digest !== record.domainPlan.digest) {
            throw new ContractError("PreviewStale", "域计划 id/digest 与冻结引用不一致");
        }
        const state = runtime.readState(plan.sessionId);
        if (state === undefined) throw new ContractError("PreviewStale", "会话已不存在；旧预览必须重新生成");
        if (request.context.sessionId !== undefined && request.context.sessionId !== plan.sessionId) {
            throw new ContractError("PreviewStale", "执行上下文会话与域计划不一致");
        }
        // 先做纯水位校验再消费批准：旧计划被拒绝时不应烧掉一次性批准。
        const applied = runtime.service.applyModeChange(state, {
            plan,
            planRef: { id: plan.id, digest: plan.digest },
            operationId: request.operationId,
        });
        this.#authorize(record.preview, approvalId, requestDigest, request.context);
        runtime.commitState(state, applied.state);
        const result: CommandResult = {
            kind: "SessionModeChange",
            summary: `会话模式已切换为 ${applied.binding.selection.workMode}`,
            valueSchemaId: "ModeBinding",
            value: applied.binding as unknown as JsonValue,
            artifactIds: [],
            resourceRefs: [],
        };
        const validatedResult = validateContract("CommandResult", result) as CommandResult;
        const receipt: OperationReceipt<CommandResult> = {
            operationId: request.operationId,
            state: "succeeded",
            result: validatedResult,
        };
        return this.#recordReceipt(request, record, requestDigest, receipt);
    }

    /** 查询已提交操作的回执；未知操作返回 undefined（用于重连后状态查询）。 */
    async status(operationId: Uuid): Promise<OperationReceipt<CommandResult> | undefined> {
        try {
            validateContract("Uuid", operationId);
        } catch (error) {
            invalidInput(`操作 ID 不合法：${errorMessage(error)}`);
        }
        return this.#journal.find(operationId)?.receipt;
    }

    /** 取消：当前外壳动作不可取消；未知操作按 InvalidInput 拒绝，绝不伪造终态。 */
    async cancel(operationId: Uuid, context: QueryContext): Promise<OperationReceipt<CommandResult>> {
        try {
            validateContract("Uuid", operationId);
            validateContract("QueryContext", context);
        } catch (error) {
            invalidInput(`取消请求外壳不合法：${errorMessage(error)}`);
        }
        const existing = this.#journal.find(operationId);
        if (existing === undefined) {
            throw new ContractError("InvalidInput", "未知操作 ID；没有可取消的已提交操作");
        }
        return existing.receipt;
    }
}

function formatParseIssue(text: string, issue: ParseIssue): string {
    const start = Math.max(0, Math.min(issue.range.start, text.length));
    const end = Math.max(start, Math.min(issue.range.end, text.length));
    return `${issue.path}: ${issue.message}（位置 ${start}-${end}）`;
}
