// E17 shared review command: one structured request drives a durable edge
// review decision, withdrawal or read against the source library's own review
// database. The CLI and any future UI consume this same function; it never
// throws for a request value and never writes outside `storeDirectory`.

import { existsSync } from "node:fs";
import { isAbsolute, join } from "node:path";
import {
    ReviewError,
    type EdgeReviewAssertion,
} from "./review.ts";
import { FileEdgeReviewStore } from "./review-store.ts";
import { FileHardwareSourceStore } from "./source-store.ts";
import { HardwareSourceError } from "./sources.ts";

const MAX_MESSAGE = 512;
const REQUEST_KEYS = new Set([
    "storeDirectory", "authorityEpoch", "reviewer", "operation", "sourceId", "edgeObjectId",
    "expectedAssertionRevision", "contextRevision", "contextDigest", "state", "decidedAt", "reason",
]);
const REVIEWER_KEYS = new Set(["rootId", "principalIdentity"]);

export type ReviewCommandErrorCode =
    | "ReviewCommandInvalid"
    | "ReviewInvalid"
    | "ReviewConflict"
    | "ReviewAuthorityMismatch"
    | "ReviewSourceUnavailable"
    | "ReviewReasonRequired"
    | "SourceInvalid"
    | "SourceNotFound"
    | "SourceConflict";

export type ReviewCommandResult =
    | { ok: true; operation: "decide" | "withdraw"; assertion: EdgeReviewAssertion }
    | { ok: true; operation: "history"; assertions: EdgeReviewAssertion[] }
    | { ok: true; operation: "current"; assertion: EdgeReviewAssertion | null }
    | { ok: false; code: ReviewCommandErrorCode; message: string };

function fail(code: ReviewCommandErrorCode, message: string): ReviewCommandResult {
    return { ok: false, code, message: message.slice(0, MAX_MESSAGE) };
}

class CommandInvalid extends Error {}

function invalid(message: string): never {
    throw new CommandInvalid(message);
}

function objectOf(value: unknown, label: string): Record<string, unknown> {
    if (value === null || typeof value !== "object" || Array.isArray(value)) invalid(`${label} must be an object`);
    return value as Record<string, unknown>;
}

function exact(value: Record<string, unknown>, allowed: Set<string>, label: string): void {
    for (const key of Object.keys(value)) {
        if (!allowed.has(key)) invalid(`${label} contains an unknown field`);
    }
}

function requireText(value: unknown, label: string, max = 512): string {
    if (typeof value !== "string" || value.trim() === "" || value.length > max) invalid(`${label} must be a non-empty string`);
    return value;
}

function requireInteger(value: unknown, label: string): number {
    if (!Number.isSafeInteger(value) || (value as number) < 1) invalid(`${label} must be an integer >= 1`);
    return value as number;
}

/**
 * Run one review command. The store directory is the same absolute root the
 * source library uses; `FileHardwareSourceStore` revalidates every record on
 * load and `refresh` re-reads the decided source under its lock.
 */
export function runHardwareReviewCommand(request: unknown): ReviewCommandResult {
    try {
        const input = objectOf(request, "review request");
        exact(input, REQUEST_KEYS, "review request");
        const storeDirectory = requireText(input.storeDirectory, "storeDirectory", 4096);
        if (!isAbsolute(storeDirectory)) invalid("storeDirectory must be an absolute path");
        const authorityEpoch = requireInteger(input.authorityEpoch, "authorityEpoch");
        const reviewerInput = objectOf(input.reviewer, "reviewer");
        exact(reviewerInput, REVIEWER_KEYS, "reviewer");
        const reviewer = {
            rootId: requireText(reviewerInput.rootId, "reviewer.rootId", 256),
            principalIdentity: requireText(reviewerInput.principalIdentity, "reviewer.principalIdentity", 256),
        };
        const operation = input.operation;
        if (operation !== "decide" && operation !== "withdraw" && operation !== "history" && operation !== "current") {
            invalid("operation must be decide, withdraw, history or current");
        }
        if (operation === "history" || operation === "current") {
            // Reads must not create the root, the source directory or a review
            // database. A missing library simply has no assertions to show.
            const sourceId = requireText(input.sourceId, "sourceId");
            const edgeObjectId = requireText(input.edgeObjectId, "edgeObjectId");
            if (!existsSync(join(storeDirectory, "sources")) || !existsSync(join(storeDirectory, "reviews.sqlite"))) {
                return operation === "history"
                    ? { ok: true, operation, assertions: [] }
                    : { ok: true, operation, assertion: null };
            }
            const sources = new FileHardwareSourceStore(storeDirectory, { create: false });
            const store = new FileEdgeReviewStore(storeDirectory, sources, authorityEpoch, { create: false });
            try {
                return operation === "history"
                    ? { ok: true, operation, assertions: store.history(sourceId, edgeObjectId, reviewer) }
                    : { ok: true, operation, assertion: store.current(sourceId, edgeObjectId, reviewer) ?? null };
            } finally {
                store.close();
            }
        }
        const sources = new FileHardwareSourceStore(storeDirectory);
        const store = new FileEdgeReviewStore(storeDirectory, sources, authorityEpoch);
        try {
            if (operation === "decide" || operation === "withdraw") {
                const common = {
                    sourceId: input.sourceId as string,
                    edgeObjectId: input.edgeObjectId as string,
                    expectedAssertionRevision: input.expectedAssertionRevision as number,
                    reviewer,
                    authorityEpoch,
                    decidedAt: input.decidedAt as string,
                    ...(input.reason === undefined ? {} : { reason: input.reason as string }),
                };
                const assertion = operation === "decide"
                    ? store.decide({ ...common, contextRevision: input.contextRevision as number,
                        contextDigest: input.contextDigest as string, state: input.state as "confirmed" | "rejected" })
                    : store.withdraw({ ...common, reason: input.reason as string });
                return { ok: true, operation, assertion };
            }
            const sourceId = requireText(input.sourceId, "sourceId");
            const edgeObjectId = requireText(input.edgeObjectId, "edgeObjectId");
            if (operation === "current") {
                return { ok: true, operation, assertion: store.current(sourceId, edgeObjectId, reviewer) ?? null };
            }
            return { ok: true, operation, assertions: store.history(sourceId, edgeObjectId, reviewer) };
        } finally {
            store.close();
        }
    } catch (error) {
        if (error instanceof CommandInvalid) return fail("ReviewCommandInvalid", error.message);
        if (error instanceof ReviewError) return fail(error.code, error.message);
        if (error instanceof HardwareSourceError) return fail(error.code, error.message);
        return fail("ReviewCommandInvalid", "review request could not be processed");
    }
}
