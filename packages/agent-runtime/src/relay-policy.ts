// AP16.05 自动接力的冻结边界：预算/调用/时限在起点冻结，后续尝试只累加不扩权；
// 取消和 unknown 保留原回执，恢复只给出停止判断，不自动续问或重放。

import { createHash } from "node:crypto";
import { ContractError, canonicalize } from "../../contracts/src/index.ts";

export interface RelayLimits {
    readonly tokens: number;
    readonly calls: number;
    readonly durationMs: number;
}

export interface FrozenRelayPolicy {
    readonly id: string;
    readonly version: string;
    readonly limits: RelayLimits;
    readonly frozenAt: number;
    readonly digest: string;
}

export type RelayOutcome = "completed" | "failed" | "cancelled" | "unknown";

export interface RelayAttemptView {
    readonly operationId: string;
    readonly startedAt: number;
    readonly outcome: RelayOutcome | null;
    readonly tokens: number | null;
    readonly resolved: boolean;
}

export type RelayStopReason =
    | "tokens-exhausted"
    | "calls-exhausted"
    | "deadline-exhausted"
    | "awaiting-settlement"
    | "cancelled-receipt-retained"
    | "unknown-receipt-retained";

export type RelayRecovery =
    | { readonly action: "start" }
    | { readonly action: "relay"; readonly reason: "attempt-failed" }
    | { readonly action: "complete" }
    | { readonly action: "stop"; readonly reason: RelayStopReason };

export interface RelaySnapshot {
    readonly policyId: string;
    readonly policyVersion: string;
    readonly policyDigest: string;
    readonly frozenAt: number;
    readonly limits: RelayLimits;
    readonly spentTokens: number;
    readonly attempts: readonly RelayAttemptView[];
}

export interface RelayPolicyInput {
    readonly id: string;
    readonly version: string;
    readonly limits: RelayLimits;
    readonly frozenAt: number;
}

export interface RelayController {
    /** Reserve the next attempt inside the frozen limits; refuses when anything is exhausted or unresolved. */
    admit(operationId: string, startedAt: number): RelayAttemptView;
    /** Record the authoritative terminal outcome; unknown/cancelled keep their receipt without replay. */
    settle(operationId: string, outcome: RelayOutcome, tokens?: number): void;
    /** Book the receipt of an unknown attempt explicitly; never replays the attempt itself. */
    resolveUnknown(operationId: string, tokens?: number): void;
    /** Decide what may happen after the last attempt; never widens the frozen policy. */
    recover(now: number): RelayRecovery;
    snapshot(): RelaySnapshot;
}

const outcomes: readonly RelayOutcome[] = ["completed", "failed", "cancelled", "unknown"];

function invalid(message: string): never {
    throw new ContractError("InvalidInput", message);
}

function positive(value: unknown, label: string): number {
    if (!Number.isSafeInteger(value) || (value as number) <= 0) invalid(`${label} must be a positive integer`);
    return value as number;
}

function timestamp(value: unknown, label: string): number {
    if (typeof value !== "number" || !Number.isFinite(value)) invalid(`${label} must be a finite timestamp`);
    return value;
}

function nonNegative(value: unknown, label: string): number {
    if (!Number.isSafeInteger(value) || (value as number) < 0) invalid(`${label} must be a non-negative integer`);
    return value as number;
}

interface Attempt {
    operationId: string;
    startedAt: number;
    outcome: RelayOutcome | null;
    tokens: number | null;
    resolved: boolean;
}

function digestOf(policy: Omit<FrozenRelayPolicy, "digest">): string {
    return createHash("sha256").update(canonicalize(policy), "utf8").digest("hex");
}

/** Freeze the relay budget once; later attempts cannot widen it. */
export function freezeRelayPolicy(input: RelayPolicyInput): FrozenRelayPolicy {
    if (input === null || typeof input !== "object" || Array.isArray(input)) invalid("relay policy input is required");
    const id = typeof input.id === "string" && input.id.trim().length > 0 ? input.id : invalid("relay policy id is required");
    const version = typeof input.version === "string" && input.version.trim().length > 0
        ? input.version : invalid("relay policy version is required");
    const limits = Object.freeze({
        tokens: positive(input.limits?.tokens, "relay token limit"),
        calls: positive(input.limits?.calls, "relay call limit"),
        durationMs: positive(input.limits?.durationMs, "relay duration limit"),
    });
    const frozenAt = timestamp(input.frozenAt, "relay frozenAt");
    const base = { id, version, limits, frozenAt } as const;
    return Object.freeze({ ...base, digest: digestOf(base) });
}

export function createRelayController(policy: FrozenRelayPolicy): RelayController {
    if (policy === null || typeof policy !== "object" || typeof policy.digest !== "string" ||
        policy.limits === null || typeof policy.limits !== "object") {
        invalid("a frozen relay policy is required");
    }
    const attempts: Attempt[] = [];
    let spentTokens = 0;

    function find(operationId: string): Attempt {
        const attempt = attempts.find(item => item.operationId === operationId);
        if (attempt === undefined) invalid(`relay attempt ${operationId} is not admitted`);
        return attempt;
    }

    function exhausted(startedAt: number): RelayStopReason | null {
        if (attempts.length >= policy.limits.calls) return "calls-exhausted";
        if (spentTokens >= policy.limits.tokens) return "tokens-exhausted";
        if (startedAt < policy.frozenAt || startedAt - policy.frozenAt >= policy.limits.durationMs) {
            return "deadline-exhausted";
        }
        return null;
    }

    function view(attempt: Attempt): RelayAttemptView {
        return Object.freeze({
            operationId: attempt.operationId,
            startedAt: attempt.startedAt,
            outcome: attempt.outcome,
            tokens: attempt.tokens,
            resolved: attempt.resolved,
        });
    }

    return Object.freeze({
        admit(operationId: string, startedAt: number): RelayAttemptView {
            if (typeof operationId !== "string" || operationId.length === 0) invalid("relay attempt id is required");
            if (attempts.some(attempt => attempt.operationId === operationId)) {
                throw new ContractError("OperationConflict", `relay attempt ${operationId} already admitted`);
            }
            timestamp(startedAt, "relay attempt startedAt");
            const open = attempts[attempts.length - 1];
            if (open !== undefined && open.outcome === null) {
                throw new ContractError("StateCorrupt", "previous relay attempt has no terminal outcome");
            }
            if (open?.outcome === "unknown" && !open.resolved) {
                throw new ContractError("ResultUnknown", "unknown relay attempt must be resolved before another attempt");
            }
            const reason = exhausted(startedAt);
            if (reason === "calls-exhausted") throw new ContractError("BudgetExhausted", "relay call limit reached");
            if (reason === "tokens-exhausted") throw new ContractError("BudgetExhausted", "relay token limit reached");
            if (reason === "deadline-exhausted") throw new ContractError("BudgetExhausted", "relay deadline reached");
            const attempt: Attempt = { operationId, startedAt, outcome: null, tokens: null, resolved: false };
            attempts.push(attempt);
            return view(attempt);
        },
        settle(operationId: string, outcome: RelayOutcome, tokens?: number): void {
            const attempt = find(operationId);
            if (attempt.outcome !== null) invalid(`relay attempt ${operationId} already settled`);
            if (!outcomes.includes(outcome)) invalid(`unknown relay outcome ${String(outcome)}`);
            if (tokens !== undefined) {
                attempt.tokens = nonNegative(tokens, "relay attempt tokens");
                spentTokens += attempt.tokens;
            }
            attempt.outcome = outcome;
        },
        resolveUnknown(operationId: string, tokens?: number): void {
            const attempt = find(operationId);
            if (attempt.outcome !== "unknown") invalid(`relay attempt ${operationId} is not unknown`);
            if (attempt.resolved) invalid(`relay attempt ${operationId} already resolved`);
            if (tokens !== undefined) {
                if (attempt.tokens !== null) invalid(`relay attempt  already bookkept tokens`);
                attempt.tokens = nonNegative(tokens, "relay attempt tokens");
                spentTokens += attempt.tokens;
            }
            attempt.resolved = true;
        },
        recover(now: number): RelayRecovery {
            timestamp(now, "relay recovery time");
            const current = attempts[attempts.length - 1];
            if (current === undefined) {
                return exhausted(now) === null
                    ? Object.freeze({ action: "start" as const })
                    : Object.freeze({ action: "stop" as const, reason: exhausted(now) as RelayStopReason });
            }
            if (current.outcome === null) return Object.freeze({ action: "stop" as const, reason: "awaiting-settlement" as const });
            if (current.outcome === "unknown") return Object.freeze({ action: "stop" as const, reason: "unknown-receipt-retained" as const });
            if (current.outcome === "cancelled") return Object.freeze({ action: "stop" as const, reason: "cancelled-receipt-retained" as const });
            if (current.outcome === "completed") return Object.freeze({ action: "complete" as const });
            const reason = exhausted(now);
            return reason !== null
                ? Object.freeze({ action: "stop" as const, reason })
                : Object.freeze({ action: "relay" as const, reason: "attempt-failed" as const });
        },
        snapshot(): RelaySnapshot {
            return Object.freeze({
                policyId: policy.id,
                policyVersion: policy.version,
                policyDigest: policy.digest,
                frozenAt: policy.frozenAt,
                limits: policy.limits,
                spentTokens: spentTokens,
                attempts: Object.freeze(attempts.map(view)),
            });
        },
    });
}
