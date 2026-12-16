import { createHash } from "node:crypto";

/**
 * Injected-process ESP-IDF build adapter (E04/E03 slice).
 *
 * No real process or filesystem access happens here: the caller injects a
 * {@link ProcessRunner} and an {@link ArtifactReader}. Planning is inert and
 * deterministic (an argv array, never a shell string); execution maps
 * timeout / cancellation / nonzero exit honestly and never reports success
 * without verifiable artifacts.
 */

export interface ProcessRunOptions {
    cwd: string;
    env: Readonly<Record<string, string>>;
    timeoutMs: number;
}

export interface ProcessRunResult {
    exitCode: number | null;
    stdout: string;
    stderr: string;
    timedOut?: boolean;
    cancelled?: boolean;
}

export interface ProcessRunner {
    run(
        command: string,
        args: readonly string[],
        options: ProcessRunOptions,
    ): ProcessRunResult | Promise<ProcessRunResult>;
}

export interface ArtifactReader {
    /** Returns the bytes at `path`, or null when the path does not exist. */
    read(path: string): Uint8Array | null | Promise<Uint8Array | null>;
    /** Optional directory listing (entry names or paths) used for discovery. */
    list?(dir: string): readonly string[] | Promise<readonly string[]>;
}

export const SUPPORTED_ESP_IDF_TARGETS = [
    "esp32",
    "esp32s2",
    "esp32s3",
    "esp32c2",
    "esp32c3",
    "esp32c6",
    "esp32h2",
    "esp32p4",
] as const;

export type EspIdfTarget = (typeof SUPPORTED_ESP_IDF_TARGETS)[number];

export interface InputProofRef {
    status: "provided" | "missing";
    ref?: string;
    digest?: string;
}

export interface EspIdfToolchain {
    /** Executable name/path for idf.py; defaults to "idf.py". No shell string. */
    command?: string;
    /** Absolute ESP-IDF checkout path, when known. */
    idfPath?: string;
}

export interface EspIdfBuildInput {
    projectDir: string;
    buildDir: string;
    target: string;
    toolchain?: string | EspIdfToolchain;
    /**
     * Environment entries allowed through to the build, either as a record of
     * entries to pass, or as allowlisted keys applied to `env`.
     * Secret-like keys are rejected either way.
     */
    envAllowlist?: Readonly<Record<string, string>> | readonly string[];
    env?: Readonly<Record<string, string>>;
    timeoutMs?: number;
    /** Application name used for `<project>.bin` / `<project>.elf` discovery. */
    projectName?: string;
    inputProof?: InputProofRef;
}

export interface EspIdfBuildPlan {
    command: string;
    argv: readonly string[];
    cwd: string;
    projectDir: string;
    buildDir: string;
    target: EspIdfTarget;
    toolchain?: EspIdfToolchain;
    env: Readonly<Record<string, string>>;
    timeoutMs: number;
    projectName?: string;
    inputProof: InputProofRef;
}

export class EspIdfPlanError extends Error {
    readonly code = "EspIdfPlanInvalid";
    constructor(message: string) {
        super(message);
        this.name = "EspIdfPlanError";
    }
}

export type EspIdfDiagnosticSeverity = "error" | "warning" | "info" | "note";

export interface EspDiagnostic {
    severity: EspIdfDiagnosticSeverity;
    message: string;
    source: "gcc" | "cmake" | "build";
    path?: string;
    line?: number;
    column?: number;
    raw: string;
}

export type EspIdfBuildStatus = "succeeded" | "failed" | "timeout" | "blocked";

export type ArtifactRole = "bootloader" | "partition-table" | "application-bin" | "application-elf";

export interface ArtifactEvidence {
    role: ArtifactRole;
    path: string;
    relativePath: string;
    exists: boolean;
    valid: boolean;
    size: number;
    sha256?: string;
}

export interface EspIdfBuildResult {
    status: EspIdfBuildStatus;
    command: string;
    argv: readonly string[];
    cwd: string;
    exitCode: number | null;
    timedOut: boolean;
    cancelled: boolean;
    diagnostics: EspDiagnostic[];
    artifacts: ArtifactEvidence[];
    missingArtifacts: string[];
    inputProof: InputProofRef;
    stdout: string;
    stderr: string;
    message: string;
}

export interface RunEspIdfBuildOptions {
    signal?: AbortSignal;
}

const DEFAULT_TIMEOUT_MS = 600_000;
const SECRET_LIKE_RE =
    /(SECRET|TOKEN|PASSWORD|PASSWD|PWD|API[_-]?KEY|PRIVATE[_-]?KEY|ACCESS[_-]?KEY|CREDENTIAL|BEARER|SESSION|COOKIE|AUTH)/iu;
const ENV_KEY_RE = /^[A-Za-z_][A-Za-z0-9_]*$/u;
const CONTROL_RE = /[\u0000-\u001f\u007f]/u;
const WINDOWS_ABSOLUTE_RE = /^[A-Za-z]:[\\/]/u;
const SHA256_HEX_RE = /^[0-9a-f]{64}$/iu;

export function isSecretLikeEnvKey(key: string): boolean {
    return SECRET_LIKE_RE.test(key);
}

function isAbsolutePath(p: string): boolean {
    return WINDOWS_ABSOLUTE_RE.test(p) || p.startsWith("/") || p.startsWith("\\\\");
}

function assertAbsolutePath(value: string, label: string): string {
    if (typeof value !== "string" || value.trim().length === 0) {
        throw new EspIdfPlanError(`${label} must be a non-empty absolute path`);
    }
    if (CONTROL_RE.test(value)) {
        throw new EspIdfPlanError(`${label} must not contain control characters`);
    }
    if (!isAbsolutePath(value)) {
        throw new EspIdfPlanError(`${label} must be an absolute path, got "${value}"`);
    }
    if (value.split(/[\\/]/u).includes("..")) {
        throw new EspIdfPlanError(`${label} must not contain ".." segments, got "${value}"`);
    }
    return value;
}

function assertNoShellWord(value: string, label: string): string {
    if (value.trim().length === 0 || /\s/u.test(value) || CONTROL_RE.test(value)) {
        throw new EspIdfPlanError(`${label} must be a single executable word without whitespace, got "${value}"`);
    }
    return value;
}

function resolveEnv(input: EspIdfBuildInput): Record<string, string> {
    const entries: Record<string, string> = {};
    const put = (key: string, value: string): void => {
        if (!ENV_KEY_RE.test(key)) {
            throw new EspIdfPlanError(`environment key "${key}" is not a valid identifier`);
        }
        if (isSecretLikeEnvKey(key)) {
            throw new EspIdfPlanError(`environment key "${key}" looks secret-like and is rejected`);
        }
        if (typeof value !== "string" || CONTROL_RE.test(value)) {
            throw new EspIdfPlanError(`environment value for "${key}" must be a string without control characters`);
        }
        entries[key] = value;
    };
    const allowlist = input.envAllowlist;
    if (Array.isArray(allowlist)) {
        const source = input.env ?? {};
        for (const key of allowlist) put(key, source[key] ?? "");
        // Only allowlisted keys present in `env` pass through; drop empty defaults.
        for (const key of Object.keys(entries)) {
            if (!(key in source)) delete entries[key];
        }
    } else {
        if (allowlist) for (const [k, v] of Object.entries(allowlist)) put(k, v);
        if (input.env) for (const [k, v] of Object.entries(input.env)) {
            if (allowlist && !(k in allowlist)) continue;
            put(k, v);
        }
    }
    return entries;
}

function resolveToolchain(
    toolchain: string | EspIdfToolchain | undefined,
): { command: string; resolved?: EspIdfToolchain } {
    if (toolchain === undefined) return { command: "idf.py" };
    if (typeof toolchain === "string") {
        return { command: assertNoShellWord(toolchain, "toolchain command"), resolved: { command: toolchain } };
    }
    const command = toolchain.command === undefined
        ? "idf.py"
        : assertNoShellWord(toolchain.command, "toolchain command");
    if (toolchain.idfPath !== undefined) assertAbsolutePath(toolchain.idfPath, "toolchain.idfPath");
    return { command, resolved: { ...toolchain, command } };
}

export function planEspIdfBuild(input: EspIdfBuildInput): EspIdfBuildPlan {
    const projectDir = assertAbsolutePath(input.projectDir, "projectDir");
    const buildDir = assertAbsolutePath(input.buildDir, "buildDir");
    if (typeof input.target !== "string" || !(SUPPORTED_ESP_IDF_TARGETS as readonly string[]).includes(input.target)) {
        throw new EspIdfPlanError(
            `target must be one of ${SUPPORTED_ESP_IDF_TARGETS.join(", ")}, got "${String(input.target)}"`,
        );
    }
    const target = input.target as EspIdfTarget;
    if (input.projectName !== undefined && !/^[A-Za-z0-9][A-Za-z0-9_.-]*$/u.test(input.projectName)) {
        throw new EspIdfPlanError(`projectName must be a plain file basename, got "${input.projectName}"`);
    }
    let timeoutMs = DEFAULT_TIMEOUT_MS;
    if (input.timeoutMs !== undefined) {
        if (!Number.isFinite(input.timeoutMs) || input.timeoutMs <= 0) {
            throw new EspIdfPlanError(`timeoutMs must be a positive finite number, got ${String(input.timeoutMs)}`);
        }
        timeoutMs = Math.floor(input.timeoutMs);
    }
    let inputProof: InputProofRef = { status: "missing" };
    if (input.inputProof !== undefined) {
        if (input.inputProof.status === "provided") {
            if (input.inputProof.digest !== undefined && !SHA256_HEX_RE.test(input.inputProof.digest)) {
                throw new EspIdfPlanError("inputProof.digest must be a 64-char hex SHA-256 when provided");
            }
            inputProof = Object.freeze({ ...input.inputProof }) as InputProofRef;
        } else if (input.inputProof.status !== "missing") {
            throw new EspIdfPlanError(`inputProof.status must be "provided" or "missing", got "${String(input.inputProof.status)}"`);
        }
    }
    const { command, resolved } = resolveToolchain(input.toolchain);
    const env = Object.freeze(resolveEnv(input));
    const argv = Object.freeze(["-B", buildDir, `-DIDF_TARGET=${target}`, "build"]);
    const plan: EspIdfBuildPlan = {
        command,
        argv,
        cwd: projectDir,
        projectDir,
        buildDir,
        target,
        ...(resolved ? { toolchain: Object.freeze(resolved) } : {}),
        env,
        timeoutMs,
        ...(input.projectName !== undefined ? { projectName: input.projectName } : {}),
        inputProof,
    };
    return Object.freeze(plan);
}

const GCC_DIAGNOSTIC_RE =
    /^(.+?):(\d+)(?::(\d+))?:\s+(fatal error|error|warning|note):\s*(.*)$/u;
const CMAKE_AT_RE = /^CMake Error(?:\s+at\s+(.+?):(\d+))?(?::\s*(.*))?$/iu;
const CMAKE_ERROR_RE = /^CMake Error\b.*$/iu;

function severityOf(word: string): EspIdfDiagnosticSeverity {
    const w = word.toLowerCase();
    if (w === "warning") return "warning";
    if (w === "note") return "note";
    return "error";
}

/** Parse GCC/CMake diagnostic lines; unrecognised lines yield no diagnostic (no guessing). */
export function parseEspIdfDiagnostics(output: string): EspDiagnostic[] {
    const diagnostics: EspDiagnostic[] = [];
    for (const rawLine of output.split(/\r?\n/u)) {
        const line = rawLine.trim();
        if (!line) continue;
        const cmakeAt = CMAKE_AT_RE.exec(line);
        if (cmakeAt && (cmakeAt[1] !== undefined || CMAKE_ERROR_RE.test(line))) {
            const diag: EspDiagnostic = {
                severity: "error",
                message: (cmakeAt[3] ?? line.replace(/^CMake Error\b[^:]*:?\s*/iu, "")).trim() || line,
                source: "cmake",
                raw: rawLine,
            };
            if (cmakeAt[1] !== undefined) {
                diag.path = cmakeAt[1].trim();
                diag.line = Number.parseInt(cmakeAt[2] ?? "", 10);
            }
            diagnostics.push(diag);
            continue;
        }
        const gcc = GCC_DIAGNOSTIC_RE.exec(line);
        if (gcc) {
            const diag: EspDiagnostic = {
                severity: severityOf(gcc[4] ?? "error"),
                message: (gcc[5] ?? "").trim(),
                source: "gcc",
                path: gcc[1]?.trim(),
                line: Number.parseInt(gcc[2] ?? "", 10),
                raw: rawLine,
            };
            if (gcc[3] !== undefined) diag.column = Number.parseInt(gcc[3], 10);
            diagnostics.push(diag);
        }
    }
    return diagnostics;
}

function joinPath(base: string, rel: string): string {
    return `${base.replace(/[\\/]+$/u, "")}/${rel.replace(/^\.?\//u, "")}`;
}

function sha256Hex(bytes: Uint8Array): string {
    return createHash("sha256").update(bytes).digest("hex");
}

async function readBytes(reader: ArtifactReader, path: string): Promise<Uint8Array | null> {
    const v = await reader.read(path);
    return v ?? null;
}

async function readJsonObject(
    reader: ArtifactReader,
    path: string,
): Promise<Record<string, unknown> | null> {
    const bytes = await readBytes(reader, path);
    if (!bytes || bytes.byteLength === 0) return null;
    try {
        const parsed: unknown = JSON.parse(new TextDecoder().decode(bytes));
        return typeof parsed === "object" && parsed !== null && !Array.isArray(parsed)
            ? (parsed as Record<string, unknown>)
            : null;
    } catch {
        return null;
    }
}

interface ExpectedArtifact { role: ArtifactRole; relativePath: string }

async function discoverExpectedArtifacts(
    plan: EspIdfBuildPlan,
    reader: ArtifactReader,
): Promise<ExpectedArtifact[]> {
    const expected: ExpectedArtifact[] = [
        { role: "bootloader", relativePath: "bootloader/bootloader.bin" },
        { role: "partition-table", relativePath: "partition_table/partition-table.bin" },
    ];
    let projectName = plan.projectName;

    if (!projectName) {
        const desc = await readJsonObject(reader, joinPath(plan.buildDir, "project_description.json"));
        const name = desc?.["project_name"];
        if (typeof name === "string" && /^[A-Za-z0-9][A-Za-z0-9_.-]*$/u.test(name)) projectName = name;
    }

    let mainBin: string | undefined;
    const flasher = await readJsonObject(reader, joinPath(plan.buildDir, "flasher_args.json"));
    const flashFiles = flasher?.["flash_files"];
    if (flashFiles && typeof flashFiles === "object" && !Array.isArray(flashFiles)) {
        const bins = Object.values(flashFiles as Record<string, unknown>)
            .filter((v): v is string => typeof v === "string")
            .map((v) => v.replace(/^\.\//u, ""))
            .filter((v) => v.endsWith(".bin") && !v.includes("bootloader") && !v.includes("partition"))
            .sort();
        if (bins[0]) mainBin = bins[0];
    }
    if (!mainBin && projectName) mainBin = `${projectName}.bin`;

    let mainElf: string | undefined;
    if (projectName) {
        mainElf = `${projectName}.elf`;
    } else if (reader.list) {
        const entries = await reader.list(plan.buildDir);
        const elfs = entries
            .map((e) => e.split(/[\\/]/u).pop() ?? e)
            .filter((n) => n.endsWith(".elf"))
            .sort();
        if (elfs[0]) {
            mainElf = elfs[0];
            if (!mainBin) {
                const binName = `${elfs[0].replace(/\.elf$/u, "")}.bin`;
                const hasBin = entries.some((e) => (e.split(/[\\/]/u).pop() ?? e) === binName);
                if (hasBin) mainBin = binName;
            }
        }
    }

    if (mainBin) expected.push({ role: "application-bin", relativePath: mainBin });
    if (mainElf) expected.push({ role: "application-elf", relativePath: mainElf });
    return expected;
}

export async function runEspIdfBuild(
    plan: EspIdfBuildPlan,
    runner: ProcessRunner,
    reader: ArtifactReader,
    options: RunEspIdfBuildOptions = {},
): Promise<EspIdfBuildResult> {
    const base = {
        command: plan.command,
        argv: plan.argv,
        cwd: plan.cwd,
        inputProof: plan.inputProof,
    };
    if (options.signal?.aborted) {
        return {
            ...base, status: "blocked", exitCode: null, timedOut: false, cancelled: true,
            diagnostics: [], artifacts: [], missingArtifacts: [],
            stdout: "", stderr: "",
            message: "build cancelled before the runner was invoked",
        };
    }

    let run: ProcessRunResult;
    try {
        run = await runner.run(plan.command, plan.argv, {
            cwd: plan.cwd,
            env: plan.env,
            timeoutMs: plan.timeoutMs,
        });
    } catch (err) {
        const message = err instanceof Error ? err.message : String(err);
        return {
            ...base, status: "blocked", exitCode: null, timedOut: false, cancelled: false,
            diagnostics: [{ severity: "error", message: `build runner failed: ${message}`, source: "build", raw: message }],
            artifacts: [], missingArtifacts: [], stdout: "", stderr: "",
            message: "build runner failed before producing a result",
        };
    }

    const diagnostics = [
        ...parseEspIdfDiagnostics(run.stdout ?? ""),
        ...parseEspIdfDiagnostics(run.stderr ?? ""),
    ];
    const timedOut = run.timedOut === true;
    const cancelled = run.cancelled === true || options.signal?.aborted === true;

    if (timedOut) {
        return {
            ...base, status: "timeout", exitCode: run.exitCode ?? null, timedOut: true, cancelled,
            diagnostics, artifacts: [], missingArtifacts: [],
            stdout: run.stdout ?? "", stderr: run.stderr ?? "",
            message: "build timed out; artifacts were not verified",
        };
    }
    if (cancelled) {
        return {
            ...base, status: "blocked", exitCode: run.exitCode ?? null, timedOut: false, cancelled: true,
            diagnostics, artifacts: [], missingArtifacts: [],
            stdout: run.stdout ?? "", stderr: run.stderr ?? "",
            message: "build was cancelled; artifacts were not verified",
        };
    }
    if (run.exitCode !== 0) {
        return {
            ...base, status: "failed", exitCode: run.exitCode ?? null, timedOut: false, cancelled: false,
            diagnostics, artifacts: [], missingArtifacts: [],
            stdout: run.stdout ?? "", stderr: run.stderr ?? "",
            message: `idf.py exited with code ${String(run.exitCode)}`,
        };
    }

    const expected = await discoverExpectedArtifacts(plan, reader);
    const artifacts: ArtifactEvidence[] = [];
    const missingArtifacts: string[] = [];
    for (const exp of expected) {
        const fullPath = joinPath(plan.buildDir, exp.relativePath);
        const bytes = await readBytes(reader, fullPath);
        if (!bytes) {
            artifacts.push({ role: exp.role, path: fullPath, relativePath: exp.relativePath, exists: false, valid: false, size: 0 });
            missingArtifacts.push(exp.relativePath);
        } else if (bytes.byteLength === 0) {
            artifacts.push({
                role: exp.role, path: fullPath, relativePath: exp.relativePath,
                exists: true, valid: false, size: 0, sha256: sha256Hex(bytes),
            });
            missingArtifacts.push(exp.relativePath);
        } else {
            artifacts.push({
                role: exp.role, path: fullPath, relativePath: exp.relativePath,
                exists: true, valid: true, size: bytes.byteLength, sha256: sha256Hex(bytes),
            });
        }
    }
    const hasApp = expected.some((e) => e.role === "application-bin") && expected.some((e) => e.role === "application-elf");
    if (!hasApp) missingArtifacts.push("<undiscovered-main-artifact>");

    if (missingArtifacts.length > 0) {
        return {
            ...base, status: "failed", exitCode: 0, timedOut: false, cancelled: false,
            diagnostics, artifacts, missingArtifacts,
            stdout: run.stdout ?? "", stderr: run.stderr ?? "",
            message: `idf.py succeeded but expected artifacts are missing/invalid: ${missingArtifacts.join(", ")}`,
        };
    }
    return {
        ...base, status: "succeeded", exitCode: 0, timedOut: false, cancelled: false,
        diagnostics, artifacts, missingArtifacts,
        stdout: run.stdout ?? "", stderr: run.stderr ?? "",
        message: "idf.py succeeded and all expected artifacts verified",
    };
}
