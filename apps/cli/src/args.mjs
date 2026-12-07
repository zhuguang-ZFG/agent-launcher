// 参数解析：`--flag value` 与 `--flag=value` 等价；重复参数拒绝；不接受未声明位置参数。
// CLI 的 argv 已由 shell 结构化，不做管道、反引号、$() 或环境变量展开。

import { createHash } from "node:crypto";
import { ChipdeckError } from "./errors.mjs";

export const GLOBAL_FLAGS = {
    json: "flag",
    workspace: "value",
    project: "value",
    worktree: "value",
    session: "value",
    "task-run": "value",
    attempt: "value",
};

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
