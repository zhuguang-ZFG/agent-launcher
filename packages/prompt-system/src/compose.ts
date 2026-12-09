// F09 唯一提示词组合器：校验 request v2 / runtime context v2 / ModeBinding 投影，
// 固定十个阶段组装，冻结指令解析、变量摘要、预算与有效组合身份，只产出 manifest v3。

import { ContractError, canonicalize, decodeContract, validateContract } from "../../contracts/src/index.ts";
import type {
    AutoRunLimits,
    ChipDeckRuntimePromptContextV2,
    ClassifiedPromptCompositionSection,
    ImmutableReference,
    InstructionContributionPolicy,
    ModeBinding,
    PromptCompositionManifest,
    PromptCompositionManifestV3,
    PromptCompositionRequest,
    PromptCompositionRequestV2,
    PromptCompositionRuntimeContextRef,
} from "../../contracts/src/index.ts";
import {
    freezeJson,
    isV2RuntimeContextTemplate,
} from "./templates.ts";
import type { PromptTemplateBundle, PromptTemplateRecord } from "./templates.ts";
import {
    resolveInstructions,
} from "./compose/resolver.ts";
import type { ComposeSectionInput, ComposeTaskContext } from "./compose/resolver.ts";
import {
    adapterVersion,
    composerVersion,
    effectiveHashOf,
    sha256Text,
    substituteTemplate,
    tokenCount,
    tokenizer,
    variablesDigestOf,
} from "./compose/provenance.ts";
import type { SubstitutedVariable } from "./compose/provenance.ts";
import { enforceBudget } from "./compose/budget.ts";

export type { ComposeSectionInput, ComposeSectionRole, ComposeTaskContext } from "./compose/resolver.ts";

export interface ComposeInput {
    readonly request: PromptCompositionRequestV2;
    readonly bundle: PromptTemplateBundle;
    readonly runtimeContext: ChipDeckRuntimePromptContextV2;
    readonly modeBinding: ModeBinding;
    readonly instructionPolicies?: ReadonlyMap<InstructionContributionPolicy, ImmutableReference>;
    readonly taskContext?: ComposeTaskContext;
    readonly sections?: readonly ComposeSectionInput[];
    readonly variables?: Readonly<Record<string, unknown>>;
    readonly autoRunLimits?: AutoRunLimits;
}

export interface ComposeRenderedSection {
    readonly id: string;
    readonly role: ClassifiedPromptCompositionSection["role"];
    readonly text: string;
}

export interface ComposeResult {
    readonly manifest: PromptCompositionManifestV3;
    readonly rendered: ReadonlyArray<ComposeRenderedSection>;
}

const sectionRoles = new Set([
    "tool-definitions", "project-instruction", "preference", "skill", "source-data", "conversation",
]);

const instructionSectionRoles = new Set(["project-instruction", "preference", "skill"]);
const stageOrder = [
    "core", "role", "domain", "runtime-context", "tool-definitions",
    "project-instructions", "preferences", "skills", "source-data", "conversation",
] as const;
type Stage = (typeof stageOrder)[number];

function invalid(message: string): never {
    throw new ContractError("InvalidInput", message);
}

function stale(message: string): never {
    throw new ContractError("ModeBindingStale", message);
}

function unavailable(message: string): never {
    throw new ContractError("ModeUnavailable", message);
}

function refKey(reference: { id: string; version: string; digest: string }): string {
    return canonicalize({ id: reference.id, version: reference.version, digest: reference.digest });
}

function normalizeSection(section: ComposeSectionInput, index: number): Required<ComposeSectionInput> {
    if (section === null || typeof section !== "object" || Array.isArray(section)) invalid(`sections[${index}] must be an object`);
    if (typeof section.id !== "string" || section.id.length === 0 || section.id.length > 256) {
        invalid(`sections[${index}].id must be a bounded string`);
    }
    if (typeof section.role !== "string" || !sectionRoles.has(section.role)) invalid(`section ${section.id} has an unknown role`);
    if (!Array.isArray(section.sourceRefs) || section.sourceRefs.length > 256) invalid(`section ${section.id} sourceRefs must be an array`);
    for (const sourceRef of section.sourceRefs) {
        if (typeof sourceRef !== "string" || sourceRef.length === 0 || sourceRef.length > 256) {
            invalid(`section ${section.id} sourceRefs must be bounded strings`);
        }
    }
    if (typeof section.text !== "string") invalid(`section ${section.id} text must be a string`);
    if (section.required !== undefined && typeof section.required !== "boolean") invalid(`section ${section.id} required must be a boolean`);
    return {
        id: section.id,
        role: section.role,
        sourceRefs: [...section.sourceRefs],
        text: section.text,
        required: section.required ?? true,
    };
}

function instructionPoliciesOf(input: ComposeInput): ReadonlyMap<InstructionContributionPolicy, ImmutableReference> {
    const policies = input.instructionPolicies;
    if (policies === undefined) return new Map();
    if (!(policies instanceof Map)) {
        invalid("instructionPolicies must be a map of instruction policy to policy reference");
    }
    return policies;
}

function variableValuesOf(input: ComposeInput, runtimeContext: ChipDeckRuntimePromptContextV2): Map<string, unknown> {
    const values = new Map<string, unknown>();
    if (input.variables !== undefined) {
        if (input.variables === null || typeof input.variables !== "object" || Array.isArray(input.variables)) {
            invalid("variables must be a record of declared variable values");
        }
        for (const [name, value] of Object.entries(input.variables)) {
            if (name === "runtime_context_json") {
                invalid("runtime_context_json is projected from the validated runtime context and cannot be supplied twice");
            }
            values.set(name, value);
        }
    }
    values.set("runtime_context_json", runtimeContext);
    return values;
}

interface StageSection {
    readonly stage: Stage;
    readonly section: ClassifiedPromptCompositionSection;
    readonly text: string;
    readonly bucket: "mandatory" | "tools" | "data" | "other";
}

function bucketFor(role: ComposeSectionInput["role"], required: boolean): StageSection["bucket"] {
    if (role === "tool-definitions") return "tools";
    if (role === "source-data") return "data";
    return required ? "mandatory" : "other";
}

function classifiedSection(
    id: string,
    role: ClassifiedPromptCompositionSection["role"],
    sourceRefs: readonly string[],
    text: string,
    required: boolean,
    instructionClass: ClassifiedPromptCompositionSection["instructionClass"],
    strength: ClassifiedPromptCompositionSection["strength"],
    disposition: ClassifiedPromptCompositionSection["disposition"],
): ClassifiedPromptCompositionSection {
    return {
        id,
        role,
        sourceRefs: [...sourceRefs],
        contentDigest: sha256Text(text),
        tokenCount: tokenCount(text),
        required,
        instructionClass,
        strength,
        disposition,
    };
}

/** 组合一次新请求；输出 manifest v3 与实际渲染正文，任何陈旧模式投影或超预算都在此阻断。 */
export function compose(input: ComposeInput): ComposeResult {
    const checkedRequest = validateContract("PromptCompositionRequest", input.request);
    if (!("schemaVersion" in checkedRequest) || checkedRequest.schemaVersion !== 2) {
        invalid("new prompt compositions require PromptCompositionRequestV2 with instructionPolicyRefs");
    }
    const request = checkedRequest as PromptCompositionRequestV2;

    const checkedContext = validateContract("ChipDeckRuntimePromptContext", input.runtimeContext);
    if (!("schemaVersion" in checkedContext) || checkedContext.schemaVersion !== 2) {
        invalid("new prompt compositions require ChipDeckRuntimePromptContext.v2 with mode facts");
    }
    const runtimeContext = checkedContext as ChipDeckRuntimePromptContextV2;
    const modeBinding = validateContract("ModeBinding", input.modeBinding);
    const bundle = input.bundle;
    if (bundle === null || typeof bundle !== "object" ||
        !Array.isArray(bundle.templates) || !Array.isArray(bundle.modeBindings)) {
        invalid("bundle must be a loaded PromptTemplateBundle");
    }

    // v2 资源缺失只报 ModeUnavailable；已存在但不是 v2 契约同样不可服务新模式。
    const runtimeTemplate = bundle.templates.find(template => template.kind === "runtime-context");
    if (runtimeTemplate === undefined || !isV2RuntimeContextTemplate(runtimeTemplate)) {
        unavailable("the template bundle has no ChipDeckRuntimePromptContext.v2 runtime-context template");
    }
    const coreTemplate = bundle.templates.find(template => template.kind === "core");
    if (coreTemplate === undefined) invalid("the template bundle has no core template");

    if (runtimeContext.role !== request.role) stale(`runtime context role ${runtimeContext.role} does not match request role ${request.role}`);
    if (modeBinding.promptRole !== request.role) stale(`mode binding prompt role ${modeBinding.promptRole} does not match request role ${request.role}`);
    if (modeBinding.sessionId !== runtimeContext.session.id) {
        stale("mode binding belongs to a different session than the runtime context");
    }

    const mode = runtimeContext.mode;
    if (mode.bindingRef.id !== modeBinding.id || mode.bindingRef.digest !== modeBinding.digest ||
        mode.bindingRef.version !== String(modeBinding.revision)) {
        stale("runtime mode bindingRef is not the exact projection of the session ModeBinding");
    }
    if (mode.revision !== modeBinding.revision) stale("runtime mode revision does not match the session ModeBinding");
    if (canonicalize(mode.selection) !== canonicalize(modeBinding.selection)) {
        stale("runtime mode selection is not the exact projection of the session ModeBinding");
    }

    const executionPolicy = modeBinding.selection.executionPolicy;
    if (executionPolicy === "within-grant-auto") {
        if (mode.selection.autoRunLimitsRef === undefined) stale("within-grant-auto requires an autoRunLimitsRef in the mode selection");
        if (mode.limits === null) stale("within-grant-auto requires resolved AutoRunLimits in the runtime mode projection");
        if (input.autoRunLimits === undefined) stale("within-grant-auto requires caller-supplied resolved AutoRunLimits");
        const resolvedLimits = validateContract("AutoRunLimits", input.autoRunLimits);
        if (canonicalize(resolvedLimits) !== canonicalize(mode.limits)) {
            stale("runtime mode limits are not the exact resolved AutoRunLimits");
        }
    } else {
        if (mode.selection.autoRunLimitsRef !== undefined) stale(`${executionPolicy} must not carry an autoRunLimitsRef`);
        if (mode.limits !== null) stale(`${executionPolicy} must project null limits`);
        if (input.autoRunLimits !== undefined) stale(`${executionPolicy} must not supply resolved AutoRunLimits`);
    }

    const workMode = modeBinding.selection.workMode;
    const modeTemplateBinding = bundle.modeBindings.find(binding => binding.requiredMode === workMode);
    if (modeTemplateBinding !== undefined && modeTemplateBinding.promptRole !== request.role) {
        stale(`work mode ${workMode} binds prompt role ${modeTemplateBinding.promptRole}, not ${request.role}`);
    }
    const roleTemplate = modeTemplateBinding !== undefined
        ? bundle.templates.find(template => template.id === modeTemplateBinding.templateId && template.kind === "role")
        : bundle.templates.find(template =>
            template.kind === "role" && template.promptRole === request.role && template.workMode === undefined);
    if (roleTemplate === undefined) stale(`the template bundle cannot serve role ${request.role} for work mode ${workMode}`);
    if (modeBinding.roleTemplateRef.version !== roleTemplate.version || modeBinding.roleTemplateRef.digest !== roleTemplate.sha256) {
        stale("mode binding roleTemplateRef is not the selected role template version");
    }

    const domainRefs = request.templateRefs.filter(reference =>
        bundle.templates.some(template => template.id === reference.id && template.kind === "domain"));
    if (domainRefs.length > 1) invalid("a composition may select at most one domain template");
    const domainRef = domainRefs.length === 1 ? domainRefs[0] : undefined;
    const domainTemplate = domainRef === undefined
        ? undefined
        : bundle.templates.find(template => template.id === domainRef.id)!;
    if (domainRef !== undefined && domainTemplate !== undefined &&
        (domainTemplate.version !== domainRef.version || domainTemplate.sha256 !== domainRef.digest)) {
        stale(`domain template ${domainTemplate.id} reference is stale`);
    }

    const selectedTemplates = [coreTemplate, roleTemplate, ...(domainTemplate === undefined ? [] : [domainTemplate]), runtimeTemplate];
    const expectedRefs = selectedTemplates.map(template => ({
        id: template.id, version: template.version, digest: template.sha256,
    }));
    const requestedRefs = request.templateRefs.map(refKey).sort();
    const requiredRefs = expectedRefs.map(refKey).sort();
    if (requestedRefs.length !== requiredRefs.length || requestedRefs.some((key, index) => key !== requiredRefs[index])) {
        stale("request templateRefs do not match the templates selected by the mode binding");
    }

    const values = variableValuesOf(input, runtimeContext);
    const substituted: SubstitutedVariable[] = [];
    const excludedSources: Array<{ sourceRef: string; reason: string }> = [];
    const texts = new Map<string, string>();
    for (const template of selectedTemplates) {
        const result = substituteTemplate(template, values);
        texts.set(template.id, result.text);
        substituted.push(...result.substituted);
        for (const name of result.omitted) {
            excludedSources.push({ sourceRef: `${template.id}#${name}`, reason: "variable-missing" });
        }
    }

    if (input.sections !== undefined && !Array.isArray(input.sections)) {
        invalid("sections must be an array of contribution sections");
    }
    const callerSections = (input.sections ?? []).map(normalizeSection);
    const seenIds = new Set(selectedTemplates.map(template => template.id));
    for (const section of callerSections) {
        if (seenIds.has(section.id)) invalid(`section id ${section.id} is already used by the composition`);
        seenIds.add(section.id);
    }

    const outcome = resolveInstructions({
        policies: instructionPoliciesOf(input),
        request,
        taskContext: input.taskContext ?? {},
        sections: callerSections,
    });
    excludedSources.push(...outcome.excluded);
    const decisionBySection = new Map(outcome.decisions.map(decision => [decision.section.id, decision]));

    const stageSections: StageSection[] = [];
    const rendered: ComposeRenderedSection[] = [];
    const pushTemplate = (
        stage: Stage, template: PromptTemplateRecord, required: boolean,
        instructionClass: ClassifiedPromptCompositionSection["instructionClass"],
        strength: ClassifiedPromptCompositionSection["strength"],
    ): void => {
        const text = texts.get(template.id)!;
        const section = classifiedSection(
            template.id, "platform", [template.id, ...template.provenanceRefs], text, required,
            instructionClass, strength, "included",
        );
        stageSections.push({ stage, section, text, bucket: bucketFor("conversation", required) });
        rendered.push({ id: section.id, role: section.role, text });
    };
    pushTemplate("core", coreTemplate, true, "platform-default", "recommendation");
    pushTemplate("role", roleTemplate, true, "platform-default", "recommendation");
    if (domainTemplate !== undefined) pushTemplate("domain", domainTemplate, false, "platform-default", "recommendation");
    pushTemplate("runtime-context", runtimeTemplate, true, "runtime-contract", "non-overridable");

    const stageOf: Readonly<Record<string, Stage>> = {
        "tool-definitions": "tool-definitions",
        "project-instruction": "project-instructions",
        "preference": "preferences",
        "skill": "skills",
        "source-data": "source-data",
        "conversation": "conversation",
    };

    for (const section of callerSections) {
        let instructionClass: ClassifiedPromptCompositionSection["instructionClass"];
        let strength: ClassifiedPromptCompositionSection["strength"];
        let disposition: ClassifiedPromptCompositionSection["disposition"];
        if (instructionSectionRoles.has(section.role)) {
            const decision = decisionBySection.get(section.id);
            if (decision === undefined) invalid(`section ${section.id} has no instruction decision`);
            if (!decision.applicable) continue;
            instructionClass = decision.policy.instructionClass;
            strength = decision.policy.strength;
            disposition = "included";
        } else if (section.role === "source-data") {
            instructionClass = "external-data";
            strength = "none";
            disposition = "data-only";
        } else if (section.role === "conversation") {
            instructionClass = "current-user-task";
            strength = "mandatory";
            disposition = "included";
        } else {
            instructionClass = "runtime-contract";
            strength = "non-overridable";
            disposition = "included";
        }
        const manifestRole: ClassifiedPromptCompositionSection["role"] =
            section.role === "source-data" ? "data" :
                section.role === "project-instruction" ? "project-instruction" :
                    section.role === "preference" ? "preference" :
                        section.role === "skill" ? "skill" : "platform";
        const classified = classifiedSection(
            section.id, manifestRole, section.sourceRefs, section.text, section.required,
            instructionClass, strength, disposition,
        );
        stageSections.push({ stage: stageOf[section.role], section: classified, text: section.text, bucket: bucketFor(section.role, section.required) });
        rendered.push({ id: classified.id, role: classified.role, text: section.text });
    }

    stageSections.sort((left, right) => stageOrder.indexOf(left.stage) - stageOrder.indexOf(right.stage));
    const sections = stageSections.map(entry => entry.section);
    const orderedRendered = rendered.slice().sort((left, right) =>
        sections.findIndex(section => section.id === left.id) - sections.findIndex(section => section.id === right.id));

    let mandatory = 0;
    let tools = 0;
    let selectedData = 0;
    for (const entry of stageSections) {
        if (entry.bucket === "mandatory") mandatory += entry.section.tokenCount;
        else if (entry.bucket === "tools") tools += entry.section.tokenCount;
        else if (entry.bucket === "data") selectedData += entry.section.tokenCount;
    }
    const budget = enforceBudget({
        limit: runtimeContext.budget.inputTokenLimit,
        outputReserve: runtimeContext.budget.outputReserve,
        mandatory,
        tools,
        history: 0,
        selectedData,
    });

    const runtimeRef: PromptCompositionRuntimeContextRef = {
        schemaId: "ChipDeckRuntimePromptContext.v2",
        modeBindingRef: { id: modeBinding.id, version: String(modeBinding.revision), digest: modeBinding.digest },
        modeRevision: mode.revision,
    };
    const variablesDigest = variablesDigestOf(substituted);
    const manifestTemplateRefs = request.templateRefs.map(reference => ({ ...reference }));
    const effectiveHash = effectiveHashOf({
        templateRefs: manifestTemplateRefs,
        sections,
        runtimeContext: runtimeRef,
        budget,
        instructionResolution: outcome.resolution,
    });
    const conflictSources = [...new Set(outcome.resolution.conflicts.flatMap(conflict =>
        conflict.sourceRefs.map(reference => reference.id)))].sort();
    const manifest: PromptCompositionManifestV3 = {
        schemaVersion: 3,
        runtimeContext: runtimeRef,
        instructionResolution: outcome.resolution,
        templateRefs: manifestTemplateRefs,
        sections,
        variablesDigest,
        effectiveHash,
        composerVersion,
        adapterVersion,
        tokenizer,
        budget,
        excludedSources,
        conflictSources,
    };
    validateContract("PromptCompositionManifestV3", manifest);
    return freezeJson({ manifest, rendered: orderedRendered });
}

/** 只读装载任意已登记版本的组合清单；v1/v2 仅历史读取。 */
export function readManifest(bytes: Uint8Array | string): PromptCompositionManifest {
    return freezeJson(decodeContract("PromptCompositionManifest", bytes) as PromptCompositionManifest);
}

/** 新派发只接受 manifest v3；v1/v2 不得回填分类或指令解释。 */
export function readManifestForDispatch(bytes: Uint8Array | string): PromptCompositionManifestV3 {
    const manifest = readManifest(bytes);
    if (manifest.schemaVersion !== 3) {
        invalid(`manifest v${manifest.schemaVersion} is history-only; new dispatch requires manifest v3`);
    }
    return manifest;
}

/** 供测试/调用方判断：任何 v1/v2 manifest 都不得进入新请求。 */
export function assertDispatchableManifest(manifest: PromptCompositionManifest): asserts manifest is PromptCompositionManifestV3 {
    if (manifest.schemaVersion !== 3) invalid(`manifest v${manifest.schemaVersion} is history-only; new dispatch requires manifest v3`);
}
