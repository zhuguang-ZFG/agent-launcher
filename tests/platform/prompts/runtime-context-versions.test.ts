// F09 双版本边界：runtime DTO v1 拒绝新增 mode/未知字段、v2 必须有 mode；
// 组合前逐项核对 ModeBinding 投影（bindingRef/revision/selection/session/role/limits），
// 旧 manifest v1/v2 仅历史可读，v3 必须具备分类分段与完整 instructionResolution。

import assert from "node:assert/strict";
import test from "node:test";
import { ContractError, validateContract } from "../../../packages/contracts/src/index.ts";
import type { ChipDeckRuntimePromptContextV2, ModeBinding, PromptCompositionRequestV2 } from "../../../packages/contracts/src/index.ts";
import { compose, readManifest, readManifestForDispatch } from "../../../packages/prompt-system/src/compose.ts";
import { loadTemplateBundle, selectRuntimeContextTemplate } from "../../../packages/prompt-system/src/templates.ts";
import type { PromptTemplateBundle } from "../../../packages/prompt-system/src/templates.ts";
import {
    autoRunLimitsOf, historyManifest, manifestSectionOf, modeBindingOf, requestOf, resourcesDirectory,
    roleTemplateOf, runtimeContextOf, sha, uuid,
} from "./fixtures.ts";

interface Base {
    readonly bundle: PromptTemplateBundle;
    readonly modeBinding: ModeBinding;
    readonly runtimeContext: ChipDeckRuntimePromptContextV2;
    readonly request: PromptCompositionRequestV2;
}

function base(): Base {
    const bundle = loadTemplateBundle(resourcesDirectory);
    const modeBinding = modeBindingOf(bundle, "ask", "plan");
    const runtimeContext = runtimeContextOf(modeBinding);
    const core = bundle.templates.find(template => template.kind === "core")!;
    const runtime = selectRuntimeContextTemplate(bundle)!;
    const role = roleTemplateOf(bundle, "ask", "plan");
    return { bundle, modeBinding, runtimeContext, request: requestOf([core, role, runtime], "plan") };
}

function clone(context: ChipDeckRuntimePromptContextV2): ChipDeckRuntimePromptContextV2 {
    return structuredClone(context);
}

function expectCode(action: () => unknown, code: string, label: string): void {
    assert.throws(action, (error: unknown) => {
        assert.ok(error instanceof ContractError, `${label}: expected ContractError, got ${String(error)}`);
        assert.equal(error.code, code, `${label}: expected ${code}, got ${error.code}`);
        return true;
    });
}

function expectStale(input: Base, label: string, overrides: {
    runtimeContext?: ChipDeckRuntimePromptContextV2;
    modeBinding?: ModeBinding;
    request?: PromptCompositionRequestV2;
}): void {
    expectCode(() => compose({
        request: overrides.request ?? input.request,
        bundle: input.bundle,
        runtimeContext: overrides.runtimeContext ?? input.runtimeContext,
        modeBinding: overrides.modeBinding ?? input.modeBinding,
    }), "ModeBindingStale", label);
}

test("F09 runtime DTO v1 rejects an added mode projection and unknown fields; v2 requires mode", () => {
    const input = base();
    const { mode: _mode, ...withoutMode } = input.runtimeContext;
    const v1 = { ...withoutMode, schemaVersion: 1 as const };
    validateContract("ChipDeckRuntimePromptContextV1", v1);
    expectCode(() => validateContract("ChipDeckRuntimePromptContextV1", {
        ...v1, mode: input.runtimeContext.mode,
    }), "InvalidContract", "v1 with mode");
    expectCode(() => validateContract("ChipDeckRuntimePromptContextV1", {
        ...v1, unexpected: true,
    }), "InvalidContract", "v1 with unknown field");
    expectCode(() => validateContract("ChipDeckRuntimePromptContextV2", withoutMode), "InvalidContract", "v2 without mode");
    validateContract("ChipDeckRuntimePromptContextV2", input.runtimeContext);
});

test("F09 every stale ModeBinding projection is refused before rendering", () => {
    const input = base();

    const idMismatch = clone(input.runtimeContext);
    idMismatch.mode.bindingRef.id = uuid(90);
    expectStale(input, "bindingRef id", { runtimeContext: idMismatch });

    const versionMismatch = clone(input.runtimeContext);
    versionMismatch.mode.bindingRef.version = "4";
    expectStale(input, "bindingRef version", { runtimeContext: versionMismatch });

    const digestMismatch = clone(input.runtimeContext);
    digestMismatch.mode.bindingRef.digest = `cc${"0".repeat(62)}`;
    expectStale(input, "bindingRef digest", { runtimeContext: digestMismatch });

    const revisionMismatch = clone(input.runtimeContext);
    revisionMismatch.mode.revision += 1;
    expectStale(input, "revision", { runtimeContext: revisionMismatch });

    const selectionMismatch = clone(input.runtimeContext);
    selectionMismatch.mode.selection = { ...selectionMismatch.mode.selection, executionPolicy: "preview-then-execute" };
    expectStale(input, "selection", { runtimeContext: selectionMismatch });

    const sessionMismatch = clone(input.runtimeContext);
    sessionMismatch.session.id = uuid(91);
    expectStale(input, "session", { runtimeContext: sessionMismatch });

    const roleMismatch = clone(input.runtimeContext);
    roleMismatch.role = "build";
    expectStale(input, "runtime role", { runtimeContext: roleMismatch });

    expectStale(input, "request role", { request: { ...input.request, role: "build" } });

    const limitsMismatch = clone(input.runtimeContext);
    limitsMismatch.mode.limits = autoRunLimitsOf();
    expectStale(input, "suggest limits", { runtimeContext: limitsMismatch });

    expectStale(input, "role template ref", {
        modeBinding: {
            ...input.modeBinding,
            roleTemplateRef: { ...input.modeBinding.roleTemplateRef, digest: sha("other-role-version") },
        },
    });

    expectStale(input, "template refs", {
        request: { ...input.request, templateRefs: input.request.templateRefs.slice(0, 2) },
    });
});

test("F09 history manifests keep their version rules: v1 has no runtimeContext, v2 requires it, v3 requires classification", () => {
    const v1 = historyManifest(1);
    const v2 = historyManifest(2);
    const v3 = historyManifest(3);
    assert.equal(readManifest(JSON.stringify(v1)).schemaVersion, 1);
    assert.equal(readManifest(JSON.stringify(v2)).schemaVersion, 2);
    assert.equal(readManifestForDispatch(JSON.stringify(v3)).schemaVersion, 3);

    const runtimeContext = v2.runtimeContext;
    expectCode(() => readManifest(JSON.stringify({ ...v1, runtimeContext })), "InvalidContract", "v1 with runtimeContext");
    const { runtimeContext: _removed, ...v2Without } = v2;
    expectCode(() => readManifest(JSON.stringify(v2Without)), "InvalidContract", "v2 without runtimeContext");
    const { instructionResolution: _resolution, ...v3WithoutResolution } = v3;
    expectCode(() => readManifest(JSON.stringify(v3WithoutResolution)), "InvalidContract", "v3 without resolution");
    expectCode(() => readManifest(JSON.stringify({ ...v3, sections: [manifestSectionOf("unclassified")] })),
        "InvalidContract", "v3 unclassified section");
    expectCode(() => readManifestForDispatch(JSON.stringify(v1)), "InvalidInput", "v1 dispatch");
    expectCode(() => readManifestForDispatch(JSON.stringify(v2)), "InvalidInput", "v2 dispatch");
});

test("F09 a bundle without a v2 runtime-context template reports ModeUnavailable", () => {
    const bundle = loadTemplateBundle(resourcesDirectory);
    const modeBinding = modeBindingOf(bundle, "ask", "plan");
    const runtimeContext = runtimeContextOf(modeBinding);
    const core = bundle.templates.find(template => template.kind === "core")!;
    const role = roleTemplateOf(bundle, "ask", "plan");

    // 在内存中移除 v2 模板：等价于发布资源缺少 v2 模板的旧 bundle。
    const withoutV2: PromptTemplateBundle = Object.freeze({
        ...bundle,
        templates: Object.freeze(bundle.templates.filter(template => template.kind !== "runtime-context")),
    });
    const request = requestOf([core, role], "plan");
    expectCode(() => compose({ request, bundle: withoutV2, runtimeContext, modeBinding }), "ModeUnavailable", "missing v2");

    const v1Template = bundle.templates.find(template => template.kind === "runtime-context")!;
    const v1Only = Object.freeze({
        ...v1Template,
        variables: Object.freeze([Object.freeze({
            name: "runtime_context_json",
            schemaId: "ChipDeckRuntimePromptContext.v1",
            required: true,
            sourceScope: "host" as const,
            missing: "reject" as const,
        })]),
    });
    const withV1: PromptTemplateBundle = Object.freeze({
        ...bundle,
        templates: Object.freeze(bundle.templates.map(template => template.kind === "runtime-context" ? v1Only : template)),
    });
    const v1Request = requestOf([core, role, v1Template], "plan");
    expectCode(() => compose({ request: v1Request, bundle: withV1, runtimeContext, modeBinding }), "ModeUnavailable", "v1 schemaId");
});
