// E17 downstream gate: a parsed context may be consumed only when every edge
// is confirmed by its source revision and has a current confirmed review
// assertion at that same context revision and digest. A receipt is returned so callers
// can bind the exact context digest they admitted.

import { hardwareContextDigestMatches, type HardwareContext } from "./context.ts";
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
): ReviewedHardwareContext {
    if (typeof context !== "object" || context === null) invalid("context must be an object");
    if (context.schemaVersion !== 1) invalid("unsupported context schema");
    if (!hardwareContextDigestMatches(context)) invalid("context digest does not match its contents");
    if (context.target !== context.source.target || context.boardRevision !== context.source.boardRevision) {
        invalid("context target or board revision does not match its source");
    }
    if (context.status !== "parsed") {
        throw new HardwareGateError("ContextIncomplete", `context status is ${context.status}`);
    }
    requireSource(context.components, context.source.sourceId);
    requireSource(context.nets, context.source.sourceId);
    requireSource(context.edges, context.source.sourceId);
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
    return {
        contextDigest: context.digest,
        sourceId: context.source.sourceId,
        target: context.target,
        boardRevision: context.boardRevision,
        revision: context.revision,
        reviewedEdges: seen.size,
    };
}
