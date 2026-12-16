import assert from "node:assert/strict";
import { readFileSync, readdirSync } from "node:fs";
import { join } from "node:path";
import { test } from "node:test";
import {
    attestArtifacts,
    evaluateToolchainSwitch,
    generateBuildPlan,
    sha256Hex,
    toolchainEnvironmentDigest,
    type BuildPlanInput,
    type ToolchainEnvironment,
} from "../../../packages/workspace-service/src/build/index.ts";

function pin(overrides: Partial<Record<string, string>> = {}) {
    return {
        tool: "cmake",
        compiler: "clang",
        version: "18.1.3",
        architecture: "x86_64",
        executableDigest: "a".repeat(64),
        installPath: "C:/toolchains/clang-18.1.3/bin/clang.exe",
        ...overrides,
    };
}

function env(overrides: Partial<ToolchainEnvironment> = {}): ToolchainEnvironment {
    return {
        name: "win-clang-18",
        pin: pin() as ToolchainEnvironment["pin"],
        envAllowlist: ["Path", "SystemRoot"],
        envOverrides: { CMAKE_EXPORT_COMPILE_COMMANDS: "1" },
        ...overrides,
    } as ToolchainEnvironment;
}

function planInput(overrides: Partial<BuildPlanInput> = {}): BuildPlanInput {
    return {
        projectId: "proj-1",
        projectRoot: "C:/ws/project-a",
        sourceManifestDigest: "b".repeat(64),
        toolchain: env(),
        ownedOutputDir: "C:/ws/project-a/out/build",
        steps: [
            { id: "configure", name: "Configure", argv: ["cmake", "-S", "."], cwd: "C:/ws/project-a" },
            { id: "build", name: "Build", argv: ["cmake", "--build", "."], cwd: "C:/ws/project-a", dependsOn: ["configure"] },
        ],
        defaultTimeoutMs: 300_000,
        ...overrides,
    };
}

test("toolchain switch returns reuse/no-change when pin and source are identical", () => {
    const plan = generateBuildPlan(planInput());
    const decision = evaluateToolchainSwitch({
        previousPlan: plan,
        nextToolchain: env(),
        nextSourceManifestDigest: plan.project.sourceManifestDigest,
    });
    assert.equal(decision.action, "reuse");
    assert.deepEqual([...decision.reasons], ["no-change"]);
    assert.equal(decision.invalidateArtifactProvenance, false);
    assert.equal(decision.previousPinDigest, decision.nextPinDigest);
    assert.equal(decision.decisionDigest.length, 64);
});

test("toolchain switch requests full rebuild and provenance invalidation when pin changes", () => {
    const plan = generateBuildPlan(planInput());
    const nextToolchain = env({
        name: "win-clang-19",
        pin: pin({ version: "19.1.0", executableDigest: "c".repeat(64), installPath: "C:/toolchains/clang-19.1.0/bin/clang.exe" }) as ToolchainEnvironment["pin"],
    });
    const decision = evaluateToolchainSwitch({
        previousPlan: plan,
        nextToolchain,
        nextSourceManifestDigest: plan.project.sourceManifestDigest,
    });
    assert.equal(decision.action, "full-rebuild");
    assert.equal(decision.invalidateArtifactProvenance, true);
    assert.ok(decision.reasons.includes("toolchain-pin-changed"));
    assert.ok(decision.reasons.includes("toolchain-version-changed"));
    assert.ok(decision.reasons.includes("toolchain-path-changed"));
    assert.ok(decision.reasons.includes("toolchain-digest-changed"));
    assert.notEqual(decision.previousPinDigest, decision.nextPinDigest);
    assert.equal(decision.nextPinDigest, toolchainEnvironmentDigest(nextToolchain));
});

test("toolchain switch treats source-only changes as incremental but stale for old provenance", () => {
    const plan = generateBuildPlan(planInput());
    const decision = evaluateToolchainSwitch({
        previousPlan: plan,
        nextToolchain: env(),
        nextSourceManifestDigest: "d".repeat(64),
    });
    assert.equal(decision.action, "incremental");
    assert.deepEqual([...decision.reasons], ["source-manifest-changed"]);
    assert.equal(decision.invalidateArtifactProvenance, true);
});

test("toolchain switch treats env allowlist/override changes as full rebuild", () => {
    const plan = generateBuildPlan(planInput());
    const allowlistDecision = evaluateToolchainSwitch({
        previousPlan: plan,
        nextToolchain: env({ envAllowlist: ["Path"] }),
        nextSourceManifestDigest: plan.project.sourceManifestDigest,
    });
    assert.equal(allowlistDecision.action, "full-rebuild");
    assert.ok(allowlistDecision.reasons.includes("env-allowlist-changed"));

    const overrideDecision = evaluateToolchainSwitch({
        previousPlan: plan,
        nextToolchain: env({ envOverrides: { CMAKE_EXPORT_COMPILE_COMMANDS: "0" } }),
        nextSourceManifestDigest: plan.project.sourceManifestDigest,
    });
    assert.equal(overrideDecision.action, "full-rebuild");
    assert.ok(overrideDecision.reasons.includes("env-overrides-changed"));
});

test("artifact attestation passes for exact owned artifacts", () => {
    const bytes = new TextEncoder().encode("firmware-binary");
    const report = attestArtifacts("C:/ws/project-a/out/build", [
        { relativePath: "firmware/app.elf", sha256: sha256Hex(bytes), byteLength: bytes.byteLength, producingStep: "link" },
    ], [
        { relativePath: "firmware/app.elf", present: true, bytes, producingStep: "link" },
    ]);
    assert.equal(report.ok, true);
    assert.deepEqual([...report.issues], []);
    assert.deepEqual([...report.missing], []);
    assert.deepEqual([...report.extra], []);
    assert.deepEqual([...report.stale], []);
    assert.deepEqual([...report.escaped], []);
    assert.deepEqual([...report.checked], ["firmware/app.elf"]);
});

test("artifact attestation reports stale, missing, extra, and escaped paths", () => {
    const good = new TextEncoder().encode("ok");
    const report = attestArtifacts("C:/ws/project-a/out/build", [
        { relativePath: "bin/app.elf", sha256: sha256Hex(good), byteLength: good.byteLength, producingStep: "link" },
        { relativePath: "bin/app.map", sha256: "e".repeat(64), byteLength: 10, producingStep: "link" },
    ], [
        { relativePath: "bin/app.elf", present: true, sha256: "f".repeat(64), byteLength: 99, producingStep: "compile" },
        { relativePath: "../escape.bin", present: true, sha256: "0".repeat(64), byteLength: 0, producingStep: "bad" },
        { relativePath: "bin/unexpected.bin", present: true, sha256: "1".repeat(64), byteLength: 1, producingStep: "link" },
    ]);
    assert.equal(report.ok, false);
    assert.deepEqual([...report.missing], ["bin/app.map"]);
    assert.deepEqual([...report.extra], ["bin/unexpected.bin"]);
    assert.deepEqual([...report.stale], ["bin/app.elf"]);
    assert.deepEqual([...report.escaped], ["../escape.bin"]);
    assert.ok(report.issues.some((i) => i.kind === "stale" && i.relativePath === "bin/app.elf"));
    assert.ok(report.issues.some((i) => i.kind === "missing" && i.relativePath === "bin/app.map"));
    assert.ok(report.issues.some((i) => i.kind === "extra" && i.relativePath === "bin/unexpected.bin"));
    assert.ok(report.issues.some((i) => i.kind === "escape" && i.relativePath === "../escape.bin"));
});

test("artifact attestation treats missing-present records as missing", () => {
    const report = attestArtifacts("C:/ws/out", [
        { relativePath: "a.bin", sha256: "1".repeat(64), byteLength: 1, producingStep: "s" },
    ], [
        { relativePath: "a.bin", present: false },
    ]);
    assert.equal(report.ok, false);
    assert.deepEqual([...report.missing], []);
    assert.equal(report.issues[0]?.kind, "missing");
    assert.match(report.issues[0]?.message ?? "", /not present/);
});

test("build module source contains no process execution imports", () => {
    const dir = join(process.cwd(), "packages/workspace-service/src/build");
    const files = readdirSync(dir).filter((name) => name.endsWith(".ts"));
    assert.ok(files.length >= 5);
    for (const name of files) {
        const source = readFileSync(join(dir, name), "utf8");
        assert.doesNotMatch(source, /node:child_process/u, `${name} must not import node:child_process`);
        assert.doesNotMatch(source, /from\s+["']child_process["']/u, `${name} must not import child_process`);
        assert.doesNotMatch(source, /\bspawnSync\b|\bexecSync\b|\bexecFileSync\b|\bfork\b/u, `${name} must not call process execution APIs`);
    }
});
