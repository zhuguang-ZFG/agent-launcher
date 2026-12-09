// F09 固定源码 SDK 装载：只从仓库 vendor/pi 的构建产物动态导入，不解析包名或全局安装。
// 类型仅描述本适配器实际使用的最小表面，避免把 vendored d.ts 变成编译期依赖。

import { existsSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { ContractError } from "../../contracts/src/index.ts";

export interface PiAssistantContentBlock {
    type: string;
    text?: string;
    id?: string;
    name?: string;
    arguments?: unknown;
    argumentsError?: string;
}

export interface PiAgentMessage {
    role?: string;
    content?: string | PiAssistantContentBlock[];
    stopReason?: string;
    errorMessage?: string;
    toolCallId?: string;
}

export interface PiSessionEvent {
    type: string;
    message?: PiAgentMessage;
    toolCallId?: string;
    toolName?: string;
    args?: unknown;
    result?: unknown;
    isError?: boolean;
    aborted?: boolean;
}

export interface PiAgentSession {
    readonly messages: PiAgentMessage[];
    prompt(text: string, options?: unknown): Promise<void>;
    abort(): Promise<void>;
    dispose(): void;
    subscribe(listener: (event: PiSessionEvent) => void): () => void;
    getActiveToolNames(): string[];
    getLastAssistantText(): string | undefined;
}

export interface PiToolExecuteContext {
    [key: string]: unknown;
}

export interface PiToolDefinition {
    name: string;
    label: string;
    description: string;
    promptSnippet?: string;
    promptGuidelines?: string[];
    parameters: unknown;
    execute(
        toolCallId: string,
        params: Record<string, unknown>,
        signal: AbortSignal | undefined,
        onUpdate: ((partial: unknown) => void) | undefined,
        ctx: PiToolExecuteContext,
    ): Promise<unknown>;
}

export interface PiResourceLoader {
    getExtensions(): unknown;
    getSkills(): unknown;
    getPrompts(): unknown;
    getThemes(): unknown;
    getAgentsFiles(): unknown;
    getSystemPrompt(): string | undefined;
    getSystemPromptSource(): { path: string } | undefined;
    getAppendSystemPrompt(): string[];
    getAppendSystemPromptSources(): Array<{ path: string }>;
    extendResources(paths: unknown): void;
    reload(options?: unknown): Promise<void>;
}

export interface PiCreateAgentSessionOptions {
    cwd: string;
    agentDir: string;
    modelRuntime: unknown;
    model: unknown;
    thinkingLevel?: string;
    noTools?: "all" | "builtin";
    tools?: string[];
    excludeTools?: string[];
    customTools?: PiToolDefinition[];
    resourceLoader: PiResourceLoader;
    sessionManager: unknown;
    settingsManager: unknown;
}

export interface PiSdkModule {
    createAgentSession(options: PiCreateAgentSessionOptions): Promise<{ session: PiAgentSession; extensionsResult?: unknown }>;
    createExtensionRuntime(): unknown;
    SessionManager: {
        create(cwd: string, sessionDir?: string, options?: unknown): unknown;
        open(path: string, sessionDir?: string, cwdOverride?: string): unknown;
        inMemory(cwd?: string): unknown;
    };
    SettingsManager: {
        inMemory(settings?: Record<string, unknown>, options?: unknown): unknown;
    };
    ModelRuntime: {
        create(options: Record<string, unknown>): Promise<unknown>;
    };
}

const sdkRelativePath = join("vendor", "pi", "packages", "coding-agent", "dist", "index.js");
const maxAncestorHops = 12;

/** 从本文件向上查找 vendor/pi 构建入口，固定为仓库内物理路径。 */
export function piSdkEntryPath(): string {
    let current = dirname(fileURLToPath(import.meta.url));
    for (let hop = 0; hop < maxAncestorHops; hop++) {
        const candidate = join(current, sdkRelativePath);
        if (existsSync(candidate)) return candidate;
        const parent = dirname(current);
        if (parent === current) break;
        current = parent;
    }
    throw new ContractError("RuntimeUnavailable", "the vendored Pi SDK build was not found under vendor/pi");
}

let sdkPromise: Promise<PiSdkModule> | undefined;

/** 动态导入固定 vendor 构建；每个进程只装载一次。 */
export function loadPiSdk(): Promise<PiSdkModule> {
    sdkPromise ??= import(pathToFileURL(piSdkEntryPath()).href) as Promise<PiSdkModule>;
    return sdkPromise;
}
