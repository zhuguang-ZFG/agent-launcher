// Fixed local fixture for the shell scaffold. No project, model-provider or device adapter exists yet.

export type ViewId = "system" | "code" | "waveform" | "io" | "profile" | "plan" | "review" | "memory";
export type SectionId = "project" | "tasks" | "evidence";
export type PaneId = "workspace" | "agent" | "evidence";

export interface Target {
    id: string;
    name: string;
    type: string;
    detail: string;
}

export interface Evidence {
    id: string;
    layer: string;
    result: "passed" | "failed" | "blocked";
    title: string;
    detail: string;
}

export const TARGETS: readonly Target[] = [
    { id: "system", name: "整条采集链路", type: "SYSTEM", detail: "4 个目标 · 3 条接口" },
    { id: "mcu", name: "sensor-node", type: "MCU", detail: "STM32H743 · FreeRTOS" },
    { id: "fpga", name: "capture-bridge", type: "FPGA", detail: "Artix-7 · SPI → AXI" },
    { id: "linux", name: "edge-gateway", type: "LINUX", detail: "Linux · 数据接收服务" },
    { id: "plc", name: "line-controller", type: "PLC", detail: "IEC 61131-3 · I/O 映射" },
];

export const VIEW_ORDER: readonly ViewId[] = ["system", "code", "waveform", "io", "profile", "plan", "review", "memory"];

export const VIEW_NAMES: Record<ViewId, string> = {
    system: "系统拓扑",
    code: "源码",
    waveform: "波形 / 时序",
    io: "I/O 映射",
    profile: "工程画像",
    plan: "任务计划",
    review: "变更审阅",
    memory: "经验候选",
};

export interface Step {
    id: string;
    label: string;
    state: "done" | "active" | "pending";
    view: ViewId;
}

export const STEPS: readonly Step[] = [
    { id: "profile", label: "工程画像", state: "done", view: "profile" },
    { id: "plan", label: "任务规划", state: "done", view: "plan" },
    { id: "execute", label: "受控执行", state: "done", view: "code" },
    { id: "layers", label: "分层验证", state: "done", view: "plan" },
    { id: "locate", label: "故障定位", state: "done", view: "system" },
    { id: "review", label: "修复复验", state: "active", view: "review" },
    { id: "memory", label: "经验确认", state: "pending", view: "memory" },
];

export const EVIDENCE: readonly Evidence[] = [
    { id: "E-01", layer: "静态检查", result: "passed", title: "接收路径检查完成", detail: "示例检查器 · 12 项规则" },
    { id: "E-02", layer: "离线回放", result: "failed", title: "37 / 1000 帧超时", detail: "固定夹具 run-042 · 8 ms 接收窗口" },
    { id: "E-03", layer: "设备 / 系统", result: "blocked", title: "尚无真实设备验证", detail: "缺实板、同步采集与现场条件" },
];

export interface Change {
    id: string;
    path: string;
    title: string;
    line: number;
    before: readonly string[];
    after: readonly string[];
}

export const CHANGES: readonly Change[] = [
    {
        id: "deadline",
        path: "gateway/src/frame_reader.c",
        title: "按完整帧计算接收截止时间",
        line: 81,
        before: ["    const uint32_t budget = 8;"],
        after: ["    const uint32_t budget = frame_budget_ms(frame);", "    // Bound the complete frame by protocol constraints.", "    if (budget == 0) return FRAME_INVALID;"],
    },
    {
        id: "trace",
        path: "gateway/src/trace.c",
        title: "在超时日志中保留 frame_id",
        line: 36,
        before: ["    log_timeout(elapsed_ms);"],
        after: ["    log_timeout(frame->id, elapsed_ms);", "    trace_frame_source(frame->source);"],
    },
];

export const PLAN_ROWS: readonly { label: string; value: string }[] = [
    { label: "故障现象", value: "采集链路偶发 8 ms 接收窗口超时，37 / 1000 帧丢失" },
    { label: "变更范围", value: "gateway/src/frame_reader.c · gateway/src/trace.c" },
    { label: "完成条件", value: "离线回放 1000 帧 0 超时；原始失败证据保留" },
    { label: "证据要求", value: "静态检查 + 离线回放 + 真实设备（当前阻塞）" },
    { label: "经验候选", value: "待复验通过后生成" },
];

export const AGENT_NOTES: readonly string[] = [
    "已定位：接收截止时间按首片段计算，完整帧在 8 ms 窗口内无法收齐。",
    "建议：见「变更审阅」中的两处修改，均由本地夹具提供，未经模型推断。",
    "证据：E-02 离线回放失败；E-03 真实设备验证仍阻塞。",
];

export const PROJECT = {
    code: "FIELDLINK",
    name: "FieldLink",
    subtitle: "混合采集系统 · 示例",
    taskId: "TASK-024",
    title: "定位采集链路的偶发超时",
    badge: "待审阅",
    badgeTone: "warning" as const,
    branch: "fix/frame-timeout",
    subject: "fixture-src-001",
};
