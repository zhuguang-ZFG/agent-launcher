// F11：CLI 只经 Host 的同一用户命名管道附着会话；不启动 workspace，也不建立并行会话存储。
// Host 是唯一权威，本模块只负责读取根目录的 owner 描述、绑定 nonce 并校验回执。

import { randomBytes } from "node:crypto";
import { readFileSync } from "node:fs";
import { createConnection } from "node:net";
import { dirname, join, resolve } from "node:path";
import { ChipdeckError } from "./errors.mjs";

const MAX_FRAME = 64 * 1024;
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

function requireUuid(value, name) {
    if (typeof value !== "string" || !UUID.test(value))
        throw new ChipdeckError("InvalidInput", `${name} 不是合法 UUID`, { field: name });
    return value;
}

function requireString(value, name) {
    if (typeof value !== "string" || value.length === 0)
        throw new ChipdeckError("HostAuthorityUnavailable", `owner 描述缺少 ${name}`, { field: name });
    return value;
}

/** @param {any} descriptor @returns {any} */
export function ownerBinding(descriptor) {
    if (!descriptor || typeof descriptor !== "object" || Array.isArray(descriptor))
        throw new ChipdeckError("HostAuthorityUnavailable", "owner 描述不是对象");
    if (descriptor.protocolVersion !== 1)
        throw new ChipdeckError("HostAuthorityUnavailable", "owner 描述协议版本不受支持");
    const dataRoot = descriptor.dataRoot;
    if (!dataRoot || typeof dataRoot !== "object" || Array.isArray(dataRoot))
        throw new ChipdeckError("HostAuthorityUnavailable", "owner 描述缺少 dataRoot");
    /** @type {Record<string, any>} */
    const binding = {
        rootId: requireUuid(dataRoot.rootId, "rootId"),
        restoreGeneration: requireUuid(descriptor.restoreGeneration, "restoreGeneration"),
        ownerId: requireUuid(descriptor.ownerId, "ownerId"),
        ownerEpoch: requireUuid(descriptor.ownerEpoch, "ownerEpoch"),
        userSid: requireString(descriptor.userSid, "userSid"),
        hostAuthorityId: requireUuid(descriptor.hostAuthorityId, "hostAuthorityId"),
        authorityEpoch: requireUuid(descriptor.authorityEpoch, "authorityEpoch"),
        rootClaimId: requireUuid(descriptor.hostClaimId, "hostClaimId"),
    };
    if (typeof descriptor.logonSessionId === "string" && descriptor.logonSessionId.length > 0)
        binding.ownerLogonSessionId = descriptor.logonSessionId;
    return binding;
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

function sendFrame(socket, bytes) {
    const header = Buffer.allocUnsafe(4);
    header.writeUInt32LE(bytes.length, 0);
    socket.write(header);
    socket.write(bytes);
}

function exchange(pipeName, bytes, timeoutMs) {
    return new Promise((resolvePromise, reject) => {
        let settled = false;
        let buffer = Buffer.alloc(0);
        let expected = -1;
        const socket = createConnection(pipeName);
        const timer = setTimeout(() => finish(new ChipdeckError("HostAuthorityUnavailable",
            "Host 会话管道在规定时间内没有回执", { pipe: pipeName })), timeoutMs);
        function finish(error, value) {
            if (settled) return;
            settled = true;
            clearTimeout(timer);
            socket.destroy();
            if (error) reject(error); else resolvePromise(value);
        }
        socket.on("error", (error) => finish(error?.code === "ENOENT"
            ? new ChipdeckError("HostAuthorityUnavailable", "Host 会话管道不可用", { pipe: pipeName, cause: error.code })
            : new ChipdeckError("HostAuthorityUnavailable", "Host 会话管道连接失败", { pipe: pipeName, cause: error?.code })));
        socket.on("connect", () => {
            if (bytes.length === 0 || bytes.length > MAX_FRAME)
                return finish(new ChipdeckError("InvalidContract", "会话请求帧超出上限"));
            sendFrame(socket, bytes);
        });
        socket.on("data", (chunk) => {
            buffer = buffer.length === 0 ? chunk : Buffer.concat([buffer, chunk]);
            if (expected < 0) {
                if (buffer.length < 4) return;
                expected = buffer.readUInt32LE(0);
                if (expected <= 0 || expected > MAX_FRAME)
                    return finish(new ChipdeckError("InvalidContract", "Host 回执帧超出上限"));
                buffer = buffer.subarray(4);
            }
            if (buffer.length < expected) return;
            const body = buffer.subarray(0, expected);
            finish(null, body);
        });
    });
}

/**
 * @param {{ sessionId: string, create?: boolean, projectId?: string, targetId?: string, cwd?: string,
 *     owner?: any, pipeName?: string, timeoutMs?: number }} options
 * @returns {Promise<any>}
 */
export async function attachHostSession({ sessionId, create = false, projectId, targetId, cwd = process.cwd(),
    owner, pipeName, timeoutMs = 5000 } = {}) {
    requireUuid(sessionId, "sessionId");
    if (projectId !== undefined) requireUuid(projectId, "projectId");
    if (targetId !== undefined) requireUuid(targetId, "targetId");
    const descriptor = owner ?? findHostOwner(cwd).descriptor;
    const binding = ownerBinding(descriptor);
    const endpoint = pipeName ?? `\\\\.\\pipe\\ChipDeck-Session-${binding.rootClaimId}`;
    const nonce = randomBytes(32).toString("hex");
    /** @type {Record<string, any>} */
    const request = { sessionId };
    if (create) request.create = true;
    if (projectId !== undefined) request.projectId = projectId;
    if (targetId !== undefined) request.targetId = targetId;
    const message = {
        protocolVersion: 1,
        name: "session.attach",
        nonce,
        authorityId: binding.hostAuthorityId,
        authorityEpoch: binding.authorityEpoch,
        owner: binding,
        request,
    };
    const body = Buffer.from(JSON.stringify(message), "utf8");
    if (body.length > MAX_FRAME)
        throw new ChipdeckError("InvalidContract", "会话请求帧超出上限");
    const reply = await exchange(endpoint, body, timeoutMs);
    let response;
    try {
        response = JSON.parse(reply.toString("utf8"));
    } catch {
        throw new ChipdeckError("InvalidContract", "Host 会话回执不是合法 JSON");
    }
    if (!response || response.protocolVersion !== 1 || response.nonce !== nonce)
        throw new ChipdeckError("OwnerIdentityMismatch", "Host 会话回执没有绑定本次请求");
    if (response.error) {
        throw new ChipdeckError(response.error, "Host 拒绝附着该会话", { code: response.error });
    }
    const result = response.result;
    if (!result || result.sessionId !== sessionId || typeof result.created !== "boolean" || !result.snapshot)
        throw new ChipdeckError("InvalidContract", "Host 会话回执缺少权威快照");
    return result;
}
