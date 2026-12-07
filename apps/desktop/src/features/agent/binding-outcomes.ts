export interface ToolPair {
    readonly callId: string;
    readonly tool: string;
    readonly result: "kept" | "rejected";
    readonly detail: string;
}

export type RoundState =
    | { readonly state: "in-flight"; readonly promptId: string; readonly mode: string; readonly binding: string }
    | { readonly state: "mode-binding-stale"; readonly promptId: string; readonly oldBinding: string; readonly activeBinding: string }
    | { readonly state: "tool-rejected"; readonly promptId: string; readonly callId: string }
    | { readonly state: "unknown-dispatch"; readonly promptId: string; readonly callId: string; readonly actions: readonly ["review", "cancel"] }
    | { readonly state: "settled"; readonly promptId: string; readonly outcome: "passed" | "failed" };

interface RoundRecord {
    promptId: string;
    mode: string;
    binding: string;
    state: RoundState;
    readonly pairs: ToolPair[];
    draft: string;
}

// 模式配置成功只影响后续轮次：旧在途 prompt 保留原绑定与工具配对/结果，不把旧轮画成功；
// 被拒绝的工具不留下永久 busy；已派发 unknown 保留核对/取消入口，切页不清除状态。
export class RoundLedger {
    #activeBinding: string;
    readonly #rounds = new Map<string, RoundRecord>();
    #nextPrompt = 0;

    constructor(options: { binding: string }) {
        this.#activeBinding = options.binding;
    }

    get activeBinding(): string {
        return this.#activeBinding;
    }

    submit(input: { mode: string; text?: string }): RoundState {
        const promptId = `prompt-${++this.#nextPrompt}`;
        const record: RoundRecord = {
            promptId, mode: input.mode, binding: this.#activeBinding,
            state: { state: "in-flight", promptId, mode: input.mode, binding: this.#activeBinding },
            pairs: [], draft: input.text ?? "",
        };
        this.#rounds.set(promptId, record);
        return record.state;
    }

    // 配置成功仅切换后续绑定；所有既有轮次原样保留。
    applyBinding(binding: string): { readonly state: "applied"; readonly binding: string } {
        this.#activeBinding = binding;
        return { state: "applied", binding };
    }

    markBindingStale(promptId: string): RoundState | null {
        const record = this.#rounds.get(promptId);
        if (!record) return null;
        record.state = { state: "mode-binding-stale", promptId, oldBinding: record.binding, activeBinding: this.#activeBinding };
        return record.state;
    }

    // 被拒绝的工具保留其配对与结果记录，轮次回到非 busy 的 tool-rejected 状态。
    rejectTool(promptId: string, callId: string, tool: string): RoundState | null {
        const record = this.#rounds.get(promptId);
        if (!record) return null;
        record.pairs.push(Object.freeze({ callId, tool, result: "rejected", detail: "工具调用被拒绝；未执行、不重放。" }));
        record.state = { state: "tool-rejected", promptId, callId };
        return record.state;
    }

    markUnknown(promptId: string, callId: string): RoundState | null {
        const record = this.#rounds.get(promptId);
        if (!record) return null;
        record.state = { state: "unknown-dispatch", promptId, callId, actions: Object.freeze(["review", "cancel"] as const) };
        return record.state;
    }

    settle(promptId: string, outcome: "passed" | "failed"): RoundState | null {
        const record = this.#rounds.get(promptId);
        if (!record) return null;
        record.state = { state: "settled", promptId, outcome };
        return record.state;
    }

    state(promptId: string): RoundState | null {
        return this.#rounds.get(promptId)?.state ?? null;
    }

    pairs(promptId: string): readonly ToolPair[] {
        return Object.freeze([...(this.#rounds.get(promptId)?.pairs ?? [])]);
    }

    draft(promptId: string): string | null {
        return this.#rounds.get(promptId)?.draft ?? null;
    }

    // 切页不改变轮次状态；这里只返回视图去向，不触碰任何轮次。
    navigate(view: string): { readonly view: string; readonly unchanged: true } {
        return { view, unchanged: true };
    }

    // 确定收尾后才允许显式新提交；未收尾轮次给出原因而不是自动重提。
    canSubmitNew(): { readonly state: "allowed" } | { readonly state: "blocked"; readonly reason: string } {
        for (const record of this.#rounds.values()) {
            if (record.state.state === "unknown-dispatch") {
                return { state: "blocked", reason: "仍有已派发 unknown 的工具调用；先核对或取消再提交新轮次。" };
            }
        }
        return { state: "allowed" };
    }
}
