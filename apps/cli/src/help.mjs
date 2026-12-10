// 中文帮助：目录只显示注册表实际内容与可用性；详情含逐参数说明、前置与错误含义。

import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { COMMANDS, CONVENIENCES, findCommand } from "./registry.mjs";
import { WAIT_TIMEOUT_RANGE } from "./args.mjs";
import { ChipdeckError } from "./errors.mjs";

// 源码树取 apps/cli/package.json；产品包由构建脚本把 app/package.json 版本改写为 runtime/product.json。
function readOwnVersion() {
    let dir = dirname(fileURLToPath(import.meta.url));
    for (;;) {
        try {
            const manifest = JSON.parse(readFileSync(join(dir, "package.json"), "utf-8").replace(/^\uFEFF/, ""));
            if (typeof manifest.version === "string" && manifest.version) return manifest.version;
        } catch {
            // 无可读清单则继续向上一级查找
        }
        const parent = dirname(dir);
        if (parent === dir) return "0.0.0";
        dir = parent;
    }
}

export const VERSION = readOwnVersion();

function mark(command) {
    return command.availability.state === "available" ? "可执行" : "未实现";
}

export function controlFlagLines() {
    return [
        "会话控制参数（所有入口共用，与命令注册表同版）：",
        "  --data-root <绝对目录>  状态根目录；缺省取 %LOCALAPPDATA%\\Embit（已有旧目录时沿用 ChipDeck）；必须是绝对路径且不能是文件",
        "  --credential-stdin       从管道读取终端安全凭据；与 --input-file 互斥，终端直连会回显故拒绝读取；S02/S04 handler 未交接时返回 CapabilityUnavailable，不读取凭据",
        `  --wait-timeout <秒>     仅用于 agent run 跟随单次已提交请求：正整数 ${WAIT_TIMEOUT_RANGE.min}–${WAIT_TIMEOUT_RANGE.max}，默认 300；到期先查原操作，未终态保留 operationId 退出 5，不取消、不重发；不适用于 --detach/status/cancel/只读查询`,
    ];
}

export function renderCatalog(io) {
    const lines = [
        `Embit ${VERSION} — 嵌入式工作台命令（Pi 底座）`,
        "",
        "用法：",
        "  embit [--json]",
        "  embit command <commandId> [--参数 值] [--json]",
        "  embit <Pi 兼容参数> [--runtime-mode <模式> --runtime-domain <领域> --runtime-skill <技能>]",
        "  embit help [--command <commandId|别名>]",
        "  embit doctor",
        "  embit --version",
        "",
        `业务命令（${COMMANDS.length} 条，标注「未实现」的命令只保留注册、参数校验与中文帮助，执行返回 CapabilityUnavailable）：`,
    ];
    const width = Math.max(...COMMANDS.map((command) => command.id.length));
    for (const command of COMMANDS) {
        const aliases = command.aliases.map((alias) => `/${alias}`).join(" ");
        lines.push(`  ${command.id.padEnd(width)}  ${aliases.padEnd(12)} [${mark(command)}] ${command.summary}`);
    }
    lines.push("", "便捷入口：");
    for (const item of CONVENIENCES) lines.push(`  embit ${item.name.padEnd(10)} ${item.summary}`);
    lines.push("", "未识别子命令/旗标透传给 Pi，同样收窄到只读运行时；产品选择用 --runtime-*，Pi 自己的 --mode（text/json/rpc）与 --skill 原样转发。");
    lines.push("", ...controlFlagLines());
    lines.push("", "退出码：0 成功；1 失败；2 参数/上下文无效；3 缺授权；4 依赖不可用；5 结果未知；130 已确认取消。");
    lines.push("", "工程案例与幕后记录：公众号「SIAI小宇宙」（微信搜一搜即可）。");
    io.stdout.write(`${lines.join("\n")}\n`);
}

export function renderCommandHelp(io, idOrAlias) {
    const command = findCommand(idOrAlias);
    if (!command) {
        throw new ChipdeckError("UnknownCommand", `命令不存在或不止一个别名匹配：「${idOrAlias}」；打开目录帮助重新选择`);
    }
    const lines = [
        `${command.id}  ${command.aliases.map((alias) => `/${alias}`).join(" ")}`,
        `  ${command.summary}`,
        "",
        `可用性：${mark(command)}${command.availability.state === "unavailable" ? ` — ${command.availability.reason}` : ""}`,
        "",
        "参数：",
    ];
    for (const param of command.params ?? []) {
        const requirement = param.value === "flag" ? "开关" : param.value === "required" ? "必需" : "可选";
        lines.push(`  --${param.name}${param.value === "flag" ? "" : " <值>"}  [${requirement}] ${param.help}`);
    }
    if (command.actions?.length) {
        lines.push("", `动作：${command.actions.join("/")}`);
        for (const [action, availability] of Object.entries(command.actionAvailability ?? {})) {
            if (availability.state === "unavailable") lines.push(`  ${action}：未实现 — ${availability.reason}`);
        }
    }
    if (command.preview === "write") {
        lines.push("", "写入规则：先 `--preview` 生成冻结预览（退出码 0），无预览执行返回退出码 3；执行必须携带 --preview-id 与 --preview-digest，不接受新参数覆盖冻结内容。");
    }
    lines.push("", "未识别子命令/旗标透传给 Pi，同样收窄到只读运行时；产品选择用 --runtime-*，Pi 自己的 --mode（text/json/rpc）与 --skill 原样转发。");
    lines.push("", ...controlFlagLines());
    lines.push("", "查询类命令无需预览控制参数；诊断写入 stderr，stdout 只输出一份 JSON（--json）。");
    io.stdout.write(`${lines.join("\n")}\n`);
}
