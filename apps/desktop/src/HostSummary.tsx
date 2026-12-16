import { hostStatusLabel, type HostStatus } from "./bridge";

const labels = {
    "awaiting-approval": "待批准", faulted: "出错", interrupted: "已中断",
    running: "运行中", starting: "启动中", cancelling: "取消中", idle: "空闲", closed: "已关闭",
} as const;

export default function HostSummary({ host }: { host: HostStatus }) {
    const status = <span role="status">{hostStatusLabel(host)}</span>;
    if (host.state !== "authenticated" || !host.sessions) return status;
    const counts = host.phases;
    const pending = counts["awaiting-approval"];
    const failures = counts.faulted + counts.interrupted;
    return <div className="host-summary">
        {status}
        <button type="button" popoverTarget="host-phases" aria-controls="host-phases">
            会话明细
            {pending > 0 && <strong>待批准 {pending}</strong>}
            {failures > 0 && <strong>异常 {failures}</strong>}
        </button>
        <section id="host-phases" popover="auto" aria-labelledby="host-phases-title">
            <h2 id="host-phases-title">Host 会话 · {host.sessions}</h2>
            <dl>{(Object.keys(labels) as (keyof typeof labels)[]).map(key =>
                <div key={key}><dt>{labels[key]}</dt><dd>{counts[key]}</dd></div>
            )}</dl>
        </section>
    </div>;
}
