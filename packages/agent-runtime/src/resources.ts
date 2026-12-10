// F09 工作台资源装载器：只使用调用方显式给定并已校验的系统提示段，
// 不发现扩展/技能/模板/主题/上下文文件，不读取 %APPDATA%/.pi 或项目 .pi 目录。

import { ContractError } from "../../contracts/src/index.ts";
import { loadPiSdk } from "./sdk.ts";
import type { PiResourceLoader } from "./sdk.ts";
import { composeSystemPromptSections } from "../../prompt-system/src/sections.ts";
import type { WorkbenchSystemPromptSection } from "../../prompt-system/src/sections.ts";

export type { WorkbenchSystemPromptSection };

export interface WorkbenchResourceLoaderOptions {
    systemPromptSections: readonly WorkbenchSystemPromptSection[];
}

const piSdk = await loadPiSdk();

function invalid(message: string): never {
    throw new ContractError("InvalidInput", message);
}

/** 组合已验证的显式提示段；空数组表示没有系统提示，而不是回退到任何发现结果。 */
export function composeWorkbenchSystemPrompt(sections: readonly WorkbenchSystemPromptSection[]): string {
    return composeSystemPromptSections(sections);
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
