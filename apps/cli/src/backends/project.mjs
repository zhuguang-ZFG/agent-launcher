// 工程打开：只做目录核对与只读标记识别，记录关联；不执行项目脚本。
// 预览冻结 {path, projectId, candidates}，执行按 preview-id/digest 核对后写关联。

import { existsSync, readdirSync, realpathSync, statSync } from "node:fs";
import { basename, join } from "node:path";
import { ChipdeckError } from "../errors.mjs";
import { inspectEspIdf } from "./esp-idf.mjs";
import { canonicalJson, sha256Hex } from "../args.mjs";
import { loadPreview, loadProjects, savePreview, saveProjects } from "../state.mjs";

const MARKERS = ["package.json", "CMakeLists.txt", "platformio.ini", "pyproject.toml", "Cargo.toml", "go.mod", ".git"];

/**
 * Project identity is a deterministic UUID derived from the canonical path
 * digest, so the same directory always opens as the same project and the id
 * satisfies the Host session contract (Uuid) without a registration round-trip.
 * This is a SHA-256 path digest laid out as a UUID (version nibble 5), not RFC 4122 name-based SHA-1.
 */
function projectUuid(canonicalPath) {
    // Case is preserved: directories differing only by case on case-sensitive
    // volumes are distinct projects; realpathSync already canonicalizes spelling.
    const digest = sha256Hex(canonicalPath);
    const variant = ((Number.parseInt(digest[16], 16) & 0x3) | 0x8).toString(16);
    return `${digest.slice(0, 8)}-${digest.slice(8, 12)}-5${digest.slice(13, 16)}-${variant}${digest.slice(17, 20)}-${digest.slice(20, 32)}`;
}

export function inspectProjectPath(rawPath) {
    const requested = String(rawPath ?? "").trim();
    if (!requested) throw new ChipdeckError("InvalidInput", "--path 不能为空");
    let canonical;
    try {
        canonical = realpathSync(requested);
    } catch (error) {
        throw new ChipdeckError("InvalidInput", `工程目录不存在或不可访问（${error.code ?? "unknown"}）：${requested}`);
    }
    if (!statSync(canonical).isDirectory()) throw new ChipdeckError("InvalidInput", `--path 必须是目录：${requested}`);
    const candidates = [];
    for (const marker of MARKERS) {
        const candidate = join(canonical, marker);
        if (existsSync(candidate)) candidates.push({ kind: marker, path: candidate });
    }
    let solutionFiles = [];
    try {
        solutionFiles = readdirSync(canonical).filter((name) => name.toLowerCase().endsWith(".sln")).slice(0, 8);
    } catch { /* 不可列举时保留已识别标记 */ }
    for (const name of solutionFiles) candidates.push({ kind: ".sln", path: join(canonical, name) });
    const projectId = projectUuid(canonical);
    const embedded = inspectEspIdf(canonical);
    return { projectId, path: canonical, name: basename(canonical), candidates, ...(embedded && { embedded }) };
}

export function createPreview(root, inspected) {
    return savePreview(root, {
        dto: {
            commandId: "project.open",
            path: inspected.path,
            projectId: inspected.projectId,
            name: inspected.name,
            candidates: inspected.candidates,
            ...(inspected.embedded && { embedded: inspected.embedded }),
            associationFile: join(root, "CliState", "projects.json"),
        },
    });
}

export function executeProjectOpen(root, preview, operationId) {
    const dto = preview.dto;
    if (!existsSync(dto.path)) {
        throw new ChipdeckError("PreviewStale", `预览目录已不存在：${dto.path}；重新打开并生成新预览`);
    }
    let canonical;
    try {
        canonical = realpathSync(dto.path);
    } catch {
        throw new ChipdeckError("PreviewStale", `预览目录不可访问：${dto.path}；生成新预览`);
    }
    if (canonical !== dto.path) {
        throw new ChipdeckError("PreviewStale", "预览路径的真实身份已变化（符号链接或大小写）；生成新预览");
    }
    const projects = loadProjects(root);
    const entry = {
        projectId: dto.projectId, path: dto.path, name: dto.name,
        candidates: dto.candidates, operationId, openedAt: new Date().toISOString(),
    };
    // Migrate legacy prj_<hash> associations: the same canonical path re-opened
    // under its deterministic UUID replaces the legacy entry instead of duplicating it.
    const index = projects.projects.findIndex((item) => item.projectId === dto.projectId
        || item.path === dto.path);
    if (index >= 0) projects.projects[index] = entry;
    else projects.projects.push(entry);
    saveProjects(root, projects);
    return entry;
}

export function projectFingerprint(preview) {
    return sha256Hex(canonicalJson(preview.dto));
}
