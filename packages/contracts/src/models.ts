import type { JsonValue } from "./json.ts";
import type { Uuid } from "./operations.ts";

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
