// F09 组合：ask/plan 变体、单 local 环境、suggest 策略与 limits=null 的 v3 清单；
// 变量摘要、omit-section、指令策略不变量、mandatory 冲突、超预算与历史清单派发边界。

import assert from "node:assert/strict";
import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { ContractError, validateContract } from "../../../packages/contracts/src/index.ts";
import type { ImmutableReference, InstructionContributionPolicy } from "../../../packages/contracts/src/index.ts";
import { compose, readManifest, readManifestForDispatch } from "../../../packages/prompt-system/src/compose.ts";
import { loadTemplateBundle, selectRuntimeContextTemplate } from "../../../packages/prompt-system/src/templates.ts";
import type { PromptTemplateBundle } from "../../../packages/prompt-system/src/templates.ts";
import {
    historyManifest, ids, modeBindingOf, policyRefOf, projectPolicyOf, requestOf, resourcesDirectory,
    roleTemplateOf, runtimeContextOf, writeVariableBundle,
} from "./fixtures.ts";

function expectCode(action: () => unknown, code: string): void {
    assert.throws(action, (error: unknown) => {
        assert.ok(error instanceof ContractError, `expected ContractError, got ${String(error)}`);
        assert.equal(error.code, code);
        return true;
    });
}

interface HappyInputs {
    bundle: PromptTemplateBundle;
    request: ReturnType<typeof requestOf>;
    runtimeContext: ReturnType<typeof runtimeContextOf>;
    modeBinding: ReturnType<typeof modeBindingOf>;
    policy: InstructionContributionPolicy;
    policyRef: ReturnType<typeof policyRefOf>;
    sections: Array<{ id: string; role: "project-instruction"; sourceRefs: string[]; text: string }>;
}

function happyInputs(): HappyInputs {
    const bundle = loadTemplateBundle(resourcesDirectory);
    const modeBinding = modeBindingOf(bundle, "ask", "plan");
    const runtimeContext = runtimeContextOf(modeBinding);
    const core = bundle.templates.find(template => template.kind === "core")!;
    const runtime = selectRuntimeContextTemplate(bundle)!;
    const role = roleTemplateOf(bundle, "ask", "plan");
    const policy = projectPolicyOf({
        scope: { projectId: "proj-1" },
        appliesWhen: { taskKinds: ["build"] },
    });
    const policyRef = policyRefOf(41);
    const request = requestOf([core, role, runtime], "plan", {
        instructionPolicyRefs: [policyRef],
        projectInstructionRefs: [{ id: policy.sourceRef.id, digest: policy.sourceRef.digest }],
    });
    return {
        bundle,
        request,
        runtimeContext,
        modeBinding,
        policy,
        policyRef,
        sections: [{ id: "project-rule-1", role: "project-instruction", sourceRefs: [policy.sourceRef.id], text: "Run the bound tests." }],
    };
}

test("F09 ask composition uses the plan.ask variant, suggest policy and null limits with classified v3 sections", () => {
    const input = happyInputs();
    const taskContext = { projectId: "proj-1", taskKinds: ["build"], effects: ["write"], changedPaths: ["src/a.ts"] };
    const result = compose({
        request: input.request,
        bundle: input.bundle,
        runtimeContext: input.runtimeContext,
        modeBinding: input.modeBinding,
        instructionPolicies: new Map<InstructionContributionPolicy, ImmutableReference>([[input.policy, input.policyRef]]),
        taskContext,
        sections: input.sections,
    });
    const { manifest } = result;
    assert.equal(manifest.schemaVersion, 3);
    validateContract("PromptCompositionManifestV3", manifest);
    assert.deepEqual(manifest.sections.map(section => section.id), [
        "chipdeck.core", "chipdeck.roles.plan.ask", "chipdeck.runtime-context", "project-rule-1",
    ]);
    assert.deepEqual(result.rendered.map(section => section.id), manifest.sections.map(section => section.id));
    const byId = new Map(manifest.sections.map(section => [section.id, section]));
    assert.equal(byId.get("chipdeck.core")?.instructionClass, "platform-default");
    assert.equal(byId.get("chipdeck.core")?.strength, "recommendation");
    assert.equal(byId.get("chipdeck.core")?.disposition, "included");
    assert.equal(byId.get("chipdeck.roles.plan.ask")?.instructionClass, "platform-default");
    assert.equal(byId.get("chipdeck.runtime-context")?.instructionClass, "runtime-contract");
    assert.equal(byId.get("chipdeck.runtime-context")?.strength, "non-overridable");
    assert.equal(byId.get("project-rule-1")?.instructionClass, "project-policy");
    assert.equal(byId.get("project-rule-1")?.strength, "mandatory");
    assert.equal(byId.get("project-rule-1")?.disposition, "included");

    assert.deepEqual(manifest.runtimeContext.modeBindingRef, input.runtimeContext.mode.bindingRef);
    assert.equal(manifest.runtimeContext.modeRevision, input.modeBinding.revision);
    assert.equal(manifest.instructionResolution.policyVersion, "chipdeck-instruction-resolution@1");
    assert.equal(manifest.instructionResolution.entries.length, 1);
    assert.equal(manifest.instructionResolution.entries[0].policyRef.id, input.policyRef.id);
    assert.equal(manifest.instructionResolution.entries[0].disposition, "included");
    assert.equal(manifest.budget.limit, 40_000);
    assert.equal(manifest.budget.outputReserve, 2048);
    assert.ok(manifest.budget.mandatory > 0);
    assert.match(manifest.variablesDigest, /^[0-9a-f]{64}$/u);
    assert.match(manifest.effectiveHash, /^[0-9a-f]{64}$/u);
    assert.deepEqual(manifest.templateRefs, input.request.templateRefs);
    assert.deepEqual(manifest.excludedSources, []);
    assert.deepEqual(manifest.conflictSources, []);

    const roleText = result.rendered.find(section => section.id === "chipdeck.roles.plan.ask")!.text;
    assert.equal(roleText, roleTemplateOf(input.bundle, "ask", "plan").text);
    const runtimeText = result.rendered.find(section => section.id === "chipdeck.runtime-context")!.text;
    assert.ok(runtimeText.includes('"schemaVersion":2'));
    assert.ok(runtimeText.includes(input.runtimeContext.session.id));

    // 相同输入再次组合必须得到同一有效身份。
    const again = compose({
        request: input.request,
        bundle: input.bundle,
        runtimeContext: input.runtimeContext,
        modeBinding: input.modeBinding,
        instructionPolicies: new Map<InstructionContributionPolicy, ImmutableReference>([[input.policy, input.policyRef]]),
        taskContext,
        sections: input.sections,
    });
    assert.equal(again.manifest.effectiveHash, manifest.effectiveHash);
    assert.equal(again.manifest.variablesDigest, manifest.variablesDigest);
    assert.deepEqual(again.rendered, result.rendered);
});

test("F09 changing one variable changes both variablesDigest and effectiveHash", () => {
    const directory = mkdtempSync(join(tmpdir(), "AgentLauncher-tests-prompt-vars-"));
    try {
        const tiny = writeVariableBundle(join(directory, "bundle"));
        const modeBinding = modeBindingOf(tiny.bundle, "ask", "plan");
        const runtimeContext = runtimeContextOf(modeBinding);
        const request = requestOf([tiny.core, tiny.ask, tiny.runtimeContext], "plan");
        const run = (value: string) => compose({
            request,
            bundle: tiny.bundle,
            runtimeContext,
            modeBinding,
            variables: { required_value: value },
        });
        const alpha = run("alpha");
        const beta = run("beta");
        assert.notEqual(alpha.manifest.variablesDigest, beta.manifest.variablesDigest);
        assert.notEqual(alpha.manifest.effectiveHash, beta.manifest.effectiveHash);
        const askText = alpha.rendered.find(section => section.id === "chipdeck.roles.plan.ask")!.text;
        assert.equal(askText, "Ask variant with \"alpha\".\n");
        assert.equal(run("alpha").manifest.effectiveHash, alpha.manifest.effectiveHash);
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

test("F09 a missing required variable rejects the composition", () => {
    const directory = mkdtempSync(join(tmpdir(), "AgentLauncher-tests-prompt-required-"));
    try {
        const tiny = writeVariableBundle(join(directory, "bundle"));
        const modeBinding = modeBindingOf(tiny.bundle, "ask", "plan");
        const runtimeContext = runtimeContextOf(modeBinding);
        const request = requestOf([tiny.core, tiny.ask, tiny.runtimeContext], "plan");
        expectCode(() => compose({ request, bundle: tiny.bundle, runtimeContext, modeBinding }), "InvalidInput");
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

test("F09 omit-section removes only the optional block, records the exclusion and keeps stray placeholders literal", () => {
    const directory = mkdtempSync(join(tmpdir(), "AgentLauncher-tests-prompt-omit-"));
    try {
        const tiny = writeVariableBundle(join(directory, "bundle"));
        const modeBinding = modeBindingOf(tiny.bundle, "ask", "plan");
        const runtimeContext = runtimeContextOf(modeBinding);
        const request = requestOf([tiny.core, tiny.ask, tiny.runtimeContext], "plan");
        const omitted = compose({ request, bundle: tiny.bundle, runtimeContext, modeBinding, variables: { required_value: "alpha" } });
        assert.deepEqual(omitted.manifest.excludedSources, [
            { sourceRef: "chipdeck.core#optional_details", reason: "variable-missing" },
        ]);
        const coreText = omitted.rendered.find(section => section.id === "chipdeck.core")!.text;
        assert.ok(!coreText.includes("Optional detail block"));
        assert.ok(coreText.includes("{{external_hint}}"));
        assert.ok(!coreText.includes("{{optional_details}}"));

        const supplied = compose({
            request, bundle: tiny.bundle, runtimeContext, modeBinding,
            variables: { required_value: "alpha", optional_details: "details-here" },
        });
        assert.deepEqual(supplied.manifest.excludedSources, []);
        const suppliedCore = supplied.rendered.find(section => section.id === "chipdeck.core")!.text;
        assert.ok(suppliedCore.includes("\"details-here\""));
        assert.notEqual(supplied.manifest.variablesDigest, omitted.manifest.variablesDigest);
        assert.notEqual(supplied.manifest.effectiveHash, omitted.manifest.effectiveHash);
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

test("F09 instruction policy invariant violations are rejected", () => {
    const input = happyInputs();
    const broken = projectPolicyOf({ strength: "mandatory", overrideRule: "higher-priority" });
    const request = {
        ...input.request,
        projectInstructionRefs: [{ id: broken.sourceRef.id, digest: broken.sourceRef.digest }],
    };
    const sections = [{ id: "project-rule-1", role: "project-instruction" as const, sourceRefs: [broken.sourceRef.id], text: "Broken rule." }];
    expectCode(() => compose({
        request,
        bundle: input.bundle,
        runtimeContext: input.runtimeContext,
        modeBinding: input.modeBinding,
        instructionPolicies: new Map<InstructionContributionPolicy, ImmutableReference>([[broken, input.policyRef]]),
        sections,
    }), "InvalidInput");
});

test("F09 two same-scope mandatory rules block instead of picking one by order", () => {
    const input = happyInputs();
    const second: InstructionContributionPolicy = projectPolicyOf({
        sourceRef: { id: ids.secondPolicySource, version: "1.0.0", digest: `bb${"0".repeat(62)}` },
        scope: { projectId: "proj-1" },
        appliesWhen: { taskKinds: ["build"] },
    });
    const secondRef = policyRefOf(42);
    const request = {
        ...input.request,
        instructionPolicyRefs: [input.policyRef, secondRef],
        projectInstructionRefs: [
            { id: input.policy.sourceRef.id, digest: input.policy.sourceRef.digest },
            { id: second.sourceRef.id, digest: second.sourceRef.digest },
        ],
    };
    const sections = [
        ...input.sections,
        { id: "project-rule-2", role: "project-instruction" as const, sourceRefs: [second.sourceRef.id], text: "Run a different suite." },
    ];
    expectCode(() => compose({
        request,
        bundle: input.bundle,
        runtimeContext: input.runtimeContext,
        modeBinding: input.modeBinding,
        instructionPolicies: new Map<InstructionContributionPolicy, ImmutableReference>([
            [input.policy, input.policyRef],
            [second, secondRef],
        ]),
        taskContext: { projectId: "proj-1", taskKinds: ["build"] },
        sections,
    }), "PromptRuleConflict");
});

test("F09 a project instruction without a bound policy is rejected", () => {
    const input = happyInputs();
    const request = {
        ...input.request,
        instructionPolicyRefs: [],
        projectInstructionRefs: [],
    };
    expectCode(() => compose({
        request,
        bundle: input.bundle,
        runtimeContext: input.runtimeContext,
        modeBinding: input.modeBinding,
        sections: [{ id: "orphan-rule", role: "project-instruction", sourceRefs: [ids.policySource], text: "Unbound." }],
    }), "PromptInstructionPolicyMissing");
});

test("F09 an over-budget composition fails with ContextTooLarge and reports actual buckets", () => {
    const directory = mkdtempSync(join(tmpdir(), "AgentLauncher-tests-prompt-budget-"));
    try {
        const tiny = writeVariableBundle(join(directory, "bundle"));
        const modeBinding = modeBindingOf(tiny.bundle, "ask", "plan");
        const runtimeContext = runtimeContextOf(modeBinding, { inputTokenLimit: 20 });
        const request = requestOf([tiny.core, tiny.ask, tiny.runtimeContext], "plan");
        expectCode(() => compose({
            request, bundle: tiny.bundle, runtimeContext, modeBinding, variables: { required_value: "alpha" },
        }), "ContextTooLarge");
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

test("F09 history manifests remain readable but are refused for new dispatch", () => {
    const v1 = readManifest(JSON.stringify(historyManifest(1)));
    const v2 = readManifest(JSON.stringify(historyManifest(2)));
    const v3 = readManifest(JSON.stringify(historyManifest(3)));
    assert.equal(v1.schemaVersion, 1);
    assert.equal(v2.schemaVersion, 2);
    assert.equal(v3.schemaVersion, 3);
    expectCode(() => readManifestForDispatch(JSON.stringify(historyManifest(1))), "InvalidInput");
    expectCode(() => readManifestForDispatch(JSON.stringify(historyManifest(2))), "InvalidInput");
    assert.equal(readManifestForDispatch(JSON.stringify(historyManifest(3))).schemaVersion, 3);
});

test("F09 composed manifest round-trips through the strict manifest reader", () => {
    const input = happyInputs();
    const result = compose({
        request: input.request,
        bundle: input.bundle,
        runtimeContext: input.runtimeContext,
        modeBinding: input.modeBinding,
        instructionPolicies: new Map<InstructionContributionPolicy, ImmutableReference>([[input.policy, input.policyRef]]),
        taskContext: { projectId: "proj-1", taskKinds: ["build"] },
        sections: input.sections,
    });
    const parsed = readManifest(JSON.stringify(result.manifest));
    assert.deepEqual(JSON.parse(JSON.stringify(parsed)), JSON.parse(JSON.stringify(result.manifest)));
    assert.equal(parsed.schemaVersion, 3);
    assert.equal(readManifestForDispatch(JSON.stringify(result.manifest)).effectiveHash, result.manifest.effectiveHash);
});
