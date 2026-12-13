// E17 edge review assertions: CAS-guarded decisions for one net edge at one
// topology revision. Assertions are append-only; the current state is derived
// from the latest revision, and source revocation or a reviewer outside the
// source scope makes the edge unavailable. This does not imply that any other
// edge was reviewed.

import {
    hardwareSourceVisible,
    type HardwareSourcePrincipal,
    type HardwareSourceSnapshot,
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
    /** Missing only on preserved assertions migrated from SQLite schema v1. */
    contextDigest?: string;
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
    contextDigest: string;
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

function requireContextDigest(value: unknown): string {
    if (typeof value !== "string" || !/^[0-9a-f]{64}$/u.test(value)) {
        throw new ReviewError("ReviewInvalid", "contextDigest must be a lowercase SHA-256 digest");
    }
    return value;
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

/**
 * Minimal source view a review store needs to enforce scope and revocation.
 * Durable stores provide `refresh` so a decision never trusts a snapshot that
 * another process has revoked since this instance loaded.
 */
export interface HardwareSourceLookup {
    get(sourceId: string): HardwareSourceSnapshot | undefined;
    readCurrent?(sourceId: string): HardwareSourceSnapshot | undefined;
    refresh?(sourceId: string): HardwareSourceSnapshot | undefined;
    /** Run `action` while this source's cross-instance lock is held. */
    withSourceLock?<T>(sourceId: string, action: (source: HardwareSourceSnapshot | undefined) => T): T;
}

/** Read side shared by the in-memory and durable review stores. */
export interface EdgeReviewReader {
    current(sourceId: string, edgeObjectId: string, reviewer: HardwareSourcePrincipal): EdgeReviewAssertion | undefined;
    history(sourceId: string, edgeObjectId: string, reviewer: HardwareSourcePrincipal): EdgeReviewAssertion[];
}

/** Visibility for reads: refresh durable stores without creating a write lock. */
export function assertReadableReviewSource(
    sources: HardwareSourceLookup,
    sourceId: string,
    reviewer: HardwareSourcePrincipal,
): void {
    const id = requireText(sourceId, "sourceId");
    const source = sources.readCurrent === undefined ? sources.get(id) : sources.readCurrent(id);
    if (!source || source.status !== "active" || !hardwareSourceVisible(source.scope, reviewer)) {
        throw new ReviewError("ReviewSourceUnavailable", `source ${sourceId} is not available to this reviewer`);
    }
}

/** Fail closed before any assertion is written for this source. */
export function assertReviewSource(
    sources: HardwareSourceLookup,
    sourceId: string,
    reviewer: HardwareSourcePrincipal,
): void {
    const id = requireText(sourceId, "sourceId");
    const source = sources.refresh === undefined ? sources.get(id) : sources.refresh(id);
    if (!source || source.status !== "active" || !hardwareSourceVisible(source.scope, reviewer)) {
        throw new ReviewError("ReviewSourceUnavailable", `source ${sourceId} is not available to this reviewer`);
    }
}

/**
 * Validate one decision against the current history and build the next
 * assertion. Storage stays with the caller so every backend applies the same
 * CAS, reason and authority rules.
 */
export function prepareReviewDecision(
    sources: HardwareSourceLookup,
    historyOf: (sourceId: string, edgeObjectId: string) => readonly EdgeReviewAssertion[],
    input: ReviewDecisionInput,
    authorityEpoch: number,
    sourceAccess?: () => HardwareSourceSnapshot | undefined,
): EdgeReviewAssertion {
    if (typeof input !== "object" || input === null) {
        throw new ReviewError("ReviewInvalid", "decision must be an object");
    }
    const sourceId = requireText(input.sourceId, "sourceId");
    const edgeObjectId = requireText(input.edgeObjectId, "edgeObjectId");
    const expected = requireRevision(input.expectedAssertionRevision, 0, "expectedAssertionRevision");
    const contextRevision = requireRevision(input.contextRevision, 1, "contextRevision");
    const contextDigest = requireContextDigest(input.contextDigest);
    if (input.state !== "confirmed" && input.state !== "rejected") {
        throw new ReviewError("ReviewInvalid", "state must be confirmed or rejected");
    }
    const reviewer = requirePrincipal(input.reviewer);
    if (requireRevision(input.authorityEpoch, 1, "authorityEpoch") !== authorityEpoch) {
        throw new ReviewError("ReviewAuthorityMismatch", "decision used a stale authority epoch");
    }
    const decidedAt = requireText(input.decidedAt, "decidedAt");
    const reason = input.reason === undefined ? undefined : requireText(input.reason, "reason", MAX_REASON);
    const source = sourceAccess === undefined ? (sources.refresh ?? sources.get).call(sources, sourceId) : sourceAccess();
    if (!source || source.status !== "active" || !hardwareSourceVisible(source.scope, reviewer)) {
        throw new ReviewError("ReviewSourceUnavailable", `source ${sourceId} is not available to this reviewer`);
    }

    const history = historyOf(sourceId, edgeObjectId);
    const previous = history.at(-1);
    const current = previous?.assertionRevision ?? 0;
    if (expected !== current) {
        throw new ReviewError("ReviewConflict", `expected assertion revision ${expected}, current ${current}`);
    }
    if (previous !== undefined && previous.state !== input.state && reason === undefined) {
        throw new ReviewError("ReviewReasonRequired", "changing a review decision requires a reason");
    }
    return {
        sourceId,
        edgeObjectId,
        contextRevision,
        contextDigest,
        assertionRevision: current + 1,
        state: input.state,
        reviewer,
        authorityEpoch,
        decidedAt,
        ...(reason === undefined ? {} : { reason }),
        ...(previous === undefined ? {} : { supersedes: previous.assertionRevision }),
    };
}

/** Validate one withdrawal and build the next assertion (reason is mandatory). */
export function prepareReviewWithdrawal(
    sources: HardwareSourceLookup,
    historyOf: (sourceId: string, edgeObjectId: string) => readonly EdgeReviewAssertion[],
    input: ReviewWithdrawalInput,
    authorityEpoch: number,
    sourceAccess?: () => HardwareSourceSnapshot | undefined,
): EdgeReviewAssertion {
    if (typeof input !== "object" || input === null) {
        throw new ReviewError("ReviewInvalid", "withdrawal must be an object");
    }
    const sourceId = requireText(input.sourceId, "sourceId");
    const edgeObjectId = requireText(input.edgeObjectId, "edgeObjectId");
    const expected = requireRevision(input.expectedAssertionRevision, 1, "expectedAssertionRevision");
    const reviewer = requirePrincipal(input.reviewer);
    if (requireRevision(input.authorityEpoch, 1, "authorityEpoch") !== authorityEpoch) {
        throw new ReviewError("ReviewAuthorityMismatch", "withdrawal used a stale authority epoch");
    }
    const decidedAt = requireText(input.decidedAt, "decidedAt");
    const reason = requireText(input.reason, "reason", MAX_REASON);
    const source = sourceAccess === undefined ? (sources.refresh ?? sources.get).call(sources, sourceId) : sourceAccess();
    if (!source || source.status !== "active" || !hardwareSourceVisible(source.scope, reviewer)) {
        throw new ReviewError("ReviewSourceUnavailable", `source ${sourceId} is not available to this reviewer`);
    }

    const history = historyOf(sourceId, edgeObjectId);
    const previous = history.at(-1);
    if (previous === undefined || previous.state === "withdrawn") {
        throw new ReviewError("ReviewConflict", "no active assertion to withdraw");
    }
    if (expected !== previous.assertionRevision) {
        throw new ReviewError("ReviewConflict", `expected assertion revision ${expected}, current ${previous.assertionRevision}`);
    }
    return {
        sourceId,
        edgeObjectId,
        contextRevision: previous.contextRevision,
        ...(previous.contextDigest === undefined ? {} : { contextDigest: previous.contextDigest }),
        assertionRevision: previous.assertionRevision + 1,
        state: "withdrawn",
        reviewer,
        authorityEpoch,
        decidedAt,
        reason,
        supersedes: previous.assertionRevision,
    };
}

export class EdgeReviewStore implements EdgeReviewReader {
    readonly #sources: HardwareSourceLookup;
    readonly #authorityEpoch: number;
    readonly #assertions = new Map<string, EdgeReviewAssertion[]>();

    constructor(sources: HardwareSourceLookup, authorityEpoch: number) {
        this.#sources = sources;
        this.#authorityEpoch = requireRevision(authorityEpoch, 1, "authorityEpoch");
    }

    #history(sourceId: string, edgeObjectId: string): EdgeReviewAssertion[] {
        return this.#assertions.get(key(sourceId, edgeObjectId)) ?? [];
    }

    decide(input: ReviewDecisionInput): EdgeReviewAssertion {
        const assertion = prepareReviewDecision(this.#sources, (sourceId, edgeObjectId) =>
            this.#history(sourceId, edgeObjectId), input, this.#authorityEpoch);
        const history = this.#history(assertion.sourceId, assertion.edgeObjectId);
        history.push(assertion);
        this.#assertions.set(key(assertion.sourceId, assertion.edgeObjectId), history);
        return copy(assertion);
    }

    withdraw(input: ReviewWithdrawalInput): EdgeReviewAssertion {
        const assertion = prepareReviewWithdrawal(this.#sources, (sourceId, edgeObjectId) =>
            this.#history(sourceId, edgeObjectId), input, this.#authorityEpoch);
        const history = this.#history(assertion.sourceId, assertion.edgeObjectId);
        history.push(assertion);
        return copy(assertion);
    }

    /** Latest non-withdrawn assertion, only while the source is active and visible. */
    current(sourceId: string, edgeObjectId: string, reviewer: HardwareSourcePrincipal): EdgeReviewAssertion | undefined {
        try {
            assertReadableReviewSource(this.#sources, sourceId, requirePrincipal(reviewer));
        } catch {
            return undefined;
        }
        const latest = this.#history(sourceId, edgeObjectId).at(-1);
        return latest === undefined || latest.state === "withdrawn" ? undefined : copy(latest);
    }

    /** Full assertion history, including withdrawals; empty when the reviewer cannot see the source. */
    history(sourceId: string, edgeObjectId: string, reviewer: HardwareSourcePrincipal): EdgeReviewAssertion[] {
        try {
            assertReadableReviewSource(this.#sources, sourceId, requirePrincipal(reviewer));
        } catch {
            return [];
        }
        return this.#history(sourceId, edgeObjectId).map(copy);
    }
}
