import { useEffect, useRef, useState } from "react";
import About from "./About";
import HostSummary from "./HostSummary";
import ModelConfig from "./ModelConfig";
import { hostStatus, inTauri, pickProject, platformIdentity, sendPrompt } from "./bridge";
import type { AgentReply, HostStatus, ProjectPick } from "./bridge";
import { DraftSession } from "./features/agent/draft-store";
import iconLight from "./assets/icon-light.svg";
import iconDark from "./assets/icon-dark.svg";

type Project = Extract<ProjectPick, { state: "selected" }>;
type Turn = { question: string; answer: string };
const failures = {
    unavailable: "无法启动 Agent，请检查安装包和模型配置。",
    managed: "此工程由 Host 管理，请在原会话中继续。",
    busy: "Agent 正在处理其他请求。",
    stale: "工程或模型已变化，请重新选择工程。",
    failed: "Agent 未能完成任务，请检查模型连接。",
    unknown: "无法确认上次请求的结果。请先核对会话，避免重复发送。",
    "too-long": "任务内容过长，请缩短后再发送。",
} satisfies Record<Exclude<AgentReply["state"], "answered">, string>;

export default function App() {
    const [dark, setDark] = useState(false);
    const [version, setVersion] = useState<string>();
    const [host, setHost] = useState<HostStatus>({ state: "checking" });
    const [probe, setProbe] = useState(0);
    const [project, setProject] = useState<Project>();
    const [turns, setTurns] = useState<Turn[]>([]);
    const [draft, setDraft] = useState("");
    const [pending, setPending] = useState("");
    const [picking, setPicking] = useState(false);
    const [problem, setProblem] = useState("");
    const [blocked, setBlocked] = useState(false);
    const [modelsOpen, setModelsOpen] = useState(false);
    const [sidebarOpen, setSidebarOpen] = useState(false);
    const [composer] = useState(() => new DraftSession({ key: "agent" }));
    const input = useRef<HTMLTextAreaElement>(null);
    const latest = useRef<HTMLElement>(null);

    useEffect(() => {
        document.documentElement.dataset.theme = dark ? "dark" : "light";
    }, [dark]);

    useEffect(() => {
        void platformIdentity().then(identity => setVersion(identity.version));
    }, []);

    useEffect(() => {
        let active = true;
        const timer = window.setTimeout(async () => {
            const status = await hostStatus();
            if (active) setHost(status);
        }, 0);
        return () => { active = false; window.clearTimeout(timer); };
    }, [probe]);

    const refresh = () => {
        setHost({ state: "checking" });
        setProbe(n => n + 1);
    };

    useEffect(() => {
        if (host.state !== "authenticated") return;
        const timer = window.setTimeout(refresh, 30000);
        return () => window.clearTimeout(timer);
    }, [host]);

    useEffect(() => {
        latest.current?.scrollIntoView({ block: "start" });
    }, [pending, turns]);

    const choose = async () => {
        if (pending || picking || composer.composing) return;
        setPicking(true);
        const result = await pickProject();
        setPicking(false);
        if (result.state === "cancelled") return;
        if (result.state !== "selected") {
            setBlocked(true);
            setProblem(result.state === "unavailable" ? "无法打开文件夹，请重新选择工程。" : failures[result.state]);
            return;
        }
        if (project?.project !== result.project) setTurns([]);
        setProject(result);
        setSidebarOpen(false);
        setBlocked(false);
        setProblem("");
        input.current?.focus();
    };

    const ready = !blocked && !pending && !picking && !!project?.model && !!draft.trim();
    const submit = async () => {
        if (!ready || !project) return;
        const frozen = composer.submit();
        if (frozen.state !== "frozen") return;
        const { submission } = frozen;
        setPending(submission.text);
        setProblem("");
        const reply = await sendPrompt(project.project, submission.text);
        setPending("");
        if (reply.state === "answered") {
            setTurns(history => [...history, { question: submission.text, answer: reply.text }]);
            composer.accept(submission);
            setDraft(composer.text);
        } else {
            composer.reject(submission);
            setBlocked(["unknown", "stale", "managed", "unavailable"].includes(reply.state));
            setProblem(failures[reply.state]);
        }
    };

    const themeLabel = dark ? "切换浅色主题" : "切换深色主题";
    const started = turns.length > 0 || !!pending;
    const name = project?.path.split(/[\\/]/).pop() || project?.path;
    const modelLabel = project?.model ?? "未配置模型";
    const statusText = host.state === "authenticated" ? `Host 已认证 · ${host.sessions} 个会话` :
        host.state === "checking" ? "正在连接 Host…" : host.state === "preview" ? "浏览器预览" : "Host 未连接";

    const composerForm = (
        <form className="composer" onSubmit={event => { event.preventDefault(); void submit(); }}>
            <div className="composer-context">
                <button className="folder" type="button" disabled={!!pending || picking || !inTauri}
                    title={project?.path ?? "选择工程"} onClick={choose}>
                    <i aria-hidden="true">&#xE8B7;</i>
                    <span>{picking ? "正在选择…" : name ?? "选择工程"}</span>
                    <i aria-hidden="true">&#xE70D;</i>
                </button>
                <span className="model" title={modelLabel}>{modelLabel}</span>
            </div>
            <textarea ref={input} id="agent-draft" aria-label="任务描述" rows={3} spellCheck={false}
                placeholder={started ? "继续提问…" : "描述你的任务…"}
                value={pending ? "" : draft} readOnly={!!pending}
                onCompositionStart={() => composer.beginComposition()}
                onCompositionEnd={() => composer.endComposition()}
                onChange={event => {
                    composer.edit({ text: event.currentTarget.value });
                    setDraft(composer.text);
                    if (!blocked) setProblem("");
                }}
                onKeyDown={event => {
                    if (event.nativeEvent.isComposing || composer.composing) return;
                    if (event.key === "Enter" && !event.shiftKey && !event.altKey) {
                        event.preventDefault();
                        if (!event.repeat) void submit();
                    }
                }} />
            <div className="composer-toolbar">
                <span className="composer-hint">{project ? (project.model ? "已就绪" : "需要配置模型") : "选择工程后开始对话"}</span>
                <button className="send" id="send-draft" type="submit" disabled={!ready}
                    title={project ? "发送" : "请先选择工程"} aria-label="发送">
                    <i aria-hidden="true">&#xE74A;</i>
                </button>
            </div>
        </form>
    );

    return (
        <div className="app-shell">
            <aside className={sidebarOpen ? "workspace-sidebar open" : "workspace-sidebar"} aria-label="工作区侧栏">
                <div className="sidebar-brand-row">
                    <About icon={dark ? iconDark : iconLight} version={version} />
                    <button className="icon-button sidebar-close" aria-label="关闭侧栏" title="关闭侧栏" type="button"
                        onClick={() => setSidebarOpen(false)}>
                        <i aria-hidden="true">&#xE711;</i>
                    </button>
                </div>
                <nav className="sidebar-primary" aria-label="主导航">
                    <button className="sidebar-nav-item primary" type="button"
                        disabled={!!pending || picking || !inTauri} onClick={choose}>
                        <i aria-hidden="true">&#xE710;</i>
                        <span>新任务</span>
                    </button>
                </nav>
                <div className="sidebar-section">
                    <div className="sidebar-section-head">
                        <span>项目</span>
                        <span className="sidebar-count">{project ? 1 : 0}</span>
                    </div>
                    {project ? (
                        <button className="project-row active" type="button" title={project.path} onClick={choose}
                            disabled={!!pending || picking}>
                            <i aria-hidden="true">&#xE8B7;</i>
                            <span className="project-row-name">{name}</span>
                            <i className="project-row-more" aria-hidden="true">&#xE712;</i>
                        </button>
                    ) : (
                        <div className="sidebar-empty">选择一个工程开始</div>
                    )}
                </div>
                <div className="sidebar-section sidebar-tasks">
                    <div className="sidebar-section-head">
                        <span>会话</span>
                        <span className="sidebar-count">{turns.length + (pending ? 1 : 0)}</span>
                    </div>
                    {turns.length === 0 && !pending ? (
                        <div className="sidebar-empty">暂无对话</div>
                    ) : (
                        <div className="task-list">
                            {turns.map((turn, index) => (
                                <button key={index} className="task-row" type="button" title={turn.question}
                                    onClick={() => input.current?.focus()}>
                                    <i aria-hidden="true">&#xE8F2;</i>
                                    <span>{turn.question}</span>
                                </button>
                            ))}
                            {pending && (
                                <div className="task-row pending">
                                    <i aria-hidden="true">&#xE8F2;</i>
                                    <span>{pending}</span>
                                </div>
                            )}
                        </div>
                    )}
                </div>
                <div className="sidebar-spacer" />
                <div className="sidebar-footer">
                    <div className="sidebar-status" title={statusText}>
                        <span className={`status-dot ${host.state}`} aria-hidden="true" />
                        <span>{statusText}</span>
                    </div>
                    <div className="sidebar-version">{version ? `Embit v${version}` : "Embit"}</div>
                </div>
            </aside>
            <div className="workspace-main">
                <header className="appbar">
                    <button className="icon-button sidebar-toggle" aria-label="切换侧栏" title="切换侧栏" type="button"
                        onClick={() => setSidebarOpen(open => !open)}>
                        <i aria-hidden="true">&#xE700;</i>
                    </button>
                    <div className="workspace-heading">
                        <span className="workspace-title">{name ?? "新任务"}</span>
                        {project && <span className="workspace-subtitle" title={project.path}>{project.path}</span>}
                    </div>
                    <div className="appbar-actions">
                        <button className="icon-button" aria-label={themeLabel} title={themeLabel}
                            type="button" onClick={() => setDark(!dark)}>
                            <i aria-hidden="true">{dark ? "\uE706" : "\uE708"}</i>
                        </button>
                        <button className="icon-button" aria-label="连接状态" title="连接状态" type="button"
                            popoverTarget="connection">
                            <i aria-hidden="true">&#xE774;</i>
                        </button>
                        <button className="icon-button" aria-label="模型配置" title="模型配置" type="button"
                            onClick={() => setModelsOpen(true)}>
                            <i aria-hidden="true">&#xE713;</i>
                        </button>
                    </div>
                    <aside id="connection" popover="auto" aria-label="连接状态">
                        <HostSummary host={host} />
                        {host.state !== "preview" && <button disabled={host.state === "checking"} onClick={refresh}>
                            {host.state === "authenticated" ? "刷新 Host 状态" : "重试连接"}
                        </button>}
                    </aside>
                </header>
                <main className={started ? "conversation" : "start"}>
                    {started ? (
                        <section className="history" role="log" aria-label="对话">
                            {turns.map(({ question, answer }, index) => (
                                <article key={index} ref={index === turns.length - 1 && !pending ? latest : undefined}>
                                    <div className="turn-user">
                                        <p className="question">{question}</p>
                                    </div>
                                    <div className="turn-assistant">
                                        <div className="assistant-mark" aria-hidden="true">E</div>
                                        <p className="answer">{answer}</p>
                                    </div>
                                </article>
                            ))}
                            {pending && (
                                <article ref={latest}>
                                    <div className="turn-user">
                                        <p className="question">{pending}</p>
                                    </div>
                                    <div className="turn-assistant">
                                        <div className="assistant-mark" aria-hidden="true">E</div>
                                        <p className="answer" role="status">正在处理…</p>
                                    </div>
                                </article>
                            )}
                        </section>
                    ) : (
                        <section className="draft-home">
                            <h1>想让 Embit 做什么？</h1>
                            <div className="draft-composer">{composerForm}</div>
                        </section>
                    )}
                    {started && <div className="conversation-composer">{composerForm}</div>}
                    <div role="status" className="problem">
                        {problem || (project && !project.model ? "未设置默认模型，请配置后重新选择工程。" :
                            !inTauri ? "请在桌面应用中选择工程。" : "")}
                    </div>
                </main>
                {modelsOpen && <ModelConfig onClose={() => setModelsOpen(false)} />}
            </div>
        </div>
    );
}
