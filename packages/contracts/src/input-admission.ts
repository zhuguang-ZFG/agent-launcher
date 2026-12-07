import { ContractError } from "./json.ts";
import type { SubmissionAssociation } from "./input-admission-types.ts";

export type * from "./input-admission-types.ts";

export interface PromptAdmissionState {
    admissionEpoch: number;
    inputAccepting: boolean;
    activePromptOperationId?: string;
}

export interface FrozenPromptRequest {
    operationId: string;
    requestDigest: string;
}

export interface PromptAdmissionRequest extends FrozenPromptRequest {
    admissionEpoch: number;
    mode: "immediate" | "queue" | "steer";
}

/** Run after read authorization and within the SessionService's own admission transaction. */
export function checkP1Prompt(state: PromptAdmissionState, request: PromptAdmissionRequest, previous?: FrozenPromptRequest): "new" | "existing" {
    if (previous?.operationId === request.operationId) {
        if (request.requestDigest !== previous.requestDigest) throw new ContractError("OperationConflict");
        return "existing";
    }
    if (request.admissionEpoch !== state.admissionEpoch) throw new ContractError("InputAdmissionStale");
    if (request.mode !== "immediate") throw new ContractError("CapabilityUnsupported");
    if (!state.inputAccepting || state.activePromptOperationId) throw new ContractError("ResourceBusy");
    return "new";
}

export function matchesSubmission(current: SubmissionAssociation, accepted: SubmissionAssociation): boolean {
    return accepted.sessionId === current.sessionId && accepted.draftId === current.draftId &&
        accepted.draftRevision === current.draftRevision && accepted.submittedContentDigest === current.submittedContentDigest &&
        accepted.operationId === current.operationId;
}

