// 本地状态：预览冻结、客户端提交记录与工程关联。普通写入用同目录 tmp + rename；
// 客户端提交认领额外用硬链接保证“目标已存在即失败”，并发同 ID 只有一个赢家。
// 损坏或未知既存数据只报错不覆盖为空。

import { existsSync, linkSync, mkdirSync, readFileSync, renameSync, writeFileSync, unlinkSync } from "node:fs";
import { randomUUID } from "node:crypto";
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

// 原子认领：先写进程唯一临时文件，再用硬链接以“目标已存在即失败”的方式发布。
// 两个进程同时认领同一操作时，只有一个 link 成功，另一个得到 EEXIST，绝不覆盖。
function writeJsonExclusive(filePath, value) {
    ensure(filePath);
    const temp = `${filePath}.${process.pid}.${randomUUID()}.tmp`;
    try {
        writeFileSync(temp, `${JSON.stringify(value, null, 2)}\n`, { encoding: "utf-8", flag: "wx" });
        linkSync(temp, filePath);
        return true;
    } catch (error) {
        if (error.code === "EEXIST") return false;
        throw new ChipdeckError("OperationFailed", `原子认领失败（${error.code ?? "unknown"}）：${filePath}`);
    } finally {
        try { unlinkSync(temp); } catch { /* 发布成功后只保留目标硬链接 */ }
    }
}

export function previewPath(root, previewId) {
    return join(root, "ClientPreviews", `${previewId}.json`);
}

export function submissionPath(root, rootIdentity, operationId) {
    return join(root, "ClientSubmissions", rootIdentity, `${operationId}.json`);
}

// 079bfce 曾把候选 Host UUID 写在冻结提交旁的 sidecar 里，与冻结记录分成两次写入。
// 新记录把 UUID 并入同一条原子认领；这里只读旧 sidecar，供仍在途的旧操作恢复。
export function legacyHostSessionPath(root, rootIdentity, operationId) {
    return `${submissionPath(root, rootIdentity, operationId)}.host.json`;
}

export function loadLegacyHostSession(root, rootIdentity, operationId) {
    const file = legacyHostSessionPath(root, rootIdentity, operationId);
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

function validateSubmission(stored, file, operationId) {
    if (!stored || stored.schemaVersion !== 1 || stored.operationId !== operationId ||
        !stored.frozen || typeof stored.frozen !== "object") {
        throw new ChipdeckError("OperationFailed",
            `客户端提交记录结构不受支持：${file}；保留原文件并人工核对，未覆盖`);
    }
    if (stored.hostSessionId !== undefined &&
        (typeof stored.hostSessionId !== "string" || !UUID.test(stored.hostSessionId))) {
        throw new ChipdeckError("OperationFailed",
            `客户端提交记录中的 Host 会话 ID 不受支持：${file}；保留原文件并人工核对，未覆盖`);
    }
    return stored;
}

// 冻结提交与候选 Host UUID 必须一次认领成功，否则两个进程可能各自生成 UUID，
// 其中一个还会删掉另一个的冻结记录。硬链接发布保证只有一个认领者能继续向 Host 发请求。
// 返回值：existing 未定义表示本进程赢得认领；否则 record 是赢家的记录，只能复用、不能改写。
export function saveSubmission(root, rootIdentity, operationId, frozen, hostSessionId) {
    const file = submissionPath(root, rootIdentity, operationId);
    const record = {
        schemaVersion: 1,
        operationId,
        savedAt: new Date().toISOString(),
        frozen,
        ...(hostSessionId !== undefined ? { hostSessionId } : {}),
    };
    // 认领者可能在本进程 EEXIST 与读取之间安全回滚并删除记录；重试一次即可重新竞争。
    for (let attempt = 0; attempt < 2; attempt++) {
        if (writeJsonExclusive(file, record)) return { file, existing: undefined, record };
        const existing = readJson(file, "客户端提交记录");
        if (existing === undefined) continue;
        validateSubmission(existing, file, operationId);
        if (canonicalJson(existing.frozen) !== canonicalJson(frozen)) {
            throw new ChipdeckError("OperationConflict", `操作 ${operationId} 已冻结为不同提交；不覆盖、不重放`);
        }
        return { file, existing, record: existing };
    }
    throw new ChipdeckError("OperationFailed",
        `操作 ${operationId} 的提交认领在并发回滚中反复消失；未继续，先核对 ${file}`);
}

export function loadSubmission(root, rootIdentity, operationId) {
    const file = submissionPath(root, rootIdentity, operationId);
    const stored = readJson(file, "客户端提交记录");
    return stored === undefined ? undefined : validateSubmission(stored, file, operationId);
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
