// E17 downstream gate: a parsed context may be consumed only when every edge
// is confirmed by its source revision and has a current confirmed review
// assertion at that same context revision and digest. A receipt is returned so callers
// can bind the exact context digest they admitted.

import { hardwareContextDigestMatches, type HardwareContext } from "./context.ts";
import { assertCoverageClosed, CoverageError, projectEdgeIds, type HardwareCoverageManifest } from "./coverage.ts";
import { KICAD_SCHEMATIC_CAPABILITY } from "./parsers/kicad-schematic.ts";
import { compareProjectExport, projectIsCurrent, projectParserVersion, type SchematicAuthority } from "./project-schematic.ts";
import type { EdgeReviewReader } from "./review.ts";
import type { HardwareSourcePrincipal } from "./sources.ts";

export type HardwareGateErrorCode = "GateInvalid" | "ContextIncomplete" | "ReviewIncomplete";

export class HardwareGateError extends Error {
    readonly code: HardwareGateErrorCode;

    constructor(code: HardwareGateErrorCode, message: string) {
        super(message);
        this.name = "HardwareGateError";
        this.code = code;
    }
}

export interface ReviewedHardwareContext {
    contextDigest: string;
    sourceId: string;
    target: string;
    boardRevision: string;
    revision: number;
    reviewedEdges: number;
    netlistContextDigest?: string;
}

function invalid(message: string): never {
    throw new HardwareGateError("GateInvalid", message);
}

function requireSource(facts: ReadonlyArray<{ sourceId: string }>, sourceId: string): void {
    for (const fact of facts) {
        if (fact.sourceId !== sourceId) {
            throw new HardwareGateError("ContextIncomplete", "context fact belongs to another source");
        }
    }
}

function requireSchematicCoverage(context: HardwareContext, coverage?: HardwareCoverageManifest): void {
    function incomplete(message: string): never {
        throw new HardwareGateError("ContextIncomplete", message);
    }
    const expectedParser = context.schematicProject ? projectParserVersion : KICAD_SCHEMATIC_CAPABILITY.parserVersion;
    if (!coverage || context.source.parserVersion !== expectedParser) {
        return incomplete("schematic requires current parser and coverage");
    }
    if (context.diagnostics.some(d => ["unknown-schematic-object", "unsupported-wire-angle", "unmarked-interior-crossing"].includes(d.code))) {
        return incomplete("schematic contains unresolved topology");
    }
    try {
        assertCoverageClosed(coverage, context);
    } catch (error) {
        if (error instanceof CoverageError) return incomplete(error.message);
        throw error;
    }
    const components = new Map(context.components.map(component => [component.source.objectId, component]));
    const nets = new Map(context.nets.map(net => [net.code, net]));
    if (nets.size !== context.nets.length) incomplete("ambiguous net identity");
    const connected = new Map<string, NonNullable<HardwareContext["pins"]>[number]>();
    const numbers = new Map<string, Set<string>>();
    const libraries = new Map<string, string>();
    for (const pin of context.pins ?? []) {
        const libraryKey = context.schematicProject ? pin.source.file : "";
        const libraryDigest = libraries.get(libraryKey);
        const component = components.get(pin.componentObjectId);
        const mapping = pin.mapping;
        if (!component || component.ref !== pin.ref || !("unit" in component) || component.unit !== pin.unit ||
            component.source.file !== pin.source.file || component.source.sheetPath !== pin.source.sheetPath ||
            !mapping || mapping.version !== "kicad-embedded/1" || !/^[0-9a-f]{64}$/u.test(mapping.libraryDigest) ||
            !Number.isSafeInteger(mapping.line) || mapping.line < 1 || !pin.electricalType ||
            (mapping.unit !== 0 && mapping.unit !== pin.unit) || pin.connection === "unknown" ||
            (libraryDigest !== undefined && libraryDigest !== mapping.libraryDigest)) {
            return incomplete("schematic pin mapping is missing or inconsistent");
        }
        libraries.set(libraryKey, mapping.libraryDigest);
        const used = numbers.get(pin.componentObjectId) ?? new Set<string>();
        if (used.has(pin.number)) incomplete("duplicate pin number on symbol unit");
        used.add(pin.number);
        numbers.set(pin.componentObjectId, used);
        if (pin.connection === "connected") connected.set(pin.source.objectId, pin);
    }
    if (numbers.size !== components.size) incomplete("symbol missing pin mappings");
    for (const edge of context.edges) {
        const pin = "pinObjectId" in edge && connected.get(edge.pinObjectId);
        const net = nets.get(edge.netCode);
        if (!pin || !net || pin.ref !== edge.ref || pin.number !== edge.pin || pin.unit !== edge.unit ||
            net.name !== edge.netName || pin.source.file !== edge.source.file || pin.source.sheetPath !== edge.source.sheetPath ||
            net.source.file !== edge.source.file || net.source.sheetPath !== edge.source.sheetPath) {
            return incomplete("schematic edge does not match a unique connected pin and net");
        }
        connected.delete(pin.source.objectId);
    }
    if (connected.size) incomplete("connected schematic pin missing edge");
}

/**
 * Reject a context unless it parsed, has at least one confirmed edge, and each
 * unique edge has a current confirmed assertion for this exact revision.
 * Unknown/partial edges, stale assertions, rejected/withdrawn assertions and
 * reviewers outside the source scope all fail closed.
 */
export function assertContextReviewed(
    context: HardwareContext,
    reviews: EdgeReviewReader,
    reviewer: HardwareSourcePrincipal,
    coverage?: HardwareCoverageManifest,
    authority?: SchematicAuthority,
): ReviewedHardwareContext {
    if (typeof context !== "object" || context === null) invalid("context must be an object");
    if (context.schemaVersion !== 1) invalid("unsupported context schema");
    if (!hardwareContextDigestMatches(context)) invalid("context digest does not match its contents");
    if ((context.schematicProject || context.source.parserVersion === projectParserVersion) &&
        !projectIsCurrent(context, authority, reviewer)) invalid("project source is unavailable or stale");
    if (context.target !== context.source.target || context.boardRevision !== context.source.boardRevision) {
        invalid("context target or board revision does not match its source");
    }
    if (context.status !== "parsed") {
        throw new HardwareGateError("ContextIncomplete", `context status is ${context.status}`);
    }
    requireSource(context.components, context.source.sourceId);
    requireSource(context.nets, context.source.sourceId);
    requireSource(context.edges, context.source.sourceId);
    if (context.source.format === "kicad-schematic") requireSchematicCoverage(context, coverage);
    for (const sheet of context.childSheets ?? []) {
        if (sheet.sourceId !== context.source.sourceId || sheet.status !== "confirmed") {
            throw new HardwareGateError("ContextIncomplete", `child sheet ${sheet.uuid} is unresolved`);
        }
        for (const pin of sheet.pins) {
            if (pin.sourceId !== context.source.sourceId || pin.status !== "confirmed") {
                throw new HardwareGateError("ContextIncomplete", `child sheet port ${pin.uuid} is unresolved`);
            }
        }
    }
    if (context.edges.length === 0) {
        throw new HardwareGateError("ReviewIncomplete", "context has no edges to review");
    }
    const seen = new Set<string>();
    for (const edge of context.edges) {
        if (edge.status !== "confirmed") {
            throw new HardwareGateError("ContextIncomplete", `edge ${edge.source.objectId} is ${edge.status}`);
        }
        if (seen.has(edge.source.objectId)) {
            throw new HardwareGateError("ContextIncomplete", `edge ${edge.source.objectId} is duplicated`);
        }
        seen.add(edge.source.objectId);
    }
    for (const id of projectEdgeIds(context)) seen.add(id);
    for (const edgeObjectId of seen) {
        const assertion = reviews.current(context.source.sourceId, edgeObjectId, reviewer);
        if (!assertion || assertion.state !== "confirmed" || assertion.sourceId !== context.source.sourceId ||
            assertion.edgeObjectId !== edgeObjectId) {
            throw new HardwareGateError("ReviewIncomplete", `edge ${edgeObjectId} has no matching confirmed review`);
        }
        if (assertion.contextRevision !== context.revision || assertion.contextDigest !== context.digest) {
            throw new HardwareGateError("ReviewIncomplete", `edge ${edgeObjectId} review is stale or unbound`);
        }
    }
    let netlistContextDigest: string | undefined;
    if (context.schematicProject) {
        if (!authority) invalid("project authority unavailable");
        let comparison;
        try { comparison = compareProjectExport(authority, context, reviewer); }
        catch { return invalid("project or paired export changed during review"); }
        if (comparison && comparison.status !== "agree") {
            throw new HardwareGateError("ContextIncomplete", "paired export: " + comparison.status);
        }
        netlistContextDigest = comparison?.netlist.contextDigest;
    }
    return {
        contextDigest: context.digest,
        sourceId: context.source.sourceId,
        target: context.target,
        boardRevision: context.boardRevision,
        revision: context.revision,
        reviewedEdges: seen.size,
        ...(netlistContextDigest && { netlistContextDigest }),
    };
}
