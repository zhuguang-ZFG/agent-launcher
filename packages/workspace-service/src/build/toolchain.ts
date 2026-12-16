import {
    BuildValidationError,
    deepFreeze,
    digestOf,
    expectAbsolutePath,
    expectArchitecture,
    expectEnvKey,
    expectEnvValue,
    expectPinnedString,
    expectRecord,
    expectSha256,
    expectVersion,
    fail,
} from "./common.ts";

export type { BuildValidationError } from "./common.ts";

export interface ToolchainPin {
    readonly tool: string;
    readonly compiler: string;
    readonly version: string;
    readonly architecture: string;
    readonly executableDigest: string;
    readonly installPath: string;
}

export interface ToolchainEnvironment {
    readonly name: string;
    readonly pin: ToolchainPin;
    /** Explicit env var names allowed to be passed through from the host. */
    readonly envAllowlist: readonly string[];
    /** Explicit env var overrides (name -> value). No secrets. */
    readonly envOverrides: Readonly<Record<string, string>>;
}

function expectToolName(value: unknown, field: string): string {
    return expectPinnedString(value, field, {
        maxLength: 128,
        pattern: /^[A-Za-z0-9][A-Za-z0-9._@+/-]*$/u,
        patternCode: "invalid_format",
        patternMessage: `${field} must be a pinned tool identifier`,
    });
}

export function validateToolchainPin(input: unknown): ToolchainPin {
    const record = expectRecord(input, "toolchainPin");
    const pin: ToolchainPin = {
        tool: expectToolName(record.tool, "toolchainPin.tool"),
        compiler: expectToolName(record.compiler, "toolchainPin.compiler"),
        version: expectVersion(record.version, "toolchainPin.version"),
        architecture: expectArchitecture(record.architecture, "toolchainPin.architecture"),
        executableDigest: expectSha256(record.executableDigest, "toolchainPin.executableDigest"),
        installPath: expectAbsolutePath(record.installPath, "toolchainPin.installPath"),
    };
    return deepFreeze(pin);
}

function validateEnvAllowlist(input: unknown): readonly string[] {
    if (input === undefined) return deepFreeze([]);
    if (!Array.isArray(input)) fail("invalid_type", "toolchainEnvironment.envAllowlist", "envAllowlist must be an array");
    const keys = input.map((value, index) => expectEnvKey(value, `toolchainEnvironment.envAllowlist[${index}]`));
    const unique = [...new Set(keys)].sort((a, b) => a < b ? -1 : a > b ? 1 : 0);
    return deepFreeze(unique);
}

function validateEnvOverrides(input: unknown): Readonly<Record<string, string>> {
    if (input === undefined) return deepFreeze({});
    const record = expectRecord(input, "toolchainEnvironment.envOverrides");
    const out: Record<string, string> = {};
    for (const key of Object.keys(record).sort()) {
        const validKey = expectEnvKey(key, "toolchainEnvironment.envOverrides key");
        out[validKey] = expectEnvValue(record[key], `toolchainEnvironment.envOverrides.${validKey}`);
    }
    return deepFreeze(out);
}

export function validateToolchainEnvironment(input: unknown): ToolchainEnvironment {
    const record = expectRecord(input, "toolchainEnvironment");
    const env: ToolchainEnvironment = {
        name: expectPinnedString(record.name, "toolchainEnvironment.name", { maxLength: 128 }),
        pin: validateToolchainPin(record.pin),
        envAllowlist: validateEnvAllowlist(record.envAllowlist),
        envOverrides: validateEnvOverrides(record.envOverrides),
    };

    // An override is an explicit value; allowing it to also be host-passthrough is ambiguous.
    const overrideKeys = new Set(Object.keys(env.envOverrides));
    for (const key of env.envAllowlist) {
        if (overrideKeys.has(key)) {
            fail(
                "ambiguous_env",
                "toolchainEnvironment.envAllowlist",
                `envAllowlist contains ${key} which is also defined in envOverrides`,
            );
        }
    }
    return deepFreeze(env);
}

export function toolchainPinDigest(pin: ToolchainPin): string {
    return digestOf({
        tool: pin.tool,
        compiler: pin.compiler,
        version: pin.version,
        architecture: pin.architecture,
        executableDigest: pin.executableDigest,
        installPath: pin.installPath,
    });
}

export function toolchainEnvironmentDigest(env: ToolchainEnvironment): string {
    return digestOf({
        name: env.name,
        pin: toolchainPinDigest(env.pin),
        envAllowlist: [...env.envAllowlist],
        envOverrides: env.envOverrides,
    });
}

export function assertToolchainPin(value: unknown): asserts value is ToolchainPin {
    validateToolchainPin(value);
}

export function assertToolchainEnvironment(value: unknown): asserts value is ToolchainEnvironment {
    validateToolchainEnvironment(value);
}
