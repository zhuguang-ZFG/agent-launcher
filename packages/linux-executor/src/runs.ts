import { createHash } from "node:crypto";
import { closeSync, constants, fstatSync, lstatSync, mkdirSync, openSync, readSync, realpathSync } from "node:fs";
import { basename, dirname, isAbsolute, join, resolve, sep } from "node:path";
import { HelperError } from "./inspect.ts";
import type { ExecutorCapabilityRegistry, RegisteredExecutable } from "./capabilities.ts";
import type { ProcessRunner, SpawnedProcess } from "./processes.ts";
import {
    acquireLock,
    ensureRunDirs,
    isValidRunId,
    loadRecord,
    releaseLock,
    saveRecord,
    type RunAuthority,
    type RunRecord,
    type RunStatus,
} from "./storage.ts";

export type { RunAuthority, RunRecord, RunStatus } from "./storage.ts";

export type RunViewStatus = RunStatus | "unknown";
export type RunRecordView = Omit<RunRecord, "status"> & { status: RunViewStatus };

export interface PrepareParams {
    remoteRunId: string;
    executable: string;
    args: string[];
    authority: RunAuthority;
}

export interface RunLifecycleDeps {
    runner: ProcessRunner;
    clock?: () => Date;
    sleep?: (milliseconds: number) => Promise<void>;
}

export interface RunDeps extends RunLifecycleDeps {
    registry: ExecutorCapabilityRegistry;
    /** Optional injection seam; the protocol supplies the real preflight. */
    filesystemPreflight?: (remoteRoot: string) => void;
}

const TERMINAL_STATUSES: Partial<Record<RunStatus, true>> = {
    succeeded: true,
    failed: true,
    cancelled: true,
};

function isTerminal(status: RunStatus): boolean {
    return TERMINAL_STATUSES[status] === true;
}

function invalid(message: string): never {
    throw new HelperError("InvalidRun", message);
}

function nowIso(deps: RunLifecycleDeps): string {
    return (deps.clock ?? (() => new Date()))().toISOString();
}

function validateAuthority(authority: RunAuthority): void {
    for (const [key, value] of Object.entries(authority)) {
        if (typeof value !== "string" || value === "") invalid(`authority.${key} is required`);
    }
}

function validatePrepare(params: PrepareParams, deps: RunDeps): RegisteredExecutable {
    if (!isValidRunId(params.remoteRunId)) invalid(`remoteRunId is invalid: ${params.remoteRunId}`);
    if (!isAbsolute(params.executable) || params.executable.includes("\0")) {
        invalid("executable must be an absolute path");
    }
    if (!params.args.every((arg) => typeof arg === "string" && !arg.includes("\0"))) {
        invalid("args must be non-NUL strings");
    }
    validateAuthority(params.authority);
    const tool = deps.registry.resolve(params.executable);
    deps.registry.verify(tool);
    return tool;
}

function sameSpec(record: RunRecord, params: PrepareParams, tool: RegisteredExecutable): boolean {
    return record.executable === params.executable
        && JSON.stringify(record.args) === JSON.stringify(params.args)
        && record.toolId === tool.toolId
        && record.toolSha256 === tool.sha256
        && JSON.stringify(record.authority) === JSON.stringify(params.authority);
}

function recordTool(record: RunRecord, deps: RunDeps): RegisteredExecutable {
    const tool = deps.registry.resolve(record.executable);
    deps.registry.verify(tool);
    if (record.toolId !== tool.toolId || record.toolSha256 !== tool.sha256) {
        throw new HelperError(
            "ExecutorIdentityMismatch",
            `run ${record.remoteRunId} was prepared with a different tool generation`,
        );
    }
    return tool;
}

// Runs this helper process still tracks. A dead process group is only "unknown"
// when this helper no longer owns the run (for example after a helper restart);
// while the exit event is pending, status must stay "running" until it settles.
const inFlight = new Set<string>();

function runKey(remoteRoot: string, remoteRunId: string): string {
    return `${remoteRoot}\u0000${remoteRunId}`;
}

function view(record: RunRecord, deps: RunLifecycleDeps, root?: string): RunRecordView {
    if (record.status === "running" && record.pgid !== undefined &&
        (root === undefined || !inFlight.has(runKey(root, record.remoteRunId))) &&
        !deps.runner.groupAlive(record.pgid)) {
        return { ...record, status: "unknown" };
    }
    return { ...record };
}

function loadOrThrow(remoteRoot: string, remoteRunId: string): RunRecord {
    if (!isValidRunId(remoteRunId)) invalid(`remoteRunId is invalid: ${remoteRunId}`);
    const record = loadRecord(remoteRoot, remoteRunId);
    if (!record) throw new HelperError("RunNotFound", `run ${remoteRunId} not found`);
    return record;
}

function finishRun(
    remoteRoot: string,
    remoteRunId: string,
    outcome: { exitCode: number | null; signal: string | null },
    deps: RunLifecycleDeps,
): void {
    const record = loadRecord(remoteRoot, remoteRunId);
    if (!record || isTerminal(record.status)) return;
    record.exitCode = outcome.exitCode;
    record.signal = outcome.signal;
    record.status = record.cancelRequested === true
        ? "cancelled"
        : outcome.signal !== null || outcome.exitCode !== 0 ? "failed" : "succeeded";
    record.endedAt = nowIso(deps);
    saveRecord(remoteRoot, record);
    releaseLock(remoteRoot, remoteRunId);
}

export function prepareRun(remoteRoot: string, params: PrepareParams, deps: RunDeps): RunRecordView {
    const tool = validatePrepare(params, deps);
    mkdirSync(remoteRoot, { recursive: true });
    deps.filesystemPreflight?.(remoteRoot);
    ensureRunDirs(remoteRoot, params.remoteRunId);
    const existing = loadRecord(remoteRoot, params.remoteRunId);
    if (existing) {
        if (!sameSpec(existing, params, tool)) {
            throw new HelperError("RunConflict", `run ${params.remoteRunId} already exists with different parameters`);
        }
        return view(existing, deps, remoteRoot);
    }
    const acquired = acquireLock(remoteRoot, {
        remoteRunId: params.remoteRunId,
        rootId: params.authority.rootId,
        authorityId: params.authority.authorityId,
        fencingToken: params.authority.fencingToken,
        pid: process.pid,
        createdAt: nowIso(deps),
    });
    if (!acquired) {
        throw new HelperError("ResourceBusy", `run ${params.remoteRunId} is locked by another authority`);
    }
    const record: RunRecord = {
        remoteRunId: params.remoteRunId,
        status: "prepared",
        executable: params.executable,
        args: [...params.args],
        toolId: tool.toolId,
        toolSha256: tool.sha256,
        authority: { ...params.authority },
        createdAt: nowIso(deps),
    };
    saveRecord(remoteRoot, record);
    return view(record, deps, remoteRoot);
}

export function startRun(remoteRoot: string, remoteRunId: string, deps: RunDeps): RunRecordView {
    const record = loadOrThrow(remoteRoot, remoteRunId);
    if (record.status === "running") return view(record, deps, remoteRoot);
    if (isTerminal(record.status)) {
        throw new HelperError("RunConflict", `run ${remoteRunId} already finished with status ${record.status}`);
    }
    const dirs = ensureRunDirs(remoteRoot, remoteRunId);
    let tool: RegisteredExecutable;
    try {
        tool = recordTool(record, deps);
    } catch (error) {
        record.status = "failed";
        record.error = error instanceof HelperError ? error.code : "tool verification failed";
        record.endedAt = nowIso(deps);
        saveRecord(remoteRoot, record);
        releaseLock(remoteRoot, remoteRunId);
        throw error;
    }
    let spawned: SpawnedProcess;
    try {
        spawned = deps.runner.spawn({
            executable: tool.path,
            args: record.args,
            cwd: dirs.workDir,
            stdoutPath: join(dirs.logsDir, "stdout.log"),
            stderrPath: join(dirs.logsDir, "stderr.log"),
        });
    } catch {
        record.status = "failed";
        record.error = "spawn failed";
        record.endedAt = nowIso(deps);
        saveRecord(remoteRoot, record);
        releaseLock(remoteRoot, remoteRunId);
        throw new HelperError("RunUnavailable", `failed to start run ${remoteRunId}`);
    }
    record.status = "running";
    record.pid = spawned.pid;
    record.pgid = spawned.pgid;
    record.startedAt = nowIso(deps);
    saveRecord(remoteRoot, record);
    const key = runKey(remoteRoot, remoteRunId);
    inFlight.add(key);
    void spawned.exited
        .then((outcome) => finishRun(remoteRoot, remoteRunId, outcome, deps))
        // Persistence failure keeps the record running; after a restart the helper
        // reports unknown, which is the honest observation. Never surface it as an
        // unhandled rejection that would take the helper down.
        .catch(() => {})
        .finally(() => inFlight.delete(key));
    return view(record, deps, remoteRoot);
}

export function getRunStatus(remoteRoot: string, remoteRunId: string, deps: RunLifecycleDeps): RunRecordView {
    return view(loadOrThrow(remoteRoot, remoteRunId), deps, remoteRoot);
}

export async function cancelRun(
    remoteRoot: string,
    remoteRunId: string,
    deps: RunLifecycleDeps,
    timeoutMs = 2000,
): Promise<RunRecordView> {
    const record = loadOrThrow(remoteRoot, remoteRunId);
    if (isTerminal(record.status)) return view(record, deps, remoteRoot);
    if (record.status === "prepared" || record.pgid === undefined) {
        record.status = "cancelled";
        record.endedAt = nowIso(deps);
        saveRecord(remoteRoot, record);
        releaseLock(remoteRoot, remoteRunId);
        return view(record, deps, remoteRoot);
    }
    const sleep = deps.sleep ?? ((milliseconds: number) => new Promise<void>((resolve) => setTimeout(resolve, milliseconds)));
    const graceMs = Math.min(Math.max(timeoutMs, 0), 10000);
    const pgid = record.pgid;
    record.cancelRequested = true;
    saveRecord(remoteRoot, record);
    deps.runner.terminateGroup(pgid, "SIGTERM");
    let waited = 0;
    while (deps.runner.groupAlive(pgid) && waited < graceMs) {
        await sleep(100);
        waited += 100;
    }
    if (deps.runner.groupAlive(pgid)) {
        deps.runner.terminateGroup(pgid, "SIGKILL");
        let killWaited = 0;
        while (deps.runner.groupAlive(pgid) && killWaited < 2000) {
            await sleep(100);
            killWaited += 100;
        }
    }
    const current = loadRecord(remoteRoot, remoteRunId) ?? record;
    if (isTerminal(current.status)) return view(current, deps, remoteRoot);
    current.status = "cancelled";
    current.signal = current.signal ?? "SIGTERM";
    current.endedAt = nowIso(deps);
    saveRecord(remoteRoot, current);
    releaseLock(remoteRoot, remoteRunId);
    return view(current, deps, remoteRoot);
}

export const MAX_READ_ARTIFACT_BYTES = 8 * 1024 * 1024;

export interface ArtifactContent {
    path: string;
    size: number;
    sha256: string;
    contentBase64: string;
}

function resolveContainedParent(outputDir: string, relativePath: string): { parentReal: string; name: string } {
    if (relativePath === "" || relativePath.includes("\0") || isAbsolute(relativePath)) {
        invalid("artifact path must be relative");
    }
    const base = realpathSync(outputDir);
    const candidate = resolve(base, relativePath);
    if (!candidate.startsWith(base + sep)) {
        invalid("artifact path escapes the run output directory");
    }
    let parentReal: string;
    try {
        parentReal = realpathSync(dirname(candidate));
    } catch {
        throw new HelperError("ArtifactNotFound", `artifact not found: ${relativePath}`);
    }
    if (parentReal !== base && !parentReal.startsWith(base + sep)) {
        invalid("artifact path escapes the run output directory");
    }
    return { parentReal, name: basename(candidate) };
}

export function readRunArtifact(remoteRoot: string, remoteRunId: string, relativePath: string): ArtifactContent {
    loadOrThrow(remoteRoot, remoteRunId);
    const dirs = ensureRunDirs(remoteRoot, remoteRunId);
    const { parentReal, name } = resolveContainedParent(dirs.outputDir, relativePath);
    try {
        if (lstatSync(join(parentReal, name)).isSymbolicLink()) {
            invalid("artifact path escapes the run output directory");
        }
    } catch (error) {
        if (error instanceof HelperError) throw error;
        throw new HelperError("ArtifactNotFound", `artifact not found: ${relativePath}`);
    }
    let fd: number;
    try {
        fd = openSync(join(parentReal, name), constants.O_RDONLY | constants.O_NOFOLLOW);
    } catch (error) {
        if ((error as NodeJS.ErrnoException).code === "ELOOP") {
            invalid("artifact path escapes the run output directory");
        }
        throw new HelperError("ArtifactNotFound", `artifact not found: ${relativePath}`);
    }
    try {
        const stats = fstatSync(fd);
        if (!stats.isFile()) {
            throw new HelperError("ArtifactNotFound", `artifact is not a file: ${relativePath}`);
        }
        if (stats.size > MAX_READ_ARTIFACT_BYTES) {
            throw new HelperError("ArtifactTooLarge", `artifact exceeds ${MAX_READ_ARTIFACT_BYTES} bytes: ${relativePath}`);
        }
        const chunks: Buffer[] = [];
        let total = 0;
        const buffer = Buffer.alloc(64 * 1024);
        for (;;) {
            const read = readSync(fd, buffer, 0, buffer.byteLength, null);
            if (read === 0) break;
            total += read;
            if (total > MAX_READ_ARTIFACT_BYTES) {
                throw new HelperError("ArtifactTooLarge", `artifact exceeds ${MAX_READ_ARTIFACT_BYTES} bytes: ${relativePath}`);
            }
            chunks.push(Buffer.from(buffer.subarray(0, read)));
        }
        const content = Buffer.concat(chunks, total);
        return {
            path: relativePath.split(sep).join("/"),
            size: content.byteLength,
            sha256: createHash("sha256").update(content).digest("hex"),
            contentBase64: content.toString("base64"),
        };
    } finally {
        closeSync(fd);
    }
}
