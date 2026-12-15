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
