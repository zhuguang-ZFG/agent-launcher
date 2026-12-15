import { createHash } from "node:crypto";

export const MAX_FRAME_BYTES = 1024 * 1024;
export const MAX_JSON_DEPTH = 64;

export function contractByteLimit(name: string): number {
    // The full inspection is an Artifact. It never travels on the control channel.
    if (name === "FirmwareInspectReport") return 4 * 1024 * 1024;
    if (name === "FirmwareInspectResult") return 64 * 1024;
    return MAX_FRAME_BYTES;
}

export type JsonValue = null | boolean | number | string | JsonValue[] | { [key: string]: JsonValue };

export class ContractError extends Error {
    readonly code: string;

    constructor(code: string, message = code) {
        super(message);
        this.name = "ContractError";
        this.code = code;
    }
}

function invalidJson(): never {
    throw new ContractError("InvalidJson");
}

function scalar(value: string): string {
    if (/[\ud800-\udfff]/u.test(value)) invalidJson();
    return value;
}

function parseString(token: string): string {
    let value: string;
    try {
        value = JSON.parse(token);
    } catch {
        return invalidJson();
    }
    return scalar(value);
}

function isExactlyIntegral(token: string): boolean {
    const [mantissa, exponent = "0"] = token.split(/[eE]/u);
    const fraction = mantissa.split(".")[1] ?? "";
    const digits = mantissa.replace(/[-.]/gu, "");
    const significant = digits.replace(/0+$/u, "");
    return significant.length === 0 || Number(exponent) >= fraction.length - (digits.length - significant.length);
}

/** Parse before validation so duplicate keys, including escaped spellings, cannot disappear. */
export function parseFrame(bytes: Uint8Array | string, roundedIntegers?: Set<string>, byteLimit = MAX_FRAME_BYTES): JsonValue {
    if ((typeof bytes === "string" ? Buffer.byteLength(bytes, "utf8") : bytes.byteLength) > byteLimit) {
        throw new ContractError("FrameTooLarge");
    }
    let text: string;
    try {
        // Preserve a BOM so the JSON grammar can reject it consistently with the Host.
        text = typeof bytes === "string" ? scalar(bytes) :
            new TextDecoder("utf-8", { fatal: true, ignoreBOM: true }).decode(bytes);
    } catch {
        return invalidJson();
    }

    let cursor = 0;
    const token = /-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?|true|false|null|[{}\[\]:,]/y;
    const whitespace = /[ \t\r\n]*/y;

    function readToken(): string | undefined {
        whitespace.lastIndex = cursor;
        whitespace.exec(text);
        cursor = whitespace.lastIndex;
        if (cursor === text.length) return undefined;
        if (text[cursor] === '"') {
            const start = cursor++;
            while (cursor < text.length) {
                const character = text[cursor++];
                if (character === '"') return text.slice(start, cursor);
                if (character === "\\") cursor++;
            }
            return invalidJson();
        }
        token.lastIndex = cursor;
        const match = token.exec(text);
        if (!match) return invalidJson();
        cursor = token.lastIndex;
        return match[0];
    }

    let next = readToken();
    function take(): string {
        if (next === undefined) return invalidJson();
        const current = next;
        next = readToken();
        return current;
    }

    function isNext(expected: string): boolean {
        return next === expected;
    }

    const path: Array<string | number> = [];
    function readChild(key: string | number, depth: number): JsonValue {
        path.push(key);
        const value = readValue(depth);
        path.pop();
        return value;
    }

    function readValue(depth: number): JsonValue {
        const current = take();
        if (current === "{" || current === "[") {
            if (depth === MAX_JSON_DEPTH) throw new ContractError("FrameTooDeep");
            if (current === "[") {
                const list: JsonValue[] = [];
                if (!isNext("]")) {
                    do {
                        list.push(readChild(list.length, depth + 1));
                    } while (isNext(",") && take());
                }
                if (take() !== "]") return invalidJson();
                return list;
            }
            const object: Record<string, JsonValue> = Object.create(null);
            if (!isNext("}")) {
                do {
                    const keyToken = take();
                    if (!keyToken.startsWith('"')) return invalidJson();
                    const key = parseString(keyToken);
                    if (Object.hasOwn(object, key)) throw new ContractError("DuplicateJsonKey");
                    if (take() !== ":") return invalidJson();
                    object[key] = readChild(key, depth + 1);
                } while (isNext(",") && take());
            }
            if (take() !== "}") return invalidJson();
            return object;
        }
        if (current.startsWith('"')) return parseString(current);
        if (current === "true") return true;
        if (current === "false") return false;
        if (current === "null") return null;
        const number = Number(current);
        if (!Number.isFinite(number)) return invalidJson();
        if (roundedIntegers && Number.isSafeInteger(number) && !isExactlyIntegral(current)) {
            roundedIntegers.add(JSON.stringify(path));
        }
        return number;
    }

    const result = readValue(0);
    if (next !== undefined) return invalidJson();
    return result;
}

/** Restrict in-memory callers to the same JSON data accepted on the wire. */
export function canonicalize(value: unknown, depth = 0): string {
    if (value === null || typeof value === "boolean") return JSON.stringify(value);
    if (typeof value === "string") return JSON.stringify(scalar(value));
    if (typeof value === "number" && Number.isFinite(value)) return JSON.stringify(value);
    if (typeof value !== "object") return invalidJson();
    if (depth === MAX_JSON_DEPTH) throw new ContractError("FrameTooDeep");

    if (Array.isArray(value)) {
        if (Reflect.ownKeys(value).length !== value.length + 1) return invalidJson();
        const items: string[] = [];
        for (let index = 0; index < value.length; index++) {
            const item = Object.getOwnPropertyDescriptor(value, String(index));
            if (!item || !Object.hasOwn(item, "value") || !item.enumerable) return invalidJson();
            items.push(canonicalize(item.value, depth + 1));
        }
        return "[" + items.join(",") + "]";
    }
    const prototype = Object.getPrototypeOf(value);
    if (prototype !== Object.prototype && prototype !== null) return invalidJson();

    const keys = Reflect.ownKeys(value);
    if (keys.some(key => typeof key !== "string")) return invalidJson();
    const properties: string[] = [];
    for (const key of (keys as string[]).sort()) {
        const property = Object.getOwnPropertyDescriptor(value, key);
        if (!property || !Object.hasOwn(property, "value") || !property.enumerable) return invalidJson();
        properties.push(JSON.stringify(scalar(key)) + ":" + canonicalize(property.value, depth + 1));
    }
    return "{" + properties.join(",") + "}";
}

export function canonicalJson(bytes: Uint8Array | string): string {
    return canonicalize(parseFrame(bytes));
}

export function canonicalDigest(bytes: Uint8Array | string): string {
    return createHash("sha256").update(canonicalJson(bytes), "utf8").digest("hex");
}

