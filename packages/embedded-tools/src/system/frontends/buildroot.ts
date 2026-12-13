import type { BuildrootBuildConfig } from "../../../../contracts/src/system-integration.ts";

export class BuildrootPlanError extends Error {
    readonly code: "InvalidBuildrootConfig";

    constructor(code: "InvalidBuildrootConfig", message: string) {
        super(message);
        this.name = "BuildrootPlanError";
        this.code = code;
    }
}

export type RebuildDecision = "incremental" | "full-rebuild";

export interface BuildrootConfigDiff {
    decision: RebuildDecision;
    reasons: string[];
}

export interface BuildrootPlanStep {
    id: "clean-owned" | "configure" | "build";
    executable: string;
    args: string[];
    env: Record<string, string>;
}

export interface BuildrootPlan {
    decision: RebuildDecision;
    reasons: string[];
    externalTrees: BuildrootBuildConfig["externalTrees"];
    steps: BuildrootPlanStep[];
}

const COMMIT_PATTERN = /^[0-9a-f]{40}$/u;
const SHA256_PATTERN = /^[0-9a-f]{64}$/u;
const NAME_PATTERN = /^[A-Za-z0-9][A-Za-z0-9._-]*$/u;

function invalid(message: string): never {
    throw new BuildrootPlanError("InvalidBuildrootConfig", message);
}

function digestsDiffer(left: string, right: string): boolean {
    return left.toLowerCase() !== right.toLowerCase();
}

/**
 * Decides incremental vs full rebuild from config changes. Any toolchain
 * identity change (toolchain ref id/digest) or external-tree digest change
 * forces a full rebuild because outputs built under the old toolchain or
 * external tree cannot be trusted incrementally (section 7 cache rule).
 * Defconfig-only or overlay-only changes stay incremental.
 */
export function diffBuildrootConfig(previous: BuildrootBuildConfig, next: BuildrootBuildConfig): BuildrootConfigDiff {
    const reasons: string[] = [];
    if (digestsDiffer(previous.toolchainRef.digest, next.toolchainRef.digest)
        || previous.toolchainRef.id !== next.toolchainRef.id) {
        reasons.push("toolchain changed");
    }
    if (previous.externalTrees.length !== next.externalTrees.length) {
        reasons.push("external tree set changed");
    } else {
        for (let index = 0; index < previous.externalTrees.length; index++) {
            const before = previous.externalTrees[index];
            const after = next.externalTrees[index];
            if (before.name !== after.name || digestsDiffer(before.digest, after.digest)
                || digestsDiffer(before.ref.digest, after.ref.digest)) {
                reasons.push(`external tree ${after.name} changed`);
                break;
            }
        }
    }
    if (previous.buildrootCommit !== next.buildrootCommit) reasons.push("buildroot commit changed");
    if (reasons.length > 0) return { decision: "full-rebuild", reasons };
    if (digestsDiffer(previous.defconfigRef.digest, next.defconfigRef.digest)) {
        reasons.push("defconfig changed");
    }
    if (digestsDiffer(previous.effectiveConfigRef.digest, next.effectiveConfigRef.digest)) {
        reasons.push("effective config changed");
    }
    if (JSON.stringify(previous.rootfsOverlayRefs) !== JSON.stringify(next.rootfsOverlayRefs)) {
        reasons.push("rootfs overlay changed");
    }
    return { decision: "incremental", reasons };
}

/**
 * Builds the Buildroot execution plan from a frozen config. A full rebuild
 * starts with a clean step scoped to the owned output root only; the
 * executable is the pinned make path and all work happens in the isolated
 * O= output directory passed by the caller.
 */
export function buildrootPlan(
    config: BuildrootBuildConfig,
    options: { makePath: string; outputDir: string; previous?: BuildrootBuildConfig },
): BuildrootPlan {
    if (!options.makePath.startsWith("/")) invalid("makePath must be an absolute path");
    if (!options.outputDir.startsWith("/")) invalid("outputDir must be an absolute path");
    if (!COMMIT_PATTERN.test(config.buildrootCommit)) invalid("buildrootCommit must be a 40-hex commit");
    const names = new Set<string>();
    for (const tree of config.externalTrees) {
        if (!NAME_PATTERN.test(tree.name)) invalid(`external tree name is invalid: ${tree.name}`);
        if (names.has(tree.name)) invalid(`duplicate external tree name: ${tree.name}`);
        names.add(tree.name);
        if (!SHA256_PATTERN.test(tree.digest)) invalid(`external tree ${tree.name} digest must be sha256 hex`);
        if (!SHA256_PATTERN.test(tree.ref.digest)) invalid(`external tree ${tree.name} ref digest must be sha256 hex`);
        if (digestsDiffer(tree.digest, tree.ref.digest)) {
            invalid(`external tree ${tree.name} digest does not match its ref digest`);
        }
    }
    if (config.expectedArtifacts.length === 0) invalid("expectedArtifacts must not be empty");
    const diff = options.previous
        ? diffBuildrootConfig(options.previous, config)
        : { decision: "full-rebuild" as const, reasons: ["no previous configuration"] };
    const externalEnv: Record<string, string> = config.externalTrees.length > 0
        ? { BR2_EXTERNAL: config.externalTrees.map((tree) => `${tree.name}=${tree.ref.id}`).join(":") }
        : {};
    const steps: BuildrootPlanStep[] = [];
    if (diff.decision === "full-rebuild") {
        steps.push({
            id: "clean-owned",
            executable: options.makePath,
            args: ["-C", options.outputDir, "clean"],
            env: {},
        });
    }
    steps.push(
        {
            id: "configure",
            executable: options.makePath,
            args: ["-C", options.outputDir, "defconfig", `BR2_DEFCONFIG=${config.defconfigRef.id}`],
            env: externalEnv,
        },
        {
            id: "build",
            executable: options.makePath,
            args: ["-C", options.outputDir],
            env: externalEnv,
        },
    );
    return {
        decision: diff.decision,
        reasons: diff.reasons,
        externalTrees: config.externalTrees.map((tree) => ({ ...tree, ref: { ...tree.ref } })),
        steps,
    };
}
