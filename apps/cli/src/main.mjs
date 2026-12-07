// chipdeck CLI 入口：命令注册、参数/动作校验、可用性门、预览/提交冻结与执行分派。
// 未识别的子命令或旗标沿用 Pi 底座进入代理运行（interactive/print）。

import { existsSync, readFileSync, unlinkSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { ChipdeckError, EXIT } from "./errors.mjs";
import { COMMANDS, findCommand, validateRegistry } from "./registry.mjs";
import { parseFlags, contextIdentity, newOperationId, assertUuid } from "./args.mjs";
import { readTypedInput } from "./input-file.mjs";
import { previewReceipt, queryResult, operationReceipt, errorReceipt, printJson, printHuman } from "./receipts.mjs";
import { renderCatalog, renderCommandHelp, VERSION } from "./help.mjs";
import {
    stateRoot, ensureStateWritable, saveSubmission, loadPreview,
} from "./state.mjs";
import { inspectProjectPath, createPreview, executeProjectOpen, projectFingerprint } from "./backends/project.mjs";
import { listSkills, loadSkill, agentDir } from "./backends/skills.mjs";
import { listPlugins, inspectPlugin } from "./backends/plugins.mjs";
import { findSession } from "./backends/sessions.mjs";
import { piAvailable, piBundlePath, productRoot, runPiJson, runPiInherit } from "./backends/pi.mjs";

export function defaultContext() {
    return {
        env: process.env,
        cwd: process.cwd(),
        stdout: process.stdout,
        stderr: process.stderr,
        stdinIsTTY: Boolean(process.stdin.isTTY),
    };
}

export async function main(argv, ctx = defaultContext()) {
    try {
        validateRegistry();
        return await dispatch(argv, ctx);
    } catch (error) {
        return reportError(ctx, error, argv);
    }
}

function emit(ctx, json, receipt, humanLines) {
    if (json) printJson(ctx.stdout, receipt);
    else printHuman(ctx.stdout, humanLines);
}

function reportError(ctx, error, argv) {
    const known = error instanceof ChipdeckError;
    const wrapped = known ? error : new ChipdeckError("OperationFailed", `未预期错误：${error?.message ?? error}`);
    if (!known && error?.stack) {
        ctx.stderr.write(`${error.stack}\n`);
    }
    const json = argv.includes("--json");
    const commandId = inferCommandId(argv);
    if (json) {
        printJson(ctx.stdout, errorReceipt({ commandId, error: wrapped }));
    }
    ctx.stderr.write(`${wrapped.code}: ${wrapped.message}\n提示：${wrapped.hint}\n`);
    return wrapped.exitCode;
}

function inferCommandId(argv) {
    const index = argv.indexOf("command");
    return index >= 0 && argv[index + 1] ? argv[index + 1] : undefined;
}

async function dispatch(argv, ctx) {
    const [verb, ...rest] = argv;
    if (verb === undefined || verb === "--help" || verb === "-h") {
        renderCatalog(ctx);
        return EXIT.OK;
    }
    if (verb === "--version" || verb === "-v" || verb === "version") {
        ctx.stdout.write(`chipdeck ${VERSION}\n`);
        return EXIT.OK;
    }
    if (verb === "help") return runHelp(rest, ctx);
    if (verb === "doctor") return runDoctor(rest, ctx);
    if (verb === "command") return await runCommand(rest, ctx);
    if (verb === "agent") return await runAgent(rest, ctx);
    return await passthrough(argv, ctx);
}

function runHelp(rest, ctx) {
    let target;
    for (let index = 0; index < rest.length; index++) {
        const token = rest[index];
        if (token === "--command") target = rest[++index];
        else if (token.startsWith("--command=")) target = token.slice("--command=".length);
        else throw new ChipdeckError("InvalidInput", `帮助不接受参数「${token}」；用法 chipdeck help [--command <id>]`);
    }
    if (!target) {
        renderCatalog(ctx);
        return EXIT.OK;
    }
    renderCommandHelp(ctx, target);
    return EXIT.OK;
}

async function runCommand(rest, ctx) {
    const json = rest.includes("--json");
    const [idOrAlias, ...flagArgs] = rest.filter((token) => token !== "--json");
    if (!idOrAlias) throw new ChipdeckError("InvalidInput", "缺少 commandId；用法 chipdeck command <commandId> [--参数 值] [--json]");
    const command = findCommand(idOrAlias);
    if (!command) throw new ChipdeckError("UnknownCommand", `命令不存在：「${idOrAlias}」；用 chipdeck help 查看规范 ID 与别名`);
    const parsed = parseFlags([...flagArgs, ...(json ? ["--json"] : [])], command);
    const { values, flags } = parsed;
    const action = values.get("action");

    if (command.actions) {
        if (action === undefined) throw new ChipdeckError("InvalidInput", `命令 ${command.id} 需要 --action；可选 ${command.actions.join("/")}`);
        if (!command.actions.includes(action)) {
            throw new ChipdeckError("InvalidInput", `未知动作「${action}」；${command.id} 支持 ${command.actions.join("/")}`);
        }
    }

    validateRules(command, values, flags);
    validatePreviewCombinations(command, values, flags);

    if (values.has("input-file")) {
        readTypedInput(values.get("input-file"), command.id, action);
    }

    const actionAvailability = action ? command.actionAvailability?.[action] : undefined;
    const availability = actionAvailability ?? command.availability;
    if (availability.state === "unavailable") {
        throw new ChipdeckError("CapabilityUnavailable", `命令 ${command.id}${action ? ` 的动作 ${action}` : ""} 不可用：${availability.reason}`);
    }

    const root = stateRoot(ctx.env);
    const rootIdentity = contextIdentity(values);

    switch (command.id) {
        case "command.help": return runCommandHelp(values, flags, ctx, json);
        case "project.open": return runProjectOpen(root, values, flags, ctx, json, rootIdentity);
        case "extension.mcp": return await runMcp(values, flags, ctx, json, action);
        case "extension.skill": return runSkill(values, ctx, json, action);
        case "extension.plugin": return runPlugin(values, ctx, json, action);
        case "session.resume": return await runResume(root, values, flags, ctx, json, rootIdentity);
        default:
            throw new ChipdeckError("CapabilityUnsupported", `命令 ${command.id} 已注册但本发行版没有执行器`);
    }
}

function validateRules(command, values, flags) {
    const present = (name) => values.has(name) || flags.has(name);
    for (const rule of command.rules ?? []) {
        if (rule.allOf && !rule.allOf.every(present)) {
            throw new ChipdeckError("InvalidInput", `${command.id} 缺少必需参数：${rule.allOf.filter((name) => !present(name)).map((name) => `--${name}`).join(" ")}`);
        }
        if (rule.exactlyOne) {
            const count = rule.exactlyOne.filter(present).length;
            if (count !== 1) throw new ChipdeckError("InvalidInput", `${command.id} 要求 --${rule.exactlyOne.join(" 或 --")} 二选一`);
        }
        if (rule.oneOfGroups) {
            const full = rule.oneOfGroups.filter((group) => group.every(present));
            const partial = rule.oneOfGroups.filter((group) => group.some(present) && !group.every(present));
            if (partial.length > 0) {
                throw new ChipdeckError("InvalidInput", `${command.id} 参数组不完整：${partial[0].map((name) => `--${name}`).join(" ")} 必须同时提供`);
            }
            if (full.length !== 1) {
                throw new ChipdeckError("InvalidInput", `${command.id} 要求互斥分支之一：${rule.oneOfGroups.map((group) => group.map((name) => `--${name}`).join("+")).join(" 或 ")}`);
            }
        }
        if (rule.whenAction) {
            const action = values.get("action");
            const required = rule.whenAction[action] ?? [];
            const missing = required.filter((name) => !present(name));
            if (missing.length > 0) {
                throw new ChipdeckError("InvalidInput", `${command.id} 的 ${action} 需要 ${missing.map((name) => `--${name}`).join(" ")}`);
            }
        }
    }
}

function validatePreviewCombinations(command, values, flags) {
    const hasInput = values.has("input-file");
    const hasPlan = values.has("plan");
    const hasPreviewId = values.has("preview-id");
    if (hasInput && hasPlan) throw new ChipdeckError("InvalidInput", "同时传入 input-file 与 plan；保留原稿，只选一条路径");
    if (hasPlan && !values.has("digest")) throw new ChipdeckError("InvalidInput", "--plan 必须携带 --digest");
    if ((hasInput || hasPlan) && command.preview !== "read" && !flags.has("preview") && !hasPreviewId) {
        throw new ChipdeckError("InvalidInput", "结构化输入或计划必须先 --preview 生成冻结预览");
    }
    if (hasPreviewId && !values.has("preview-digest")) {
        throw new ChipdeckError("InvalidInput", "执行必须同时携带 --preview-id 与 --preview-digest");
    }
    if (hasPreviewId) {
        const business = (command.params ?? []).filter((param) => !["preview-id", "preview-digest", "operation-id", "json"].includes(param.name));
        const conflicting = business.filter((param) => values.has(param.name));
        if (conflicting.length > 0) {
            throw new ChipdeckError("InvalidInput", `执行不接受新参数覆盖冻结内容：${conflicting.map((param) => `--${param.name}`).join(" ")}；更改参数须新预览`);
        }
    }
}

function runCommandHelp(values, flags, ctx, json) {
    const target = values.get("command");
    if (!target) {
        if (json) {
            printJson(ctx.stdout, queryResult({
                commandId: "command.help",
                data: {
                    version: VERSION,
                    commands: COMMANDS.map((command) => ({
                        id: command.id, aliases: command.aliases, summary: command.summary,
                        availability: command.availability,
                        actions: command.actions, params: command.params,
                    })),
                },
            }));
            return EXIT.OK;
        }
        renderCatalog(ctx);
        return EXIT.OK;
    }
    const command = findCommand(target);
    if (!command) throw new ChipdeckError("UnknownCommand", `命令不存在或别名不唯一：「${target}」`);
    if (json) {
        printJson(ctx.stdout, queryResult({
            commandId: "command.help", action: command.id,
            data: { id: command.id, aliases: command.aliases, summary: command.summary, availability: command.availability, actions: command.actions, params: command.params, preview: command.preview ?? undefined },
        }));
        return EXIT.OK;
    }
    renderCommandHelp(ctx, command.id);
    return EXIT.OK;
}

function runProjectOpen(root, values, flags, ctx, json, rootIdentity) {
    const previewId = values.get("preview-id");
    if (previewId) {
        const digest = values.get("preview-digest");
        const operationId = values.has("operation-id") ? assertUuid(values.get("operation-id"), "--operation-id") : newOperationId();
        const preview = loadPreview(root, previewId, digest);
        const frozen = { commandId: "project.open", previewId, previewDigest: digest, dto: projectFingerprint(preview) };
        const { existing } = saveSubmission(root, rootIdentity, operationId, frozen);
        if (existing) {
            const entry = replayProjectOpen(root, operationId, preview);
            emit(ctx, json,
                operationReceipt({ commandId: "project.open", state: "completed", operationId, previewId, previewDigest: digest, data: { entry, resumed: true } }),
                [`操作 ${operationId} 已执行过；返回原关联记录（工程 ${entry.projectId}）`]);
            return EXIT.OK;
        }
        ctx.stderr.write(`提交恢复ID：${operationId}\n`);
        const entry = executeProjectOpen(root, preview, operationId);
        emit(ctx, json,
            operationReceipt({ commandId: "project.open", state: "completed", operationId, previewId, previewDigest: digest, data: { entry, resumed: false } }),
            [`已记录工程关联：${entry.projectId} → ${entry.path}`, `识别候选 ${entry.candidates.length} 项；未执行项目脚本`, `操作 ${operationId}`]);
        return EXIT.OK;
    }

    if (flags.has("preview-id")) throw new ChipdeckError("InvalidInput", "--preview-id 需要值");
    const path = values.get("path");
    if (!path) throw new ChipdeckError("InvalidInput", "project.open 需要 --path <工程目录>");
    const inspected = inspectProjectPath(path);
    const preview = createPreview(root, inspected);
    const receipt = previewReceipt({
        commandId: "project.open", previewId: preview.previewId, digest: preview.digest,
        dto: preview.dto, requiresApproval: !flags.has("preview"),
    });
    if (json) printJson(ctx.stdout, receipt);
    else {
        printHuman(ctx.stdout, [
            `工程：${inspected.name}（${inspected.projectId}）`,
            `路径：${inspected.path}`,
            `识别候选：${inspected.candidates.length === 0 ? "无" : inspected.candidates.map((item) => item.kind).join(", ")}`,
            `预览：${preview.previewId}`,
            `摘要：${preview.digest}`,
            flags.has("preview")
                ? "预览已冻结；确认后用 --preview-id 与 --preview-digest 执行。"
                : "缺执行授权：以上仅为预览；加 --preview 重新生成并确认范围。",
        ]);
    }
    return flags.has("preview") ? EXIT.OK : EXIT.APPROVAL;
}

function replayProjectOpen(root, operationId, preview) {
    const projects = JSON.parse(readFileSync(join(root, "CliState", "projects.json"), "utf-8"));
    const entry = projects.projects?.find((item) => item.operationId === operationId);
    if (!entry) {
        throw new ChipdeckError("ResultUnknown", `提交 ${operationId} 已冻结但本地关联记录缺失；核对 ${join(root, "CliState", "projects.json")}`);
    }
    if (entry.projectId !== preview.dto.projectId) {
        throw new ChipdeckError("OperationConflict", "同一操作 ID 对应的工程与冻结预览不一致");
    }
    return entry;
}

async function runMcp(values, flags, ctx, json, action) {
    if (action === "list") {
        const parsed = runPiJson(ctx, ["mcp", "list", "--json"]);
        const servers = Array.isArray(parsed) ? parsed : parsed?.servers ?? [];
        emit(ctx, json,
            queryResult({ commandId: "extension.mcp", action, data: { servers } }),
            [`MCP 服务器 ${servers.length} 个：`, ...servers.map((server) => `  ${server.name ?? server.server ?? "?"}  ${server.status ?? server.state ?? ""}`.trimEnd())]);
        return EXIT.OK;
    }
    const server = values.get("server");
    if (!server) throw new ChipdeckError("InvalidInput", `extension.mcp ${action} 需要 --server`);
    const args = ["mcp", action, server];
    const result = await runPiInherit(ctx, args);
    if (result.error) throw new ChipdeckError("OperationFailed", `Pi mcp ${action} 启动失败：${result.error.code ?? "unknown"}`);
    if (result.signal) throw new ChipdeckError("ResultUnknown", `Pi mcp ${action} 被信号中断（${result.signal}）；先查询授权状态再重试`);
    if (result.status !== 0) throw new ChipdeckError("OperationFailed", `Pi mcp ${action} 退出码 ${result.status}`);
    emit(ctx, json,
        operationReceipt({ commandId: "extension.mcp", action, state: "completed", operationId: newOperationId(), data: { server } }),
        [`MCP ${action} 完成：${server}`]);
    return EXIT.OK;
}

function runSkill(values, ctx, json, action) {
    if (action === "list") {
        const { root, skills } = listSkills(ctx.env);
        emit(ctx, json,
            queryResult({ commandId: "extension.skill", action, data: { root, skills } }),
            skills.length === 0 ? [`没有已安装技能（${root}）`] : [`技能 ${skills.length} 个（${root}）：`, ...skills.map((skill) => `  ${skill.id}@${skill.version}  ${skill.description}`)]);
        return EXIT.OK;
    }
    const skill = loadSkill(ctx.env, values.get("id"), values.get("version"));
    if (action === "inspect") {
        emit(ctx, json,
            queryResult({ commandId: "extension.skill", action, data: { id: skill.id, version: skill.version, description: skill.description, path: skill.file, size: skill.text.length } }),
            [`技能 ${skill.id}@${skill.version}`, `路径：${skill.file}`, `说明：${skill.description || "（无）"}`]);
        return EXIT.OK;
    }
    emit(ctx, json,
        queryResult({ commandId: "extension.skill", action, data: { id: skill.id, version: skill.version, path: skill.file, content: skill.text, note: "加载文本不授予脚本权限" } }),
        [`技能 ${skill.id}@${skill.version}（${skill.file}）：`, "", skill.text]);
    return EXIT.OK;
}

function runPlugin(values, ctx, json, action) {
    if (action === "list") {
        const { packages } = listPlugins(ctx.env, ctx.cwd);
        emit(ctx, json,
            queryResult({ commandId: "extension.plugin", action, data: { packages } }),
            packages.length === 0 ? ["没有已安装插件（Pi 设置 packages 为空）"] : [`插件 ${packages.length} 个：`, ...packages.map((entry) => `  [${entry.scope}] ${entry.source}`)]);
        return EXIT.OK;
    }
    const entries = inspectPlugin(ctx.env, ctx.cwd, values.get("id"));
    const first = entries[0];
    emit(ctx, json,
        queryResult({ commandId: "extension.plugin", action, data: { entries } }),
        [`插件来源：${first.source}`, `作用域：${entries.map((entry) => entry.scope).join(", ")}`,
            first.manifest ? `manifest：${first.manifest.name ?? "?"}@${first.manifest.version ?? "?"}` : `manifest：${first.manifestNote ?? "不可用"}`]);
    return EXIT.OK;
}

async function runResume(root, values, flags, ctx, json, rootIdentity) {
    const sessionId = values.get("session");
    if (!sessionId) throw new ChipdeckError("InvalidInput", "session.resume 需要 --session");
    const session = findSession(ctx.env, sessionId);
    const data = { ...session, note: "不重放未知工具；沿原会话继续" };
    if (json || !ctx.stdinIsTTY) {
        emit(ctx, json,
            queryResult({ commandId: "session.resume", action: "resume", data }),
            [`会话存在：${session.sessionId}`, `文件：${session.file}`, `工作目录：${session.cwd ?? "（未知）"}${session.cwdExists ? "" : "（已不存在）"}`,
                json ? "" : "当前非交互终端：只返回核对结果，未打开会话。"].filter(Boolean));
        return EXIT.OK;
    }
    const operationId = values.has("operation-id") ? assertUuid(values.get("operation-id"), "--operation-id") : newOperationId();
    saveSubmission(root, rootIdentity, operationId, { commandId: "session.resume", sessionId });
    ctx.stderr.write(`提交恢复ID：${operationId}\n`);
    const result = await runPiInherit(ctx, ["--session", session.file]);
    if (result.signal) throw new ChipdeckError("ResultUnknown", `恢复会话被信号中断（${result.signal}）；会话文件未丢失，先核对再继续`);
    if (result.status !== 0) throw new ChipdeckError("OperationFailed", `Pi 恢复会话退出码 ${result.status}`);
    return EXIT.OK;
}

async function runAgent(rest, ctx) {
    const [action, ...flagArgs] = rest;
    if (action === "run") return await runAgentRun(flagArgs, ctx);
    if (action === "resume") return await runResume(stateRoot(ctx.env), parseAgentResume(flagArgs), new Set(), ctx, flagArgs.includes("--json"), "rootless");
    if (action === "status" || action === "cancel") {
        throw new ChipdeckError("CapabilityUnavailable", `agent ${action} 需要持久任务簿（F11 detach/status/cancel），该服务未随本 CLI 发行提供`);
    }
    throw new ChipdeckError("InvalidInput", `未知 agent 动作「${action ?? ""}」；支持 run/resume/status/cancel`);
}

function parseAgentResume(flagArgs) {
    const values = new Map();
    for (let index = 0; index < flagArgs.length; index++) {
        const token = flagArgs[index];
        if (token === "--session") values.set("session", flagArgs[++index]);
        else if (token.startsWith("--session=")) values.set("session", token.slice("--session=".length));
    }
    return values;
}

async function runAgentRun(flagArgs, ctx) {
    if (flagArgs.includes("--detach")) {
        throw new ChipdeckError("CapabilityUnavailable", "--detach 需要持久化 accepted 的任务服务；该服务未随本 CLI 发行提供，不假装已接受");
    }
    let inputFile;
    for (let index = 0; index < flagArgs.length; index++) {
        const token = flagArgs[index];
        if (token === "--input-file") inputFile = flagArgs[++index];
        else if (token.startsWith("--input-file=")) inputFile = token.slice("--input-file=".length);
        else throw new ChipdeckError("InvalidInput", `agent run 不接受参数「${token}」；用 --input-file 或 stdin`);
    }
    let prompt;
    if (inputFile) {
        try {
            prompt = readFileSync(inputFile, "utf-8");
        } catch (error) {
            throw new ChipdeckError("InvalidInput", `提示输入文件不可读（${error.code ?? "unknown"}）：${inputFile}`);
        }
    } else {
        prompt = await readStdin(ctx);
    }
    if (!prompt || prompt.trim().length === 0) throw new ChipdeckError("InvalidInput", "agent run 需要非空提示（--input-file 或 stdin）");
    const result = await runPiInherit(ctx, ["--print", prompt]);
    if (result.signal) throw new ChipdeckError("ResultUnknown", `代理运行被信号中断（${result.signal}）；不重放未知工具`);
    return result.status === 0 ? EXIT.OK : (result.status ?? EXIT.FAILED);
}

async function readStdin(ctx) {
    if (!ctx.stdin) return "";
    const chunks = [];
    for await (const chunk of ctx.stdin) chunks.push(chunk);
    return Buffer.concat(chunks).toString("utf-8");
}

async function passthrough(argv, ctx) {
    if (!piAvailable(ctx.env)) {
        throw new ChipdeckError("CapabilityUnavailable", `Pi 运行时未构建或缺失：${piBundlePath()}；先运行 scripts/build-cli.ps1，或使用 chipdeck help 查看命令目录`);
    }
    const result = await runPiInherit(ctx, argv);
    if (result.signal) return EXIT.UNKNOWN;
    return result.status ?? EXIT.FAILED;
}

function runDoctor(rest, ctx) {
    const json = rest.includes("--json");
    const checks = [];
    const nodeMajor = Number(process.versions.node.split(".")[0]);
    checks.push({ name: "node", ok: nodeMajor >= 22, detail: `Node ${process.versions.node}（要求 >=22）` });
    const manifestFile = join(productRoot(), "package.json");
    let brand;
    try {
        brand = JSON.parse(readFileSync(manifestFile, "utf-8"));
    } catch {
        brand = undefined;
    }
    checks.push({
        name: "brand", ok: brand?.piConfig?.name === "chipdeck",
        detail: brand?.piConfig?.name === "chipdeck" ? `品牌 package.json：${manifestFile}` : `未见 chipdeck 品牌 package.json：${manifestFile}`,
    });
    const bundle = piBundlePath(ctx.env);
    checks.push({ name: "pi-runtime", ok: existsSync(bundle), detail: existsSync(bundle) ? `Pi 运行时：${bundle}` : `缺少 Pi 运行时：${bundle}` });
    const root = stateRoot(ctx.env);
    try {
        ensureStateWritable(root);
        const probe = join(root, "CliState", `.probe-${process.pid}`);
        writeFileSync(probe, "ok", { encoding: "utf-8", flag: "wx" });
        unlinkSync(probe);
        checks.push({ name: "state", ok: true, detail: `状态目录可写：${root}` });
    } catch (error) {
        checks.push({ name: "state", ok: false, detail: `状态目录不可写：${root}（${error.code ?? "unknown"}）` });
    }
    checks.push({ name: "agent-dir", ok: true, detail: `代理目录：${agentDir(ctx.env)}` });
    const ok = checks.every((check) => check.ok);
    if (json) printJson(ctx.stdout, queryResult({ commandId: "doctor", state: ok ? "completed" : "unavailable", data: { checks } }));
    else {
        printHuman(ctx.stdout, [`ChipDeck 诊断（chipdeck ${VERSION}）：`, ...checks.map((check) => `  [${check.ok ? "通过" : "未通过"}] ${check.name}：${check.detail}`)]);
        if (!ok) ctx.stderr.write("诊断存在未通过项；按明细修复后重试，不把缺失当作已就绪。\n");
    }
    return ok ? EXIT.OK : EXIT.UNAVAILABLE;
}
