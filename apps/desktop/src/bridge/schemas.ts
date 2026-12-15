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
} as const satisfies Record<string, CommandSchema>;

export type CommandName = keyof typeof commandSchemas;

export function isCommandName(value: string): value is CommandName {
    return Object.hasOwn(commandSchemas, value);
}
