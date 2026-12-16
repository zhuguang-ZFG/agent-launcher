// 产品运行时档案：agent run 只接受随包模式/领域/技能，冻结前验证资源存在且可组合。
// 运行时资源由 scripts/build-cli.ps1 组装到 <发行目录>/runtime；测试用 EMBIT_CLI_RUNTIME_ROOT 指向同构目录。

import { existsSync, readFileSync } from "node:fs";
import { join, resolve } from "node:path";
import { ChipdeckError } from "./errors.mjs";
import { productRoot } from "./backends/pi.mjs";

export const RUNTIME_MODES = Object.freeze(["ask", "plan", "build", "review", "debug", "research", "learn", "integration", "optimize"]);
export const RUNTIME_DOMAINS = Object.freeze({
    mcu: "chipdeck.domains.mcu",
    linux: "chipdeck.domains.linux",
    plc: "chipdeck.domains.plc",
    fpga: "chipdeck.domains.programmable-logic",
    "programmable-logic": "chipdeck.domains.programmable-logic",
});
export const DEFAULT_WORK_MODE = "ask";
export const MAX_SELECTED_SKILLS = 5;

// 发行目录只带预编译的 extension.js；源码检出（测试组装的 runtime）仍以 jiti 装载 extension.ts。
const compiledExtensionRelative = join("packages", "cli-runtime", "src", "extension.js");
const sourceExtensionRelative = join("packages", "cli-runtime", "src", "extension.ts");
const buildHint = "先运行 scripts/build-cli.ps1 组装发行目录";

function missing(detail) {
    throw new ChipdeckError("CapabilityUnavailable", `CLI 运行时资源缺失：${detail}；${buildHint}`);
}

function readJson(path, label) {
    if (!existsSync(path)) missing(`${label} ${path}`);
    try {
        return JSON.parse(readFileSync(path, "utf8").replace(/^\uFEFF/, ""));
    } catch {
        throw new ChipdeckError("OperationFailed", `CLI 运行时资源不可读：${label} ${path}`);
    }
}

export function runtimeRoot(env = process.env) {
    const override = env.EMBIT_CLI_RUNTIME_ROOT;
    if (typeof override === "string" && override.length > 0) return resolve(override);
    return join(productRoot(), "runtime");
}

export function runtimeExtensionPath(root) {
    const compiled = join(root, compiledExtensionRelative);
    return existsSync(compiled) ? compiled : join(root, sourceExtensionRelative);
}

function assertAssets(root) {
    const extension = runtimeExtensionPath(root);
    if (!existsSync(extension)) missing(`扩展 ${extension}`);
    if (!existsSync(join(root, "prompts", "modes-v2", "manifest.json"))) missing(`提示词包 ${join(root, "prompts", "modes-v2")}`);
    if (!existsSync(join(root, "skills", "manifest.json"))) missing(`随包技能 ${join(root, "skills")}`);
}

/** 解析并验证一次运行的档案选择；返回可写入任务记录、可复算的规范化选择。 */
export function resolveRuntimeProfile(selection = {}, env = process.env) {
    const workMode = selection.workMode ?? selection.mode ?? DEFAULT_WORK_MODE;
    if (typeof workMode !== "string" || !RUNTIME_MODES.includes(workMode)) {
        throw new ChipdeckError("InvalidInput", `--mode 只支持 ${RUNTIME_MODES.join("/")}；当前「${String(workMode)}」`);
    }
    const root = runtimeRoot(env);
    assertAssets(root);
    const bundleDirectory = join(root, "prompts", "modes-v2");
    const manifest = readJson(join(bundleDirectory, "manifest.json"), "提示词清单");
    if (!Array.isArray(manifest.modeBindings) || !manifest.modeBindings.some((binding) => binding.requiredMode === workMode)) {
        throw new ChipdeckError("CapabilityUnavailable", `提示词包没有模式 ${workMode} 的绑定；${buildHint}`);
    }
    let domain = selection.domain ?? null;
    if (domain === "") domain = null;
    if (domain !== null) {
        if (typeof domain !== "string" || !Object.hasOwn(RUNTIME_DOMAINS, domain)) {
            throw new ChipdeckError("InvalidInput", `--domain 只支持 ${Object.keys(RUNTIME_DOMAINS).join("/")}；当前「${String(domain)}」`);
        }
        const templateId = RUNTIME_DOMAINS[domain];
        if (!Array.isArray(manifest.templates) || !manifest.templates.some((template) => template.id === templateId)) {
            throw new ChipdeckError("CapabilityUnavailable", `提示词包没有领域模板 ${templateId}；${buildHint}`);
        }
    }
    const rawSkills = selection.skills ?? [];
    if (!Array.isArray(rawSkills)) throw new ChipdeckError("InvalidInput", "技能选择必须是数组");
    if (rawSkills.length > MAX_SELECTED_SKILLS) throw new ChipdeckError("InvalidInput", `一次最多选择 ${MAX_SELECTED_SKILLS} 个技能`);
    const skillsManifest = readJson(join(root, "skills", "manifest.json"), "技能清单");
    if (!Array.isArray(skillsManifest.skills)) throw new ChipdeckError("OperationFailed", "CLI 技能清单格式无效");
    const skills = [];
    for (const name of rawSkills) {
        if (typeof name !== "string" || name.length === 0) throw new ChipdeckError("InvalidInput", "技能名称必须是非空字符串");
        const entry = skillsManifest.skills.find((candidate) => candidate.name === name || candidate.id === name);
        if (!entry) {
            const available = skillsManifest.skills.map((candidate) => candidate.name).join("/");
            throw new ChipdeckError("InvalidInput", `技能「${name}」不在随包清单；可选 ${available}`);
        }
        if ((entry.id === "chipdeck.poteto-method" || entry.name === "poteto-method") && !["plan", "build"].includes(workMode)) {
            throw new ChipdeckError("InvalidInput", "技能「poteto-method」仅可用于 plan/build 模式");
        }
        if (!skills.includes(entry.name)) skills.push(entry.name);
    }
    return { workMode, domain, skills, root, extension: runtimeExtensionPath(root), bundleDirectory };
}

/** Pi 启动参数：禁用所有隐式发现，只加载产品扩展；工具集由扩展再校验一次。 */
export function runtimeArguments(profile) {
    return [
        "--no-builtin-tools",
        "--no-extensions",
        "--no-skills",
        "--no-prompt-templates",
        "--no-context-files",
        "--no-mcp",
        "--extension",
        profile.extension,
    ];
}

/** 扩展环境：运行时根、模式/领域/技能与本次项目根；不含任何密钥。 */
export function runtimeEnvironment(profile, baseEnv, projectRoot) {
    return {
        ...baseEnv,
        EMBIT_CLI_RUNTIME_ROOT: profile.root,
        EMBIT_CLI_PROFILE: JSON.stringify({
            workMode: profile.workMode,
            domain: profile.domain,
            skills: profile.skills,
            projectRoot,
        }),
    };
}
