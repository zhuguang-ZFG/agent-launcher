// 技能查看：只读扫描 Embit 代理目录下的技能包；加载只返回固定版本文本，不授予脚本权限。

import { existsSync, readdirSync, readFileSync, realpathSync, statSync } from "node:fs";
import { createHash } from "node:crypto";
import { homedir } from "node:os";
import { isAbsolute, join, relative, resolve, sep } from "node:path";
import { ChipdeckError } from "../errors.mjs";
import { sha256Hex } from "../args.mjs";
// 运行时根解析复用运行时档案；函数声明提升，静态环（pi→skills→runtime-profile→pi）不会在初始化期取值。
import { runtimeRoot } from "../runtime-profile.mjs";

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

function scanInstalledSkills(root) {
    const skills = [];
    for (const entry of readdirSync(root)) {
        try {
            if (!statSync(join(root, entry)).isDirectory()) continue;
            const skill = readSkill(root, entry);
            if (!skill) continue;
            skills.push({ id: skill.id, version: skill.version, description: skill.description, path: skill.file, directory: skill.directory, source: "agent" });
        } catch (error) {
            if (error instanceof ChipdeckError) throw error;
            skills.push({ id: entry, version: "unknown", description: "", path: join(root, entry), error: error.code ?? "read-failed", source: "agent" });
        }
    }
    return skills;
}

/** 判断解析后的真实路径是否仍在 bundle 根内。 */
function isInside(base, target) {
    const rel = relative(base, target);
    return rel !== "" && rel !== ".." && !rel.startsWith(`..${sep}`) && !isAbsolute(rel);
}

/** 读取清单内逐技能许可记录；字段不完整时返回 undefined，不在运行时推断许可。 */
function readLicense(item) {
    const license = item?.license;
    if (license === null || typeof license !== "object" || Array.isArray(license)) return undefined;
    const spdx = typeof license.spdx === "string" ? license.spdx : "";
    const copyright = typeof license.copyright === "string" ? license.copyright : "";
    const licensePath = typeof license.licensePath === "string" ? license.licensePath : "";
    const noticePath = typeof license.noticePath === "string" ? license.noticePath : "";
    if (!spdx || !copyright || !licensePath || !noticePath) return undefined;
    return { spdx, copyright, licensePath, noticePath };
}

/** 随包技能：以 runtime/skills/manifest.json 为准，逐项核对字节与摘要；没有运行时就没有随包技能。 */
function scanBundledSkills(env) {
    const root = join(runtimeRoot(env), "skills");
    const manifestPath = join(root, "manifest.json");
    const bundle = { manifestPath, version: "unknown", authorship: "unknown", upstreamTextCopied: undefined, licenseReview: { state: "missing" } };
    if (!existsSync(manifestPath)) return { root, bundle, skills: [] };
    let manifest;
    try {
        manifest = JSON.parse(readFileSync(manifestPath, "utf-8").replace(/^\uFEFF/, ""));
    } catch {
        return { root, bundle, skills: [{ id: "bundled-manifest", version: "unknown", description: "", path: manifestPath, error: "manifest-unreadable", source: "bundled" }] };
    }
    if (manifest === null || typeof manifest !== "object" || Array.isArray(manifest)) {
        return { root, bundle, skills: [{ id: "bundled-manifest", version: "unknown", description: "", path: manifestPath, error: "manifest-unreadable", source: "bundled" }] };
    }
    bundle.version = typeof manifest.bundleVersion === "string" && manifest.bundleVersion ? manifest.bundleVersion : "unknown";
    bundle.authorship = typeof manifest.authorship === "string" && manifest.authorship ? manifest.authorship : "unknown";
    bundle.upstreamTextCopied = typeof manifest.upstreamTextCopied === "boolean" ? manifest.upstreamTextCopied : undefined;
    const review = manifest.licenseReview;
    if (review !== null && typeof review === "object" && !Array.isArray(review)) {
        bundle.licenseReview = {
            state: typeof review.state === "string" && review.state ? review.state : "unknown",
            decisionPath: typeof review.decisionPath === "string" ? review.decisionPath : undefined,
        };
    }
    const base = resolve(root);
    const realBase = realpathSync(base);
    const skills = [];
    for (const item of Array.isArray(manifest.skills) ? manifest.skills : []) {
        const id = String(item.id ?? item.name ?? "");
        const version = String(item.version ?? "unknown");
        const file = resolve(base, String(item.path ?? ""));
        if (!file.startsWith(base + sep)) {
            skills.push({ id, version, description: "", path: file, error: "escapes-bundle", source: "bundled" });
            continue;
        }
        let bytes;
        let realFile;
        try {
            realFile = realpathSync(file);
            if (!isInside(realBase, realFile)) {
                skills.push({ id, version, description: "", path: file, error: "escapes-bundle", source: "bundled" });
                continue;
            }
            bytes = readFileSync(realFile);
        } catch {
            skills.push({ id, version, description: "", path: file, error: "read-failed", source: "bundled" });
            continue;
        }
        const digest = createHash("sha256").update(bytes).digest("hex");
        const expectedSha256 = String(item.sha256 ?? "");
        const expectedBytes = Number(item.bytes);
        const entry = {
            id, version, description: String(item.title ?? ""),
            path: realFile, directory: String(item.name ?? id), source: "bundled",
            sha256: expectedSha256, bytes: expectedBytes,
            authorship: typeof item.authorship === "string" ? item.authorship : undefined,
            license: readLicense(item),
        };
        if (bytes.byteLength !== expectedBytes || digest !== expectedSha256) entry.error = "manifest-mismatch";
        skills.push(entry);
    }
    return { root, bundle, skills };
}

export function listSkills(env = process.env) {
    const root = join(agentDir(env), "skills");
    const installed = existsSync(root) ? scanInstalledSkills(root) : [];
    const bundled = scanBundledSkills(env);
    // 同 ID 时用户安装的版本优先；随包资产只读，不回写代理目录。
    const merged = new Map();
    for (const skill of bundled.skills) merged.set(skill.id, skill);
    for (const skill of installed) {
        // Poteto is a signed bundled method asset; same-id user content cannot shadow it.
        if (skill.id === "chipdeck.poteto-method" && merged.get(skill.id)?.source === "bundled") continue;
        merged.set(skill.id, skill);
    }
    const skills = [...merged.values()].sort((a, b) => a.id.localeCompare(b.id));
    return { root, bundledRoot: bundled.root, bundle: bundled.bundle, skills };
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
    if (selected.source === "bundled") {
        const bundledRoot = join(runtimeRoot(env), "skills");
        const realFile = realpathSync(selected.path);
        if (!isInside(realpathSync(resolve(bundledRoot)), realFile)) {
            throw new ChipdeckError("CapabilityUnsupported", `随包技能「${selected.id}」路径逃逸；拒绝加载`);
        }
        const bytes = readFileSync(realFile);
        const digest = createHash("sha256").update(bytes).digest("hex");
        if (bytes.byteLength !== selected.bytes || digest !== selected.sha256) {
            throw new ChipdeckError("CapabilityUnsupported", `随包技能「${selected.id}」与清单不一致；拒绝加载`);
        }
        return {
            id: selected.id, version: selected.version, directory: selected.directory, description: selected.description,
            file: selected.path, text: bytes.toString("utf8"), source: "bundled",
            sha256: selected.sha256, bytes: selected.bytes,
            authorship: selected.authorship, license: selected.license,
        };
    }
    const skill = readSkill(join(agentDir(env), "skills"), selected.directory);
    return skill === undefined ? skill : { ...skill, source: "agent" };
}
