import assert from "node:assert/strict";
import { readFileSync, readdirSync } from "node:fs";
import { join } from "node:path";
import { test } from "node:test";
import {
    attestArtifacts,
    buildPlanDigest,
    evaluateToolchainSwitch,
    generateBuildPlan,
    toolchainEnvironmentDigest,
    validateToolchainEnvironment,
    validateToolchainPin,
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
            {
                id: "configure",
                name: "Configure",
                argv: ["C:/toolchains/cmake/bin/cmake.exe", "-S", "C:/ws/project-a", "-B", "C:/ws/project-a/out/build"],
                cwd: "C:/ws/project-a",
                timeoutMs: 60_000,
            },
            {
                id: "build",
                name: "Build",
                argv: ["C:/toolchains/cmake/bin/cmake.exe", "--build", "C:/ws/project-a/out/build"],
                cwd: "C:/ws/project-a",
                dependsOn: ["configure"],
                timeoutMs: 120_000,
            },
        ],
        defaultTimeoutMs: 300_000,
        ...overrides,
    };
}

test("toolchain pin validation accepts a fully pinned toolchain", () => {
    const validated = validateToolchainPin(pin());
    assert.equal(validated.tool, "cmake");
    assert.equal(validated.version, "18.1.3");
    assert.equal(validated.architecture, "x86_64");
    assert.equal(validated.executableDigest, "a".repeat(64));
    assert.equal(Object.isFrozen(validated), true);
});

test("toolchain pin validation rejects unpinned, relative, or control-char inputs", () => {
    assert.throws(() => validateToolchainPin(pin({ version: "latest" })), /pinned version/);
    assert.throws(() => validateToolchainPin(pin({ version: "^18.1.0" })), /pinned version/);
    assert.throws(() => validateToolchainPin(pin({ version: "18.x" })), /pinned version/);
    assert.throws(() => validateToolchainPin(pin({ version: "" })), /must not be empty/);
    assert.throws(() => validateToolchainPin(pin({ architecture: "any" })), /concrete architecture/);
    assert.throws(() => validateToolchainPin(pin({ architecture: "native" })), /concrete architecture/);
    assert.throws(() => validateToolchainPin(pin({ executableDigest: "ZZZ" })), /SHA-256/);
    assert.throws(() => validateToolchainPin(pin({ installPath: "relative/bin/clang" })), /absolute path/);
    assert.throws(() => validateToolchainPin(pin({ installPath: "C:relative\\clang.exe" })), /absolute path/);
    assert.throws(() => validateToolchainPin(pin({ installPath: "C:/toolchains/../clang.exe" })), /relative path segments/);
    assert.throws(() => validateToolchainPin(pin({ tool: "cmake\noops" })), /control characters/);
    assert.throws(() => validateToolchainPin(pin({ compiler: " clang " })), /surrounding whitespace/);
});

test("toolchain environment validation rejects secret env keys/values and ambiguous overrides", () => {
    assert.throws(() => validateToolchainEnvironment(env({ envOverrides: { API_TOKEN: "abc" } })), /must not reference a secret/);
    assert.throws(() => validateToolchainEnvironment(env({ envOverrides: { SAFE: "Bearer secret" } })), /secret value/);
    assert.throws(
        () => validateToolchainEnvironment(env({ envAllowlist: ["PATH"], envOverrides: { PATH: "C:/bin" } })),
        /also defined in envOverrides/,
    );

    const validated = validateToolchainEnvironment(env());
    assert.deepEqual([...validated.envAllowlist], ["Path", "SystemRoot"]);
    assert.equal(Object.isFrozen(validated), true);
    assert.equal(Object.isFrozen(validated.envOverrides), true);
});

test("build plan generation is deterministic, inert, and digest-stable", () => {
    const input = planInput();
    const a = generateBuildPlan(input);
    const b = generateBuildPlan(input);

    assert.deepEqual(a, b);
    assert.equal(a.provenanceDigest, b.provenanceDigest);
    assert.equal(buildPlanDigest(a), a.provenanceDigest);
    assert.equal(a.schemaVersion, 1);
    assert.equal(a.cancellation, "cooperative-signal-then-force-terminate");
    assert.equal(a.project.projectId, "proj-1");
    assert.equal(a.project.rootPath, "C:/ws/project-a");
    assert.equal(a.project.sourceManifestDigest, "b".repeat(64));
    assert.equal(a.ownedOutputDir, "C:/ws/project-a/out/build");
    assert.equal(a.toolchainPinDigest, toolchainEnvironmentDigest(env()));
    assert.deepEqual(a.steps.map((s) => s.id), ["configure", "build"]);
    assert.deepEqual([...a.steps[1]!.dependsOn], ["configure"]);
    assert.deepEqual([...a.steps[0]!.argv], ["C:/toolchains/cmake/bin/cmake.exe", "-S", "C:/ws/project-a", "-B", "C:/ws/project-a/out/build"]);
    assert.equal(Object.isFrozen(a), true);
    assert.equal(Object.isFrozen(a.steps), true);
    assert.equal(Object.isFrozen(a.steps[0]!.argv), true);
    assert.equal(Object.isFrozen(a.envOverrides), true);

    // Inert data only: no callable step runner, only data fields.
    for (const step of a.steps) {
        assert.equal(typeof step.argv[0], "string");
        assert.equal("run" in step, false);
        assert.equal("spawn" in step, false);
    }
});

test("build plan validation rejects bad output dirs, graph errors, and bad args", () => {
    assert.throws(
        () => generateBuildPlan(planInput({ ownedOutputDir: "C:/ws/other/out" })),
        /inside projectRoot/,
    );
    assert.throws(
        () => generateBuildPlan(planInput({ ownedOutputDir: "C:/ws/project-a" })),
        /must not equal projectRoot/,
    );
    assert.throws(
        () => generateBuildPlan(planInput({ ownedOutputDir: "out/build" })),
        /absolute path/,
    );
    assert.throws(
        () => generateBuildPlan(planInput({
            steps: [
                { id: "build", name: "Build", argv: ["make"], dependsOn: ["missing"] },
            ],
        })),
        /unknown step/,
    );
    assert.throws(
        () => generateBuildPlan(planInput({
            steps: [
                { id: "a", name: "A", argv: ["make", "a"], dependsOn: ["b"] },
                { id: "b", name: "B", argv: ["make", "b"], dependsOn: ["a"] },
            ],
        })),
        /cycle/,
    );
    assert.throws(
        () => generateBuildPlan(planInput({
            steps: [{ id: "a", name: "A", argv: ["echo", "ok\u0000bad"] }],
        })),
        /control characters/,
    );
    assert.throws(
        () => generateBuildPlan(planInput({
            steps: [{ id: "a", name: "A", argv: [] }],
        })),
        /non-empty array/,
    );
});
