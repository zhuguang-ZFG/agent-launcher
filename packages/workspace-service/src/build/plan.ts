import {
    deepFreeze,
    digestOf,
    expectAbsolutePath,
    expectPinnedString,
    expectRecord,
    expectSha256,
    fail,
    isRecord,
    sortedUniqueStrings,
} from "./common.ts";
import {
    toolchainEnvironmentDigest,
    validateToolchainEnvironment,
    type ToolchainEnvironment,
} from "./toolchain.ts";

export interface BuildProjectIdentity {
    readonly projectId: string;
    readonly rootPath: string;
    readonly sourceManifestDigest: string;
}

export interface BuildStep {
    readonly id: string;
    readonly name: string;
    readonly argv: readonly string[];
    /** Optional working directory, absolute; must live inside project root. */
    readonly cwd?: string;
    readonly dependsOn: readonly string[];
    readonly timeoutMs: number;
}

export type BuildCancellationContract = "cooperative-signal-then-force-terminate";

export interface BuildPlan {
    readonly schemaVersion: 1;
    readonly project: BuildProjectIdentity;
    readonly toolchain: ToolchainEnvironment;
    readonly toolchainPinDigest: string;
    readonly ownedOutputDir: string;
    readonly steps: readonly BuildStep[];
    readonly envAllowlist: readonly string[];
    readonly envOverrides: Readonly<Record<string, string>>;
    readonly timeoutMs: number;
    readonly cancellation: BuildCancellationContract;
    readonly provenanceDigest: string;
}

export interface BuildPlanInput {
    readonly projectId: string;
    readonly projectRoot: string;
    readonly sourceManifestDigest: string;
    readonly toolchain: ToolchainEnvironment;
    readonly ownedOutputDir: string;
    readonly steps: ReadonlyArray<{
        readonly id: string;
        readonly name: string;
        readonly argv: readonly string[];
        readonly cwd?: string;
        readonly dependsOn?: readonly string[];
        readonly timeoutMs?: number;
    }>;
    readonly defaultTimeoutMs: number;
}

function expectId(value: unknown, field: string): string {
    return expectPinnedString(value, field, {
        maxLength: 128,
        pattern: /^[A-Za-z0-9][A-Za-z0-9._:-]*$/u,
        patternCode: "invalid_format",
        patternMessage: `${field} must be a stable identifier`,
    });
}

function normalizePathForCompare(value: string): string {
    // Comparison-only normalization; does not touch filesystem.
    const replaced = value.replace(/\\/gu, "/");
    const isUnc = replaced.startsWith("//");
    const prefix = /^[A-Za-z]:/u.test(replaced) ? replaced.slice(0, 2).toLowerCase() : (isUnc ? "//" : "");
    const body = isUnc ? replaced.slice(2) : (prefix ? replaced.slice(2) : replaced);
    const parts = body.split("/").filter((p) => p.length > 0);
    const normalized = parts.join("/");
    if (prefix === "//") return `//${normalized}`;
    if (prefix) return `${prefix}/${normalized}`;
    return normalized.startsWith("/") ? `/${normalized}` : normalized;
}

function isPathInside(root: string, candidate: string): boolean {
    const r = normalizePathForCompare(root);
    const c = normalizePathForCompare(candidate);
    if (r === c) return true;
    const rootPrefix = r.endsWith("/") ? r : `${r}/`;
    return c.startsWith(rootPrefix);
}

function expectOwnedOutputDir(value: unknown, projectRoot: string): string {
    const dir = expectAbsolutePath(value, "buildPlan.ownedOutputDir");
    if (!isPathInside(projectRoot, dir)) {
        fail("outside_project", "buildPlan.ownedOutputDir", "ownedOutputDir must be inside projectRoot");
    }
    if (normalizePathForCompare(dir) === normalizePathForCompare(projectRoot)) {
        fail("invalid_output_dir", "buildPlan.ownedOutputDir", "ownedOutputDir must not equal projectRoot");
    }
    return dir;
}

function expectTimeout(value: unknown, field: string): number {
    if (typeof value !== "number" || !Number.isInteger(value) || value <= 0 || value > 86_400_000) {
        fail("invalid_timeout", field, `${field} must be a positive integer millisecond timeout`);
    }
    return value;
}

function expectArgv(value: unknown, field: string): readonly string[] {
    if (!Array.isArray(value) || value.length === 0) fail("invalid_argv", field, `${field} must be a non-empty array`);
    const argv = value.map((item, index) => {
        if (typeof item !== "string") fail("invalid_type", `${field}[${index}]`, `${field}[${index}] must be a string`);
        if (item.length === 0) fail("invalid_argv", `${field}[${index}]`, `${field}[${index}] must not be empty`);
        if (/[\u0000-\u001f\u007f]/u.test(item)) {
            fail("control_chars", `${field}[${index}]`, `${field}[${index}] must not contain control characters`);
        }
        if (item.length > 32768) fail("too_long", `${field}[${index}]`, `${field}[${index}] is too long`);
        return item;
    });
    return deepFreeze(argv);
}

function validateSteps(
    input: BuildPlanInput["steps"],
    projectRoot: string,
    defaultTimeoutMs: number,
): readonly BuildStep[] {
    if (!Array.isArray(input) || input.length === 0) {
        fail("invalid_steps", "buildPlan.steps", "buildPlan.steps must be a non-empty array");
    }
    const seen = new Set<string>();
    const steps = input.map((raw, index) => {
        if (!isRecord(raw)) fail("invalid_type", `buildPlan.steps[${index}]`, "step must be an object");
        const id = expectId(raw.id, `buildPlan.steps[${index}].id`);
        if (seen.has(id)) fail("duplicate_step", `buildPlan.steps[${index}].id`, `duplicate step id: ${id}`);
        seen.add(id);
        const name = expectPinnedString(raw.name, `buildPlan.steps[${index}].name`, { maxLength: 256 });
        const argv = expectArgv(raw.argv, `buildPlan.steps[${index}].argv`);
        let cwd: string | undefined;
        if (raw.cwd !== undefined) {
            cwd = expectAbsolutePath(raw.cwd, `buildPlan.steps[${index}].cwd`);
            if (!isPathInside(projectRoot, cwd)) {
                fail("outside_project", `buildPlan.steps[${index}].cwd`, "step cwd must be inside projectRoot");
            }
        }
        const dependsOn = raw.dependsOn === undefined
            ? deepFreeze([])
            : deepFreeze(sortedUniqueStrings(raw.dependsOn, `buildPlan.steps[${index}].dependsOn`).map((dep) => {
                return expectId(dep, `buildPlan.steps[${index}].dependsOn`);
            }));
        const timeoutMs = raw.timeoutMs === undefined
            ? defaultTimeoutMs
            : expectTimeout(raw.timeoutMs, `buildPlan.steps[${index}].timeoutMs`);
        const step: BuildStep = { id, name, argv, ...(cwd ? { cwd } : {}), dependsOn, timeoutMs };
        return deepFreeze(step);
    });

    // Validate dependency graph: existing nodes, no self-deps, no cycles.
    const ids = new Set(steps.map((s) => s.id));
    for (const step of steps) {
        for (const dep of step.dependsOn) {
            if (dep === step.id) fail("invalid_graph", `buildPlan.steps.${step.id}`, `step ${step.id} depends on itself`);
            if (!ids.has(dep)) fail("invalid_graph", `buildPlan.steps.${step.id}`, `step ${step.id} depends on unknown step ${dep}`);
        }
    }
    // cycle check
    const visiting = new Set<string>();
    const done = new Set<string>();
    const byId = new Map(steps.map((s) => [s.id, s]));
    const visit = (id: string): void => {
        if (done.has(id)) return;
        if (visiting.has(id)) fail("invalid_graph", "buildPlan.steps", "step dependency graph contains a cycle");
        visiting.add(id);
        for (const dep of byId.get(id)?.dependsOn ?? []) visit(dep);
        visiting.delete(id);
        done.add(id);
    };
    for (const step of steps) visit(step.id);

    return deepFreeze(steps);
}

export function generateBuildPlan(input: BuildPlanInput): BuildPlan {
    if (!isRecord(input)) fail("invalid_type", "buildPlan", "buildPlan input must be an object");
    const projectRoot = expectAbsolutePath(input.projectRoot, "buildPlan.projectRoot");
    const project: BuildProjectIdentity = {
        projectId: expectPinnedString(input.projectId, "buildPlan.projectId", { maxLength: 256 }),
        rootPath: projectRoot,
        sourceManifestDigest: expectSha256(input.sourceManifestDigest, "buildPlan.sourceManifestDigest"),
    };
    const toolchain = validateToolchainEnvironment(input.toolchain);
    const ownedOutputDir = expectOwnedOutputDir(input.ownedOutputDir, projectRoot);
    const defaultTimeoutMs = expectTimeout(input.defaultTimeoutMs, "buildPlan.defaultTimeoutMs");
    const steps = validateSteps(input.steps, projectRoot, defaultTimeoutMs);

    // Plan env policy is the toolchain env policy, frozen into plan (no secrets, explicit allowlist/overrides).
    const envAllowlist = toolchain.envAllowlist;
    const envOverrides = toolchain.envOverrides;

    const provenanceDigest = digestOf({
        schemaVersion: 1,
        project,
        toolchain: toolchainEnvironmentDigest(toolchain),
        ownedOutputDir,
        steps: steps.map((s) => ({
            id: s.id,
            name: s.name,
            argv: [...s.argv],
            ...(s.cwd ? { cwd: s.cwd } : {}),
            dependsOn: [...s.dependsOn],
            timeoutMs: s.timeoutMs,
        })),
        envAllowlist: [...envAllowlist],
        envOverrides,
        defaultTimeoutMs,
        cancellation: "cooperative-signal-then-force-terminate",
    });

    const plan: BuildPlan = {
        schemaVersion: 1,
        project,
        toolchain,
        toolchainPinDigest: toolchainEnvironmentDigest(toolchain),
        ownedOutputDir,
        steps,
        envAllowlist,
        envOverrides,
        timeoutMs: defaultTimeoutMs,
        cancellation: "cooperative-signal-then-force-terminate",
        provenanceDigest,
    };
    return deepFreeze(plan);
}

export function buildPlanDigest(plan: BuildPlan): string {
    return plan.provenanceDigest;
}
