// 受控本地 UTF-8 JSON 输入：外壳固定 {schemaVersion:1, requestType, request}。
// 失败只给字段位置与脱敏诊断，不回显正文或凭据；路径不作为引用打开。

import { readFileSync, statSync } from "node:fs";
import { ChipdeckError } from "./errors.mjs";

const MAX_INPUT_BYTES = 1024 * 1024;

const ACTION_TYPES = {
    "session.mode": { apply: ["SessionModeChangeRequest"] },
    "extension.mcp": {
        login: ["McpAuthenticationRequest"], reauthenticate: ["McpAuthenticationRequest"],
        logout: ["McpLogoutRequest"], discover: ["McpDiscoveryRequest"],
    },
    "embedded.build": { build: ["SystemBuildRequest"], "": ["SystemBuildRequest"] },
    "memory.manage": {
        propose: ["MemoryProposal"], feedback: ["MemoryFeedbackRequest"],
        confirm: ["MemoryChangeRequest"], revise: ["MemoryChangeRequest"], retract: ["MemoryChangeRequest"],
        share: ["MemoryChangeRequest"], forget: ["MemoryChangeRequest"], import: ["MemoryChangeRequest"],
        export: ["MemoryExportRequest"],
    },
    "system.manage": {
        inspect: ["SystemInspectRequest"], validate: ["SystemGraphValidationRequest"],
        diagnose: ["SystemDiagnosisRequest"], configure: ["SystemConfigurationRequest"],
        deploy: ["DeploymentRequest"], test: ["SystemValidationRequest"], export: ["SystemEvidenceExportRequest"],
    },
    "knowledge.manage": {
        check: ["KnowledgeRefreshCheckRequest"], policy: ["KnowledgeRefreshPolicyRequest"],
        accept: ["KnowledgeAcceptanceRequest"], research: ["ResearchRequest"],
    },
    "engineering.choose": {
        prepare: ["DecisionPrepareRequest"], evaluate: ["DecisionEvaluationRequest"],
        record: ["DecisionRecordRequest"], adopt: ["DecisionAdoptionRequest"],
    },
    "project.files": {
        inspect: ["FileInspectionRequest"], dependencies: ["FileDependencyQuery"], impact: ["FileImpactRequest"],
        pack: ["ContextPackRequest"], ownership: ["OwnershipRequest"], rules: ["FileClassificationRuleRequest"],
    },
    "model.manage": {
        validate: ["ModelConfigurationDraftRequest"], effective: ["ModelSelectionRequest"],
        draft: ["ModelConfigurationChangeRequest"], publish: ["ModelConfigurationChangeRequest"],
        rollback: ["ModelConfigurationChangeRequest"], "bind-role": ["ModelConfigurationChangeRequest"],
        test: ["ModelProbeRequest"],
    },
    "project.integrate": {
        scan: ["LocalProjectInventoryRequest"], "import-manifest": ["ProjectIntegrationManifestRequest"],
        attach: ["ProjectIntegrationRequest"], export: ["ProjectIntegrationExportRequest"],
    },
    "project.task": { inspect: ["HostTaskInspectRequest"], run: ["HostTaskRequest"] },
};

export function expectedRequestTypes(commandId, action) {
    return ACTION_TYPES[commandId]?.[action ?? ""] ?? undefined;
}

export function readTypedInput(filePath, commandId, action) {
    let size;
    try {
        size = statSync(filePath).size;
    } catch (error) {
        throw new ChipdeckError("InvalidInput", `输入文件不可读（${error.code ?? "unknown"}）：${filePath}`);
    }
    if (size > MAX_INPUT_BYTES) {
        throw new ChipdeckError("InvalidInput", `输入文件超过 ${MAX_INPUT_BYTES} 字节上限：${filePath}`);
    }
    let text;
    try {
        text = readFileSync(filePath, "utf-8");
    } catch (error) {
        throw new ChipdeckError("InvalidInput", `输入文件不可读（${error.code ?? "unknown"}）：${filePath}`);
    }
    let document;
    try {
        document = JSON.parse(text.replace(/^\uFEFF/, ""));
    } catch {
        throw new ChipdeckError("InvalidInput", `输入文件不是合法 UTF-8 JSON：${filePath}；未回显正文`);
    }
    if (document === null || typeof document !== "object" || Array.isArray(document)) {
        throw new ChipdeckError("InvalidInput", "输入外壳必须是 JSON 对象");
    }
    if (document.schemaVersion !== 1) {
        throw new ChipdeckError("InvalidInput", `schemaVersion 必须为 1（实际 ${JSON.stringify(document.schemaVersion ?? null)}）`);
    }
    if (typeof document.requestType !== "string" || document.requestType.length === 0) {
        throw new ChipdeckError("InvalidInput", "缺少 requestType");
    }
    if (document.request === null || typeof document.request !== "object" || Array.isArray(document.request)) {
        throw new ChipdeckError("InvalidInput", "request 必须是 JSON 对象");
    }
    const expected = expectedRequestTypes(commandId, action);
    if (expected && !expected.includes(document.requestType)) {
        throw new ChipdeckError("InvalidInput", `requestType「${document.requestType}」与 action「${action ?? ""}」不匹配；期望 ${expected.join(" 或 ")}`);
    }
    return document;
}
