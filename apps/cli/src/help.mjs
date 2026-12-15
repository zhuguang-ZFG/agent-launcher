// 中文帮助：目录只显示注册表实际内容与可用性；详情含逐参数说明、前置与错误含义。

import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { COMMANDS, CONVENIENCES, findCommand } from "./registry.mjs";
import { commandHelp, controlFlagLines } from "./command-help.mjs";
export { controlFlagLines };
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
    if (command.availability.state === "unavailable") return "未实现";
    return command.actions ? "已注册，按动作核对" : "已注册";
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
        "  embit help --notices [--json]  离线查看许可和版权声明",
        "  embit doctor",
        "  embit --version",
        "",
        `业务命令（${COMMANDS.length} 条，标注「未实现」的命令只保留注册、参数校验与中文帮助，执行返回 CapabilityUnavailable）：`,
    ];
    const width = Math.max(...COMMANDS.map((command) => command.id.length));
    for (const command of COMMANDS) {
        const aliases = command.aliases.map((alias) => `/${alias}`).join(" ");
        lines.push(`  ${command.id.padEnd(width)}  ${aliases.padEnd(12)} [${mark(command)}] ${command.summary}${command.availability.reason ? " — " + command.availability.reason : ""}`);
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
    const { help, usage, commandVersion, definitionDigest } = commandHelp(command, VERSION);
    const lines = [
        command.id + "  " + command.aliases.map(alias => "/" + alias).join(" "),
        help.summary, "版本 " + commandVersion + "  定义摘要 " + definitionDigest,
        "", usage.cli, usage.slash, "", "可用性  " + mark(command), "参数",
    ];
    for (const param of command.params) {
        const requirement = param.value === "flag" ? "开关" : param.value === "required" ? "必需" : "可选";
        lines.push("  --" + param.name + "  [" + requirement + "] " + help.parameterDescriptions[param.name]);
    }
    lines.push("", "前置条件与动作限制", ...help.prerequisites, "", "影响", ...help.effects);
    lines.push("输出  " + help.outputDescription, "取消  " + help.cancellation.description, "", "示例（请替换示例值）");
    for (const example of help.examples) lines.push(example.title, "  " + example.invocation, "  " + example.expected);
    lines.push("", "错误及处理方法");
    for (const error of help.errors) lines.push(error.code + "  " + error.meaning + "。" + error.recovery);
    lines.push("", ...controlFlagLines());
    io.stdout.write(lines.join("\n") + "\n");
}
