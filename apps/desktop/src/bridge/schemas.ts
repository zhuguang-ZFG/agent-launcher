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

export type NativeHostStatus =
    | { state: "authenticated"; sessions: number }
    | { state: "no-owner" | "no-runtime" | "identity-mismatch" | "offline" };

type Validator<T> = (value: unknown) => value is T;

const isPlainObject = (value: unknown): value is Record<string, unknown> =>
    typeof value === "object" && value !== null && !Array.isArray(value);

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
        return Object.keys(value).sort().join(",") === "sessions,state" &&
            typeof value.sessions === "number" && Number.isSafeInteger(value.sessions) && value.sessions >= 0;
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
