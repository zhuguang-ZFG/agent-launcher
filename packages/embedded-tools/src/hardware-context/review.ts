// E17 edge review assertions: CAS-guarded decisions for one net edge at one
// topology revision. Assertions are append-only; the current state is derived
// from the latest revision, and source revocation or a reviewer outside the
// source scope makes the edge unavailable. This does not imply that any other
// edge was reviewed.

import {
    hardwareSourceVisible,
    type HardwareSourcePrincipal,
    type HardwareSourceRegistry,
} from "./sources.ts";

export type EdgeReviewState = "confirmed" | "rejected" | "withdrawn";
export type ReviewErrorCode = "ReviewInvalid" | "ReviewConflict" | "ReviewAuthorityMismatch" | "ReviewSourceUnavailable"
    | "ReviewReasonRequired";

export class ReviewError extends Error {
    readonly code: ReviewErrorCode;

    constructor(code: ReviewErrorCode, message: string) {
        super(message);
        this.name = "ReviewError";
        this.code = code;
    }
}

export interface EdgeReviewAssertion {
    sourceId: string;
    edgeObjectId: string;
    contextRevision: number;
    assertionRevision: number;
    state: EdgeReviewState;
    reviewer: HardwareSourcePrincipal;
    authorityEpoch: number;
    decidedAt: string;
    reason?: string;
    supersedes?: number;
}

export interface ReviewDecisionInput {
    sourceId: string;
    edgeObjectId: string;
    /** 0 means no prior assertion; otherwise the latest assertion revision. */
    expectedAssertionRevision: number;
    contextRevision: number;
    state: "confirmed" | "rejected";
    reviewer: HardwareSourcePrincipal;
    authorityEpoch: number;
    decidedAt: string;
    reason?: string;
}

export interface ReviewWithdrawalInput {
    sourceId: string;
    edgeObjectId: string;
    expectedAssertionRevision: number;
    reviewer: HardwareSourcePrincipal;
    authorityEpoch: number;
    decidedAt: string;
    reason: string;
}

const MAX_ID = 512;
const MAX_REASON = 1024;

function requireText(value: unknown, field: string, max = MAX_ID): string {
    if (typeof value !== "string" || value.trim() === "" || value.length > max) {
        throw new ReviewError("ReviewInvalid", `${field} must be a non-empty string of at most ${max} characters`);
    }
    return value;
}

function requireRevision(value: unknown, minimum: number, field: string): number {
    if (!Number.isSafeInteger(value) || (value as number) < minimum) {
        throw new ReviewError("ReviewInvalid", `${field} must be an integer >= ${minimum}`);
    }
    return value as number;
}

function requirePrincipal(value: HardwareSourcePrincipal): HardwareSourcePrincipal {
    return {
        rootId: requireText(value?.rootId, "reviewer.rootId"),
        principalIdentity: requireText(value?.principalIdentity, "reviewer.principalIdentity"),
    };
}

function copy(assertion: EdgeReviewAssertion): EdgeReviewAssertion {
    return { ...assertion, reviewer: { ...assertion.reviewer } };
}

function key(sourceId: string, edgeObjectId: string): string {
    // JSON array encoding keeps the pair unambiguous even when ids contain NUL.
    return JSON.stringify([sourceId, edgeObjectId]);
}

export class EdgeReviewStore {
    readonly #sources: HardwareSourceRegistry;
    readonly #authorityEpoch: number;
    readonly #assertions = new Map<string, EdgeReviewAssertion[]>();

    constructor(sources: HardwareSourceRegistry, authorityEpoch: number) {
        this.#sources = sources;
        this.#authorityEpoch = requireRevision(authorityEpoch, 1, "authorityEpoch");
    }

    #source(sourceId: string, reviewer: HardwareSourcePrincipal) {
        const source = this.#sources.get(requireText(sourceId, "sourceId"));
        if (!source || source.status !== "active" || !hardwareSourceVisible(source.scope, reviewer)) {
            throw new ReviewError("ReviewSourceUnavailable", `source ${sourceId} is not available to this reviewer`);
        }
        return source;
    }

    #history(sourceId: string, edgeObjectId: string): EdgeReviewAssertion[] {
        return this.#assertions.get(key(sourceId, edgeObjectId)) ?? [];
    }

    decide(input: ReviewDecisionInput): EdgeReviewAssertion {
        if (typeof input !== "object" || input === null) {
            throw new ReviewError("ReviewInvalid", "decision must be an object");
        }
        const sourceId = requireText(input.sourceId, "sourceId");
        const edgeObjectId = requireText(input.edgeObjectId, "edgeObjectId");
        const expected = requireRevision(input.expectedAssertionRevision, 0, "expectedAssertionRevision");
        const contextRevision = requireRevision(input.contextRevision, 1, "contextRevision");
        if (input.state !== "confirmed" && input.state !== "rejected") {
            throw new ReviewError("ReviewInvalid", "state must be confirmed or rejected");
        }
        const reviewer = requirePrincipal(input.reviewer);
        if (requireRevision(input.authorityEpoch, 1, "authorityEpoch") !== this.#authorityEpoch) {
            throw new ReviewError("ReviewAuthorityMismatch", "decision used a stale authority epoch");
        }
        const decidedAt = requireText(input.decidedAt, "decidedAt");
        const reason = input.reason === undefined ? undefined : requireText(input.reason, "reason", MAX_REASON);
        this.#source(sourceId, reviewer);

        const history = this.#history(sourceId, edgeObjectId);
        const previous = history.at(-1);
        const current = previous?.assertionRevision ?? 0;
        if (expected !== current) {
            throw new ReviewError("ReviewConflict", `expected assertion revision ${expected}, current ${current}`);
        }
        if (previous !== undefined && previous.state !== input.state && reason === undefined) {
            throw new ReviewError("ReviewReasonRequired", "changing a review decision requires a reason");
        }
        const assertion: EdgeReviewAssertion = {
            sourceId,
            edgeObjectId,
            contextRevision,
            assertionRevision: current + 1,
            state: input.state,
            reviewer,
            authorityEpoch: this.#authorityEpoch,
            decidedAt,
            ...(reason === undefined ? {} : { reason }),
            ...(previous === undefined ? {} : { supersedes: previous.assertionRevision }),
        };
        history.push(assertion);
        this.#assertions.set(key(sourceId, edgeObjectId), history);
        return copy(assertion);
    }

    withdraw(input: ReviewWithdrawalInput): EdgeReviewAssertion {
        if (typeof input !== "object" || input === null) {
            throw new ReviewError("ReviewInvalid", "withdrawal must be an object");
        }
        const sourceId = requireText(input.sourceId, "sourceId");
        const edgeObjectId = requireText(input.edgeObjectId, "edgeObjectId");
        const expected = requireRevision(input.expectedAssertionRevision, 1, "expectedAssertionRevision");
        const reviewer = requirePrincipal(input.reviewer);
        if (requireRevision(input.authorityEpoch, 1, "authorityEpoch") !== this.#authorityEpoch) {
            throw new ReviewError("ReviewAuthorityMismatch", "withdrawal used a stale authority epoch");
        }
        const decidedAt = requireText(input.decidedAt, "decidedAt");
        const reason = requireText(input.reason, "reason", MAX_REASON);
        this.#source(sourceId, reviewer);

        const history = this.#history(sourceId, edgeObjectId);
        const previous = history.at(-1);
        if (previous === undefined || previous.state === "withdrawn") {
            throw new ReviewError("ReviewConflict", "no active assertion to withdraw");
        }
        if (expected !== previous.assertionRevision) {
            throw new ReviewError("ReviewConflict", `expected assertion revision ${expected}, current ${previous.assertionRevision}`);
        }
        const assertion: EdgeReviewAssertion = {
            sourceId,
            edgeObjectId,
            contextRevision: previous.contextRevision,
            assertionRevision: previous.assertionRevision + 1,
            state: "withdrawn",
            reviewer,
            authorityEpoch: this.#authorityEpoch,
            decidedAt,
            reason,
            supersedes: previous.assertionRevision,
        };
        history.push(assertion);
        return copy(assertion);
    }

    /** Latest non-withdrawn assertion, only while the source is active and visible. */
    current(sourceId: string, edgeObjectId: string, reviewer: HardwareSourcePrincipal): EdgeReviewAssertion | undefined {
        let principal: HardwareSourcePrincipal;
        try {
            principal = requirePrincipal(reviewer);
            this.#source(sourceId, principal);
        } catch {
            return undefined;
        }
        const latest = this.#history(sourceId, edgeObjectId).at(-1);
        return latest === undefined || latest.state === "withdrawn" ? undefined : copy(latest);
    }

    /** Full assertion history, including withdrawals; empty when the reviewer cannot see the source. */
    history(sourceId: string, edgeObjectId: string, reviewer: HardwareSourcePrincipal): EdgeReviewAssertion[] {
        try {
            this.#source(sourceId, requirePrincipal(reviewer));
        } catch {
            return [];
        }
        return this.#history(sourceId, edgeObjectId).map(copy);
    }
}
