import type { JsonValue } from "./json.ts";
import type { ImmutableReference, Sha256, UtcTimestamp, Uuid } from "./operations.ts";

/** Protocol families that can carry a model turn. Each adapter is intentionally narrow. */
export type ModelProviderKind = "openai-chat" | "openai-responses" | "anthropic" | "gemini";

/** Evidence is deliberately separate from the capability verdict. */
export type CapabilityState = "supported" | "unsupported" | "unverified";
export type CapabilityEvidenceSource = "declared" | "reported" | "observed";

export interface CapabilityEvidence {
    readonly source: CapabilityEvidenceSource;
    readonly observedAt: string;
    readonly route: string;
    readonly model: string;
    readonly detail?: string;
}

export interface CapabilityRecord {
    readonly capability: "text" | "image-input" | "tools" | "parallel-tool-calls" | "streaming";
    readonly state: CapabilityState;
    readonly evidence: readonly CapabilityEvidence[];
}

/** All five questions must be answered before a request can be sent. */
export interface ModelCapabilities {
    readonly text: CapabilityState;
    readonly imageInput: CapabilityState;
    readonly tools: CapabilityState;
    readonly parallelToolCalls: CapabilityState;
    readonly streaming: CapabilityState;
}

export type ModelInputPart =
    | { readonly type: "text"; readonly text: string }
    | { readonly type: "image"; readonly mediaType: string; readonly data: string };

export type ModelMessage =
    | { readonly role: "system"; readonly content: string }
    | { readonly role: "user"; readonly content: string | readonly ModelInputPart[] }
    | { readonly role: "assistant"; readonly content: string; readonly toolCalls?: readonly ModelToolCall[] }
    | { readonly role: "tool"; readonly content: string; readonly toolCallId: string; readonly name?: string };

export interface ModelToolDefinition {
    readonly name: string;
    readonly description?: string;
    /** JSON Schema object; callers retain ownership and must not mutate it mid-turn. */
    readonly parameters: JsonValue;
}

export interface ModelToolCall {
    /** Stable within one assistant turn. Some protocols supply no wire ID; the adapter synthesizes one. */
    readonly id: string;
    readonly name: string;
    /** Parsed, complete JSON object. Incomplete candidate text never reaches this shape. */
    readonly arguments: { readonly [key: string]: JsonValue };
}

export interface ModelParameters {
    readonly temperature?: number;
    readonly topP?: number;
    readonly topK?: number;
    readonly maxOutputTokens?: number;
    readonly seed?: number;
    readonly parallelToolCalls?: boolean;
}

export interface ModelRequest {
    readonly model: string;
    readonly messages: readonly ModelMessage[];
    readonly tools?: readonly ModelToolDefinition[];
    readonly parameters?: ModelParameters;
}

export interface ModelUsage {
    readonly inputTokens: number;
    readonly outputTokens: number;
    readonly totalTokens: number;
}

export type ModelTerminalReason =
    | "stop"
    | "tool-calls"
    | "length"
    | "content-filter"
    | "incomplete"
    | "error"
    | "cancelled";

export type ProviderStreamEvent =
    | { readonly type: "text-delta"; readonly text: string }
    | { readonly type: "tool-call"; readonly toolCall: ModelToolCall }
    | { readonly type: "usage"; readonly usage: ModelUsage }
    | { readonly type: "terminal"; readonly reason: ModelTerminalReason; readonly rawReason: string | null };

/** Immutable execution identity captured for one published model binding. */
export interface ModelBinding {
    readonly provider: ModelProviderKind;
    readonly accountId: Uuid;
    readonly model: string;
    readonly profileRevision: string;
    readonly capabilityDigest: string;
}

/** Wire protocol families of the direct model configuration service. */
export type ModelProtocol = "openai-chat" | "openai-responses" | "anthropic-messages" | "gemini-generate";

/** A parameter either inherits the next profile, is omitted from the wire, or is sent explicitly. */
export type ModelSetting<T> =
    | { readonly mode: "inherit" }
    | { readonly mode: "omit" }
    | { readonly mode: "explicit"; readonly value: T };

export type ModelConfigurationStatus = "draft" | "published" | "retired";

/** Provider block of a draft request; the service assigns ids, revisions and digests. */
export interface ModelProviderDraft {
    readonly displayName: string;
    readonly protocol: ModelProtocol;
    readonly endpointBase: string;
    readonly apiVersion?: string;
    readonly adapterRef: ImmutableReference;
    readonly credentialRef?: ImmutableReference;
    readonly accountIdentityRef: ImmutableReference;
    readonly networkProfileRef: ImmutableReference;
    readonly approvedHeaderProfileRef?: ImmutableReference;
}

export type ModelVersion =
    | { readonly kind: "pinned"; readonly value: string }
    | { readonly kind: "moving-alias" }
    | { readonly kind: "unknown" };

/** Requested model identity plus the immutable references that make it verifiable. */
export interface ModelIdentityDraft {
    readonly alias: string;
    readonly requestModelId: string;
    readonly resolvedModelId?: string;
    readonly version: ModelVersion;
    readonly catalogSnapshotRef: ImmutableReference;
    readonly capabilityRef: ImmutableReference;
    readonly tokenizerRef: ImmutableReference;
    readonly pricingRef?: ImmutableReference;
}

export interface ModelReasoningSetting {
    readonly mode: string;
    readonly level?: string;
    readonly budgetTokens?: number;
}

export interface ModelToolChoiceSetting {
    readonly mode: string;
    readonly toolId?: string;
}

/** Parameter profile candidate; inherit/omit/explicit is preserved, not collapsed to defaults. */
export interface ModelParameterProfileDraft {
    readonly schemaRef: ImmutableReference;
    readonly clientContextLimit: ModelSetting<number>;
    readonly maxOutputTokens: ModelSetting<number>;
    readonly reasoning: ModelSetting<ModelReasoningSetting>;
    readonly temperature: ModelSetting<number>;
    readonly topP: ModelSetting<number>;
    readonly stream: ModelSetting<boolean>;
    readonly toolChoice: ModelSetting<ModelToolChoiceSetting>;
    readonly parallelToolCalls: ModelSetting<boolean>;
    readonly inputModalities: ModelSetting<readonly string[]>;
    readonly seed: ModelSetting<number>;
    readonly adapterOptions: Readonly<Record<string, ModelSetting<unknown>>>;
}

export interface ModelProviderConfiguration extends ModelProviderDraft {
    readonly id: Uuid;
    readonly revision: number;
    readonly digest: Sha256;
    readonly createdAt: UtcTimestamp;
}

export interface ModelParameterProfile extends ModelParameterProfileDraft {
    readonly id: Uuid;
    readonly revision: number;
    readonly digest: Sha256;
    readonly createdAt: UtcTimestamp;
}

/** Local draft request: create when configurationId is absent and expectedRevision is 0. */
export interface ModelConfigurationDraftRequest {
    readonly configurationId?: Uuid;
    readonly expectedRevision: number;
    readonly provider: ModelProviderDraft | ImmutableReference;
    readonly model: ModelIdentityDraft;
    readonly parameters: ModelParameterProfileDraft | ImmutableReference;
}

export interface ModelConfigurationRevision {
    readonly id: Uuid;
    readonly revision: number;
    readonly digest: Sha256;
    /** Digest of the execution-relevant projection; publication and display fields never enter it. */
    readonly executionSubject: Sha256;
    readonly status: ModelConfigurationStatus;
    readonly previousRef?: ImmutableReference;
    readonly providerRef: ImmutableReference;
    readonly model: ModelIdentityDraft;
    readonly parametersRef: ImmutableReference;
    readonly createdAt: UtcTimestamp;
}

export interface ModelConfigurationIssue {
    readonly path: string;
    readonly message: string;
}

export interface ModelConfigurationValidation {
    readonly ok: boolean;
    readonly issues: readonly ModelConfigurationIssue[];
    readonly executionSubject?: Sha256;
}

export interface ModelConfigurationPage {
    readonly items: readonly ModelConfigurationRevision[];
    readonly nextCursor?: string;
}

/**
 * Capability ids come from the adapter capability schema; the request-time
 * vocabulary is text/image-input/tools/parallel-tool-calls/streaming.
 */
export type ModelCapabilityFeature = string;

export type ModelCapabilitySupport = "supported" | "unsupported" | "unverified";

/** Evidence kinds stay separate so a declaration never masquerades as a measurement. */
export interface ModelCapabilityFeatureRecord {
    readonly support: ModelCapabilitySupport;
    readonly declaredEvidenceRefs: readonly ImmutableReference[];
    readonly measuredEvidenceRefs: readonly ImmutableReference[];
    readonly reportedEvidenceRefs: readonly ImmutableReference[];
    readonly sourceEvidenceRef?: ImmutableReference;
    readonly testedAt?: UtcTimestamp;
    readonly expiresAt?: UtcTimestamp;
    readonly testedLimitsRef?: ImmutableReference;
}

/** A candidate record is bound to an existing configuration revision by the service. */
export interface ModelCapabilityCandidate {
    readonly configurationId: Uuid;
    readonly revision?: number;
    /** Frozen by a probe plan; the service refuses a value that diverges from the revision subject. */
    readonly executionSubject?: Sha256;
    readonly features: Readonly<Record<ModelCapabilityFeature, ModelCapabilityFeatureRecord>>;
    readonly contextWindow?: number;
    readonly maxOutputTokens?: number;
    readonly inputModalities: readonly string[];
    readonly outputModalities: readonly string[];
}

export interface ModelCapabilityFeatureSummary {
    readonly feature: ModelCapabilityFeature;
    readonly support: ModelCapabilitySupport;
    /** True only when measured evidence exists; declared support stays distinguishable. */
    readonly measured: boolean;
    readonly stale: boolean;
    readonly testedAt?: UtcTimestamp;
    readonly expiresAt?: UtcTimestamp;
}

export interface ModelCapabilityRecord {
    readonly id: Uuid;
    readonly digest: Sha256;
    readonly configurationRef: ImmutableReference;
    readonly executionSubject: Sha256;
    readonly providerRef: ImmutableReference;
    readonly parametersRef: ImmutableReference;
    /** Present only when measured evidence exists; declarations never fake a probe subject. */
    readonly testedExecutionSubjectRef?: ImmutableReference;
    readonly modelIdentity: Pick<ModelIdentityDraft, "requestModelId" | "resolvedModelId" | "version" | "catalogSnapshotRef">;
    readonly adapterRef: ImmutableReference;
    readonly parameterSchemaRef: ImmutableReference;
    readonly features: Readonly<Record<ModelCapabilityFeature, ModelCapabilityFeatureRecord>>;
    readonly contextWindow?: number;
    readonly maxOutputTokens?: number;
    readonly inputModalities: readonly string[];
    readonly outputModalities: readonly string[];
    readonly createdAt: UtcTimestamp;
}
