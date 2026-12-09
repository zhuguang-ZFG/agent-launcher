// F08 生产上下文冻结：把 Pi 实际发送的消息映射成 ContextMessage，封存正文、附件与工具清单，
// 先得出 messageManifestDigest，再交给外发授权，最后持久化完整 ContextSnapshot。
// 快照身份由父 prompt + 请求序号确定；同一身份只接受相同字节，重试不产生第二个快照。

import { randomUUID } from "node:crypto";
import { existsSync, mkdirSync, readFileSync, renameSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { canonicalize, ContractError, validateContract } from "../../contracts/src/index.ts";
import type { ContextSnapshot, Sha256, Uuid } from "../../contracts/src/index.ts";
import { ContextService } from "./context/prepare.ts";
import { digestValue } from "./context/manifest.ts";
import type { ContextMessage, ModelCapability, ToolSchemaRef } from "./context/manifest.ts";
import { ContentStore } from "../../workspace-service/src/content/store.ts";

export interface FrozenModelContext {
    readonly snapshot: ContextSnapshot;
    /** 与 egress 决策绑定的内容摘要；发送前必须用它复核。 */
    readonly manifestDigest: Sha256;
}

export interface FreezeModelContextOptions {
    service: ContextService;
    store: ContentStore;
    snapshotDirectory: string;
    snapshotId: Uuid;
    sessionId: Uuid;
    sessionRevision: number;
    /** 上一次已发送上下文的快照；生产桥用它建立 child 血缘。 */
    parentContextId?: Uuid;
    piCheckpointRef: Uuid;
    model: unknown;
    context: unknown;
    reservedOutput: number;
    safetyMargin: number;
    authorize: (manifestDigest: Sha256) => Uuid;
}

function isObject(value: unknown): value is Record<string, unknown> {
    return value !== null && typeof value === "object" && !Array.isArray(value);
}

function textOf(content: unknown): string {
    if (typeof content === "string") return content;
    if (!Array.isArray(content)) return "";
    const parts: string[] = [];
    for (const block of content) {
        if (!isObject(block) || block.type !== "text" || typeof block.text !== "string") continue;
        parts.push(block.text);
    }
    return parts.join("\n");
}

function toolCallIdsOf(content: unknown): string[] {
    if (!Array.isArray(content)) return [];
    const ids: string[] = [];
    for (const block of content) {
        if (!isObject(block) || block.type !== "toolCall" || typeof block.id !== "string") continue;
        ids.push(block.id);
    }
    return ids;
}

function imagesOf(content: unknown): Array<{ data: string; mimeType: string }> {
    if (!Array.isArray(content)) return [];
    const images: Array<{ data: string; mimeType: string }> = [];
    for (const block of content) {
        if (!isObject(block) || block.type !== "image" ||
            typeof block.data !== "string" || typeof block.mimeType !== "string") continue;
        images.push({ data: block.data, mimeType: block.mimeType });
    }
    return images;
}

function contextMessages(input: {
    context: unknown;
    store: ContentStore;
    sessionId: Uuid;
    sessionRevision: number;
}): ContextMessage[] {
    if (!isObject(input.context)) throw new ContractError("InvalidInput", "model context must be an object");
    const messages: ContextMessage[] = [];
    const rawSystemPrompt = input.context.systemPrompt;
    const rawMessages = input.context.messages;
    if (!Array.isArray(rawMessages)) throw new ContractError("InvalidInput", "model context messages must be an array");

    const mapped: ContextMessage[] = [];
    for (const message of rawMessages) {
        if (!isObject(message)) throw new ContractError("InvalidInput", "model context message must be an object");
        const role = message.role;
        if (role === "system") {
            const text = textOf(message.content);
            if (text.length > 0) mapped.push({ role: "system", text });
            continue;
        }
        if (role === "user") {
            const text = textOf(message.content);
            const attachmentRefs = imagesOf(message.content).map(image => input.store.put(
                Buffer.from(image.data, "base64"),
                { mimeType: image.mimeType, sourceId: input.sessionId, sourceRevision: String(input.sessionRevision) },
            ));
            if (text.length === 0 && attachmentRefs.length === 0) continue;
            mapped.push({
                role: "user",
                ...(text.length === 0 ? {} : { text }),
                ...(attachmentRefs.length === 0 ? {} : { attachmentRefs }),
            });
            continue;
        }
        if (role === "assistant") {
            const text = textOf(message.content);
            const toolCallIds = toolCallIdsOf(message.content);
            if (text.length === 0 && toolCallIds.length === 0) continue;
            mapped.push({
                role: "assistant",
                ...(text.length === 0 ? {} : { text }),
                ...(toolCallIds.length === 0 ? {} : { toolCallIds }),
            });
            continue;
        }
        if (role === "toolResult") {
            if (typeof message.toolCallId !== "string" || message.toolCallId.length === 0) {
                throw new ContractError("InvalidInput", "tool result requires a toolCallId");
            }
            const text = textOf(message.content);
            if (text.length === 0) {
                throw new ContractError("CapabilityUnsupported",
                    "tool-result images cannot be frozen as text; keep P1 tool results textual");
            }
            mapped.push({ role: "tool", text, toolResultForId: message.toolCallId });
            continue;
        }
        throw new ContractError("InvalidInput", `unsupported model message role: ${String(role)}`);
    }

    if (typeof rawSystemPrompt === "string" && rawSystemPrompt.length > 0) {
        const alreadyLeading = mapped.length > 0 && mapped[0].role === "system" &&
            (mapped[0].text ?? "") === rawSystemPrompt;
        if (!alreadyLeading) mapped.unshift({ role: "system", text: rawSystemPrompt });
    }
    messages.push(...mapped);
    if (messages.length === 0) throw new ContractError("InvalidInput", "model context has no freezable messages");
    return messages;
}

function toolSchemasOf(context: unknown): ToolSchemaRef[] {
    if (!isObject(context) || context.tools === undefined) return [];
    if (!Array.isArray(context.tools)) throw new ContractError("InvalidInput", "model context tools must be an array");
    return context.tools.map(tool => {
        if (!isObject(tool) || typeof tool.name !== "string" || tool.name.length === 0) {
            throw new ContractError("InvalidInput", "model context tool must have a name");
        }
        return { name: tool.name, digest: digestValue(tool) };
    });
}

/** 能力声明只来自模型本身；上下文窗口未知时使用保守输入上限，绝不按模型名推断。 */
function capabilityOf(model: unknown): ModelCapability {
    if (!isObject(model)) throw new ContractError("InvalidInput", "model descriptor is required");
    const input = Array.isArray(model.input) ? model.input : [];
    const supportsImages = input.includes("image");
    const contextWindow = model.contextWindow;
    const boundedContext = typeof contextWindow === "number" &&
        Number.isSafeInteger(contextWindow) && contextWindow > 0;
    return {
        supportedImageMimeTypes: supportsImages ? ["image/png", "image/jpeg", "image/webp", "image/gif"] : [],
        supportsTools: true,
        ...(boundedContext ? { contextLimit: contextWindow } : { conservativeInputLimit: 8192 }),
    };
}

export function persistContextSnapshot(directory: string, snapshot: ContextSnapshot): void {
    if (typeof directory !== "string" || directory.length === 0) {
        throw new ContractError("InvalidInput", "context snapshot directory is required");
    }
    validateContract("ContextSnapshot", snapshot);
    mkdirSync(directory, { recursive: true });
    const path = join(directory, `${snapshot.id}.context.json`);
    const body = canonicalize(snapshot);
    if (existsSync(path)) {
        if (readFileSync(path, "utf8") !== body) {
            throw new ContractError("OperationConflict", "context snapshot identity was reused with different bytes");
        }
        return;
    }
    const temporary = `${path}.tmp-${process.pid}-${randomUUID()}`;
    writeFileSync(temporary, body, { encoding: "utf8", flag: "wx", mode: 0o600 });
    renameSync(temporary, path);
}

/** 冻结一次真实发送的上下文；授权回调收到内容摘要，返回已持久化的 egress decisionId。 */
export function freezeModelContext(options: FreezeModelContextOptions): FrozenModelContext {
    if (options === null || typeof options !== "object" ||
        options.service === null || typeof options.service !== "object" ||
        options.store === null || typeof options.store !== "object" ||
        typeof options.snapshotDirectory !== "string" || options.snapshotDirectory.length === 0 ||
        typeof options.authorize !== "function") {
        throw new ContractError("InvalidInput", "context freezer requires a service, store, directory and authorizer");
    }
    const messages = contextMessages(options);
    const snapshot = options.service.prepare({
        snapshotId: options.snapshotId,
        sessionId: options.sessionId,
        sessionRevision: options.sessionRevision,
        ...(options.parentContextId === undefined ? {} : { parentContextId: options.parentContextId }),
        piCheckpointRef: options.piCheckpointRef,
        modelCapability: capabilityOf(options.model),
        messages,
        toolSchemas: toolSchemasOf(options.context),
        reservedOutput: options.reservedOutput,
        safetyMargin: options.safetyMargin,
    }, options.authorize);
    persistContextSnapshot(options.snapshotDirectory, snapshot);
    return { snapshot, manifestDigest: snapshot.messageManifestDigest };
}
