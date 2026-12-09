// F11 有界斜杠解析器与本地补全：v1 语法、保留控制 flag 分离、行内定位；解析/补全不执行任何动作。
// 反斜杠始终是普通字符（不转义），单/双引号只用于保留一个字符串，引号内重复同引号表示字面引号。

import type { JsonValue } from "../../../contracts/src/index.ts";
import type { CommandDefinition, CommandParameterSchema, CommandSchemaInfo } from "./registry.ts";

export const MAX_SLASH_INPUT_CHARS = 65_536;
export const MAX_SLASH_TOKENS = 512;
export const MAX_COMPLETION_ITEMS = 100;

export interface SourceRange {
    start: number;
    end: number;
}

export interface ParseIssue {
    code: string;
    path: string;
    message: string;
    range: SourceRange;
}

export interface DeprecatedAliasNotice {
    alias: string;
    replacement: string;
    sinceVersion: string;
    removalVersion?: string;
}

export interface CommandResolution {
    definition: CommandDefinition;
    schema: CommandSchemaInfo;
    deprecated?: DeprecatedAliasNotice;
}

/** 外层保留控制 flag：与业务 inputSchema 分离，不进 parameters。 */
export interface ParsedControlFlags {
    inputFile?: string;
    preview?: boolean;
    previewId?: string;
    previewDigest?: string;
    approvalId?: string;
    operationId?: string;
    workspaceId?: string;
    projectId?: string;
    worktreeId?: string;
    sessionId?: string;
    targetId?: string;
    taskRunId?: string;
    attemptId?: string;
    json?: boolean;
    detach?: boolean;
    dataRoot?: string;
    credentialStdin?: boolean;
    waitTimeout?: number;
}

export interface ParsedCommand {
    kind: "command";
    commandId: string;
    commandVersion: string;
    alias: string;
    action: string | null;
    parameters: Record<string, JsonValue>;
    controls: ParsedControlFlags;
    deprecated?: DeprecatedAliasNotice;
    source: "slash" | "cli";
    text: string;
}

export interface ParsedText {
    kind: "text";
    text: string;
    reason: "not-command" | "escaped-slash" | "code-block" | "ime-composition";
}

export interface ParsedInvalid {
    kind: "invalid";
    issues: ParseIssue[];
    suggestions?: readonly string[];
}

export type SlashParseOutcome = ParsedCommand | ParsedText | ParsedInvalid;

export interface SlashParseOptions {
    resolveCommand(alias: string): CommandResolution | undefined;
    suggestAliases?(prefix: string): readonly string[];
    source?: "slash" | "cli";
    compositionActive?: boolean;
    maxChars?: number;
}

interface ControlFlagSpec {
    flag: string;
    key: keyof ParsedControlFlags;
    boolean: boolean;
    description: string;
    validate?(value: string): string | undefined;
}

const uuidPattern = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/u;
const sha256Pattern = /^[0-9a-f]{64}$/u;

export function isUuidLike(value: string): boolean {
    return uuidPattern.test(value);
}

export function isSha256Like(value: string): boolean {
    return sha256Pattern.test(value);
}

/** 路径类参数只做本地结构检查：拒绝空值、NUL、控制字符与协议地址，保留 Windows 反斜杠原样。 */
export function pathValueIssue(raw: string): string | undefined {
    if (raw.length === 0) return "路径不能为空";
    if (raw.length > 32_767) return "路径长度超过本地上限";
    if (raw.includes("\u0000")) return "路径不能包含 NUL 字符";
    if (/[\u0001-\u0008\u000b\u000c\u000e-\u001f]/u.test(raw)) return "路径不能包含控制字符";
    if (/^[a-zA-Z][a-zA-Z0-9+.-]*:\/\//u.test(raw)) return "不接受 URL 或其他协议地址，只接受本地路径";
    return undefined;
}

function requireUuid(value: string): string | undefined {
    return isUuidLike(value) ? undefined : "必须是小写十六进制 UUID";
}

function requireSha256(value: string): string | undefined {
    return isSha256Like(value) ? undefined : "必须是 64 位小写十六进制 SHA-256";
}

function requirePositiveTimeout(value: string): string | undefined {
    if (!/^[0-9]+$/u.test(value)) return "必须是十进制整数秒";
    const seconds = Number(value);
    if (!Number.isSafeInteger(seconds) || seconds < 1 || seconds > 86_400) return "取值范围为 1..86400 秒";
    return undefined;
}

const CONTROL_FLAG_SPECS: readonly ControlFlagSpec[] = [
    { flag: "input-file", key: "inputFile", boolean: false, description: "读取受控本地 UTF-8 JSON 输入文件；上限 1 MiB，不打开其中的路径或 URL", validate: pathValueIssue },
    { flag: "preview", key: "preview", boolean: true, description: "请求冻结预览，不执行所选业务动作" },
    { flag: "preview-id", key: "previewId", boolean: false, description: "执行时引用已冻结预览的 ID（UUID）", validate: requireUuid },
    { flag: "preview-digest", key: "previewDigest", boolean: false, description: "执行时引用已冻结预览的摘要（SHA-256）", validate: requireSha256 },
    { flag: "approval", key: "approvalId", boolean: false, description: "已有授权范围不足时引用的批准 ID（UUID）", validate: requireUuid },
    { flag: "operation-id", key: "operationId", boolean: false, description: "本次调用自身的幂等操作 ID（UUID）；业务目标另用业务参数 --operation", validate: requireUuid },
    { flag: "workspace", key: "workspaceId", boolean: false, description: "绑定实际工作区上下文（UUID）", validate: requireUuid },
    { flag: "project", key: "projectId", boolean: false, description: "绑定实际工程上下文（UUID）", validate: requireUuid },
    { flag: "worktree", key: "worktreeId", boolean: false, description: "绑定冻结工程内的实际工作树（UUID）", validate: requireUuid },
    { flag: "session", key: "sessionId", boolean: false, description: "绑定显式会话上下文（UUID），不猜最近会话", validate: requireUuid },
    { flag: "target", key: "targetId", boolean: false, description: "绑定实际目标上下文（UUID）", validate: requireUuid },
    { flag: "task-run", key: "taskRunId", boolean: false, description: "绑定任务运行上下文（UUID）", validate: requireUuid },
    { flag: "attempt", key: "attemptId", boolean: false, description: "绑定尝试上下文（UUID）", validate: requireUuid },
    { flag: "json", key: "json", boolean: true, description: "CLI 单文档 JSON 输出；stdout 不混入回答或事件" },
    { flag: "detach", key: "detach", boolean: true, description: "仅在持久 accepted 后返回，不跟随到终态" },
    { flag: "data-root", key: "dataRoot", boolean: false, description: "显式产品数据根；缺省使用产品默认根", validate: pathValueIssue },
    { flag: "credential-stdin", key: "credentialStdin", boolean: true, description: "从独占 stdin 读取一次凭据；终端直连拒绝" },
    { flag: "wait-timeout", key: "waitTimeout", boolean: false, description: "单次已提交请求的客户端等待秒数（1..86400，默认 300）", validate: requirePositiveTimeout },
];

const CONTROL_FLAGS = new Map(CONTROL_FLAG_SPECS.map(spec => [spec.flag, spec]));

export const RESERVED_CONTROL_FLAG_NAMES: readonly string[] = CONTROL_FLAG_SPECS.map(spec => spec.flag);

/** 合并进业务帮助的外层控制 flag 中文说明（品牌规范 §3 要求）。 */
export function controlFlagHelp(): readonly { flag: string; description: string; boolean: boolean }[] {
    return CONTROL_FLAG_SPECS.map(spec => ({ flag: spec.flag, description: spec.description, boolean: spec.boolean }));
}

interface Token {
    text: string;
    start: number;
    end: number;
    quoted: boolean;
}

function isSpace(character: string): boolean {
    return character === " " || character === "\t";
}

function issue(code: string, path: string, message: string, range: SourceRange): ParseIssue {
    return { code, path, message, range };
}

function tokenize(text: string, offset: number): { tokens: Token[]; issues: ParseIssue[] } {
    const tokens: Token[] = [];
    const issues: ParseIssue[] = [];
    let index = offset;
    while (index < text.length) {
        while (index < text.length && isSpace(text[index])) index++;
        if (index >= text.length) break;
        const start = index;
        let value = "";
        let quoted = false;
        let quote: string | undefined;
        while (index < text.length) {
            const character = text[index];
            if (quote !== undefined) {
                if (character === quote) {
                    if (text[index + 1] === quote) {
                        value += quote;
                        quoted = true;
                        index += 2;
                        continue;
                    }
                    quote = undefined;
                    index += 1;
                    continue;
                }
                value += character;
                index += 1;
                continue;
            }
            if (character === "\"" || character === "'") {
                quote = character;
                quoted = true;
                index += 1;
                continue;
            }
            if (isSpace(character)) break;
            value += character;
            index += 1;
        }
        if (quote !== undefined) {
            issues.push(issue("MissingClosingQuote", "text", "缺少闭合引号；整条输入不执行", { start, end: text.length }));
            return { tokens, issues };
        }
        tokens.push({ text: value, start, end: index, quoted });
    }
    return { tokens, issues };
}

function valueRange(token: Token, equalsIndex: number): SourceRange {
    return { start: token.start + equalsIndex + 1, end: token.end };
}

function convertParameterValue(
    parameter: CommandParameterSchema, raw: string, path: string, range: SourceRange,
): { value?: JsonValue; issues: ParseIssue[] } {
    if (parameter.enum !== undefined && !parameter.enum.includes(raw)) {
        return { issues: [issue("InvalidValue", path, `取值必须是 ${parameter.enum.join(" / ")} 之一`, range)] };
    }
    switch (parameter.type) {
        case "path": {
            const problem = pathValueIssue(raw);
            return problem === undefined ? { value: raw, issues: [] } : { issues: [issue("InvalidValue", path, problem, range)] };
        }
        case "number": {
            const numeric = Number(raw);
            return Number.isFinite(numeric) ? { value: numeric, issues: [] } :
                { issues: [issue("InvalidValue", path, "必须是有限数值", range)] };
        }
        case "integer": {
            const numeric = Number(raw);
            return Number.isSafeInteger(numeric) ? { value: numeric, issues: [] } :
                { issues: [issue("InvalidValue", path, "必须是安全整数", range)] };
        }
        case "json": {
            try {
                return { value: JSON.parse(raw) as JsonValue, issues: [] };
            } catch {
                return { issues: [issue("InvalidValue", path, "必须是合法 JSON", range)] };
            }
        }
        default:
            return { value: raw, issues: [] };
    }
}

function parseBooleanLiteral(raw: string): boolean | undefined {
    if (raw === "true") return true;
    if (raw === "false") return false;
    return undefined;
}

/**
 * 解析一条以斜杠开头的输入。只有第一个非空白字符是单个 `/` 且不是代码块/多行/IME 组合时才进入命令模式。
 * 任何问题都返回带行内范围的 issues，不返回部分参数，更不执行动作。
 */
export function parseSlashText(text: string, options: SlashParseOptions): SlashParseOutcome {
    if (options.compositionActive === true) return { kind: "text", text, reason: "ime-composition" };
    if (text.length > (options.maxChars ?? MAX_SLASH_INPUT_CHARS)) {
        return {
            kind: "invalid",
            issues: [issue("InputTooLong", "text", `输入超过 ${options.maxChars ?? MAX_SLASH_INPUT_CHARS} 字符上限`, { start: 0, end: text.length })],
        };
    }
    if (/[\r\n]/u.test(text)) return { kind: "text", text, reason: "not-command" };
    const leadingMatch = /^[\t ]*/u.exec(text);
    const leading = leadingMatch === null ? 0 : leadingMatch[0].length;
    if (text.slice(leading, leading + 3) === "```") return { kind: "text", text, reason: "code-block" };
    if (text.slice(leading, leading + 2) === "//") {
        return { kind: "text", text: `${text.slice(0, leading)}/${text.slice(leading + 2)}`, reason: "escaped-slash" };
    }
    if (text[leading] !== "/") return { kind: "text", text, reason: "not-command" };

    const scanned = tokenize(text, leading + 1);
    const issues = [...scanned.issues];
    if (issues.length > 0) return { kind: "invalid", issues };
    const tokens = scanned.tokens;
    if (tokens.length === 0) {
        return { kind: "invalid", issues: [issue("UnknownCommand", "command", "斜杠后缺少命令名", { start: leading, end: text.length })] };
    }
    if (tokens.length > MAX_SLASH_TOKENS) {
        return {
            kind: "invalid",
            issues: [issue("InputTooLong", "text", `参数数量超过 ${MAX_SLASH_TOKENS} 上限`, { start: tokens[MAX_SLASH_TOKENS].start, end: text.length })],
        };
    }

    const aliasToken = tokens[0];
    const resolution = options.resolveCommand(aliasToken.text);
    if (resolution === undefined) {
        const result: ParsedInvalid = {
            kind: "invalid",
            issues: [issue("UnknownCommand", "command", `未知命令「${aliasToken.text}」；输入保留为草稿，可用补全查看候选`,
                { start: aliasToken.start, end: aliasToken.end })],
        };
        const suggestions = options.suggestAliases?.(aliasToken.text);
        if (suggestions !== undefined && suggestions.length > 0) (result as { suggestions?: readonly string[] }).suggestions = suggestions;
        return result;
    }

    const { definition, schema } = resolution;
    const parameters: Record<string, JsonValue> = {};
    const controls: ParsedControlFlags = {};
    const seen = new Set<string>();
    const bindingByFlag = new Map<string, CommandDefinition["argumentBindings"][number]>(
        definition.argumentBindings.map(binding => [binding.flag, binding]));

    for (let index = 1; index < tokens.length; index++) {
        const token = tokens[index];
        if (!token.text.startsWith("--")) {
            issues.push(issue("UndeclaredArgument", "arguments", `不接受未声明的位置参数「${token.text}」`, { start: token.start, end: token.end }));
            continue;
        }
        const equalsIndex = token.text.indexOf("=");
        const flagName = equalsIndex >= 0 ? token.text.slice(2, equalsIndex) : token.text.slice(2);
        const inlineValue = equalsIndex >= 0 ? token.text.slice(equalsIndex + 1) : undefined;
        if (flagName.length === 0) {
            issues.push(issue("UnknownFlag", "arguments", `未知旗标「${token.text}」`, { start: token.start, end: token.end }));
            continue;
        }
        const flagRange: SourceRange = { start: token.start, end: equalsIndex >= 0 ? token.start + equalsIndex : token.end };
        const control = CONTROL_FLAGS.get(flagName);
        if (control !== undefined) {
            if (seen.has(flagName)) {
                issues.push(issue("DuplicateFlag", flagName, `控制旗标 --${flagName} 不可重复`, flagRange));
                continue;
            }
            seen.add(flagName);
            if (control.boolean) {
                if (inlineValue === undefined) {
                    (controls as Record<string, JsonValue>)[control.key] = true;
                } else {
                    const literal = parseBooleanLiteral(inlineValue);
                    if (literal === undefined) {
                        issues.push(issue("InvalidControlValue", flagName, `布尔旗标 --${flagName} 只接受 true 或 false`, valueRange(token, equalsIndex)));
                    } else {
                        (controls as Record<string, JsonValue>)[control.key] = literal;
                    }
                }
                continue;
            }
            let raw = inlineValue;
            if (raw === undefined) {
                const next = tokens[index + 1];
                if (next === undefined || (next.text.startsWith("--") && !next.quoted)) {
                    issues.push(issue("MissingValue", flagName, `控制旗标 --${flagName} 缺少值`, flagRange));
                    continue;
                }
                raw = next.text;
                index += 1;
            }
            const problem = control.validate?.(raw);
            if (problem !== undefined) {
                issues.push(issue("InvalidControlValue", flagName, `--${flagName}：${problem}`, equalsIndex >= 0 ? valueRange(token, equalsIndex) : { start: token.start, end: token.end }));
                continue;
            }
            if (control.key === "waitTimeout") {
                (controls as Record<string, JsonValue>)[control.key] = Number(raw);
            } else {
                (controls as Record<string, JsonValue>)[control.key] = raw;
            }
            continue;
        }

        const binding = bindingByFlag.get(flagName);
        if (binding === undefined) {
            issues.push(issue("UnknownFlag", "arguments", `未知旗标 --${flagName}；未声明的参数不会被忽略`, flagRange));
            continue;
        }
        if (!seen.has(flagName) && !binding.repeatable) {
            seen.add(flagName);
        } else if (seen.has(flagName) && !binding.repeatable) {
            issues.push(issue("DuplicateFlag", binding.property, `--${flagName} 不可重复；请合并为一个值`, flagRange));
            continue;
        }
        const parameter = schema.properties[binding.property];
        if (parameter === undefined) {
            issues.push(issue("UnknownFlag", binding.property, `参数 ${binding.property} 未在同版 schema 中声明`, flagRange));
            continue;
        }
        if (parameter.type === "boolean") {
            let literal = true;
            if (inlineValue !== undefined) {
                const parsed = parseBooleanLiteral(inlineValue);
                if (parsed === undefined) {
                    issues.push(issue("InvalidValue", binding.property, `布尔参数 --${flagName} 只接受 true 或 false`, valueRange(token, equalsIndex)));
                    continue;
                }
                literal = parsed;
            }
            if (binding.repeatable) {
                const existing = parameters[binding.property];
                const list = Array.isArray(existing) ? existing : [];
                list.push(literal);
                parameters[binding.property] = list;
            } else {
                parameters[binding.property] = literal;
            }
            continue;
        }
        let raw = inlineValue;
        if (raw === undefined) {
            const next = tokens[index + 1];
            if (next === undefined || (next.text.startsWith("--") && !next.quoted)) {
                issues.push(issue("MissingValue", binding.property, `--${flagName} 缺少值`, flagRange));
                continue;
            }
            raw = next.text;
            index += 1;
        }
        const converted = convertParameterValue(parameter, raw, binding.property,
            equalsIndex >= 0 ? valueRange(token, equalsIndex) : { start: token.start, end: token.end });
        if (converted.issues.length > 0) {
            issues.push(...converted.issues);
            continue;
        }
        const value = converted.value as JsonValue;
        if (binding.repeatable) {
            const existing = parameters[binding.property];
            const list = Array.isArray(existing) ? existing : [];
            list.push(value);
            parameters[binding.property] = list;
        } else {
            parameters[binding.property] = value;
        }
    }

    if (schema.actionProperty !== undefined && schema.actionProperties !== undefined) {
        const actionValue = parameters[schema.actionProperty];
        if (typeof actionValue === "string") {
            const allowed = schema.actionProperties[actionValue];
            if (allowed !== undefined) {
                for (const key of Object.keys(parameters)) {
                    if (key === schema.actionProperty) continue;
                    if (!allowed.includes(key)) {
                        issues.push(issue("InvalidValue", key, `参数 ${key} 与动作 ${actionValue} 冲突；请移除或更换动作`,
                            { start: leading, end: text.length }));
                    }
                }
            }
        }
    }

    if (issues.length > 0) return { kind: "invalid", issues };
    const actionValue = schema.actionProperty === undefined ? undefined : parameters[schema.actionProperty];
    const command: ParsedCommand = {
        kind: "command",
        commandId: definition.id,
        commandVersion: definition.version,
        alias: aliasToken.text,
        action: typeof actionValue === "string" ? actionValue : null,
        parameters,
        controls,
        source: options.source ?? "slash",
        text,
    };
    if (resolution.deprecated !== undefined) command.deprecated = { ...resolution.deprecated };
    return command;
}

export interface CompletionItem {
    label: string;
    insertText: string;
    commandId: string;
    parameterName?: string;
    description: string;
    enabled: boolean;
    reason?: string;
}

export interface CompletionResult {
    bufferRevision: number;
    cursor: number;
    replacementRange: SourceRange;
    items: CompletionItem[];
    nextCursor?: number;
}

export interface CompletionCatalogCommand {
    commandId: string;
    aliases: readonly string[];
    description: string;
    parameters: readonly {
        flag: string;
        property: string;
        description: string;
        repeatable: boolean;
        required: boolean;
    }[];
}

function tokenBoundsAt(text: string, cursor: number): SourceRange {
    let quote: string | undefined;
    let start = 0;
    let index = 0;
    while (index < text.length) {
        const character = text[index];
        if (quote !== undefined) {
            if (character === quote) {
                if (text[index + 1] === quote) {
                    index += 2;
                    continue;
                }
                quote = undefined;
            }
            index += 1;
            continue;
        }
        if (character === "\"" || character === "'") {
            quote = character;
            index += 1;
            continue;
        }
        if (isSpace(character)) {
            if (index < cursor) {
                start = index + 1;
            } else {
                return { start, end: index };
            }
        }
        index += 1;
    }
    return { start, end: text.length };
}

function usedFlagsBefore(text: string): Set<string> {
    const used = new Set<string>();
    const scanned = tokenize(text, 0);
    for (const token of scanned.tokens) {
        if (!token.text.startsWith("--")) continue;
        const equalsIndex = token.text.indexOf("=");
        used.add(equalsIndex >= 0 ? token.text.slice(2, equalsIndex) : token.text.slice(2));
    }
    return used;
}

/** 本地补全：只按已注册目录与当前文本产生可接受的文本候选，不执行命令、不查询领域服务。 */
export function suggestCompletion(
    text: string, cursor: number, bufferRevision: number, commands: readonly CompletionCatalogCommand[],
): CompletionResult {
    const clamped = Math.max(0, Math.min(cursor, text.length));
    const empty: CompletionResult = {
        bufferRevision,
        cursor: clamped,
        replacementRange: { start: clamped, end: clamped },
        items: [],
    };
    const leadingMatch = /^[\t ]*/u.exec(text);
    const leading = leadingMatch === null ? 0 : leadingMatch[0].length;
    if (text[leading] !== "/" || clamped < leading + 1) return empty;

    const bounds = tokenBoundsAt(text, clamped);
    if (bounds.start <= leading + 1) {
        const prefix = text.slice(leading + 1, clamped).toLowerCase();
        const items: CompletionItem[] = [];
        const labels = new Set<string>();
        for (const command of commands) {
            for (const alias of command.aliases) {
                if (!alias.toLowerCase().startsWith(prefix)) continue;
                const label = `/${alias}`;
                if (labels.has(label)) continue;
                labels.add(label);
                items.push({
                    label,
                    insertText: alias,
                    commandId: command.commandId,
                    description: command.description,
                    enabled: true,
                });
                if (items.length >= MAX_COMPLETION_ITEMS) break;
            }
            if (items.length >= MAX_COMPLETION_ITEMS) break;
        }
        items.sort((left, right) => left.label.localeCompare(right.label, "zh-CN"));
        const result: CompletionResult = {
            bufferRevision,
            cursor: clamped,
            replacementRange: { start: leading + 1, end: Math.max(bounds.end, leading + 1) },
            items: items.slice(0, MAX_COMPLETION_ITEMS),
        };
        if (result.items.length === 1) {
            result.nextCursor = result.replacementRange.start + result.items[0].insertText.length;
        }
        return result;
    }

    const firstToken = tokenBoundsAt(text, leading + 1);
    const alias = text.slice(leading + 1, firstToken.end);
    const command = commands.find(candidate => candidate.aliases.includes(alias) || candidate.commandId === alias);
    if (command === undefined) return empty;
    const current = text.slice(bounds.start, clamped);
    if (!current.startsWith("--")) return empty;
    const prefix = current.slice(2);
    const used = usedFlagsBefore(text.slice(0, bounds.start));
    const items: CompletionItem[] = [];
    for (const parameter of command.parameters) {
        if (!parameter.flag.startsWith(prefix)) continue;
        const duplicate = used.has(parameter.flag) && !parameter.repeatable;
        const item: CompletionItem = {
            label: `--${parameter.flag}`,
            insertText: `--${parameter.flag}`,
            commandId: command.commandId,
            parameterName: parameter.property,
            description: parameter.description,
            enabled: !duplicate,
        };
        if (duplicate) item.reason = "该参数不可重复；请先移除已有值；接受候选只修改草稿";
        items.push(item);
    }
    for (const control of CONTROL_FLAG_SPECS) {
        if (!control.flag.startsWith(prefix)) continue;
        const duplicate = used.has(control.flag) && !control.boolean;
        const item: CompletionItem = {
            label: `--${control.flag}`,
            insertText: `--${control.flag}`,
            commandId: command.commandId,
            description: control.description,
            enabled: !duplicate,
        };
        if (duplicate) item.reason = "该控制旗标不可重复；接受候选只修改草稿";
        items.push(item);
    }
    items.sort((left, right) => left.label.localeCompare(right.label, "zh-CN"));
    const result: CompletionResult = {
        bufferRevision,
        cursor: clamped,
        replacementRange: bounds,
        items: items.slice(0, MAX_COMPLETION_ITEMS),
    };
    if (result.items.length === 1) {
        result.nextCursor = result.replacementRange.start + result.items[0].insertText.length;
    }
    return result;
}
