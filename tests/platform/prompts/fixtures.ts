// F09 提示词测试夹具：固定 UUID、固定摘要与最小可发布 bundle 构造器。
// 所有模板以 LF 写入，清单逐文件重新计算 SHA-256；测试不依赖 docs/ 作为运行时来源。

import { createHash } from "node:crypto";
import { mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import type {
    AutoRunLimits,
    ChipDeckRuntimePromptContextV2,
    ImmutableReference,
    InstructionContributionPolicy,
    ModeBinding,
    ModeSelection,
    PromptCompositionRequestV2,
    PromptCompositionSection,
    WorkMode,
} from "../../../packages/contracts/src/index.ts";
import { loadTemplateBundle, selectRoleTemplate, type PromptTemplateBundle, type PromptTemplateRecord } from "../../../packages/prompt-system/src/templates.ts";

export const resourcesDirectory = fileURLToPath(
    new URL("../../../packages/prompt-system/resources/modes-v2", import.meta.url));

export function uuid(n: number): string {
    return `00000000-0000-4000-8000-${n.toString(16).padStart(12, "0")}`;
}

export function sha(label: string): string {
    return createHash("sha256").update(label, "utf8").digest("hex");
}

export const ids = Object.freeze({
    session: uuid(1),
    binding: uuid(2),
    operation: uuid(3),
    project: uuid(4),
    worktree: uuid(5),
    definition: uuid(6),
    capabilityCeiling: uuid(7),
    completionCriteria: uuid(8),
    budget: uuid(9),
    policySource: uuid(20),
    policyRef: uuid(21),
    secondPolicySource: uuid(22),
    secondPolicyRef: uuid(23),
    runtimeRef: uuid(24),
    contextSelection: uuid(25),
    modelBinding: uuid(26),
    roleTemplateStore: uuid(27),
    target: uuid(28),
    budgetRef: uuid(29),
    stopRule: uuid(30),
});

export function immutableRef(label: string, n: number): ImmutableReference {
    return { id: uuid(n), version: "1.0.0", digest: sha(label) };
}

export function templateRefOf(template: PromptTemplateRecord): { id: string; version: string; digest: string } {
    return { id: template.id, version: template.version, digest: template.sha256 };
}

export function selectionOf(workMode: WorkMode, overrides: Partial<ModeSelection> = {}): ModeSelection {
    return {
        workMode,
        executionPolicy: "suggest",
        environment: { kind: "single", target: { kind: "local" } },
        definitionRef: immutableRef("mode-definition", 31),
        ...overrides,
    };
}

export function roleTemplateOf(bundle: PromptTemplateBundle, workMode: WorkMode, role: PromptTemplateRecord["promptRole"] = "plan"): PromptTemplateRecord {
    return selectRoleTemplate(bundle, { role: role!, workMode });
}

export function modeBindingOf(
    bundle: PromptTemplateBundle,
    workMode: WorkMode,
    promptRole: ModeBinding["promptRole"],
    overrides: Partial<ModeBinding> = {},
): ModeBinding {
    const roleTemplate = selectRoleTemplate(bundle, { role: promptRole, workMode });
    return {
        id: ids.binding,
        revision: 3,
        digest: sha("mode-binding:" + workMode),
        sessionId: ids.session,
        selection: selectionOf(workMode),
        promptRole,
        roleTemplateRef: { id: ids.roleTemplateStore, version: roleTemplate.version, digest: roleTemplate.sha256 },
        capabilityCeilingRef: immutableRef("capability-ceiling", 32),
        completionCriteriaRef: immutableRef("completion-criteria", 33),
        createdByOperationId: ids.operation,
        ...overrides,
    };
}

export function autoRunLimitsOf(overrides: Partial<AutoRunLimits> = {}): AutoRunLimits {
    return {
        modelCalls: 6,
        toolOperations: 20,
        maxRepairRounds: 3,
        maxElapsedMs: 15 * 60 * 1000,
        budgetRef: { id: ids.budgetRef, version: "1.0.0", digest: sha("budget") },
        noProgressRounds: 2,
        stopRuleRefs: [{ id: ids.stopRule, version: "1.0.0", digest: sha("stop-rule") }],
        ...overrides,
    };
}

export function runtimeContextOf(
    binding: ModeBinding,
    overrides: {
        limits?: AutoRunLimits | null;
        role?: ChipDeckRuntimePromptContextV2["role"];
        sessionId?: string;
        inputTokenLimit?: number;
        selection?: ModeSelection;
    } = {},
): ChipDeckRuntimePromptContextV2 {
    return {
        schemaVersion: 2,
        mode: {
            bindingRef: { id: binding.id, version: String(binding.revision), digest: binding.digest },
            revision: binding.revision,
            selection: overrides.selection ?? binding.selection,
            limits: overrides.limits ?? null,
        },
        product: { id: "embit-chipdeck", version: "0.1.0" },
        session: { id: overrides.sessionId ?? binding.sessionId, revision: 7 },
        project: null,
        target: null,
        role: overrides.role ?? binding.promptRole,
        commands: [],
        toolSchemaDigest: sha("tool-schema"),
        authorization: { permissionEpoch: 4, capabilityManifestDigest: sha("capability-manifest") },
        budget: {
            inputTokenLimit: overrides.inputTokenLimit ?? 40_000,
            outputReserve: 2048,
            maxToolCalls: 32,
            maxModelRequests: 16,
        },
        sourceSelectionDigest: sha("source-selection"),
    };
}

export function requestOf(
    templates: readonly PromptTemplateRecord[],
    role: PromptCompositionRequestV2["role"],
    overrides: Partial<PromptCompositionRequestV2> = {},
): PromptCompositionRequestV2 {
    return {
        schemaVersion: 2,
        sessionId: ids.session,
        expectedSessionRevision: 7,
        role,
        templateRefs: templates.map(templateRefOf),
        runtimeContextRef: { id: ids.runtimeRef, digest: sha("runtime-context") },
        projectInstructionRefs: [],
        preferenceRefs: [],
        skillRefs: [],
        contextSelectionRef: { id: ids.contextSelection, digest: sha("context-selection") },
        modelBindingRef: { id: ids.modelBinding, digest: sha("model-binding") },
        budgetRef: { id: ids.budget, digest: sha("budget") },
        instructionPolicyRefs: [],
        ...overrides,
    };
}

export function projectPolicyOf(overrides: Partial<InstructionContributionPolicy> = {}): InstructionContributionPolicy {
    return {
        policyVersion: "chipdeck-instruction-policy@1",
        sourceRef: { id: ids.policySource, version: "1.0.0", digest: sha("project-instruction") },
        instructionClass: "project-policy",
        strength: "mandatory",
        scope: {},
        appliesWhen: {},
        overrideRule: "never",
        ...overrides,
    };
}

export function policyRefOf(n = 40): ImmutableReference {
    return { id: uuid(n), version: "1.0.0", digest: sha("policy-ref:" + n) };
}

export interface CustomTemplateSpec {
    readonly id: string;
    readonly version: string;
    readonly kind: "core" | "role" | "domain" | "runtime-context" | "project" | "preference";
    readonly path: string;
    readonly text: string;
    readonly loadWhen?: string;
    readonly promptRole?: string;
    readonly variables?: ReadonlyArray<{
        name: string;
        schemaId: string;
        required: boolean;
        sourceScope: "host" | "project-binding" | "user-preference";
        missing: "reject" | "omit-section";
    }>;
}

export interface CustomBundleSpec {
    readonly directory: string;
    readonly bundleVersion?: string;
    readonly templates: readonly CustomTemplateSpec[];
    readonly modeBindings?: ReadonlyArray<{ requiredMode: string; promptRole: string; templateId: string }>;
}

const canonicalCompositionOrder = [
    "core", "selected-role", "optional-selected-domain", "runtime-context", "tool-definitions",
    "project-instructions", "user-preferences", "selected-skills", "source-data", "conversation",
];

export function writeCustomBundle(spec: CustomBundleSpec): PromptTemplateBundle {
    mkdirSync(spec.directory, { recursive: true });
    const templates = spec.templates.map(template => {
        const target = join(spec.directory, template.path);
        mkdirSync(dirname(target), { recursive: true });
        const bytes = Buffer.from(template.text, "utf8");
        writeFileSync(target, bytes);
        return {
            id: template.id,
            version: template.version,
            path: template.path,
            kind: template.kind,
            locale: "zh-CN",
            sha256: createHash("sha256").update(bytes).digest("hex"),
            bytes: bytes.byteLength,
            variables: template.variables ?? [],
            ...(template.loadWhen === undefined ? {} : { loadWhen: template.loadWhen }),
            ...(template.promptRole === undefined ? {} : { promptRole: template.promptRole }),
        };
    });
    const manifest = {
        schemaVersion: 1,
        product: "Embit",
        bundleVersion: spec.bundleVersion ?? "9.9.9-test",
        encoding: "UTF-8-no-BOM-LF",
        runtimeContextSchemaId: "ChipDeckRuntimePromptContext.v2",
        runtimeContextSchemaVersion: 2,
        compositionRequestSchemaVersion: 2,
        compositionManifestSchemaVersion: 3,
        compositionOrder: canonicalCompositionOrder,
        roleSelection: "exactly-one",
        templates,
        modeBindings: spec.modeBindings ?? [],
        runtimePolicyRef: "test-runtime-policy",
        sourceReferences: [{ id: "test-source", kind: "fixture" }],
    };
    writeFileSync(join(spec.directory, "manifest.json"), JSON.stringify(manifest, null, 2) + "\n", "utf8");
    return loadTemplateBundle(spec.directory);
}

export interface TinyBundle {
    readonly bundle: PromptTemplateBundle;
    readonly core: PromptTemplateRecord;
    readonly plan: PromptTemplateRecord;
    readonly ask: PromptTemplateRecord;
    readonly build: PromptTemplateRecord;
    readonly runtimeContext: PromptTemplateRecord;
    readonly domain: PromptTemplateRecord;
}

/** 带变量的最小 bundle：core 有可选段与未声明占位符，ask 变体有必需变量，另有域模板。 */
export function writeVariableBundle(directory: string): TinyBundle {
    const bundle = writeCustomBundle({
        directory,
        templates: [
            {
                id: "chipdeck.core",
                version: "1.0.0-test",
                kind: "core",
                path: "core.zh-CN.md",
                text: [
                    "You are the Chipdeck test core.",
                    "",
                    "Optional detail block:",
                    "{{optional_details}}",
                    "",
                    "Literal example: {{external_hint}}",
                    "",
                ].join("\n"),
                variables: [{
                    name: "optional_details",
                    schemaId: "ChipdeckTestContext.v1",
                    required: false,
                    sourceScope: "host",
                    missing: "omit-section",
                }],
            },
            {
                id: "chipdeck.roles.plan",
                version: "1.0.0-test",
                kind: "role",
                path: "roles/plan.zh-CN.md",
                text: "Plan basics.\n",
                loadWhen: "role=plan",
            },
            {
                id: "chipdeck.roles.plan.ask",
                version: "2.0.0-test",
                kind: "role",
                path: "roles/plan.ask.zh-CN.md",
                text: "Ask variant with {{required_value}}.\n",
                loadWhen: "mode=ask",
                promptRole: "plan",
                variables: [{
                    name: "required_value",
                    schemaId: "ChipdeckTestContext.v1",
                    required: true,
                    sourceScope: "host",
                    missing: "reject",
                }],
            },
            {
                id: "chipdeck.roles.build",
                version: "1.0.0-test",
                kind: "role",
                path: "roles/build.zh-CN.md",
                text: "Build basics.\n",
                loadWhen: "role=build",
            },
            {
                id: "chipdeck.domains.mcu",
                version: "2.0.0-test",
                kind: "domain",
                path: "domains/mcu.zh-CN.md",
                text: "MCU domain guidance.\n",
            },
            {
                id: "chipdeck.runtime-context",
                version: "2.0.0-test",
                kind: "runtime-context",
                path: "runtime-context.zh-CN.md",
                text: "Runtime context:\n\n{{runtime_context_json}}\n",
                variables: [{
                    name: "runtime_context_json",
                    schemaId: "ChipDeckRuntimePromptContext.v2",
                    required: true,
                    sourceScope: "host",
                    missing: "reject",
                }],
            },
        ],
        modeBindings: [{ requiredMode: "ask", promptRole: "plan", templateId: "chipdeck.roles.plan.ask" }],
    });
    const find = (id: string): PromptTemplateRecord => {
        const template = bundle.templates.find(candidate => candidate.id === id);
        if (template === undefined) throw new Error(`fixture template ${id} missing`);
        return template;
    };
    return {
        bundle,
        core: find("chipdeck.core"),
        plan: find("chipdeck.roles.plan"),
        ask: find("chipdeck.roles.plan.ask"),
        build: find("chipdeck.roles.build"),
        runtimeContext: find("chipdeck.runtime-context"),
        domain: find("chipdeck.domains.mcu"),
    };
}

/** 读取自定义 bundle 的原始 manifest 文档，供篡改/缺失等负例使用。 */
export function readBundleManifest(directory: string): Record<string, unknown> {
    return JSON.parse(readFileSync(join(directory, "manifest.json"), "utf8")) as Record<string, unknown>;
}

export function writeBundleManifest(directory: string, manifest: Record<string, unknown>): void {
    writeFileSync(join(directory, "manifest.json"), JSON.stringify(manifest, null, 2) + "\n", "utf8");
}

/** 规范的 v3 分段，用于构造历史/当前清单字节。 */
export function manifestSectionOf(id: string, overrides: Partial<PromptCompositionSection> = {}): PromptCompositionSection {
    return {
        id,
        role: "platform",
        sourceRefs: ["fixture-source"],
        contentDigest: sha("section:" + id),
        tokenCount: 12,
        required: true,
        ...overrides,
    };
}

export function classifiedSectionOf(id: string): PromptCompositionSection & {
    instructionClass: string;
    strength: string;
    disposition: string;
} {
    return {
        ...manifestSectionOf(id),
        instructionClass: "platform-default",
        strength: "recommendation",
        disposition: "included",
    };
}

export function runtimeContextRefOf(binding: ModeBinding): {
    schemaId: "ChipDeckRuntimePromptContext.v2";
    modeBindingRef: ImmutableReference;
    modeRevision: number;
} {
    return {
        schemaId: "ChipDeckRuntimePromptContext.v2",
        modeBindingRef: { id: binding.id, version: String(binding.revision), digest: binding.digest },
        modeRevision: binding.revision,
    };
}

/** 最小合法历史/当前清单；v1 无 runtimeContext，v2/v3 必带，v3 还要求分类分段与指令解析。 */
export function historyManifest(version: 1 | 2 | 3): Record<string, unknown> {
    const binding = modeBindingOf(loadTemplateBundle(resourcesDirectory), "plan", "plan");
    const common = {
        templateRefs: [{ id: "chipdeck.core", version: "2.0.0-design", digest: sha("history-template") }],
        sections: version === 3 ? [classifiedSectionOf("chipdeck.core")] : [manifestSectionOf("chipdeck.core")],
        variablesDigest: sha("variables"),
        effectiveHash: sha("effective"),
        composerVersion: "chipdeck-compose@1",
        adapterVersion: "pi-coding-agent@1.7.0",
        tokenizer: { id: "chipdeck-codepoints", version: "1", method: "upper-bound" },
        budget: { limit: 1000, mandatory: 12, tools: 0, history: 0, selectedData: 0, outputReserve: 128 },
        excludedSources: [],
        conflictSources: [],
    };
    if (version === 1) return { schemaVersion: 1, ...common };
    const runtimeContext = runtimeContextRefOf(binding);
    if (version === 2) return { schemaVersion: 2, runtimeContext, ...common };
    return {
        schemaVersion: 3,
        runtimeContext,
        instructionResolution: { policyVersion: "chipdeck-instruction-resolution@1", entries: [], conflicts: [] },
        ...common,
    };
}

