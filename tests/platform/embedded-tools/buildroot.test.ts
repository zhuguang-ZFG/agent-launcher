import assert from "node:assert/strict";
import { test } from "node:test";
import type { BuildrootBuildConfig } from "../../../packages/contracts/src/system-integration.ts";
import {
    buildrootPlan,
    BuildrootPlanError,
    diffBuildrootConfig,
} from "../../../packages/embedded-tools/src/index.ts";

const ref = (digestChar: string) => ({
    id: "11111111-1111-4111-8111-111111111111",
    version: "1",
    digest: digestChar.repeat(64),
});

const config: BuildrootBuildConfig = {
    buildrootCommit: "1".repeat(40),
    defconfigRef: ref("a"),
    effectiveConfigRef: ref("b"),
    externalTrees: [
        { name: "br2-external-acme", ref: ref("c"), digest: "c".repeat(64) },
        { name: "br2-external-vendor", ref: ref("d"), digest: "d".repeat(64) },
    ],
    toolchainRef: ref("e"),
    kernelConfigRef: ref("f"),
    busyboxConfigRef: ref("2"),
    rootfsOverlayRefs: [ref("3")],
    patchRefs: [],
    postScriptRefs: [ref("4")],
    expectedArtifacts: ["kernel", "rootfs", "legal-info"],
};

const options = { makePath: "/usr/bin/make", outputDir: "/srv/buildroot/output" };

test("buildrootPlan preserves external tree order and exports BR2_EXTERNAL", () => {
    const plan = buildrootPlan(config, options);
    assert.deepEqual(plan.externalTrees.map((tree) => tree.name), ["br2-external-acme", "br2-external-vendor"]);
    assert.equal(plan.decision, "full-rebuild");
    assert.deepEqual(plan.reasons, ["no previous configuration"]);
    assert.deepEqual(plan.steps.map((step) => step.id), ["clean-owned", "configure", "build"]);
    assert.equal(plan.steps[1].env.BR2_EXTERNAL, "br2-external-acme=11111111-1111-4111-8111-111111111111:br2-external-vendor=11111111-1111-4111-8111-111111111111");
    assert.match(plan.steps[0].args.join(" "), /clean$/u);
});

test("diff defaults to full rebuild for toolchain and external tree changes", () => {
    const toolchainChanged = structuredClone(config) as BuildrootBuildConfig;
    toolchainChanged.toolchainRef = ref("9");
    const toolchainDiff = diffBuildrootConfig(config, toolchainChanged);
    assert.equal(toolchainDiff.decision, "full-rebuild");
    assert.match(toolchainDiff.reasons.join(" "), /toolchain/u);

    const treeChanged = structuredClone(config) as BuildrootBuildConfig;
    treeChanged.externalTrees[1] = { ...treeChanged.externalTrees[1], ref: ref("8"), digest: "8".repeat(64) };
    const treeDiff = diffBuildrootConfig(config, treeChanged);
    assert.equal(treeDiff.decision, "full-rebuild");
    assert.match(treeDiff.reasons.join(" "), /external tree br2-external-vendor/u);

    const commitChanged = structuredClone(config) as BuildrootBuildConfig;
    commitChanged.buildrootCommit = "5".repeat(40);
    assert.equal(diffBuildrootConfig(config, commitChanged).decision, "full-rebuild");
});

test("diff stays incremental for defconfig and overlay changes", () => {
    const next = structuredClone(config) as BuildrootBuildConfig;
    next.defconfigRef = ref("7");
    next.rootfsOverlayRefs = [ref("6")];
    const diff = diffBuildrootConfig(config, next);
    assert.equal(diff.decision, "incremental");
    assert.match(diff.reasons.join(" "), /defconfig/u);

    const plan = buildrootPlan(next, { ...options, previous: config });
    assert.equal(plan.decision, "incremental");
    assert.deepEqual(plan.steps.map((step) => step.id), ["configure", "build"]);
});

test("buildrootPlan rejects malformed frozen inputs", () => {
    const rejects = (mutate: (draft: BuildrootBuildConfig) => void) => {
        const draft = structuredClone(config) as BuildrootBuildConfig;
        mutate(draft);
        assert.throws(
            () => buildrootPlan(draft, options),
            (error: unknown) => error instanceof BuildrootPlanError && error.code === "InvalidBuildrootConfig",
        );
    };
    rejects((draft) => { draft.buildrootCommit = "latest"; });
    rejects((draft) => { draft.externalTrees.push({ ...draft.externalTrees[0] }); });
    rejects((draft) => { draft.externalTrees[0].digest = "z".repeat(64); });
    rejects((draft) => { draft.expectedArtifacts = []; });
    assert.throws(
        () => buildrootPlan(config, { makePath: "make", outputDir: "/srv/out" }),
        (error: unknown) => error instanceof BuildrootPlanError && error.code === "InvalidBuildrootConfig",
    );
    assert.throws(
        () => buildrootPlan(config, { makePath: "/usr/bin/make", outputDir: "relative/out" }),
        (error: unknown) => error instanceof BuildrootPlanError && error.code === "InvalidBuildrootConfig",
    );
});
