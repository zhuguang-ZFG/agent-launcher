// 系统提示分段：只接受调用方显式给定、有界且唯一的段，按清单顺序拼接；
// 空数组表示没有系统提示，而不是回退到任何发现结果。

import { Buffer } from "node:buffer";
import { ContractError } from "../../contracts/src/index.ts";

export interface WorkbenchSystemPromptSection {
    /** 稳定段标识，仅用于本次组合的去重与冲突检查，不写入提示正文。 */
    id: string;
    text: string;
}

const maxSections = 32;
const maxSectionBytes = 64 * 1024;
const maxTotalBytes = 128 * 1024;
const sectionIdPattern = /^[a-z][a-z0-9._-]{0,63}$/iu;

function invalid(message: string): never {
    throw new ContractError("InvalidInput", message);
}

/** 组合已验证的显式提示段；空数组表示没有系统提示，而不是回退到任何发现结果。 */
export function composeSystemPromptSections(sections: readonly WorkbenchSystemPromptSection[]): string {
    if (!Array.isArray(sections)) invalid("systemPromptSections must be an array");
    if (sections.length > maxSections) invalid("systemPromptSections exceeds the supported section count");
    const seen = new Set<string>();
    const texts: string[] = [];
    let totalBytes = 0;
    for (const raw of sections) {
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
