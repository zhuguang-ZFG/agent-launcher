import { createHash } from "node:crypto";
import { readFileSync, readdirSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { canonicalize, contractByteLimit, ContractError, parseFrame } from "./json.ts";
import type { JsonValue } from "./json.ts";
import { validateSemantics } from "./semantics.ts";

type Schema = Record<string, unknown>;
const keys = new Set([
    "$ref", "type", "const", "enum", "properties", "required", "additionalProperties",
    "items", "minItems", "maxItems", "minLength", "maxLength", "minimum", "maximum", "pattern",
    "format", "oneOf", "allOf", "not",
]);
const schemaTypes = new Set(["object", "array", "integer", "number", "string", "boolean", "null"]);
const prefix = "#/$defs/";
const formats: Record<string, (value: string) => boolean> = {
    uuid: value => value.length === 36 && /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/u.test(value),
    sha256: value => value.length === 64 && /^[0-9a-f]{64}$/u.test(value),
    "date-time": value => value.length === 24 && /^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]{3}Z$/u.test(value) &&
        !value.startsWith("0000-") && Number.isFinite(Date.parse(value)) && new Date(value).toISOString() === value,
};

function isObject(value: unknown): value is Schema {
    return value !== null && typeof value === "object" && !Array.isArray(value);
}

function registration(message: string): never {
    throw new ContractError("InvalidSchema", message);
}

function inspect(name: string, value: unknown, definitions: Map<string, Schema>, active: Set<string>): void {
    if (!isObject(value)) registration("Expected schema object in " + name);
    for (const keyword of Object.keys(value)) {
        if (!keys.has(keyword)) registration("Unsupported schema keyword " + keyword);
    }
    const reference = value.$ref;
    if (reference !== undefined) {
        if (typeof reference !== "string" || !reference.startsWith(prefix) || Object.keys(value).length !== 1) {
            registration("Invalid reference in " + name);
        }
        const target = reference.slice(prefix.length);
        if (!definitions.has(target) || active.has(target)) registration("Invalid reference target " + target);
    }
    if (value.type !== undefined && !schemaTypes.has(value.type as string)) registration("Invalid type in " + name);
    if (value.format !== undefined && (typeof value.format !== "string" || !Object.hasOwn(formats, value.format))) {
        registration("Unknown format in " + name);
    }
    if (value.pattern !== undefined) {
        if (typeof value.pattern !== "string") registration("Invalid pattern in " + name);
        try { new RegExp(value.pattern, "u"); } catch { registration("Invalid pattern in " + name); }
    }
    if (value.enum !== undefined && (!Array.isArray(value.enum) || value.enum.length === 0)) registration("Invalid enum in " + name);
    if (value.type === "object" && (!isObject(value.properties) ||
        (value.additionalProperties !== false && !isObject(value.additionalProperties)))) {
        registration("Object schema must close its properties in " + name);
    }
    if (value.properties !== undefined) {
        if (!isObject(value.properties)) registration("Invalid properties in " + name);
        for (const property of Object.values(value.properties)) inspect(name, property, definitions, active);
    }
    if (value.required !== undefined &&
        (!Array.isArray(value.required) || !isObject(value.properties) ||
            !value.required.every(key => typeof key === "string" && Object.hasOwn(value.properties as object, key)) ||
            new Set(value.required).size !== value.required.length)) registration("Invalid required names in " + name);
    if (value.additionalProperties !== undefined && value.additionalProperties !== false) {
        if (!isObject(value.additionalProperties) || !isObject(value.properties) || Object.keys(value.properties).length !== 0) {
            registration("Typed maps may not mix with named properties in " + name);
        }
        inspect(name, value.additionalProperties, definitions, active);
    }
    for (const keyword of ["items", "not"]) {
        if (Object.hasOwn(value, keyword)) inspect(name, value[keyword], definitions, active);
    }
    for (const keyword of ["oneOf", "allOf"]) {
        const children = value[keyword];
        if (children === undefined) continue;
        if (!Array.isArray(children) || children.length === 0) registration("Invalid " + keyword + " in " + name);
        for (const child of children) inspect(name, child, definitions, active);
    }
    for (const keyword of ["minItems", "maxItems", "minLength", "maxLength", "minimum", "maximum"]) {
        const limit = value[keyword];
        if (limit === undefined) continue;
        if (typeof limit !== "number" || !Number.isFinite(limit) ||
            (keyword !== "minimum" && keyword !== "maximum" && (!Number.isSafeInteger(limit) || limit < 0))) {
            registration("Invalid limit in " + name);
        }
    }
}

function checkType(type: string, value: unknown): boolean {
    switch (type) {
        case "object": return isObject(value);
        case "array": return Array.isArray(value);
        case "integer": return Number.isSafeInteger(value);
        case "null": return value === null;
        default: return typeof value === type;
    }
}

function equal(left: unknown, right: unknown): boolean {
    return typeof left === "object" && typeof right === "object" ? canonicalize(left) === canonicalize(right) : left === right;
}

function matches(
    schema: Schema, value: unknown, definitions: Map<string, Schema>,
    roundedIntegers?: ReadonlySet<string>, path: Array<string | number> = [],
): boolean {
    function inPlace(child: Schema): boolean {
        return matches(child, value, definitions, roundedIntegers, path);
    }
    function atChild(child: Schema, key: string | number, childValue: unknown): boolean {
        path.push(key);
        const valid = matches(child, childValue, definitions, roundedIntegers, path);
        path.pop();
        return valid;
    }
    if (schema.$ref !== undefined) {
        const name = (schema.$ref as string).slice(prefix.length);
        if (!inPlace(definitions.get(name)!)) return false;
        try {
            validateSemantics(name, value);
            return true;
        } catch (error) {
            if (error instanceof ContractError && error.code === "InvalidContract") return false;
            throw error;
        }
    }
    if (schema.type !== undefined && !checkType(schema.type as string, value)) return false;
    if (Object.hasOwn(schema, "const") && !equal(schema.const, value)) return false;
    if (Array.isArray(schema.enum) && !schema.enum.some(option => equal(option, value))) return false;
    if (typeof value === "number" && roundedIntegers?.size &&
        (schema.type === "integer" || Number.isSafeInteger(schema.const) ||
            (Array.isArray(schema.enum) && schema.enum.some(option => option === value && Number.isSafeInteger(option)))) &&
        roundedIntegers.has(JSON.stringify(path))) return false;
    if (Array.isArray(schema.oneOf) && schema.oneOf.filter(inPlace).length !== 1) return false;
    if (Array.isArray(schema.allOf) && !schema.allOf.every(inPlace)) return false;
    if (isObject(schema.not) && inPlace(schema.not)) return false;

    if (isObject(value)) {
        const properties = isObject(schema.properties) ? schema.properties : undefined;
        if (Array.isArray(schema.required) && !schema.required.every(key => Object.hasOwn(value, key))) return false;
        if (properties || schema.additionalProperties === false) {
            for (const [key, child] of Object.entries(value)) {
                if (properties && Object.hasOwn(properties, key)) {
                    if (!atChild(properties[key] as Schema, key, child)) return false;
                } else if (schema.additionalProperties === false) {
                    return false;
                } else if (isObject(schema.additionalProperties) && !atChild(schema.additionalProperties, key, child)) {
                    return false;
                }
            }
        }
    }
    if (Array.isArray(value)) {
        if (value.length < (schema.minItems as number ?? 0) || value.length > (schema.maxItems as number ?? Infinity)) return false;
        const itemSchema = schema.items;
        if (isObject(itemSchema) && !value.every((child, index) => atChild(itemSchema, index, child))) return false;
    }
    if (typeof value === "string") {
        if (schema.minLength !== undefined || schema.maxLength !== undefined) {
            let length = 0;
            for (const _ of value) length++;
            if (length < (schema.minLength as number ?? 0) || length > (schema.maxLength as number ?? Infinity)) return false;
        }
        if (typeof schema.pattern === "string" && !new RegExp(schema.pattern, "u").test(value)) return false;
        if (typeof schema.format === "string" && !formats[schema.format](value)) return false;
    }
    if (typeof value === "number" &&
        (value < (schema.minimum as number ?? -Infinity) || value > (schema.maximum as number ?? Infinity))) return false;
    return true;
}

export interface ContractRegistry {
    validateSchema(name: string, value: unknown): void;
    validateWireValue(name: string, value: JsonValue, roundedIntegers?: ReadonlySet<string>, path?: Array<string | number>): void;
    schemaBundle(name: string): SchemaBundle;
    schemaDigest(name: string): string;
}

export interface SchemaBundle {
    rootContract: string;
    files: { path: string; sha256: string }[];
}

function references(node: Schema): string[] {
    if (typeof node.$ref === "string") return [node.$ref.slice(prefix.length)];
    const children: Schema[] = isObject(node.properties) ? Object.values(node.properties) as Schema[] : [];
    for (const keyword of ["items", "not", "additionalProperties"]) {
        if (isObject(node[keyword])) children.push(node[keyword] as Schema);
    }
    for (const keyword of ["allOf", "oneOf"]) {
        if (Array.isArray(node[keyword])) children.push(...node[keyword] as Schema[]);
    }
    return children.flatMap(references);
}

export function loadContractRegistry(directory: URL | string = new URL("../schemas/", import.meta.url)): ContractRegistry {
    const path = typeof directory === "string" ? directory : fileURLToPath(directory);
    const definitions = new Map<string, Schema>();
    const filesByDefinition = new Map<string, string>();
    const rawDigests = new Map<string, string>();
    for (const file of readdirSync(path).filter(name => name.endsWith(".json")).sort()) {
        const bytes = readFileSync(join(path, file));
        const document: unknown = parseFrame(bytes);
        if (!isObject(document) || Object.keys(document).length !== 1 || !isObject(document.$defs)) {
            registration("Missing definitions in " + file);
        }
        const digest = createHash("sha256").update(bytes).digest("hex");
        rawDigests.set(file, digest);
        for (const [name, value] of Object.entries(document.$defs)) {
            if (!/^[A-Za-z][A-Za-z0-9]*$/u.test(name) || definitions.has(name) || !isObject(value)) registration("Invalid definition " + name);
            definitions.set(name, value);
            filesByDefinition.set(name, file);
        }
    }
    if (definitions.size === 0) registration("No definitions found");
    for (const [name, definition] of definitions) inspect(name, definition, definitions, new Set([name]));
    const directReferences = new Map([...definitions].map(([name, schema]) => [name, references(schema)]));
    const reachableFiles = new Map<string, Set<string>>();
    const visiting = new Set<string>();
    function findReachableFiles(name: string): Set<string> {
        const cached = reachableFiles.get(name);
        if (cached) return cached;
        if (visiting.has(name)) registration("Cyclic reference in " + name);
        visiting.add(name);
        const files = new Set([filesByDefinition.get(name)!]);
        for (const target of directReferences.get(name)!) {
            for (const file of findReachableFiles(target)) files.add(file);
        }
        visiting.delete(name);
        reachableFiles.set(name, files);
        return files;
    }
    for (const name of definitions.keys()) findReachableFiles(name);

    function schemaBundle(name: string): SchemaBundle {
        const files = reachableFiles.get(name);
        if (!files) throw new ContractError("UnknownContract");
        return { rootContract: name, files: [...files].sort().map(path => ({ path, sha256: rawDigests.get(path)! })) };
    }

    function validateWireValue(
        name: string, value: unknown, roundedIntegers?: ReadonlySet<string>, path?: Array<string | number>,
    ): void {
        const schema = definitions.get(name);
        if (!schema) throw new ContractError("UnknownContract");
        if (isObject(value) && Object.hasOwn(value, "protocolVersion") && value.protocolVersion !== 1) {
            throw new ContractError("UnsupportedProtocolVersion");
        }
        if (!matches(schema, value, definitions, roundedIntegers, path)) throw new ContractError("InvalidContract", "Invalid " + name);
        validateSemantics(name, value);
    }

    return {
        validateSchema(name, value) {
            const encoded = canonicalize(value);
            if (Buffer.byteLength(encoded) > contractByteLimit(name)) throw new ContractError("FrameTooLarge");
            validateWireValue(name, value);
        },
        validateWireValue,
        schemaBundle,
        schemaDigest(name) {
            return createHash("sha256").update(canonicalize(schemaBundle(name)), "utf8").digest("hex");
        },
    };
}

