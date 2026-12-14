// F09 根内固件探查：复用只读路径限定，读取受限字节后调用 inspectFirmware，返回结构化事实与字节级 provenance。
// 不抛出原始异常越过工具边界；FirmwareTooLarge/解析错误以结构化 code 返回。
// Parse runs in a worker_thread so timeout/AbortSignal can terminate mid-parse (AP18.03).

import { createHash } from "node:crypto";
import { readFileSync, statSync } from "node:fs";
import { Worker } from "node:worker_threads";
import { ContractError } from "../../../contracts/src/index.ts";
import { FirmwareInspectionError, MAX_FIRMWARE_BYTES } from "../../../embedded-tools/src/index.ts";
import type { FirmwareInspection } from "../../../embedded-tools/src/index.ts";
import { resolveConfinedPath } from "./read.ts";

export interface FirmwareInspectToolInput {
    path: string;
}

export interface FirmwareInspectProvenance {
    sha256: string;
    sizeBytes: number;
    path: string;
}

export type FirmwareInspectToolResult = FirmwareInspection & {
    provenance: FirmwareInspectProvenance;
};

export interface FirmwareInspectToolError {
    error: {
        code: string;
        message: string;
        offset?: number;
    };
    provenance?: FirmwareInspectProvenance;
}

export interface FirmwareInspectToolOptions {
    /** Total parse timeout in ms (default FIRMWARE_INSPECT_TIMEOUT_MS). Test seam. */
    timeoutMs?: number;
    /** Test-only seam forwarded to worker entry; worker busy-waits before parse. */
    workerDelayMs?: number;
}

/** Default parse timeout (AP18.03). Exported for tests/callers. */
export const FIRMWARE_INSPECT_TIMEOUT_MS = 30_000;

type WorkerSuccess = { ok: true; inspection: FirmwareInspection };
type WorkerFailure = { ok: false; error: { code: string; message: string; offset?: number } };
type WorkerResponse = WorkerSuccess | WorkerFailure;

function invalid(message: string): never {
    throw new ContractError("InvalidInput", message);
}

function errorCode(error: unknown): string | undefined {
    if (error === null || typeof error !== "object") return undefined;
    const code = (error as { code?: unknown }).code;
    return typeof code === "string" ? code : undefined;
}

function sha256Hex(bytes: Uint8Array): string {
    return createHash("sha256").update(bytes).digest("hex");
}

function readFirmwareBytes(projectRoot: unknown, requestedPath: unknown): { bytes: Buffer; displayPath: string } {
    if (requestedPath === undefined || requestedPath === null) invalid("path is required");
    const confined = resolveConfinedPath(projectRoot, requestedPath);
    let size: number;
    try {
        size = statSync(confined.realPath).size;
    } catch (error) {
        const code = errorCode(error);
        if (code === "ENOENT") invalid("path does not exist");
        if (code === "EACCES" || code === "EPERM") {
            throw new ContractError("PermissionDenied", "file cannot be inspected");
        }
        invalid("path is no longer readable");
    }
    if (size > MAX_FIRMWARE_BYTES) {
        throw new FirmwareInspectionError("FirmwareTooLarge", "Firmware exceeds the inspection byte limit.");
    }
    let bytes: Buffer;
    try {
        bytes = readFileSync(confined.realPath);
    } catch (error) {
        const code = errorCode(error);
        if (code === "ENOENT") invalid("path does not exist");
        if (code === "EACCES" || code === "EPERM") {
            throw new ContractError("PermissionDenied", "file cannot be opened");
        }
        invalid("file cannot be opened");
    }
    if (bytes.byteLength > MAX_FIRMWARE_BYTES) {
        throw new FirmwareInspectionError("FirmwareTooLarge", "Firmware exceeds the inspection byte limit.");
    }
    return { bytes, displayPath: confined.displayPath };
}

function cancelled(signal: AbortSignal | undefined): void {
    // Precedent: main.ts aborted() + toolError() map ContractError to structured tool errors;
    // project_read/project_inspect use OperationConflict "tool execution was cancelled".
    // packages/contracts/src/operations.ts defines OperationConflict as the operation-state conflict code.
    if (signal?.aborted === true) {
        throw new ContractError("OperationConflict", "tool execution was cancelled");
    }
}

function workerEntryUrl(): URL {
    // Source tests run the .ts tree (strip-types); the packaged runtime compiles
    // tools/*.ts to .js (scripts/build-cli-runtime.mjs) and ships only .js siblings.
    return import.meta.url.endsWith(".ts")
        ? new URL("./firmware-inspect-worker.ts", import.meta.url)
        : new URL("./firmware-inspect-worker.js", import.meta.url);
}

async function inspectInWorker(
    bytes: Buffer,
    signal: AbortSignal | undefined,
    timeoutMs: number,
    workerDelayMs?: number,
): Promise<FirmwareInspection> {
    cancelled(signal);
    return await new Promise<FirmwareInspection>((resolve, reject) => {
        let settled = false;
        // Copy bytes so worker owns its buffer (single-read semantics preserved on main thread).
        const workerBytes = Uint8Array.from(bytes);
        const worker = new Worker(workerEntryUrl(), {
            workerData: { bytes: workerBytes, ...(workerDelayMs !== undefined ? { delayMs: workerDelayMs } : {}) },
            // Do not keep process alive just for this worker; tool result is the only owner.
        });
        let timeoutHandle: NodeJS.Timeout | undefined;
        let hardKillHandle: NodeJS.Timeout | undefined;

        const cleanup = (): void => {
            if (timeoutHandle !== undefined) clearTimeout(timeoutHandle);
            if (hardKillHandle !== undefined) clearTimeout(hardKillHandle);
            signal?.removeEventListener("abort", onAbort);
        };
        const finishReject = (error: unknown): void => {
            if (settled) return;
            settled = true;
            cleanup();
            reject(error);
        };
        const finishResolve = (value: FirmwareInspection): void => {
            if (settled) return;
            settled = true;
            cleanup();
            resolve(value);
        };
        const terminateWorker = (error: unknown): void => {
            if (settled) return;
            settled = true;
            cleanup();
            void worker.terminate().finally(() => {
                reject(error);
            });
            // Safety: if terminate hangs, reject anyway.
            hardKillHandle = setTimeout(() => {
                reject(error);
            }, 1000);
        };

        const onAbort = (): void => {
            // Precedent: OperationConflict "tool execution was cancelled" (main.ts aborted() / existing tool boundary).
            terminateWorker(new ContractError("OperationConflict", "tool execution was cancelled"));
        };

        if (signal) {
            if (signal.aborted) {
                onAbort();
                return;
            }
            signal.addEventListener("abort", onAbort, { once: true });
        }

        if (Number.isFinite(timeoutMs) && timeoutMs > 0) {
            timeoutHandle = setTimeout(() => {
                // Timeout precedent in this repo is transport/command specific (no tool-level OperationTimeout code exists).
                // Use ContractError("OperationTimeout") with explicit message; toolError() preserves ContractError codes.
                terminateWorker(new ContractError("OperationTimeout", "firmware inspection timed out"));
            }, timeoutMs);
        }

        worker.once("message", (message: WorkerResponse) => {
            if (settled) return;
            if (message && message.ok === true) {
                finishResolve(message.inspection);
                void worker.terminate();
                return;
            }
            if (message && message.ok === false && message.error) {
                const err = message.error;
                // Preserve FirmwareInspectionError shape when possible.
                if (err.code === "InvalidFirmware" || err.code === "UnsupportedFirmware" || err.code === "FirmwareTooLarge") {
                    finishReject(new FirmwareInspectionError(err.code, err.message, err.offset));
                    void worker.terminate();
                    return;
                }
                finishReject(new ContractError(err.code, err.message));
                void worker.terminate();
                return;
            }
            finishReject(new ContractError("ToolFailed", "firmware inspection worker returned invalid response"));
            void worker.terminate();
        });
        worker.once("error", (error) => {
            finishReject(error);
        });
        worker.once("exit", (code) => {
            if (settled) return;
            if (code === 0) {
                finishReject(new ContractError("ToolFailed", "firmware inspection worker exited before responding"));
                return;
            }
            finishReject(new ContractError("ToolFailed", `firmware inspection worker exited with code ${code}`));
        });
    });
}

/**
 * 探查项目根内固件文件，返回解析事实与字节 provenance；错误以结构化对象返回（不抛出）。
 * Cancel/timeout are honored mid-parse by running inspectFirmware in a worker_thread and terminating it.
 * Entry/post-read boundary checks remain fast paths; bytes are read+hashed once on the main thread.
 */
export async function inspectFirmwareTool(
    projectRoot: unknown,
    input: FirmwareInspectToolInput,
    signal?: AbortSignal,
    options?: FirmwareInspectToolOptions,
): Promise<FirmwareInspectToolResult | FirmwareInspectToolError> {
    let displayPath: string | undefined;
    let readProvenance: FirmwareInspectProvenance | undefined;
    try {
        cancelled(signal);
        if (input === null || typeof input !== "object") invalid("firmware_inspect input is required");
        const loaded = readFirmwareBytes(projectRoot, input.path);
        displayPath = loaded.displayPath;
        readProvenance = {
            sha256: sha256Hex(loaded.bytes),
            sizeBytes: loaded.bytes.byteLength,
            path: loaded.displayPath,
        };
        cancelled(signal);
        const timeoutMs = options?.timeoutMs ?? FIRMWARE_INSPECT_TIMEOUT_MS;
        const inspection = await inspectInWorker(loaded.bytes, signal, timeoutMs, options?.workerDelayMs);
        return {
            ...inspection,
            provenance: readProvenance,
        };
    } catch (error) {
        if (error instanceof FirmwareInspectionError) {
            return {
                error: {
                    code: error.code,
                    message: error.message,
                    ...(error.offset === undefined ? {} : { offset: error.offset }),
                },
                ...(readProvenance ? { provenance: readProvenance } : (displayPath ? { provenance: { sha256: "", sizeBytes: 0, path: displayPath } } : {})),
            };
        }
        if (error instanceof ContractError) {
            return {
                error: { code: error.code, message: error.message },
                ...(readProvenance ? { provenance: readProvenance } : {}),
            };
        }
        const message = error instanceof Error ? error.message : "the tool failed";
        return {
            error: { code: "ToolFailed", message: message.slice(0, 512) },
            ...(readProvenance ? { provenance: readProvenance } : {}),
        };
    }
}
