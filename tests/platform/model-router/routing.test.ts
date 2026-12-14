import assert from "node:assert/strict";
import { test } from "node:test";
import {
    createRoutingDecisionJournal, decideRouting, planUpgrade, publishRoleModelPolicy, rollbackRoleModelPolicy,
} from "../../../packages/model-router/src/policy/routing.ts";
import type { ModelRoutingRule, RoleBinding, RoleModelPolicy } from "../../../packages/model-router/src/policy/routing.ts";

function ref(n: number) {
    return { id: `00000000-0000-4000-8000-${n.toString(16).padStart(12, "0")}`, version: "1.0.0", digest: `sha-${n}` };
}

function binding(n: number, capabilities: string[] = []): RoleBinding {
    return { configurationRef: ref(n), requiredCapabilities: capabilities };
}

function rule(n: number, overrides: Partial<ModelRoutingRule> = {}): ModelRoutingRule {
    return {
        id: `rule-${n}`, revision: 1, order: n, workflow: "single", trigger: "task-classification",
        evidenceRequirementRef: ref(100 + n), roleRefs: [ref(1)], maxAdditionalCalls: 2, budgetScopeRef: ref(200),
        ...overrides,
    };
}

function policy(overrides: Partial<Parameters<typeof publishRoleModelPolicy>[0]> = {}): RoleModelPolicy {
    return publishRoleModelPolicy({
        id: "role-policy", revision: 3, scope: { rootId: "root-1" },
        bindings: { main: binding(1), worker: binding(2), reviewer: binding(3) },
        routingRules: [rule(1, { roleRefs: [ref(1), ref(2)] })],
        ...overrides,
    });
}

test("AP09.09 policy publication only accepts typed rules and published bindings", () => {
    const published = policy();
    assert.equal(published.routingRules[0].trigger, "task-classification");
    assert.equal(published.digest, policy().digest);
    assert.notEqual(policy({ revision: 4 }).digest, published.digest);
    assert.throws(() => policy({ routingRules: [rule(1, { trigger: "model-self-score" as never })] }), /not a typed trigger/);
    assert.throws(() => policy({ routingRules: [rule(1, { roleRefs: [ref(9)] })] }), /unpublished role binding/);
    const endpointRule = { ...rule(1), endpoint: "https://evil.example" } as unknown as ModelRoutingRule;
    assert.throws(() => policy({ routingRules: [endpointRule] }), /rejects unknown field endpoint/);
});

test("AP09.09 ordered rules pick one match and skip candidates missing required capabilities", () => {
    const ordered = policy({
        bindings: { main: binding(1, ["tools"]), worker: binding(2) },
        routingRules: [
            rule(2, { roleRefs: [ref(1)], trigger: "required-capability" }),
            rule(1, { roleRefs: [ref(1), ref(2)], trigger: "required-capability" }),
        ],
    });
    const decision = decideRouting(ordered, {
        id: "decision-1", operationId: "op-1",
        evidence: { trigger: "required-capability", workflow: "single", evidenceRef: ref(300), requiredCapabilities: ["tools"] },
    });
    assert.equal(decision.outcome, "selected");
    assert.equal(decision.matchedRuleRef?.id, "rule-1");
    assert.deepEqual(decision.candidateSelectionRefs.map((item) => item.id), [ref(1).id]);
    assert.deepEqual(decision.skippedCandidateRefs.map((item) => item.id), [ref(2).id]);
    const blocked = decideRouting(ordered, {
        id: "decision-2", operationId: "op-2",
        evidence: { trigger: "required-capability", workflow: "single", evidenceRef: ref(301), requiredCapabilities: ["vision"] },
    });
    assert.equal(blocked.outcome, "blocked");
    assert.deepEqual(blocked.candidateSelectionRefs, []);
    const noMatch = decideRouting(ordered, {
        id: "decision-3", operationId: "op-3",
        evidence: { trigger: "settled-failure-evidence", workflow: "critique", evidenceRef: ref(302) },
    });
    assert.equal(noMatch.outcome, "no-match");
});

test("AP09.09 settled-failure evidence only upgrades after a confirmed failed attempt", () => {
    const failed = policy({ routingRules: [rule(1, { trigger: "settled-failure-evidence", roleRefs: [ref(3)] })] });
    const selected = decideRouting(failed, {
        id: "decision-1", operationId: "op-1",
        evidence: { trigger: "settled-failure-evidence", workflow: "single", evidenceRef: ref(310), settledOutcome: "failed" },
    });
    assert.equal(selected.outcome, "selected");
    for (const outcome of ["unknown", "cancelled", "completed"] as const) {
        const blocked = decideRouting(failed, {
            id: `decision-${outcome}`, operationId: `op-${outcome}`,
            evidence: { trigger: "settled-failure-evidence", workflow: "single", evidenceRef: ref(311), settledOutcome: outcome },
        });
        assert.equal(blocked.outcome, "blocked");
        assert.deepEqual(blocked.candidateSelectionRefs, []);
    }
});

test("AP09.09 decision journal replays the original decision read-only", () => {
    const first = policy();
    const decision = decideRouting(first, {
        id: "decision-1", operationId: "op-1",
        evidence: { trigger: "task-classification", workflow: "single", evidenceRef: ref(320) },
    });
    const journal = createRoutingDecisionJournal();
    journal.commit(decision);
    assert.throws(() => journal.commit(decision), /already recorded/);
    const replayed = journal.replay("op-1", first.digest);
    assert.deepEqual(replayed, decision);
    assert.throws(() => journal.replay("op-1", policy({ revision: 5 }).digest), /policy digest changed/);
    assert.throws(() => journal.replay("op-missing"), /no routing decision/);
    assert.equal(journal.invalidate("role-policy"), 1);
    assert.throws(() => journal.replay("op-1"), /no routing decision/);
});

test("AP09.09 upgrades require settled failure and stay inside policy and parent budgets", () => {
    const base = policy({
        upgrades: [{
            fromRole: "main", toConfigurationRef: ref(3), trigger: "evidence-failed",
            maxAdditionalCalls: 2, budgetScopeRef: ref(400), permissionScopeRef: ref(401),
        }],
    });
    const request = {
        fromRole: "main" as const, trigger: "evidence-failed" as const, attemptOutcome: "failed" as const,
        failureEvidenceRef: ref(410), requestedCalls: 2,
        parentBudget: { tokensRemaining: 100, callsRemaining: 5 }, newOperationId: "op-2",
    };
    const plan = planUpgrade(base, request);
    assert.deepEqual(plan.toConfigurationRef, ref(3));
    assert.equal(plan.calls, 2);
    assert.deepEqual(plan.permissionScopeRef, ref(401));
    assert.throws(() => planUpgrade(base, { ...request, requestedCalls: 3 }), /call limit is exhausted/);
    assert.throws(() => planUpgrade(base, { ...request, parentBudget: { tokensRemaining: 100, callsRemaining: 1 } }), /call limit is exhausted/);
    assert.throws(() => planUpgrade(base, { ...request, parentBudget: { tokensRemaining: 0, callsRemaining: 5 } }), /token budget is exhausted/);
    assert.throws(() => planUpgrade(base, { ...request, attemptOutcome: "unknown" }), /must be reconciled/);
    assert.throws(() => planUpgrade(base, { ...request, attemptOutcome: "completed" }), /settled failed attempt/);
});

test("AP09.09 rollback moves to a new revision without restoring revoked bindings", () => {
    const published = policy();
    const decision = decideRouting(published, {
        id: "decision-1", operationId: "op-1",
        evidence: { trigger: "task-classification", workflow: "single", evidenceRef: ref(330) },
    });
    const journal = createRoutingDecisionJournal();
    journal.commit(decision);
    const rolled = rollbackRoleModelPolicy(published, { revision: 4, revokeRoles: ["worker"] });
    assert.equal(rolled.revision, 4);
    assert.notEqual(rolled.digest, published.digest);
    assert.equal(rolled.bindings.worker, undefined);
    assert.deepEqual(rolled.routingRules[0].roleRefs.map((item) => item.id), [ref(1).id]);
    assert.deepEqual(journal.replay("op-1"), decision);
    assert.throws(() => rollbackRoleModelPolicy(published, { revision: 3 }), /must advance/);
    const boundToMain = policy({ routingRules: [rule(1, { roleRefs: [ref(1)] })] });
    assert.throws(() => rollbackRoleModelPolicy(boundToMain, { revision: 4, revokeRoles: ["main"] }), /rollback would leave routing rules without published bindings/);
});
