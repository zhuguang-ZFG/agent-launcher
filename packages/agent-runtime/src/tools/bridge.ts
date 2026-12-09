// F09 工具调用准入桥：流式参数只保留为有界候选，完整响应终态、完整调用集合与当前准入同时满足才放行。
// 任一步失败整帧丢弃（fail closed），已放行调用每个恰好一次；取消/换代竞态不产生新工具执行。

import { ContractError } from "../../../contracts/src/index.ts";
import type { JsonValue } from "../../../contracts/src/index.ts";

/** 协议流里单个 tool_call 的增量片段；index 定位调用，id/name 通常只在首个片段出现。 */
export interface ToolCallDelta {
    index: number;
    id?: string;
    name?: string;
    argumentsDelta?: string;
}

export type ToolTerminalState = "complete" | "aborted" | "error";

/** 提交时的当前准入；admissionEpoch 是请求冻结的代际，currentEpoch 是提交时刻的权威代际。 */
export interface ToolAdmissionContext {
    admissionEpoch: number;
    currentEpoch: number;
    cancelled: boolean;
}

export interface AdmittedToolCall {
    toolCallId: string;
    name: string;
    /** 已通过 JSON 解析校验的原始参数字符串（仅按增量拼接，不做对象合并）。 */
    argumentsJson: string;
    arguments: JsonValue;
}

/** 与模型专项 §10.4.1 一致的候选边界：64 项、单项 64KiB、总量 256KiB。 */
const maxCandidates = 64;
const maxArgumentsBytes = 64 * 1024;
const maxTotalArgumentsBytes = 256 * 1024;

interface BufferedCall {
    index: number;
    id?: string;
    name?: string;
    argumentsText: string;
}

function invalid(message: string): never {
    throw new ContractError("InvalidInput", message);
}

function byteLength(text: string): number {
    return Buffer.byteLength(text, "utf8");
}

export class ToolCallAdmission {
    readonly #calls = new Map<number, BufferedCall>();
    #totalArgumentsBytes = 0;
    #terminal?: ToolTerminalState;
    #admitted: AdmittedToolCall[] | null = null;
    #discarded = false;
    #committed = false;

    /** 接收一个流式片段；终态之后迟到片段按协议违例拒绝。 */
    push(chunk: ToolCallDelta): void {
        if (this.#terminal !== undefined) {
            throw new ContractError("InputSequenceMismatch", "a tool call chunk arrived after the response terminal state");
        }
        if (chunk === null || typeof chunk !== "object") invalid("tool call chunk is required");
        const index = chunk.index;
        if (!Number.isSafeInteger(index) || index < 0 || index >= maxCandidates) {
            this.#discardFrame();
            return;
        }
        if (this.#discarded) return;
        let call = this.#calls.get(index);
        if (call === undefined) {
            if (this.#calls.size >= maxCandidates) {
                this.#discardFrame();
                return;
            }
            call = { index, argumentsText: "" };
            this.#calls.set(index, call);
        }
        if (chunk.id !== undefined) {
            if (typeof chunk.id !== "string" || chunk.id.length === 0) return this.#discardFrame();
            if (call.id === undefined) call.id = chunk.id;
            else if (call.id !== chunk.id) return this.#discardFrame();
        }
        if (chunk.name !== undefined) {
            if (typeof chunk.name !== "string" || chunk.name.length === 0) return this.#discardFrame();
            if (call.name === undefined) call.name = chunk.name;
            else if (call.name !== chunk.name) return this.#discardFrame();
        }
        if (chunk.argumentsDelta !== undefined) {
            if (typeof chunk.argumentsDelta !== "string") return this.#discardFrame();
            const bytes = byteLength(chunk.argumentsDelta);
            const nextTotal = this.#totalArgumentsBytes + bytes;
            if (byteLength(call.argumentsText) + bytes > maxArgumentsBytes || nextTotal > maxTotalArgumentsBytes) {
                return this.#discardFrame();
            }
            // 只按原字节拼接：嵌套/重复对象片段不合并、不修复。
            call.argumentsText += chunk.argumentsDelta;
            this.#totalArgumentsBytes = nextTotal;
        }
    }

    /**
     * 记录协议终态。只有 "complete" 才校验候选集合；aborted/error（含 EOF 映射）整帧丢弃。
     * 已封存候选后出现的异常终态同样作废整帧。
     */
    terminal(state: ToolTerminalState): void {
        if (state !== "complete" && state !== "aborted" && state !== "error") invalid("unknown tool terminal state");
        if (this.#terminal === "complete") {
            if (state !== "complete") this.#discardFrame();
            return;
        }
        if (this.#terminal !== undefined) return;
        this.#terminal = state;
        if (state !== "complete") {
            this.#discardFrame();
            return;
        }
        this.#validateCandidates();
    }

    /**
     * 按当前准入提交候选。返回全部调用时每个恰好一次，后续提交返回空；
     * 终态未到、整帧已丢弃、取消或代际不一致均返回空且不再放行。
     */
    commit(context: ToolAdmissionContext): AdmittedToolCall[] {
        if (context === null || typeof context !== "object") invalid("admission context is required");
        if (!Number.isSafeInteger(context.admissionEpoch) || !Number.isSafeInteger(context.currentEpoch) ||
            typeof context.cancelled !== "boolean") {
            invalid("admission context needs integer epochs and a cancelled flag");
        }
        if (this.#committed || this.#discarded) return [];
        if (context.cancelled || context.admissionEpoch !== context.currentEpoch) {
            this.#discardFrame();
            return [];
        }
        if (this.#admitted === null) return [];
        this.#committed = true;
        const calls = this.#admitted;
        this.#admitted = null;
        return structuredClone(calls);
    }

    #validateCandidates(): void {
        const ordered = [...this.#calls.values()].sort((left, right) => left.index - right.index);
        const admitted: AdmittedToolCall[] = [];
        const toolCallIds = new Set<string>();
        for (const call of ordered) {
            if (call.id === undefined || call.name === undefined) return this.#discardFrame();
            if (toolCallIds.has(call.id)) return this.#discardFrame();
            toolCallIds.add(call.id);
            let parsed: unknown;
            try {
                parsed = JSON.parse(call.argumentsText);
            } catch {
                return this.#discardFrame();
            }
            if (parsed === null || typeof parsed !== "object" || Array.isArray(parsed)) return this.#discardFrame();
            admitted.push({
                toolCallId: call.id,
                name: call.name,
                argumentsJson: call.argumentsText,
                arguments: parsed as JsonValue,
            });
        }
        this.#admitted = admitted;
    }

    #discardFrame(): void {
        this.#discarded = true;
        this.#admitted = null;
    }
}
