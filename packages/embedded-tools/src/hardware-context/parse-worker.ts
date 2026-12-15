// Host supplies all filesystem authority. The standalone sidecar accepts single-file input only.
// In-process project requests identify a published manifest. They cannot select files or stores.

import { closeSync, fstatSync, openSync, readSync } from "node:fs";
import { isAbsolute, resolve } from "node:path";
import { pathToFileURL } from "node:url";
import { validateContract } from "../../../contracts/src/index.ts";
import { buildHardwareContext, HardwareContextError } from "./context.ts";
import type { HardwareContext } from "./context.ts";
import { FileHardwareSourceStore } from "./source-store.ts";
import { registerSchematicProject, type SchematicAuthority } from "./project-schematic.ts";
import { hardwareSourceVisible, HardwareSourceError } from "./sources.ts";
import type { HardwareSourcePrincipal, HardwareSourceScope, HardwareSourceSnapshot } from "./sources.ts";

export type ParseWorkerErrorCode =
    | "WorkerRequestInvalid"
    | "WorkerRequestTooLarge"
    | "WorkerRequestUnreadable"
    | "WorkerCrashed"
    | "ContextInvalid"
    | "ContextMismatch"
    | "SourceInvalid"
    | "SourceConflict"
    | "SourceNotFound"
    | "SourceScopeDenied";

/** Identity and scope selected by the authenticated Host call path, never by JSON input. */
export interface ParseWorkerAuthority {
    principal: HardwareSourcePrincipal;
    sourceScope: HardwareSourceScope;
    /** Host-selected store root; if present, the verified source is registered there. */
    sourceStoreDirectory?: string;
    schematic?: SchematicAuthority;
}

export type ParseWorkerResult =
    | { ok: true; context: HardwareContext; registered?: true }
    | { ok: false; code: ParseWorkerErrorCode; message: string };

/** Base64 transport guard: the kicad parser itself bounds decoded text at 4 MiB. */
export const maxParseWorkerBase64Chars = 8 * 1024 * 1024;
const maxRequestBytes = 16 * 1024 * 1024;

function fail(code: ParseWorkerErrorCode, message: string): ParseWorkerResult {
    return { ok: false, code, message: message.slice(0, 512) };
}

function sameScope(left: HardwareSourceScope, right: HardwareSourceScope): boolean {
    if (left.kind !== right.kind) return false;
    return left.kind === "public" ||
        (right.kind === "root-local" && left.rootId === right.rootId &&
            left.principalIdentity === right.principalIdentity);
}

function authorizedScope(scope: HardwareSourceScope, authority: ParseWorkerAuthority | undefined): boolean {
    if (authority === undefined || !sameScope(scope, authority.sourceScope)) return false;
    if (scope.kind === "public") return true;
    const principal = authority.principal;
    return typeof principal?.rootId === "string" && typeof principal.principalIdentity === "string" &&
        hardwareSourceVisible(scope, principal);
}

function objectOf(value: unknown, label: string): Record<string, unknown> {
    if (value === null || typeof value !== "object" || Array.isArray(value)) {
        throw new HardwareContextError("ContextInvalid", `${label} must be an object`);
    }
    return value as Record<string, unknown>;
}

/** Validate exactly the projection buildHardwareContext consumes, with the public contract. */
function snapshotOf(value: unknown): HardwareSourceSnapshot {
    const source = objectOf(value, "source");
    if (source.status !== "active") {
        throw new HardwareContextError("ContextInvalid", `source ${String(source.sourceId)} is not active`);
    }
    const projection = validateContract("HardwareContextSource", {
        sourceId: source.sourceId,
        contentDigest: source.contentDigest,
        format: source.format,
        parserVersion: source.parserVersion,
        project: source.project,
        target: source.target,
        boardRevision: source.boardRevision,
        scope: source.scope,
    }) as Omit<HardwareSourceSnapshot, "status" | "registeredAt">;
    if (typeof source.registeredAt !== "string" || source.registeredAt.length === 0) {
        throw new HardwareContextError("ContextInvalid", "registeredAt is required for an active source");
    }
    return { ...projection, status: "active", registeredAt: source.registeredAt } as HardwareSourceSnapshot;
}

/** Parse one registered source revision. Never throws for any request value. */
export function runParseWorker(request: unknown, authority?: ParseWorkerAuthority): ParseWorkerResult {
    try {
        if (request === null || typeof request !== "object" || Array.isArray(request)) {
            return fail("WorkerRequestInvalid", "worker request must be an object");
        }
        const input = request as Record<string, unknown>;
        if ("sourceManifestRef" in input) {
            if (Object.keys(input).some(key => key !== "sourceManifestRef")) {
                return fail("WorkerRequestInvalid", "Project requests accept only the manifest reference");
            }
            if (!authority?.schematic || authority.sourceScope.kind !== "root-local" || !authorizedScope(authority.sourceScope, authority)) {
                return fail("SourceScopeDenied", "Project authority is required");
            }
            try {
                const ref = validateContract("ImmutableReference", input.sourceManifestRef);
                const context = registerSchematicProject(authority.schematic, authority.principal, ref);
                return { ok: true, context, registered: true };
            } catch {
                return fail("ContextMismatch", "Project manifest or schematic is unavailable or stale");
            }
        }
        // Snapshot once: a getter must not be able to change the checked value.
        const contentBase64 = input.contentBase64;
        if (typeof contentBase64 !== "string") {
            return fail("WorkerRequestInvalid", "contentBase64 is required");
        }
        if (contentBase64.length > maxParseWorkerBase64Chars) {
            return fail("WorkerRequestTooLarge", `content exceeds ${maxParseWorkerBase64Chars} base64 characters`);
        }
        const revision = input.revision;
        if (!Number.isSafeInteger(revision)) {
            return fail("WorkerRequestInvalid", "revision must be a safe integer");
        }
        const fileName = input.fileName;
        if (typeof fileName !== "string" || fileName.length === 0) {
            return fail("WorkerRequestInvalid", "fileName is required");
        }
        const source = snapshotOf(input.source);
        if ((source.scope.kind === "root-local" || authority !== undefined) &&
            !authorizedScope(source.scope, authority)) {
            return fail("SourceScopeDenied", "source scope does not match the authenticated caller authority");
        }
        if (input.sourceStoreDirectory !== undefined) {
            return fail("WorkerRequestInvalid", "sourceStoreDirectory must come from authenticated Host authority");
        }
        let store: FileHardwareSourceStore | undefined;
        if (authority?.sourceStoreDirectory !== undefined) {
            if (typeof authority.sourceStoreDirectory !== "string" || !isAbsolute(authority.sourceStoreDirectory)) {
                return fail("WorkerRequestInvalid", "Host sourceStoreDirectory must be an absolute path");
            }
            store = new FileHardwareSourceStore(authority.sourceStoreDirectory);
        }
        const content = Buffer.from(contentBase64, "base64");
        // Verify the source identity and bytes before any durable registration, so a
        // mismatched or unparsable request can never pin a wrong record in the store.
        const context = buildHardwareContext({
            source, revision: revision as number, fileName, content,
        });
        if (store !== undefined) {
            const durable = store.register({
                sourceId: source.sourceId,
                contentDigest: source.contentDigest,
                format: source.format,
                parserVersion: source.parserVersion,
                project: source.project,
                target: source.target,
                boardRevision: source.boardRevision,
                scope: source.scope,
            }, source.registeredAt);
            // The returned record is the durable identity (for an idempotent replay it
            // keeps the original registeredAt); the context projection must match it.
            if (durable.sourceId !== source.sourceId || durable.contentDigest !== source.contentDigest ||
                durable.format !== source.format || durable.parserVersion !== source.parserVersion ||
                durable.project !== source.project || durable.target !== source.target ||
                durable.boardRevision !== source.boardRevision ||
                JSON.stringify(durable.scope) !== JSON.stringify(source.scope)) {
                throw new HardwareSourceError("SourceConflict", "the durable source record differs from the request");
            }
            return { ok: true, context, registered: true as const };
        }
        return { ok: true, context };
    } catch (error) {
        if (error instanceof HardwareSourceError) return fail(error.code, error.message);
        if (error instanceof HardwareContextError) return fail(error.code, error.message);
        const message = error instanceof Error ? error.message : "the parse worker failed";
        return fail("WorkerCrashed", message);
    }
}

/** CLI entry for the controlled sidecar: read one request file, print one JSON result. */
function main(argv: readonly string[]): number {
    const requestPath = argv[2];
    if (typeof requestPath !== "string" || requestPath.length === 0) {
        process.stdout.write(JSON.stringify(fail("WorkerRequestUnreadable", "request file path is required")) + "\n");
        return 2;
    }
    let raw: Buffer;
    try {
        const handle = openSync(resolve(requestPath), "r");
        try {
            const size = fstatSync(handle).size;
            if (size > maxRequestBytes) {
                process.stdout.write(JSON.stringify(fail("WorkerRequestTooLarge",
                    `request exceeds ${maxRequestBytes} bytes`)) + "\n");
                return 2;
            }
            raw = Buffer.alloc(size);
            let offset = 0;
            while (offset < size) {
                const count = readSync(handle, raw, offset, size - offset, offset);
                if (count === 0) break;
                offset += count;
            }
            raw = raw.subarray(0, offset);
        } finally {
            closeSync(handle);
        }
    } catch {
        process.stdout.write(JSON.stringify(fail("WorkerRequestUnreadable", "request file cannot be read")) + "\n");
        return 2;
    }
    let request: unknown;
    try {
        request = JSON.parse(raw.toString("utf8"));
    } catch {
        process.stdout.write(JSON.stringify(fail("WorkerRequestInvalid", "request is not valid JSON")) + "\n");
        return 2;
    }
    const result = runParseWorker(request);
    process.stdout.write(JSON.stringify(result) + "\n");
    return 0;
}

if (process.argv[1] && pathToFileURL(resolve(process.argv[1])).href === import.meta.url) {
    process.exitCode = main(process.argv);
}
