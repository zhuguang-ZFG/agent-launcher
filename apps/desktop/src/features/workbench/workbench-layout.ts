export interface RegistryCommandRef {
    readonly id: string;
    readonly aliases?: readonly string[];
}

export interface OpsPorts {
    readonly formatDocument: () => void;
    readonly checkEnvironment: () => void;
    readonly diagnosePorts: () => void;
    readonly cleanBuildCache: () => void;
}

export type EntryLanding = "editor" | "profiling" | "settings" | "task" | "connection" | "build" | "storage";

export interface MigratedEntry {
    readonly oldEntry: string;
    readonly landing: EntryLanding;
    readonly commandId: string;
}

export interface CenterPanel {
    readonly panel: "code" | "topology" | "waveform" | "io";
    readonly state: "ready" | "gap";
    readonly reason?: string;
}

export interface WorkbenchSnapshot {
    readonly page: string;
    readonly theme: string;
    readonly target: string | null;
    readonly draft: string;
    readonly focus: string;
    readonly density: "wide" | "narrow";
    readonly agent: "docked" | "overlay";
}

const ALLOWED_LANDINGS: readonly EntryLanding[] = ["editor", "profiling", "settings", "task", "connection", "build", "storage"];

// 宽窄两种壳层里五区始终可达：窄幅只把 Agent 收为浮层，任务证据保留在底部。
// 页面/主题/目标切换以及证据打开返回都不丢草稿/焦点/布局；未选目标时可选操作零运营调用。
// 入口迁移只登记旧入口→新落点→原 commandId，不引入常驻工具箱或默认运营中心。
export class WorkbenchLayout {
    readonly #commands: readonly RegistryCommandRef[];
    readonly #entries: readonly MigratedEntry[];
    readonly #ports: OpsPorts;
    readonly #waveformAvailable: boolean;
    #snapshot: WorkbenchSnapshot;
    #previous: WorkbenchSnapshot | null = null;
    #evidenceOpen = false;

    constructor(options: {
        density: "wide" | "narrow";
        entries: readonly MigratedEntry[];
        commands: readonly RegistryCommandRef[];
        ports: OpsPorts;
        waveformService?: { readonly available: boolean };
    }) {
        this.#commands = Object.freeze([...options.commands]);
        this.#entries = Object.freeze([...options.entries]);
        this.#ports = options.ports;
        this.#waveformAvailable = options.waveformService?.available ?? false;
        this.#snapshot = Object.freeze({
            page: "workbench", theme: "system", target: null, draft: "", focus: "projects",
            density: options.density, agent: options.density === "wide" ? "docked" : "overlay",
        });
    }

    get snapshot(): WorkbenchSnapshot {
        return this.#snapshot;
    }

    // 五区（左工程/目标、中央代码/拓扑/波形/I/O、侧区 Agent、底部证据）在宽窄下都可达。
    regions(): readonly { readonly region: "projects" | "center" | "agent" | "evidence"; readonly reach: "docked" | "overlay" }[] {
        const agentReach = this.#snapshot.agent === "docked" ? "docked" as const : "overlay" as const;
        return Object.freeze([
            { region: "projects", reach: "docked" as const },
            { region: "center", reach: "docked" as const },
            { region: "agent", reach: agentReach },
            { region: "evidence", reach: "docked" as const },
        ]);
    }

    keyboardOrder(): readonly string[] {
        return Object.freeze(["projects", "center", "agent", "evidence"]);
    }

    setDraft(text: string): WorkbenchSnapshot {
        this.#snapshot = Object.freeze({ ...this.#snapshot, draft: text });
        return this.#snapshot;
    }

    focusRegion(focus: string): WorkbenchSnapshot {
        this.#snapshot = Object.freeze({ ...this.#snapshot, focus });
        return this.#snapshot;
    }

    selectTarget(target: string | null): WorkbenchSnapshot {
        this.#snapshot = Object.freeze({ ...this.#snapshot, target });
        return this.#snapshot;
    }

    switchPage(page: string): WorkbenchSnapshot {
        this.#snapshot = Object.freeze({ ...this.#snapshot, page });
        return this.#snapshot;
    }

    switchTheme(theme: string): WorkbenchSnapshot {
        this.#snapshot = Object.freeze({ ...this.#snapshot, theme });
        return this.#snapshot;
    }

    // 命令面板/键盘入口共用同一注册表投影；未知查询拒绝而不是猜一个命令。
    palette(query: string): { readonly state: "ok"; readonly commandIds: readonly string[] } | { readonly state: "not-found"; readonly query: string } {
        const matches = this.#commands
            .filter((command) => command.id === query || command.aliases?.includes(query))
            .map((command) => command.id);
        return matches.length > 0 ? { state: "ok", commandIds: Object.freeze(matches) } : { state: "not-found", query };
    }

    // 专业面板随当前对象展开；缺服务的面板只给可解释缺项，不伪造数据。
    expand(object: { readonly kind: "code" | "topology" | "waveform" | "io"; readonly id: string }): CenterPanel {
        if (object.kind === "waveform") {
            return this.#waveformAvailable
                ? Object.freeze({ panel: "waveform", state: "ready" })
                : Object.freeze({ panel: "waveform", state: "gap", reason: "波形服务未接入；面板只显示占位说明，不伪造采样数据。" });
        }
        return Object.freeze({ panel: object.kind, state: "ready" });
    }

    // 当前任务直接打开原始证据；返回时恢复打开前的页面/主题/目标/草稿/焦点/布局。
    openEvidence(taskId: string): { readonly state: "evidence"; readonly taskId: string; readonly source: "original" } {
        this.#previous = this.#snapshot;
        this.#evidenceOpen = true;
        return { state: "evidence", taskId, source: "original" };
    }

    back(): { readonly state: "restored"; readonly snapshot: WorkbenchSnapshot } {
        if (this.#evidenceOpen && this.#previous) {
            this.#snapshot = this.#previous;
            this.#previous = null;
            this.#evidenceOpen = false;
        }
        return { state: "restored", snapshot: this.#snapshot };
    }

    // 可选操作（格式化/环境检查/端口诊断/受控构建缓存清理）未选目标时拒绝且零运营调用。
    runOptional(action: keyof OpsPorts): { readonly state: "ran" } | { readonly state: "refused"; readonly reason: string } {
        if (this.#snapshot.target === null) {
            return { state: "refused", reason: "未选择目标；不发起运营调用。" };
        }
        this.#ports[action]();
        return { state: "ran" };
    }

    // 旧入口→新落点→原 commandId 的登记校验：不允许工具箱/运营中心落点，命令必须存在于注册表。
    validateMigration(): { readonly state: "ok"; readonly count: number } | { readonly state: "violations"; readonly violations: readonly string[] } {
        const known = new Set(this.#commands.map((command) => command.id));
        const violations: string[] = [];
        for (const entry of this.#entries) {
            if (!ALLOWED_LANDINGS.includes(entry.landing)) violations.push(`${entry.oldEntry}:未登记落点 ${entry.landing}`);
            if (!known.has(entry.commandId)) violations.push(`${entry.oldEntry}:commandId ${entry.commandId} 不在注册表`);
        }
        return violations.length > 0
            ? { state: "violations", violations: Object.freeze(violations) }
            : { state: "ok", count: this.#entries.length };
    }

    // 混合工程故障→Diff 审查→复验需要真实服务与指针证据；缺证据时只报受阻，不产出成功回执。
    reverify(): { readonly state: "blocked"; readonly reason: string } {
        return { state: "blocked", reason: "混合工程复验需要真实服务与指针证据；当前只显示受阻说明，不产出成功回执。" };
    }
}
