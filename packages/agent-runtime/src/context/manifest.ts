// F08 上下文清单与摘要：固定消息顺序/工具配对，计算能力、工具与提示词摘要和 token 估算。
// 摘要只覆盖稳定字段；封存产生的随机 artifactId 不进入 messageManifestDigest。

import { createHash } from "node:crypto";
import { canonicalize, ContractError, validateContract } from "../../../contracts/src/index.ts";
import type { ContentRef, ContextSnapshot, Sha256 } from "../../../contracts/src/index.ts";

const maxMessageTextLength = 262144;
const maxMessageCount = 256;
const maxAttachmentsPerMessage = 32;
const maxToolCallsPerMessage = 64;
const maxToolIdentifierLength = 128;
const maxSourceRefs = 256;

export type MessageRole = "system" | "user" | "assistant" | "tool";

export interface ModelCapability {
    supportedImageMimeTypes: string[];
    supportsTools: boolean;
    contextLimit?: number;
    conservativeInputLimit?: number;
}

export interface NormalizedCapability {
    supportedImageMimeTypes: string[];
    supportsTools: boolean;
    contextLimit?: number;
    conservativeInputLimit?: number;
}

export interface ContextMessage {
    role: MessageRole;
    text?: string;
    attachmentRefs?: ContentRef[];
    toolCallIds?: string[];
    toolResultForId?: string;
}

export interface ToolSchemaRef {
    name: string;
    digest: Sha256;
}

export interface MessageManifestEntry {
    role: MessageRole;
    text?: { digest: Sha256; byteLength: number };
    attachments?: ContentRef[];
    toolCallIds?: string[];
    toolResultForId?: string;
}

export interface MessageManifest {
    schemaVersion: 1;
    messages: MessageManifestEntry[];
}

export type ManifestAddition =
    | { kind: "tool-result"; toolCallId: string; artifactId: string; digest: Sha256 }
    | { kind: "compaction"; summaryDigest: Sha256; methodVersion: string }
    | { kind: "revocation"; removedDigests: Sha256[] };

export function sha256Hex(bytes: Uint8Array): Sha256 {
    return createHash("sha256").update(bytes).digest("hex");
}

export function digestValue(value: unknown): Sha256 {
    return createHash("sha256").update(canonicalize(value), "utf8").digest("hex");
}

/** 能力必须显式声明容量；未知容量用保守输入上限，绝不按模型名推断。 */
export function normalizeCapability(capability: ModelCapability): NormalizedCapability {
    if (capability === null || typeof capability !== "object") throw new ContractError("InvalidInput", "model capability is required");
    if (!Array.isArray(capability.supportedImageMimeTypes)) {
        throw new ContractError("InvalidInput", "supportedImageMimeTypes must be an array");
    }
    const mimes = new Set<string>();
    for (const mime of capability.supportedImageMimeTypes) {
        if (typeof mime !== "string" || !/^image\/[a-z0-9.+-]+$/u.test(mime)) {
            throw new ContractError("InvalidInput", `unsupported image capability declaration: ${String(mime)}`);
        }
        mimes.add(mime);
    }
    if (typeof capability.supportsTools !== "boolean") throw new ContractError("InvalidInput", "supportsTools must be boolean");
    for (const limit of [capability.contextLimit, capability.conservativeInputLimit]) {
        if (limit !== undefined && (!Number.isSafeInteger(limit) || limit < 1)) {
            throw new ContractError("InvalidInput", "capability limits must be positive integers");
        }
    }
    if (capability.contextLimit === undefined && capability.conservativeInputLimit === undefined) {
        throw new ContractError("InvalidInput",
            "model capability must declare contextLimit or conservativeInputLimit; sizes are never inferred from the model name");
    }
    return {
        supportedImageMimeTypes: [...mimes].sort(),
        supportsTools: capability.supportsTools,
        ...(capability.contextLimit === undefined ? {} : { contextLimit: capability.contextLimit }),
        ...(capability.conservativeInputLimit === undefined ? {} : { conservativeInputLimit: capability.conservativeInputLimit }),
    };
}

export function capabilityDigest(capability: NormalizedCapability): Sha256 {
    return digestValue({
        schemaVersion: 1,
        supportedImageMimeTypes: capability.supportedImageMimeTypes,
        supportsTools: capability.supportsTools,
        contextLimit: capability.contextLimit ?? null,
        conservativeInputLimit: capability.conservativeInputLimit ?? null,
    });
}

export function toolSchemaDigest(supportsTools: boolean, schemas: ToolSchemaRef[] | undefined): Sha256 {
    const list = schemas ?? [];
    if (!Array.isArray(list)) throw new ContractError("InvalidInput", "toolSchemas must be an array");
    const names = new Set<string>();
    for (const schema of list) {
        if (schema === null || typeof schema !== "object" || typeof schema.name !== "string" ||
            schema.name.length < 1 || schema.name.length > maxToolIdentifierLength) {
            throw new ContractError("InvalidInput", "tool schema entry is malformed");
        }
        if (names.has(schema.name)) throw new ContractError("InvalidInput", `duplicate tool schema name: ${schema.name}`);
        names.add(schema.name);
        try {
            validateContract("Sha256", schema.digest);
        } catch {
            throw new ContractError("InvalidInput", `tool schema digest is malformed: ${schema.name}`);
        }
    }
    if (!supportsTools && list.length > 0) throw new ContractError("InvalidInput", "tool schemas require tool support");
    const sorted = [...list]
        .sort((left, right) => (left.name < right.name ? -1 : left.name > right.name ? 1 : 0))
        .map(schema => ({ name: schema.name, digest: schema.digest }));
    return digestValue({ schemaVersion: 1, supportsTools, schemas: sorted });
}

function toolIdentifier(value: unknown): value is string {
    return typeof value === "string" && value.length >= 1 && value.length <= maxToolIdentifierLength;
}

/** 校验消息形状与工具调用/结果配对：结果必须按序配对到尚未闭合的调用。 */
export function validateMessages(messages: ContextMessage[]): void {
    if (!Array.isArray(messages) || messages.length < 1 || messages.length > maxMessageCount) {
        throw new ContractError("InvalidInput", "context messages must be a non-empty bounded list");
    }
    const pending: string[] = [];
    const knownCalls = new Set<string>();
    let sources = 0;
    for (const message of messages) {
        if (message === null || typeof message !== "object" || !["system", "user", "assistant", "tool"].includes(message.role)) {
            throw new ContractError("InvalidInput", "message role is not supported");
        }
        const text = message.text;
        if (text !== undefined && (typeof text !== "string" || text.length > maxMessageTextLength)) {
            throw new ContractError("InvalidInput", "message text is invalid");
        }
        const attachments = message.attachmentRefs ?? [];
        if (!Array.isArray(attachments) || attachments.length > maxAttachmentsPerMessage) {
            throw new ContractError("InvalidInput", "message attachment list is invalid");
        }
        if (attachments.length > 0 && message.role !== "user") {
            throw new ContractError("InvalidInput", "only user messages may carry attachments");
        }
        const toolCallIds = message.toolCallIds ?? [];
        if (!Array.isArray(toolCallIds) || toolCallIds.length > maxToolCallsPerMessage) {
            throw new ContractError("InvalidInput", "message tool call list is invalid");
        }
        if (toolCallIds.length > 0 && message.role !== "assistant") {
            throw new ContractError("InvalidInput", "only assistant messages may request tool calls");
        }
        for (const toolCallId of toolCallIds) {
            if (!toolIdentifier(toolCallId) || knownCalls.has(toolCallId)) {
                throw new ContractError("InvalidInput", "tool call ids must be unique and bounded");
            }
            knownCalls.add(toolCallId);
            pending.push(toolCallId);
        }
        if (message.toolResultForId !== undefined) {
            if (message.role !== "tool" || !toolIdentifier(message.toolResultForId)) {
                throw new ContractError("InvalidInput", "tool results require a tool message and a valid call id");
            }
            if (pending.shift() !== message.toolResultForId) {
                throw new ContractError("InvalidInput", "tool result is unpaired or out of order");
            }
        }
        const carriesText = typeof text === "string" && text.length > 0;
        if (!carriesText && attachments.length === 0 && toolCallIds.length === 0 && message.toolResultForId === undefined) {
            throw new ContractError("InvalidInput", "message has no content");
        }
        sources += (carriesText ? 1 : 0) + attachments.length;
    }
    if (pending.length > 0) throw new ContractError("InvalidInput", "tool call has no paired result");
    if (sources > maxSourceRefs) throw new ContractError("InvalidInput", "context sources exceed the snapshot limit");
}

export function buildMessageManifest(
    messages: ContextMessage[],
    textDigests: Array<{ digest: Sha256; byteLength: number } | undefined>,
): MessageManifest {
    if (!Array.isArray(textDigests) || textDigests.length !== messages.length) {
        throw new ContractError("InvalidInput", "text digests must align with the messages");
    }
    return {
        schemaVersion: 1,
        messages: messages.map((message, index) => {
            const entry: MessageManifestEntry = { role: message.role };
            const text = textDigests[index];
            if (text !== undefined) entry.text = { digest: text.digest, byteLength: text.byteLength };
            if (message.attachmentRefs !== undefined && message.attachmentRefs.length > 0) {
                entry.attachments = message.attachmentRefs.map(ref => structuredClone(ref));
            }
            if (message.toolCallIds !== undefined && message.toolCallIds.length > 0) entry.toolCallIds = [...message.toolCallIds];
            if (message.toolResultForId !== undefined) entry.toolResultForId = message.toolResultForId;
            return entry;
        }),
    };
}

export function manifestDigest(manifest: MessageManifest): Sha256 {
    return digestValue(manifest);
}

export function promptSnapshotDigest(parts: {
    messageManifestDigest: Sha256;
    toolSchemaDigest: Sha256;
    modelCapabilityDigest: Sha256;
}): Sha256 {
    return digestValue({ schemaVersion: 1, ...parts });
}

export function childMessageManifestDigest(parent: Sha256, addition: ManifestAddition): Sha256 {
    return digestValue({ schemaVersion: 1, parent, addition });
}

export function childPromptSnapshotDigest(parent: ContextSnapshot, messageManifestDigest: Sha256): Sha256 {
    return digestValue({
        schemaVersion: 1,
        previous: parent.promptSnapshotDigest,
        messageManifestDigest,
        toolSchemaDigest: parent.toolSchemaDigest,
        modelCapabilityDigest: parent.modelCapabilityDigest,
    });
}

/** 保守 token 估算：UTF-8 字节/4；未知容量场景必须标记 exact:false。 */
export function estimateTextTokens(text: string): number {
    return Math.ceil(Buffer.byteLength(text, "utf8") / 4);
}

export function estimateContentTokens(content: {
    mimeType: string;
    byteLength: number;
    width?: number;
    height?: number;
}): number {
    if (content.mimeType.startsWith("image/")) {
        if (content.width !== undefined && content.height !== undefined) {
            return Math.max(85, Math.ceil((content.width * content.height) / 750));
        }
        return 1024;
    }
    return Math.ceil(content.byteLength / 4);
}
