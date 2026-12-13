// F09 模式定义与能力上限：目录常量与 modes-v2 清单一致、ask 映射 plan.ask 变体、
// 有效工具取模式上限∩grants∩适配器且绝不含 shell、未实现模式返回 undefined、
// definitionRef 与 autoRunLimitsRef 规则按模式专项 §3–§5。

import assert from "node:assert/strict";
import { createHash, randomUUID } from "node:crypto";
import { readFileSync } from "node:fs";
import test from "node:test";
import { validateContract } from "../../../packages/contracts/src/index.ts";
import type { AutoRunLimits, ImmutableReference, ModeSelection, WorkMode } from "../../../packages/contracts/src/index.ts";
import {
    evaluateToolCeiling, modeDefinition, modeDefinitions, validateSelectionForDefinition,
} from "../../../packages/agent-runtime/src/modes.ts";
import type { ModeDefinition } from "../../../packages/agent-runtime/src/modes.ts";

interface ManifestTemplate {
    id: string;
    version: string;
    kind: string;
    sha256: string;
    promptRole?: string;
}

interface Manifest {
    templates: ManifestTemplate[];
    modeBindings: Array<{ requiredMode: string; promptRole: string; templateId: string }>;
}

function manifest(): Manifest {
    // 核对对象是已发布受管 bundle（runtime 摘要常量的来源），不是 docs 候选源。
    const url = new URL("../../../packages/prompt-system/resources/modes-v2/manifest.json", import.meta.url);
    return JSON.parse(readFileSync(url, "utf8")) as Manifest;
}

function sha(text: string): string {
    return createHash("sha256").update(text, "utf8").digest("hex");
}

function immutableRef(label: string): ImmutableReference {
    return { id: randomUUID(), version: "1.0.0", digest: sha(label) };
}

function selectionFor(mode: WorkMode, overrides: Partial<ModeSelection> = {}): ModeSelection {
    const definition = modeDefinition(mode);
    assert.ok(definition, `mode ${mode} must be implemented`);
    return {
        workMode: mode,
        executionPolicy: "suggest",
        environment: { kind: "single", target: { kind: "local" } },
        definitionRef: definition.definitionRef,
        ...overrides,
    };
}

function autoRunLimits(): AutoRunLimits {
    return {
        modelCalls: 6,
        toolOperations: 20,
        maxRepairRounds: 3,
        maxElapsedMs: 15 * 60 * 1000,
        budgetRef: immutableRef("budget"),
        noProgressRounds: 2,
        stopRuleRefs: [immutableRef("stop-rule")],
    };
}

function definitionOf(mode: WorkMode): ModeDefinition {
    const definition = modeDefinition(mode);
    assert.ok(definition);
    return definition;
}

test("AP16.04 mode catalog constants match the modes-v2 manifest and register only three modes", () => {
    const source = manifest();
    assert.equal(modeDefinitions.length, 3);
    assert.deepEqual(modeDefinitions.map(definition => definition.workMode).sort(), ["ask", "build", "plan"]);
    for (const definition of modeDefinitions) {
        assert.equal(definition.implemented, true);
        const template = source.templates.find(entry => entry.id === definition.roleTemplateRef.id);
        assert.ok(template, `role template ${definition.roleTemplateRef.id} must exist in the manifest`);
        assert.equal(template.kind, "role");
        assert.equal(template.version, definition.roleTemplateRef.version);
        assert.equal(template.sha256, definition.roleTemplateRef.digest);
        if (template.promptRole !== undefined) assert.equal(template.promptRole, definition.promptRole);
        const binding = source.modeBindings.find(entry => entry.requiredMode === definition.workMode);
        assert.ok(binding);
        assert.equal(binding.templateId, definition.roleTemplateRef.id);
        assert.equal(binding.promptRole, definition.promptRole);
        // 引用形状按契约核对；P1 只有根内只读能力。
        validateContract("ImmutableReference", definition.definitionRef);
        validateContract("ImmutableReference", definition.capabilityCeilingRef);
        validateContract("ImmutableReference", definition.completionCriteriaRef);
        assert.deepEqual([...definition.toolAllowlist], ["project.inspect", "project.read", "firmware.inspect"]);
    }
});

test("F09 ask maps to the plan.ask variant; plan/build keep same-name roles", () => {
    assert.equal(definitionOf("ask").promptRole, "plan");
    assert.equal(definitionOf("ask").roleTemplateRef.id, "chipdeck.roles.plan.ask");
    assert.equal(definitionOf("plan").promptRole, "plan");
    assert.equal(definitionOf("plan").roleTemplateRef.id, "chipdeck.roles.plan");
    assert.equal(definitionOf("build").promptRole, "build");
    assert.equal(definitionOf("build").roleTemplateRef.id, "chipdeck.roles.build");
});

test("F09 tool ceiling intersects mode allowlist, grants and adapter tools", () => {
    const input = {
        selection: selectionFor("ask"),
        grants: { toolIds: ["project.read", "shell", "edit"] },
        adapterTools: ["project.inspect", "project.read", "firmware.inspect", "shell", "edit"],
    };
    const result = evaluateToolCeiling(input);
    assert.deepEqual(result.allowed, ["project.read"]);
    assert.deepEqual(result.blocked, [
        { toolId: "edit", reason: "mode-ceiling" },
        { toolId: "firmware.inspect", reason: "not-granted" },
        { toolId: "project.inspect", reason: "not-granted" },
        { toolId: "shell", reason: "mode-ceiling" },
    ]);
});

test("F09 no mode ever admits a shell or arbitrary process tool", () => {
    const toolIds = ["shell", "bash", "sh", "powershell", "terminal.exec", "process.exec", "project.read", "project.inspect", "firmware.inspect"];
    for (const mode of ["ask", "plan", "build"] as const) {
        const result = evaluateToolCeiling({
            selection: selectionFor(mode),
            grants: { toolIds },
            adapterTools: toolIds,
        });
        assert.deepEqual(result.allowed, ["firmware.inspect", "project.inspect", "project.read"], `mode ${mode} must stay read-only`);
        for (const blocked of result.blocked) {
            assert.equal(blocked.reason, "mode-ceiling");
        }
    }
});

test("F09 autoRunLimits presence does not widen the tool set", () => {
    const ask = selectionFor("ask");
    const automatic = selectionFor("ask", {
        executionPolicy: "within-grant-auto",
        autoRunLimitsRef: immutableRef("limits"),
    });
    const grants = { toolIds: ["project.inspect", "project.read", "firmware.inspect", "shell"] };
    const adapterTools = ["project.inspect", "project.read", "firmware.inspect", "shell"];
    const suggestResult = evaluateToolCeiling({ selection: ask, grants, adapterTools });
    const autoResult = evaluateToolCeiling({ selection: automatic, grants, adapterTools });
    assert.deepEqual(autoResult, suggestResult);
    assert.deepEqual(autoResult.allowed, ["firmware.inspect", "project.inspect", "project.read"]);
});

test("F09 definitionRef id/version/digest mismatches are rejected", () => {
    const definition = definitionOf("plan");
    const valid = selectionFor("plan");
    assert.doesNotThrow(() => validateSelectionForDefinition(valid, definition));
    const base = definition.definitionRef;
    for (const mismatched of [
        { ...base, id: randomUUID() },
        { ...base, version: "9.9.9" },
        { ...base, digest: sha("other-definition") },
    ]) {
        assert.throws(() => validateSelectionForDefinition({ ...valid, definitionRef: mismatched }, definition), {
            code: "InvalidInput",
        });
    }
    // workMode 与定义不一致同样拒绝。
    assert.throws(() => validateSelectionForDefinition(selectionFor("ask"), definition), { code: "InvalidInput" });
});

test("F09 autoRunLimitsRef is required exactly for within-grant-auto and limits are contract-checked", () => {
    const definition = definitionOf("ask");
    assert.throws(() => validateSelectionForDefinition(selectionFor("ask", {
        executionPolicy: "within-grant-auto",
    }), definition), { code: "InvalidInput" });
    assert.throws(() => validateSelectionForDefinition(selectionFor("ask", {
        autoRunLimitsRef: immutableRef("limits"),
    }), definition), { code: "InvalidInput" });

    const automatic = selectionFor("ask", {
        executionPolicy: "within-grant-auto",
        autoRunLimitsRef: immutableRef("limits"),
    });
    assert.doesNotThrow(() => validateSelectionForDefinition(automatic, definition));
    const limits = autoRunLimits();
    validateContract("AutoRunLimits", limits);
    assert.doesNotThrow(() => validateSelectionForDefinition(automatic, definition, limits));
    assert.throws(() => validateSelectionForDefinition(automatic, definition, { ...limits, stopRuleRefs: [] }), {
        code: "InvalidContract",
    });
    // 非自动策略不接受已解析限额。
    assert.throws(() => validateSelectionForDefinition(selectionFor("ask"), definition, limits), { code: "InvalidInput" });
});

test("F09 unimplemented modes are not registered and evaluation reports ModeUnavailable", () => {
    for (const mode of ["review", "debug", "integration", "research", "learn", "optimize"] as const) {
        assert.equal(modeDefinition(mode), undefined, `mode ${mode} must not claim a P1 definition`);
    }
    const reviewSelection: ModeSelection = {
        workMode: "review",
        executionPolicy: "suggest",
        environment: { kind: "single", target: { kind: "local" } },
        definitionRef: immutableRef("review-definition"),
    };
    assert.doesNotThrow(() => validateContract("ModeSelection", reviewSelection));
    assert.throws(() => evaluateToolCeiling({ selection: reviewSelection, grants: { toolIds: [] }, adapterTools: [] }), {
        code: "ModeUnavailable",
    });
});

test("F09 catalog selections validate against the ModeSelection contract", () => {
    for (const definition of modeDefinitions) {
        const selection = selectionFor(definition.workMode);
        validateContract("ModeSelection", selection);
        assert.doesNotThrow(() => validateSelectionForDefinition(selection, definition));
    }
});
