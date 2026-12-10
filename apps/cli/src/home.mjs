// 裸 TTY 首页与 setup 编排：只消费现有服务事实；未交接的 handler 显示缺项，
// 不伪造首配可用，也不在非交互输入下等待。

import { existsSync } from "node:fs";
import { COMMANDS, CONVENIENCES } from "./registry.mjs";
import { VERSION } from "./help.mjs";
import { piBundlePath } from "./backends/pi.mjs";
import { sessionsRoot } from "./backends/sessions.mjs";
import { queryResult, printJson, printHuman } from "./receipts.mjs";

function commandAvailability(id) {
    return COMMANDS.find((command) => command.id === id)?.availability;
}

export function setupSteps(ctx, root) {
    const bundle = piBundlePath(ctx.env);
    const bundleReady = existsSync(bundle);
    const model = commandAvailability("model.manage");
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
            id: "model-config", state: model?.state === "available" ? "ready" : "missing",
            detail: model?.state === "available"
                ? "模型配置本地只读（list/inspect/validate）可用；写入、探测、发布与绑定待 S04 接通"
                : `模型配置缺项：${model?.reason ?? "未登记"}`,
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
        `Embit ${VERSION} — 嵌入式工作台首页`,
        "",
        "首次使用（setup 编排，只读现有服务事实）：",
        ...data.setup.map((step) => `  [${step.state === "ready" ? "就绪" : "缺项"}] ${step.id}：${step.detail}`),
        "",
        "发现：",
        ...data.discovery.map((entry) => `  ${entry}`),
        "",
        "命令目录：embit help；诊断：embit doctor；结构化输出：--json",
        "工程案例与幕后记录：公众号「SIAI小宇宙」（微信搜一搜即可）。",
        "非交互终端不会等待输入；缺项按上表修复，不把缺失当作已就绪。",
    ];
    printHuman(ctx.stdout, lines);
    return 0;
}
