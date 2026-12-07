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

export interface CommandSchema {
    readonly args: Validator<unknown>;
    readonly result: Validator<unknown>;
}

export const commandSchemas = {
    platform_identity: {
        args: (value: unknown): value is undefined => value === undefined,
        result: platformIdentitySchema,
    },
} as const satisfies Record<string, CommandSchema>;

export type CommandName = keyof typeof commandSchemas;

export function isCommandName(value: string): value is CommandName {
    return Object.hasOwn(commandSchemas, value);
}
