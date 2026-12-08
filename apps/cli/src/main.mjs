// chipdeck CLI 入口：命令注册、参数/动作校验、可用性门、预览/提交冻结与执行分派。
// 未识别的子命令或旗标沿用 Pi 底座进入代理运行（interactive/print）。

import { existsSync, readFileSync, unlinkSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { ChipdeckError, EXIT } from "./errors.mjs";
import { COMMANDS, findCommand, validateRegistry } from "./registry.mjs";
import { parseFlags, contextIdentity, newOperationId, assertUuid, takeSessionFlags, assertSessionFlags, sha256Hex } from "./args.mjs";
import { readTypedInput } from "./input-file.mjs";
import { readPromptFile, readPromptStdin } from "./prompt-input.mjs";
import { previewReceipt, queryResult, operationReceipt, errorReceipt, printJson, printHuman } from "./receipts.mjs";
import { renderCatalog, renderCommandHelp, VERSION } from "./help.mjs";
import { renderHome } from "./home.mjs";
import {
    stateRoot, ensureStateWritable, saveSubmission, loadPreview, loadProjects,
    loadCompletion, saveCompletion, submissionPath,
} from "./state.mjs";
import { inspectProjectPath, createPreview, executeProjectOpen, projectFingerprint } from "./backends/project.mjs";
import { listSkills, loadSkill, agentDir } from "./backends/skills.mjs";
import { listPlugins, inspectPlugin } from "./backends/plugins.mjs";
import { findSession, listSessions } from "./backends/sessions.mjs";
import { piAvailable, piBundlePath, productRoot, runPiJson, runPiInherit, runPiStdoutTo } from "./backends/pi.mjs";

export function defaultContext() {
    return {
        env: process.env,
        cwd: process.cwd(),
        stdout: process.stdout,
        stderr: process.stderr,
        stdin: process.stdin,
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
    const { rest, values, flags } = takeSessionFlags(argv);
    assertSessionFlags(values, flags);
    const session = { root: values.get("data-root") ?? stateRoot(ctx.env), values, flags };
    const [verb, ...tail] = rest;
    if (verb === undefined || verb === "--json") {
        if (tail.length > 0) throw new ChipdeckError("InvalidInput", `首页不接受参数「${tail[0]}」；用法 chipdeck [--json]`);
        refuseSessionControls(session, ctx);
        return renderHome(ctx, { json: verb === "--json", root: session.root });
    }
    if (verb === "--help" || verb === "-h") {
        renderCatalog(ctx);
        return EXIT.OK;
    }
    if (verb === "--version" || verb === "-v" || verb === "version") {
        ctx.stdout.write(`chipdeck ${VERSION}\n`);
        return EXIT.OK;
    }
    if (verb === "command") return await runCommand(tail, ctx, session);
    if (verb === "agent") return await runAgent(tail, ctx, session);
    // 其余入口不消费会话控制参数：已校验的开关在此如实拒绝，不静默忽略。
    refuseSessionControls(session, ctx);
    if (verb === "help") return runHelp(tail, ctx);
    if (verb === "doctor") return runDoctor(tail, ctx, session.root);
    if (verb === "project") {
        if (tail[0] !== "list") {
            throw new ChipdeckError("InvalidInput", `project 只支持 list；打开工程用 chipdeck command project.open --path <目录> --preview`);
        }
        return runProjectList(session.root, tail.slice(1), ctx);
    }
    return await passthrough(rest, ctx);
}

function requireValue(value, flag) {
    if (value === undefined || String(value).startsWith("--")) throw new ChipdeckError("InvalidInput", `参数 ${flag} 缺少值`);
    return String(value);
}

// 会话控制参数已通过校验，但对应服务未随本发行交付：如实拒绝，不读取凭据、不假装已接受。
function refuseSessionControls(session, ctx) {
    if (session.flags.has("credential-stdin")) {
        if (ctx.stdinIsTTY) {
            throw new ChipdeckError("InvalidInput", "--credential-stdin 需要管道或重定向输入；终端直连会回显凭据，拒绝读取");
        }
        throw new ChipdeckError("CapabilityUnavailable", "--credential-stdin 需要终端安全凭据 handler（S02/S04 未交接）；不读取、不保存凭据");
    }
    if (session.values.has("wait-timeout")) {
        throw new ChipdeckError("CapabilityUnavailable", "--wait-timeout 需要持久化 accepted 的任务服务；该服务未随本 CLI 发行提供，超时不取消、不重放");
    }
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

async function runCommand(rest, ctx, session) {
    const json = rest.includes("--json");
    const [idOrAlias, ...flagArgs] = rest.filter((token) => token !== "--json");
    if (!idOrAlias) throw new ChipdeckError("InvalidInput", "缺少 commandId；用法 chipdeck command <commandId> [--参数 值] [--json]");
    const command = findCommand(idOrAlias);
    if (!command) throw new ChipdeckError("UnknownCommand", `命令不存在：「${idOrAlias}」；用 chipdeck help 查看规范 ID 与别名`);
    const parsed = parseFlags([...flagArgs, ...(json ? ["--json"] : [])], command);
    const { values, flags } = parsed;
    assertSessionFlags(new Map([...session.values, ...values]), new Set([...session.flags, ...flags]));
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

    refuseSessionControls(session, ctx);
    const root = session.root;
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

function runProjectList(root, args, ctx) {
    const json = args.includes("--json");
    for (const token of args) {
        if (token !== "--json") throw new ChipdeckError("InvalidInput", `project list 不接受参数「${token}」；用法 chipdeck project list [--json]`);
    }
    const { projects } = loadProjects(root);
    const data = {
        root,
        projects: projects.map((entry) => ({
            projectId: entry.projectId, path: entry.path, name: entry.name,
            candidates: entry.candidates?.length ?? 0, operationId: entry.operationId, openedAt: entry.openedAt,
        })),
    };
    emit(ctx, json, queryResult({ commandId: "project.list", data }),
        projects.length === 0
            ? [`没有已记录的工程关联（${root}）；用 chipdeck command project.open --path <目录> --preview 记录`]
            : [`工程关联 ${projects.length} 个（${root}）：`,
                ...projects.map((entry) => `  ${entry.projectId}  ${entry.path}  操作 ${entry.operationId}`)]);
    return EXIT.OK;
}

function runAgentSessions(args, ctx) {
    const json = args.includes("--json");
    for (const token of args) {
        if (token !== "--json") throw new ChipdeckError("InvalidInput", `agent sessions 不接受参数「${token}」；用法 chipdeck agent sessions [--json]`);
    }
    const store = listSessions(ctx.env);
    emit(ctx, json, queryResult({ commandId: "agent.sessions", data: store }),
        !store.exists
            ? [`没有会话存储：${store.root}；不选择最近会话`]
            : store.sessions.length === 0
                ? [`会话存储中没有可核对的会话头：${store.root}`]
                : [`会话 ${store.sessions.length} 个（${store.root}${store.truncated ? "，已截断" : ""}）：`,
                    ...store.sessions.map((item) => `  ${item.sessionId}  ${item.modifiedAt}  ${item.cwd ?? "（未知目录）"}${item.cwdExists ? "" : "（已不存在）"}`)]);
    return EXIT.OK;
}

async function runAgent(rest, ctx, session) {
    const [action, ...flagArgs] = rest;
    if (action === "run") return await runAgentRun(flagArgs, ctx, session);
    refuseSessionControls(session, ctx);
    if (action === "resume") return await runResume(session.root, parseAgentResume(flagArgs), new Set(), ctx, flagArgs.includes("--json"), "rootless");
    if (action === "sessions") return runAgentSessions(flagArgs, ctx);
    if (action === "status" || action === "cancel") {
        throw new ChipdeckError("CapabilityUnavailable", `agent ${action} 需要持久任务簿（F11 detach/status/cancel），该服务未随本 CLI 发行提供`);
    }
    throw new ChipdeckError("InvalidInput", `未知 agent 动作「${action ?? ""}」；支持 run/resume/sessions/status/cancel`);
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

async function runAgentRun(flagArgs, ctx, session) {
    let inputFile;
    let operationId;
    let json = false;
    let detach = false;
    for (let index = 0; index < flagArgs.length; index++) {
        const token = flagArgs[index];
        if (token === "--json") json = true;
        else if (token === "--detach") detach = true;
        else if (token === "--input-file") inputFile = requireValue(flagArgs[++index], "--input-file");
        else if (token.startsWith("--input-file=")) inputFile = token.slice("--input-file=".length);
        else if (token === "--operation-id") operationId = assertUuid(requireValue(flagArgs[++index], "--operation-id"), "--operation-id");
        else if (token.startsWith("--operation-id=")) operationId = assertUuid(token.slice("--operation-id=".length), "--operation-id");
        else throw new ChipdeckError("InvalidInput", `agent run 不接受参数「${token}」；支持 --input-file、--operation-id、--json（提示走 stdin）`);
    }
    const mergedValues = new Map(session.values);
    const mergedFlags = new Set(session.flags);
    if (inputFile !== undefined) mergedValues.set("input-file", inputFile);
    assertSessionFlags(mergedValues, mergedFlags);
    refuseSessionControls(session, ctx);
    if (detach) {
        throw new ChipdeckError("CapabilityUnavailable", "--detach 需要持久化 accepted 的任务服务；该服务未随本 CLI 发行提供，不假装已接受");
    }

    const prompt = inputFile ? readPromptFile(inputFile) : await readPromptStdin(ctx);
    const id = operationId ?? newOperationId();
    const identity = contextIdentity(new Map());
    // 先持久冻结再执行：持久失败则零执行；同一 ID 只能对应同一提示摘要。
    const frozen = { commandId: "agent.run", promptDigest: `sha256:${sha256Hex(prompt)}` };
    const { existing } = saveSubmission(session.root, identity, id, frozen);
    if (existing) {
        const done = loadCompletion(session.root, identity, id);
        if (!done) {
            throw new ChipdeckError("ResultUnknown", `操作 ${id} 已冻结但没有权威终态记录；不重放、不换 ID 重跑，先核对 ${submissionPath(session.root, identity, id)}`);
        }
        emit(ctx, json,
            operationReceipt({ commandId: "agent.run", state: "completed", operationId: id, data: { ...done.data, resumed: true } }),
            [`操作 ${id} 已完成过；返回原回执，未再次运行`]);
        return EXIT.OK;
    }

    ctx.stderr.write(`提交恢复ID：${id}\n`);
    const result = json ? await runPiStdoutTo(ctx, ["--print", prompt], ctx.stderr) : await runPiInherit(ctx, ["--print", prompt]);
    if (result.signal) throw new ChipdeckError("ResultUnknown", `代理运行被信号中断（${result.signal}）；不重放未知工具，先核对原操作 ${id}`);
    if (result.status !== 0) throw new ChipdeckError("OperationFailed", `代理运行退出码 ${result.status}；操作 ${id} 未记为完成`);
    const data = { promptDigest: frozen.promptDigest };
    saveCompletion(session.root, identity, id, data);
    emit(ctx, json,
        operationReceipt({ commandId: "agent.run", state: "completed", operationId: id, data: { ...data, resumed: false } }),
        [`代理运行完成；操作 ${id}`]);
    return EXIT.OK;
}

async function passthrough(argv, ctx) {
    if (!piAvailable(ctx.env)) {
        throw new ChipdeckError("CapabilityUnavailable", `Pi 运行时未构建或缺失：${piBundlePath()}；先运行 scripts/build-cli.ps1，或使用 chipdeck help 查看命令目录`);
    }
    const result = await runPiInherit(ctx, argv);
    if (result.signal) return EXIT.UNKNOWN;
    return result.status ?? EXIT.FAILED;
}

function runDoctor(rest, ctx, root = stateRoot(ctx.env)) {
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
