// 本地状态：预览冻结、客户端提交记录与工程关联。写入原子（同目录 tmp + rename），
// 损坏或未知既存数据只报错不覆盖为空。

import { existsSync, mkdirSync, readFileSync, renameSync, writeFileSync, unlinkSync } from "node:fs";
import { homedir } from "node:os";
import { dirname, join } from "node:path";
import { ChipdeckError } from "./errors.mjs";
import { canonicalJson, sha256Hex } from "./args.mjs";

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

export function stateRoot(env = process.env) {
    if (env.EMBIT_CLI_STATE_DIR || env.CHIPDECK_CLI_STATE_DIR) return env.EMBIT_CLI_STATE_DIR || env.CHIPDECK_CLI_STATE_DIR;
    const base = env.LOCALAPPDATA || join(homedir(), "AppData", "Local");
    const current = join(base, "Embit");
    const legacy = join(base, "ChipDeck");
    return !existsSync(current) && existsSync(legacy) ? legacy : current;
}

function ensure(filePath) {
    mkdirSync(dirname(filePath), { recursive: true });
}

export function readJson(filePath, label) {
    let text;
    try {
        text = readFileSync(filePath, "utf-8");
    } catch (error) {
        if (error.code === "ENOENT") return undefined;
        throw new ChipdeckError("OperationFailed", `读取${label}失败（${error.code ?? "unknown"}）：${filePath}`);
    }
    try {
        return JSON.parse(text.replace(/^\uFEFF/, ""));
    } catch {
        throw new ChipdeckError("OperationFailed", `${label}不是合法 JSON：${filePath}；保留原文件并人工核对，未覆盖`);
    }
}

export function writeJsonAtomic(filePath, value) {
    ensure(filePath);
    const temp = `${filePath}.${process.pid}.tmp`;
    writeFileSync(temp, `${JSON.stringify(value, null, 2)}\n`, { encoding: "utf-8", flag: "wx" });
    try {
        renameSync(temp, filePath);
    } catch (error) {
        try { unlinkSync(temp); } catch { /* 临时文件清理失败不掩盖原错误 */ }
        throw new ChipdeckError("OperationFailed", `原子保存失败（${error.code ?? "unknown"}）：${filePath}`);
    }
}

export function previewPath(root, previewId) {
    return join(root, "ClientPreviews", `${previewId}.json`);
}

export function submissionPath(root, rootIdentity, operationId) {
    return join(root, "ClientSubmissions", rootIdentity, `${operationId}.json`);
}

// The proposed Host session UUID is written before the attach request. If the reply
// is lost, this record is the only way to probe the same session instead of creating
// a second one. It is deliberately a sidecar so the frozen submission shape stays stable.
export function hostSessionPath(root, rootIdentity, operationId) {
    return `${submissionPath(root, rootIdentity, operationId)}.host.json`;
}

export function saveHostSession(root, rootIdentity, operationId, sessionId) {
    const file = hostSessionPath(root, rootIdentity, operationId);
    const existing = readJson(file, "Host 会话恢复记录");
    if (existing !== undefined) {
        if (!existing || existing.schemaVersion !== 1 || existing.operationId !== operationId ||
            existing.sessionId !== sessionId) {
            throw new ChipdeckError("OperationConflict", `操作 ${operationId} 已有不同的 Host 会话恢复记录；不覆盖、不重放`);
        }
        return { file, existing };
    }
    writeJsonAtomic(file, {
        schemaVersion: 1,
        operationId,
        sessionId,
        proposedAt: new Date().toISOString(),
    });
    return { file, existing: undefined };
}

export function loadHostSession(root, rootIdentity, operationId) {
    const file = hostSessionPath(root, rootIdentity, operationId);
    const stored = readJson(file, "Host 会话恢复记录");
    if (stored === undefined) return undefined;
    if (!stored || stored.schemaVersion !== 1 || stored.operationId !== operationId ||
        typeof stored.sessionId !== "string" || !UUID.test(stored.sessionId)) {
        throw new ChipdeckError("OperationFailed",
            `Host 会话恢复记录结构不受支持：${file}；保留原文件并人工核对，未覆盖`);
    }
    return stored;
}

export function savePreview(root, preview) {
    const previewId = `pv_${sha256Hex(canonicalJson(preview.dto)).slice(0, 16)}`;
    const digest = `sha256:${sha256Hex(canonicalJson({ previewId, dto: preview.dto }))}`;
    const file = previewPath(root, previewId);
    const existing = readJson(file, "预览冻结文件");
    if (existing) {
        if (existing.digest !== digest) {
            throw new ChipdeckError("OperationConflict", `预览 ${previewId} 已存在且内容不同；不覆盖既有冻结预览`);
        }
        return { previewId, digest, file, dto: existing.dto };
    }
    writeJsonAtomic(file, { schemaVersion: 1, previewId, digest, createdAt: new Date().toISOString(), dto: preview.dto });
    return { previewId, digest, file, dto: preview.dto };
}

export function loadPreview(root, previewId, digest) {
    const file = previewPath(root, String(previewId ?? ""));
    const stored = readJson(file, "预览冻结文件");
    if (!stored) throw new ChipdeckError("PreviewMissing", `未找到预览 ${previewId}；重新用 --preview 生成`);
    if (!digest || stored.digest !== digest) {
        throw new ChipdeckError("PreviewStale", `预览摘要不匹配（期望 ${stored.digest}）；生成新预览，不沿用旧批准`);
    }
    return stored;
}

export function saveSubmission(root, rootIdentity, operationId, frozen) {
    const file = submissionPath(root, rootIdentity, operationId);
    const existing = readJson(file, "客户端提交记录");
    if (existing) {
        if (canonicalJson(existing.frozen) !== canonicalJson(frozen)) {
            throw new ChipdeckError("OperationConflict", `操作 ${operationId} 已冻结为不同提交；不覆盖、不重放`);
        }
        return { file, existing };
    }
    writeJsonAtomic(file, { schemaVersion: 1, operationId, savedAt: new Date().toISOString(), frozen });
    return { file, existing: undefined };
}

export function loadSubmission(root, rootIdentity, operationId) {
    return readJson(submissionPath(root, rootIdentity, operationId), "客户端提交记录");
}

export function completionPath(root, rootIdentity, operationId) {
    return `${submissionPath(root, rootIdentity, operationId)}.done.json`;
}

// 权威终态只在本进程亲眼看到结果后记录；没有记录的操作按未知处理，不重放。
export function saveCompletion(root, rootIdentity, operationId, data) {
    const file = completionPath(root, rootIdentity, operationId);
    const existing = readJson(file, "操作终态记录");
    if (existing) {
        if (canonicalJson(existing.data) !== canonicalJson(data)) {
            throw new ChipdeckError("OperationConflict", `操作 ${operationId} 已有不同终态记录；保留原记录，不覆盖`);
        }
        return { file, existing };
    }
    writeJsonAtomic(file, { schemaVersion: 1, operationId, recordedAt: new Date().toISOString(), data });
    return { file, existing: undefined };
}

export function loadCompletion(root, rootIdentity, operationId) {
    return readJson(completionPath(root, rootIdentity, operationId), "操作终态记录");
}

export function projectsFile(root) {
    return join(root, "CliState", "projects.json");
}

export function loadProjects(root) {
    const stored = readJson(projectsFile(root), "工程关联记录");
    if (stored === undefined) return { schemaVersion: 1, projects: [] };
    if (!stored || stored.schemaVersion !== 1 || !Array.isArray(stored.projects)) {
        throw new ChipdeckError("OperationFailed", `工程关联记录结构不受支持：${projectsFile(root)}；保留原文件未覆盖`);
    }
    return stored;
}

export function saveProjects(root, projects) {
    const file = projectsFile(root);
    const existing = readJson(file, "工程关联记录");
    if (existing !== undefined && (!existing || existing.schemaVersion !== 1)) {
        throw new ChipdeckError("OperationFailed", `工程关联记录结构不受支持：${file}；保留原文件未覆盖`);
    }
    writeJsonAtomic(file, projects);
}

export function ensureStateWritable(root) {
    mkdirSync(join(root, "CliState"), { recursive: true });
    return true;
}
