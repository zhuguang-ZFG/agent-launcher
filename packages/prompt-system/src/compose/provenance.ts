// F09 组合溯源：变量摘要、有效组合摘要与 token 计量。变量只做一次声明替换，
// 插入的规范 JSON 不再扫描，未声明的 {{...}} 保留为字面数据。

import { createHash } from "node:crypto";
import { ContractError, canonicalize } from "../../../contracts/src/index.ts";
import type {
    PromptCompositionManifestV3,
} from "../../../contracts/src/index.ts";
import type { PromptTemplateRecord } from "../templates.ts";

export const composerVersion = "chipdeck-compose@1";
export const adapterVersion = "pi-coding-agent@1.7.0";
export const tokenizer = { id: "chipdeck-codepoints", version: "1", method: "upper-bound" } as const;

export function sha256Text(text: string): string {
    return createHash("sha256").update(text, "utf8").digest("hex");
}

export function digestOf(value: unknown): string {
    return createHash("sha256").update(canonicalize(value), "utf8").digest("hex");
}

/** 以 Unicode 码点计数的上界估算，与实际 provider tokenizer 无关。 */
export function tokenCount(text: string): number {
    let count = 0;
    for (const _ of text) count++;
    return count;
}

export interface SubstitutedVariable {
    readonly templateId: string;
    readonly variable: string;
    readonly value: unknown;
}

export interface SubstitutionResult {
    readonly text: string;
    readonly substituted: ReadonlyArray<SubstitutedVariable>;
    readonly omitted: ReadonlyArray<string>;
}

function invalid(message: string, cause?: unknown): never {
    const suffix = cause instanceof Error ? `: ${cause.message}` : "";
    throw new ContractError("InvalidInput", message + suffix);
}

/** 删除包含指定占位符的完整段落（以空行为边界），并收敛多余空行。 */
function removeParagraphsContaining(text: string, placeholders: ReadonlySet<string>): string {
    const lines = text.split("\n");
    const removed = new Set<number>();
    const hits = (line: string): boolean => [...placeholders].some(placeholder => line.includes(placeholder));
    for (let index = 0; index < lines.length; index++) {
        if (!hits(lines[index])) continue;
        let start = index;
        while (start > 0 && lines[start - 1].trim() !== "") start--;
        let end = index;
        while (end < lines.length - 1 && lines[end + 1].trim() !== "") end++;
        for (let cursor = start; cursor <= end; cursor++) removed.add(cursor);
    }
    const kept: string[] = [];
    let previousBlank = true;
    for (let index = 0; index < lines.length; index++) {
        if (removed.has(index)) continue;
        const blank = lines[index].trim() === "";
        if (blank && previousBlank) continue;
        kept.push(lines[index]);
        previousBlank = blank;
    }
    while (kept.length > 0 && kept[0].trim() === "") kept.shift();
    while (kept.length > 0 && kept[kept.length - 1].trim() === "") kept.pop();
    return kept.join("\n");
}

/** 校验区段解析结果中不得残留任一声明变量占位符。 */
function assertNoDeclaredPlaceholder(text: string, template: PromptTemplateRecord): void {
    for (const variable of template.variables) {
        if (text.includes("{{" + variable.name + "}}")) {
            invalid(`template ${template.id} left declared variable ${variable.name} unreplaced`);
        }
    }
}

/**
 * 替换模板中已声明的变量。缺失必需变量拒绝；可选 omit-section 变量连同其段落一起省略。
 * 值经规范 JSON 序列化后一次性插入，不再参与后续扫描；未声明占位符保持原样。
 */
export function substituteTemplate(
    template: PromptTemplateRecord, values: ReadonlyMap<string, unknown>,
): SubstitutionResult {
    const omittedFirst = new Set<string>();
    for (const variable of template.variables) {
        if (variable.missing !== "omit-section" || values.has(variable.name)) continue;
        omittedFirst.add("{{" + variable.name + "}}");
    }
    let text = omittedFirst.size === 0 ? template.text : removeParagraphsContaining(template.text, omittedFirst);

    const omitted = new Set<string>();
    for (const variable of template.variables) {
        const placeholder = "{{" + variable.name + "}}";
        if (!text.includes(placeholder)) {
            // 变量所在段落已被其它省略变量整段移除；必需变量不得被连带删除。
            if (variable.required || variable.missing === "reject") {
                invalid(`template ${template.id} required variable ${variable.name} was removed with an omitted section`);
            }
            omitted.add(variable.name);
            continue;
        }
        if (!values.has(variable.name)) {
            if (variable.required || variable.missing === "reject") {
                invalid(`template ${template.id} is missing required variable ${variable.name}`);
            }
            omitted.add(variable.name);
        }
    }
    if (omitted.size > 0) {
        const placeholders = new Set([...omitted].map(name => "{{" + name + "}}"));
        text = removeParagraphsContaining(text, placeholders);
    }

    const substituted: SubstitutedVariable[] = [];
    let output = "";
    let cursor = 0;
    while (cursor < text.length) {
        const open = text.indexOf("{{", cursor);
        if (open < 0) {
            output += text.slice(cursor);
            break;
        }
        const close = text.indexOf("}}", open + 2);
        if (close < 0) {
            output += text.slice(cursor);
            break;
        }
        const name = text.slice(open + 2, close);
        const declared = template.variables.find(variable => variable.name === name);
        if (declared === undefined || omitted.has(name) || !values.has(name)) {
            output += text.slice(cursor, close + 2);
            cursor = close + 2;
            continue;
        }
        let serialized: string;
        try {
            serialized = canonicalize(values.get(name));
        } catch (error) {
            invalid(`template ${template.id} variable ${name} is not contract JSON`, error);
        }
        output += text.slice(cursor, open) + serialized;
        substituted.push({ templateId: template.id, variable: name, value: values.get(name) });
        cursor = close + 2;
    }
    assertNoDeclaredPlaceholder(output, template);
    return { text: output, substituted, omitted: [...omitted] };
}

/** 按声明顺序摘要实际发送的规范序列化值。 */
export function variablesDigestOf(substituted: ReadonlyArray<SubstitutedVariable>): string {
    return digestOf(substituted.map(entry => ({
        templateId: entry.templateId,
        variable: entry.variable,
        value: entry.value,
    })));
}

type EffectiveSection = Pick<
    PromptCompositionManifestV3["sections"][number],
    "id" | "role" | "contentDigest" | "tokenCount" | "required" | "instructionClass" | "strength" | "disposition"
>;

export interface EffectiveHashInput {
    readonly templateRefs: PromptCompositionManifestV3["templateRefs"];
    readonly sections: ReadonlyArray<EffectiveSection>;
    readonly runtimeContext: PromptCompositionManifestV3["runtimeContext"];
    readonly budget: PromptCompositionManifestV3["budget"];
    readonly instructionResolution: PromptCompositionManifestV3["instructionResolution"];
}

/** 有效组合身份：模板、分段分类、模式投影、预算与指令解析缺一不可。 */
export function effectiveHashOf(input: EffectiveHashInput): string {
    return digestOf({
        templateRefs: input.templateRefs,
        sections: input.sections.map(section => ({
            id: section.id,
            role: section.role,
            contentDigest: section.contentDigest,
            tokenCount: section.tokenCount,
            required: section.required,
            instructionClass: section.instructionClass,
            strength: section.strength,
            disposition: section.disposition,
        })),
        runtimeContext: input.runtimeContext,
        composerVersion,
        adapterVersion,
        tokenizer,
        budget: input.budget,
        instructionResolution: input.instructionResolution,
    });
}
