import type { ImmutableReference, Sha256 } from "./operations.ts";
import type { AutoRunLimits, ModeSelection } from "./modes.ts";

export type InstructionClass = "platform-invariant" | "platform-default" | "runtime-contract" | "current-user-task"
    | "project-policy" | "user-preference" | "optional-skill" | "external-data";

export type InstructionStrength = "non-overridable" | "mandatory" | "recommendation" | "guidance" | "none";

export type InstructionOverrideRule = "never" | "explicit-user-waiver" | "higher-priority" | "not-applicable";

export interface InstructionContributionPolicy {
    policyVersion: "chipdeck-instruction-policy@1";
    sourceRef: ImmutableReference;
    instructionClass: InstructionClass;
    strength: InstructionStrength;
    scope: {
        projectId?: string;
        worktreeId?: string;
        pathPrefix?: string;
        targetRef?: ImmutableReference;
        taskKinds?: string[];
    };
    appliesWhen: { taskKinds?: string[]; effects?: string[]; changedPaths?: string[] };
    overrideRule: InstructionOverrideRule;
}

export interface InstructionResolutionRecord {
    policyVersion: "chipdeck-instruction-resolution@1";
    entries: Array<{
        sourceRef: ImmutableReference;
        policyRef: ImmutableReference;
        instructionClass: InstructionClass;
        strength: InstructionStrength;
        applicable: boolean;
        disposition: "included" | "overridden" | "not-applicable" | "data-only" | "blocked";
        reasonCode: string;
        overriddenByRef?: ImmutableReference;
    }>;
    conflicts: Array<{
        sourceRefs: ImmutableReference[];
        resolution: "priority" | "scope" | "not-applicable" | "explicit-waiver" | "blocked";
        reasonCode: string;
    }>;
}

export type PromptRole = "plan" | "build" | "review" | "debug" | "integration";

export interface PromptTemplateVersion {
    id: string;
    version: string;
    sha256: Sha256;
    kind: "core" | "role" | "domain" | "runtime-context" | "project" | "preference";
    locale: string;
    contentRef: { id: string; digest: Sha256 };
    variables: Array<{
        name: string;
        schemaId: string;
        required: boolean;
        sourceScope: "host" | "project-binding" | "user-preference";
        missing: "reject" | "omit-section";
    }>;
    provenanceRefs: string[];
    runtimePolicyRef: string;
}

export interface PromptCompositionRequestV1 {
    sessionId: string;
    expectedSessionRevision: number;
    role: PromptRole;
    templateRefs: Array<{ id: string; version: string; digest: Sha256 }>;
    runtimeContextRef: { id: string; digest: Sha256 };
    projectInstructionRefs: Array<{ id: string; digest: Sha256 }>;
    preferenceRefs: Array<{ id: string; digest: Sha256 }>;
    skillRefs: Array<{ id: string; digest: Sha256 }>;
    contextSelectionRef: { id: string; digest: Sha256 };
    modelBindingRef: { id: string; digest: Sha256 };
    budgetRef: { id: string; digest: Sha256 };
}

export interface PromptCompositionRequestV2 extends PromptCompositionRequestV1 {
    schemaVersion: 2;
    instructionPolicyRefs: ImmutableReference[];
}

export type PromptCompositionRequest = PromptCompositionRequestV1 | PromptCompositionRequestV2;

export interface PromptCompositionSection {
    id: string;
    role: "platform" | "project-instruction" | "preference" | "skill" | "data";
    sourceRefs: string[];
    contentDigest: Sha256;
    tokenCount: number;
    required: boolean;
}

export interface PromptCompositionManifestCommon {
    templateRefs: PromptCompositionRequest["templateRefs"];
    sections: PromptCompositionSection[];
    variablesDigest: Sha256;
    effectiveHash: Sha256;
    composerVersion: string;
    adapterVersion: string;
    tokenizer: { id: string; version: string; method: "exact" | "upper-bound" };
    budget: { limit: number; mandatory: number; tools: number; history: number; selectedData: number; outputReserve: number };
    excludedSources: Array<{ sourceRef: string; reason: string }>;
    conflictSources: string[];
}

export interface PromptCompositionManifestV1 extends PromptCompositionManifestCommon {
    schemaVersion: 1;
}

export interface PromptCompositionRuntimeContextRef {
    schemaId: "ChipDeckRuntimePromptContext.v2";
    modeBindingRef: ImmutableReference;
    modeRevision: number;
}

export interface PromptCompositionManifestV2 extends PromptCompositionManifestCommon {
    schemaVersion: 2;
    runtimeContext: PromptCompositionRuntimeContextRef;
}

export interface ClassifiedPromptCompositionSection extends PromptCompositionSection {
    instructionClass: InstructionClass;
    strength: InstructionStrength;
    disposition: InstructionResolutionRecord["entries"][number]["disposition"];
}

export interface PromptCompositionManifestV3 extends PromptCompositionManifestCommon {
    schemaVersion: 3;
    sections: ClassifiedPromptCompositionSection[];
    runtimeContext: PromptCompositionRuntimeContextRef;
    instructionResolution: InstructionResolutionRecord;
}

export type PromptCompositionManifest =
    PromptCompositionManifestV1 | PromptCompositionManifestV2 | PromptCompositionManifestV3;

export interface ChipDeckRuntimePromptContextV1 {
    schemaVersion: 1;
    product: { id: string; version: string };
    session: { id: string; revision: number };
    project: { id: string; worktreeId: string; rootRevision: number; displayName: string } | null;
    target: { id: string; revision: number; digest: Sha256 } | null;
    role: PromptRole;
    commands: Array<{ id: string; definitionDigest: Sha256 }>;
    toolSchemaDigest: Sha256;
    authorization: { permissionEpoch: number; capabilityManifestDigest: Sha256 };
    budget: { inputTokenLimit: number; outputReserve: number; maxToolCalls: number; maxModelRequests: number };
    sourceSelectionDigest: Sha256;
}

export interface ChipDeckRuntimePromptContextV2 extends Omit<ChipDeckRuntimePromptContextV1, "schemaVersion"> {
    schemaVersion: 2;
    mode: {
        bindingRef: ImmutableReference;
        revision: number;
        selection: ModeSelection;
        limits: AutoRunLimits | null;
    };
}

export type ChipDeckRuntimePromptContext = ChipDeckRuntimePromptContextV1 | ChipDeckRuntimePromptContextV2;
