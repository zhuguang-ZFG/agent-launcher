import { useEffect, useRef, useState } from "react";
import About from "./About";
import HostSummary from "./HostSummary";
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
    return (
        <>
            <header className="appbar">
                <About icon={dark ? iconDark : iconLight} version={version} />
                <button className="icon-button" aria-label={themeLabel} title={themeLabel} onClick={() => setDark(!dark)}>
                    <i aria-hidden="true">{dark ? "\uE706" : "\uE708"}</i>
                </button>
                <button className="icon-button" aria-label="连接状态" title="连接状态" popoverTarget="connection">
                    <i aria-hidden="true">&#xE774;</i>
                </button>
                <aside id="connection" popover="auto" aria-label="连接状态">
                    <HostSummary host={host} />
                    {host.state !== "preview" && <button disabled={host.state === "checking"} onClick={refresh}>
                        {host.state === "authenticated" ? "刷新 Host 状态" : "重试连接"}
                    </button>}
                </aside>
            </header>
            <main className={started ? "conversation" : "start"}>
                {started ? <section className="history" role="log" aria-label="对话">
                    {turns.map(({ question, answer }, index) => (
                        <article key={index} ref={index === turns.length - 1 && !pending ? latest : undefined}>
                            <p className="question">{question}</p>
                            <p>{answer}</p>
                        </article>
                    ))}
                    {pending && <article ref={latest}>
                        <p className="question">{pending}</p>
                        <p role="status">正在处理…</p>
                    </article>}
                </section> : <h1>想让 Embit 做什么？</h1>}
                <form onSubmit={event => { event.preventDefault(); void submit(); }}>
                    <textarea id="agent-draft" aria-label="任务描述" rows={3} spellCheck={false}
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
                    <div className="controls">
                        <button className="folder" type="button" disabled={!!pending || picking || !inTauri}
                            title={project?.path ?? "选择工程"} onClick={choose}>
                            <i aria-hidden="true">&#xE8B7;</i>
                            <span>{picking ? "正在选择…" : name ?? "选择工程"}</span>
                            <i aria-hidden="true">&#xE70D;</i>
                        </button>
                        {project?.model && <span className="model" title={project.model}>{project.model} · 只读</span>}
                        <button className="send" id="send-draft" type="submit" disabled={!ready}
                            title={project ? "发送" : "请先选择工程"} aria-label="发送">
                            <i aria-hidden="true">&#xE74A;</i>
                        </button>
                    </div>
                </form>
                <div role="status" className="problem">
                    {problem || (project && !project.model ? "未设置默认模型，请配置后重新选择工程。" :
                        !inTauri ? "请在桌面应用中选择工程。" : "")}
                </div>
            </main>
        </>
    );
}
