// 回执外壳：查询结果与操作回执共用 schemaVersion/kind/commandId/action/state，
// stdout 只输出一份 JSON；诊断走 stderr。

export const RECEIPT_SCHEMA_VERSION = 1;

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
