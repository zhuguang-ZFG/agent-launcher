export type AgentMode = "ask" | "plan" | "build";
export const AGENT_MODES: readonly AgentMode[] = Object.freeze(["ask", "plan", "build"]);

// 模式、策略、环境、模型与布局是五个独立轴；切换模式只改模式轴。
export interface ModeAxes {
    readonly mode: AgentMode;
    readonly policy: string;
    readonly environment: string;
    readonly model: string;
    readonly layout: string;
}

export type ModePreview =
    | {
        readonly state: "preview";
        readonly previewId: string;
        readonly revision: number;
        readonly from: AgentMode;
        readonly to: AgentMode;
        readonly appliesTo: "subsequent";
        readonly inFlight: { readonly promptId: string; readonly mode: AgentMode } | null;
    }
    | { readonly state: "conflict"; readonly expectedRevision: number; readonly actualRevision: number }
    | { readonly state: "unavailable"; readonly target: AgentMode; readonly reason: string }
    | { readonly state: "unchanged"; readonly mode: AgentMode };

export type ModeApply =
    | { readonly state: "applied"; readonly revision: number; readonly axes: ModeAxes }
    | { readonly state: "stale"; readonly previewId: string }
    | { readonly state: "unknown-preview"; readonly previewId: string }
    | { readonly state: "unavailable"; readonly reason: string };

export class ModeSession {
    #revision: number;
    #axes: ModeAxes;
    readonly #serviceAvailable: boolean;
    readonly #previews = new Map<string, { readonly to: AgentMode; readonly revision: number }>();
    #nextPreview = 0;
    #inFlight: { readonly promptId: string; readonly mode: AgentMode } | null = null;

    constructor(options: { revision: number; axes: ModeAxes; serviceAvailable: boolean }) {
        if (!Number.isInteger(options.revision) || options.revision < 0) {
            throw new Error("Mode revision must be a non-negative integer");
        }
        if (!AGENT_MODES.includes(options.axes.mode)) throw new Error("Unknown agent mode");
        this.#revision = options.revision;
        this.#axes = Object.freeze({ ...options.axes });
        this.#serviceAvailable = options.serviceAvailable;
    }

    get axes(): ModeAxes {
        return this.#axes;
    }

    get revision(): number {
        return this.#revision;
    }

    get inFlight(): { readonly promptId: string; readonly mode: AgentMode } | null {
        return this.#inFlight;
    }

    // 预览携带原在途 prompt 的实际模式：切换只作用于后续提交，不把在途轮次画成功。
    previewChange(target: AgentMode, expectedRevision: number): ModePreview {
        if (!this.#serviceAvailable) {
            return {
                state: "unavailable", target,
                reason: "工作模式服务（session.mode）未随当前运行接入；切换不假装成功。",
            };
        }
        if (!AGENT_MODES.includes(target)) throw new Error("Unknown agent mode");
        if (target === this.#axes.mode) return { state: "unchanged", mode: target };
        if (expectedRevision !== this.#revision) {
            return { state: "conflict", expectedRevision, actualRevision: this.#revision };
        }
        const previewId = `mode-preview-${++this.#nextPreview}`;
        this.#previews.set(previewId, { to: target, revision: this.#revision });
        return {
            state: "preview", previewId, revision: this.#revision,
            from: this.#axes.mode, to: target, appliesTo: "subsequent", inFlight: this.#inFlight,
        };
    }

    apply(previewId: string): ModeApply {
        if (!this.#serviceAvailable) {
            return { state: "unavailable", reason: "工作模式服务（session.mode）未随当前运行接入；切换不假装成功。" };
        }
        const preview = this.#previews.get(previewId);
        if (!preview) return { state: "unknown-preview", previewId };
        this.#previews.delete(previewId);
        if (preview.revision !== this.#revision) return { state: "stale", previewId };
        this.#axes = Object.freeze({ ...this.#axes, mode: preview.to });
        this.#revision += 1;
        return { state: "applied", revision: this.#revision, axes: this.#axes };
    }

    submitPrompt(promptId: string): { readonly state: "submitted"; readonly promptId: string; readonly mode: AgentMode } {
        if (typeof promptId !== "string" || promptId.length === 0) throw new Error("Prompt id is required");
        this.#inFlight = { promptId, mode: this.#axes.mode };
        return { state: "submitted", promptId, mode: this.#axes.mode };
    }

    finishPrompt(promptId: string): boolean {
        if (this.#inFlight?.promptId !== promptId) return false;
        this.#inFlight = null;
        return true;
    }
}
