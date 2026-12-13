// F09 模式目录与能力上限：只登记 P1 已实现的 ask/plan/build；未实现模式查询返回 undefined，
// 由调用方按 ModeUnavailable 拒绝，不宣称已有九套模板。有效能力固定为模式上限∩当前 grants∩适配器，
// 任何模式都不暴露任意 shell 或以 autoRunLimits 扩大工具集合。

import { createHash } from "node:crypto";
import { canonicalize, ContractError, validateContract } from "../../contracts/src/index.ts";
import type { AutoRunLimits, ImmutableReference, ModeSelection, PromptRole, Sha256, WorkMode } from "../../contracts/src/index.ts";

/** 模式引用的角色模板：id/version/digest 与 modes-v2 设计资产清单逐字一致（测试会复核清单）。 */
export interface ModeTemplateRef {
    id: string;
    version: string;
    digest: Sha256;
}

export interface ModeDefinition {
    workMode: WorkMode;
    implemented: true;
    promptRole: PromptRole;
    roleTemplateRef: ModeTemplateRef;
    definitionRef: ImmutableReference;
    capabilityCeilingRef: ImmutableReference;
    completionCriteriaRef: ImmutableReference;
    toolAllowlist: readonly string[];
}

export interface ToolCeilingInput {
    selection: ModeSelection;
    grants: { toolIds: string[] };
    adapterTools: string[];
}

export type ToolBlockReason = "mode-ceiling" | "not-granted" | "no-adapter";

export interface BlockedTool {
    toolId: string;
    reason: ToolBlockReason;
}

export interface ToolCeilingResult {
    allowed: string[];
    blocked: BlockedTool[];
}

const catalogVersion = "1.0.0";
const maxToolIdLength = 128;
const maxToolIdCount = 256;

// P1 只有根内只读能力：ask/plan/build 均不得写工程、构建或执行命令；build 在 E02/E03 前只提案/只读。
const readOnlyToolAllowlist: readonly string[] = Object.freeze(["project.inspect", "project.read", "firmware.inspect"]);

// 已发布受管 bundle packages/prompt-system/resources/modes-v2/manifest.json 的字面常量（LF 规范化后的字节摘要）；
// runtime 不读取 docs 或磁盘，只在测试中与受管清单逐字复核。
const roleTemplates = Object.freeze({
    planAsk: Object.freeze({ id: "chipdeck.roles.plan.ask", version: "2.0.0-design", digest: "32089957fca81e007ecff5c9a4b9a733829481cee89d6e0630050d80ecafe0cd" }),
    plan: Object.freeze({ id: "chipdeck.roles.plan", version: "1.0.0-design", digest: "082bab1fee4ebcb499e79d1ef896e168969ec183b821bda11804887061cfd43e" }),
    build: Object.freeze({ id: "chipdeck.roles.build", version: "1.0.0-design", digest: "c40b6da175d3b5747cb09cce922a335dff204f5116ab97109dc4519dd30ff724" }),
});

// 内部确定性占位身份：S10 发布真实模式资源前不冒充已签发发布物。
const identifiers = Object.freeze({
    ask: Object.freeze({ definition: "00000000-0000-4000-8000-00000000a001", ceiling: "00000000-0000-4000-8000-00000000a002", completion: "00000000-0000-4000-8000-00000000a003" }),
    plan: Object.freeze({ definition: "00000000-0000-4000-8000-00000000b001", ceiling: "00000000-0000-4000-8000-00000000b002", completion: "00000000-0000-4000-8000-00000000b003" }),
    build: Object.freeze({ definition: "00000000-0000-4000-8000-00000000c001", ceiling: "00000000-0000-4000-8000-00000000c002", completion: "00000000-0000-4000-8000-00000000c003" }),
});

// 完成出口取自模式专项 §2 的可执行边界表；build 的验证/审查证据要求 P1 尚不提供能力时如实受阻。
const completionRequirements = Object.freeze({
    ask: Object.freeze(["answer-with-cited-sources-and-open-questions"]),
    plan: Object.freeze(["plan-with-ownership-dependencies-acceptance-budget-and-stop-conditions"]),
    build: Object.freeze(["change-summary", "required-validation-evidence", "independent-review-evidence"]),
});

function digestOf(value: unknown): Sha256 {
    return createHash("sha256").update(canonicalize(value), "utf8").digest("hex");
}

function freezeDeep<T>(value: T): T {
    if (value !== null && typeof value === "object") {
        for (const item of Object.values(value as object)) freezeDeep(item);
        Object.freeze(value);
    }
    return value;
}

function capabilityCeilingOf(workMode: "ask" | "plan" | "build"): ImmutableReference {
    return {
        id: identifiers[workMode].ceiling,
        version: catalogVersion,
        digest: digestOf({
            schemaVersion: 1,
            kind: "capability-ceiling",
            workMode,
            effectCeiling: "read-only-project-analysis",
            toolAllowlist: readOnlyToolAllowlist,
            shell: "denied",
        }),
    };
}

function completionCriteriaOf(workMode: "ask" | "plan" | "build"): ImmutableReference {
    return {
        id: identifiers[workMode].completion,
        version: catalogVersion,
        digest: digestOf({
            schemaVersion: 1,
            kind: "completion-criteria",
            workMode,
            requiredEvidence: completionRequirements[workMode],
        }),
    };
}

function definitionOf(
    workMode: "ask" | "plan" | "build", promptRole: PromptRole, roleTemplateRef: ModeTemplateRef,
): ModeDefinition {
    const capabilityCeilingRef = capabilityCeilingOf(workMode);
    const completionCriteriaRef = completionCriteriaOf(workMode);
    return freezeDeep({
        workMode,
        implemented: true as const,
        promptRole,
        roleTemplateRef,
        definitionRef: {
            id: identifiers[workMode].definition,
            version: catalogVersion,
            digest: digestOf({
                schemaVersion: 1,
                kind: "mode-definition",
                workMode,
                promptRole,
                roleTemplateRef,
                capabilityCeilingRef,
                completionCriteriaRef,
                toolAllowlist: readOnlyToolAllowlist,
            }),
        },
        capabilityCeilingRef,
        completionCriteriaRef,
        toolAllowlist: readOnlyToolAllowlist,
    });
}

const catalog: ReadonlyMap<WorkMode, ModeDefinition> = new Map<WorkMode, ModeDefinition>([
    ["ask", definitionOf("ask", "plan", roleTemplates.planAsk)],
    ["plan", definitionOf("plan", "plan", roleTemplates.plan)],
    ["build", definitionOf("build", "build", roleTemplates.build)],
]);

/** 已实现模式目录：只有 ask/plan/build；其余六模式未注册，不构成九模板声明。 */
export const modeDefinitions: readonly ModeDefinition[] = Object.freeze([...catalog.values()]);

/** 按工作模式查已实现定义；未实现/未知模式返回 undefined，调用方须抛出 ModeUnavailable。 */
export function modeDefinition(workMode: WorkMode): ModeDefinition | undefined {
    return catalog.get(workMode);
}

function invalid(message: string): never {
    throw new ContractError("InvalidInput", message);
}

function toolIdsOf(value: unknown, subject: string): Set<string> {
    if (!Array.isArray(value)) invalid(`${subject} must be an array of tool ids`);
    if (value.length > maxToolIdCount) invalid(`${subject} exceeds the tool id bound`);
    const ids = new Set<string>();
    for (const entry of value as unknown[]) {
        if (typeof entry !== "string" || entry.length === 0 || entry.length > maxToolIdLength) {
            invalid(`${subject} contains an invalid tool id`);
        }
        ids.add(entry);
    }
    return ids;
}

/**
 * 有效工具集合 = 模式上限 ∩ 当前 grants ∩ 当前适配器；不读取 autoRunLimits（限额不放宽工具），
 * 任何未列入模式上限的工具（含任意 shell）都以 mode-ceiling 阻塞。
 */
export function evaluateToolCeiling(input: ToolCeilingInput): ToolCeilingResult {
    if (input === null || typeof input !== "object") invalid("tool ceiling input is required");
    const selection = validateContract("ModeSelection", input.selection);
    const definition = catalog.get(selection.workMode);
    if (definition === undefined) {
        throw new ContractError("ModeUnavailable", `work mode ${selection.workMode} has no implemented mode definition in P1`);
    }
    if (input.grants === null || typeof input.grants !== "object") invalid("grants are required");
    const grants = toolIdsOf(input.grants.toolIds, "grants.toolIds");
    const adapterTools = toolIdsOf(input.adapterTools, "adapterTools");
    const allowlist = new Set(definition.toolAllowlist);
    const candidates = new Set<string>([...allowlist, ...grants, ...adapterTools]);
    const allowed: string[] = [];
    const blocked: BlockedTool[] = [];
    for (const toolId of [...candidates].sort()) {
        if (!allowlist.has(toolId)) blocked.push({ toolId, reason: "mode-ceiling" });
        else if (!grants.has(toolId)) blocked.push({ toolId, reason: "not-granted" });
        else if (!adapterTools.has(toolId)) blocked.push({ toolId, reason: "no-adapter" });
        else allowed.push(toolId);
    }
    return { allowed, blocked };
}

/**
 * 核对选择与模式定义：workMode/definitionRef 的 id/version/digest 必须与定义完全一致；
 * autoRunLimitsRef 仅 within-grant-auto 必填且其他策略不接受；传入的已解析限额再经契约校验。
 */
export function validateSelectionForDefinition(
    selection: ModeSelection, definition: ModeDefinition, autoRunLimits?: AutoRunLimits,
): void {
    const checked = validateContract("ModeSelection", selection);
    if (checked.workMode !== definition.workMode) {
        invalid(`selection workMode ${checked.workMode} does not match mode definition ${definition.workMode}`);
    }
    const ref = checked.definitionRef;
    const expected = definition.definitionRef;
    if (ref.id !== expected.id || ref.version !== expected.version || ref.digest !== expected.digest) {
        invalid("selection.definitionRef does not match the mode definition id/version/digest");
    }
    const automatic = checked.executionPolicy === "within-grant-auto";
    if (automatic && checked.autoRunLimitsRef === undefined) {
        invalid("within-grant-auto requires autoRunLimitsRef");
    }
    if (!automatic && checked.autoRunLimitsRef !== undefined) {
        invalid("autoRunLimitsRef is only accepted with within-grant-auto");
    }
    if (autoRunLimits === undefined) return;
    if (!automatic) invalid("resolved AutoRunLimits are only accepted with within-grant-auto");
    validateContract("AutoRunLimits", autoRunLimits);
}
