// 工程打开：只做目录核对与只读标记识别，记录关联；不执行项目脚本。
// 预览冻结 {path, projectId, candidates}，执行按 preview-id/digest 核对后写关联。

import { existsSync, readdirSync, realpathSync, statSync } from "node:fs";
import { basename, join } from "node:path";
import { ChipdeckError } from "../errors.mjs";
import { canonicalJson, sha256Hex } from "../args.mjs";
import { loadPreview, loadProjects, savePreview, saveProjects } from "../state.mjs";

const MARKERS = ["package.json", "CMakeLists.txt", "platformio.ini", "pyproject.toml", "Cargo.toml", "go.mod", ".git"];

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
    const projectId = `prj_${sha256Hex(canonical.toLowerCase()).slice(0, 16)}`;
    return { projectId, path: canonical, name: basename(canonical), candidates };
}

export function createPreview(root, inspected) {
    return savePreview(root, {
        dto: {
            commandId: "project.open",
            path: inspected.path,
            projectId: inspected.projectId,
            name: inspected.name,
            candidates: inspected.candidates,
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
    if (canonical.toLowerCase() !== dto.path.toLowerCase()) {
        throw new ChipdeckError("PreviewStale", "预览路径的真实身份已变化（符号链接或大小写）；生成新预览");
    }
    const projects = loadProjects(root);
    const entry = {
        projectId: dto.projectId, path: dto.path, name: dto.name,
        candidates: dto.candidates, operationId, openedAt: new Date().toISOString(),
    };
    const index = projects.projects.findIndex((item) => item.projectId === dto.projectId);
    if (index >= 0) projects.projects[index] = entry;
    else projects.projects.push(entry);
    saveProjects(root, projects);
    return entry;
}

export function projectFingerprint(preview) {
    return sha256Hex(canonicalJson(preview.dto));
}
