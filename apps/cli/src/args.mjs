// 参数解析：`--flag value` 与 `--flag=value` 等价；重复参数拒绝；不接受未声明位置参数。
// CLI 的 argv 已由 shell 结构化，不做管道、反引号、$() 或环境变量展开。

import { createHash } from "node:crypto";
import { lstatSync } from "node:fs";
import { isAbsolute } from "node:path";
import { ChipdeckError } from "./errors.mjs";

export const GLOBAL_FLAGS = {
    json: "flag",
    workspace: "value",
    project: "value",
    worktree: "value",
    session: "value",
    "task-run": "value",
    attempt: "value",
    "data-root": "value",
    "credential-stdin": "flag",
    "wait-timeout": "value",
};

// 便捷入口（首页/发现/agent）共用的控制参数；与 `chipdeck command` 的注册表参数同一套声明。
export const SESSION_FLAGS = {
    "data-root": "value",
    "credential-stdin": "flag",
    "wait-timeout": "value",
};

export const WAIT_TIMEOUT_RANGE = { min: 1, max: 600 };

export function takeSessionFlags(argv) {
    const values = new Map();
    const flags = new Set();
    const rest = [];
    for (let index = 0; index < argv.length; index++) {
        const token = String(argv[index]);
        if (!token.startsWith("--")) { rest.push(token); continue; }
        let name = token.slice(2);
        let inlineValue;
        const eq = name.indexOf("=");
        if (eq >= 0) {
            inlineValue = name.slice(eq + 1);
            name = name.slice(0, eq);
        }
        const kind = SESSION_FLAGS[name];
        if (!kind) { rest.push(token); continue; }
        if (values.has(name) || flags.has(name)) {
            throw new ChipdeckError("InvalidInput", `重复参数 --${name}；保留原稿并只传一次`);
        }
        if (kind === "flag") {
            if (inlineValue !== undefined) throw new ChipdeckError("InvalidInput", `--${name} 是开关，不接受值`);
            flags.add(name);
            continue;
        }
        const value = inlineValue ?? argv[++index];
        if (value === undefined || String(value).startsWith("--")) {
            throw new ChipdeckError("InvalidInput", `参数 --${name} 缺少值`);
        }
        values.set(name, String(value));
    }
    return { rest, values, flags };
}

export function assertSessionFlags(values, flags) {
    if (values.has("data-root")) {
        const root = values.get("data-root");
        if (!isAbsolute(root)) throw new ChipdeckError("InvalidInput", `--data-root 必须是绝对路径：${root}`);
        const stat = lstatSync(root, { throwIfNoEntry: false });
        if (stat && !stat.isDirectory()) throw new ChipdeckError("InvalidInput", `--data-root 必须是目录：${root}`);
    }
    if (values.has("wait-timeout")) {
        const raw = values.get("wait-timeout");
        const seconds = Number(raw);
        if (!/^\d+$/.test(raw) || seconds < WAIT_TIMEOUT_RANGE.min || seconds > WAIT_TIMEOUT_RANGE.max) {
            throw new ChipdeckError("InvalidInput", `--wait-timeout 必须是 ${WAIT_TIMEOUT_RANGE.min}–${WAIT_TIMEOUT_RANGE.max} 的整数秒：${raw}`);
        }
    }
    if (flags.has("credential-stdin") && values.has("input-file")) {
        throw new ChipdeckError("InvalidInput", "--credential-stdin 与 --input-file 互斥；凭据走 stdin，业务输入走文件");
    }
}

export function parseFlags(argv, command) {
    const declared = new Map(Object.entries(GLOBAL_FLAGS));
    for (const param of command.params ?? []) declared.set(param.name, param.value);

    const values = new Map();
    const flags = new Set();
    for (let index = 0; index < argv.length; index++) {
        const token = String(argv[index]);
        if (!token.startsWith("--")) {
            throw new ChipdeckError("InvalidInput", `不接受未声明位置参数：「${token}」；斜杠命令只接受 /别名 --参数 值`);
        }
        let name = token.slice(2);
        let inlineValue;
        const eq = name.indexOf("=");
        if (eq >= 0) {
            inlineValue = name.slice(eq + 1);
            name = name.slice(0, eq);
        }
        const kind = declared.get(name);
        if (!kind) {
            throw new ChipdeckError("InvalidInput", `未知参数 --${name}；用 chipdeck help --command ${command.id} 查看同版帮助`);
        }
        if (values.has(name) || flags.has(name)) {
            throw new ChipdeckError("InvalidInput", `重复参数 --${name}；保留原稿并只传一次`);
        }
        if (kind === "flag") {
            if (inlineValue !== undefined) throw new ChipdeckError("InvalidInput", `--${name} 是开关，不接受值`);
            flags.add(name);
            continue;
        }
        const value = inlineValue ?? argv[++index];
        if (value === undefined || String(value).startsWith("--")) {
            throw new ChipdeckError("InvalidInput", `参数 --${name} 缺少值`);
        }
        values.set(name, String(value));
    }
    return { values, flags };
}

export function has(values, flags, name) {
    return values.has(name) || flags.has(name);
}

export function canonicalJson(value) {
    if (value === null || typeof value !== "object") return JSON.stringify(value);
    if (Array.isArray(value)) return `[${value.map(canonicalJson).join(",")}]`;
    const keys = Object.keys(value).sort();
    return `{${keys.map((key) => `${JSON.stringify(key)}:${canonicalJson(value[key])}`).join(",")}}`;
}

export function sha256Hex(text) {
    return createHash("sha256").update(text, "utf8").digest("hex");
}

export function contextIdentity(values) {
    const parts = [];
    for (const key of ["workspace", "project", "worktree", "session", "task-run", "attempt"]) {
        if (values.has(key)) parts.push(`${key}=${values.get(key)}`);
    }
    return parts.length ? sha256Hex(parts.join("&")).slice(0, 16) : "rootless";
}

export function newOperationId() {
    return globalThis.crypto.randomUUID();
}

export function assertUuid(id, label) {
    if (!/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(String(id ?? ""))) {
        throw new ChipdeckError("InvalidInput", `${label} 必须是 UUID：「${id ?? ""}」`);
    }
    return String(id);
}
