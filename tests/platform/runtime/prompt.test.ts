// F09 AP21.05 有效提示词：同一次组合同时冻结 manifest v3 并渲染为实际 Pi 系统提示；
// 分段正文/顺序、runtime context 投影、binding/revision、模板摘要与有效身份逐项对齐，
// Pi 资源装载器只提供这份显式组合内容，不发现任何额外资源。

import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import test from "node:test";
import { canonicalize, validateContract } from "../../../packages/contracts/src/index.ts";
import type { InstructionContributionPolicy } from "../../../packages/contracts/src/index.ts";
import { compose } from "../../../packages/prompt-system/src/compose.ts";
import { effectiveHashOf, sha256Text } from "../../../packages/prompt-system/src/compose/provenance.ts";
import { loadTemplateBundle, selectRuntimeContextTemplate } from "../../../packages/prompt-system/src/templates.ts";
import { composeWorkbenchSystemPrompt, createWorkbenchResourceLoader } from "../../../packages/agent-runtime/src/resources.ts";
import {
    modeBindingOf, policyRefOf, projectPolicyOf, requestOf, resourcesDirectory, roleTemplateOf, runtimeContextOf,
} from "../prompts/fixtures.ts";

function sha256(text: string): string {
    return createHash("sha256").update(text, "utf8").digest("hex");
}

test("AP21.05 effective prompt: Pi-rendered system prompt carries every composed section of the frozen v3 manifest", () => {
    const bundle = loadTemplateBundle(resourcesDirectory);
    const modeBinding = modeBindingOf(bundle, "ask", "plan");
    const runtimeContext = runtimeContextOf(modeBinding);
    const core = bundle.templates.find(template => template.kind === "core");
    const runtime = selectRuntimeContextTemplate(bundle);
    assert.ok(core);
    assert.ok(runtime);
    const policy = projectPolicyOf({ scope: { projectId: "proj-1" }, appliesWhen: { taskKinds: ["build"] } });
    const policyRef = policyRefOf(41);
    const request = requestOf([core, roleTemplateOf(bundle, "ask", "plan"), runtime], "plan", {
        instructionPolicyRefs: [policyRef],
        projectInstructionRefs: [{ id: policy.sourceRef.id, digest: policy.sourceRef.digest }],
    });
    const userSections = [{
        id: "project-rule-1",
        role: "project-instruction" as const,
        sourceRefs: [policy.sourceRef.id],
        text: "Always run the bound tests before claiming completion.",
    }];
    const instructionPolicies = new Map<InstructionContributionPolicy, typeof policyRef>([[policy, policyRef]]);
    const composition = () => compose({
        request, bundle, runtimeContext, modeBinding,
        instructionPolicies,
        taskContext: { projectId: "proj-1", taskKinds: ["build"], effects: ["write"], changedPaths: ["src/a.ts"] },
        sections: userSections,
    });
    const result = composition();
    const { manifest } = result;

    // 新请求只产出 manifest v3，且 runtimeContext 精确回指同一冻结 DTO 与 ModeBinding。
    assert.equal(manifest.schemaVersion, 3);
    validateContract("PromptCompositionManifestV3", manifest);
    assert.deepEqual(manifest.runtimeContext, {
        schemaId: "ChipDeckRuntimePromptContext.v2",
        modeBindingRef: runtimeContext.mode.bindingRef,
        modeRevision: runtimeContext.mode.revision,
    });
    assert.deepEqual(manifest.templateRefs, request.templateRefs);
    for (const section of manifest.sections) {
        const rendered = result.rendered.find(candidate => candidate.id === section.id);
        assert.ok(rendered, `rendered section ${section.id} must exist`);
        // 清单摘要必须覆盖实际渲染正文，防止提示词与冻结身份脱节。
        assert.equal(section.contentDigest, sha256Text(rendered.text));
    }

    // Pi 转换：显式分段按清单顺序拼成系统提示，每个分段正文逐字出现一次。
    const promptSections = result.rendered.map(section => ({ id: section.id, text: section.text }));
    const prompt = composeWorkbenchSystemPrompt(promptSections);
    const loader = createWorkbenchResourceLoader({ systemPromptSections: promptSections });
    assert.equal(loader.getSystemPrompt(), prompt);
    assert.equal(loader.getSystemPromptSource(), undefined);
    let cursor = -1;
    for (const section of result.rendered) {
        const at = prompt.indexOf(section.text.trim(), cursor + 1);
        assert.ok(at > cursor, `section ${section.id} must appear verbatim after the previous section`);
        cursor = at;
    }
    // runtime context JSON 在提示中仍是可解析的同一 v2 投影。
    assert.ok(prompt.includes(canonicalize(runtimeContext)));
    assert.ok(prompt.includes(modeBinding.id));

    // 有效身份由模板、逐段分类、模式投影、预算与指令解析共同决定，可直接从清单重算。
    assert.equal(manifest.effectiveHash, effectiveHashOf({
        templateRefs: manifest.templateRefs,
        sections: manifest.sections,
        runtimeContext: manifest.runtimeContext,
        budget: manifest.budget,
        instructionResolution: manifest.instructionResolution,
    }));
    const again = composition();
    assert.equal(again.manifest.effectiveHash, manifest.effectiveHash);
    assert.equal(composeWorkbenchSystemPrompt(again.rendered).length > 0, true);
    assert.equal(sha256(prompt), sha256(composeWorkbenchSystemPrompt(again.rendered.map(section => ({ id: section.id, text: section.text })))));
});

test("F09 Pi prompt conversion only accepts explicit bounded sections and never synthesizes content", () => {
    // 空正文/重复 id 由 Pi 侧校验拒绝，不做静默修剪或合并。
    assert.throws(() => composeWorkbenchSystemPrompt([{ id: "empty", text: "   " }]), /must not be empty/u);
    assert.throws(() => composeWorkbenchSystemPrompt([
        { id: "dup", text: "one" }, { id: "DUP", text: "two" },
    ]), /unique/u);
    // 空数组表示没有系统提示，而不是回退到目录发现结果。
    assert.equal(composeWorkbenchSystemPrompt([]), "");
    const loader = createWorkbenchResourceLoader({ systemPromptSections: [] });
    assert.equal(loader.getSystemPrompt(), undefined);
    assert.deepEqual(loader.getSkills(), { skills: [], diagnostics: [] });
    assert.deepEqual(loader.getAppendSystemPrompt(), []);
});
