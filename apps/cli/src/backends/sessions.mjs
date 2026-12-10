// 会话恢复：沿 Pi 会话存储核对固定会话，检查工作目录兼容性后交给 Pi 打开；
// 不重放未知工具，不看「最近会话」。

import { existsSync, readdirSync, readFileSync, statSync } from "node:fs";
import { join } from "node:path";
import { ChipdeckError } from "../errors.mjs";
import { agentDir } from "./skills.mjs";

export function sessionsRoot(env = process.env) {
    if (env.EMBIT_SESSION_DIR || env.CHIPDECK_SESSION_DIR) return env.EMBIT_SESSION_DIR || env.CHIPDECK_SESSION_DIR;
    return join(agentDir(env), "sessions");
}

function walk(dir, depth, visit) {
    let entries;
    try {
        entries = readdirSync(dir, { withFileTypes: true });
    } catch {
        return;
    }
    for (const entry of entries) {
        const full = join(dir, entry.name);
        if (entry.isDirectory()) {
            if (depth > 0) walk(full, depth - 1, visit);
            continue;
        }
        if (entry.name.endsWith(".jsonl")) visit(full, entry.name);
    }
}

function readHeader(file) {
    try {
        const firstLine = readFileSync(file, "utf-8").split(/\r?\n/, 1)[0];
        const header = JSON.parse(firstLine);
        return header && header.type === "session" ? header : undefined;
    } catch {
        return undefined;
    }
}

export function findSession(env, sessionId) {
    const id = String(sessionId ?? "").trim();
    if (!id) throw new ChipdeckError("InvalidInput", "--session 不能为空");
    const root = sessionsRoot(env);
    if (!existsSync(root)) throw new ChipdeckError("InvalidInput", `没有可用的会话存储：${root}；不选择最近会话`);
    const matches = [];
    walk(root, 3, (file, name) => {
        if (!name.endsWith(`_${id}.jsonl`) && !name.endsWith(`${id}.jsonl`)) return;
        const header = readHeader(file);
        if (!header || header.id !== id) return;
        matches.push({ file, header, size: statSync(file).size, modifiedAt: statSync(file).mtime.toISOString() });
    });
    if (matches.length === 0) throw new ChipdeckError("InvalidInput", `会话「${id}」不存在；核对会话 ID 与存储目录，不猜最近会话`);
    if (matches.length > 1) {
        throw new ChipdeckError("InvalidInput", `会话「${id}」在多个目录重复出现：${matches.map((item) => item.file).join("；")}；先人工核对`);
    }
    const [session] = matches;
    const cwd = typeof session.header.cwd === "string" ? session.header.cwd : undefined;
    return {
        sessionId: id, file: session.file, cwd,
        cwdExists: cwd ? existsSync(cwd) : false,
        version: session.header.version, size: session.size, modifiedAt: session.modifiedAt,
    };
}

// 只读发现：列出存储中的真实会话头，不打开会话、不选择「最近会话」、不改写任何文件。
export function listSessions(env, limit = 50) {
    const root = sessionsRoot(env);
    if (!existsSync(root)) return { root, exists: false, truncated: false, sessions: [] };
    const sessions = [];
    let truncated = false;
    walk(root, 3, (file) => {
        const header = readHeader(file);
        if (!header || typeof header.id !== "string") return;
        if (sessions.length >= limit) { truncated = true; return; }
        const stat = statSync(file);
        const cwd = typeof header.cwd === "string" ? header.cwd : undefined;
        sessions.push({
            sessionId: header.id, file, cwd,
            cwdExists: cwd ? existsSync(cwd) : false,
            version: header.version, size: stat.size, modifiedAt: stat.mtime.toISOString(),
        });
    });
    sessions.sort((a, b) => (a.modifiedAt < b.modifiedAt ? 1 : a.modifiedAt > b.modifiedAt ? -1 : 0));
    return { root, exists: true, truncated, sessions };
}
