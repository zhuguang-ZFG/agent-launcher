// F09 根内固件探查：复用只读路径限定，读取受限字节后调用 inspectFirmware，返回结构化事实与字节级 provenance。
// 不抛出原始异常越过工具边界；FirmwareTooLarge/解析错误以结构化 code 返回。

import { createHash } from "node:crypto";
import { readFileSync, statSync } from "node:fs";
import { ContractError } from "../../../contracts/src/index.ts";
import { FirmwareInspectionError, inspectFirmware, MAX_FIRMWARE_BYTES } from "../../../embedded-tools/src/index.ts";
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
     if (signal?.aborted === true) {
         throw new ContractError("OperationConflict", "tool execution was cancelled");
     }
 }

 /**
  * 探查项目根内固件文件，返回解析事实与字节 provenance；错误以结构化对象返回（不抛出）。
  * Cancel is honored at boundaries (entry and after byte read, before parse), not mid-parse:
  * inspectFirmware() is synchronous CPU work on <=16MiB so mid-parse cancellation is not practical.
  */
 export function inspectFirmwareTool(
     projectRoot: unknown,
     input: FirmwareInspectToolInput,
     signal?: AbortSignal,
 ): FirmwareInspectToolResult | FirmwareInspectToolError {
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
         const inspection = inspectFirmware(loaded.bytes);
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
