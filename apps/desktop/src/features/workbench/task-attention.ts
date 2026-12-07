export type TaskState = "running" | "waiting-approval" | "passed" | "failed" | "unknown" | "cancelled";

export interface TaskEntry {
    readonly id: string;
    readonly name: string;
    readonly state: TaskState;
    readonly read: boolean;
}

export interface AttentionPorts {
    readonly createApproval: () => void;
    readonly deviceCall: () => void;
}

export interface ApprovalView {
    readonly approvalId: string;
    readonly taskId: string;
    readonly state: "pending" | "invalidated";
    readonly windows: readonly string[];
}

export type GroupOutcome =
    | { readonly state: "passed" }
    | {
        readonly state: "not-passed";
        readonly failed: readonly string[];
        readonly waiting: readonly string[];
        readonly unknown: readonly string[];
        readonly unfinished: readonly string[];
    };

export interface TimeSegment {
    readonly id: string;
    readonly state: "valid" | "invalid" | "missing";
    readonly startMs: number;
    readonly endMs: number;
}

export interface TimelineProjection {
    readonly aligned: readonly { readonly id: string; readonly startMs: number; readonly endMs: number }[];
    readonly invalid: readonly string[];
    readonly missing: readonly string[];
}

// 导航、通知关闭与键盘返回永远不产生批准或设备动作；“需我处理”只看权威任务状态，
// 已读不解除待处理，单项通过不等于整组通过。
export class TaskAttention {
    readonly #tasks: readonly TaskEntry[];
    readonly #ports: AttentionPorts;
    readonly #approvals = new Map<string, { readonly taskId: string; readonly windows: Set<string> }>();
    #scope: readonly string[] = Object.freeze([]);
    #synced = true;

    constructor(options: { tasks: readonly TaskEntry[]; ports: AttentionPorts }) {
        this.#tasks = Object.freeze([...options.tasks]);
        this.#ports = options.ports;
    }

    get synced(): boolean {
        return this.#synced;
    }

    get ports(): AttentionPorts {
        return this.#ports;
    }

    get scope(): readonly string[] {
        return this.#scope;
    }

    needsMe(): readonly TaskEntry[] {
        return Object.freeze(this.#tasks.filter((task) => task.state === "waiting-approval"));
    }

    // 标记已读只记录阅读状态；“需我处理”由权威任务状态决定，已读不解除待处理。
    markRead(taskId: string): boolean {
        return this.#tasks.some((entry) => entry.id === taskId);
    }

    view(targetId: string): { readonly state: "view"; readonly targetId: string } | { readonly state: "unknown-target"; readonly targetId: string } {
        const task = this.#tasks.find((entry) => entry.id === targetId);
        if (!task) return { state: "unknown-target", targetId };
        return { state: "view", targetId };
    }

    // 冻结执行范围后查看任何第三目标都不改变范围；同名目标以 id 区分。
    freezeScope(targetIds: readonly string[]): readonly string[] {
        this.#scope = Object.freeze([...new Set(targetIds)]);
        return this.#scope;
    }

    openApproval(taskId: string, approvalId: string, window: string): ApprovalView {
        const record = this.#approvals.get(approvalId) ?? { taskId, windows: new Set<string>() };
        record.windows.add(window);
        this.#approvals.set(approvalId, record);
        return this.#approvalView(approvalId);
    }

    approvalsFor(window: string): readonly ApprovalView[] {
        return Object.freeze([...this.#approvals.keys()]
            .map((approvalId) => this.#approvalView(approvalId))
            .filter((approval) => approval.state === "pending" && approval.windows.includes(window)));
    }

    // 一个窗口解除批准会同时失效另一个窗口的条目；解除不触发新的批准或设备动作。
    dismissApproval(approvalId: string): ApprovalView | null {
        const record = this.#approvals.get(approvalId);
        if (!record) return null;
        record.windows.clear();
        this.#approvals.set(approvalId, { taskId: record.taskId, windows: new Set<string>() });
        return this.#approvalView(approvalId);
    }

    act(): { readonly state: "ok" } | { readonly state: "refused"; readonly reason: string } {
        if (!this.#synced) return { state: "refused", reason: "重连后尚未同步；请先完成同步再操作。" };
        return { state: "ok" };
    }

    reconnect(): void {
        this.#synced = false;
    }

    sync(): void {
        this.#synced = true;
    }

    closeNotification(approvalId: string): { readonly state: "closed" } {
        return { state: "closed" };
    }

    // 键盘返回工作台：选择与冻结范围保留，不产生新批准。
    back(): { readonly destination: "workbench"; readonly scope: readonly string[]; readonly createdApproval: false } {
        return { destination: "workbench", scope: this.#scope, createdApproval: false };
    }

    #approvalView(approvalId: string): ApprovalView {
        const record = this.#approvals.get(approvalId);
        const windows = record ? [...record.windows] : [];
        return Object.freeze({
            approvalId,
            taskId: record?.taskId ?? "",
            state: windows.length > 0 ? "pending" : "invalidated",
            windows: Object.freeze(windows),
        });
    }
}

export function groupOutcome(tasks: readonly TaskEntry[], ids: readonly string[]): GroupOutcome {
    const members = tasks.filter((task) => ids.includes(task.id));
    const failed = members.filter((task) => task.state === "failed").map((task) => task.id);
    const waiting = members.filter((task) => task.state === "waiting-approval").map((task) => task.id);
    const unknown = members.filter((task) => task.state === "unknown").map((task) => task.id);
    const unfinished = members.filter((task) => task.state === "running" || task.state === "cancelled").map((task) => task.id);
    if (failed.length + waiting.length + unknown.length + unfinished.length === 0 && members.length === ids.length) {
        return { state: "passed" };
    }
    return {
        state: "not-passed",
        failed: Object.freeze(failed), waiting: Object.freeze(waiting),
        unknown: Object.freeze(unknown), unfinished: Object.freeze(unfinished),
    };
}

// 跨时间域只投影有效段；失效与缺段单独列出，不猜对齐。
export function projectTimeline(segments: readonly TimeSegment[]): TimelineProjection {
    const aligned = segments
        .filter((segment) => segment.state === "valid" && Number.isFinite(segment.startMs) && Number.isFinite(segment.endMs) && segment.endMs > segment.startMs)
        .sort((left, right) => left.startMs - right.startMs)
        .map((segment) => Object.freeze({ id: segment.id, startMs: segment.startMs, endMs: segment.endMs }));
    const invalid = segments.filter((segment) => segment.state === "invalid").map((segment) => segment.id);
    const missing = segments.filter((segment) => segment.state === "missing").map((segment) => segment.id);
    const dropped = segments
        .filter((segment) => segment.state === "valid" && !(Number.isFinite(segment.startMs) && Number.isFinite(segment.endMs) && segment.endMs > segment.startMs))
        .map((segment) => segment.id);
    return Object.freeze({
        aligned: Object.freeze(aligned),
        invalid: Object.freeze([...invalid, ...dropped]),
        missing: Object.freeze(missing),
    });
}
