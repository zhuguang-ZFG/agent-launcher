import type { YoctoBuildConfig } from "../../../../contracts/src/system-integration.ts";

export class YoctoPlanError extends Error {
    readonly code: "InvalidYoctoConfig" | "MissingYoctoPin";

    constructor(code: "InvalidYoctoConfig" | "MissingYoctoPin", message: string) {
        super(message);
        this.name = "YoctoPlanError";
        this.code = code;
    }
}

export interface YoctoPlanStep {
    id: "fetch-sources" | "build-image";
    /** Authorization boundary: source fetch (network/fetchers) is authorized separately from recipe execution. */
    authorizationBoundary: "source-fetch" | "recipe-execution";
    executable: string;
    args: string[];
    env: Record<string, string>;
}

export interface YoctoPlan {
    machine: string;
    distro: string;
    imageRecipe: string;
    layers: YoctoBuildConfig["layers"];
    steps: YoctoPlanStep[];
}

const COMMIT_PATTERN = /^[0-9a-f]{40}$/u;
const SHA256_PATTERN = /^[0-9a-f]{64}$/u;
const NAME_PATTERN = /^[A-Za-z0-9][A-Za-z0-9._-]*$/u;

function invalid(message: string): never {
    throw new YoctoPlanError("InvalidYoctoConfig", message);
}

/**
 * Builds the two-step Yocto execution plan from a frozen config.
 * Fetch and recipe execution stay separate authorization boundaries.
 * BB_NO_NETWORK is set only on the build step: it controls the fetcher,
 * it does not by itself prove recipe execution is network-isolated
 * (section 6.2 network policy remains the caller's responsibility).
 */
export function yoctoPlan(config: YoctoBuildConfig, options: { bitbakePath: string }): YoctoPlan {
    if (!options.bitbakePath.startsWith("/")) invalid("bitbakePath must be an absolute path");
    if (!COMMIT_PATTERN.test(config.pokyCommit)) invalid("pokyCommit must be a 40-hex commit");
    if (!COMMIT_PATTERN.test(config.bitbakeCommit)) invalid("bitbakeCommit must be a 40-hex commit");
    if (config.layers.length === 0) invalid("layers must not be empty");
    const names = new Set<string>();
    for (const layer of config.layers) {
        if (!NAME_PATTERN.test(layer.name)) invalid(`layer name is invalid: ${layer.name}`);
        if (names.has(layer.name)) invalid(`duplicate layer name: ${layer.name}`);
        names.add(layer.name);
        if (!NAME_PATTERN.test(layer.ref)) invalid(`layer ref is invalid: ${layer.ref}`);
        if (!COMMIT_PATTERN.test(layer.commit)) invalid(`layer ${layer.name} commit must be 40-hex`);
    }
    if (config.imageRecipe === "") invalid("imageRecipe must be non-empty");
    if (!NAME_PATTERN.test(config.machine)) invalid(`machine is invalid: ${config.machine}`);
    if (!NAME_PATTERN.test(config.distro)) invalid(`distro is invalid: ${config.distro}`);
    for (const pin of config.sourceRevisionPins) {
        if (!COMMIT_PATTERN.test(pin.srcrev)) invalid(`pin for ${pin.recipe} srcrev must be 40-hex`);
        if (!SHA256_PATTERN.test(pin.sourceDigest)) invalid(`pin for ${pin.recipe} sourceDigest must be sha256 hex`);
    }
    if (config.expectedArtifacts.length === 0) invalid("expectedArtifacts must not be empty");
    const fetchArgs = [
        "--continue",
        ...config.sourceRevisionPins.map((pin) => `${pin.recipe}:do_fetch`),
    ];
    return {
        machine: config.machine,
        distro: config.distro,
        imageRecipe: config.imageRecipe,
        layers: config.layers.map((layer) => ({ ...layer })),
        steps: [
            {
                id: "fetch-sources",
                authorizationBoundary: "source-fetch",
                executable: options.bitbakePath,
                args: fetchArgs,
                env: {},
            },
            {
                id: "build-image",
                authorizationBoundary: "recipe-execution",
                executable: options.bitbakePath,
                args: ["--continue", config.imageRecipe],
                env: { BB_NO_NETWORK: "1" },
            },
        ],
    };
}

export interface YoctoTaskDiagnostic {
    /** Producing task identity when the log line carries one; otherwise null (never guessed from neighbours). */
    task: string | null;
    severity: "error" | "warning" | "note";
    message: string;
    rawLine: string;
}

const TASK_LINE_PATTERN = /^(?<severity>ERROR|WARNING|NOTE):\s+(?<task>\S+)\s+do_[A-Za-z0-9_]+:\s*(?<message>.*)$/u;
const SEVERITY_LINE_PATTERN = /^(?<severity>ERROR|WARNING|NOTE):\s+(?<message>.*)$/u;

/**
 * Parses bitbake-style log lines into task diagnostics. Lines without a
 * task identity are kept with task=null; attribution is never inferred
 * from neighbouring lines, and unmatched lines are preserved raw.
 */
export function parseYoctoTaskDiagnostics(logText: string): YoctoTaskDiagnostic[] {
    const diagnostics: YoctoTaskDiagnostic[] = [];
    for (const rawLine of logText.split(/\r?\n/u)) {
        if (rawLine === "") continue;
        const taskMatch = TASK_LINE_PATTERN.exec(rawLine);
        if (taskMatch?.groups) {
            const severity = taskMatch.groups.severity.toLowerCase() as YoctoTaskDiagnostic["severity"];
            diagnostics.push({ task: taskMatch.groups.task, severity, message: taskMatch.groups.message, rawLine });
            continue;
        }
        const severityMatch = SEVERITY_LINE_PATTERN.exec(rawLine);
        if (severityMatch?.groups) {
            const severity = severityMatch.groups.severity.toLowerCase() as YoctoTaskDiagnostic["severity"];
            diagnostics.push({ task: null, severity, message: severityMatch.groups.message, rawLine });
            continue;
        }
        diagnostics.push({ task: null, severity: "note", message: rawLine, rawLine });
    }
    return diagnostics;
}
