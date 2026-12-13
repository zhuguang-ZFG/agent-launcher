// F09/F11 只读 Pi 历史投影：把已记录的 Pi 消息映射为有界前缀、settled 边界与
// 未完成尾部。不写库、不重放工具、不请求模型。Host SessionEventStore 仍是唯一
// 权威索引；本投影只作历史显示输入，不合并、不迁移。

import { ContractError } from "../../contracts/src/index.ts";

/** Structural view of Pi's recorded content blocks (text or tool call). */
export interface PiHistoryContentBlock {
    type?: string;
    text?: string;
    id?: string;
    name?: string;
    argumentsError?: string;
}

/** Structural view of the Pi messages returned by a live session. */
export interface PiHistoryMessage {
    role?: string;
    content?: string | PiHistoryContentBlock[];
    stopReason?: string;
    toolCallId?: string;
    toolName?: string;
    isError?: boolean;
}

export type PiHistoryToolState = "succeeded" | "failed" | "pending";

export interface PiHistoryEntry {
    /** 1-based position inside this projection. */
    sequence: number;
    role: "user" | "assistant" | "tool";
    text?: string;
    toolCallId?: string;
    toolName?: string;
    toolState?: PiHistoryToolState;
}

export interface PiHistoryDivergence {
    messageIndex: number;
    reason: "unpaired-tool-result" | "incomplete-assistant" | "unknown-role";
}

export interface PiHistoryProjection {
    entries: PiHistoryEntry[];
    /** The last settled sequence; entries after it belong to an unfinished tail. */
    settledThrough: number;
    /** Tool calls still waiting for a result at the end of the transcript. */
    pendingToolCalls: Array<{ toolCallId: string; toolName?: string }>;
    divergences: PiHistoryDivergence[];
}

function textOf(content: string | PiHistoryContentBlock[] | undefined): string | undefined {
    if (typeof content === "string") return content.length === 0 ? undefined : content;
    if (!Array.isArray(content)) return undefined;
    const parts: string[] = [];
    for (const block of content) {
        if (block !== null && typeof block === "object" && block.type === "text" &&
            typeof block.text === "string" && block.text.length > 0) {
            parts.push(block.text);
        }
    }
    return parts.length === 0 ? undefined : parts.join("\n");
}

function blocksOf(content: string | PiHistoryContentBlock[] | undefined): PiHistoryContentBlock[] {
    return Array.isArray(content) ? content : [];
}

/**
 * Project recorded Pi messages into an ordered history with a conservative
 * settled prefix. Any unpaired tool call, stray tool result, incomplete
 * assistant message or unknown role freezes `settledThrough` at the previous
 * settled point, so callers never treat an unfinished tail as history.
 */
export function projectPiHistory(messages: readonly PiHistoryMessage[]): PiHistoryProjection {
    if (!Array.isArray(messages)) {
        throw new ContractError("InvalidContract", "history messages must be an array");
    }
    const entries: PiHistoryEntry[] = [];
    const open = new Map<string, PiHistoryEntry>();
    const divergences: PiHistoryDivergence[] = [];
    let settledThrough = 0;
    let settledBlocked = false;

    const push = (entry: Omit<PiHistoryEntry, "sequence">): PiHistoryEntry => {
        const next = { sequence: entries.length + 1, ...entry } as PiHistoryEntry;
        entries.push(next);
        return next;
    };
    const block = (messageIndex: number, reason: PiHistoryDivergence["reason"]): void => {
        divergences.push({ messageIndex, reason });
        settledBlocked = true;
    };
    // The settled prefix may only advance over fully closed tool traffic: an
    // open call freezes it until every expected result has arrived.
    const advance = (): void => {
        if (!settledBlocked && open.size === 0) settledThrough = entries.length;
    };

    messages.forEach((message, index) => {
        if (message === null || typeof message !== "object" || Array.isArray(message)) {
            block(index, "unknown-role");
            return;
        }
        if (message.role === "user") {
            // A user turn while tool results are outstanding means the transcript
            // interleaves an unfinished tail; it can never settle past that call.
            if (open.size > 0) block(index, "unpaired-tool-result");
            const text = textOf(message.content);
            push({ role: "user", ...(text === undefined ? {} : { text }) });
            advance();
            return;
        }
        if (message.role === "assistant") {
            if (message.stopReason === "error" || message.stopReason === "aborted") {
                block(index, "incomplete-assistant");
            }
            let calls = 0;
            for (const contentBlock of blocksOf(message.content)) {
                if (contentBlock === null || typeof contentBlock !== "object") continue;
                if (contentBlock.type === "text" && typeof contentBlock.text === "string" &&
                    contentBlock.text.length > 0) {
                    if (open.size > 0) block(index, "unpaired-tool-result");
                    push({ role: "assistant", text: contentBlock.text });
                    advance();
                    continue;
                }
                if (contentBlock.type !== "toolCall") continue;
                calls++;
                const toolCallId = typeof contentBlock.id === "string" && contentBlock.id.length > 0
                    ? contentBlock.id : undefined;
                const toolName = typeof contentBlock.name === "string" && contentBlock.name.length > 0
                    ? contentBlock.name : undefined;
                if (toolCallId === undefined) {
                    block(index, "unpaired-tool-result");
                    continue;
                }
                if (typeof contentBlock.argumentsError === "string" && contentBlock.argumentsError.length > 0) {
                    block(index, "incomplete-assistant");
                }
                const entry = push({
                    role: "tool",
                    ...(toolName === undefined ? {} : { toolName }),
                    toolCallId, toolState: "pending",
                });
                // A duplicate id would let one result close both calls and advance the
                // prefix over the first pending entry; keep the first call authoritative.
                if (open.has(toolCallId)) {
                    block(index, "unpaired-tool-result");
                    continue;
                }
                open.set(toolCallId, entry);
            }
            if (message.stopReason === "toolUse" && calls === 0) {
                block(index, "incomplete-assistant");
            }
            return;
        }
        if (message.role === "toolResult") {
            const toolCallId = typeof message.toolCallId === "string" && message.toolCallId.length > 0
                ? message.toolCallId : undefined;
            const entry = toolCallId === undefined ? undefined : open.get(toolCallId);
            if (entry === undefined) {
                block(index, "unpaired-tool-result");
                return;
            }
            open.delete(toolCallId);
            entry.toolState = message.isError === true ? "failed" : "succeeded";
            const text = textOf(message.content);
            if (text !== undefined) entry.text = text;
            advance();
            return;
        }
        block(index, "unknown-role");
    });

    return {
        entries,
        settledThrough,
        pendingToolCalls: [...open.values()].map(entry => ({
            toolCallId: entry.toolCallId as string,
            ...(entry.toolName === undefined ? {} : { toolName: entry.toolName }),
        })),
        divergences,
    };
}
