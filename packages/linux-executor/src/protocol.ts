import { assertFilesystemSemantics, collectInspectFacts, HelperError, type SystemFactsProvider } from "./inspect.ts";
import type { ExecutorCapabilityRegistry } from "./capabilities.ts";
import type { ProcessRunner } from "./processes.ts";
import {
    cancelRun,
    getRunStatus,
    prepareRun,
    readRunArtifact,
    startRun,
    type ArtifactContent,
    type PrepareParams,
    type RunAuthority,
    type RunDeps,
    type RunRecordView,
} from "./runs.ts";

export { AGENT_PROTOCOL_VERSION } from "./inspect.ts";

/** Methods implemented by the helper. */
export type ExecutorMethod = "inspect" | "prepare" | "run" | "status" | "cancel" | "readArtifact";

export interface ExecutorDeps {
    facts: SystemFactsProvider;
    runner: ProcessRunner;
    /** Absent for inspect-only use; prepare/run fail closed without it. */
    registry?: ExecutorCapabilityRegistry;
    clock?: () => Date;
    sleep?: (milliseconds: number) => Promise<void>;
    /** Test seam; defaults to probing the injected facts provider. */
    filesystemPreflight?: (remoteRoot: string) => void;
}

function executionDeps(deps: ExecutorDeps): RunDeps | undefined {
    if (!deps.registry) return undefined;
    return {
        runner: deps.runner, registry: deps.registry, clock: deps.clock, sleep: deps.sleep,
        filesystemPreflight: deps.filesystemPreflight ?? (process.platform === "linux"
            ? (remoteRoot) => assertFilesystemSemantics(deps.facts, remoteRoot)
            : () => {}),
    };
}

export interface InspectParams {
    remoteRoot: string;
}

export interface PrepareRequestParams extends PrepareParams {
    remoteRoot: string;
}

export interface RunRequestParams {
    remoteRoot: string;
    remoteRunId: string;
}

export interface CancelRequestParams extends RunRequestParams {
    timeoutMs?: number;
}

export interface ReadArtifactParams {
    remoteRoot: string;
    remoteRunId: string;
    path: string;
}

export interface InspectFacts {
    agentProtocolVersion: string;
    identity: {
        hostId: string;
        bootId: string;
        distributionId?: string;
        userId: string;
    };
    filesystem: {
        identity: string;
        caseSensitive: boolean;
        symlinks: boolean;
        unixModes: boolean;
        freeBytes: number;
    };
    capabilities: string[];
}

export type ExecutorResult = InspectFacts | RunRecordView | ArtifactContent;

export type ExecutorResponse =
    | { id: string; ok: true; result: ExecutorResult }
    | { id: string; ok: false; error: { code: string; message: string } };

function errorResponse(id: string, code: string, message: string): string {
    return JSON.stringify({ id, ok: false, error: { code, message } });
}

function okResponse(id: string, result: ExecutorResult): string {
    return JSON.stringify({ id, ok: true, result });
}

function asRecord(value: unknown): Record<string, unknown> | undefined {
    return value !== null && typeof value === "object" && !Array.isArray(value)
        ? value as Record<string, unknown>
        : undefined;
}

function reqString(record: Record<string, unknown>, key: string): string | undefined {
    const value = record[key];
    return typeof value === "string" && value !== "" ? value : undefined;
}

function reqStringArray(record: Record<string, unknown>, key: string): string[] | undefined {
    const value = record[key];
    return Array.isArray(value) && value.every((item) => typeof item === "string") ? value : undefined;
}

function reqAuthority(record: Record<string, unknown>): RunAuthority | undefined {
    const raw = asRecord(record.authority);
    if (!raw) return undefined;
    const authority = {} as RunAuthority;
    for (const field of ["rootId", "restoreGeneration", "authorityId", "authorityEpoch", "fencingToken"] as const) {
        const value = raw[field];
        if (typeof value !== "string") return undefined;
        authority[field] = value;
    }
    return authority;
}

/**
 * Handles one JSON-line request. Never throws: malformed input, unsupported
 * methods and helper failures all become structured error responses so the
 * stdio loop keeps serving subsequent requests.
 */
export async function handleRequestLine(line: string, deps: ExecutorDeps): Promise<string> {
    let parsed: unknown;
    try {
        parsed = JSON.parse(line) as unknown;
    } catch {
        return errorResponse("", "InvalidRequest", "request is not valid JSON");
    }
    const request = asRecord(parsed);
    if (!request) return errorResponse("", "InvalidRequest", "request must be a JSON object");
    const id = typeof request.id === "string" ? request.id : "";
    if (id === "" || typeof request.method !== "string") {
        return errorResponse(id, "InvalidRequest", "request requires a string id and method");
    }
    const params = asRecord(request.params);
    if (!params) return errorResponse(id, "InvalidRequest", "request requires a params object");
    try {
        switch (request.method as ExecutorMethod) {
            case "inspect": {
                const remoteRoot = reqString(params, "remoteRoot");
                if (remoteRoot === undefined) return errorResponse(id, "InvalidRequest", "inspect requires params.remoteRoot");
                return okResponse(id, collectInspectFacts(deps.facts, remoteRoot));
            }
            case "prepare": {
                const remoteRoot = reqString(params, "remoteRoot");
                const remoteRunId = reqString(params, "remoteRunId");
                const executable = reqString(params, "executable");
                const args = reqStringArray(params, "args");
                const authority = reqAuthority(params);
                if (remoteRoot === undefined || remoteRunId === undefined || executable === undefined
                    || args === undefined || authority === undefined) {
                    return errorResponse(id, "InvalidRequest", "prepare requires remoteRoot, remoteRunId, executable, args and authority");
                }
                const runDeps = executionDeps(deps);
                if (!runDeps) return errorResponse(id, "ExecutorUnsupported", "no executor capability manifest is loaded");
                return okResponse(id, prepareRun(remoteRoot, { remoteRunId, executable, args, authority }, runDeps));
            }
            case "run": {
                const remoteRoot = reqString(params, "remoteRoot");
                const remoteRunId = reqString(params, "remoteRunId");
                if (remoteRoot === undefined || remoteRunId === undefined) {
                    return errorResponse(id, "InvalidRequest", "run requires params.remoteRoot and params.remoteRunId");
                }
                const runDeps = executionDeps(deps);
                if (!runDeps) return errorResponse(id, "ExecutorUnsupported", "no executor capability manifest is loaded");
                return okResponse(id, startRun(remoteRoot, remoteRunId, runDeps));
            }
            case "status": {
                const remoteRoot = reqString(params, "remoteRoot");
                const remoteRunId = reqString(params, "remoteRunId");
                if (remoteRoot === undefined || remoteRunId === undefined) {
                    return errorResponse(id, "InvalidRequest", "status requires params.remoteRoot and params.remoteRunId");
                }
                return okResponse(id, getRunStatus(remoteRoot, remoteRunId, deps));
            }
            case "cancel": {
                const remoteRoot = reqString(params, "remoteRoot");
                const remoteRunId = reqString(params, "remoteRunId");
                if (remoteRoot === undefined || remoteRunId === undefined) {
                    return errorResponse(id, "InvalidRequest", "cancel requires params.remoteRoot and params.remoteRunId");
                }
                const timeoutMs = params.timeoutMs;
                if (timeoutMs !== undefined && (typeof timeoutMs !== "number" || !Number.isFinite(timeoutMs))) {
                    return errorResponse(id, "InvalidRequest", "cancel timeoutMs must be a finite number");
                }
                return okResponse(id, await cancelRun(remoteRoot, remoteRunId, deps, timeoutMs ?? 2000));
            }
            case "readArtifact": {
                const remoteRoot = reqString(params, "remoteRoot");
                const remoteRunId = reqString(params, "remoteRunId");
                const path = reqString(params, "path");
                if (remoteRoot === undefined || remoteRunId === undefined || path === undefined) {
                    return errorResponse(id, "InvalidRequest", "readArtifact requires params.remoteRoot, params.remoteRunId and params.path");
                }
                return okResponse(id, readRunArtifact(remoteRoot, remoteRunId, path));
            }
            default:
                return errorResponse(id, "UnsupportedMethod", `method ${request.method} is not implemented`);
        }
    } catch (error) {
        if (error instanceof HelperError) return errorResponse(id, error.code, error.message);
        return errorResponse(id, "InternalError", "request failed");
    }
}
