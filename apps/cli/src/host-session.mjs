// F11：CLI 只经 Host 的同一用户命名管道附着会话；不启动 workspace，也不建立并行会话存储。
// 管道对端身份由 Host 原生客户端核验（实际进程 PID/启动时间/镜像摘要），本模块只负责
// 发现 owner 文件、调用该原生客户端并校验结构化回执。

import { spawn } from "node:child_process";
import { createHash } from "node:crypto";
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import { ChipdeckError } from "./errors.mjs";

const MAX_OUTPUT = 1024 * 1024;
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

function requireUuid(value, name) {
    if (typeof value !== "string" || !UUID.test(value))
        throw new ChipdeckError("InvalidInput", `${name} 不是合法 UUID`, { field: name });
    return value.toLowerCase();
}

/** @param {string} [start] @returns {{ path: string, descriptor: any }} */
export function findHostOwner(start = process.cwd()) {
    let directory = resolve(start);
    for (;;) {
        const path = join(directory, ".chipdeck-owner.json");
        let text;
        try {
            text = readFileSync(path, "utf8");
        } catch (error) {
            if (error?.code !== "ENOENT")
                throw new ChipdeckError("HostAuthorityUnavailable", `无法读取 ${path}`, { path, cause: error?.code });
            const parent = dirname(directory);
            if (parent === directory)
                throw new ChipdeckError("HostAuthorityUnavailable", "当前目录不在已绑定 Host 的根目录内", { path });
            directory = parent;
            continue;
        }
        try {
            return { path, descriptor: JSON.parse(text) };
        } catch (error) {
            throw new ChipdeckError("HostAuthorityUnavailable", `${path} 不是合法 JSON`, { path, cause: error?.message });
        }
    }
}

function hostCommand(explicit, env) {
    if (explicit) return explicit;
    if (env.CHIPDECK_HOST_EXECUTABLE) return env.CHIPDECK_HOST_EXECUTABLE;
    for (const name of ["AgentLauncher.Host.exe", "ChipDeck.Host.exe"]) {
        const sibling = join(dirname(process.execPath), name);
        if (existsSync(sibling)) return sibling;
    }
    throw new ChipdeckError("HostAuthorityUnavailable",
        "找不到 Host 可执行文件（AgentLauncher.Host.exe/ChipDeck.Host.exe）；设置 CHIPDECK_HOST_EXECUTABLE 后重试，不用 Node 直接信任同名管道");
}

function execute(command, args, timeoutMs, env) {
    return new Promise((resolvePromise, reject) => {
        let settled = false;
        let bytes = 0;
        const stdout = [];
        const stderr = [];
        const child = spawn(command, args, { env, windowsHide: true, stdio: ["ignore", "pipe", "pipe"] });
        // The helper may already have written the request. A timeout therefore cannot
        // prove that no Host session was created; the caller must keep the freeze.
        const timer = setTimeout(() => finish(new ChipdeckError("ResultUnknown",
            "Host 会话客户端超时；请求可能已发出，结果未知", { command })), timeoutMs);
        function finish(error, value) {
            if (settled) return;
            settled = true;
            clearTimeout(timer);
            try { child.kill(); } catch { /* 已退出 */ }
            if (error) reject(error); else resolvePromise(value);
        }
        function collect(target, chunk) {
            bytes += chunk.length;
            if (bytes > MAX_OUTPUT)
                return finish(new ChipdeckError("ResultUnknown",
                    "Host 会话客户端输出超出上限；请求可能已发出，结果未知"));
            target.push(chunk);
        }
        child.stdout.on("data", (chunk) => collect(stdout, chunk));
        child.stderr.on("data", (chunk) => collect(stderr, chunk));
        child.on("error", (error) => finish(new ChipdeckError("HostAuthorityUnavailable",
            "Host 会话客户端启动失败", { command, cause: error?.code })));
        child.on("close", (code) => finish(null, { code,
            stdout: Buffer.concat(stdout).toString("utf8"), stderr: Buffer.concat(stderr).toString("utf8") }));
    });
}

/**
 * @param {{ sessionId: string, create?: boolean, projectId?: string, targetId?: string, cwd?: string,
 *     ownerPath?: string, hostExecutable?: string, hostArguments?: string[], env?: Record<string, string | undefined>,
 *     timeoutMs?: number }} options
 * @returns {Promise<any>}
 */
export async function attachHostSession({ sessionId, create = false, projectId, targetId, cwd = process.cwd(),
    ownerPath, hostExecutable, hostArguments = [], env = process.env, timeoutMs = 8000 } = {}) {
    requireUuid(sessionId, "sessionId");
    if (projectId !== undefined) requireUuid(projectId, "projectId");
    if (targetId !== undefined) requireUuid(targetId, "targetId");
    const owner = ownerPath ?? findHostOwner(cwd).path;
    const args = [...hostArguments, "session", "attach", "--owner", owner, "--session-id", sessionId];
    if (create) args.push("--create");
    if (projectId !== undefined) args.push("--project-id", projectId);
    if (targetId !== undefined) args.push("--target-id", targetId);
    const outcome = await execute(hostCommand(hostExecutable, env), args, timeoutMs, env);
    let response;
    try {
        response = JSON.parse(outcome.stdout);
    } catch {
        // A helper that exits without a receipt may have sent the request before dying.
        // Treat the outcome as unknown, not as a safe pre-send failure.
        throw new ChipdeckError("ResultUnknown",
            "Host 会话客户端没有返回可解析回执；Host 可能已创建会话，结果未知",
            { sessionId, create, exitCode: outcome.code });
    }
    if (response?.error) {
        // The native client must prove that no Host mutation was possible. A missing
        // flag (older/mismatched helper) is treated as uncertain, never as safe.
        if (response.error === "SessionAttachUncertain" || response.hostMayHaveMutated !== false) {
            throw new ChipdeckError("ResultUnknown",
                "Host 会话附着结果未知；创建可能已发生，不重放",
                { sessionId, create, nativeCode: response.error,
                    hostMayHaveMutated: response.hostMayHaveMutated ?? null, exitCode: outcome.code });
        }
        throw new ChipdeckError(response.error, "Host 拒绝附着该会话",
            { code: response.error, sessionId, create, exitCode: outcome.code });
    }
    const result = response?.result;
    if (!result || result.sessionId !== sessionId || typeof result.created !== "boolean" ||
        !result.snapshot || result.snapshot.sessionId !== sessionId)
        throw new ChipdeckError("ResultUnknown",
            "Host 会话回执不完整；Host 可能已创建会话，结果未知",
            { sessionId, create, exitCode: outcome.code });
    return result;
}

/**
 * Read only existence/revision/phase. Unlike `session.snapshot`, this projection never
 * writes paged artifacts, so ACK-loss probes can repeat without mutating the ledger.
 * @param {{ sessionId: string, cwd?: string, ownerPath?: string, hostExecutable?: string,
 *     hostArguments?: string[], env?: Record<string, string | undefined>, timeoutMs?: number }} options
 */
export async function queryHostSessionState({ sessionId, cwd = process.cwd(), ownerPath,
    hostExecutable, hostArguments = [], env = process.env, timeoutMs = 8000 } = {}) {
    requireUuid(sessionId, "sessionId");
    const owner = ownerPath ?? findHostOwner(cwd).path;
    const args = [...hostArguments, "session", "state", "--owner", owner, "--session-id", sessionId];
    const outcome = await execute(hostCommand(hostExecutable, env), args, timeoutMs, env);
    let response;
    try {
        response = JSON.parse(outcome.stdout);
    } catch {
        throw new ChipdeckError("HostAuthorityUnavailable",
            "Host 状态客户端没有返回可解析回执", { sessionId, exitCode: outcome.code });
    }
    if (response?.error)
        throw new ChipdeckError(response.error, "Host 拒绝读取会话状态",
            { sessionId, exitCode: outcome.code });
    const result = response?.result;
    if (!result || result.sessionId !== sessionId || !Number.isSafeInteger(result.revision) ||
        result.revision < 0 || typeof result.phase !== "string")
        throw new ChipdeckError("HostAuthorityUnavailable",
            "Host 会话状态回执不完整", { sessionId, exitCode: outcome.code });
    return result;
}

/**
 * Like findHostOwner, but a clean absence (no owner file in any ancestor)
 * returns undefined instead of throwing. Unreadable owner files still fail
 * closed; malformed descriptors are rejected by the native client call.
 * @param {string} [start] @returns {string | undefined} absolute owner path
 */
export function probeHostOwner(start = process.cwd()) {
    let directory = resolve(start);
    for (;;) {
        const path = join(directory, ".chipdeck-owner.json");
        try {
            readFileSync(path, "utf8");
            return path;
        } catch (error) {
            if (error?.code !== "ENOENT")
                throw new ChipdeckError("HostAuthorityUnavailable", `无法读取 ${path}`, { path, cause: error?.code });
            const parent = dirname(directory);
            if (parent === directory) return undefined;
            directory = parent;
        }
    }
}

/**
 * Read-only enumeration of stored Host sessions via the native session list
 * verb; never creates a session.
 * @param {{ cwd?: string, ownerPath?: string, hostExecutable?: string,
 *     hostArguments?: string[], env?: Record<string, string | undefined>,
 *     timeoutMs?: number }} options
 */
export async function queryHostSessions({ cwd = process.cwd(), ownerPath,
    hostExecutable, hostArguments = [], env = process.env, timeoutMs = 8000 } = {}) {
    const owner = ownerPath ?? findHostOwner(cwd).path;
    const args = [...hostArguments, "session", "list", "--owner", owner];
    const outcome = await execute(hostCommand(hostExecutable, env), args, timeoutMs, env);
    let response;
    try {
        response = JSON.parse(outcome.stdout);
    } catch {
        throw new ChipdeckError("HostAuthorityUnavailable",
            "Host 会话列表客户端没有返回可解析回执", { exitCode: outcome.code });
    }
    if (response?.error)
        throw new ChipdeckError(response.error, "Host 拒绝枚举会话",
            { exitCode: outcome.code });
    const result = response?.result;
    if (!result || !Array.isArray(result.sessions)
        || result.sessions.some((item) => !item || !UUID.test(item.sessionId ?? "") || typeof item.phase !== "string"))
        throw new ChipdeckError("HostAuthorityUnavailable",
            "Host 会话列表回执不完整", { exitCode: outcome.code });
    return result;
}

/** Deterministic UUID-shaped identity for a text key (SHA-256 layout, version nibble 5). */
function uuidFromText(text) {
    const digest = createHash("sha256").update(text, "utf8").digest("hex");
    const variant = ((Number.parseInt(digest[16], 16) & 0x3) | 0x8).toString(16);
    return `${digest.slice(0, 8)}-${digest.slice(8, 12)}-5${digest.slice(13, 16)}-${variant}${digest.slice(17, 20)}-${digest.slice(20, 32)}`;
}

/**
 * Submit one prompt through the native session prompt verb. The draft
 * association is the caller's frozen submission identity: draftId is derived
 * deterministically from operationId (single-shot draft revision 0) until a
 * draft lifecycle exists; the native client binds the content digest. The
 * prompt travels through a bounded temp file removed after the exchange.
 * Timeout/oversize surface as ResultUnknown from execute(); a structured
 * Host refusal after send surfaces as SessionAttachUncertain.
 * @param {{ sessionId: string, operationId: string, prompt: string, cwd?: string,
 *     ownerPath?: string, hostExecutable?: string, hostArguments?: string[],
 *     env?: Record<string, string | undefined>, timeoutMs?: number }} options
 */
export async function submitHostPrompt({ sessionId, operationId, prompt, cwd = process.cwd(), ownerPath,
    hostExecutable, hostArguments = [], env = process.env, timeoutMs = 600_000 } = {}) {
    requireUuid(sessionId, "sessionId");
    requireUuid(operationId, "operationId");
    if (typeof prompt !== "string" || prompt.length === 0 || prompt.length > 1048576)
        throw new ChipdeckError("InvalidInput", "prompt 长度须为 1..1048576 字符", { field: "prompt" });
    const owner = ownerPath ?? findHostOwner(cwd).path;
    const draftId = uuidFromText(operationId);
    const dir = mkdtempSync(join(tmpdir(), "embit-prompt-"));
    const promptFile = join(dir, "prompt.txt");
    try {
        writeFileSync(promptFile, prompt, "utf8");
        const args = [...hostArguments, "session", "prompt", "--owner", owner,
            "--session-id", sessionId, "--operation-id", operationId,
            "--draft-id", draftId, "--draft-revision", "0",
            "--prompt-file", promptFile];
        let outcome;
        try {
            outcome = await execute(hostCommand(hostExecutable, env), args, timeoutMs, env);
        } catch (error) {
            // Timeout/output-cap failures may follow a completed send and must
            // reconcile as uncertain; a spawn failure proves no exchange ran.
            if (error instanceof ChipdeckError && error.code === "ResultUnknown")
                throw new ChipdeckError("SessionAttachUncertain",
                    "Host 提示客户端超时或输出超限；结果未知，先核对会话状态",
                    { sessionId, operationId, hostMayHaveMutated: true });
            throw error;
        }
        let response;
        try {
            response = JSON.parse(outcome.stdout);
        } catch {
            // Only a usage exit (2) proves failure before any exchange; every
            // other unparseable outcome may follow Host acceptance and must
            // be reconciled as uncertain, never treated as safe unavailability.
            if (outcome.code === 2)
                throw new ChipdeckError("HostAuthorityUnavailable",
                    "Host 不支持 session prompt（旧二进制）",
                    { sessionId, operationId, exitCode: outcome.code, hostMayHaveMutated: false });
            throw new ChipdeckError("SessionAttachUncertain",
                "Host 提示客户端没有返回可解析回执；结果未知，先核对会话状态",
                { sessionId, operationId, exitCode: outcome.code, hostMayHaveMutated: true });
        }
        if (response?.error) {
            const code = typeof response.error === "string" && response.error.length > 0
                ? response.error : "SessionAttachUncertain";
            if (response.hostMayHaveMutated === false) {
                // Definite pre-send refusal. Only HAU is fallback-eligible in
                // main; every other proven refusal surfaces as-is, never re-run.
                throw new ChipdeckError(code,
                    code === "HostAuthorityUnavailable" ? "Host 提示路径不可用" : "Host 拒绝提示提交",
                    { sessionId, operationId, exitCode: outcome.code, hostMayHaveMutated: false });
            }
            // Any error that does not prove non-mutation may follow acceptance,
            // whatever its code; reconcile as uncertain, never re-run locally.
            throw new ChipdeckError("SessionAttachUncertain", "Host 提示结果未知，先核对会话状态",
                { sessionId, operationId, exitCode: outcome.code, hostMayHaveMutated: true, nativeCode: code });
        }
        if (outcome.code !== 0)
            throw new ChipdeckError("SessionAttachUncertain",
                "Host 提示客户端以非零状态返回；结果未知，先核对会话状态",
                { sessionId, operationId, exitCode: outcome.code, hostMayHaveMutated: true });
        const result = response?.result;
        if (!result?.receipt || typeof result.receipt !== "object" || result.receipt.operationId !== operationId
            || typeof result.receipt.state !== "string" || typeof result.resumed !== "boolean")
            throw new ChipdeckError("SessionAttachUncertain",
                "Host 提示回执不完整；结果未知，先核对会话状态",
                { sessionId, operationId, exitCode: outcome.code, hostMayHaveMutated: true });
        return result;
    } finally {
        rmSync(dir, { recursive: true, force: true });
    }
}

/**
 * Read the authoritative snapshot without attaching or starting a turn. The native
 * helper performs the same owner/pipe peer verification as session attach.
 * @param {{ sessionId: string, pageSize?: number, cwd?: string, ownerPath?: string,
 *     hostExecutable?: string, hostArguments?: string[], env?: Record<string, string | undefined>,
 *     timeoutMs?: number }} options
 */
export async function queryHostSession({ sessionId, pageSize, cwd = process.cwd(), ownerPath,
    hostExecutable, hostArguments = [], env = process.env, timeoutMs = 8000 } = {}) {
    requireUuid(sessionId, "sessionId");
    if (pageSize !== undefined && (!Number.isSafeInteger(pageSize) || pageSize < 1 || pageSize > 64))
        throw new ChipdeckError("InvalidInput", "pageSize 必须是 1 到 64 的整数", { field: "pageSize" });
    const owner = ownerPath ?? findHostOwner(cwd).path;
    const args = [...hostArguments, "session", "status", "--owner", owner, "--session-id", sessionId];
    if (pageSize !== undefined) args.push("--page-size", String(pageSize));
    const outcome = await execute(hostCommand(hostExecutable, env), args, timeoutMs, env);
    let response;
    try {
        response = JSON.parse(outcome.stdout);
    } catch {
        throw new ChipdeckError("HostAuthorityUnavailable",
            "Host 状态客户端没有返回可解析回执", { sessionId, exitCode: outcome.code });
    }
    if (response?.error)
        throw new ChipdeckError(response.error, "Host 拒绝读取会话状态",
            { sessionId, exitCode: outcome.code });
    const result = response?.result;
    if (!result || result.sessionId !== sessionId || !Number.isSafeInteger(result.revision) ||
        result.revision < 0 || typeof result.phase !== "string" || !result.cursor)
        throw new ChipdeckError("HostAuthorityUnavailable",
            "Host 会话状态回执不完整", { sessionId, exitCode: outcome.code });
    return result;
}
