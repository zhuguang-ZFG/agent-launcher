// Worker entry for firmware inspection: runs CPU-bound parse off the main thread so
// timeout/abort can terminate mid-parse. Test seam: workerData.delayMs (number > 0)
// busy-waits before parse; honored only in this worker entry, never by production callers.
import { parentPort, workerData } from "node:worker_threads";
import { inspectFirmware } from "../../../embedded-tools/src/index.ts";
import type { FirmwareInspection } from "../../../embedded-tools/src/index.ts";

type WorkerRequest = {
    bytes: Uint8Array;
    delayMs?: number;
};

type WorkerSuccess = { ok: true; inspection: FirmwareInspection };
type WorkerFailure = { ok: false; error: { code: string; message: string; offset?: number } };
type WorkerResponse = WorkerSuccess | WorkerFailure;

function busyWait(ms: number): void {
    const end = Date.now() + ms;
    // Intentional CPU spin: this is the test seam that makes mid-parse cancellation observable.
    while (Date.now() < end) {
        // spin
    }
}

function normalizeError(error: unknown): WorkerFailure["error"] {
    if (error !== null && typeof error === "object") {
        const code = (error as { code?: unknown }).code;
        const message = (error as { message?: unknown }).message;
        const offset = (error as { offset?: unknown }).offset;
        return {
            code: typeof code === "string" ? code : "ToolFailed",
            message: typeof message === "string" ? message.slice(0, 512) : "the tool failed",
            ...(typeof offset === "number" && Number.isFinite(offset) ? { offset } : {}),
        };
    }
    return { code: "ToolFailed", message: "the tool failed" };
}

function run(request: WorkerRequest): WorkerResponse {
    try {
        if (typeof request.delayMs === "number" && Number.isFinite(request.delayMs) && request.delayMs > 0) {
            busyWait(request.delayMs);
        }
        const inspection = inspectFirmware(request.bytes);
        return { ok: true, inspection };
    } catch (error) {
        return { ok: false, error: normalizeError(error) };
    }
}

const request = workerData as WorkerRequest;
const response = run(request);
if (parentPort) {
    parentPort.postMessage(response);
} else {
    // Fallback: should not happen when spawned as worker.
    throw new Error("firmware-inspect-worker missing parentPort");
}
