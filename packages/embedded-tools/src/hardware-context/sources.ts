// E17 source records: fixed input identity for one parsed hardware artifact.
// This is a package-local thin slice; it does not persist, sign or publish
// anything. Scope and revocation are recorded here so a later HardwareContext
// projection can filter by current authority instead of trusting the parser.

export type HardwareSourceFormat = "kicad-netlist" | "kicad-schematic";

export type HardwareSourceScope =
    | { kind: "public" }
    | { kind: "root-local"; rootId: string; principalIdentity: string };

export interface HardwareSourceInput {
    sourceId: string;
    contentDigest: string;
    format: HardwareSourceFormat;
    parserVersion: string;
    project: string;
    target: string;
    boardRevision: string;
    scope: HardwareSourceScope;
}

export interface HardwareSourceRecord extends HardwareSourceInput {
    registeredAt: string;
}

export interface HardwareSourcePrincipal {
    rootId: string;
    principalIdentity: string;
}

/** Public sources are visible to every principal; root-local requires both ids. */
export function hardwareSourceVisible(scope: HardwareSourceScope, principal: HardwareSourcePrincipal): boolean {
    if (scope.kind === "public") return true;
    return scope.rootId === principal.rootId && scope.principalIdentity === principal.principalIdentity;
}

export type HardwareSourceStatus = "active" | "revoked";

export interface HardwareSourceSnapshot extends HardwareSourceRecord {
    status: HardwareSourceStatus;
    revokedAt?: string;
    revokeReason?: string;
}

export type HardwareSourceErrorCode = "SourceInvalid" | "SourceConflict" | "SourceNotFound";

export class HardwareSourceError extends Error {
    readonly code: HardwareSourceErrorCode;

    constructor(code: HardwareSourceErrorCode, message: string) {
        super(message);
        this.name = "HardwareSourceError";
        this.code = code;
    }
}

const MAX_ID = 256;
const MAX_TEXT = 512;
const SHA256 = /^[0-9a-f]{64}$/u;

function requireText(value: unknown, field: string, max = MAX_TEXT): string {
    if (typeof value !== "string" || value.trim() === "" || value.length > max) {
        throw new HardwareSourceError("SourceInvalid", `${field} must be a non-empty string of at most ${max} characters`);
    }
    return value;
}

function requireScope(value: unknown): HardwareSourceScope {
    if (typeof value !== "object" || value === null) {
        throw new HardwareSourceError("SourceInvalid", "scope must be an object");
    }
    const scope = value as Record<string, unknown>;
    if (scope.kind === "public") {
        if (Object.keys(scope).length !== 1) {
            throw new HardwareSourceError("SourceInvalid", "public scope has no extra fields");
        }
        return { kind: "public" };
    }
    if (scope.kind === "root-local") {
        return {
            kind: "root-local",
            rootId: requireText(scope.rootId, "scope.rootId", MAX_ID),
            principalIdentity: requireText(scope.principalIdentity, "scope.principalIdentity", MAX_ID),
        };
    }
    throw new HardwareSourceError("SourceInvalid", "scope.kind must be public or root-local");
}

function validate(input: HardwareSourceInput): HardwareSourceInput {
    if (typeof input !== "object" || input === null) {
        throw new HardwareSourceError("SourceInvalid", "source record must be an object");
    }
    if (input.format !== "kicad-netlist" && input.format !== "kicad-schematic") {
        throw new HardwareSourceError("SourceInvalid", `unsupported source format ${String(input.format)}`);
    }
    if (typeof input.contentDigest !== "string" || !SHA256.test(input.contentDigest)) {
        throw new HardwareSourceError("SourceInvalid", "contentDigest must be a lowercase sha256");
    }
    return {
        sourceId: requireText(input.sourceId, "sourceId", MAX_ID),
        contentDigest: input.contentDigest,
        format: input.format,
        parserVersion: requireText(input.parserVersion, "parserVersion", MAX_ID),
        project: requireText(input.project, "project"),
        target: requireText(input.target, "target"),
        boardRevision: requireText(input.boardRevision, "boardRevision"),
        scope: requireScope(input.scope),
    };
}

function copy(record: HardwareSourceSnapshot): HardwareSourceSnapshot {
    return { ...record, scope: { ...record.scope } };
}

function sameRegistration(left: HardwareSourceInput, right: HardwareSourceInput): boolean {
    return left.sourceId === right.sourceId &&
        left.contentDigest === right.contentDigest &&
        left.format === right.format &&
        left.parserVersion === right.parserVersion &&
        left.project === right.project &&
        left.target === right.target &&
        left.boardRevision === right.boardRevision &&
        JSON.stringify(left.scope) === JSON.stringify(right.scope);
}

/**
 * In-memory source registry. Registration is idempotent only for the exact
 * same input; a revoked source stays revoked and cannot be silently
 * reactivated by a later registration with the same id.
 */
export class HardwareSourceRegistry {
    readonly #sources = new Map<string, HardwareSourceSnapshot>();

    register(input: HardwareSourceInput, registeredAt: string): HardwareSourceSnapshot {
        const record = validate(input);
        requireText(registeredAt, "registeredAt");
        const existing = this.#sources.get(record.sourceId);
        if (existing) {
            if (sameRegistration(existing, record) && existing.status === "active") return copy(existing);
            throw new HardwareSourceError("SourceConflict", `source ${record.sourceId} is already registered`);
        }
        const snapshot: HardwareSourceSnapshot = { ...record, registeredAt, status: "active" };
        this.#sources.set(record.sourceId, snapshot);
        return copy(snapshot);
    }

    revoke(sourceId: string, revokedAt: string, reason?: string): HardwareSourceSnapshot {
        requireText(sourceId, "sourceId", MAX_ID);
        requireText(revokedAt, "revokedAt");
        const existing = this.#sources.get(sourceId);
        if (!existing) throw new HardwareSourceError("SourceNotFound", `source ${sourceId} is not registered`);
        if (existing.status === "revoked") return copy(existing);
        const snapshot: HardwareSourceSnapshot = {
            ...existing,
            status: "revoked",
            revokedAt,
            ...(reason === undefined ? {} : { revokeReason: requireText(reason, "revokeReason") }),
        };
        this.#sources.set(sourceId, snapshot);
        return copy(snapshot);
    }

    get(sourceId: string): HardwareSourceSnapshot | undefined {
        const existing = this.#sources.get(sourceId);
        return existing === undefined ? undefined : copy(existing);
    }

    list(): HardwareSourceSnapshot[] {
        return [...this.#sources.values()]
            .sort((left, right) => left.sourceId < right.sourceId ? -1 : left.sourceId > right.sourceId ? 1 : 0)
            .map(copy);
    }
}
