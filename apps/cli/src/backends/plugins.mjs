// 插件（Pi 包）查看：读取 Pi 设置的 packages 清单与本地 manifest；启用/停用不在本发行版代执行。

import { existsSync, readFileSync, statSync } from "node:fs";
import { join } from "node:path";
import { ChipdeckError } from "../errors.mjs";
import { agentDir } from "./skills.mjs";

function readSettings(file) {
    if (!existsSync(file)) return {};
    try {
        const parsed = JSON.parse(readFileSync(file, "utf-8").replace(/^\uFEFF/, ""));
        if (parsed === null || typeof parsed !== "object" || Array.isArray(parsed)) {
            throw new ChipdeckError("OperationFailed", `Pi 设置结构不受支持：${file}；保留原文件未覆盖`);
        }
        return parsed;
    } catch (error) {
        if (error instanceof ChipdeckError) throw error;
        throw new ChipdeckError("OperationFailed", `Pi 设置不是合法 JSON：${file}；保留原文件未核对`);
    }
}

export function listPlugins(env, cwd) {
    const userFile = join(agentDir(env), "settings.json");
    const currentProjectFile = join(cwd, ".embit", "settings.json");
    const legacyProjectFile = join(cwd, ".chipdeck", "settings.json");
    const projectFile = !existsSync(join(cwd, ".embit")) && existsSync(legacyProjectFile) ? legacyProjectFile : currentProjectFile;
    const packages = [];
    const collect = (settings, scope, file) => {
        for (const entry of settings.packages ?? []) {
            const source = typeof entry === "string" ? entry : entry?.source;
            if (typeof source !== "string" || !source) continue;
            packages.push({ source, scope, filtered: typeof entry === "object", settingsFile: file });
        }
    };
    collect(readSettings(userFile), "user", userFile);
    collect(readSettings(projectFile), "project", projectFile);
    return { packages };
}

function manifestFor(source) {
    if (!existsSync(source)) return undefined;
    try {
        if (!statSync(source).isDirectory()) return undefined;
    } catch {
        return undefined;
    }
    const manifestFile = join(source, "package.json");
    if (!existsSync(manifestFile)) return undefined;
    try {
        const manifest = JSON.parse(readFileSync(manifestFile, "utf-8").replace(/^\uFEFF/, ""));
        return { name: manifest.name, version: manifest.version, description: manifest.description, path: source };
    } catch {
        return undefined;
    }
}

export function inspectPlugin(env, cwd, id) {
    if (!id) throw new ChipdeckError("InvalidInput", "插件检查需要 --id（包来源）");
    const { packages } = listPlugins(env, cwd);
    const matches = packages.filter((entry) => entry.source === id);
    if (matches.length === 0) {
        throw new ChipdeckError("InvalidInput", `未找到插件来源「${id}」；用 --action list 查看已安装清单`);
    }
    return matches.map((entry) => ({
        ...entry,
        manifest: manifestFor(entry.source) ?? null,
        manifestNote: manifestFor(entry.source) ? undefined : "该来源由 Pi 包管理器安装，manifest 需在安装目录中核对",
    }));
}
