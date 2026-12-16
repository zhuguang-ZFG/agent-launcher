import { callCommand, encodeCommandArguments, type CommandInvoker } from "./bridge/client.ts";
import {
    MAX_COMMAND_ARGUMENT_BYTES, promptError, type AgentReply, type ModelConfigSaveRequest,
    type ModelConfigSaveResult, type ModelConfigTestResult, type ModelConfigView, type NativeHostStatus,
    type PlatformIdentity, type ProjectPick,
} from "./bridge/schemas.ts";

export type { CommandInvoker } from "./bridge/client.ts";
export type {
    AgentReply, ModelConfigReady, ModelConfigSaveRequest, ModelConfigSaveResult, ModelConfigTestResult,
    ModelConfigView, ModelCredentialState, ModelProtocol, PlatformIdentity, ProjectPick,
} from "./bridge/schemas.ts";

export const inTauri = typeof window !== "undefined" && "__TAURI_INTERNALS__" in window;

const browserIdentity: PlatformIdentity = {
    product: "Embit",
    version: "0.1.0-1",
    shell: "browser-preview",
    host: "not-connected",
};

async function tauriInvoke(): Promise<CommandInvoker> {
    const { invoke } = await import("@tauri-apps/api/core");
    return invoke as CommandInvoker;
}

export async function pickProject(invoke?: CommandInvoker): Promise<ProjectPick> {
    if (!inTauri && !invoke) return { state: "unavailable" };
    try {
        return await callCommand("project_pick", undefined, invoke ?? await tauriInvoke()) as ProjectPick;
    } catch {
        return { state: "unavailable" };
    }
}

export async function sendPrompt(project: number, text: string, invoke?: CommandInvoker): Promise<AgentReply> {
    const error = promptError(project, text);
    if (error) return { state: error };
    const args = { project, text };
    if (encodeCommandArguments(args).byteLength > MAX_COMMAND_ARGUMENT_BYTES) return { state: "too-long" };
    if (!inTauri && !invoke) return { state: "unavailable" };
    try {
        return await callCommand("agent_prompt", args, invoke ?? await tauriInvoke()) as AgentReply;
    } catch {
        return { state: "unknown" };
    }
}

export type HostStatus = NativeHostStatus | { state: "preview" | "checking" };

export async function hostStatus(invoke?: CommandInvoker): Promise<HostStatus> {
    if (!inTauri && !invoke) return { state: "preview" };
    try {
        return await callCommand("host_status", undefined, invoke ?? await tauriInvoke()) as NativeHostStatus;
    } catch {
        return { state: "offline" };
    }
}

export function hostStatusLabel(status: HostStatus): string {
    switch (status.state) {
        case "checking": return "正在验证 Host…";
        case "preview": return "浏览器预览 · Host 未连接";
        case "authenticated": return "Host 已认证 · " + status.sessions + " 个会话";
        case "no-runtime": return "缺少 Host 客户端，请检查安装包";
        case "no-owner": return "工作根未绑定 Host，请在已绑定的目录中启动";
        case "identity-mismatch": return "Host 身份核验失败";
        case "offline": return "Host 未连接";
    }
}

export async function platformIdentity(): Promise<PlatformIdentity> {
    if (!inTauri) return browserIdentity;
    try {
        return (await callCommand("platform_identity", undefined, await tauriInvoke())) as PlatformIdentity;
    } catch {
        return browserIdentity;
    }
}

export async function modelConfigGet(invoke?: CommandInvoker): Promise<ModelConfigView> {
    if (!inTauri && !invoke) return { state: "unavailable", reason: "preview" };
    try {
        return await callCommand("model_config_get", undefined, invoke ?? await tauriInvoke()) as ModelConfigView;
    } catch {
        return { state: "unavailable", reason: "io" };
    }
}

export async function modelConfigSave(
    request: ModelConfigSaveRequest,
    invoke?: CommandInvoker,
): Promise<ModelConfigSaveResult> {
    if (!inTauri && !invoke) return { state: "failed", reason: "preview" };
    try {
        return await callCommand("model_config_save", { request }, invoke ?? await tauriInvoke()) as ModelConfigSaveResult;
    } catch {
        return { state: "failed", reason: "io" };
    }
}

export async function modelConfigTest(invoke?: CommandInvoker): Promise<ModelConfigTestResult> {
    if (!inTauri && !invoke) return { state: "unavailable" };
    try {
        return await callCommand("model_config_test", undefined, invoke ?? await tauriInvoke()) as ModelConfigTestResult;
    } catch {
        return { state: "unknown" };
    }
}
