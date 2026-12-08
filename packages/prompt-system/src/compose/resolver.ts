// F09 指令解析：先校验受信 policy 的类别/强度/可覆盖规则，再判定 scope/appliesWhen 适用性，
// 最后按固定层级给出 included / not-applicable；同级同范围 mandatory 冲突不按文件顺序裁决，直接阻断。

import { ContractError, canonicalize, validateContract } from "../../../contracts/src/index.ts";
import type {
    ImmutableReference,
    InstructionContributionPolicy,
    InstructionResolutionRecord,
    PromptCompositionRequestV2,
} from "../../../contracts/src/index.ts";

interface SourceDigestRef {
    readonly id: string;
    readonly digest: string;
}

export type InstructionSectionRole = "project-instruction" | "preference" | "skill";
export type ComposeSectionRole = InstructionSectionRole | "tool-definitions" | "source-data" | "conversation";

export interface ComposeSectionInput {
    readonly id: string;
    readonly role: ComposeSectionRole;
    readonly sourceRefs: readonly string[];
    readonly text: string;
    readonly required?: boolean;
}

export interface ComposeTaskContext {
    readonly taskKinds?: readonly string[];
    readonly effects?: readonly string[];
    readonly changedPaths?: readonly string[];
    readonly projectId?: string;
    readonly worktreeId?: string;
    readonly pathPrefix?: string;
}

interface InstructionSectionSpec {
    readonly instructionClass: InstructionContributionPolicy["instructionClass"];
    readonly requestRefs: ReadonlyArray<SourceDigestRef>;
}

export interface InstructionDecision {
    readonly section: ComposeSectionInput;
    readonly policy: InstructionContributionPolicy;
    readonly policyRef: ImmutableReference;
    readonly applicable: boolean;
    readonly disposition: InstructionResolutionRecord["entries"][number]["disposition"];
    readonly entry: InstructionResolutionRecord["entries"][number];
}

export interface InstructionResolutionOutcome {
    readonly resolution: InstructionResolutionRecord;
    readonly decisions: readonly InstructionDecision[];
    readonly excluded: ReadonlyArray<{ sourceRef: string; reason: string }>;
}

function invalid(message: string): never {
    throw new ContractError("InvalidInput", message);
}

function missingPolicy(message: string): never {
    throw new ContractError("PromptInstructionPolicyMissing", message);
}

function refKey(reference: ImmutableReference): string {
    return canonicalize({ id: reference.id, version: reference.version, digest: reference.digest });
}

const instructionSections: Readonly<Record<InstructionSectionRole, InstructionContributionPolicy["instructionClass"]>> = {
    "project-instruction": "project-policy",
    "preference": "user-preference",
    "skill": "optional-skill",
};

function isInstructionRole(role: string): role is InstructionSectionRole {
    return Object.hasOwn(instructionSections, role);
}

function sectionSpec(role: InstructionSectionRole, request: PromptCompositionRequestV2): InstructionSectionSpec {
    switch (role) {
        case "project-instruction":
            return { instructionClass: "project-policy", requestRefs: request.projectInstructionRefs };
        case "preference":
            return { instructionClass: "user-preference", requestRefs: request.preferenceRefs };
        case "skill":
            return { instructionClass: "optional-skill", requestRefs: request.skillRefs };
    }
}

/** 类别到强度/可覆盖规则的唯一映射；模板或项目正文不能自我提级。 */
function assertPolicyInvariant(policy: InstructionContributionPolicy): void {
    const reject = (expected: string): never => invalid(
        `instruction policy ${policy.sourceRef.id} (${policy.instructionClass}) must use ${expected}`);
    switch (policy.instructionClass) {
        case "platform-invariant":
        case "runtime-contract":
            if (policy.strength !== "non-overridable" || policy.overrideRule !== "never") {
                reject("non-overridable/never");
            }
            break;
        case "external-data":
            if (policy.strength !== "none" || policy.overrideRule !== "not-applicable") reject("none/not-applicable");
            break;
        case "platform-default":
            if (policy.strength !== "recommendation" || policy.overrideRule !== "higher-priority") {
                reject("recommendation/higher-priority");
            }
            break;
        case "current-user-task":
            if (policy.strength !== "mandatory" || policy.overrideRule !== "never") reject("mandatory/never");
            break;
        case "project-policy":
            if (policy.strength === "mandatory") {
                if (policy.overrideRule !== "never" && policy.overrideRule !== "explicit-user-waiver") {
                    reject("never or explicit-user-waiver for mandatory rules");
                }
            } else if (policy.strength === "recommendation" || policy.strength === "guidance") {
                if (policy.overrideRule !== "higher-priority") reject("higher-priority for non-mandatory rules");
            } else {
                reject("mandatory, recommendation or guidance");
            }
            break;
        case "user-preference":
        case "optional-skill":
            if (policy.strength !== "guidance" || policy.overrideRule !== "higher-priority") {
                reject("guidance/higher-priority");
            }
            break;
    }
}

const registeredClasses = new Set<InstructionContributionPolicy["instructionClass"]>([
    "project-policy", "user-preference", "optional-skill",
]);

function arrayOfStrings(value: unknown, label: string, maxItems: number): string[] | undefined {
    if (value === undefined) return undefined;
    if (!Array.isArray(value) || value.length > maxItems) invalid(`${label} must be an array of at most ${maxItems} strings`);
    return value.map(entry => {
        if (typeof entry !== "string" || entry.length === 0 || entry.length > 1024) invalid(`${label} entries must be bounded strings`);
        return entry;
    });
}

interface NormalizedTaskContext {
    readonly taskKinds: readonly string[];
    readonly effects: readonly string[];
    readonly changedPaths: readonly string[];
    readonly projectId?: string;
    readonly worktreeId?: string;
    readonly pathPrefix?: string;
}

function normalizeTaskContext(context: ComposeTaskContext): NormalizedTaskContext {
    if (context === null || typeof context !== "object" || Array.isArray(context)) invalid("taskContext must be an object");
    const optionalString = (key: "projectId" | "worktreeId" | "pathPrefix"): string | undefined => {
        const value = context[key];
        if (value === undefined) return undefined;
        if (typeof value !== "string" || value.length === 0 || value.length > 1024) invalid(`taskContext.${key} must be a bounded string`);
        return value;
    };
    return {
        taskKinds: arrayOfStrings(context.taskKinds, "taskContext.taskKinds", 32) ?? [],
        effects: arrayOfStrings(context.effects, "taskContext.effects", 32) ?? [],
        changedPaths: arrayOfStrings(context.changedPaths, "taskContext.changedPaths", 1024) ?? [],
        ...(optionalString("projectId") === undefined ? {} : { projectId: optionalString("projectId")! }),
        ...(optionalString("worktreeId") === undefined ? {} : { worktreeId: optionalString("worktreeId")! }),
        ...(optionalString("pathPrefix") === undefined ? {} : { pathPrefix: optionalString("pathPrefix")! }),
    };
}

function normalizePath(value: string): string {
    const normalized = value.replace(/\\/gu, "/");
    return normalized.endsWith("/") ? normalized.slice(0, -1) : normalized;
}

function pathUnder(prefix: string, path: string): boolean {
    const base = normalizePath(prefix);
    const candidate = normalizePath(path);
    return candidate === base || candidate.startsWith(base + "/");
}

function intersects(left: readonly string[], right: readonly string[]): boolean {
    return left.some(entry => right.includes(entry));
}

interface Applicability {
    readonly applicable: boolean;
    readonly reasonCode: string;
}

function applicability(policy: InstructionContributionPolicy, context: NormalizedTaskContext): Applicability {
    const { scope, appliesWhen } = policy;
    if (scope.projectId !== undefined && scope.projectId !== context.projectId) {
        return { applicable: false, reasonCode: "scope-project-mismatch" };
    }
    if (scope.worktreeId !== undefined && scope.worktreeId !== context.worktreeId) {
        return { applicable: false, reasonCode: "scope-worktree-mismatch" };
    }
    if (scope.taskKinds !== undefined && !intersects(scope.taskKinds, context.taskKinds)) {
        return { applicable: false, reasonCode: "scope-task-kind-mismatch" };
    }
    if (scope.pathPrefix !== undefined) {
        const matchesPrefix = context.pathPrefix !== undefined && pathUnder(scope.pathPrefix, context.pathPrefix);
        const matchesChange = context.changedPaths.some(path => pathUnder(scope.pathPrefix!, path));
        if (!matchesPrefix && !matchesChange) return { applicable: false, reasonCode: "scope-path-mismatch" };
    }
    // 目标未绑定则无法证明该规则命中本任务，按不适用处理，但仍保留记录。
    if (scope.targetRef !== undefined) return { applicable: false, reasonCode: "scope-target-unbound" };

    if (appliesWhen.taskKinds !== undefined && !intersects(appliesWhen.taskKinds, context.taskKinds)) {
        return { applicable: false, reasonCode: "applies-when-task-kind-mismatch" };
    }
    if (appliesWhen.effects !== undefined && !intersects(appliesWhen.effects, context.effects)) {
        return { applicable: false, reasonCode: "applies-when-effect-mismatch" };
    }
    if (appliesWhen.changedPaths !== undefined &&
        !appliesWhen.changedPaths.some(declared => context.changedPaths.some(path => pathUnder(declared, path)))) {
        return { applicable: false, reasonCode: "applies-when-path-mismatch" };
    }
    return { applicable: true, reasonCode: "applicable" };
}

function assertSourceDeclared(
    policy: InstructionContributionPolicy, spec: InstructionSectionSpec, label: string,
): void {
    if (!spec.requestRefs.some(reference => reference.id === policy.sourceRef.id)) {
        missingPolicy(`${label} source ${policy.sourceRef.id} is not declared as an instruction source in the composition request`);
    }
}

/** 解析全部已登记指令策略；返回逐策略记录、逐段决定和被排除来源。 */
export function resolveInstructions(input: {
    readonly policies: ReadonlyMap<InstructionContributionPolicy, ImmutableReference>;
    readonly request: PromptCompositionRequestV2;
    readonly taskContext: ComposeTaskContext;
    readonly sections: readonly ComposeSectionInput[];
}): InstructionResolutionOutcome {
    const context = normalizeTaskContext(input.taskContext);
    const byRef = new Map<string, { policy: InstructionContributionPolicy; policyRef: ImmutableReference }>();
    for (const [policy, policyRef] of input.policies) {
        validateContract("InstructionContributionPolicy", policy);
        validateContract("ImmutableReference", policyRef);
        if (!registeredClasses.has(policy.instructionClass)) {
            invalid(`instruction class ${policy.instructionClass} cannot be registered by a caller`);
        }
        assertPolicyInvariant(policy);
        const key = refKey(policyRef);
        if (byRef.has(key)) invalid(`instruction policy ${policyRef.id} is supplied twice`);
        byRef.set(key, { policy, policyRef });
    }

    const requestRefs: ImmutableReference[] = input.request.instructionPolicyRefs;
    const requestKeys: string[] = [];
    for (const reference of requestRefs) {
        const key = refKey(reference);
        if (requestKeys.includes(key)) invalid(`instructionPolicyRefs contains duplicate ${reference.id}`);
        requestKeys.push(key);
    }
    if (requestKeys.length !== byRef.size || requestKeys.some(key => !byRef.has(key))) {
        invalid("request.instructionPolicyRefs must match the supplied instruction policies one-to-one, without gaps or extras");
    }

    const boundBySection = new Map<string, { policy: InstructionContributionPolicy; policyRef: ImmutableReference }>();
    const decisionByPolicy = new Map<string, InstructionDecision>();
    const excluded: Array<{ sourceRef: string; reason: string }> = [];
    const decisions: InstructionDecision[] = [];

    for (const section of input.sections) {
        if (!isInstructionRole(section.role)) continue;
        const spec = sectionSpec(section.role, input.request);
        const matches = [...byRef.values()].filter(entry => section.sourceRefs.includes(entry.policy.sourceRef.id));
        if (matches.length === 0) {
            missingPolicy(`section ${section.id} (${section.role}) has no explicit bound instruction policy`);
        }
        if (matches.length > 1) invalid(`section ${section.id} is bound to more than one instruction policy`);
        const match = matches[0];
        if (match.policy.instructionClass !== spec.instructionClass) {
            invalid(`section ${section.id} role ${section.role} cannot carry instruction class ${match.policy.instructionClass}`);
        }
        assertSourceDeclared(match.policy, spec, `section ${section.id}`);
        const key = refKey(match.policyRef);
        if (boundBySection.has(section.id) || [...decisionByPolicy.values()].some(decision => decision.policyRef.id === match.policyRef.id)) {
            invalid(`instruction policy ${match.policyRef.id} is bound to more than one section`);
        }
        boundBySection.set(section.id, match);
        const verdict = applicability(match.policy, context);
        const entry: InstructionResolutionRecord["entries"][number] = {
            sourceRef: { ...match.policy.sourceRef },
            policyRef: { ...match.policyRef },
            instructionClass: match.policy.instructionClass,
            strength: match.policy.strength,
            applicable: verdict.applicable,
            disposition: verdict.applicable ? "included" : "not-applicable",
            reasonCode: verdict.reasonCode,
        };
        const decision: InstructionDecision = {
            section,
            policy: match.policy,
            policyRef: match.policyRef,
            applicable: verdict.applicable,
            disposition: entry.disposition,
            entry,
        };
        decisionByPolicy.set(key, decision);
        decisions.push(decision);
        if (!verdict.applicable) excluded.push({ sourceRef: section.id, reason: "instruction-not-applicable" });
    }

    for (const { policy, policyRef } of byRef.values()) {
        if (!decisionByPolicy.has(refKey(policyRef))) {
            invalid(`instruction policy ${policyRef.id} is not bound to any supplied contribution section`);
        }
    }

    // 请求声明的每个项目/偏好/skill 来源都必须有策略与正文；缺一即拒绝，不从正文猜分类。
    for (const role of Object.keys(instructionSections) as InstructionSectionRole[]) {
        const spec = sectionSpec(role, input.request);
        const seen = new Set<string>();
        for (const reference of spec.requestRefs) {
            if (!seen.add(reference.id + "\u0000" + reference.digest)) invalid(`duplicate instruction source ${reference.id}`);
            const match = [...byRef.values()].find(entry => entry.policy.sourceRef.id === reference.id);
            if (match === undefined || match.policy.instructionClass !== spec.instructionClass ||
                match.policy.sourceRef.digest !== reference.digest) {
                missingPolicy(`request declares ${role} source ${reference.id} without a bound ${spec.instructionClass} policy`);
            }
        }
    }

    // 同级、同范围、同适用条件的多个 mandatory 规则无法同时满足时阻断，不按顺序挑一条。
    const mandatoryGroups = new Map<string, InstructionContributionPolicy[]>();
    for (const decision of decisions) {
        if (!decision.applicable || decision.policy.strength !== "mandatory") continue;
        const key = canonicalize({
            scope: decision.policy.scope,
            appliesWhen: decision.policy.appliesWhen,
        });
        const group = mandatoryGroups.get(key) ?? [];
        group.push(decision.policy);
        mandatoryGroups.set(key, group);
    }
    for (const group of mandatoryGroups.values()) {
        if (group.length > 1) {
            const sources = group.map(policy => policy.sourceRef.id).sort();
            throw new ContractError("PromptRuleConflict",
                `mandatory instruction conflict between ${sources.join(", ")}; the affected action is blocked until it is resolved`);
        }
    }

    const entries = requestRefs.map(reference => decisionByPolicy.get(refKey(reference))!.entry);
    const resolution: InstructionResolutionRecord = {
        policyVersion: "chipdeck-instruction-resolution@1",
        entries,
        conflicts: [],
    };
    return { resolution, decisions, excluded };
}
