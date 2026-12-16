import { deepFreeze, digestOf } from "./common.ts";
import { toolchainEnvironmentDigest, type ToolchainEnvironment } from "./toolchain.ts";
import type { BuildPlan } from "./plan.ts";

export type ToolchainSwitchAction = "reuse" | "incremental" | "full-rebuild";

export type ToolchainSwitchReason =
    | "no-change"
    | "toolchain-pin-changed"
    | "toolchain-version-changed"
    | "toolchain-path-changed"
    | "toolchain-digest-changed"
    | "env-allowlist-changed"
    | "env-overrides-changed"
    | "source-manifest-changed"
    | "project-root-changed";

export interface ToolchainSwitchDecision {
    readonly action: ToolchainSwitchAction;
    readonly reasons: readonly ToolchainSwitchReason[];
    readonly invalidateArtifactProvenance: boolean;
    readonly previousPinDigest: string;
    readonly nextPinDigest: string;
    readonly previousSourceManifestDigest: string;
    readonly nextSourceManifestDigest: string;
    readonly decisionDigest: string;
}

export interface ToolchainSwitchInput {
    readonly previousPlan: Pick<BuildPlan, "project" | "toolchain" | "toolchainPinDigest">;
    readonly nextToolchain: ToolchainEnvironment;
    readonly nextSourceManifestDigest: string;
}

function pushReason(reasons: ToolchainSwitchReason[], reason: ToolchainSwitchReason): void {
    if (!reasons.includes(reason)) reasons.push(reason);
}

export function evaluateToolchainSwitch(input: ToolchainSwitchInput): ToolchainSwitchDecision {
    const previous = input.previousPlan;
    const nextPinDigest = toolchainEnvironmentDigest(input.nextToolchain);
    const previousPinDigest = previous.toolchainPinDigest;
    const reasons: ToolchainSwitchReason[] = [];

    const prevPin = previous.toolchain.pin;
    const nextPin = input.nextToolchain.pin;

    if (previousPinDigest !== nextPinDigest) {
        pushReason(reasons, "toolchain-pin-changed");
    }
    if (prevPin.version !== nextPin.version) pushReason(reasons, "toolchain-version-changed");
    if (prevPin.installPath !== nextPin.installPath) pushReason(reasons, "toolchain-path-changed");
    if (prevPin.executableDigest !== nextPin.executableDigest) pushReason(reasons, "toolchain-digest-changed");
    if (prevPin.tool !== nextPin.tool || prevPin.compiler !== nextPin.compiler || prevPin.architecture !== nextPin.architecture) {
        pushReason(reasons, "toolchain-pin-changed");
    }
    const prevAllow = JSON.stringify([...previous.toolchain.envAllowlist]);
    const nextAllow = JSON.stringify([...input.nextToolchain.envAllowlist]);
    if (prevAllow !== nextAllow) pushReason(reasons, "env-allowlist-changed");
    if (digestOf(previous.toolchain.envOverrides) !== digestOf(input.nextToolchain.envOverrides)) {
        pushReason(reasons, "env-overrides-changed");
    }
    if (previous.project.sourceManifestDigest !== input.nextSourceManifestDigest) {
        pushReason(reasons, "source-manifest-changed");
    }
    // project-root-changed not detectable from plan pair here but kept as explicit reason type for callers.

    let action: ToolchainSwitchAction;
    if (reasons.length === 0) {
        pushReason(reasons, "no-change");
        action = "reuse";
    } else {
        const pinOrEnvChanged = reasons.some((r) =>
            r === "toolchain-pin-changed" ||
            r === "toolchain-version-changed" ||
            r === "toolchain-path-changed" ||
            r === "toolchain-digest-changed" ||
            r === "env-allowlist-changed" ||
            r === "env-overrides-changed");
        const sourceChanged = reasons.includes("source-manifest-changed");
        // Any toolchain/env pin change invalidates old artifact provenance and requires full rebuild.
        // Source-only change allows incremental (caller may still choose full rebuild; this is the safe floor).
        if (pinOrEnvChanged) {
            action = "full-rebuild";
        } else if (sourceChanged) {
            action = "incremental";
        } else {
            action = "full-rebuild";
        }
    }

    const invalidateArtifactProvenance = action !== "reuse";
    const sortedReasons = deepFreeze([...reasons].sort());
    const decisionDigest = digestOf({
        action,
        reasons: sortedReasons,
        invalidateArtifactProvenance,
        previousPinDigest,
        nextPinDigest,
        previousSourceManifestDigest: previous.project.sourceManifestDigest,
        nextSourceManifestDigest: input.nextSourceManifestDigest,
    });

    return deepFreeze({
        action,
        reasons: sortedReasons,
        invalidateArtifactProvenance,
        previousPinDigest,
        nextPinDigest,
        previousSourceManifestDigest: previous.project.sourceManifestDigest,
        nextSourceManifestDigest: input.nextSourceManifestDigest,
        decisionDigest,
    });
}
