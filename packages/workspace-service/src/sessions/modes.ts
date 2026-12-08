// F09-B 会话模式绑定：默认 ask+suggest+local、query/preview/apply 的 CAS 校验与同水位快照。
// 状态由调用方持久化（SessionService 唯一写会话模式），本模块只计算，不落盘、不启动模型/工具/设备。
import { createHash, randomUUID } from "node:crypto";
import { canonicalize, ContractError, validateContract } from "../../../contracts/src/index.ts";
import type {
    AutoRunLimits, EventCursor, ImmutableReference, ModeBinding, ModeSelection, OperationReceipt,
    SessionModeChangePlan, SessionModeChangeRequest, SessionModeSnapshot, Sha256, Uuid, WorkMode,
} from "../../../contracts/src/index.ts";

const planLifetimeMs = 5 * 60 * 1000;
const defaultWorkMode: WorkMode = "ask";

/** 已发布的模式定义：模式只配置工作方法与能力上限，不新增模型、授权或执行权威。 */
export interface ModeDefinition {
    definitionRef: ImmutableReference;
    promptRole: ModeBinding["promptRole"];
    roleTemplateRef: ImmutableReference;
    capabilityCeilingRef: ImmutableReference;
    completionCriteriaRef: ImmutableReference;
    /** 仅由任务/角色策略提供；模式字符串不直接选择模型职责。 */
    modelRolePolicyRef?: ImmutableReference;
    implemented: boolean;
}

export type ModeDefinitionCatalog =
    Readonly<Partial<Record<WorkMode, ModeDefinition>>> | ReadonlyMap<WorkMode, ModeDefinition>;

/** 调用方持久化的会话模式水位；binding 为 null 表示历史会话尚未绑定。 */
export interface SessionModeState {
    readonly sessionId: Uuid;
    readonly sessionRevision: number;
    readonly modeRevision: number;
    readonly permissionEpoch: number;
    readonly selection: ModeSelection;
    readonly binding: ModeBinding | null;
}

export interface SessionModeQueryContext {
    /** 会话事件游标；snapshot 与模式/会话 revision 处于同一水位。 */
    cursor: EventCursor;
    currentOperationModeRefs?: readonly ImmutableReference[];
    pendingInputEntryRefs?: readonly ImmutableReference[];
    capabilityPreviewRef: ImmutableReference;
}

/** 尚未 dispatch 的会话操作及其冻结模式引用；null 表示无法证明其依赖哪个模式。 */
export interface PendingModeOperation {
    ref: ImmutableReference;
    modeBindingRef: ImmutableReference | null;
}

/** 待投递队列项投影；历史项可能没有 workMode/modeBindingRef。 */
export interface PendingModeInput {
    ref: ImmutableReference;
    workMode?: WorkMode;
    modeBindingRef: ImmutableReference | null;
}

export interface ModePreviewContext {
    effectiveCapabilityPreviewRef: ImmutableReference;
    pendingOperations?: readonly PendingModeOperation[];
    pendingInputEntries?: readonly PendingModeInput[];
    runningOperationRefs?: readonly ImmutableReference[];
}

export interface ModeApplyCommand {
    /** 预览返回的计划本体；planRef 只用于证明应用的是同一份预览。 */
    plan: SessionModeChangePlan;
    planRef?: { id: Uuid; digest: Sha256 };
    operationId: Uuid;
}

export interface ModeApplyResult {
    state: SessionModeState;
    binding: ModeBinding;
    receipt: OperationReceipt<ModeBinding>;
}

export interface SessionModeServiceOptions {
    definitions: ModeDefinitionCatalog;
    /** 注入时钟；expiresAt 由它计算，便于确定性测试。 */
    now?: () => Date;
    /** 解析 autoRunLimitsRef；未登记引用返回 undefined。 */
    resolveAutoRunLimits?: (ref: ImmutableReference) => AutoRunLimits | undefined;
}

export interface DefaultModeStateOptions {
    sessionRevision?: number;
    permissionEpoch?: number;
}

/** 需要复核的队列项：调用方标 needs-review，不静默丢弃正文与提交身份。 */
export interface PendingInputClassification {
    ref: ImmutableReference;
    workMode?: WorkMode;
    modeBindingRef: ImmutableReference | null;
    reason: "mode-changed";
}

function invalid(message: string): never {
    throw new ContractError("InvalidInput", message);
}

function sha256(value: unknown): Sha256 {
    return createHash("sha256").update(canonicalize(value), "utf8").digest("hex");
}

function sameReference(left: ImmutableReference, right: ImmutableReference): boolean {
    return left.id === right.id && left.version === right.version && left.digest === right.digest;
}

function selectionEqual(left: ModeSelection, right: ModeSelection): boolean {
    return canonicalize(left) === canonicalize(right);
}

function referenceOf(binding: ModeBinding): ImmutableReference {
    return { id: binding.id, version: String(binding.revision), digest: binding.digest };
}

function lookupDefinition(catalog: ModeDefinitionCatalog, workMode: WorkMode): ModeDefinition | undefined {
    if (catalog instanceof Map) return (catalog as ReadonlyMap<WorkMode, ModeDefinition>).get(workMode);
    return (catalog as Readonly<Partial<Record<WorkMode, ModeDefinition>>>)[workMode];
}

function requireDefinition(catalog: ModeDefinitionCatalog, workMode: WorkMode): ModeDefinition {
    const definition = lookupDefinition(catalog, workMode);
    if (definition === undefined) {
        throw new ContractError("ModeUnavailable", `工作模式 ${workMode} 没有已发布的模式定义`);
    }
    if (!definition.implemented) {
        throw new ContractError("ModeUnavailable", `工作模式 ${workMode} 在当前构建中尚未实现`);
    }
    return definition;
}

function requireWatermark(value: number | undefined): number {
    if (value === undefined) return 0;
    if (!Number.isSafeInteger(value) || value < 0) invalid("revision 水位必须是非负安全整数");
    return value;
}

/** 多目标环境的 id 唯一性；2..16 项与 executionGraphRef 由契约 Schema 强制。 */
function assertEnvironment(environment: ModeSelection["environment"]): void {
    if (environment.kind !== "multi-target") return;
    const ids = new Set<string>();
    for (const target of environment.targets) {
        if (ids.has(target.id)) invalid(`多目标环境包含重复 id ${target.id}`);
        ids.add(target.id);
    }
}

/** 队列项是否与参照选择/绑定不一致：workMode 或 modeBindingRef 任一对不上就要复核。 */
function inputMismatch(entry: PendingModeInput, selection: ModeSelection, binding: ModeBinding | null): boolean {
    if (entry.workMode !== selection.workMode) return true;
    if (entry.modeBindingRef === null) return false;
    return binding === null || !sameReference(entry.modeBindingRef, referenceOf(binding));
}

/**
 * 尚未 dispatch 的操作：模式引用缺失或不再对应预览选择时失效。
 * 选择内容不变时，绑定到当前绑定的操作保持原冻结权威。
 */
function operationAffected(operation: PendingModeOperation, state: SessionModeState, selection: ModeSelection): boolean {
    if (operation.modeBindingRef === null || state.binding === null) return true;
    return !sameReference(operation.modeBindingRef, referenceOf(state.binding)) ||
        !selectionEqual(state.binding.selection, selection);
}

function planDigest(plan: SessionModeChangePlan): Sha256 {
    return sha256({
        sessionId: plan.sessionId,
        action: plan.action,
        beforeRef: plan.beforeRef,
        afterSelection: plan.afterSelection,
        expectedSessionRevision: plan.expectedSessionRevision,
        expectedModeRevision: plan.expectedModeRevision,
        affectedPendingOperationRefs: plan.affectedPendingOperationRefs,
        affectedInputEntryRefs: plan.affectedInputEntryRefs,
        runningOperationRefs: plan.runningOperationRefs,
        effectiveCapabilityPreviewRef: plan.effectiveCapabilityPreviewRef,
        contextBindingDigest: plan.contextBindingDigest,
        permissionEpoch: plan.permissionEpoch,
    });
}

function bindingDigest(binding: ModeBinding): Sha256 {
    return sha256({
        id: binding.id,
        revision: binding.revision,
        sessionId: binding.sessionId,
        selection: binding.selection,
        promptRole: binding.promptRole,
        roleTemplateRef: binding.roleTemplateRef,
        capabilityCeilingRef: binding.capabilityCeilingRef,
        ...(binding.modelRolePolicyRef === undefined ? {} : { modelRolePolicyRef: binding.modelRolePolicyRef }),
        completionCriteriaRef: binding.completionCriteriaRef,
        createdByOperationId: binding.createdByOperationId,
    });
}

/** 新会话默认绑定的候选：ask+suggest+local；binding 保持 null 直到首次 apply。 */
export function createDefaultModeState(
    sessionId: Uuid, catalog: ModeDefinitionCatalog, options: DefaultModeStateOptions = {},
): SessionModeState {
    validateContract("Uuid", sessionId);
    const definition = requireDefinition(catalog, defaultWorkMode);
    return {
        sessionId,
        sessionRevision: requireWatermark(options.sessionRevision),
        modeRevision: 0,
        permissionEpoch: requireWatermark(options.permissionEpoch),
        selection: {
            workMode: defaultWorkMode,
            executionPolicy: "suggest",
            environment: { kind: "single", target: { kind: "local" } },
            definitionRef: structuredClone(definition.definitionRef),
        },
        binding: null,
    };
}

/** 与新绑定比对后返回需要标记 needs-review 的队列项；匹配的项不在结果里。 */
export function classifyPendingInputs(
    entries: readonly PendingModeInput[], binding: ModeBinding | null,
): PendingInputClassification[] {
    const classified: PendingInputClassification[] = [];
    for (const entry of entries) {
        const mismatch = binding === null ? entry.modeBindingRef !== null : inputMismatch(entry, binding.selection, binding);
        if (!mismatch) continue;
        const item: PendingInputClassification = { ref: entry.ref, modeBindingRef: entry.modeBindingRef, reason: "mode-changed" };
        if (entry.workMode !== undefined) item.workMode = entry.workMode;
        classified.push(item);
    }
    return classified;
}

export class SessionModeService {
    readonly #definitions: ModeDefinitionCatalog;
    readonly #now: () => Date;
    readonly #resolveAutoRunLimits: (ref: ImmutableReference) => AutoRunLimits | undefined;

    constructor(options: SessionModeServiceOptions) {
        this.#definitions = options.definitions;
        this.#now = options.now ?? (() => new Date());
        this.#resolveAutoRunLimits = options.resolveAutoRunLimits ?? (() => undefined);
    }

    /** 只读查询：不要求 preview，也不启动任何模型、工具或设备。 */
    queryMode(state: SessionModeState, query: SessionModeQueryContext): SessionModeSnapshot {
        const snapshot: SessionModeSnapshot = {
            sessionId: state.sessionId,
            sessionRevision: state.sessionRevision,
            modeBinding: state.binding,
            currentOperationModeRefs: [...(query.currentOperationModeRefs ?? [])],
            pendingInputEntryRefs: [...(query.pendingInputEntryRefs ?? [])],
            capabilityPreviewRef: query.capabilityPreviewRef,
            cursor: { ...query.cursor },
        };
        return validateContract("SessionModeSnapshot", snapshot);
    }

    /** 生成变更计划；不修改 state，不预留评审费用，也不发布模板。 */
    previewModeChange(
        state: SessionModeState, request: SessionModeChangeRequest, context: ModePreviewContext,
    ): SessionModeChangePlan {
        validateContract("SessionModeChangeRequest", request);
        if (request.sessionId !== state.sessionId) invalid("request.sessionId 与会话模式状态不一致");
        this.#requireSelection(request.selection);
        const afterSelection = structuredClone(request.selection);
        const beforeRef = state.binding === null ? null : referenceOf(state.binding);
        const plan: SessionModeChangePlan = {
            id: randomUUID(),
            digest: "",
            sessionId: state.sessionId,
            action: "apply",
            beforeRef,
            afterSelection,
            expectedSessionRevision: request.expectedSessionRevision,
            expectedModeRevision: request.expectedModeRevision,
            affectedPendingOperationRefs: (context.pendingOperations ?? [])
                .filter(operation => operationAffected(operation, state, afterSelection))
                .map(operation => operation.ref),
            affectedInputEntryRefs: (context.pendingInputEntries ?? [])
                .filter(entry => inputMismatch(entry, afterSelection, state.binding))
                .map(entry => entry.ref),
            runningOperationRefs: [...(context.runningOperationRefs ?? [])],
            effectiveCapabilityPreviewRef: context.effectiveCapabilityPreviewRef,
            contextBindingDigest: sha256({
                beforeRef,
                afterSelection,
                expectedSessionRevision: request.expectedSessionRevision,
                expectedModeRevision: request.expectedModeRevision,
                permissionEpoch: state.permissionEpoch,
            }),
            permissionEpoch: state.permissionEpoch,
            expiresAt: new Date(this.#now().getTime() + planLifetimeMs).toISOString(),
        };
        plan.digest = planDigest(plan);
        return validateContract("SessionModeChangePlan", plan);
    }

    /**
     * 提交绑定：核计划摘要、会话/模式水位与权限代际；任何并发窗口先 apply 者保留其绑定。
     * 成功只表示新绑定已提交，不表示旧 prompt/已派发工具结束。
     */
    applyModeChange(state: SessionModeState, command: ModeApplyCommand): ModeApplyResult {
        const plan = validateContract("SessionModeChangePlan", command.plan);
        if (plan.sessionId !== state.sessionId) invalid("plan.sessionId 与会话模式状态不一致");
        if (planDigest(plan) !== plan.digest) {
            throw new ContractError("PreviewStale", "plan digest 与预览内容不一致");
        }
        if (command.planRef !== undefined &&
            (command.planRef.id !== plan.id || command.planRef.digest !== plan.digest)) {
            throw new ContractError("PreviewStale", "planRef 与预览计划不一致");
        }
        if (state.sessionRevision !== plan.expectedSessionRevision) {
            throw new ContractError("PreviewStale",
                `会话水位已变化：expectedSessionRevision=${plan.expectedSessionRevision}，当前=${state.sessionRevision}`);
        }
        if (state.modeRevision !== plan.expectedModeRevision) {
            throw new ContractError("PreviewStale",
                `模式版本已变化：expectedModeRevision=${plan.expectedModeRevision}，当前=${state.modeRevision}`);
        }
        if (state.permissionEpoch !== plan.permissionEpoch) {
            throw new ContractError("PreviewStale",
                `权限代际已变化：permissionEpoch=${plan.permissionEpoch}，当前=${state.permissionEpoch}`);
        }
        const definition = this.#requireSelection(plan.afterSelection);
        const revision = state.modeRevision + 1;
        const binding: ModeBinding = {
            id: randomUUID(),
            revision,
            digest: "",
            sessionId: state.sessionId,
            selection: structuredClone(plan.afterSelection),
            promptRole: definition.promptRole,
            roleTemplateRef: definition.roleTemplateRef,
            capabilityCeilingRef: definition.capabilityCeilingRef,
            ...(definition.modelRolePolicyRef === undefined ? {} : { modelRolePolicyRef: definition.modelRolePolicyRef }),
            completionCriteriaRef: definition.completionCriteriaRef,
            createdByOperationId: command.operationId,
        };
        binding.digest = bindingDigest(binding);
        validateContract("ModeBinding", binding);
        const receipt: OperationReceipt<ModeBinding> = {
            operationId: command.operationId, state: "succeeded", result: binding,
        };
        validateContract("OperationReceipt", receipt);
        return {
            state: {
                sessionId: state.sessionId,
                sessionRevision: state.sessionRevision,
                modeRevision: revision,
                permissionEpoch: state.permissionEpoch,
                selection: binding.selection,
                binding,
            },
            binding,
            receipt,
        };
    }

    /** 定义必须与 workMode 匹配；autoRunLimitsRef 仅自动策略必填且其他策略不接受。 */
    #requireSelection(selection: ModeSelection): ModeDefinition {
        assertEnvironment(selection.environment);
        const definition = requireDefinition(this.#definitions, selection.workMode);
        if (!sameReference(selection.definitionRef, definition.definitionRef)) {
            throw new ContractError("ModeUnavailable",
                `definitionRef 与工作模式 ${selection.workMode} 的已发布定义不一致`);
        }
        if (selection.executionPolicy === "within-grant-auto") {
            if (selection.autoRunLimitsRef === undefined) invalid("within-grant-auto 必须引用 autoRunLimitsRef");
            this.#resolveLimits(selection.autoRunLimitsRef);
        } else if (selection.autoRunLimitsRef !== undefined) {
            invalid("autoRunLimitsRef 仅允许用于 within-grant-auto");
        }
        return definition;
    }

    #resolveLimits(reference: ImmutableReference): AutoRunLimits {
        const limits = this.#resolveAutoRunLimits(reference);
        if (limits === undefined) invalid(`autoRunLimitsRef ${reference.id} 未登记可解析的 AutoRunLimits`);
        try {
            return validateContract("AutoRunLimits", limits);
        } catch {
            invalid(`autoRunLimitsRef ${reference.id} 解析结果不符合 AutoRunLimits`);
        }
    }
}
