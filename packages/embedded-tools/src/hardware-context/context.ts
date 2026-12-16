// E17 HardwareContext thin slice: verify one source's bytes against its
// registered digest, parse them, and project a bounded, source-addressed
// context. This does not merge revisions, run ERC, infer electrical semantics
// or claim reviewed topology.

import { createHash } from "node:crypto";
import { canonicalize } from "../../../contracts/src/index.ts";
import { KICAD_NETLIST_CAPABILITY, parseKicadNetlist } from "./parsers/kicad.ts";
import type { KicadComponent, KicadDiagnostic, KicadNet, KicadPinEdge } from "./parsers/kicad.ts";
import { KICAD_SCHEMATIC_CAPABILITY, parseKicadSchematic } from "./parsers/kicad-schematic.ts";
import type { KicadSchematicComponent, KicadSchematicNet, KicadSchematicPin,
    KicadSchematicPinEdge } from "./parsers/kicad-schematic.ts";
import type { HardwareSourceFormat, HardwareSourceScope, HardwareSourceSnapshot } from "./sources.ts";
import type { HardwareSchematicChildSheetFact } from "../../../contracts/src/hardware-context.ts";

export type HardwareContextStatus = "parsed" | "failed";

export interface HardwareContextSource {
    sourceId: string;
    contentDigest: string;
    format: HardwareSourceFormat;
    parserVersion: string;
    project: string;
    target: string;
    boardRevision: string;
    scope: HardwareSourceScope;
}

export interface HardwareContext {
    schematicProject?: import("../../../contracts/src/hardware-context.ts").SchematicProject;
    schemaVersion: 1;
    target: string;
    boardRevision: string;
    revision: number;
    status: HardwareContextStatus;
    digest: string;
    source: HardwareContextSource;
    components: Array<(KicadComponent | KicadSchematicComponent) & { sourceId: string }>;
    nets: Array<(KicadNet | KicadSchematicNet) & { sourceId: string }>;
    edges: Array<(KicadPinEdge | KicadSchematicPinEdge) & { sourceId: string }>;
    pins?: Array<KicadSchematicPin & { sourceId: string }>;
    childSheets?: HardwareSchematicChildSheetFact[];
    diagnostics: Array<KicadDiagnostic & { sourceId: string }>;
}

export type HardwareContextErrorCode = "ContextInvalid" | "ContextMismatch";

export class HardwareContextError extends Error {
    readonly code: HardwareContextErrorCode;

    constructor(code: HardwareContextErrorCode, message: string) {
        super(message);
        this.name = "HardwareContextError";
        this.code = code;
    }
}

export interface BuildHardwareContextInput {
    source: HardwareSourceSnapshot;
    /** Exact artifact bytes; the builder verifies them against source.contentDigest. */
    content: Uint8Array;
    fileName: string;
    revision: number;
}

const SHA256 = /^[0-9a-f]{64}$/u;
const MAX_FILE_NAME = 1024;

function requireSha256(value: unknown, subject: string): string {
    if (typeof value !== "string" || !SHA256.test(value)) {
        throw new HardwareContextError("ContextInvalid", `${subject} must be a lowercase sha256`);
    }
    return value;
}

function requireFileName(value: unknown): string {
    if (typeof value !== "string" || value.trim() === "" || value.length > MAX_FILE_NAME) {
        throw new HardwareContextError("ContextInvalid", "fileName must be a non-empty bounded string");
    }
    return value;
}

function sourceProjection(source: HardwareSourceSnapshot): HardwareContextSource {
    if (source.status !== "active") {
        throw new HardwareContextError("ContextInvalid", `source ${source.sourceId} is ${source.status}`);
    }
    return {
        sourceId: source.sourceId,
        contentDigest: source.contentDigest,
        format: source.format,
        parserVersion: source.parserVersion,
        project: source.project,
        target: source.target,
        boardRevision: source.boardRevision,
        scope: { ...source.scope },
    };
}

/**
 * Build a context for exactly one source revision. The content digest is
 * verified before parsing, so facts cannot be stamped with another source's
 * identity. A failed parse still produces a context (status "failed") so
 * diagnostics and partial facts are not discarded; callers must not treat
 * that context as usable topology.
 */
export function buildHardwareContext(input: BuildHardwareContextInput): HardwareContext {
    return inspectHardwareSource(input).context;
}

/** Keep parser display metadata outside the versioned HardwareContext contract. */
export function inspectHardwareSource(input: BuildHardwareContextInput) {
    if (!Number.isSafeInteger(input.revision) || input.revision < 1) {
        throw new HardwareContextError("ContextInvalid", "revision must be a positive safe integer");
    }
    if (!(input.content instanceof Uint8Array)) {
        throw new HardwareContextError("ContextInvalid", "content must be bytes");
    }
    const source = sourceProjection(input.source);
    const parserMatches = source.format === KICAD_NETLIST_CAPABILITY.format
        ? source.parserVersion === KICAD_NETLIST_CAPABILITY.parserVersion
        : source.format === KICAD_SCHEMATIC_CAPABILITY.format &&
            source.parserVersion === KICAD_SCHEMATIC_CAPABILITY.parserVersion;
    if (!parserMatches) {
        throw new HardwareContextError(
            "ContextMismatch",
            `source ${source.sourceId} requires unsupported parser ${source.format}/${source.parserVersion}`,
        );
    }
    const observed = requireSha256(createHash("sha256").update(input.content).digest("hex"), "content digest");
    if (observed !== source.contentDigest) {
        throw new HardwareContextError("ContextMismatch", `content does not match source ${source.sourceId}`);
    }
    const fileName = requireFileName(input.fileName);
    let text: string;
    try {
        text = new TextDecoder("utf-8", { fatal: true }).decode(input.content);
    } catch {
        throw new HardwareContextError("ContextInvalid", "content must be valid UTF-8");
    }
    const parsed = source.format === "kicad-netlist"
        ? parseKicadNetlist(text, fileName)
        : parseKicadSchematic(text, fileName, "/");
    const sourceId = source.sourceId;
    const body: Omit<HardwareContext, "digest"> = {
        schemaVersion: 1,
        target: source.target,
        boardRevision: source.boardRevision,
        revision: input.revision,
        status: parsed.ok ? "parsed" : "failed",
        source,
        components: parsed.components.map((component) => ({ ...component, source: { ...component.source }, sourceId })),
        nets: parsed.nets.map((net) => ({ ...net, source: { ...net.source }, sourceId })),
        edges: parsed.edges.map((edge) => ({ ...edge, source: { ...edge.source }, sourceId })),
        diagnostics: parsed.diagnostics.map((diagnostic) => ({ ...diagnostic, sourceId })),
        ...(source.format === "kicad-schematic" ? {
            pins: (parsed as ReturnType<typeof parseKicadSchematic>).pins.map((pin) => ({
                ...pin, source: { ...pin.source }, sourceId,
            })),
            childSheets: (parsed as ReturnType<typeof parseKicadSchematic>).childSheets.map((sheet) => ({
                ...sheet,
                source: { ...sheet.source },
                sourceId,
                pins: sheet.pins.map((pin) => ({ ...pin, source: { ...pin.source }, sourceId })),
            })),
        } : {}),
    };
    const digest = createHash("sha256").update(canonicalize(body), "utf8").digest("hex");
    return { context: { ...body, digest: requireSha256(digest, "context digest") },
        sheet: "sheet" in parsed ? parsed.sheet : undefined };
}

/** Recompute the digest over the context body; callers must reject a mismatch before accepting it. */
export function hardwareContextDigestMatches(context: HardwareContext): boolean {
    if (typeof context !== "object" || context === null) return false;
    const { digest, ...body } = context;
    return typeof digest === "string" && digest.length === 64 &&
        createHash("sha256").update(canonicalize(body), "utf8").digest("hex") === digest;
}
