export interface PanelCapabilities {
    readonly dataSources: readonly string[];
    readonly commands: readonly string[];
}

export type PanelViewKind = "list" | "table" | "key-value" | "meter";
export const PANEL_VIEW_KINDS: readonly PanelViewKind[] = ["list", "table", "key-value", "meter"];

export interface PanelView {
    readonly kind: PanelViewKind;
    readonly source: string;
}

export interface PanelRequirement {
    readonly data?: readonly string[];
    readonly commands?: readonly string[];
}

export interface PanelContribution {
    readonly id: string;
    readonly title: string;
    readonly schemaVersion: number;
    readonly requires?: PanelRequirement;
    readonly view: PanelView;
}

export interface StoredLayout {
    readonly schemaVersion: number;
    readonly panels: readonly PanelContribution[];
}

export type PanelReason =
    | "unknown-layout-schema"
    | "unknown-panel-schema"
    | "panel-schema-too-old"
    | "missing-sources"
    | "unsupported-view"
    | "invalid-contribution"
    | "duplicate-id";

export type PanelSlot =
    | { readonly state: "ready"; readonly panelId: string; readonly title: string; readonly view: PanelView }
    | {
        readonly state: "placeholder";
        readonly panelId: string;
        readonly title: string;
        readonly reason: PanelReason;
        readonly missing: readonly string[];
        readonly repair: string;
    };

export interface LayoutProjection {
    readonly slots: readonly PanelSlot[];
    readonly layoutSchema: "supported" | "too-new";
    readonly writable: boolean;
    readonly notices: readonly string[];
}

const isRecord = (value: unknown): value is Record<string, unknown> =>
    typeof value === "object" && value !== null && !Array.isArray(value);

function placeholder(panelId: string, title: string, reason: PanelReason, missing: readonly string[], repair: string): PanelSlot {
    return { state: "placeholder", panelId, title, reason, missing, repair };
}

export class PanelRegistry {
    readonly #minimum: number;
    readonly #maximum: number;
    readonly #dataSources: ReadonlySet<string>;
    readonly #commands: ReadonlySet<string>;
    readonly #views: ReadonlySet<string>;

    constructor(options: { schema: { min: number; max: number }; capabilities: PanelCapabilities }) {
        if (!Number.isInteger(options.schema.min) || !Number.isInteger(options.schema.max) || options.schema.min > options.schema.max) {
            throw new Error("Panel schema bounds must be ordered integers");
        }
        this.#minimum = options.schema.min;
        this.#maximum = options.schema.max;
        this.#dataSources = new Set(options.capabilities.dataSources);
        this.#commands = new Set(options.capabilities.commands);
        this.#views = new Set(PANEL_VIEW_KINDS);
    }

    // Projection is read-only: entries this client cannot interpret keep their slot with a
    // repair note, and a newer stored layout is never rewritten by an older client.
    project(layout: StoredLayout): LayoutProjection {
        if (!isRecord(layout) || !Number.isInteger(layout.schemaVersion) || !Array.isArray(layout.panels)) {
            return { slots: [], layoutSchema: "supported", writable: false,
                notices: ["工作台布局无法识别；未改写原配置。"] };
        }
        if (layout.schemaVersion > this.#maximum) {
            const slots = layout.panels.map((entry, index) => {
                const panelId = isRecord(entry) && typeof entry.id === "string" ? entry.id : `panel-${index}`;
                const title = isRecord(entry) && typeof entry.title === "string" ? entry.title : panelId;
                return placeholder(panelId, title, "unknown-layout-schema", [],
                    "工作台布局由更新版本创建；当前版本只读显示，不会覆盖其配置。");
            });
            return { slots, layoutSchema: "too-new", writable: false,
                notices: ["布局版本高于当前客户端支持范围，已保留原始配置只读展示。"] };
        }
        const slots: PanelSlot[] = [];
        const seen = new Set<string>();
        for (const [index, entry] of layout.panels.entries()) {
            slots.push(this.#projectPanel(entry, index, seen));
        }
        return { slots, layoutSchema: "supported", writable: true, notices: [] };
    }

    #projectPanel(entry: unknown, index: number, seen: Set<string>): PanelSlot {
        const fallbackId = `panel-${index}`;
        if (!isRecord(entry)) {
            return placeholder(fallbackId, fallbackId, "invalid-contribution", [],
                "面板声明缺少 id、标题、版本或数据来源；请更新提供方后重试。");
        }
        const title = typeof entry.title === "string" ? entry.title : fallbackId;
        if (typeof entry.id !== "string" || entry.id.length === 0 || typeof entry.title !== "string" ||
            typeof entry.schemaVersion !== "number" || !Number.isInteger(entry.schemaVersion) ||
            !isRecord(entry.view) || typeof entry.view.kind !== "string" ||
            typeof entry.view.source !== "string" || entry.view.source.length === 0) {
            return placeholder(fallbackId, title, "invalid-contribution", [],
                "面板声明缺少 id、标题、版本或数据来源；请更新提供方后重试。");
        }
        const panelId = entry.id;
        if (seen.has(panelId)) {
            return placeholder(panelId, title, "duplicate-id", [],
                "同一面板 id 出现多次；保留首个声明，请提供方修正重复注册。");
        }
        seen.add(panelId);
        if (entry.schemaVersion > this.#maximum) {
            return placeholder(panelId, title, "unknown-panel-schema", [],
                `面板声明版本 ${entry.schemaVersion} 高于当前支持上限 ${this.#maximum}；请升级客户端。`);
        }
        if (entry.schemaVersion < this.#minimum) {
            return placeholder(panelId, title, "panel-schema-too-old", [],
                `面板声明版本 ${entry.schemaVersion} 低于当前支持下限 ${this.#minimum}；请更新提供方。`);
        }
        if (!this.#views.has(entry.view.kind)) {
            return placeholder(panelId, title, "unsupported-view", [],
                `面板视图类型 ${entry.view.kind} 不受支持；仅解释声明的命名视图，未知 HTML/JS 不执行。`);
        }
        const required = isRecord(entry.requires) ? entry.requires : {};
        const missing: string[] = [];
        for (const source of Array.isArray(required.data) ? required.data : []) {
            if (typeof source === "string" && !this.#dataSources.has(source)) missing.push(`data:${source}`);
        }
        for (const command of Array.isArray(required.commands) ? required.commands : []) {
            if (typeof command === "string" && !this.#commands.has(command)) missing.push(`command:${command}`);
        }
        if (missing.length > 0) {
            return placeholder(panelId, title, "missing-sources", missing,
                `缺少已协商来源 ${missing.join("、")}；可在设置中重新连接服务，布局位置保留。`);
        }
        return { state: "ready", panelId, title, view: { kind: entry.view.kind as PanelViewKind, source: entry.view.source } };
    }
}
