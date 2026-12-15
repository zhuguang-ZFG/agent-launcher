import { useEffect, useRef, useState } from "react";
import type { ReactNode } from "react";
import About from "./About";
import { AGENT_NOTES, CHANGES, EVIDENCE, PLAN_ROWS, PROJECT, STEPS, TARGETS, VIEW_NAMES, VIEW_ORDER } from "./model";
import type { PaneId, SectionId, ViewId } from "./model";
import { platformIdentity, hostStatus } from "./bridge";
import HostSummary from "./HostSummary";
import type { HostStatus, PlatformIdentity } from "./bridge";
import { DraftSession, type PromptSubmission } from "./features/agent/draft-store";
import iconLight from "./assets/icon-light.svg";
import iconDark from "./assets/icon-dark.svg";

type PatchStatus = "pending" | "accepted" | "rejected";

const EVIDENCE_LABELS: Record<string, string> = { passed: "模拟通过", failed: "模拟失败", blocked: "未执行" };
const EVIDENCE_SYMBOLS: Record<string, string> = { passed: "✓", failed: "×", blocked: "○" };
const TARGET_ICONS = ["◇", "M", "F", "L", "P"];

export default function App() {
    const [theme, setTheme] = useState<"light" | "dark">("light");
    const [layout, setLayout] = useState<"balanced" | "focus">("balanced");
    const [section, setSection] = useState<SectionId>("project");
    const [view, setView] = useState<ViewId>("system");
    const [target, setTarget] = useState("system");
    const [pane, setPane] = useState<PaneId>("workspace");
    const [composer] = useState(() => new DraftSession({ key: "preview" }));
    const [draft, setDraft] = useState("");
    const [messages, setMessages] = useState<PromptSubmission[]>([]);
    const [notice, setNotice] = useState("");
    const [patchStatus, setPatchStatus] = useState<PatchStatus>("pending");
    const [selectedChanges, setSelectedChanges] = useState<string[]>(CHANGES.map(change => change.id));
    const [identity, setIdentity] = useState<PlatformIdentity | null>(null);
    const [host, setHost] = useState<HostStatus>({ state: "checking" });
    const [probe, setProbe] = useState(0);
    const [commandsOpen, setCommandsOpen] = useState(false);
    const [commandFilter, setCommandFilter] = useState("");
    const dialogRef = useRef<HTMLDialogElement>(null);

    useEffect(() => {
        document.documentElement.dataset.theme = theme;
    }, [theme]);

    useEffect(() => {
        void platformIdentity().then(setIdentity);
    }, []);

    useEffect(() => {
        let active = true;
        const timer = window.setTimeout(async () => {
            const status = await hostStatus();
            if (active) setHost(status);
        }, 0);
        return () => { active = false; window.clearTimeout(timer); };
    }, [probe]);

    useEffect(() => {
        if (host.state !== "authenticated") return;
        // Each receipt is a point-in-time observation. Drop it before rechecking.
        const timer = window.setTimeout(() => {
            setHost({ state: "checking" });
            setProbe(n => n + 1);
        }, 30000);
        return () => window.clearTimeout(timer);
    }, [host]);

    useEffect(() => {
        if (!notice) return;
        const timer = window.setTimeout(() => setNotice(""), 2400);
        return () => window.clearTimeout(timer);
    }, [notice]);

    useEffect(() => {
        const onKey = (event: KeyboardEvent) => {
            if (event.ctrlKey && event.key.toLowerCase() === "k") {
                event.preventDefault();
                setCommandsOpen(open => !open);
            }
        };
        window.addEventListener("keydown", onKey);
        return () => window.removeEventListener("keydown", onKey);
    }, []);

    useEffect(() => {
        const dialog = dialogRef.current;
        if (!dialog) return;
        if (commandsOpen && !dialog.open) dialog.showModal();
        if (!commandsOpen && dialog.open) dialog.close();
    }, [commandsOpen]);

    const activeTarget = TARGETS.find(item => item.id === target) ?? TARGETS[0];
    const workspaceTitle = `${activeTarget.name} / ${VIEW_NAMES[view]} / ${PROJECT.subject}`;

    const announce = (text: string) => setNotice(text);

    // This preview acknowledges only the message React committed to this page.
    useEffect(() => {
        const committed = messages.at(-1);
        if (!committed) return;
        if (composer.accept(committed) === "accepted") setDraft(composer.text);
        setNotice("已记录到本页模拟对话，未连接模型。");
    }, [composer, messages]);

    const submitDraft = () => {
        if (!composer.text.trim()) return;
        const result = composer.submit();
        if (result.state === "frozen") setMessages(list => [...list, result.submission]);
    };

    const selectStep = (step: ViewId) => setView(step);

    const commandActions = [
        ...VIEW_ORDER.map(item => ({ label: `切换到 ${VIEW_NAMES[item]}`, run: () => setView(item) })),
        ...TARGETS.map(item => ({ label: `查看目标 ${item.name}`, run: () => setTarget(item.id) })),
        { label: "查看任务证据", run: () => { setSection("evidence"); setPane("evidence"); } },
        { label: "切换深浅主题", run: () => setTheme(current => (current === "light" ? "dark" : "light")) },
    ].filter(action => action.label.includes(commandFilter.trim()));

    return (
        <>
            <a id="skip-workspace" className="skip-link" href="#workspace">跳到工程内容</a>
            <header className="appbar">
                <About icon={theme === "dark" ? iconDark : iconLight} version={identity?.version} />
                <span className="prototype-label">壳层脚手架</span>
                <button className="command-trigger" aria-keyshortcuts="Control+K" onClick={() => setCommandsOpen(true)}>
                    <span aria-hidden="true">⌕</span> 跳转到工程、任务或证据 <kbd>Ctrl K</kbd>
                </button>
                <div className="app-actions">
                    <button className="icon-button" aria-label="切换专注布局" title="切换专注布局" onClick={() => setLayout(current => (current === "balanced" ? "focus" : "balanced"))}>▥</button>
                    <button className="icon-button" aria-label="切换深色主题" title="切换主题" onClick={() => setTheme(current => (current === "light" ? "dark" : "light"))}>◐</button>
                    <button className="icon-button" aria-label="说明" title="使用说明" onClick={() => announce("桌面仅查询 Host 状态。可从已绑定目录启动，或使用 --root 指定工作根的绝对路径。")}>?</button>
                </div>
            </header>

            <div className="fixture-banner">
                <span className="fixture-dot" aria-hidden="true" />
                <strong>本地示例</strong>
                <span>工程、Agent 回应和复验使用示例数据。桌面只读查询 Host，未连接模型或设备。</span>
            </div>

            <section className="taskbar" aria-labelledby="task-title">
                <div className="task-heading">
                    <div className="eyebrow"><span>{PROJECT.code} / 混合采集系统</span><span className="divider">/</span><span>{PROJECT.taskId}</span></div>
                    <div className="task-title-line"><h1 id="task-title">{PROJECT.title}</h1><span id="task-badge" className={`badge ${PROJECT.badgeTone}`}>{PROJECT.badge}</span></div>
                    <div className="task-context"><span className="branch">⑂ {PROJECT.branch}</span><span id="subject-label">{PROJECT.subject}</span><span>任务绑定：整条链路</span></div>
                </div>
                <div className="primary-area">
                    <button id="primary-action" className="button primary" onClick={() => setView("review")}>继续审阅变更</button>
                    <span className="primary-caption">仅操作本页模拟状态</span>
                </div>
            </section>

            <nav id="timeline" className="timeline" aria-label="工程任务流程">
                {STEPS.map((step, index) => (
                    <StepButton key={step.id} index={index} step={step} onClick={() => selectStep(step.view)} />
                ))}
            </nav>

            <nav className="mobile-tabs" aria-label="工作区域">
                <button id="pane-workspace" data-pane="workspace" aria-pressed={pane === "workspace"} onClick={() => setPane("workspace")}>工程</button>
                <button id="pane-agent" data-pane="agent" aria-pressed={pane === "agent"} onClick={() => setPane("agent")}>Agent</button>
                <button id="pane-evidence" data-pane="evidence" aria-pressed={pane === "evidence"} onClick={() => setPane("evidence")}>证据 <span id="evidence-count">{EVIDENCE.length}</span></button>
            </nav>

            <main className="shell" id="shell" data-pane={pane} data-layout={layout}>
                <aside className="sidebar" aria-label="工程与目标导航">
                    <nav className="main-nav" aria-label="主要导航">
                        <button data-section="project" className={section === "project" ? "active" : ""} onClick={() => { setSection("project"); setPane("workspace"); }}><span aria-hidden="true">▧</span>工程<span className="nav-count">1</span></button>
                        <button data-section="tasks" className={section === "tasks" ? "active" : ""} onClick={() => { setSection("tasks"); setView("plan"); setPane("workspace"); }}><span aria-hidden="true">☷</span>任务<span className="nav-count">1</span></button>
                        <button data-section="evidence" className={section === "evidence" ? "active" : ""} onClick={() => { setSection("evidence"); setPane("evidence"); }}><span aria-hidden="true">▤</span>证据<span className="nav-count" id="nav-evidence-count">{EVIDENCE.length}</span></button>
                    </nav>
                    <div className="sidebar-heading">当前工程<button className="text-button" onClick={() => setView("profile")}>画像 ↗</button></div>
                    <div className="project-name"><span className="project-symbol" aria-hidden="true">F</span><div><strong>{PROJECT.name}</strong><small>{PROJECT.subtitle}</small></div></div>
                    <div id="target-list" className="target-list">
                        {TARGETS.map((item, index) => (
                            <button key={item.id} className={`target ${target === item.id ? "selected" : ""}`} data-target={item.id} aria-pressed={target === item.id} onClick={() => setTarget(item.id)}>
                                <span className="target-icon" aria-hidden="true">{TARGET_ICONS[index]}</span>
                                <span><strong>{item.name}</strong><small>{item.detail}</small></span>
                                {item.id === "linux" ? <span className="target-warning" role="img" aria-label="存在超时记录">●</span> : null}
                            </button>
                        ))}
                    </div>
                    <div className="sidebar-heading files-heading">关联文件<span>{CHANGES.length + 1}</span></div>
                    <button id="file-frame-reader" className="file-link" data-document="frame_reader" onClick={() => { setView("code"); setPane("workspace"); }}><span className="file-type">C</span>frame_reader.c<span className="file-alert" role="img" aria-label="存在未决变更">●</span></button>
                    <button id="file-trace" className="file-link" data-document="trace" onClick={() => { setView("code"); setPane("workspace"); }}><span className="file-type">C</span>trace.c</button>
                    <button id="file-line-mapping" className="file-link" data-document="line_mapping" onClick={() => { setView("io"); setPane("workspace"); }}><span className="file-type">IO</span>line_mapping.csv</button>
                    <div className="sidebar-footer"><span className="environment-indicator" /><div><strong>离线设计环境</strong><small>无需模型与硬件连接</small></div></div>
                </aside>

                <section id="workspace" className="workspace" tabIndex={-1} aria-label="工程内容">
                    <nav id="view-tabs" className="view-tabs" aria-label="工程视图">
                        {VIEW_ORDER.map(item => (
                            <button key={item} data-view={item} className={view === item ? "active" : ""} aria-current={view === item ? "page" : "false"} onClick={() => setView(item)}>{VIEW_NAMES[item]}</button>
                        ))}
                    </nav>
                    <div className="context-strip"><button id="resource-navigation" className="text-button" aria-label="选择工程目标或关联文件" onClick={() => announce("工程导航由固定夹具提供：请从左侧目标与关联文件选择。")}>工程导航 ▾</button><span id="view-context">{workspaceTitle}</span></div>
                    <div id="canvas" className="canvas">
                        <Canvas view={view} patchStatus={patchStatus} selected={selectedChanges} onToggleChange={id => setSelectedChanges(list => (list.includes(id) ? list.filter(item => item !== id) : [...list, id]))} onDecide={status => { setPatchStatus(status); announce(status === "accepted" ? "已接受所选模拟变更；不写入实际文件。" : "已拒绝建议；源码对象未改变。"); }} onJump={setView} />
                    </div>
                </section>

                <aside className="agent-panel" aria-labelledby="agent-heading">
                    <header className="panel-heading"><h2 id="agent-heading"><span className="agent-mark" aria-hidden="true">✦</span> Agent 协作</h2><span className="subtle">固定示例</span></header>
                    <div className="agent-scroll" id="agent-scroll">
                        <div id="agent-content">
                            <div className="agent-intro"><strong>任务目标</strong><br />找到偶发超时的可验证原因，保留现场控制逻辑。</div>
                            <div className="agent-meta"><span className="agent-avatar" aria-hidden="true">✦</span><span><strong>工程 Agent</strong><small>预编写示例回应 · 未调用模型</small></span></div>
                            <div className="agent-copy">
                                <p><strong>{CHANGES.length} 个文件的建议已准备好，已选 {selectedChanges.length} 项。</strong>{CHANGES.map(change => change.title).join("；")}。</p>
                                <p>仅列出当前源码尚未包含的改动。接受后会创建新的模拟源码对象；拒绝会保留现有状态。</p>
                            </div>
                            <ul className="agent-checks">
                                {AGENT_NOTES.map(note => <li key={note}><span className="pending-icon">◷</span>{note}</li>)}
                            </ul>
                            <div className="agent-note">这是待验证假设。时间相关性不等于硬件根因，旧失败会保留。</div>
                            <button className="text-button agent-link" onClick={() => setView("plan")}>查看任务范围与完成条件 ↗</button>
                            <div className="agent-collaboration"><span className="mini-avatar">R</span><span>审阅角色 · 示例计划</span><span style={{ marginLeft: "auto" }}>独立复验</span></div>
                        </div>
                        <div id="messages">
                            {messages.map((message, index) => (
                                <div className="chat-message" key={index}><small>你 · 本页输入</small>{message.text}</div>
                            ))}
                        </div>
                    </div>
                    <form className="composer" onSubmit={event => { event.preventDefault(); submitDraft(); }}>
                        <label htmlFor="agent-draft">补充任务上下文</label>
                        <textarea id="agent-draft" rows={3} placeholder="例如：先核对时钟，不修改 PLC 输出…" spellCheck={false} value={draft}
                            onCompositionStart={() => composer.beginComposition()}
                            onCompositionEnd={() => composer.endComposition()}
                            onChange={event => {
                                composer.edit({ text: event.currentTarget.value });
                                setDraft(composer.text);
                            }}
                            onKeyDown={event => {
                                if (event.nativeEvent.isComposing || composer.composing || event.repeat) return;
                                if (event.ctrlKey && event.key === "Enter") {
                                    event.preventDefault();
                                    submitDraft();
                                }
                            }} />
                        <div className="composer-footer"><span id="draft-status">本页草稿 · Ctrl Enter 提交</span><button className="send-button" id="send-draft" type="submit" aria-label="提交到本页模拟对话" aria-keyshortcuts="Control+Enter">↑</button></div>
                    </form>
                </aside>

                <section id="evidence-panel" className="evidence-panel" aria-labelledby="evidence-heading">
                    <header className="panel-heading evidence-heading"><h2 id="evidence-heading">任务证据 <span id="evidence-total" className="count">{EVIDENCE.length}</span></h2><div className="evidence-legend"><span><i className="legend-dot fail" />原始失败保留</span><span>所有结果：模拟夹具</span></div></header>
                    <div id="evidence-list" className="evidence-list">
                        {EVIDENCE.map(item => (
                            <button key={item.id} className="evidence-row" data-evidence={item.id} aria-label={`${item.id} ${EVIDENCE_LABELS[item.result]} ${item.title} 执行目标整条采集链路 ${PROJECT.subject}`} onClick={() => announce(`${item.id} · ${EVIDENCE_LABELS[item.result]} · 夹具证据，尚不可打开时序。`)}>
                                <span className={`evidence-state ${item.result}`}>{EVIDENCE_SYMBOLS[item.result]} {EVIDENCE_LABELS[item.result]}</span>
                                <span className="evidence-title">{item.title}<small className="evidence-target">执行目标：整条采集链路</small></span>
                                <span className="evidence-subject">{PROJECT.subject}</span>
                                <span className="evidence-layer">{item.layer}</span>
                                <span className="subtle">↗</span>
                            </button>
                        ))}
                    </div>
                </section>
            </main>

            <footer className="statusbar">
                <HostSummary host={host} />
                <span id="status-context">{identity ? identity.product + " " + identity.version : "正在读取壳层标识…"}</span>
                {host.state !== "preview" && <button disabled={host.state === "checking"} onClick={() => {
                    setHost({ state: "checking" });
                    setProbe(n => n + 1);
                }}>{host.state === "authenticated" ? "刷新 Host 状态" : "重试连接"}</button>}
            </footer>

            <div id="notice" className="toast" role="status" aria-live="polite" hidden={!notice}>{notice}</div>

            <dialog id="dialog" aria-labelledby="dialog-title" ref={dialogRef} onCancel={() => setCommandsOpen(false)}>
                <div className="dialog-header"><h2 id="dialog-title">跳转到工程、任务或证据</h2><button className="icon-button" aria-label="关闭对话框" onClick={() => setCommandsOpen(false)}>×</button></div>
                <div id="dialog-body">
                    <input id="command-filter" name="command-filter" autoFocus placeholder="输入关键词过滤…" value={commandFilter} onChange={event => setCommandFilter(event.target.value)} />
                    <div className="command-list">
                        {commandActions.map(action => (
                            <button key={action.label} className="text-button" onClick={() => { action.run(); setCommandsOpen(false); }}>{action.label}</button>
                        ))}
                        {commandActions.length === 0 ? <p className="subtle">没有匹配的命令。</p> : null}
                    </div>
                </div>
            </dialog>
        </>
    );
}

function StepButton({ index, step, onClick }: { index: number; step: (typeof STEPS)[number]; onClick: () => void }) {
    const active = step.state === "active";
    return (
        <>
            {index ? <span className="step-link" aria-hidden="true">›</span> : null}
            <button data-step={index} className={active ? "active" : ""} aria-current={active ? "step" : undefined} title="固定夹具：步骤仅切换视图" onClick={onClick}>
                <span className="step-number">{index + 1}</span>{step.label}
            </button>
        </>
    );
}

interface CanvasProps {
    view: ViewId;
    patchStatus: PatchStatus;
    selected: string[];
    onToggleChange: (id: string) => void;
    onDecide: (status: PatchStatus) => void;
    onJump: (view: ViewId) => void;
}

function Canvas({ view, patchStatus, selected, onToggleChange, onDecide, onJump }: CanvasProps) {
    switch (view) {
        case "system": return <SystemView />;
        case "code": return <CodeView />;
        case "waveform": return <WaveformView />;
        case "io": return <IoView />;
        case "profile": return <ProfileView onJump={onJump} />;
        case "plan": return <PlanView />;
        case "review": return <ReviewView status={patchStatus} selected={selected} onToggle={onToggleChange} onDecide={onDecide} />;
        case "memory": return <MemoryView />;
    }
}

function CanvasHeader({ kicker, title, description, badge }: { kicker: string; title: string; description: string; badge?: ReactNode }) {
    return <div className="canvas-header"><div><div className="section-label">{kicker}</div><h2>{title}</h2><p>{description}</p></div>{badge}</div>;
}

function SystemView() {
    const names = ["传感器节点", "采集桥接", "边缘网关", "产线控制器"];
    const parts = ["STM32H743", "Artix-7", "Linux Gateway", "PLC / IEC 61131-3"];
    return (
        <>
            <CanvasHeader kicker="整条链路" title="从信号到动作，看见整条链路" description="同一任务里关联代码、接口与证据。选择节点可查看目标上下文。" badge={<span className="badge neutral">示例工程</span>} />
            <div className="diagram">
                <div className="node-row">
                    {TARGETS.slice(1).map((item, index) => (
                        <span key={item.id} style={{ display: "contents" }}>
                            {index ? <span className="node-connector" aria-hidden="true">→</span> : null}
                            <button className={`system-node ${item.id === "linux" ? "problem" : ""}`} data-target={item.id}>
                                <span className="node-type">{item.type}<i /></span><strong>{names[index]}</strong><small>{parts[index]}</small>
                            </button>
                        </span>
                    ))}
                </div>
                <div className="link-labels"><span>SPI · 24 MHz</span><span>AXI → UDP</span><span>Modbus TCP · 只读映射</span></div>
            </div>
            <div className="diagram-caption">◇ 4 个目标 · 3 条接口 <span>整条链路</span></div>
            <div className="finding"><span className="finding-symbol">!</span><div><h3>边缘网关：1000 帧中有 37 帧接收超时</h3><p>固定回放 run-042 · frame_reader.c:84 · 接收窗口 8 ms</p></div></div>
            <div className="analysis-grid">
                <div className="analysis-column"><h3><span className="claim-mark" />已有观察 · 模拟夹具</h3><p>部分完整帧在 8 ms 截止后到达；网关在原窗口内结束等待。原始失败保留在证据区。</p></div>
                <div className="analysis-column"><h3><span className="claim-mark hypothesis" />尚待验证</h3><p>MCU 与 Linux 时钟偏差为 ±2.4 ms，无法据此证明跨设备因果；实际板卡尚未连接。</p></div>
            </div>
        </>
    );
}

function ProfileView({ onJump }: { onJump: (view: ViewId) => void }) {
    return (
        <>
            <CanvasHeader kicker="工程画像" title="先知道工程里有什么" description="画像来自固定示例元数据；识别、推断和未知分别呈现。" />
            <table className="info-table">
                <thead><tr><th>对象</th><th>工程画像</th><th>确定程度</th></tr></thead>
                <tbody>
                    <tr><td>MCU</td><td>STM32H743 / FreeRTOS<br />SPI 采样与帧编号</td><td>示例声明</td></tr>
                    <tr><td>FPGA</td><td>Artix-7 / Verilog<br />采集缓存与 AXI 桥接</td><td>示例声明</td></tr>
                    <tr><td>Linux</td><td>接收服务 / C<br />8 ms 超时策略</td><td>夹具已知</td></tr>
                    <tr><td>PLC</td><td>IEC 61131-3 / I/O 映射<br />控制器型号未提供</td><td>型号未知</td></tr>
                    <tr><td>时钟关系</td><td>MCU ↔ Linux 偏差 ±2.4 ms</td><td>示例误差，不可比绝对时间</td></tr>
                    <tr><td>工具与许可</td><td>真实工具链、FPGA 厂商许可、现场设备</td><td>未检测 / 未连接</td></tr>
                </tbody>
            </table>
            <div className="callout info">当前可继续：浏览示例工程、定位固定故障、审阅模拟变更、回放夹具。真实能力需后续服务与设备验收。</div>
            <button className="button" onClick={() => onJump("plan")}>查看这次任务计划 →</button>
        </>
    );
}

function PlanView() {
    const statuses = ["已关联 · 示例", "待审阅", "待复验", "受阻", "待生成"];
    const steps = [
        { title: "关联故障与接收路径", copy: "检查 frame_id、截止时间与波形；明确时钟误差。" },
        { title: "审阅最小修复", copy: "预览逐文件 Diff，允许选择子集或拒绝。原始失败不覆盖。" },
        { title: "在新源码对象上复验", copy: "固定 1000 帧回放；失败仍保留，可取消并重新运行。" },
        { title: "补齐现场验证", copy: "需要实际板卡、同步采集与安全现场条件。" },
        { title: "确认可复用经验", copy: "限定适用版本、证据与共享范围；确认前仅为候选。" },
    ];
    return (
        <>
            <CanvasHeader kicker={`任务 ${PROJECT.taskId}`} title="只做与这次超时有关的事" description="任务固定绑定整条链路与原始失败；浏览其他目标不会重新绑定执行对象。" />
            <ol className="plan-list">
                {steps.map((step, index) => (
                    <li key={step.title}><span className="plan-number">{String(index + 1).padStart(2, "0")}</span><div><h3>{step.title}</h3><p>{step.copy}</p></div><span className="badge neutral">{index === 3 ? "受阻" : statuses[index]}</span></li>
                ))}
            </ol>
            <table className="info-table">
                <thead><tr><th>计划字段</th><th>固定夹具</th></tr></thead>
                <tbody>{PLAN_ROWS.map(row => <tr key={row.label}><td>{row.label}</td><td>{row.value}</td></tr>)}</tbody>
            </table>
        </>
    );
}

function CodeView() {
    const lines: Array<[number, string, string]> = [
        [78, "// Wait for the complete frame, not the first fragment.", ""],
        [79, "int receive_frame(frame_t *frame) {", ""],
        [80, "    const uint32_t start = monotonic_ms();", ""],
        [81, "    const uint32_t budget = frame_budget_ms(frame);", "highlight"],
        [82, "    // Bound the complete frame by protocol constraints.", ""],
        [83, "    if (budget == 0) return FRAME_INVALID;", ""],
        [84, "    while (!frame_complete(frame)) {", ""],
        [85, "        if (monotonic_ms() - start >= budget)", "highlight"],
        [86, "            return FRAME_TIMEOUT;", ""],
        [87, "        receive_fragment(frame);", ""],
        [88, "    }", ""],
        [89, "    return FRAME_OK;", ""],
    ];
    return (
        <>
            <CanvasHeader kicker="源码" title="frame_reader.c" description={`gateway/src · ${PROJECT.subject} · 当前模拟源码`} />
            <pre className="code-block">
                {lines.map(([number, text, tone]) => (
                    <span className={`code-line ${tone}`} key={number}><span className="line-number">{number}</span>{text}</span>
                ))}
            </pre>
            <div className="finding"><span className="finding-symbol">◇</span><div><h3>接收路径：完整帧预算与零预算保护</h3><p>源码与批准 Diff 共用同一固定内容。此示例不代表真实实现或边界测试已交付。</p></div></div>
        </>
    );
}

function WaveformView() {
    return (
        <>
            <CanvasHeader kicker="诊断 · E-02" title="完整帧晚于接收截止时间" description={`${PROJECT.subject} · 当前对象 · 执行目标：整条采集链路 / 事件资源：Linux`} badge={<span className="badge warning">37 次模拟超时</span>} />
            <div className="waveform">
                <svg viewBox="0 0 560 220" role="img" aria-labelledby="wave-title wave-desc">
                    <title id="wave-title">固定夹具模拟接收时序</title>
                    <desc id="wave-desc">在网关时钟上，完整帧约 9.6 毫秒到达，晚于 8 毫秒截止。MCU 与网关时钟不确定度正负 2.4 毫秒，不能直接归因。</desc>
                    <rect x="386" y="27" width="70" height="160" className="region" />
                    <path d="M106 28V190M176 28V190M246 28V190M316 28V190M386 28V190M456 28V190M526 28V190M106 70H535M106 125H535M106 180H535" className="gridline" />
                    <text x="106" y="16">0 ms</text><text x="238" y="16">4 ms</text><text x="378" y="16">8 ms</text><text x="512" y="16">12 ms</text>
                    <text x="6" y="57">RX fragments</text><text x="6" y="112">Frame complete</text><text x="6" y="167">Timeout</text>
                    <path d="M106 63H135V42H157V63H208V42H231V63H286V42H309V63H428V42H452V63H535" className="signal" />
                    <path d="M106 118H442V97H466V118H535" className="signal" />
                    <path d="M106 173H386V152H410V173H535" className="signal fault-signal" />
                    <path d="M386 25V191" className="deadline" /><text x="365" y="211" className="fault-text">8 ms 截止</text><text x="433" y="88">9.6 ms</text>
                </svg>
            </div>
            <div className="waveform-legend"><span><i />网关本地事件 · 模拟</span><span><i className="amber" />截止线 / 超过截止时间区间</span></div>
            <div className="callout">时钟不确定性：MCU ↔ Linux 偏差 ±2.4 ms。不能仅靠时间重合断言 FPGA 或 MCU 是根因。</div>
        </>
    );
}

function IoView() {
    return (
        <>
            <CanvasHeader kicker="I/O 映射" title="只读映射，保留现场边界" description="映射用于解释数据如何进入控制逻辑；当前示例没有任何设备输出动作。" badge={<span className="badge neutral">未连接</span>} />
            <table className="info-table">
                <thead><tr><th>源信号</th><th>目标映射</th><th>当前含义</th></tr></thead>
                <tbody>
                    <tr><td>frame.valid</td><td>%IX0.0 / DataReady</td><td>完整帧已接收 · 示例</td></tr>
                    <tr><td>sensor.value</td><td>%IW2 / ProcessValue</td><td>原始量 → 工程量 · 示例</td></tr>
                    <tr><td>gateway.timeout</td><td>%IX0.1 / LinkFault</td><td>接收超时告警 · 示例</td></tr>
                    <tr><td>line.interlock</td><td>安全逻辑，未载入</td><td>需要现场资料</td></tr>
                </tbody>
            </table>
            <div className="callout">在线修改、强制输出和安全逻辑变更不属于本任务。真实操作需要独立授权、现场人员与设备状态核对。</div>
        </>
    );
}

function ReviewView({ status, selected, onToggle, onDecide }: { status: PatchStatus; selected: string[]; onToggle: (id: string) => void; onDecide: (status: PatchStatus) => void }) {
    const pending = status === "pending";
    const badge = pending ? "待确认" : status === "accepted" ? "已接受模拟变更" : "已拒绝";
    const tone = pending ? "warning" : "neutral";
    const diffLines = (change: (typeof CHANGES)[number]): Array<[number, string, string]> => [
        ...change.before.map((line, index) => [change.line + index, `− ${line.trimStart()}`, "code-removed"] as [number, string, string]),
        ...change.after.map((line, index) => [change.line + index, `+ ${line.trimStart()}`, "code-added"] as [number, string, string]),
    ];
    return (
        <>
            <CanvasHeader kicker="变更审阅 · P-01" title="审阅变更，再决定是否采用" description={`预览对象 ${PROJECT.subject} · 当前对象 ${PROJECT.subject}`} badge={<span className={`badge ${tone}`}>{badge}</span>} />
            <p className="subtle">可选择变更子集。接收窗口修复与诊断日志各自独立；仅添加日志不会修复超时。</p>
            {CHANGES.map(change => (
                <section className="review-item" key={change.id}>
                    <label className="review-item-header">
                        <input type="checkbox" id={`change-${change.id}`} name={`change-${change.id}`} data-change={change.id} checked={selected.includes(change.id)} disabled={!pending} onChange={() => onToggle(change.id)} aria-label={`选择 ${change.title}`} />
                        <code>{change.path}</code>
                        <span className="diff-count"><span>+{change.after.length}</span><span>−{change.before.length}</span></span>
                    </label>
                    <pre className="code-block">
                        {diffLines(change).map(([number, text, toneName]) => (
                            <span className={`code-line ${toneName}`} key={`${change.id}-${number}-${text}`}><span className="line-number">{number}</span>{text}</span>
                        ))}
                    </pre>
                </section>
            ))}
            {pending ? (
                <div className="review-actions">
                    <button className="button primary" onClick={() => onDecide("accepted")}>接受所选模拟变更</button>
                    <button className="button" onClick={() => onDecide("rejected")}>拒绝建议</button>
                    <span className="subtle">不写入实际文件</span>
                </div>
            ) : (
                <div className="callout info">
                    {status === "accepted" ? "已创建新的模拟源码对象。旧证据保留并标记不适用，下一步复验当前对象。" : "拒绝已记录。源码对象与原始失败证据保持原状，可再次打开建议。"}
                </div>
            )}
        </>
    );
}

function MemoryView() {
    return (
        <>
            <CanvasHeader kicker="经验候选" title="复验通过前只是候选" description="经验候选限定适用版本、证据与共享范围；确认前不会保存。" />
            <div className="callout info">当前任务尚未通过复验，没有可确认的经验候选。此处仅展示空态语义。</div>
        </>
    );
}
