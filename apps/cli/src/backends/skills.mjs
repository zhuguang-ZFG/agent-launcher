// 技能查看：只读扫描 Embit 代理目录下的技能包；加载只返回固定版本文本，不授予脚本权限。

import { existsSync, readdirSync, readFileSync, statSync } from "node:fs";
import { homedir } from "node:os";
import { join } from "node:path";
import { ChipdeckError } from "../errors.mjs";
import { sha256Hex } from "../args.mjs";

const MAX_SKILL_BYTES = 256 * 1024;

export function agentDir(env = process.env) {
    if (env.EMBIT_CODING_AGENT_DIR || env.CHIPDECK_CODING_AGENT_DIR) return env.EMBIT_CODING_AGENT_DIR || env.CHIPDECK_CODING_AGENT_DIR;
    const home = env.USERPROFILE || env.HOME || homedir();
    const current = join(home, ".embit", "agent");
    const legacy = join(home, ".chipdeck", "agent");
    return !existsSync(current) && existsSync(legacy) ? legacy : current;
}

function parseFrontmatter(text) {
    const meta = {};
    const match = /^---\r?\n([\s\S]*?)\r?\n---/.exec(text);
    if (!match) return meta;
    for (const line of match[1].split(/\r?\n/)) {
        const field = /^([A-Za-z][\w-]*):\s*(.*)$/.exec(line.trim());
        if (field) meta[field[1].toLowerCase()] = field[2].replace(/^["']|["']$/g, "");
    }
    return meta;
}

function readSkill(root, entry) {
    const file = join(root, entry, "SKILL.md");
    if (!existsSync(file)) return undefined;
    const text = readFileSync(file, "utf-8", { encoding: "utf-8" });
    if (text.length > MAX_SKILL_BYTES) throw new ChipdeckError("CapabilityUnsupported", `技能 ${entry} 超过 ${MAX_SKILL_BYTES} 字节上限`);
    const meta = parseFrontmatter(text);
    const id = meta.name || entry;
    const version = meta.version || `content-${sha256Hex(text).slice(0, 12)}`;
    return { id, version, directory: entry, description: meta.description || "", file, text };
}

export function listSkills(env = process.env) {
    const root = join(agentDir(env), "skills");
    if (!existsSync(root)) return { root, skills: [] };
    const skills = [];
    for (const entry of readdirSync(root)) {
        try {
            if (!statSync(join(root, entry)).isDirectory()) continue;
            const skill = readSkill(root, entry);
            if (!skill) continue;
            skills.push({ id: skill.id, version: skill.version, description: skill.description, path: skill.file, directory: skill.directory });
        } catch (error) {
            if (error instanceof ChipdeckError) throw error;
            skills.push({ id: entry, version: "unknown", description: "", path: join(root, entry), error: error.code ?? "read-failed" });
        }
    }
    skills.sort((a, b) => a.id.localeCompare(b.id));
    return { root, skills };
}

export function loadSkill(env, id, version) {
    if (!id) throw new ChipdeckError("InvalidInput", "技能检查/加载需要 --id");
    if (!version) throw new ChipdeckError("InvalidInput", "技能检查/加载必须携带固定 --version；不随 latest 漂移");
    const { skills } = listSkills(env);
    const matches = skills.filter((skill) => skill.id === id || skill.directory === id);
    if (matches.length === 0) throw new ChipdeckError("InvalidInput", `未找到技能「${id}」；用 --action list 查看已安装版本`);
    const selected = matches.find((skill) => skill.version === version);
    if (!selected) {
        throw new ChipdeckError("InvalidInput", `技能「${id}」固定版本不匹配（请求 ${version}；已安装 ${matches.map((skill) => skill.version).join(", ")}）`);
    }
    const skill = readSkill(join(agentDir(env), "skills"), selected.directory);
    return skill;
}
