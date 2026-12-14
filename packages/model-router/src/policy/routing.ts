// AP09.09 证据驱动路由：版本化 RoleModelPolicy 只接受固定 typed 触发证据与已发布角色绑定，
// ModelRoutingDecision 在首次 dispatch 前记录；同一 operation 只读重放，不重新路由或重复预留。

import { createHash } from "node:crypto";
import { ContractError, canonicalize } from "../../../contracts/src/index.ts";
import type { ImmutableReference } from "../../../contracts/src/index.ts";

export type ModelRole = "main" | "worker" | "reviewer" | "retriever" | "embedding" | "judge";
export type RoutingWorkflow = "single" | "cascade" | "critique";
export type RoutingTrigger = "task-classification" | "required-capability" | "settled-failure-evidence";
export type UpgradeTrigger = "user-selection" | "retry-exhausted" | "capability-missing" | "evidence-failed";
export type AttemptOutcome = "completed" | "failed" | "cancelled" | "unknown";

export interface RoleBinding {
    readonly configurationRef: ImmutableReference;
    readonly parameterOverlayRef?: ImmutableReference;
    readonly requiredCapabilities: readonly string[];
}

export interface ModelRoutingRule {
    readonly id: string;
    readonly revision: number;
    readonly order: number;
    readonly workflow: RoutingWorkflow;
    readonly trigger: RoutingTrigger;
    readonly evidenceRequirementRef: ImmutableReference;
    readonly roleRefs: readonly ImmutableReference[];
    readonly maxAdditionalCalls: number;
    readonly budgetScopeRef: ImmutableReference;
}

export interface RoleUpgrade {
    readonly fromRole: ModelRole;
    readonly toConfigurationRef: ImmutableReference;
    readonly trigger: UpgradeTrigger;
    readonly maxAdditionalCalls: number;
    readonly budgetScopeRef: ImmutableReference;
    readonly permissionScopeRef: ImmutableReference;
}

export interface RoleModelPolicy {
    readonly id: string;
    readonly revision: number;
    readonly digest: string;
    readonly scope: Readonly<{ rootId: string; projectId?: string; taskRunId?: string }>;
    readonly bindings: Readonly<Partial<Record<ModelRole, RoleBinding>>>;
    readonly routingRules: readonly ModelRoutingRule[];
    readonly upgrades: readonly RoleUpgrade[];
}

export interface ModelRoutingDecision {
    readonly id: string;
    readonly operationId: string;
    readonly policyRef: ImmutableReference;
    readonly policyDigest: string;
    readonly matchedRuleRef?: ImmutableReference;
    readonly workflow: RoutingWorkflow;
    readonly reasonEvidenceRefs: readonly ImmutableReference[];
    readonly candidateSelectionRefs: readonly ImmutableReference[];
    readonly skippedCandidateRefs: readonly ImmutableReference[];
    readonly outcome: "selected" | "no-match" | "blocked";
}

export interface RoutingEvidence {
    readonly trigger: RoutingTrigger;
    readonly workflow: RoutingWorkflow;
    readonly evidenceRef: ImmutableReference;
    readonly settledOutcome?: AttemptOutcome;
    readonly requiredCapabilities?: readonly string[];
}

export interface RoutingDecisionRequest {
    readonly id: string;
    readonly operationId: string;
    readonly evidence: RoutingEvidence;
}

export interface UpgradeRequest {
    readonly fromRole: ModelRole;
    readonly trigger: Exclude<UpgradeTrigger, "user-selection">;
    readonly attemptOutcome: AttemptOutcome;
    readonly failureEvidenceRef: ImmutableReference;
    readonly requestedCalls: number;
    readonly parentBudget: Readonly<{ tokensRemaining: number; callsRemaining: number }>;
    readonly newOperationId: string;
}

export interface UpgradePlan {
    readonly operationId: string;
    readonly failureEvidenceRef: ImmutableReference;
    readonly toConfigurationRef: ImmutableReference;
    readonly trigger: UpgradeTrigger;
    readonly calls: number;
    readonly budgetScopeRef: ImmutableReference;
    readonly permissionScopeRef: ImmutableReference;
}

const roles: readonly string[] = ["main", "worker", "reviewer", "retriever", "embedding", "judge"];
const workflows: readonly string[] = ["single", "cascade", "critique"];
const triggers: readonly string[] = ["task-classification", "required-capability", "settled-failure-evidence"];
const upgradeTriggers: readonly string[] = ["user-selection", "retry-exhausted", "capability-missing", "evidence-failed"];
const outcomes: readonly string[] = ["completed", "failed", "cancelled", "unknown"];

function invalid(message: string): never {
    throw new ContractError("InvalidInput", message);
}

function text(value: unknown, label: string): string {
    if (typeof value !== "string" || value.trim().length === 0) invalid(`${label} must be a non-empty string`);
    return value;
}

function count(value: unknown, label: string): number {
    if (!Number.isSafeInteger(value) || (value as number) <= 0) invalid(`${label} must be a positive integer`);
    return value as number;
}

function role(value: unknown, label: string): ModelRole {
    if (typeof value !== "string" || !roles.includes(value)) invalid(`${label} is not a typed model role`);
    return value as ModelRole;
}

function reference(value: unknown, label: string): ImmutableReference {
    if (value === null || typeof value !== "object" || Array.isArray(value)) invalid(`${label} must be an immutable reference`);
    const ref = value as Record<string, unknown>;
    return Object.freeze({
        id: text(ref.id, `${label}.id`),
        version: text(ref.version, `${label}.version`),
        digest: text(ref.digest, `${label}.digest`),
    });
}

function referenceKey(ref: ImmutableReference): string {
    return ref.id + "\u0000" + ref.version + "\u0000" + ref.digest;
}

function digestOf(value: unknown): string {
    return createHash("sha256").update(canonicalize(value), "utf8").digest("hex");
}

function exactKeys(value: Record<string, unknown>, allowed: readonly string[], label: string): void {
    for (const key of Object.keys(value)) {
        if (!allowed.includes(key)) invalid(`${label} rejects unknown field ${key}`);
    }
}

interface PolicyInput {
    readonly id: string;
    readonly revision: number;
    readonly scope: { rootId: string; projectId?: string; taskRunId?: string };
    readonly bindings: Partial<Record<ModelRole, RoleBinding>>;
    readonly routingRules?: readonly ModelRoutingRule[];
    readonly upgrades?: readonly RoleUpgrade[];
}

function binding(value: unknown, label: string): RoleBinding {
    if (value === null || typeof value !== "object" || Array.isArray(value)) invalid(`${label} must be a role binding`);
    const record = value as Record<string, unknown>;
    exactKeys(record, ["configurationRef", "parameterOverlayRef", "requiredCapabilities"], label);
    const capabilities = record.requiredCapabilities;
    if (!Array.isArray(capabilities) || capabilities.some((item) => typeof item !== "string" || item.length === 0)) {
        invalid(`${label}.requiredCapabilities must be a string array`);
    }
    return Object.freeze({
        configurationRef: reference(record.configurationRef, `${label}.configurationRef`),
        ...(record.parameterOverlayRef === undefined
            ? {} : { parameterOverlayRef: reference(record.parameterOverlayRef, `${label}.parameterOverlayRef`) }),
        requiredCapabilities: Object.freeze([...(capabilities as string[])]),
    });
}

function rule(value: unknown, bindingRefs: ReadonlySet<string>, index: number): ModelRoutingRule {
    if (value === null || typeof value !== "object" || Array.isArray(value)) invalid(`routingRules[${index}] must be an object`);
    const record = value as Record<string, unknown>;
    exactKeys(record, ["id", "revision", "order", "workflow", "trigger", "evidenceRequirementRef", "roleRefs",
        "maxAdditionalCalls", "budgetScopeRef"], `routingRules[${index}]`);
    if (typeof record.workflow !== "string" || !workflows.includes(record.workflow)) {
        invalid(`routingRules[${index}].workflow is not a typed workflow`);
    }
    if (typeof record.trigger !== "string" || !triggers.includes(record.trigger)) {
        invalid(`routingRules[${index}].trigger is not a typed trigger`);
    }
    const roleRefs = record.roleRefs;
    if (!Array.isArray(roleRefs) || roleRefs.length === 0) invalid(`routingRules[${index}].roleRefs must be non-empty`);
    const refs = roleRefs.map((item, at) => reference(item, `routingRules[${index}].roleRefs[${at}]`));
    for (const ref of refs) {
        if (!bindingRefs.has(referenceKey(ref))) invalid(`routingRules[${index}] references an unpublished role binding`);
    }
    return Object.freeze({
        id: text(record.id, `routingRules[${index}].id`),
        revision: count(record.revision, `routingRules[${index}].revision`),
        order: count(record.order, `routingRules[${index}].order`),
        workflow: record.workflow as RoutingWorkflow,
        trigger: record.trigger as RoutingTrigger,
        evidenceRequirementRef: reference(record.evidenceRequirementRef, `routingRules[${index}].evidenceRequirementRef`),
        roleRefs: Object.freeze(refs),
        maxAdditionalCalls: count(record.maxAdditionalCalls, `routingRules[${index}].maxAdditionalCalls`),
        budgetScopeRef: reference(record.budgetScopeRef, `routingRules[${index}].budgetScopeRef`),
    });
}

function upgrade(value: unknown, bindings: Readonly<Partial<Record<ModelRole, RoleBinding>>>, index: number): RoleUpgrade {
    if (value === null || typeof value !== "object" || Array.isArray(value)) invalid(`upgrades[${index}] must be an object`);
    const record = value as Record<string, unknown>;
    exactKeys(record, ["fromRole", "toConfigurationRef", "trigger", "maxAdditionalCalls", "budgetScopeRef",
        "permissionScopeRef"], `upgrades[${index}]`);
    const fromRole = role(record.fromRole, `upgrades[${index}].fromRole`);
    if (bindings[fromRole] === undefined) invalid(`upgrades[${index}] starts from an unpublished role`);
    if (typeof record.trigger !== "string" || !upgradeTriggers.includes(record.trigger)) {
        invalid(`upgrades[${index}].trigger is not a typed upgrade trigger`);
    }
    return Object.freeze({
        fromRole,
        toConfigurationRef: reference(record.toConfigurationRef, `upgrades[${index}].toConfigurationRef`),
        trigger: record.trigger as UpgradeTrigger,
        maxAdditionalCalls: count(record.maxAdditionalCalls, `upgrades[${index}].maxAdditionalCalls`),
        budgetScopeRef: reference(record.budgetScopeRef, `upgrades[${index}].budgetScopeRef`),
        permissionScopeRef: reference(record.permissionScopeRef, `upgrades[${index}].permissionScopeRef`),
    });
}

/** 发布一个 RoleModelPolicy revision；未知规则/触发器/未发布绑定引用一律拒绝。 */
export function publishRoleModelPolicy(input: PolicyInput): RoleModelPolicy {
    if (input === null || typeof input !== "object" || Array.isArray(input)) invalid("role model policy input is required");
    const id = text(input.id, "policy id");
    const revision = count(input.revision, "policy revision");
    if (input.scope === null || typeof input.scope !== "object") invalid("policy scope is required");
    const rootId = text(input.scope.rootId, "policy scope.rootId");
    const scope = Object.freeze({
        rootId,
        ...(input.scope.projectId === undefined ? {} : { projectId: text(input.scope.projectId, "policy scope.projectId") }),
        ...(input.scope.taskRunId === undefined ? {} : { taskRunId: text(input.scope.taskRunId, "policy scope.taskRunId") }),
    });
    if (input.bindings === null || typeof input.bindings !== "object" || Array.isArray(input.bindings)) {
        invalid("policy bindings are required");
    }
    const bindings: Partial<Record<ModelRole, RoleBinding>> = {};
    for (const [key, value] of Object.entries(input.bindings)) {
        const name = role(key, `policy binding ${key}`);
        if (value !== undefined) bindings[name] = binding(value, `policy binding ${key}`);
    }
    if (Object.keys(bindings).length === 0) invalid("policy requires at least one published role binding");
    const bindingRefs = new Set(Object.values(bindings).map((item) => referenceKey(item.configurationRef)));
    const rules = (input.routingRules ?? []).map((item, index) => rule(item, bindingRefs, index));
    const ruleIds = new Set(rules.map((item) => item.id));
    if (ruleIds.size !== rules.length) invalid("routing rule ids must be unique");
    const orders = new Set(rules.map((item) => item.order));
    if (orders.size !== rules.length) invalid("routing rule order values must be unique");
    rules.sort((left, right) => left.order - right.order);
    const upgrades = (input.upgrades ?? []).map((item, index) => upgrade(item, bindings, index));
    const base = { id, revision, scope, bindings, routingRules: rules, upgrades };
    return Object.freeze({ ...base, digest: digestOf(base) });
}

function ruleRef(item: ModelRoutingRule): ImmutableReference {
    return Object.freeze({ id: item.id, version: `revision-${item.revision}`, digest: digestOf(item) });
}

function decisionRefs(items: readonly ImmutableReference[]): readonly ImmutableReference[] {
    return Object.freeze([...items]);
}

/** 在 prepare 阶段按有序规则匹配；task-classification 只给工作流建议，不证明任务完成。 */
export function decideRouting(policy: RoleModelPolicy, request: RoutingDecisionRequest): ModelRoutingDecision {
    const id = text(request.id, "routing decision id");
    const operationId = text(request.operationId, "routing decision operationId");
    const evidence = request.evidence;
    if (evidence === null || typeof evidence !== "object") invalid("routing evidence is required");
    if (typeof evidence.trigger !== "string" || !triggers.includes(evidence.trigger)) {
        invalid("routing evidence trigger is not typed");
    }
    if (typeof evidence.workflow !== "string" || !workflows.includes(evidence.workflow)) {
        invalid("routing evidence workflow is not typed");
    }
    const evidenceRef = reference(evidence.evidenceRef, "routing evidence ref");
    if (evidence.settledOutcome !== undefined && !outcomes.includes(evidence.settledOutcome)) {
        invalid("routing evidence settledOutcome is not typed");
    }
    const policyRef = Object.freeze({ id: policy.id, version: `revision-${policy.revision}`, digest: policy.digest });
    const base = { id, operationId, policyRef, policyDigest: policy.digest, workflow: evidence.workflow };
    for (const candidate of policy.routingRules) {
        if (candidate.trigger !== evidence.trigger || candidate.workflow !== evidence.workflow) continue;
        if (candidate.trigger === "settled-failure-evidence" && evidence.settledOutcome !== "failed") {
            return Object.freeze({ ...base, matchedRuleRef: ruleRef(candidate), reasonEvidenceRefs: decisionRefs([evidenceRef]),
                candidateSelectionRefs: decisionRefs([]),
                skippedCandidateRefs: decisionRefs(candidate.roleRefs), outcome: "blocked" });
        }
        const selected: ImmutableReference[] = [];
        const skipped: ImmutableReference[] = [];
        for (const ref of candidate.roleRefs) {
            const entry = Object.entries(policy.bindings).find(([, item]) => item !== undefined &&
                referenceKey(item.configurationRef) === referenceKey(ref));
            const missing = candidate.trigger === "required-capability"
                ? (evidence.requiredCapabilities ?? []).filter((capability) =>
                    !(entry?.[1]?.requiredCapabilities ?? []).includes(capability))
                : [];
            if (entry !== undefined && missing.length === 0) selected.push(entry[1].configurationRef);
            else skipped.push(ref);
        }
        if (selected.length === 0) {
            return Object.freeze({ ...base, matchedRuleRef: ruleRef(candidate), reasonEvidenceRefs: decisionRefs([evidenceRef]),
                candidateSelectionRefs: decisionRefs([]), skippedCandidateRefs: decisionRefs(skipped), outcome: "blocked" });
        }
        return Object.freeze({ ...base, matchedRuleRef: ruleRef(candidate), reasonEvidenceRefs: decisionRefs([evidenceRef]),
            candidateSelectionRefs: decisionRefs(selected), skippedCandidateRefs: decisionRefs(skipped), outcome: "selected" });
    }
    return Object.freeze({ ...base, reasonEvidenceRefs: decisionRefs([evidenceRef]),
        candidateSelectionRefs: decisionRefs([]), skippedCandidateRefs: decisionRefs([]), outcome: "no-match" });
}

/** 首次 dispatch 前的决策记录：同一 operation 只读重放，不重新路由或重复预留。 */
export interface RoutingDecisionJournal {
    commit(decision: ModelRoutingDecision): void;
    replay(operationId: string, policyDigest?: string): ModelRoutingDecision;
    invalidate(policyId?: string): number;
}

export function createRoutingDecisionJournal(): RoutingDecisionJournal {
    const decisions = new Map<string, ModelRoutingDecision>();
    return Object.freeze({
        commit(decision: ModelRoutingDecision): void {
            if (decisions.has(decision.operationId)) {
                throw new ContractError("OperationConflict", `routing decision for ${decision.operationId} is already recorded`);
            }
            decisions.set(decision.operationId, Object.freeze({ ...decision }));
        },
        replay(operationId: string, policyDigest?: string): ModelRoutingDecision {
            const decision = decisions.get(operationId);
            if (decision === undefined) throw new ContractError("InvalidInput", `no routing decision for ${operationId}`);
            if (policyDigest !== undefined && decision.policyDigest !== policyDigest) {
                throw new ContractError("OperationConflict", "routing decision policy digest changed; prepare again");
            }
            return decision;
        },
        invalidate(policyId?: string): number {
            let dropped = 0;
            for (const [operationId, decision] of decisions) {
                if (policyId === undefined || decision.policyRef.id === policyId) {
                    decisions.delete(operationId);
                    dropped += 1;
                }
            }
            return dropped;
        },
    });
}

/** 升级只在上一尝试确定失败结束后发生；unknown/cancelled 不重放，预算/调用上限取交集。 */
export function planUpgrade(policy: RoleModelPolicy, request: UpgradeRequest): UpgradePlan {
    const operationId = text(request.newOperationId, "upgrade newOperationId");
    const fromRole = role(request.fromRole, "upgrade fromRole");
    if (request.attemptOutcome === "unknown") {
        throw new ContractError("ResultUnknown", "unknown attempt must be reconciled before an upgrade");
    }
    if (request.attemptOutcome !== "failed") {
        throw new ContractError("OperationConflict", "upgrade requires a settled failed attempt");
    }
    const trigger: string = request.trigger;
    if (!upgradeTriggers.includes(trigger) || trigger === "user-selection") {
        invalid("upgrade trigger must be a fixed evidence trigger");
    }
    const failureEvidenceRef = reference(request.failureEvidenceRef, "upgrade failureEvidenceRef");
    const requested = count(request.requestedCalls, "upgrade requestedCalls");
    const tokensRemaining = request.parentBudget?.tokensRemaining;
    const callsRemaining = request.parentBudget?.callsRemaining;
    if (!Number.isSafeInteger(tokensRemaining) || (tokensRemaining as number) < 0) invalid("parent token budget must be non-negative");
    if (!Number.isSafeInteger(callsRemaining) || (callsRemaining as number) < 0) invalid("parent call budget must be non-negative");
    const candidate = policy.upgrades.find((item) => item.fromRole === fromRole && item.trigger === request.trigger);
    if (candidate === undefined) throw new ContractError("CapabilityUnsupported", "policy has no upgrade for this role and trigger");
    if (requested > candidate.maxAdditionalCalls || requested > (callsRemaining as number)) {
        throw new ContractError("BudgetExhausted", "upgrade call limit is exhausted");
    }
    if ((tokensRemaining as number) === 0) throw new ContractError("BudgetExhausted", "parent token budget is exhausted");
    return Object.freeze({
        operationId,
        failureEvidenceRef,
        toConfigurationRef: candidate.toConfigurationRef,
        trigger: candidate.trigger,
        calls: requested,
        budgetScopeRef: candidate.budgetScopeRef,
        permissionScopeRef: candidate.permissionScopeRef,
    });
}

export interface RollbackInput {
    readonly revision: number;
    readonly revokeRoles?: readonly ModelRole[];
}

/** 回滚生成新 revision，只移除角色/规则、不恢复历史撤权，也不改写已记录决策。 */
export function rollbackRoleModelPolicy(policy: RoleModelPolicy, input: RollbackInput): RoleModelPolicy {
    const revision = count(input.revision, "rollback revision");
    if (revision <= policy.revision) invalid("rollback revision must advance");
    const revoked = new Set((input.revokeRoles ?? []).map((item, index) => role(item, `rollback revokeRoles[${index}]`)));
    const bindings: Partial<Record<ModelRole, RoleBinding>> = {};
    for (const [key, value] of Object.entries(policy.bindings)) {
        if (value !== undefined && !revoked.has(key as ModelRole)) bindings[key as ModelRole] = value;
    }
    if (Object.keys(bindings).length === 0) invalid("rollback would revoke every role binding");
    const bindingRefs = new Set(Object.values(bindings).map((item) => referenceKey(item.configurationRef)));
    const routingRules = policy.routingRules
        .map((item) => Object.freeze({ ...item, roleRefs: decisionRefs(item.roleRefs.filter((ref) => bindingRefs.has(referenceKey(ref)))) }))
        .filter((item) => item.roleRefs.length > 0);
    if (routingRules.length !== policy.routingRules.length) invalid("rollback would leave routing rules without published bindings");
    const upgrades = policy.upgrades.filter((item) => bindings[item.fromRole] !== undefined);
    const base = { id: policy.id, revision, scope: policy.scope, bindings, routingRules, upgrades };
    return Object.freeze({ ...base, digest: digestOf(base) });
}
