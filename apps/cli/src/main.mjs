// embit CLI 入口：命令注册、参数/动作校验、可用性门、预览/提交冻结与执行分派。
// 未识别的子命令或旗标沿用 Pi 底座进入代理运行（interactive/print）。

import { closeSync, existsSync, fstatSync, openSync, readFileSync, readSync, realpathSync, statSync, unlinkSync, writeFileSync } from "node:fs";
import { join, resolve } from "node:path";
import { ChipdeckError, EXIT } from "./errors.mjs";
import { COMMANDS, findCommand, validateRegistry } from "./registry.mjs";
import { parseFlags, contextIdentity, newOperationId, assertUuid, takeSessionFlags, assertSessionFlags, sha256Hex } from "./args.mjs";
import { readTypedInput } from "./input-file.mjs";
import { readPromptFile, readPromptStdin } from "./prompt-input.mjs";
import { previewReceipt, queryResult, operationReceipt, errorReceipt, printJson, printHuman, hostPromptTerminal } from "./receipts.mjs";
import { renderCatalog, renderCommandHelp, VERSION } from "./help.mjs";
import { readNotices } from "./notices.mjs";
import { commandHelp, validateCommandInput } from "./command-help.mjs";
import { renderHome, setupSteps } from "./home.mjs";
import { applySetup, probeEndpoint, readSetupInputFile, withSetupLock } from "./setup.mjs";
import {
    stateRoot, ensureStateWritable, saveSubmission, loadSubmission, loadPreview, loadProjects,
    loadCompletion, saveCompletion, submissionPath, legacyHostSessionPath, loadLegacyHostSession,
} from "./state.mjs";
import { inspectProjectPath, createPreview, executeProjectOpen, projectFingerprint } from "./backends/project.mjs";
import { listSkills, loadSkill, agentDir } from "./backends/skills.mjs";
import { listPlugins, inspectPlugin } from "./backends/plugins.mjs";
import { findSession, listSessions } from "./backends/sessions.mjs";
import { runModelManage } from "./backends/model-config.mjs";
import { assertProjectConfigCompatible, piAvailable, piBundlePath, piEnv, productRoot, runPiJson, runPiInherit } from "./backends/pi.mjs";
import { cancelTask, findTaskRecordByTaskId, isProcessAlive, readTaskRecord, taskOutputPaths, taskRecordPath } from "./task-store.mjs";
import { followTask, installTaskInterrupt, startTask, waitForProgress } from "./task-runtime.mjs";
import { resolveRuntimeProfile, runtimeArguments, runtimeEnvironment, runtimeRoot } from "./runtime-profile.mjs";
import { attachHostSession, probeHostOwner, queryHostSessionState, queryHostSessions, submitHostPrompt } from "./host-session.mjs";
import { hostStartInvocation, packagedHostSupply, packagedProductRoot, startPackagedHost } from "./host-launcher.mjs";
import { hardwareReportLines, inspectHardwareFile } from "./backends/hardware.mjs";
import { scanUsb } from "./backends/usb-serial.mjs";
import { reviewHardwareRequest } from "./backends/hardware-review.mjs";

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

// 恢复入口的选择参数；与 agent run 同名，词法在进入命令注册表解析前剥离。
const RESUME_SELECTION_FLAGS = new Map([["mode", "mode"], ["domain", "domain"], ["skill", "skill"]]);
// 透传把 argv 交给 Pi，而 Pi 自己占用 --mode（text/json/rpc）与 --skill（技能文件）；
// 产品选择改用 --runtime-* 前缀，避免劫持 Pi 的兼容参数。
const PASSTHROUGH_SELECTION_FLAGS = new Map([
    ["runtime-mode", "mode"], ["runtime-domain", "domain"], ["runtime-skill", "skill"],
]);

/** 抽出产品运行时选择参数；其余 token 原样保留给命令解析器或 Pi。 */
function takeRuntimeSelection(argv, declared) {
    const selection = { skills: [] };
    const rest = [];
    for (let index = 0; index < argv.length; index++) {
        const token = String(argv[index]);
        let name = token.startsWith("--") ? token.slice(2) : undefined;
        let inlineValue;
        if (name !== undefined) {
            const eq = name.indexOf("=");
            if (eq >= 0) {
                inlineValue = name.slice(eq + 1);
                name = name.slice(0, eq);
            }
        }
        const field = name === undefined ? undefined : declared.get(name);
        if (field === undefined) {
            rest.push(token);
            continue;
        }
        const value = inlineValue ?? argv[++index];
        if (value === undefined || String(value).startsWith("--")) {
            throw new ChipdeckError("InvalidInput", `参数 --${name} 缺少值`);
        }
        if (field === "skill") selection.skills.push(String(value));
        else if (selection[field] !== undefined) {
            throw new ChipdeckError("InvalidInput", `重复参数 --${name}；保留原稿并只传一次`);
        } else selection[field] = String(value);
    }
    return { rest, selection };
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
        printJson(ctx.stdout, errorReceipt({ commandId, error: wrapped, operationId: wrapped.operationId }));
    }
    ctx.stderr.write(`${wrapped.code}: ${wrapped.message}\n提示：${wrapped.hint}\n`);
    return wrapped.exitCode;
}

function inferCommandId(argv) {
    const index = argv.indexOf("command");
    if (index >= 0 && argv[index + 1]) return findCommand(argv[index + 1])?.id ?? argv[index + 1];
    if (argv.some(token => ["help", "-h", "--help"].includes(token))) return "command.help";
}

async function dispatch(argv, ctx) {
    const { rest, values, flags } = takeSessionFlags(argv);
    assertSessionFlags(values, flags);
    const session = { root: values.get("data-root") ?? stateRoot(ctx.env), values, flags };
    const [verb, ...tail] = rest;
    if (verb === undefined || verb === "--json") {
        if (tail.length > 0) throw new ChipdeckError("InvalidInput", `首页不接受参数「${tail[0]}」；用法 embit [--json]`);
        refuseSessionControls(session, ctx);
        return renderHome(ctx, { json: verb === "--json", root: session.root });
    }
    if (["help", "--help", "-h"].includes(verb)) return runCommand(["command.help", ...tail], ctx, session);
    if (verb === "--version" || verb === "-v" || verb === "version") {
        ctx.stdout.write(`embit ${VERSION}\n`);
        return EXIT.OK;
    }
    if (verb === "command") return await runCommand(tail, ctx, session);
    if (verb === "agent") return await runAgent(tail, ctx, session);
    // 其余入口不消费会话控制参数：已校验的开关在此如实拒绝，不静默忽略。
    refuseSessionControls(session, ctx);
    if (verb === "doctor") return runDoctor(tail, ctx, session.root);
    if (verb === "setup") return runSetup(tail, ctx, session.root);
    if (verb === "project") {
        if (tail[0] !== "list") {
            throw new ChipdeckError("InvalidInput", `project 只支持 list；打开工程用 embit command project.open --path <目录> --preview`);
        }
        return runProjectList(session.root, tail.slice(1), ctx);
    }
    // 已注册命令的裸别名不能落进 Pi 透传：那会把 "list" 当提示词发一次真实模型请求。
    const registered = findCommand(verb);
    if (registered) {
        throw new ChipdeckError("InvalidInput", `「${verb}」是 embit 命令别名，不会当作 Pi 提示词执行；用 embit command ${registered.id} --action <动作> [--参数 值]`);
    }
    return await passthrough(rest, ctx);
}

function requireValue(value, flag) {
    if (value === undefined || String(value).startsWith("--")) throw new ChipdeckError("InvalidInput", `参数 ${flag} 缺少值`);
    return String(value);
}

// 凭据 handler 未随本发行交付：如实拒绝，不读取凭据、不假装已接受。
function refuseCredentialStdin(session, ctx) {
    if (!session.flags.has("credential-stdin")) return;
    if (ctx.stdinIsTTY) {
        throw new ChipdeckError("InvalidInput", "--credential-stdin 需要管道或重定向输入；终端直连会回显凭据，拒绝读取");
    }
    throw new ChipdeckError("CapabilityUnavailable", "--credential-stdin 需要终端安全凭据 handler（S02/S04 未交接）；不读取、不保存凭据");
}

// --wait-timeout 只控制单次已提交请求的客户端跟随；首页/只读/状态/取消不接受。
function refuseSessionControls(session, ctx) {
    refuseCredentialStdin(session, ctx);
    if (session.values.has("wait-timeout")) {
        throw new ChipdeckError("InvalidInput", "--wait-timeout 只适用于跟随 agent run 的单次已提交请求；首页、help/doctor、只读查询、status 与 cancel 不接受");
    }
}

async function runCommand(rest, ctx, session) {
    const json = rest.includes("--json");
    if (rest.indexOf("--json") !== rest.lastIndexOf("--json")) throw new ChipdeckError("InvalidInput", "重复参数 --json");
    const [idOrAlias, ...flagArgs] = rest.filter((token) => token !== "--json");
    if (!idOrAlias) throw new ChipdeckError("InvalidInput", "缺少 commandId；用法 embit command <commandId> [--参数 值] [--json]");
    const command = findCommand(idOrAlias);
    if (!command) throw new ChipdeckError("UnknownCommand", `命令不存在：「${idOrAlias}」；用 embit help 查看规范 ID 与别名`);
    // session.resume 的产品选择参数在本命令内解析，避免污染通用参数表的重复值规则。
    const resumeSelection = command.id === "session.resume" ? takeRuntimeSelection(flagArgs, RESUME_SELECTION_FLAGS) : undefined;
    const parsed = parseFlags([...(resumeSelection ? resumeSelection.rest : flagArgs), ...(json ? ["--json"] : [])], command);
    const { values, flags } = parsed;
    assertSessionFlags(new Map([...session.values, ...values]), new Set([...session.flags, ...flags]));
    const action = values.get("action");

    validateCommandInput(command, values, flags);

    // Local configuration and task stores have no workspace authority mapping.
    if (values.has("workspace") && ["model.manage", "task.status", "task.cancel"].includes(command.id)) {
        throw new ChipdeckError("CapabilityUnavailable", "此命令尚未接入工作区身份验证，无法按 --workspace 访问配置或任务");
    }

    // 受管预览没有接入。不能把预览、提交或结构化请求降级为直接执行 Pi 动作。
    if (command.id === "extension.mcp" && (flags.has("preview") ||
        ["input-file", "preview-id", "preview-digest", "operation-id"].some(name => values.has(name)))) {
        throw new ChipdeckError("CapabilityUnavailable", "MCP 受管预览与提交服务尚未接入，未调用 Pi");
    }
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
        case "hardware.inspect": return await runHardwareInspect(values, ctx, json);
        case "hardware.review": return await runHardwareReview(values, ctx, json);
        case "extension.mcp": return await runMcp(values, flags, ctx, json, action);
        case "extension.skill": return runSkill(values, ctx, json, action);
        case "extension.plugin": return runPlugin(values, ctx, json, action);
        case "model.manage": return await runModelManage(session.root, values, ctx, json, action);
        case "session.resume": return await runResume(root, values, flags, ctx, json, rootIdentity, resumeSelection?.selection);
        case "task.status":
            return emitTaskStatus(root, { operation: values.get("operation"), task: values.get("task") }, ctx, json, "task.status");
        case "task.cancel":
            return await emitTaskCancel(root, values.get("operation"),
                values.has("operation-id") ? assertUuid(values.get("operation-id"), "--operation-id") : newOperationId(),
                ctx, json, "task.cancel");
        default:
            throw new ChipdeckError("CapabilityUnsupported", `命令 ${command.id} 已注册但本发行版没有执行器`);
    }
}

function runCommandHelp(values, flags, ctx, json) {
    const target = values.get("command");
    if (flags.has("notices")) {
        if (target) throw new ChipdeckError("InvalidInput", "--notices 与 --command 不能同时使用");
        const notices = readNotices();
        emit(ctx, json, queryResult({ commandId: "command.help", action: "notices", data: { version: VERSION, notices } }),
            notices.map(({ path, text }) => `=== ${path} ===\n${text}`));
        return EXIT.OK;
    }
    if (!target) {
        if (json) {
            printJson(ctx.stdout, queryResult({
                commandId: "command.help",
                data: {
                    version: VERSION,
                    commands: COMMANDS.map((command) => ({
                        id: command.id, aliases: command.aliases, summary: command.summary,
                        availability: command.availability, actionAvailability: command.actionAvailability,
                        overview: commandHelp(command, VERSION).overview,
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
            data: commandHelp(command, VERSION),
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
            ...(inspected.embedded ? ["ESP-IDF · " + [inspected.embedded.project, inspected.embedded.version].filter(Boolean).join(" "),
                ...inspected.embedded.boards.flatMap(({ name, target, comparison }) => {
                    const lines = ["板型候选 · " + name + " · " + target];
                    if (!comparison) return lines;
                    const { drawing, pins, review } = comparison;
                    const count = status => pins.filter(pin => pin.status === status).length;
                    lines.push(drawing + " · 源码声明与图纸一致 " + count("match") + "，不同 " + count("different") + "，未知 " + count("unknown"));
                    for (const p of pins.filter(pin => pin.status === 'different')) {
                        lines.push(p.signal + " · 源码 GPIO" + p.gpio + " · 图纸 GPIO" + p.expected + " · " + p.file + ":" + p.line);
                    }
                    if (review) lines.push("待核对 · GPIO48 在图纸上为 SD_CMD，源码声明为 BUILTIN_LED_GPIO，是否启用未知");
                    return lines;
                }),
                inspected.embedded.state === "conflict" ? "板型与芯片配置存在冲突" : "当前板型 · " + (inspected.embedded.selected ?? "未确认")] : []),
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
        const { root, bundledRoot, bundle, skills } = listSkills(ctx.env);
        emit(ctx, json,
            queryResult({ commandId: "extension.skill", action, data: { root, bundledRoot, bundle, skills } }),
            skills.length === 0
                ? [`没有可用技能（代理目录 ${root}；随包目录 ${bundledRoot}）`]
                : [`技能 ${skills.length} 个（代理目录 ${root}；随包目录 ${bundledRoot}；bundle ${bundle.version}；许可审核 ${bundle.licenseReview.state}）：`, ...skills.map((skill) => `  ${skill.id}@${skill.version}  ${skill.description}${skill.license ? `  [${skill.license.spdx}]` : ""}${skill.error ? `  [${skill.error}]` : ""}`)]);
        return EXIT.OK;
    }
    const skill = loadSkill(ctx.env, values.get("id"), values.get("version"));
    if (action === "inspect") {
        const size = skill.bytes ?? Buffer.byteLength(skill.text, "utf8");
        emit(ctx, json,
            queryResult({ commandId: "extension.skill", action, data: { id: skill.id, version: skill.version, description: skill.description, path: skill.file, size, source: skill.source, sha256: skill.sha256, bytes: skill.bytes, authorship: skill.authorship, license: skill.license } }),
            [`技能 ${skill.id}@${skill.version}`, `路径：${skill.file}`, `说明：${skill.description || "（无）"}`, `来源：${skill.source === "bundled" ? "随包" : "代理目录"}${skill.sha256 ? `；SHA-256：${skill.sha256}` : ""}；大小：${size} 字节`, skill.license ? `许可：${skill.license.spdx}（${skill.license.licensePath}/${skill.license.noticePath}；${skill.license.copyright}）` : "许可：未登记"]);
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

async function runResume(root, values, flags, ctx, json, rootIdentity, selection = {}) {
    const sessionId = values.get("session");
    if (!sessionId) throw new ChipdeckError("InvalidInput", "session.resume 需要 --session");
    const session = findSession(ctx.env, sessionId);
    // When a Host workspace owns this root, a UUID session must also exist in
    // the Host ledger (fail closed); Pi-only non-UUID ids cannot be verified.
    if (probeHostOwner(ctx.cwd) !== undefined) {
        let hostVerifiable = true;
        try { assertUuid(sessionId, "--session"); } catch { hostVerifiable = false; }
        if (hostVerifiable) await queryHostSessionState({ sessionId, cwd: ctx.cwd, env: ctx.env });
    }
    const data = { ...session, note: "不重放未知工具；沿原会话继续" };
    // 显式选择在两种输出模式下都校验；默认档案只在真正打开会话时解析。
    const hasSelection = selection.mode !== undefined || selection.domain !== undefined || (selection.skills?.length ?? 0) > 0;
    const profile = hasSelection || (ctx.stdinIsTTY && !json) ? resolveRuntimeProfile(selection, ctx.env) : undefined;
    if (json || !ctx.stdinIsTTY) {
        emit(ctx, json,
            queryResult({ commandId: "session.resume", action: "resume", data }),
            [`会话存在：${session.sessionId}`, `文件：${session.file}`, `工作目录：${session.cwd ?? "（未知）"}${session.cwdExists ? "" : "（已不存在）"}`,
                json ? "" : "当前非交互终端：只返回核对结果，未打开会话。"].filter(Boolean));
        return EXIT.OK;
    }
    // 选择非法或运行时资源缺失时零冻结：档案已在写恢复提交前解析。
    const operationId = values.has("operation-id") ? assertUuid(values.get("operation-id"), "--operation-id") : newOperationId();
    saveSubmission(root, rootIdentity, operationId, { commandId: "session.resume", sessionId });
    ctx.stderr.write(`提交恢复ID：${operationId}\n`);
    const result = await runRuntimeInherit(ctx, ["--session", session.file], profile);
    if (result.signal) throw new ChipdeckError("ResultUnknown", `恢复会话被信号中断（${result.signal}）；会话文件未丢失，先核对再继续`);
    if (result.status !== 0) throw new ChipdeckError("OperationFailed", `Pi 恢复会话退出码 ${result.status}`);
    return EXIT.OK;
}

function runProjectList(root, args, ctx) {
    const json = args.includes("--json");
    for (const token of args) {
        if (token !== "--json") throw new ChipdeckError("InvalidInput", `project list 不接受参数「${token}」；用法 embit project list [--json]`);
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
            ? [`没有已记录的工程关联（${root}）；用 embit command project.open --path <目录> --preview 记录`]
            : [`工程关联 ${projects.length} 个（${root}）：`,
                ...projects.map((entry) => `  ${entry.projectId}  ${entry.path}  操作 ${entry.operationId}`)]);
    return EXIT.OK;
}

function readBoundedJson(path) {
    // One descriptor, fstat and a hard buffer bound: a file that grows after a
    // separate stat call cannot make this path allocate without limit.
    const limit = 256 * 1024;
    let fd;
    try {
        fd = openSync(path, "r");
    } catch (error) {
        throw new ChipdeckError("InvalidInput", `审核请求文件不可访问（${error.code ?? "unknown"}）：${path}`);
    }
    try {
        if (!fstatSync(fd).isFile()) throw new ChipdeckError("InvalidInput", `--request 必须是文件：${path}`);
        const buffer = Buffer.alloc(limit + 1);
        let filled = 0;
        for (;;) {
            const read = readSync(fd, buffer, filled, buffer.length - filled, null);
            if (read === 0) break;
            filled += read;
            if (filled > limit) throw new ChipdeckError("InvalidInput", "审核请求文件超过 256 KiB 上限");
        }
        try {
            return JSON.parse(buffer.subarray(0, filled).toString("utf8"));
        } catch {
            throw new ChipdeckError("InvalidInput", "审核请求文件不是有效 JSON");
        }
    } finally {
        closeSync(fd);
    }
}

async function runHardwareReview(values, ctx, json) {
    const requested = values.get("request");
    if (!requested) throw new ChipdeckError("InvalidInput", "hardware.review 需要 --request <审核请求 JSON 绝对路径>");
    let canonical;
    try {
        canonical = realpathSync(requested);
    } catch (error) {
        throw new ChipdeckError("InvalidInput", `审核请求文件不存在或不可访问（${error.code ?? "unknown"}）：${requested}`);
    }
    const request = readBoundedJson(canonical);
    const data = await reviewHardwareRequest(request);
    const lines = data.operation === "history"
        ? [`审核历史 ${data.assertions.length} 条`]
        : data.operation === "current"
            ? [data.assertion === null ? "当前无有效审核断言" : `当前审核：${data.assertion.edgeObjectId} → ${data.assertion.state} revision ${data.assertion.assertionRevision}`]
            : [`审核：${data.assertion.sourceId} / ${data.assertion.edgeObjectId} → ${data.assertion.state} revision ${data.assertion.assertionRevision}`];
    emit(ctx, json, queryResult({ commandId: "hardware.review", data }), lines);
    return EXIT.OK;
}

async function runHardwareInspect(values, ctx, json) {
    const path = values.get("path");
    if (!path) throw new ChipdeckError("InvalidInput", "hardware.inspect 需要 --path <硬件文件或报告>");
    const format = values.get("format");
    if (format !== undefined && (format !== "markdown" || json)) {
        throw new ChipdeckError("InvalidInput", "仅支持 --format markdown，不能与 --json 同用");
    }
    const data = await inspectHardwareFile(path, values.get("ref"));
    if (data.format === "ngspice-op" || data.format === "kicad-erc") {
        const [title, ...lines] = await hardwareReportLines(data);
        if (format === "markdown") {
            // Render untrusted ERC descriptions as indented code, including any fences or links.
            ctx.stdout.write("# " + title + "\n\n" + lines.map(line => "    " + line).join("\n") + "\n");
        } else emit(ctx, json, queryResult({ commandId: "hardware.inspect", data }), [title, ...lines]);
        return EXIT.OK;
    }
    if (format) throw new ChipdeckError("InvalidInput", "Markdown 仅支持 KiCad ERC 和 ngspice 工作点报告");
    if (["eagle-schematic", "bom-csv", "pdf-summary"].includes(data.format)) {
        const summary = { "eagle-schematic": "Eagle 原理图 · 仅元件和网络标签，未推断引脚连接",
            "bom-csv": "物料表 · 仅元件字段，未推断引脚连接", "pdf-summary": "PDF · 仅明确文字，未执行 OCR 或图形推断" };
        const lines = [summary[data.format] + " · " + data.parserVersion + " · " + data.path,
            ...data.rows.map(row => ["行 " + row.line, row.ref, row.value, row.library, row.deviceset, row.device,
                row.footprint, row.quantity && "数量 " + row.quantity].filter(Boolean).join(" · ")),
            ...data.labels.map(label => "第 " + label.sheet + " 页 · 行 " + label.line + " · 网络标签 " + label.name),
            ...data.excerpts.map(item => "第 " + item.page + " 页 · " + item.text)];
        if (data.refStatus === "not-found") lines.push("未找到位号 " + data.ref);
        if (data.truncated) lines.push("超出摘要上限，已省略部分记录");
        lines.push("源 SHA-256 " + data.sourceDigest + " · 完整度 " + data.completeness);
        emit(ctx, json, queryResult({ commandId: "hardware.inspect", data }),
            lines.map(line => line.replace(/[\x00-\x1f\x7f-\x9f]/gu, " ")));
        return EXIT.OK;
    }
    const lookup = data.lookup;
    const details = lookup ? [
        lookup.ref + " · " + lookup.status + (lookup.truncated ? "（已截断）" : ""),
        ...lookup.pins.map((pin) => (pin.unit ? "单元 " + pin.unit + " · " : "") + "引脚 "
            + pin.number + " → " + (pin.net ?? pin.connection) + "（行 " + pin.line + "）"
            + (pin.mapping ? " · 库定义行 " + pin.mapping.line + " · 电气类型 " + pin.electricalType : "")),
    ].map((line) => line.replace(/[\x00-\x1f\x7f-\x9f]/gu, " ")) : [];
    const title = data.format.endsWith("schematic") ? "原理图" : data.format.endsWith("pcb") ? "PCB" : "网表";
    if (data.format.startsWith("easyeda-pro-")) {
        details.push(title === "PCB" ? "仅统计显式焊盘网络，未验证布线" : "仅读取位号和导线网络标签，未推断引脚连接");
        for (const symbol of lookup?.symbols ?? []) details.push("元件行 " + symbol.line
            + (symbol.value ? " · 符号 " + symbol.value : "") + (symbol.Footprint ? " · 封装 " + symbol.Footprint : ""));
    }
    const labels = { "i2c-label-hint": "SDA/SCL 可能属于 I²C 总线", "rail-label-resistor-link": "电阻连接信号与电源标签",
        "uart-label-hint": "TX/RX 标签提示可能的 UART 连接", "spi-label-hint": "SCK/MOSI/MISO 标签提示可能的 SPI 连接",
        "series-resistor-chain": "疑似串联电阻链", "rc-shared-net-hint": "电阻与电容共用网络" };
    const lines = new Map(data.functions.evidence.map(e => [e.objectId, e.line]));
    if (data.contextDigest) details.push("上下文版本 " + data.revision + " · SHA-256 " + data.contextDigest);
    if (data.functions.truncated) details.push("摘要达到字节上限，已省略部分功能候选及其来源");
    for (const c of data.functions.candidates) {
        details.push("功能候选（未核验） · " + labels[c.kind] + " · 网络行 " + c.netRefs.map(id => lines.get(id)).join(", "));
    }
    emit(ctx, json, queryResult({ commandId: "hardware.inspect", data }),
        [`${title}：${data.path}（${data.format} / ${data.parserVersion}）`, ...details,
            `元件 ${data.components} · 引脚 ${data.pins ?? "未提供"} · 网络 ${data.nets} · 边 ${data.edges} · 未解析子页 ${data.unresolvedChildSheets ?? "未知"}`,
            `源 SHA-256 ${data.sourceDigest} · 完整度 ${data.completeness} · 诊断 ${data.diagnostics}（错误 ${data.errors}，警告 ${data.warnings}）`]);
    return EXIT.OK;
}

async function runAgentSessions(args, ctx) {
    const json = args.includes("--json");
    for (const token of args) {
        if (token !== "--json") throw new ChipdeckError("InvalidInput", `agent sessions 不接受参数「${token}」；用法 embit agent sessions [--json]`);
    }
    // A bound Host workspace is authoritative for its ledger: enumerate there
    // and fail closed on Host errors instead of silently mixing Pi files.
    // Without an owner file the Pi-file listing below remains the fallback.
    const ownerPath = probeHostOwner(ctx.cwd);
    if (ownerPath !== undefined) {
        const result = await queryHostSessions({ cwd: ctx.cwd, ownerPath, env: ctx.env });
        emit(ctx, json, queryResult({ commandId: "agent.sessions", data: { source: "host", sessions: result.sessions } }),
            result.sessions.length === 0
                ? ["Host 会话存储中没有会话"]
                : [`Host 会话 ${result.sessions.length} 个：`,
                    ...result.sessions.map((item) => `  ${item.sessionId}  ${item.phase}`)]);
        return EXIT.OK;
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

async function runAgentHost(rest, ctx) {
    const json = rest.includes("--json");
    const values = new Map();
    for (let index = 0; index < rest.length; index += 1) {
        const token = rest[index];
        if (token === "--json") continue;
        if (token === "--root" || token === "--operation-id") {
            const value = rest[++index];
            if (value === undefined || value.startsWith("--"))
                throw new ChipdeckError("InvalidInput", `${token} 缺少取值`);
            values.set(token.slice(2), value);
            continue;
        }
        throw new ChipdeckError("InvalidInput",
            `agent host 不接受参数「${token}」；用法 embit agent host [--root <目录>] [--operation-id <UUID>] [--json]`);
    }
    const root = resolve(ctx.cwd, values.get("root") ?? ".");
    const operationId = values.has("operation-id")
        ? assertUuid(values.get("operation-id"), "--operation-id") : newOperationId();
    const supply = packagedHostSupply(packagedProductRoot(ctx.env));
    const started = await startPackagedHost(supply, { rootPath: root, operationId });
    emit(ctx, json,
        queryResult({ commandId: "agent.host", action: "start", operationId,
            data: { root, pid: started.pid, ownerPath: started.ownerPath, manifestDigest: supply.manifestDigest } }),
        [`Host 已启动：pid ${started.pid}`, `owner：${started.ownerPath}`, `运行时清单：${supply.manifestDigest.slice(0, 12)}…`]);
    return EXIT.OK;
}

async function runAgent(rest, ctx, session) {
    const [action, ...flagArgs] = rest;
    if (action === "run") return await runAgentRun(flagArgs, ctx, session);
    if (action === "status") return await runAgentStatus(flagArgs, ctx, session);
    if (action === "cancel") return await runAgentCancel(flagArgs, ctx, session);
    refuseSessionControls(session, ctx);
    if (action === "resume") {
        const selected = takeRuntimeSelection(flagArgs, RESUME_SELECTION_FLAGS);
        return await runResume(session.root, parseAgentResume(selected.rest), new Set(), ctx, flagArgs.includes("--json"), "rootless", selected.selection);
    }
    if (action === "sessions") return await runAgentSessions(flagArgs, ctx);
    if (action === "host") return await runAgentHost(flagArgs, ctx);
    throw new ChipdeckError("InvalidInput", `未知 agent 动作「${action ?? ""}」；支持 run/resume/sessions/host/status/cancel`);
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

function parseTaskArgs(flagArgs, action) {
    let operation;
    let task;
    let callOperationId;
    let json = false;
    for (let index = 0; index < flagArgs.length; index++) {
        const token = flagArgs[index];
        if (token === "--json") json = true;
        else if (token === "--operation") operation = requireValue(flagArgs[++index], "--operation");
        else if (token.startsWith("--operation=")) operation = token.slice("--operation=".length);
        else if (token === "--operation-id") callOperationId = assertUuid(requireValue(flagArgs[++index], "--operation-id"), "--operation-id");
        else if (token.startsWith("--operation-id=")) callOperationId = assertUuid(token.slice("--operation-id=".length), "--operation-id");
        else if (token === "--task") task = requireValue(flagArgs[++index], "--task");
        else if (token.startsWith("--task=")) task = token.slice("--task=".length);
        else throw new ChipdeckError("InvalidInput", `agent ${action} 不接受参数「${token}」；支持 --operation、--operation-id、--json`);
    }
    return { operation, task, callOperationId, json };
}

async function runAgentStatus(flagArgs, ctx, session) {
    refuseSessionControls(session, ctx);
    const args = parseTaskArgs(flagArgs, "status");
    if (args.task && args.operation) throw new ChipdeckError("InvalidInput", "agent status 的 --operation 与 --task 只能选一个");
    if (!args.operation && !args.task) throw new ChipdeckError("InvalidInput", "agent status 需要 --operation <UUID> 或 --task <UUID>；不猜最近操作");
    return emitTaskStatus(session.root, { operation: args.operation, task: args.task }, ctx, args.json, "task.status");
}

async function runAgentCancel(flagArgs, ctx, session) {
    refuseSessionControls(session, ctx);
    const args = parseTaskArgs(flagArgs, "cancel");
    if (args.task) throw new ChipdeckError("InvalidInput", "agent cancel 只接受 --operation <UUID>；--task 不是已登记的业务参数");
    if (!args.operation) throw new ChipdeckError("InvalidInput", "agent cancel 需要 --operation <UUID>；不猜最近操作");
    return await emitTaskCancel(session.root, args.operation, args.callOperationId, ctx, args.json, "task.cancel");
}

function taskView(record) {
    if (record.state === "running" && !isProcessAlive(record.workerPid)) {
        return { state: "unknown", note: "工作进程已退出但记录仍为 running；没有权威终态，不重放，先核对日志与宿主。", derived: true };
    }
    const state = record.state === "succeeded" ? "completed" : record.state;
    const notes = {
        accepted: "已持久接受；后台继续运行，EOF/关闭客户端不取消。",
        running: "代理进程运行中；用 agent cancel 停止，取消不回滚已发生副作用。",
        completed: "权威完成；原始回执可按操作 ID 重放。",
        failed: "权威失败；修正后建立新操作，不重放旧 ID。",
        cancelled: "已确认取消；已发生副作用不回滚，未确认的取消不会报 130。",
        unknown: "没有权威终态；先核对原操作，不生成新 ID 重放。",
    };
    return { state, note: notes[state], derived: false };
}

function taskData(record, view, extra = {}) {
    return {
        taskId: record.taskId ?? null,
        recordState: view.state,
        commandId: record.commandId,
        promptDigest: record.promptDigest,
        sessionId: record.hostSessionId ?? null,
        hostSessionCreated: record.hostSessionCreated ?? null,
        hostSessionRevision: record.hostSessionRevision ?? null,
        hostSessionPhase: record.hostSessionPhase ?? null,
        createdAt: record.createdAt,
        startedAt: record.startedAt,
        finishedAt: record.finishedAt,
        workerPid: record.workerPid,
        exitCode: record.exitCode,
        signal: record.signal,
        output: record.output,
        cancelRequestedAt: record.cancelRequestedAt,
        cancelOperationId: record.cancelOperationId,
        unknownReason: record.unknownReason,
        note: view.note,
        ...extra,
    };
}

function resolveTaskRecord(root, { operation, task }) {
    if (operation !== undefined && operation !== "") {
        const operationId = assertUuid(operation, "--operation");
        const record = readTaskRecord(root, operationId);
        if (record) return record;
        throw new ChipdeckError("ResultUnknown", `没有操作 ${operationId} 的本地权威记录；不生成新 ID、不重放`);
    }
    const taskId = assertUuid(task, "--task");
    const record = findTaskRecordByTaskId(root, taskId);
    if (record) return record;
    throw new ChipdeckError("ResultUnknown", `没有任务 ${taskId} 的本地权威记录；不生成新 ID、不重放`);
}

function emitTaskStatus(root, target, ctx, json, commandId) {
    const record = resolveTaskRecord(root, target);
    const view = taskView(record);
    const identity = record.taskId ? `任务 ${record.taskId}（操作 ${record.operationId}）` : `操作 ${record.operationId}`;
    emit(ctx, json,
        queryResult({ commandId, state: view.state, operationId: record.operationId, data: taskData(record, view) }),
        [`${identity}：${view.state}`, view.note, `记录：${taskRecordPath(root, record.operationId)}`]);
    return EXIT.OK;
}

async function emitTaskCancel(root, operation, callOperationId, ctx, json, commandId) {
    const target = assertUuid(operation, "--operation");
    const result = await cancelTask(root, target, { callOperationId: callOperationId ?? newOperationId() });
    if (result.outcome === "missing") {
        throw new ChipdeckError("ResultUnknown", `没有操作 ${target} 的本地权威记录；不生成新 ID、不重放`);
    }
    const view = taskView(result.record);
    emit(ctx, json,
        operationReceipt({ commandId, state: view.state, operationId: target, data: taskData(result.record, view, { cancelOutcome: result.outcome }) }),
        [`操作 ${target}：${view.state}`, view.note]);
    if (view.state === "cancelled") return EXIT.CANCELLED;
    if (view.state === "completed") return EXIT.OK;
    if (view.state === "failed") return EXIT.FAILED;
    return EXIT.UNKNOWN;
}

function settleTask(root, record, ctx, json, resumed) {
    if (!record) {
        throw new ChipdeckError("ResultUnknown", "任务记录在等待期间消失；不重放，先核对状态目录");
    }
    const view = taskView(record);
    const data = taskData(record, view, { resumed });
    const identity = record.taskId ? `任务 ${record.taskId}（操作 ${record.operationId}）` : `操作 ${record.operationId}`;
    if (view.state === "completed") {
        emit(ctx, json,
            operationReceipt({ commandId: "agent.run", state: "completed", operationId: record.operationId, data }),
            [`代理运行完成；${identity}`, `输出：${record.output?.stdout ?? "（无）"}`]);
        return EXIT.OK;
    }
    if (view.state === "cancelled") {
        emit(ctx, json,
            operationReceipt({ commandId: "agent.run", state: "cancelled", operationId: record.operationId, data }),
            [`${identity} 已确认取消；已发生的副作用不回滚`]);
        return EXIT.CANCELLED;
    }
    if (view.state === "failed") {
        const error = new ChipdeckError(record.errorCode ?? "OperationFailed",
            record.errorMessage ?? `代理运行失败（退出码 ${record.exitCode ?? "unknown"}）；操作 ${record.operationId} 未完成`);
        error.operationId = record.operationId;
        throw error;
    }
    if (view.state === "unknown") {
        const error = new ChipdeckError("ResultUnknown",
            `操作 ${record.operationId} 没有权威终态；不重放、不换 ID，先核对 ${taskRecordPath(root, record.operationId)}`);
        error.operationId = record.operationId;
        throw error;
    }
    emit(ctx, json,
        operationReceipt({ commandId: "agent.run", state: view.state, operationId: record.operationId, data }),
        [`${identity}：${view.state}`, view.note]);
    return EXIT.OK;
}

function replayCompletion(completion, submission, ctx, json) {
    const { operationId, hostSessionId, frozen } = submission;
    const data = completion.data;
    let terminal;
    if (completion.schemaVersion === 1 && completion.operationId === operationId &&
        frozen.commandId === "agent.run" && typeof frozen.promptDigest === "string" &&
        data?.promptDigest === frozen.promptDigest) {
        if (hostSessionId && data.sessionId === hostSessionId && data.hostSessionId === hostSessionId &&
            typeof data.resumed === "boolean") {
            terminal = hostPromptTerminal(data.hostPrompt, operationId, runtimeRoot(ctx.env));
        } else if (!hostSessionId && Object.keys(data).length === 1) {
            // 旧版 Pi 成功记录只有提示摘要。
            terminal = { state: "completed", exit: EXIT.OK, label: "完成" };
        }
    }
    if (!terminal) {
        const error = new ChipdeckError("ResultUnknown", `操作 ${operationId} 的终态记录无法核实；保留原记录，不重放`);
        error.operationId = operationId;
        throw error;
    }
    emit(ctx, json,
        operationReceipt({ commandId: "agent.run", state: terminal.state, operationId, data: { ...data, resumed: true } }),
        [`操作 ${operationId} 上次运行${terminal.label}；返回原回执，未再次运行`]);
    return terminal.exit;
}

// 新运行先尝试 Host 会话；只有原生客户端在写出请求前证明 Host 不可达时才回退
// task-runtime。写出请求后的一切失败（超时、断管、非法回执、Host 拒绝）都可能是
// 已创建会话的 ACK 丢失，统一保留冻结记录并按 ResultUnknown 退出。
// 显式 --session 或 owner 身份错误必须失败关闭，不能悄悄换成另一个会话。
async function attachRunHostSession({ sessionId, create, ctx }) {
    try {
        const attached = await attachHostSession({ sessionId, create, cwd: ctx.cwd, env: ctx.env });
        ctx.stderr.write(`Host 会话：${attached.sessionId}（${attached.created ? "新建" : "已有"}）\n`);
        return attached;
    } catch (error) {
        if (create && error instanceof ChipdeckError && error.code === "HostAuthorityUnavailable") {
            ctx.stderr.write(`Host 会话不可用，回退 task-runtime：${error.message}\n`);
            return undefined;
        }
        throw error;
    }
}

async function probeHostSession({ sessionId, ctx }) {
    try {
        const state = await queryHostSessionState({ sessionId, cwd: ctx.cwd, env: ctx.env });
        return {
            state: "exists",
            revision: state.revision ?? null,
            phase: state.phase ?? null,
        };
    } catch (error) {
        const code = error instanceof ChipdeckError ? error.code : "OperationFailed";
        const state = code === "InvalidInput" ? "missing"
            : code === "HostAuthorityUnavailable" ? "unavailable"
                : code === "OwnerIdentityMismatch" ? "untrusted" : "unknown";
        return { state, code };
    }
}

function hostResultUnknown({ operationId, sessionId, root, identity, probe, cause }) {
    const stateText = probe?.state === "exists"
        ? `Host 会话存在（revision ${probe.revision ?? "?"}，phase ${probe.phase ?? "?"}）`
        : probe?.state === "missing" ? "Host 报告该会话不存在"
            : probe?.state === "unavailable" ? "Host 当前不可达"
                : probe?.state === "untrusted" ? "Host 身份无法验证"
                    : "Host 附着结果未知";
    const error = new ChipdeckError("ResultUnknown",
        `操作 ${operationId} 已冻结；${stateText}（会话 ${sessionId}）。本进程未把提示交给 Pi，不重放、不换 ID。恢复记录：${submissionPath(root, identity, operationId)}`,
        {
            ...(cause?.details ?? {}),
            operationId,
            sessionId,
            submission: submissionPath(root, identity, operationId),
            probe: probe ?? { state: "unknown" },
        });
    error.operationId = operationId;
    return error;
}

function removeRecord(file) {
    try {
        unlinkSync(file);
        return undefined;
    } catch (error) {
        return error?.code === "ENOENT" ? undefined : error;
    }
}

function removeSubmissionRecord(root, identity, operationId) {
    return removeRecord(submissionPath(root, identity, operationId));
}

function removeLegacyHostRecord(root, identity, operationId) {
    return removeRecord(legacyHostSessionPath(root, identity, operationId));
}

function removeFrozen(root, identity, operationId) {
    const hostError = removeLegacyHostRecord(root, identity, operationId);
    return removeSubmissionRecord(root, identity, operationId) ?? hostError;
}

async function runAgentRun(flagArgs, ctx, session) {
    let inputFile;
    let operationId;
    let json = false;
    let detach = false;
    let requestedSession;
    let mode;
    let domain;
    const skills = [];
    for (let index = 0; index < flagArgs.length; index++) {
        const token = flagArgs[index];
        if (token === "--json") json = true;
        else if (token === "--detach") detach = true;
        else if (token === "--input-file") inputFile = requireValue(flagArgs[++index], "--input-file");
        else if (token.startsWith("--input-file=")) inputFile = token.slice("--input-file=".length);
        else if (token === "--operation-id") operationId = assertUuid(requireValue(flagArgs[++index], "--operation-id"), "--operation-id");
        else if (token.startsWith("--operation-id=")) operationId = assertUuid(token.slice("--operation-id=".length), "--operation-id");
        else if (token === "--session") requestedSession = assertUuid(requireValue(flagArgs[++index], "--session"), "--session").toLowerCase();
        else if (token.startsWith("--session=")) requestedSession = assertUuid(token.slice("--session=".length), "--session").toLowerCase();
        else if (token === "--mode") mode = requireValue(flagArgs[++index], "--mode");
        else if (token.startsWith("--mode=")) mode = token.slice("--mode=".length);
        else if (token === "--domain") domain = requireValue(flagArgs[++index], "--domain");
        else if (token.startsWith("--domain=")) domain = token.slice("--domain=".length);
        else if (token === "--skill") skills.push(requireValue(flagArgs[++index], "--skill"));
        else if (token.startsWith("--skill=")) skills.push(token.slice("--skill=".length));
        else throw new ChipdeckError("InvalidInput", `agent run 不接受参数「${token}」；支持 --session、--mode、--domain、--skill、--input-file、--operation-id、--detach、--json（提示走 stdin）`);
    }
    if (mode !== undefined && mode.length === 0) throw new ChipdeckError("InvalidInput", "--mode 不能为空");
    if (domain !== undefined && domain.length === 0) throw new ChipdeckError("InvalidInput", "--domain 不能为空");
    const mergedValues = new Map(session.values);
    const mergedFlags = new Set(session.flags);
    if (inputFile !== undefined) mergedValues.set("input-file", inputFile);
    assertSessionFlags(mergedValues, mergedFlags);
    refuseCredentialStdin(session, ctx);
    if (detach && session.values.has("wait-timeout")) {
        throw new ChipdeckError("InvalidInput", "--wait-timeout 不适用于 --detach；detach 只等到持久 accepted，后台继续运行");
    }
    const waitSeconds = session.values.has("wait-timeout") ? Number(session.values.get("wait-timeout")) : 300;
    const identity = contextIdentity(new Map());

    // 恢复优先：已有 operation-id 时先查冻结提交/任务记录，绝不读取新的 input-file 或 stdin。
    if (operationId) {
        const record = readTaskRecord(session.root, operationId);
        const submission = record ? undefined : loadSubmission(session.root, identity, operationId);
        if (record || submission) {
            if (inputFile !== undefined) {
                throw new ChipdeckError("InvalidInput", `操作 ${operationId} 已冻结；恢复不接受新的 --input-file，且未读取该文件`);
            }
            if (record) {
                if (record.rootIdentity && record.rootIdentity !== identity) {
                    throw new ChipdeckError("OperationConflict", `操作 ${operationId} 属于其他上下文（${record.rootIdentity}）；不跨根/跨上下文恢复`);
                }
                return settleTask(session.root, record, ctx, json, true);
            }
            const done = loadCompletion(session.root, identity, operationId);
            if (done) return replayCompletion(done, submission, ctx, json);
            const storedSessionId = submission.frozen?.commandId === "agent.run"
                ? submission.hostSessionId ?? loadLegacyHostSession(session.root, identity, operationId)?.sessionId
                : undefined;
            if (storedSessionId) {
                // Recovery uses the original operation/session IDs and is deliberately
                // read-only: create=false can never create a second Host session.
                const probe = await probeHostSession({ sessionId: storedSessionId, ctx });
                throw hostResultUnknown({
                    operationId, sessionId: storedSessionId, root: session.root, identity, probe,
                });
            }
            throw new ChipdeckError("ResultUnknown", `操作 ${operationId} 已冻结但没有权威终态记录；不重放、不换 ID 重跑，先核对 ${submissionPath(session.root, identity, operationId)}`);
        }
    }

    // 新提交：先确认运行时与工程配置，再读取输入并冻结；任一失败均零执行。
    assertProjectConfigCompatible(ctx.cwd);
    if (!piAvailable(ctx.env)) {
        throw new ChipdeckError("CapabilityUnavailable", `Pi 运行时未构建或缺失：${piBundlePath(ctx.env)}；先运行 scripts/build-cli.ps1 组装发行目录`);
    }
    // 只接受随包模式/领域/显式技能；资源缺失或选择无效时零冻结、零执行。
    const runtimeProfile = resolveRuntimeProfile({ mode, domain, skills }, ctx.env);
    const prompt = inputFile !== undefined ? readPromptFile(inputFile) : await readPromptStdin(ctx);
    const id = operationId ?? newOperationId();
    const hostSessionId = requestedSession ?? newOperationId();
    const promptDigest = `sha256:${sha256Hex(prompt)}`;
    const frozen = { commandId: "agent.run", promptDigest };
    // 冻结提交与候选 UUID 在同一条硬链接认领中发布。只有认领者能继续向 Host 发请求；
    // 落败进程只复用赢家记录，绝不发 create=true，也不删除赢家的冻结记录。
    const claim = saveSubmission(session.root, identity, id, frozen, hostSessionId);
    if (claim.existing) {
        const record = readTaskRecord(session.root, id);
        if (record) return settleTask(session.root, record, ctx, json, true);
        const done = loadCompletion(session.root, identity, id);
        if (done) return replayCompletion(done, claim.record, ctx, json);
        if (claim.record.hostSessionId) {
            throw hostResultUnknown({
                operationId: id, sessionId: claim.record.hostSessionId, root: session.root, identity,
                probe: { state: "unknown" },
            });
        }
        throw new ChipdeckError("ResultUnknown", `操作 ${id} 已冻结但没有权威终态记录；不重放、不换 ID 重跑，先核对 ${submissionPath(session.root, identity, id)}`);
    }
    const claimedSessionId = claim.record.hostSessionId;
    if (!claimedSessionId) {
        throw new ChipdeckError("OperationFailed",
            `新提交 ${id} 缺少候选 Host 会话 ID；未向 Host 发请求，先核对 ${submissionPath(session.root, identity, id)}`);
    }

    let hostSession;
    try {
        hostSession = await attachRunHostSession({ sessionId: claimedSessionId, create: requestedSession === undefined, ctx });
    } catch (error) {
        if (error instanceof ChipdeckError && error.code === "ResultUnknown") {
            throw hostResultUnknown({
                operationId: id, sessionId: claimedSessionId, root: session.root, identity,
                probe: { state: "unknown" }, cause: error,
            });
        }
        const cleanup = removeFrozen(session.root, identity, id);
        if (cleanup) {
            throw new ChipdeckError("OperationFailed",
                `Host 会话附着失败（${error?.code ?? "unknown"}），且冻结记录无法回滚（${cleanup?.code ?? cleanup.message}）；先核对 ${submissionPath(session.root, identity, id)}`);
        }
        throw error;
    }
    // Host 在发出请求前已证明不可达：认领记录保留，本地 task-runtime 沿用同一操作 ID。
    // 候选 UUID 没有对应的 Host 会话，但它是认领的一部分，不能单独删除或改写。

    // Host prompt path: when the Host session attached and the prompt fits the
    // session pipe frame, submit through the assembled product workspace
    // instead of the local task-runtime. Pre-send unavailability falls back
    // below; post-send uncertainty never re-runs locally.
    if (hostSession && !detach && prompt.trim().length > 0 && Buffer.byteLength(prompt, "utf8") <= 60000) {
        try {
            const outcome = await submitHostPrompt({
                sessionId: claimedSessionId, operationId: id, prompt, cwd: ctx.cwd, env: ctx.env,
            });
            const receipt = outcome.receipt;
            const data = {
                sessionId: claimedSessionId,
                hostSessionId: claimedSessionId,
                hostSessionCreated: hostSession.created,
                hostSessionRevision: hostSession.snapshot?.revision ?? null,
                hostSessionPhase: hostSession.snapshot?.phase ?? null,
                promptDigest,
                hostPrompt: receipt,
                resumed: outcome.resumed,
            };
            const terminal = hostPromptTerminal(receipt, id, runtimeRoot(ctx.env));
            if (terminal) {
                saveCompletion(session.root, identity, id, data);
                emit(ctx, json, operationReceipt({ commandId: "agent.run", state: terminal.state, operationId: id, data }),
                    [`代理运行${terminal.label}；操作 ${id}（Host 会话 ${claimedSessionId}）`]);
                return terminal.exit;
            }
            throw hostResultUnknown({
                operationId: id, sessionId: claimedSessionId, root: session.root, identity,
                probe: await probeHostSession({ sessionId: claimedSessionId, ctx }),
            });
        } catch (error) {
            if (error instanceof ChipdeckError && error.code === "HostAuthorityUnavailable"
                && error.details?.hostMayHaveMutated === false) {
                ctx.stderr.write(`Host 提示路径不可用，回退 task-runtime：${error.message}\n`);
            } else if (error instanceof ChipdeckError && error.code === "SessionAttachUncertain") {
                throw hostResultUnknown({
                    operationId: id, sessionId: claimedSessionId, root: session.root, identity,
                    probe: await probeHostSession({ sessionId: claimedSessionId, ctx }), cause: error,
                });
            } else {
                throw error;
            }
        }
    }

    ctx.stderr.write(`提交恢复ID：${id}\n`);
    const started = await startTask({
        root: session.root,
        operationId: id,
        prompt,
        cwd: ctx.cwd,
        env: ctx.env,
        base: {
            commandId: "agent.run",
            rootIdentity: identity,
            promptDigest,
            cwd: ctx.cwd,
            output: taskOutputPaths(session.root, id),
            runtime: {
                workMode: runtimeProfile.workMode,
                domain: runtimeProfile.domain,
                skills: runtimeProfile.skills,
            },
            ...(hostSession ? {
                hostSessionId: hostSession.sessionId,
                hostSessionCreated: hostSession.created,
                hostSessionRevision: hostSession.snapshot?.revision ?? null,
                hostSessionPhase: hostSession.snapshot?.phase ?? null,
            } : {}),
        },
    });
    if (!started.spawned) return settleTask(session.root, started.record, ctx, json, true);
    if (started.record?.taskId) ctx.stderr.write(`任务ID：${started.record.taskId}\n`);

    if (detach) {
        const progress = await waitForProgress(session.root, id, 3_000);
        return settleTask(session.root, progress ?? readTaskRecord(session.root, id), ctx, json, false);
    }

    const interrupt = {};
    const remove = installTaskInterrupt({ root: session.root, operationId: id, stderr: ctx.stderr, state: interrupt });
    try {
        const terminal = await followTask({
            root: session.root, operationId: id, timeoutMs: waitSeconds * 1000,
            json, stdout: ctx.stdout, stderr: ctx.stderr, interrupt,
        });
        return settleTask(session.root, terminal, ctx, json, false);
    } finally {
        remove();
    }
}

async function passthrough(argv, ctx) {
    if (!piAvailable(ctx.env)) {
        throw new ChipdeckError("CapabilityUnavailable", `Pi 运行时未构建或缺失：${piBundlePath()}；先运行 scripts/build-cli.ps1，或使用 embit help 查看命令目录`);
    }
    const selected = takeRuntimeSelection(argv, PASSTHROUGH_SELECTION_FLAGS);
    const result = await runRuntimeInherit(ctx, selected.rest, resolveRuntimeProfile(selected.selection, ctx.env));
    if (result.signal) return EXIT.UNKNOWN;
    return result.status ?? EXIT.FAILED;
}

// 交互式入口（恢复会话、未识别参数透传）同样走产品运行时档案：只读工具 + 随包提示词/技能。
// 恢复入口接受 --mode/--domain/--skill；透传接受 --runtime-*，其余 argv 保持 Pi 语义。
function runRuntimeInherit(ctx, args, profile) {
    return runPiInherit(ctx, [...runtimeArguments(profile), ...args],
        runtimeEnvironment(profile, piEnv(ctx.env), ctx.cwd));
}

async function runSetup(rest, ctx, root = stateRoot(ctx.env)) {
    let json = false;
    let probe = false;
    let overwrite = false;
    let inputFile;
    for (let index = 0; index < rest.length; index++) {
        const token = rest[index];
        if (token === "--json") { if (json) throw new ChipdeckError("InvalidInput", "setup 参数 --json 重复"); json = true; }
        else if (token === "--probe") { if (probe) throw new ChipdeckError("InvalidInput", "setup 参数 --probe 重复"); probe = true; }
        else if (token === "--overwrite") { if (overwrite) throw new ChipdeckError("InvalidInput", "setup 参数 --overwrite 重复"); overwrite = true; }
        else if (token === "--input-file") {
            if (inputFile !== undefined) throw new ChipdeckError("InvalidInput", "setup 参数 --input-file 重复");
            inputFile = requireValue(rest[++index], "--input-file");
        } else if (token.startsWith("--input-file=")) {
            if (inputFile !== undefined) throw new ChipdeckError("InvalidInput", "setup 参数 --input-file 重复");
            inputFile = requireValue(token.slice("--input-file=".length), "--input-file");
        } else {
            throw new ChipdeckError("InvalidInput", `setup 不接受参数「${token}」；用法 embit setup [--input-file <非秘密JSON> [--probe] [--overwrite]] [--json]`);
        }
    }
    if (inputFile === undefined && (probe || overwrite)) {
        throw new ChipdeckError("InvalidInput", "setup --probe/--overwrite 需要 --input-file；无输入时 setup 只读报告步骤");
    }
    if (inputFile !== undefined) {
        const config = readSetupInputFile(inputFile);
        const dir = agentDir(ctx.env);
        const { probeResult, applied } = await withSetupLock(dir, async () => {
            const probeResult = probe ? await probeEndpoint(config.provider.endpoint, { model: config.provider.model }) : null;
            const applied = applySetup({ dir, config, probe: probeResult, overwrite });
            return { probeResult, applied };
        });
        const steps = setupSteps(ctx, root);
        const probeFailed = probeResult?.attempted === true && !applied.healthy;
        const action = {
            mode: applied.mode,
            healthy: applied.healthy,
            endpointReachable: applied.endpointReachable,
            modelVerified: applied.modelVerified,
            probe: applied.probe,
            credentialRef: config.provider.credentialRef,
            credentialResolution: "仅记录 CredentialRef，未解析（CLI 无 Host resolver 调用）；绑定文件不含凭据，真实请求不可用直至 Host 凭据接线（S02/S04 未交付）",
            files: applied.files,
        };
        if (json) {
            printJson(ctx.stdout, queryResult({ commandId: "setup", state: probeFailed ? "unavailable" : "completed", data: { setup: steps, action } }));
        } else {
            const lines = [
                `Embit setup（embit ${VERSION}）：`,
                `  动作：${applied.mode}；端点可达：${applied.endpointReachable ? "是" : "否"}；目标模型已验证：${applied.modelVerified ? "是" : "否"}；模型健康(需端点+模型验证)：${applied.healthy ? "是" : "否（不标健康）"}；凭据与真实调用未由此证明`,
                `  探測：${applied.probe.detail}`,
                `  写入（代理目录 ${dir}）：${applied.files.join(", ")}`,
                `  凭据：${config.provider.credentialRef ? `仅记录既有 CredentialRef（${config.provider.credentialRef}），当前未解析/不可用（CLI 无 Host resolver 调用）` : "未绑定凭据引用；新秘密只能走 --credential-stdin，handler（S02/S04）未交付"}`,
            ];
            if (probeFailed) lines.push("探測失敗：保留草稿，未建立模型綁定；修正 endpoint 後以新輸入重跑。");
            printHuman(ctx.stdout, lines);
        }
        return probeFailed ? EXIT.UNAVAILABLE : EXIT.OK;
    }
    const steps = setupSteps(ctx, root);
    const ok = steps.every((step) => step.state === "ready");
    if (json) {
        printJson(ctx.stdout, queryResult({ commandId: "setup", state: ok ? "completed" : "unavailable", data: { setup: steps } }));
    } else {
        printHuman(ctx.stdout, [
            `Embit 首次使用 setup（embit ${VERSION}）：`,
            ...steps.map((step) => `  [${step.state === "ready" ? "就绪" : "缺项"}] ${step.id}：${step.detail}`),
            ok
                ? "所有步骤就绪；凭据 handler（S02/S04）仍未交接，本命令不接收凭据。"
                : "缺项步骤尚未就绪；按上表修复后重试。凭据 handler（S02/S04）未交接，本命令不接收凭据。",
        ]);
    }
    return ok ? EXIT.OK : EXIT.UNAVAILABLE;
}

function runDoctor(rest, ctx, root = stateRoot(ctx.env)) {
    const json = rest.includes("--json");
    if (rest.includes("--usb")) {
        if (process.platform !== "win32") throw new ChipdeckError("CapabilityUnavailable", "USB 诊断需要 Windows");
        let data;
        try { data = scanUsb(); } catch {
            throw new ChipdeckError("CapabilityUnavailable", "无法读取 PnPUtil 设备列表，请检查设备管理器");
        }
        emit(ctx, json, queryResult({ commandId: "doctor", data }), data.advice);
        return EXIT.OK;
    }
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
        name: "brand", ok: ["embit", "chipdeck"].includes(brand?.piConfig?.name),
        detail: ["embit", "chipdeck"].includes(brand?.piConfig?.name) ? `品牌 package.json：${manifestFile}` : `未见 embit 品牌 package.json：${manifestFile}`,
    });
    const bundle = piBundlePath(ctx.env);
    checks.push({ name: "pi-runtime", ok: existsSync(bundle), detail: existsSync(bundle) ? `Pi 运行时：${bundle}` : `缺少 Pi 运行时：${bundle}` });
    const assetsRoot = runtimeRoot(ctx.env);
    const assetsManifest = join(assetsRoot, "skills", "manifest.json");
    if (!existsSync(assetsManifest)) {
        // 源码树没有运行时负载；随包产品有 runtime/product.json，此时清单缺失必须报错。
        const packaged = existsSync(join(assetsRoot, "product.json"));
        checks.push({
            name: "bundled-skills", ok: !packaged,
            detail: packaged ? `缺少随包技能清单：${assetsManifest}` : `未组装随包运行时：${assetsRoot}`,
        });
    } else {
        const bundled = listSkills(ctx.env).skills.filter((skill) => skill.error);
        checks.push({
            name: "bundled-skills", ok: bundled.length === 0,
            detail: bundled.length === 0
                ? `随包技能已校验：${assetsManifest}`
                : `随包技能异常 ${bundled.length} 个：${bundled.map((skill) => `${skill.id}[${skill.error}]`).join(", ")}`,
        });
    }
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
        printHuman(ctx.stdout, [`Embit 诊断（embit ${VERSION}）：`, ...checks.map((check) => `  [${check.ok ? "通过" : "未通过"}] ${check.name}：${check.detail}`)]);
        if (!ok) ctx.stderr.write("诊断存在未通过项；按明细修复后重试，不把缺失当作已就绪。\n");
    }
    return ok ? EXIT.OK : EXIT.UNAVAILABLE;
}
