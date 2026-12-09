// F09 工作台资源装载器：只使用调用方显式给定并已校验的系统提示段，
// 不发现扩展/技能/模板/主题/上下文文件，不读取 %APPDATA%/.pi 或项目 .pi 目录。

import { ContractError } from "../../contracts/src/index.ts";
import { loadPiSdk } from "./sdk.ts";
import type { PiResourceLoader } from "./sdk.ts";

export interface WorkbenchSystemPromptSection {
    /** 稳定段标识，仅用于本次组合的去重与冲突检查，不写入提示正文。 */
    id: string;
    text: string;
}

export interface WorkbenchResourceLoaderOptions {
    systemPromptSections: readonly WorkbenchSystemPromptSection[];
}

const maxSections = 32;
const maxSectionBytes = 64 * 1024;
const maxTotalBytes = 128 * 1024;
const sectionIdPattern = /^[a-z][a-z0-9._-]{0,63}$/iu;

const piSdk = await loadPiSdk();

function invalid(message: string): never {
    throw new ContractError("InvalidInput", message);
}

function validateSections(value: unknown): string {
    if (!Array.isArray(value)) invalid("systemPromptSections must be an array");
    if (value.length > maxSections) invalid("systemPromptSections exceeds the supported section count");
    const seen = new Set<string>();
    const texts: string[] = [];
    let totalBytes = 0;
    for (const raw of value) {
        if (raw === null || typeof raw !== "object" || Array.isArray(raw)) {
            invalid("each system prompt section must be an object");
        }
        const section = raw as { id?: unknown; text?: unknown };
        if (typeof section.id !== "string" || !sectionIdPattern.test(section.id)) {
            invalid("system prompt section id is invalid");
        }
        const id = section.id.toLowerCase();
        if (seen.has(id)) invalid("system prompt section ids must be unique");
        seen.add(id);
        if (typeof section.text !== "string") invalid("system prompt section text must be a string");
        const text = section.text.trim();
        if (text.length === 0) invalid("system prompt section text must not be empty");
        const bytes = Buffer.byteLength(text, "utf8");
        if (bytes > maxSectionBytes) invalid("system prompt section exceeds the supported size");
        totalBytes += bytes;
        if (totalBytes > maxTotalBytes) invalid("system prompt composition exceeds the supported size");
        texts.push(text);
    }
    return texts.join("\n\n");
}

/** 组合已验证的显式提示段；空数组表示没有系统提示，而不是回退到任何发现结果。 */
export function composeWorkbenchSystemPrompt(sections: readonly WorkbenchSystemPromptSection[]): string {
    return validateSections(sections as unknown);
}

/** 创建零发现的 ResourceLoader；同一 loader 返回同一个扩展运行时但永远没有扩展。 */
export function createWorkbenchResourceLoader(options: WorkbenchResourceLoaderOptions): PiResourceLoader {
    if (options === null || typeof options !== "object" || Array.isArray(options)) {
        invalid("workbench resource loader options are required");
    }
    const systemPrompt = composeWorkbenchSystemPrompt(options.systemPromptSections);
    const extensions = { extensions: [], errors: [], warnings: [], runtime: piSdk.createExtensionRuntime() };
    const emptySkills = { skills: [], diagnostics: [] };
    const emptyPrompts = { prompts: [], diagnostics: [] };
    const emptyThemes = { themes: [], diagnostics: [] };
    const emptyAgentsFiles = { agentsFiles: [] };
    return {
        getExtensions: () => extensions,
        getSkills: () => emptySkills,
        getPrompts: () => emptyPrompts,
        getThemes: () => emptyThemes,
        getAgentsFiles: () => emptyAgentsFiles,
        getSystemPrompt: () => (systemPrompt.length === 0 ? undefined : systemPrompt),
        getSystemPromptSource: () => undefined,
        getAppendSystemPrompt: () => [],
        getAppendSystemPromptSources: () => [],
        // 资源扩展只能由显式发布流程提供；运行时不接受任何路径，避免隐式发现。
        extendResources: () => {},
        reload: async () => {},
    };
}
