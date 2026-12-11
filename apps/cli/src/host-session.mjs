// F11：CLI 只经 Host 的同一用户命名管道附着会话；不启动 workspace，也不建立并行会话存储。
// 管道对端身份由 Host 原生客户端核验（实际进程 PID/启动时间/镜像摘要），本模块只负责
// 发现 owner 文件、调用该原生客户端并校验结构化回执。

import { spawn } from "node:child_process";
import { existsSync, readFileSync } from "node:fs";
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
