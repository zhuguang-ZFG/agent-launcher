// 裸 TTY 首页与 setup 编排：只消费现有服务事实；未交接的 handler 显示缺项，
// 不伪造首配可用，也不在非交互输入下等待。

import { existsSync, readFileSync } from "node:fs";
import { COMMANDS, CONVENIENCES } from "./registry.mjs";
import { VERSION } from "./help.mjs";
import { piBundlePath } from "./backends/pi.mjs";
import { agentDir } from "./backends/skills.mjs";
import { sessionsRoot } from "./backends/sessions.mjs";
import { queryResult, printJson, printHuman } from "./receipts.mjs";
import { terminalText } from "./terminal-theme.mjs";

function commandAvailability(id) {
    return COMMANDS.find((command) => command.id === id)?.availability;
}

function boundModelProviders(env) {
    // 未完成事務（journal 尚在）期間綁定可能為混合新舊態：只讀步驟不宣稱已綁定、不寫盤，待下次 setup 恢復。
    if (existsSync(`${agentDir(env)}/setup-transaction.json`)) return null;
    try {
        const parsed = JSON.parse(readFileSync(`${agentDir(env)}/models.json`, "utf8"));
        const providers = parsed?.providers;
        if (providers === null || typeof providers !== "object" || Array.isArray(providers)) return [];
        return Object.keys(providers);
    } catch {
        return [];
    }
}

export function setupSteps(ctx, root) {
    const bundle = piBundlePath(ctx.env);
    const bundleReady = existsSync(bundle);
    const boundProviders = boundModelProviders(ctx.env);
    const txnPending = boundProviders === null;
    const modelBound = !txnPending && boundProviders.length > 0;
    const sessionStore = sessionsRoot(ctx.env);
    return [
        {
            id: "runtime", state: bundleReady ? "ready" : "missing",
            detail: bundleReady ? `Pi 运行时：${bundle}` : `缺少 Pi 运行时：${bundle}；先运行 scripts/build-cli.ps1`,
        },
        {
            id: "state", state: existsSync(root) ? "ready" : "missing",
            detail: existsSync(root) ? `状态目录：${root}` : `状态目录尚未创建：${root}；首次写入时创建`,
        },
        {
            id: "project-registry", state: "ready",
            detail: "embit command project.open --path <目录> --preview 记录工程关联",
        },
        {
            id: "sessions", state: existsSync(sessionStore) ? "ready" : "missing",
            detail: existsSync(sessionStore) ? `会话存储：${sessionStore}` : `没有会话存储：${sessionStore}；不选择最近会话`,
        },
        {
            id: "model-config", state: modelBound ? "ready" : "missing",
            detail: txnPending
                ? "存在未完成 setup 事務（journal 待恢復）：綁定狀態不確定，下次 embit setup 啟動時整批回滾恢復"
                : modelBound
                    ? `模型配置已绑定：${boundProviders.join(", ")}（本地文件，凭据不入文件）`
                    : "模型配置未绑定；用 embit setup --input-file <非秘密JSON> 保存草稿，--probe 探测可达后发布绑定；新秘密凭据 handler（S02/S04）未交接",
        },
        {
            id: "credentials", state: "missing",
            detail: "终端安全凭据 handler（S02/S04）未交接；--credential-stdin 只做校验与读取，不冒充首配已可用",
        },
    ];
}

export function homeData(ctx, root) {
    return {
        version: VERSION,
        setup: setupSteps(ctx, root),
        discovery: ["embit project list", "embit agent sessions"],
        conveniences: CONVENIENCES.map((item) => ({ name: item.name, summary: item.summary })),
        interactive: Boolean(ctx.stdinIsTTY),
    };
}

export function renderHome(ctx, { json, root }) {
    const data = homeData(ctx, root);
    if (json) {
        printJson(ctx.stdout, queryResult({ commandId: "home", data }));
        return 0;
    }
    const lines = [
        terminalText(ctx, "brand", `Embit ${VERSION} — 嵌入式工作台首页`),
        "",
        terminalText(ctx, "heading", "首次使用（setup 编排，只读现有服务事实）："),
        ...data.setup.map((step) => {
            const ready = step.state === "ready";
            const status = terminalText(ctx, ready ? "ready" : "missing", `[${ready ? "就绪" : "缺项"}]`);
            return `  ${status} ${step.id}：${step.detail}`;
        }),
        "",
        terminalText(ctx, "heading", "发现："),
        ...data.discovery.map((entry) => `  ${entry}`),
        "",
        "命令目录：embit help；诊断：embit doctor；结构化输出：--json",
        "工程案例与幕后记录：公众号「SIAI小宇宙」（微信搜一搜即可）。",
        "非交互终端不会等待输入；缺项按上表修复，不把缺失当作已就绪。",
    ];
    printHuman(ctx.stdout, lines);
    return 0;
}
