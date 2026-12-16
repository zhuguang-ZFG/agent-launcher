// F08 生产上下文冻结：把 Pi 实际发送的消息映射成 ContextMessage，封存正文、附件与工具清单，
// 先得出 messageManifestDigest，再交给外发授权，最后持久化完整 ContextSnapshot。
// 快照身份由父 prompt + 请求序号确定；同一身份只接受相同字节，重试不产生第二个快照。

import { randomUUID } from "node:crypto";
import { existsSync, mkdirSync, readFileSync, readdirSync, renameSync, writeFileSync } from "node:fs";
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

function applyToolChanges(tools: Map<string, ToolSchemaRef>, removed: unknown = [], added: unknown = []): void {
    if (!Array.isArray(removed) || !Array.isArray(added)) {
        throw new ContractError("InvalidInput", "model tool changes must be arrays");
    }
    for (const tool of removed) {
        if (!isObject(tool) || typeof tool.name !== "string" || !tool.name) {
            throw new ContractError("InvalidInput", "removed tool must have a name");
        }
        tools.delete(tool.name);
    }
    for (const tool of added) {
        if (!isObject(tool) || typeof tool.name !== "string" || !tool.name ||
            typeof tool.description !== "string" || !isObject(tool.parameters)) {
            throw new ContractError("InvalidInput", "invalid model tool declaration");
        }
        // Pi's toToolDeclaration excludes runtime callbacks, display fields and schema metadata.
        const declaration = {
            name: tool.name, description: tool.description, parameters: JSON.parse(JSON.stringify(tool.parameters)),
            ...(tool.constrainedSampling === undefined ? {} : { constrainedSampling: tool.constrainedSampling }),
        };
        tools.set(tool.name, { name: tool.name, digest: digestValue(declaration) });
    }
}

// Mirror the pinned Pi transcript replay before hashing or authorizing the request.
function replayTranscript(context: unknown, model: unknown) {
    if (!isObject(context) || !Array.isArray(context.messages)) {
        throw new ContractError("InvalidInput", "model context messages must be an array");
    }
    const inline = isObject(model) && isObject(model.compat) && model.compat.supportsMidConvoSystemMessages === true;
    const messages: Record<string, unknown>[] = [];
    const tools = new Map<string, ToolSchemaRef>();
    const sections = new Map<string, string>();
    const content: string[] = [];
    const initial = context.systemPrompt ?? "";
    if (typeof initial !== "string") throw new ContractError("InvalidInput", "invalid system prompt");
    applyToolChanges(tools, [], context.tools);
    if (initial) {
        if (inline) messages.push({ role: "system", content: initial });
        else content.push(initial);
    }
    let leading = !initial && tools.size === 0;
    for (const message of context.messages) {
        if (!isObject(message)) throw new ContractError("InvalidInput", "model context message must be an object");
        if (message.role !== "system") {
            messages.push(message);
            leading = false;
            continue;
        }
        applyToolChanges(tools, message.toolsRemoved, message.toolsAdded);
        if (message.sections !== undefined && !isObject(message.sections)) {
            throw new ContractError("InvalidInput", "invalid system sections");
        }
        const text = textOf(message.content);
        const parts = inline ? [] : content;
        if (text) parts.push(text);
        for (const [name, value] of Object.entries(message.sections ?? {})) {
            if (typeof value !== "string" && value !== null) throw new ContractError("InvalidInput", "invalid system section");
            if (!inline) {
                if (value === null) sections.delete(name);
                else sections.set(name, value);
            } else if (leading) {
                if (value) parts.push(value);
            } else {
                parts.push(value === null ? `Removed system prompt section "${name}".` :
                    `Updated system prompt section "${name}":\n\n${value}`);
            }
        }
        if (inline && parts.length) messages.push({ role: "system", content: parts.join("\n\n") });
        leading = false;
    }
    if (!inline) {
        const prompt = [...content, ...Object.values(Object.fromEntries(sections))].filter(Boolean).join("\n\n");
        if (prompt) messages.unshift({ role: "system", content: prompt });
    }
    return { messages, toolSchemas: [...tools.values()] };
}

function contextMessages(input: FreezeModelContextOptions, rawMessages: Record<string, unknown>[]): ContextMessage[] {

    const mapped: ContextMessage[] = [];
    const pending = new Set<string>();
    for (const message of rawMessages) {
        const role = message.role;
        // Pi closes the prior turn even when it then discards an interrupted reply.
        // Reject a synthetic result that would be absent from the authorized snapshot.
        if ((role === "assistant" || role === "user") && pending.size > 0) {
            throw new ContractError("InvalidInput", "tool call has no paired result before the next turn");
        }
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
            // Pi's transformMessages omits interrupted replies, including any unconfirmed tool calls.
            if (message.stopReason === "error" || message.stopReason === "aborted") continue;
            const text = textOf(message.content);
            const toolCallIds = toolCallIdsOf(message.content);
            if (text.length === 0 && toolCallIds.length === 0) continue;
            for (const id of toolCallIds) pending.add(id);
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
            pending.delete(message.toolCallId);
            mapped.push({ role: "tool", text, toolResultForId: message.toolCallId });
            continue;
        }
        throw new ContractError("InvalidInput", `unsupported model message role: ${String(role)}`);
    }

    if (mapped.length === 0) throw new ContractError("InvalidInput", "model context has no freezable messages");
    return mapped;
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

/**
 * Load the one persisted context head for a session. The snapshot history must be a linear
 * chain: malformed files, a missing parent, or a branch fail closed instead of guessing which
 * context a restarted process may reuse. Source references are verified against the sealed
 * content store so a restored head never points at unreadable bytes.
 */
export function restoreContextSnapshotHead(
    directory: string,
    sessionId: Uuid,
    store?: ContentStore,
): ContextSnapshot | undefined {
    if (typeof directory !== "string" || directory.length === 0) {
        throw new ContractError("InvalidInput", "context snapshot directory is required");
    }
    let names: string[];
    try {
        names = readdirSync(directory);
    } catch (error) {
        if ((error as { code?: unknown }).code === "ENOENT") return undefined;
        throw new ContractError("StorageUnavailable", "the context snapshot directory is unreadable");
    }
    const snapshots: ContextSnapshot[] = [];
    for (const name of names.sort()) {
        if (!name.endsWith(".context.json")) continue;
        let text: string;
        try {
            text = readFileSync(join(directory, name), "utf8");
        } catch {
            throw new ContractError("StateCorrupt", "a context snapshot disappeared while restoring");
        }
        let parsed: unknown;
        try {
            parsed = JSON.parse(text);
        } catch {
            throw new ContractError("StateCorrupt", "a context snapshot is not valid JSON");
        }
        let snapshot: ContextSnapshot;
        try {
            snapshot = validateContract("ContextSnapshot", parsed);
        } catch {
            throw new ContractError("StateCorrupt", "a context snapshot does not satisfy the contract");
        }
        const { digest, ...fields } = snapshot;
        if (digestValue(fields) !== digest || snapshot.sessionId !== sessionId ||
            name !== `${snapshot.id}.context.json`) {
            throw new ContractError("StateCorrupt", "a context snapshot does not match its identity");
        }
        snapshots.push(snapshot);
    }
    if (snapshots.length === 0) return undefined;
    const ids = new Set(snapshots.map(snapshot => snapshot.id));
    if (ids.size !== snapshots.length) {
        throw new ContractError("StateCorrupt", "duplicate context snapshot identity");
    }
    const parents = new Set<string>();
    for (const snapshot of snapshots) {
        if (snapshot.parentContextId === undefined) continue;
        if (!ids.has(snapshot.parentContextId)) {
            throw new ContractError("StateCorrupt", "a context snapshot references a missing parent");
        }
        parents.add(snapshot.parentContextId);
    }
    const leaves = snapshots.filter(snapshot => !parents.has(snapshot.id));
    if (leaves.length !== 1) {
        throw new ContractError("StateCorrupt", "the context snapshot history is not a single chain");
    }
    const head = leaves[0];
    if (store !== undefined) {
        for (const ref of head.sourceRefs) {
            try {
                store.get(ref);
            } catch {
                throw new ContractError("StateCorrupt", "the restored context references unreadable content");
            }
        }
    }
    return structuredClone(head);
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
    const transcript = replayTranscript(options.context, options.model);
    const messages = contextMessages(options, transcript.messages);
    const snapshot = options.service.prepare({
        snapshotId: options.snapshotId,
        sessionId: options.sessionId,
        sessionRevision: options.sessionRevision,
        ...(options.parentContextId === undefined ? {} : { parentContextId: options.parentContextId }),
        piCheckpointRef: options.piCheckpointRef,
        modelCapability: capabilityOf(options.model),
        messages,
        toolSchemas: transcript.toolSchemas,
        reservedOutput: options.reservedOutput,
        safetyMargin: options.safetyMargin,
    }, options.authorize);
    persistContextSnapshot(options.snapshotDirectory, snapshot);
    return { snapshot, manifestDigest: snapshot.messageManifestDigest };
}
