import type { ImmutableReference, Uuid } from "./operations.ts";

export type WorkMode = "ask" | "plan" | "build" | "review" | "debug" | "research" | "learn" | "integration" | "optimize";

export type ExecutionPolicy = "suggest" | "preview-then-execute" | "within-grant-auto";

export type EvidenceTarget =
    | { kind: "local"; projectRef?: ImmutableReference }
    | { kind: "simulation"; targetRef: ImmutableReference; simulationProfileRef: ImmutableReference; sessionRef?: ImmutableReference }
    | { kind: "hardware"; targetRef: ImmutableReference; resourceBindingRefs: ImmutableReference[] };

export type EvidenceEnvironment =
    | { kind: "single"; target: EvidenceTarget }
    | { kind: "multi-target"; targets: Array<{ id: string; target: EvidenceTarget }>; executionGraphRef: ImmutableReference };

export interface AutoRunLimits {
    modelCalls: number;
    toolOperations: number;
    maxRepairRounds: number;
    maxElapsedMs: number;
    budgetRef: ImmutableReference;
    noProgressRounds: number;
    stopRuleRefs: ImmutableReference[];
}

export interface ModeSelection {
    workMode: WorkMode;
    executionPolicy: ExecutionPolicy;
    environment: EvidenceEnvironment;
    definitionRef: ImmutableReference;
    autoRunLimitsRef?: ImmutableReference;
}

export interface ModeBinding {
    id: Uuid;
    revision: number;
    digest: string;
    sessionId: Uuid;
    selection: ModeSelection;
    promptRole: "plan" | "build" | "review" | "debug" | "integration";
    roleTemplateRef: ImmutableReference;
    capabilityCeilingRef: ImmutableReference;
    modelRolePolicyRef?: ImmutableReference;
    completionCriteriaRef: ImmutableReference;
    createdByOperationId: Uuid;
}

export interface SessionModeChangeRequest {
    sessionId: Uuid;
    expectedSessionRevision: number;
    expectedModeRevision: number;
    selection: ModeSelection;
    expectedTaskContextRef?: ImmutableReference;
}

export interface SessionModeSnapshot {
    sessionId: Uuid;
    sessionRevision: number;
    modeBinding: ModeBinding | null;
    currentOperationModeRefs: ImmutableReference[];
    pendingInputEntryRefs: ImmutableReference[];
    capabilityPreviewRef: ImmutableReference;
    cursor: { streamId: Uuid; streamEpoch: Uuid; sequence: number };
}

export interface SessionModeChangePlan {
    id: Uuid;
    digest: string;
    sessionId: Uuid;
    action: "apply";
    beforeRef: ImmutableReference | null;
    afterSelection: ModeSelection;
    expectedSessionRevision: number;
    expectedModeRevision: number;
    affectedPendingOperationRefs: ImmutableReference[];
    affectedInputEntryRefs: ImmutableReference[];
    runningOperationRefs: ImmutableReference[];
    effectiveCapabilityPreviewRef: ImmutableReference;
    contextBindingDigest: string;
    permissionEpoch: number;
    expiresAt: string;
}
