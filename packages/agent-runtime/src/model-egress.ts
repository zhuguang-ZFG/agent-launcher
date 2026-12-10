// F08→F09 模型发送闸门：把每个实际模型请求的冻结上下文摘要交给 EgressPolicyEngine，
// 放行决策在发送前再次核对；拒绝在调用 SDK 传输前抛出，不产生网络字节。

import { ContractError } from "../../contracts/src/index.ts";
import type { Sha256 } from "../../contracts/src/index.ts";
import type {
    EgressDecision, EgressDestination, EgressPolicyEngine, EgressPurpose,
} from "../../workspace-service/src/policies/egress.ts";

export interface ModelEgressGate {
    /** Evaluate the current context manifest; throws EgressDenied/PermissionDenied before allocation. */
    authorize(manifestDigest: Sha256): EgressDecision;
    /** Recheck the same decision immediately before the SDK transport call. */
    recheck(decision: EgressDecision, manifestDigest: Sha256): void;
}

export interface ModelEgressGateOptions {
    engine: EgressPolicyEngine;
    destination: EgressDestination;
    sourceScopes: readonly string[];
    purpose?: EgressPurpose;
    /** Synchronously persist the allowed decision before allocation/send; failure aborts the request. */
    persist?: (decision: EgressDecision) => void;
}

function invalid(message: string): never {
    throw new ContractError("InvalidInput", message);
}

/**
 * Build the model-send gate around an existing policy engine. The destination must identify
 * the actual provider endpoint; this adapter intentionally does not infer it from a model name.
 */
export function createModelEgressGate(options: ModelEgressGateOptions): ModelEgressGate {
    if (options === null || typeof options !== "object" || Array.isArray(options)) {
        invalid("model egress options are required");
    }
    const { engine, destination, sourceScopes, purpose = "chat", persist } = options;
    if (engine === null || typeof engine !== "object" || typeof engine.evaluate !== "function" ||
        typeof engine.requireCurrent !== "function") {
        invalid("a model egress policy engine is required");
    }
    if (!Array.isArray(sourceScopes) || sourceScopes.length === 0 ||
        sourceScopes.some(scope => typeof scope !== "string" || scope.length === 0)) {
        invalid("model egress sourceScopes must be a non-empty string array");
    }
    if (persist !== undefined && typeof persist !== "function") invalid("model egress persist must be a function");
    const scopes = Object.freeze([...sourceScopes]);
    return Object.freeze({
        authorize(manifestDigest: Sha256): EgressDecision {
            const decision = engine.evaluate({
                purpose,
                destination,
                manifestDigest,
                sourceScopes: scopes,
            });
            if (persist !== undefined) {
                const persisted: unknown = persist(decision);
                if (persisted !== undefined && typeof (persisted as { then?: unknown }).then === "function") {
                    invalid("model egress persist must complete synchronously");
                }
            }
            return decision;
        },
        recheck(decision: EgressDecision, manifestDigest: Sha256): void {
            engine.requireCurrent(decision, {
                manifestDigest,
                destination,
                sourceScopes: scopes,
            });
        },
    });
}
