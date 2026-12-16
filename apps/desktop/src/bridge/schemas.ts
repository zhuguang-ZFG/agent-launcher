import type { Phase } from "@embit/contracts";

export class BridgeValidationError extends Error {
    constructor(message: string) {
        super(message);
        this.name = "BridgeValidationError";
    }
}

export interface PlatformIdentity {
    product: string;
    version: string;
    shell: "tauri" | "browser-preview";
    host: string;
}

export const MAX_COMMAND_ARGUMENT_BYTES = 65_536;
const MAX_PROMPT_BYTES = 12_000;
const MAX_REPLY_BYTES = 262_144;

export type ProjectPick =
    | { state: "selected"; project: number; path: string; model: string | null }
    | { state: "cancelled" | "unavailable" | "managed" | "busy" };

export type AgentReply =
    | { state: "answered"; text: string }
    | { state: "unavailable" | "managed" | "busy" | "stale" | "failed" | "unknown" | "too-long" };

export const MODEL_PROTOCOLS = [
    "openai-completions",
    "openai-responses",
    "anthropic-messages",
    "google-generative-ai",
] as const;

export type ModelProtocol = typeof MODEL_PROTOCOLS[number];

export type ModelCredentialState = "host-protected" | "configured" | "missing" | "unreadable";

export interface ModelConfigReady {
    state: "ready";
    configured: boolean;
    provider: string;
    model: string;
    baseUrl: string;
    protocol: ModelProtocol | "";
    credential: ModelCredentialState;
    models: string[];
}

export type ModelConfigView =
    | ModelConfigReady
    | { state: "unavailable"; reason: "agent-dir" | "invalid-settings" | "invalid-models" | "io" | "preview" };

export interface ModelConfigSaveRequest {
    provider: string;
    baseUrl: string;
    protocol: ModelProtocol;
    model: string;
    apiKey?: string;
}

export type ModelConfigSaveResult =
    | { state: "saved"; config: ModelConfigReady; credentialUpdated: boolean }
    | { state: "invalid"; field: "provider" | "baseUrl" | "protocol" | "model" | "apiKey" }
    | { state: "failed"; reason: "agent-dir" | "invalid-config" | "credential" | "io" | "preview" };

export type ModelConfigTestResult =
    | { state: "ok"; text: string; elapsedMs: number }
    | { state: "unconfigured" | "unavailable" | "failed" | "unknown" };

const HOST_PHASES = [
    "starting", "idle", "running", "awaiting-approval",
    "cancelling", "interrupted", "faulted", "closed",
] as const satisfies readonly Phase[];

export type NativeHostStatus =
    | { state: "authenticated"; sessions: number; phases: Record<typeof HOST_PHASES[number], number> }
    | { state: "no-owner" | "no-runtime" | "identity-mismatch" | "offline" };

type Validator<T> = (value: unknown) => value is T;

const isPlainObject = (value: unknown): value is Record<string, unknown> =>
    typeof value === "object" && value !== null && !Array.isArray(value);

const isCount = (value: unknown): value is number =>
    typeof value === "number" && Number.isSafeInteger(value) && value >= 0;

const isProject = (value: unknown): value is number =>
    isCount(value) && value > 0 && value <= 0xffff_ffff;

function hasKeys(value: Record<string, unknown>, ...keys: string[]): boolean {
    return Object.keys(value).length === keys.length && keys.every(key => Object.hasOwn(value, key));
}

function isProjectPath(path: unknown): boolean {
    if (typeof path !== "string") return false;
    const normalized = path.replaceAll("/", "\\")
        .replace(/^\\\\\?\\UNC\\/i, "\\\\")
        .replace(/^\\\\\?\\/, "");
    if (/[\x00-\x1f<>"|?*]/.test(normalized)) return false;
    if (/^[a-z]:\\/i.test(normalized)) return !normalized.slice(2).includes(":");
    if (!normalized.startsWith("\\\\") || normalized.includes(":")) return false;
    const [server, share] = normalized.slice(2).split("\\", 2);
    return [server, share].every(part => part?.trim() && part !== "." && part !== "..");
}

function projectPickSchema(value: unknown): value is ProjectPick {
    if (!isPlainObject(value)) return false;
    if (value.state === "selected") {
        return hasKeys(value, "state", "project", "path", "model") &&
            isProject(value.project) && isProjectPath(value.path) &&
            (value.model === null || (typeof value.model === "string" && value.model.trim().length > 0));
    }
    return hasKeys(value, "state") && typeof value.state === "string" &&
        ["cancelled", "unavailable", "managed", "busy"].includes(value.state);
}

function withinBytes(text: string, limit: number): boolean {
    return text.length <= limit && new TextEncoder().encode(text).byteLength <= limit;
}

export function promptError(project: unknown, text: unknown): "failed" | "too-long" | undefined {
    if (!isProject(project) || typeof text !== "string" || !text.trim()) return "failed";
    return withinBytes(text, MAX_PROMPT_BYTES) ? undefined : "too-long";
}

function promptArgsSchema(value: unknown): value is { project: number; text: string } {
    return isPlainObject(value) && hasKeys(value, "project", "text") && !promptError(value.project, value.text);
}

function agentReplySchema(value: unknown): value is AgentReply {
    if (!isPlainObject(value)) return false;
    if (value.state === "answered") {
        return hasKeys(value, "state", "text") && typeof value.text === "string" &&
            withinBytes(value.text, MAX_REPLY_BYTES) && value.text.trim().length > 0;
    }
    return hasKeys(value, "state") && typeof value.state === "string" &&
        ["unavailable", "managed", "busy", "stale", "failed", "unknown", "too-long"].includes(value.state);
}

export const platformIdentitySchema: Validator<PlatformIdentity> = (value): value is PlatformIdentity => {
    if (!isPlainObject(value)) return false;
    if (Object.keys(value).sort().join(",") !== "host,product,shell,version") return false;
    return typeof value.product === "string" &&
        typeof value.version === "string" &&
        typeof value.host === "string" &&
        (value.shell === "tauri" || value.shell === "browser-preview");
};

export const hostStatusSchema: Validator<NativeHostStatus> = (value): value is NativeHostStatus => {
    if (!isPlainObject(value)) return false;
    if (value.state === "authenticated") {
        const keys = Object.keys(value);
        if (keys.length !== 3 || !keys.includes("state") || !keys.includes("sessions") || !keys.includes("phases")) return false;
        const { sessions, phases } = value;
        if (!isCount(sessions) || !isPlainObject(phases) || Object.keys(phases).length !== HOST_PHASES.length) return false;
        let total = 0;
        for (const phase of HOST_PHASES) {
            const count = phases[phase];
            if (!Object.hasOwn(phases, phase) || !isCount(count)) return false;
            total += count;
        }
        return total === sessions;
    }
    return Object.keys(value).join(",") === "state" && typeof value.state === "string" &&
        ["no-owner", "no-runtime", "identity-mismatch", "offline"].includes(value.state);
};

const MODEL_CREDENTIAL_STATES = ["host-protected", "configured", "missing", "unreadable"] as const;
const MODEL_UNAVAILABLE_REASONS = ["agent-dir", "invalid-settings", "invalid-models", "io", "preview"] as const;
const MODEL_SAVE_FIELDS = ["provider", "baseUrl", "protocol", "model", "apiKey"] as const;
const MODEL_SAVE_FAILED_REASONS = ["agent-dir", "invalid-config", "credential", "io", "preview"] as const;
const MODEL_TEST_STATES = ["unconfigured", "unavailable", "failed", "unknown"] as const;
const CONTROL_CHARS = /[\u0000-\u001f\u007f-\u009f]/;
const WHITESPACE_OR_CONTROL = /[\s\u0000-\u001f\u007f-\u009f]/u;

function characterCount(text: string): number {
    return Array.from(text).length;
}

function isModelProtocol(value: unknown): value is ModelProtocol {
    return typeof value === "string" && (MODEL_PROTOCOLS as readonly string[]).includes(value);
}

function isModelCredentialState(value: unknown): value is ModelCredentialState {
    return typeof value === "string" && (MODEL_CREDENTIAL_STATES as readonly string[]).includes(value);
}

function isModelProvider(value: string): boolean {
    const trimmed = value.trim();
    return trimmed.length > 0 && characterCount(trimmed) <= 64 && /^[A-Za-z0-9][A-Za-z0-9._-]*$/.test(trimmed);
}

function isModelBaseUrl(value: string): boolean {
    const trimmed = value.trim();
    const length = characterCount(trimmed);
    if (length < 1 || length > 2048) return false;
    if (WHITESPACE_OR_CONTROL.test(trimmed) || trimmed.includes("#") || trimmed.includes("@")) return false;
    let rest: string;
    if (trimmed.startsWith("http://")) rest = trimmed.slice("http://".length);
    else if (trimmed.startsWith("https://")) rest = trimmed.slice("https://".length);
    else return false;
    const authorityEnd = rest.search(/[/?]/);
    const authority = authorityEnd === -1 ? rest : rest.slice(0, authorityEnd);
    if (!authority) return false;
    if (authority.startsWith("[")) return authority.indexOf("]") > 1;
    return authority.split(":", 1)[0].length > 0;
}

function isModelId(value: string): boolean {
    const trimmed = value.trim();
    return trimmed.length > 0 && characterCount(trimmed) <= 256 &&
        !trimmed.startsWith("-") && !WHITESPACE_OR_CONTROL.test(trimmed);
}

function isModelApiKey(value: string): boolean {
    const trimmed = value.trim();
    if (trimmed.length === 0) return true;
    return characterCount(trimmed) <= 4096 && !CONTROL_CHARS.test(trimmed);
}

function modelConfigReadySchema(value: unknown): value is ModelConfigReady {
    if (!isPlainObject(value)) return false;
    if (!hasKeys(value, "state", "configured", "provider", "model", "baseUrl", "protocol", "credential", "models")) {
        return false;
    }
    if (value.state !== "ready" || typeof value.configured !== "boolean") return false;
    if (typeof value.provider !== "string" || typeof value.model !== "string" || typeof value.baseUrl !== "string") {
        return false;
    }
    if (!(value.protocol === "" || isModelProtocol(value.protocol))) return false;
    if (!isModelCredentialState(value.credential)) return false;
    if (!Array.isArray(value.models) || value.models.length > 64) return false;
    const seen = new Set<string>();
    for (const model of value.models) {
        if (typeof model !== "string" || model.length === 0 || seen.has(model)) return false;
        seen.add(model);
    }
    return true;
}

function modelConfigViewSchema(value: unknown): value is ModelConfigView {
    if (!isPlainObject(value)) return false;
    if (value.state === "ready") return modelConfigReadySchema(value);
    return hasKeys(value, "state", "reason") && value.state === "unavailable" &&
        typeof value.reason === "string" &&
        (MODEL_UNAVAILABLE_REASONS as readonly string[]).includes(value.reason);
}

function modelConfigSaveRequestSchema(value: unknown): value is ModelConfigSaveRequest {
    if (!isPlainObject(value)) return false;
    const keys = Object.keys(value);
    if (keys.length < 4 || keys.length > 5) return false;
    if (keys.some(key => !(MODEL_SAVE_FIELDS as readonly string[]).includes(key))) return false;
    for (const key of ["provider", "baseUrl", "protocol", "model"] as const) {
        if (!Object.hasOwn(value, key)) return false;
    }
    if (typeof value.provider !== "string" || !isModelProvider(value.provider)) return false;
    if (typeof value.baseUrl !== "string" || !isModelBaseUrl(value.baseUrl)) return false;
    if (!isModelProtocol(value.protocol)) return false;
    if (typeof value.model !== "string" || !isModelId(value.model)) return false;
    if (Object.hasOwn(value, "apiKey")) {
        if (typeof value.apiKey !== "string" || !isModelApiKey(value.apiKey)) return false;
    }
    return true;
}

function modelConfigSaveArgsSchema(value: unknown): value is { request: ModelConfigSaveRequest } {
    return isPlainObject(value) && hasKeys(value, "request") && modelConfigSaveRequestSchema(value.request);
}

function modelConfigSaveResultSchema(value: unknown): value is ModelConfigSaveResult {
    if (!isPlainObject(value)) return false;
    if (value.state === "saved") {
        return hasKeys(value, "state", "config", "credentialUpdated") &&
            modelConfigReadySchema(value.config) && typeof value.credentialUpdated === "boolean";
    }
    if (value.state === "invalid") {
        return hasKeys(value, "state", "field") && typeof value.field === "string" &&
            (MODEL_SAVE_FIELDS as readonly string[]).includes(value.field);
    }
    if (value.state === "failed") {
        return hasKeys(value, "state", "reason") && typeof value.reason === "string" &&
            (MODEL_SAVE_FAILED_REASONS as readonly string[]).includes(value.reason);
    }
    return false;
}

function modelConfigTestResultSchema(value: unknown): value is ModelConfigTestResult {
    if (!isPlainObject(value)) return false;
    if (value.state === "ok") {
        return hasKeys(value, "state", "text", "elapsedMs") && typeof value.text === "string" &&
            value.text.trim().length > 0 && characterCount(value.text) <= 200 && isCount(value.elapsedMs);
    }
    return hasKeys(value, "state") && typeof value.state === "string" &&
        (MODEL_TEST_STATES as readonly string[]).includes(value.state);
}

export interface CommandSchema {
    readonly args: Validator<unknown>;
    readonly result: Validator<unknown>;
}

export const commandSchemas = {
    project_pick: {
        args: (value: unknown): value is undefined => value === undefined,
        result: projectPickSchema,
    },
    agent_prompt: {
        args: promptArgsSchema,
        result: agentReplySchema,
    },
    host_status: {
        args: (value: unknown): value is undefined => value === undefined,
        result: hostStatusSchema,
    },
    platform_identity: {
        args: (value: unknown): value is undefined => value === undefined,
        result: platformIdentitySchema,
    },
    model_config_get: {
        args: (value: unknown): value is undefined => value === undefined,
        result: modelConfigViewSchema,
    },
    model_config_save: {
        args: modelConfigSaveArgsSchema,
        result: modelConfigSaveResultSchema,
    },
    model_config_test: {
        args: (value: unknown): value is undefined => value === undefined,
        result: modelConfigTestResultSchema,
    },
} as const satisfies Record<string, CommandSchema>;

export type CommandName = keyof typeof commandSchemas;

export function isCommandName(value: string): value is CommandName {
    return Object.hasOwn(commandSchemas, value);
}
