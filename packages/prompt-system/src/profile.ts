// CLI 本地提示词档案：按用户显式选择的模式/领域/技能，复用唯一组合器产出
// 已冻结的 manifest v3 与可直接交给 Pi 的系统提示段；不发现任何额外资源。

import { createHash, randomUUID } from "node:crypto";
import { readFileSync } from "node:fs";
import { canonicalize, ContractError, validateContract } from "../../contracts/src/index.ts";
import type {
    ChipDeckRuntimePromptContextV2,
    ImmutableReference,
    InstructionContributionPolicy,
    ModeBinding,
    ModeSelection,
    PromptCompositionManifestV3,
    PromptCompositionRequestV2,
    WorkMode,
} from "../../contracts/src/index.ts";
import { compose } from "./compose.ts";
import type { ComposeSectionInput } from "./compose/resolver.ts";
import { composeSystemPromptSections } from "./sections.ts";
import {
    loadTemplateBundle,
    selectDomainTemplate,
    selectRoleTemplate,
    selectRuntimeContextTemplate,
} from "./templates.ts";
import type { PromptTemplateRecord } from "./templates.ts";

export interface CliSkillSelection {
    readonly id: string;
    readonly version: string;
    readonly text: string;
}

export interface CliPromptProfileInput {
    /** 受管 modes-v2 bundle 目录（含 manifest.json）。 */
    readonly bundleDirectory: string;
    readonly workMode: WorkMode;
    /** 可选领域模板 ID，例如 chipdeck.domains.mcu；缺省不加载任何领域。 */
    readonly domainTemplateId?: string;
    /** 本次会话的项目根；只进入运行时上下文，不发现项目指令。 */
    readonly projectRoot?: string;
    /** 用户显式选择的技能；未选择则不出现。 */
    readonly skills?: readonly CliSkillSelection[];
    readonly inputTokenLimit?: number;
    /** 实际注册给模型的只读工具名；用于工具声明摘要。 */
    readonly toolNames?: readonly string[];
    readonly permissionEpoch?: number;
}

export interface CliPromptProfile {
    readonly systemPrompt: string;
    readonly manifest: PromptCompositionManifestV3;
    readonly sessionId: string;
}

const skillTextLimit = 256 * 1024;
const toolSectionId = "tool.cli-readonly";
const toolSectionSource = "cli-readonly-tools-v1";

function sha256(text: string): string {
    return createHash("sha256").update(text, "utf8").digest("hex");
}

/** 从稳定标签派生 UUIDv4 形状的标识，保证同一输入得到同一冻结身份。 */
export function stableUuid(label: string): string {
    const hex = sha256(label).slice(0, 32).split("");
    hex[12] = "4";
    hex[16] = ((Number.parseInt(hex[16], 16) & 0x3) | 0x8).toString(16);
    const value = hex.join("");
    return `${value.slice(0, 8)}-${value.slice(8, 12)}-${value.slice(12, 16)}-${value.slice(16, 20)}-${value.slice(20)}`;
}

function immutableRef(label: string, version = "1.0.0"): ImmutableReference {
    return { id: stableUuid(label), version, digest: sha256(label) };
}

/** PromptSourceDigestRef：只有 id 与摘要，不允许 version。 */
function sourceRef(label: string): { id: string; digest: string } {
    return { id: stableUuid(label), digest: sha256(label) };
}

function templateRefOf(template: PromptTemplateRecord): { id: string; version: string; digest: string } {
    return { id: template.id, version: template.version, digest: template.sha256 };
}

function invalid(message: string): never {
    throw new ContractError("InvalidInput", message);
}

function validateSkills(skills: readonly CliSkillSelection[]): CliSkillSelection[] {
    if (!Array.isArray(skills)) invalid("skills must be an array");
    const seen = new Set<string>();
    return skills.map(skill => {
        if (skill === null || typeof skill !== "object" || Array.isArray(skill)) invalid("each skill must be an object");
        if (typeof skill.id !== "string" || !/^[a-z0-9][a-z0-9._-]{0,127}$/iu.test(skill.id)) invalid("skill id is invalid");
        if (seen.has(skill.id)) invalid(`skill ${skill.id} is selected more than once`);
        seen.add(skill.id);
        if (typeof skill.version !== "string" || skill.version.length === 0 || skill.version.length > 64) {
            invalid(`skill ${skill.id} needs a bounded version`);
        }
        if (typeof skill.text !== "string" || skill.text.trim().length === 0) invalid(`skill ${skill.id} text is empty`);
        if (Buffer.byteLength(skill.text, "utf8") > skillTextLimit) invalid(`skill ${skill.id} exceeds the supported size`);
        return { id: skill.id, version: skill.version, text: skill.text };
    });
}

/** 读取一个受管技能文件；调用方负责限定路径在发行包内。 */
export function readSkillSelection(id: string, version: string, file: string): CliSkillSelection {
    const text = readFileSync(file, "utf8");
    return { id, version, text };
}

/**
 * 构建 CLI 会话的提示词档案。返回的系统提示与 manifest 一一对应：
 * manifest.sections[*].contentDigest 覆盖实际渲染正文，systemPrompt 按清单顺序拼接。
 */
export function buildCliPromptProfile(input: CliPromptProfileInput): CliPromptProfile {
    if (input === null || typeof input !== "object" || Array.isArray(input)) invalid("prompt profile input is required");
    if (typeof input.bundleDirectory !== "string" || input.bundleDirectory.length === 0) invalid("bundleDirectory is required");
    if (typeof input.workMode !== "string") invalid("workMode is required");
    const bundle = loadTemplateBundle(input.bundleDirectory);
    const modeTemplateBinding = bundle.modeBindings.find(binding => binding.requiredMode === input.workMode);
    if (modeTemplateBinding === undefined) {
        throw new ContractError("ModeUnavailable", `work mode ${input.workMode} has no bundle mode binding`);
    }
    const promptRole = modeTemplateBinding.promptRole;
    const coreTemplate = bundle.templates.find(template => template.kind === "core");
    if (coreTemplate === undefined) invalid("the template bundle has no core template");
    const runtimeTemplate = selectRuntimeContextTemplate(bundle);
    if (runtimeTemplate === undefined) invalid("the template bundle has no runtime-context template");
    const roleTemplate = selectRoleTemplate(bundle, { role: promptRole, workMode: input.workMode });
    const domainTemplate = selectDomainTemplate(bundle, input.domainTemplateId);
    const skills = validateSkills(input.skills ?? []);

    const sessionId = randomUUID();
    const toolNames = [...(input.toolNames ?? [])];
    const selection: ModeSelection = {
        workMode: input.workMode,
        executionPolicy: "suggest",
        environment: { kind: "single", target: { kind: "local" } },
        definitionRef: immutableRef(`cli-mode-definition:${input.workMode}`),
    };
    const bindingBase = {
        id: stableUuid(`cli-mode-binding:${sessionId}`),
        revision: 1,
        sessionId,
        selection,
        promptRole,
        roleTemplateRef: { id: stableUuid(`cli-role-template:${roleTemplate.id}`), version: roleTemplate.version, digest: roleTemplate.sha256 },
        capabilityCeilingRef: immutableRef(`cli-capability-ceiling:${input.workMode}`),
        completionCriteriaRef: immutableRef(`cli-completion-criteria:${input.workMode}`),
        createdByOperationId: stableUuid(`cli-operation:${sessionId}`),
    };
    const modeBinding: ModeBinding = { ...bindingBase, digest: sha256(canonicalize(bindingBase)) };

    const runtimeContext: ChipDeckRuntimePromptContextV2 = {
        schemaVersion: 2,
        mode: {
            bindingRef: { id: modeBinding.id, version: String(modeBinding.revision), digest: modeBinding.digest },
            revision: modeBinding.revision,
            selection,
            limits: null,
        },
        product: { id: "embit", version: "0.1.0" },
        session: { id: sessionId, revision: 1 },
        project: null,
        target: null,
        role: promptRole,
        commands: [],
        toolSchemaDigest: sha256(canonicalize({ toolSet: "cli-readonly-v1", tools: toolNames })),
        authorization: {
            permissionEpoch: input.permissionEpoch ?? 1,
            capabilityManifestDigest: sha256(canonicalize({ scope: "project-root", tools: toolNames })),
        },
        budget: {
            inputTokenLimit: input.inputTokenLimit ?? 32_000,
            outputReserve: 2048,
            maxToolCalls: 32,
            maxModelRequests: 16,
        },
        sourceSelectionDigest: sha256(canonicalize(skills.map(skill => ({ id: skill.id, version: skill.version, digest: sha256(skill.text) })))),
    };

    const instructionPolicies = new Map<InstructionContributionPolicy, ImmutableReference>();
    const sections: ComposeSectionInput[] = [];
    if (toolNames.length > 0) {
        sections.push({
            id: toolSectionId,
            role: "tool-definitions",
            sourceRefs: [toolSectionSource],
            text: toolSection(toolNames),
            required: true,
        });
    }
    for (const skill of skills) {
        const policy: InstructionContributionPolicy = {
            policyVersion: "chipdeck-instruction-policy@1",
            sourceRef: { id: stableUuid(`cli-skill:${skill.id}`), version: skill.version, digest: sha256(skill.text) },
            instructionClass: "optional-skill",
            strength: "guidance",
            scope: {},
            appliesWhen: {},
            overrideRule: "higher-priority",
        };
        const policyRef = immutableRef(`cli-skill-policy:${skill.id}`, skill.version);
        instructionPolicies.set(policy, policyRef);
        sections.push({
            id: `skill.${skill.id}`,
            role: "skill",
            sourceRefs: [policy.sourceRef.id],
            text: skill.text,
            required: false,
        });
    }

    const templates = [coreTemplate, roleTemplate, ...(domainTemplate === undefined ? [] : [domainTemplate]), runtimeTemplate];
    const request: PromptCompositionRequestV2 = {
        schemaVersion: 2,
        sessionId,
        expectedSessionRevision: 1,
        role: promptRole,
        templateRefs: templates.map(templateRefOf),
        runtimeContextRef: { id: stableUuid(`cli-runtime-context:${sessionId}`), digest: sha256(canonicalize(runtimeContext)) },
        projectInstructionRefs: [],
        preferenceRefs: [],
        skillRefs: skills.map(skill => ({ id: stableUuid(`cli-skill:${skill.id}`), digest: sha256(skill.text) })),
        contextSelectionRef: sourceRef(`cli-context-selection:${sessionId}`),
        modelBindingRef: sourceRef(`cli-model-binding:${sessionId}`),
        budgetRef: sourceRef(`cli-budget:${sessionId}`),
        instructionPolicyRefs: [...instructionPolicies.values()],
    };

    const result = compose({
        request,
        bundle,
        runtimeContext,
        modeBinding,
        ...(instructionPolicies.size === 0 ? {} : { instructionPolicies }),
        sections,
    });
    validateContract("PromptCompositionManifestV3", result.manifest);
    const systemPrompt = composeSystemPromptSections(result.rendered.map(section => ({ id: section.id, text: section.text })));
    return { systemPrompt, manifest: result.manifest, sessionId };
}

function toolSection(toolNames: readonly string[]): string {
    const lines = [
        "## 本次可用工具",
        ...toolNames.map(name => `- ${name}`),
        "",
        "只注册以上只读工程工具；bash、写入、编辑与网络工具不在本次会话中。",
        "所有路径解析都限制在当前项目根内；符号链接指向根外时拒绝。",
    ];
    return lines.join("\n");
}
