// 回执外壳：查询结果与操作回执共用 schemaVersion/kind/commandId/action/state，
// stdout 只输出一份 JSON；诊断走 stderr。

import { readFileSync } from "node:fs";
import { join } from "node:path";
import { EXIT } from "./errors.mjs";

export const RECEIPT_SCHEMA_VERSION = 1;

function isHostUuid(value) {
    return typeof value === "string" && value.length === 36 && /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/u.test(value);
}

function validHostError(error, runtime) {
    if (!error || typeof error !== "object" || Array.isArray(error) ||
        Object.keys(error).length !== 4 || typeof error.code !== "string" ||
        typeof error.message !== "string" || typeof error.retryable !== "boolean" ||
        !isHostUuid(error.diagnosticId)) return false;
    try {
        const file = join(runtime, "packages", "contracts", "schemas", "envelopes.json");
        const { $defs } = JSON.parse(readFileSync(file, "utf8"));
        const bounds = $defs.OperationError.properties.message;
        const length = [...error.message].length;
        return length >= bounds.minLength && length <= bounds.maxLength &&
            $defs.OperationErrorCode.enum.includes(error.code);
    } catch {
        return false;
    }
}

// 只认本次操作的确定终态。首次返回和本地恢复共用相同的状态与退出码。
export function hostPromptTerminal(receipt, operationId, runtime) {
    if (!receipt || !isHostUuid(receipt.operationId) || receipt.operationId !== operationId ||
        Object.keys(receipt).some(key => !["operationId", "state", "result", "error"].includes(key)) ||
        (receipt.error !== undefined && !validHostError(receipt.error, runtime))) return undefined;
    switch (receipt.state) {
        case "succeeded": return { state: "completed", exit: EXIT.OK, label: "完成" };
        case "failed": return { state: "failed", exit: EXIT.FAILED, label: "失败" };
        case "cancelled": return { state: "cancelled", exit: EXIT.CANCELLED, label: "已取消" };
        default: return undefined;
    }
}

export function queryResult({ commandId, action, state = "completed", data, operationId }) {
    const result = { schemaVersion: RECEIPT_SCHEMA_VERSION, kind: "QueryResult", commandId, state };
    if (action) result.action = action;
    if (operationId) result.operationId = operationId;
    if (data !== undefined) result.data = data;
    return result;
}

export function operationReceipt({ commandId, action, state, operationId, previewId, previewDigest, data }) {
    const receipt = {
        schemaVersion: RECEIPT_SCHEMA_VERSION,
        kind: "OperationReceipt",
        commandId,
        state,
        operationId,
        updatedAt: new Date().toISOString(),
    };
    if (action) receipt.action = action;
    if (previewId) receipt.previewId = previewId;
    if (previewDigest) receipt.previewDigest = previewDigest;
    if (data !== undefined) receipt.data = data;
    return receipt;
}

export function previewReceipt({ commandId, action, previewId, digest, dto, requiresApproval }) {
    return {
        schemaVersion: RECEIPT_SCHEMA_VERSION,
        kind: "CommandPreview",
        commandId,
        state: requiresApproval ? "approval-required" : "previewed",
        previewId,
        previewDigest: digest,
        ...(action ? { action } : {}),
        dto,
    };
}

export function errorReceipt({ commandId, action, error, operationId }) {
    return {
        schemaVersion: RECEIPT_SCHEMA_VERSION,
        kind: "OperationReceipt",
        commandId,
        state: error.code === "CapabilityUnavailable" || error.code === "CapabilityUnsupported" ? "unavailable" : "failed",
        ...(action ? { action } : {}),
        ...(operationId ? { operationId } : {}),
        updatedAt: new Date().toISOString(),
        error: error.toJSON(),
    };
}

export function printJson(stream, value) {
    stream.write(`${JSON.stringify(value, null, 2)}\n`);
}

export function printHuman(stream, lines) {
    for (const line of lines) stream.write(`${line}\n`);
}
