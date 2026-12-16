import { createHash } from "node:crypto";
import { isAbsolute, win32 } from "node:path";

export class BuildValidationError extends Error {
    readonly code: string;
    readonly field: string;

    constructor(code: string, field: string, message: string) {
        super(message);
        this.name = "BuildValidationError";
        this.code = code;
        this.field = field;
    }
}

export function fail(code: string, field: string, message: string): never {
    throw new BuildValidationError(code, field, message);
}

export function isRecord(value: unknown): value is Record<string, unknown> {
    return value !== null && typeof value === "object" && !Array.isArray(value);
}

export function expectRecord(value: unknown, field: string): Record<string, unknown> {
    if (!isRecord(value)) fail("invalid_type", field, `${field} must be an object`);
    return value;
}

const CONTROL_CHARS = /[\u0000-\u001f\u007f]/u;
const SHA256_HEX = /^[0-9a-f]{64}$/u;
const VERSION_PINNED = /^(?!$)(?!latest$)(?!current$)(?!stable$)(?!nightly$)(?!any$)(?!\*$).+$/iu;
const VERSION_RANGE = /(^|[\s,|])(?:[\^~*]|>=|<=|>|<)|(?:^|[.\-])(?:x|X|\*)(?:[.\-]|$)|(?:[.\-])(?:x|X|\*)(?:[.\-]|$)|\*/u;

export function expectPinnedString(
    value: unknown,
    field: string,
    opts: { maxLength?: number; pattern?: RegExp; patternCode?: string; patternMessage?: string } = {},
): string {
    if (typeof value !== "string") fail("invalid_type", field, `${field} must be a string`);
    if (value.length === 0) fail("unpinned", field, `${field} must not be empty`);
    if (value.length > (opts.maxLength ?? 1024)) fail("too_long", field, `${field} is too long`);
    if (value.trim() !== value) fail("invalid_format", field, `${field} must not have surrounding whitespace`);
    if (CONTROL_CHARS.test(value)) fail("control_chars", field, `${field} must not contain control characters`);
    if (opts.pattern && !opts.pattern.test(value)) {
        fail(opts.patternCode ?? "invalid_format", field, opts.patternMessage ?? `${field} has invalid format`);
    }
    return value;
}

export function expectVersion(value: unknown, field: string): string {
    const version = expectPinnedString(value, field, { maxLength: 128 });
    if (!VERSION_PINNED.test(version) || VERSION_RANGE.test(version) || version.includes("..") || version.includes(" ")) {
        fail("unpinned", field, `${field} must be an exact pinned version`);
    }
    return version;
}

export function expectSha256(value: unknown, field: string): string {
    const digest = expectPinnedString(value, field, { maxLength: 64 });
    const normalized = digest.toLowerCase();
    if (!SHA256_HEX.test(normalized)) fail("invalid_digest", field, `${field} must be a lowercase/hex SHA-256 digest`);
    return normalized;
}

export function isAbsolutePath(value: string): boolean {
    // Accept POSIX absolute or Windows absolute (including UNC). Reject drive-relative and rooted-relative oddities.
    if (win32.isAbsolute(value) || isAbsolute(value)) {
        // Reject bare drive letter without root or relative-like forms.
        if (/^[A-Za-z]:[^\\/]/u.test(value)) return false;
        return true;
    }
    return false;
}

export function expectAbsolutePath(value: unknown, field: string): string {
    const path = expectPinnedString(value, field, { maxLength: 4096 });
    if (!isAbsolutePath(path)) fail("relative_path", field, `${field} must be an absolute path`);
    if (path.includes("\0")) fail("control_chars", field, `${field} must not contain control characters`);
    // Reject path traversal segments that would make the pin ambiguous.
    const segments = path.split(/[\\/]+/u);
    if (segments.some((seg) => seg === "." || seg === "..")) {
        fail("relative_path", field, `${field} must not contain relative path segments`);
    }
    return path;
}

export function expectArchitecture(value: unknown, field: string): string {
    const arch = expectPinnedString(value, field, { maxLength: 64 });
    const lowered = arch.toLowerCase();
    if (["any", "unknown", "native", "all", "*"].includes(lowered)) {
        fail("unpinned", field, `${field} must be a concrete architecture`);
    }
    if (!/^[A-Za-z0-9][A-Za-z0-9._-]*$/u.test(arch)) {
        fail("invalid_format", field, `${field} contains invalid characters`);
    }
    return arch;
}

const SECRET_KEY = /(?:^|[_-])(secret|token|password|passwd|credential|api[_-]?key|private[_-]?key|access[_-]?key|client[_-]?secret)(?:$|[_-])/iu;
const SECRET_VALUE = /^(?:Bearer\s+|Basic\s+|-----BEGIN [A-Z ]+PRIVATE KEY-----)/u;

export function expectEnvKey(value: unknown, field: string): string {
    const key = expectPinnedString(value, field, { maxLength: 256 });
    if (!/^[A-Za-z_][A-Za-z0-9_]*$/u.test(key)) {
        fail("invalid_format", field, `${field} must be a valid environment variable name`);
    }
    if (SECRET_KEY.test(key)) fail("secret", field, `${field} must not reference a secret`);
    return key;
}

export function expectEnvValue(value: unknown, field: string): string {
    const v = expectPinnedString(value, field, { maxLength: 8192 });
    if (SECRET_VALUE.test(v)) fail("secret", field, `${field} must not contain a secret value`);
    return v;
}

export function canonicalJson(value: unknown): string {
    if (value === null) return "null";
    if (typeof value === "boolean") return value ? "true" : "false";
    if (typeof value === "number") {
        if (!Number.isFinite(value)) fail("invalid_json", "value", "non-finite numbers are not allowed");
        return Object.is(value, -0) ? "0" : JSON.stringify(value);
    }
    if (typeof value === "string") return JSON.stringify(value);
    if (Array.isArray(value)) return `[${value.map((item) => canonicalJson(item)).join(",")}]`;
    if (isRecord(value)) {
        const keys = Object.keys(value).sort();
        return `{${keys.map((k) => `${JSON.stringify(k)}:${canonicalJson(value[k])}`).join(",")}}`;
    }
    fail("invalid_json", "value", `unsupported value type: ${typeof value}`);
}

export function sha256Hex(value: string | Uint8Array): string {
    return createHash("sha256").update(value).digest("hex");
}

export function digestOf(value: unknown): string {
    return sha256Hex(canonicalJson(value));
}

export function deepFreeze<T>(value: T): T {
    if (value === null || typeof value !== "object") return value;
    if (Object.isFrozen(value)) return value;
    for (const item of Object.values(value as Record<string, unknown>)) {
        deepFreeze(item);
    }
    return Object.freeze(value);
}

export function sortedUniqueStrings(values: unknown, field: string): readonly string[] {
    if (!Array.isArray(values)) fail("invalid_type", field, `${field} must be an array`);
    const out = values.map((v, i) => expectPinnedString(v, `${field}[${i}]`, { maxLength: 512 }));
    const sorted = [...new Set(out)].sort((a, b) => a < b ? -1 : a > b ? 1 : 0);
    return deepFreeze(sorted);
}
