import { createHash } from "node:crypto";
import { closeSync, openSync, readFileSync, readSync, realpathSync, statSync, type Stats } from "node:fs";
import { isAbsolute, relative, sep } from "node:path";
import { HelperError } from "./inspect.ts";

export const EXECUTOR_MANIFEST_SCHEMA_VERSION = 1;

export interface ExecutorManifestHelper {
    version: string;
    platform: string;
    abi: string;
    installRoot: string;
    entry: string;
    sha256: string;
}

export interface ExecutorManifestTool {
    toolId: string;
    path: string;
    sha256: string;
}

export interface ExecutorManifest {
    schemaVersion: typeof EXECUTOR_MANIFEST_SCHEMA_VERSION;
    helper: ExecutorManifestHelper;
    tools: ExecutorManifestTool[];
}

export interface RegisteredExecutable {
    toolId: string;
    /** Canonical absolute path, resolved when the manifest was loaded. */
    path: string;
    sha256: string;
}

/**
 * Execution capability boundary. The helper may only launch tools registered
 * in its startup manifest, and the bytes at the registered path must still
 * match the frozen digest. Both checks fail closed with structured errors.
 */
export interface ExecutorCapabilityRegistry {
    resolve(executable: string): RegisteredExecutable;
    verify(tool: RegisteredExecutable): void;
}

const TOOL_ID_PATTERN = /^[a-z0-9][a-z0-9._-]{0,63}$/u;
const SHA256_PATTERN = /^[0-9a-f]{64}$/u;

function manifestInvalid(message: string): never {
    throw new HelperError("ManifestInvalid", message);
}

function asRecord(value: unknown): Record<string, unknown> | undefined {
    return value !== null && typeof value === "object" && !Array.isArray(value)
        ? value as Record<string, unknown>
        : undefined;
}

function manifestString(record: Record<string, unknown>, key: string, label: string): string {
    const value = record[key];
    if (typeof value !== "string" || value === "") manifestInvalid(`${label}.${key} must be a non-empty string`);
    if (value.includes("\0")) manifestInvalid(`${label}.${key} must not contain NUL`);
    return value;
}

function digestPattern(record: Record<string, unknown>, key: string, label: string): string {
    const value = manifestString(record, key, label).toLowerCase();
    if (!SHA256_PATTERN.test(value)) manifestInvalid(`${label}.${key} must be a lowercase SHA-256 hex digest`);
    return value;
}

function hashFile(path: string): string {
    const fd = openSync(path, "r");
    try {
        const hash = createHash("sha256");
        const buffer = Buffer.allocUnsafe(64 * 1024);
        for (;;) {
            const read = readSync(fd, buffer, 0, buffer.byteLength, null);
            if (read === 0) break;
            hash.update(buffer.subarray(0, read));
        }
        return hash.digest("hex");
    } finally {
        closeSync(fd);
    }
}

function resolveFile(path: string, label: string): string {
    if (!isAbsolute(path)) manifestInvalid(`${label} must be an absolute path`);
    let resolved: string;
    try {
        resolved = realpathSync(path);
    } catch {
        manifestInvalid(`${label} does not exist: ${path}`);
    }
    let stats: Stats;
    try {
        stats = statSync(resolved);
    } catch {
        manifestInvalid(`${label} cannot be read: ${path}`);
    }
    if (!stats.isFile()) manifestInvalid(`${label} is not a regular file: ${path}`);
    return resolved;
}

/**
 * Reads and validates a helper startup manifest. The helper entry digest is
 * verified immediately; tool digests are verified when a run is authorized so
 * a swapped binary is detected without re-hashing unused tools at startup.
 */
export function readExecutorManifest(manifestPath: string): ExecutorManifest {
    let parsed: unknown;
    try {
        parsed = JSON.parse(readFileSync(manifestPath, "utf8")) as unknown;
    } catch (error) {
        manifestInvalid(`cannot read manifest: ${(error as Error).message}`);
    }
    const root = asRecord(parsed);
    if (!root) manifestInvalid("manifest must be a JSON object");
    if (root.schemaVersion !== EXECUTOR_MANIFEST_SCHEMA_VERSION) {
        manifestInvalid(`manifest.schemaVersion must be ${EXECUTOR_MANIFEST_SCHEMA_VERSION}`);
    }

    const helperRecord = asRecord(root.helper);
    if (!helperRecord) manifestInvalid("manifest.helper must be an object");
    const helper: ExecutorManifestHelper = {
        version: manifestString(helperRecord, "version", "manifest.helper"),
        platform: manifestString(helperRecord, "platform", "manifest.helper"),
        abi: manifestString(helperRecord, "abi", "manifest.helper"),
        installRoot: manifestString(helperRecord, "installRoot", "manifest.helper"),
        entry: manifestString(helperRecord, "entry", "manifest.helper"),
        sha256: digestPattern(helperRecord, "sha256", "manifest.helper"),
    };
    if (!isAbsolute(helper.installRoot)) manifestInvalid("manifest.helper.installRoot must be an absolute path");
    let installRoot: string;
    try {
        installRoot = realpathSync(helper.installRoot);
    } catch {
        manifestInvalid(`manifest.helper.installRoot does not exist: ${helper.installRoot}`);
    }
    const entry = resolveFile(helper.entry, "manifest.helper.entry");
    const entryRelative = relative(installRoot, entry);
    if (entryRelative === "" || entryRelative === ".." || entryRelative.startsWith(`..${sep}`) || isAbsolute(entryRelative)) {
        manifestInvalid("manifest.helper.entry must stay inside manifest.helper.installRoot");
    }
    if (hashFile(entry) !== helper.sha256) {
        throw new HelperError("ExecutorIdentityMismatch", "helper entry digest does not match the manifest");
    }

    const toolsRaw = root.tools;
    if (!Array.isArray(toolsRaw)) manifestInvalid("manifest.tools must be an array");
    const toolIds = new Set<string>();
    const toolPaths = new Set<string>();
    const tools: ExecutorManifestTool[] = [];
    for (const [index, raw] of toolsRaw.entries()) {
        const label = `manifest.tools[${index}]`;
        const record = asRecord(raw);
        if (!record) manifestInvalid(`${label} must be an object`);
        const toolId = manifestString(record, "toolId", label);
        if (!TOOL_ID_PATTERN.test(toolId)) manifestInvalid(`${label}.toolId is invalid`);
        if (toolIds.has(toolId)) manifestInvalid(`duplicate toolId ${toolId}`);
        toolIds.add(toolId);
        const path = resolveFile(manifestString(record, "path", label), `${label}.path`);
        if (toolPaths.has(path)) manifestInvalid(`duplicate executable path ${path}`);
        toolPaths.add(path);
        tools.push({ toolId, path, sha256: digestPattern(record, "sha256", label) });
    }
    return {
        schemaVersion: EXECUTOR_MANIFEST_SCHEMA_VERSION,
        helper: { ...helper, installRoot, entry },
        tools,
    };
}

export function createExecutorCapabilityRegistry(manifest: ExecutorManifest): ExecutorCapabilityRegistry {
    const byPath = new Map<string, RegisteredExecutable>();
    for (const tool of manifest.tools) {
        byPath.set(tool.path, Object.freeze({ toolId: tool.toolId, path: tool.path, sha256: tool.sha256 }));
    }
    const verified = new Map<string, { mtimeMs: number; size: number; digest: string }>();
    return {
        resolve(executable: string): RegisteredExecutable {
            if (executable === "" || executable.includes("\0") || !isAbsolute(executable)) {
                throw new HelperError("ExecutorUnsupported", "executable must be a registered absolute path");
            }
            let resolved: string;
            try {
                resolved = realpathSync(executable);
            } catch {
                throw new HelperError("ExecutorUnsupported", `executable is not registered: ${executable}`);
            }
            const tool = byPath.get(resolved);
            if (!tool) throw new HelperError("ExecutorUnsupported", `executable is not registered: ${executable}`);
            return tool;
        },
        verify(tool: RegisteredExecutable): void {
            let stats: Stats;
            try {
                stats = statSync(tool.path);
            } catch {
                throw new HelperError("ExecutorIdentityMismatch", `registered executable is unavailable: ${tool.path}`);
            }
            if (!stats.isFile()) {
                throw new HelperError("ExecutorIdentityMismatch", `registered executable is not a regular file: ${tool.path}`);
            }
            const cached = verified.get(tool.path);
            if (cached && cached.mtimeMs === stats.mtimeMs && cached.size === stats.size) {
                if (cached.digest !== tool.sha256) {
                    throw new HelperError("ExecutorIdentityMismatch", `registered executable digest mismatch: ${tool.path}`);
                }
                return;
            }
            const digest = hashFile(tool.path);
            verified.set(tool.path, { mtimeMs: stats.mtimeMs, size: stats.size, digest });
            if (digest !== tool.sha256) {
                throw new HelperError("ExecutorIdentityMismatch", `registered executable digest mismatch: ${tool.path}`);
            }
        },
    };
}

/** Convenience for the helper entry point: read, validate and wrap a manifest. */
export function loadExecutorCapabilities(manifestPath: string): {
    manifest: ExecutorManifest;
    registry: ExecutorCapabilityRegistry;
} {
    const manifest = readExecutorManifest(manifestPath);
    return { manifest, registry: createExecutorCapabilityRegistry(manifest) };
}
