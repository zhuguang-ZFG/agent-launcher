// F11 命令注册表：同版 CommandDefinition 校验、中文帮助强制、别名/内置保护、摘要化目录与平台夹具。
// 注册表只登记命令元数据与可执行处理器；不可执行命令必须声明原因，禁止空 handler，也不存在全局 enabled 开关。

import { createHash } from "node:crypto";
import { canonicalize, ContractError, validateContract } from "../../../contracts/src/index.ts";
import type {
    CommandDefinition, CommandHelp, CommandHelpResult, CommandOverview, CommandPreview, CommandResult,
    CommandInvocation, JsonValue, QueryContext, RegistrySnapshot, Sha256, Uuid,
} from "../../../contracts/src/index.ts";
export type { CommandDefinition } from "../../../contracts/src/index.ts";
import { parseSlashText, RESERVED_CONTROL_FLAG_NAMES } from "./parser.ts";
import type { CommandResolution, CompletionCatalogCommand, DeprecatedAliasNotice } from "./parser.ts";

export function sha256Hex(value: unknown): Sha256 {
    return createHash("sha256").update(canonicalize(value), "utf8").digest("hex");
}

function errorMessage(error: unknown): string {
    return error instanceof Error ? error.message : String(error);
}

function invalidDefinition(id: string, message: string): never {
    throw new ContractError("InvalidCommandDefinition", `命令定义 ${id} 无效：${message}`);
}

/** 帮助释义必须包含中文字符；纯英文/空串按缺失帮助拒绝注册（内置与扩展同一标准）。 */
export function hasChineseText(value: string): boolean {
    return /[\u3400-\u4dbf\u4e00-\u9fff]/u.test(value);
}

class MissingChineseHelp extends ContractError {}

function requireChinese(id: string, path: string, value: string): void {
    if (typeof value !== "string" || !hasChineseText(value)) {
        throw new MissingChineseHelp("InvalidCommandDefinition", `命令定义 ${id} 无效：帮助字段 ${path} 缺失中文释义；内置与扩展贡献都必须提供中文帮助`);
    }
}

export type CommandParameterType = "string" | "path" | "number" | "integer" | "boolean" | "json";

export interface CommandParameterSchema {
    type: CommandParameterType;
    required?: boolean;
    enum?: readonly string[];
    repeatable?: boolean;
}

/** 同版输入 schema 的可校验投影；action 判别字段与分支约束必须在这里显式声明。 */
export interface CommandSchemaInfo {
    schemaId: string;
    digest: Sha256;
    properties: Readonly<Record<string, CommandParameterSchema>>;
    actionProperty?: string;
    actionValues?: readonly string[];
    /** 每个动作允许携带的业务属性；用于拒绝与所选分支冲突的参数。 */
    actionProperties?: Readonly<Record<string, readonly string[]>>;
    /** 每个动作额外要求的业务属性；缺项进入 needs-input。 */
    actionRequired?: Readonly<Record<string, readonly string[]>>;
}

export interface CommandSchemaDefinition {
    schemaId: string;
    properties: Record<string, CommandParameterSchema>;
    actionProperty?: string;
    actionValues?: readonly string[];
    actionProperties?: Record<string, readonly string[]>;
    actionRequired?: Record<string, readonly string[]>;
}

export interface CommandSchemaCatalog {
    resolveSchema(schemaId: string): CommandSchemaInfo | undefined;
}

/** 夹具 schema 目录：digest 由 canonicalize(schema 定义) 计算，注册时按下发引用逐字校验。 */
export class FixtureCommandSchemaCatalog implements CommandSchemaCatalog {
    readonly #schemas = new Map<string, CommandSchemaInfo>();

    constructor(definitions: readonly CommandSchemaDefinition[] = []) {
        for (const definition of definitions) this.add(definition);
    }

    add(definition: CommandSchemaDefinition): CommandSchemaInfo {
        if (this.#schemas.has(definition.schemaId)) {
            throw new ContractError("InvalidInput", `schema ${definition.schemaId} 已在夹具目录注册`);
        }
        const info: CommandSchemaInfo = {
            schemaId: definition.schemaId,
            digest: sha256Hex({ ...definition, schemaId: definition.schemaId }),
            properties: definition.properties,
            ...(definition.actionProperty === undefined ? {} : { actionProperty: definition.actionProperty }),
            ...(definition.actionValues === undefined ? {} : { actionValues: [...definition.actionValues] }),
            ...(definition.actionProperties === undefined ? {} : { actionProperties: definition.actionProperties }),
            ...(definition.actionRequired === undefined ? {} : { actionRequired: definition.actionRequired }),
        };
        this.#schemas.set(info.schemaId, info);
        return info;
    }

    resolveSchema(schemaId: string): CommandSchemaInfo | undefined {
        return this.#schemas.get(schemaId);
    }

    requireSchema(schemaId: string): CommandSchemaInfo {
        const schema = this.#schemas.get(schemaId);
        if (schema === undefined) throw new ContractError("InvalidInput", `schema ${schemaId} 未在夹具目录注册`);
        return schema;
    }
}

export interface UnavailableReason {
    reasonCode: string;
    explanation: string;
}

/** 可执行处理器请求：只接收已校验参数与可选冻结预览；查询命令的预览为 null。 */
export interface CommandExecutorRequest {
    entry: RegisteredCommand;
    invocation?: CommandInvocation;
    context: QueryContext;
    preview: CommandPreview | null;
    operationId: Uuid;
    action: string | null;
    parameters: Record<string, JsonValue>;
    preparedInput?: {
        schemaId: string;
        artifactId: Uuid;
        digest: Sha256;
        requestType: string;
        request: JsonValue;
    };
    domainPlan?: {
        kind: string;
        id: Uuid;
        digest: Sha256;
        action: string;
        contextBindingDigest: Sha256;
        value: JsonValue;
    };
}

export type CommandExecutor = (request: CommandExecutorRequest) => CommandResult | Promise<CommandResult>;

export interface RegisterCommandOptions {
    executable?: boolean;
    executor?: CommandExecutor;
    unavailability?: UnavailableReason;
    /** 历史版本只保留帮助与历史回执查询，不参与当前执行。 */
    historical?: boolean;
    /** 仅 session.mode 的内部实现入口；其余命令必须提供真实处理器。 */
    internal?: "session-mode";
    /** 只允许预览、拒绝执行/批准的动作（prepare/adopt/pack/ownership 等）。 */
    previewOnlyActions?: readonly string[];
    deprecatedAliases?: readonly DeprecatedAliasNotice[];
    /** 动作对应的受控 typed 请求 schema；input-file 只能携带这里声明的实体。 */
    typedRequests?: Readonly<Record<string, { schemaId: string; digest: Sha256 }>>;
}

export interface RegisteredCommand {
    definition: CommandDefinition;
    digest: Sha256;
    schema: CommandSchemaInfo;
    outputSchema: CommandSchemaInfo;
    executable: boolean;
    current: boolean;
    historical: boolean;
    unavailability?: UnavailableReason;
    executor?: CommandExecutor;
    internal?: "session-mode";
    previewOnlyActions: readonly string[];
    deprecatedAliases: readonly DeprecatedAliasNotice[];
    typedRequests: Readonly<Record<string, { schemaId: string; digest: Sha256 }>>;
}

export interface EffectiveCommandPolicy {
    effect: "query" | "workspace-write" | "process" | "hardware" | "configuration";
    permissionScopes: readonly string[];
    contextRequirements: readonly ("project" | "target" | "session" | "device")[];
    cancellable: boolean;
}

export function effectivePolicy(entry: RegisteredCommand, action: string | null): EffectiveCommandPolicy {
    const policies = entry.definition.actionPolicies;
    if (policies !== undefined && action !== null) {
        const selected = policies.cases[action];
        if (selected !== undefined) {
            return {
                effect: selected.effects[0] as EffectiveCommandPolicy["effect"],
                permissionScopes: selected.permissionScopes,
                contextRequirements: selected.contextRequirements,
                cancellable: selected.cancellable,
            };
        }
    }
    if (entry.definition.effect === "action-dependent") {
        throw new ContractError("InvalidInput", `命令 ${entry.definition.id} 需要有效动作才能确定权限策略`);
    }
    return {
        effect: entry.definition.effect,
        permissionScopes: entry.definition.permissionScopes,
        contextRequirements: entry.definition.contextRequirements,
        cancellable: entry.definition.cancellable,
    };
}

export interface ParameterIssue {
    path: string;
    code: string;
    message: string;
}

export interface ParameterValidationResult {
    action: string | null;
    issues: ParameterIssue[];
}

function validateValue(parameter: CommandParameterSchema, value: JsonValue, path: string, issues: ParameterIssue[]): void {
    if (parameter.repeatable === true) {
        if (!Array.isArray(value)) {
            issues.push({ path, code: "InvalidValue", message: "可重复参数必须是数组" });
            return;
        }
        for (const item of value) validateSingleValue(parameter, item, path, issues);
        return;
    }
    validateSingleValue(parameter, value, path, issues);
}

function validateSingleValue(parameter: CommandParameterSchema, value: JsonValue, path: string, issues: ParameterIssue[]): void {
    switch (parameter.type) {
        case "boolean":
            if (typeof value !== "boolean") issues.push({ path, code: "InvalidValue", message: "必须是布尔值" });
            return;
        case "number":
            if (typeof value !== "number" || !Number.isFinite(value)) issues.push({ path, code: "InvalidValue", message: "必须是有限数值" });
            return;
        case "integer":
            if (typeof value !== "number" || !Number.isSafeInteger(value)) issues.push({ path, code: "InvalidValue", message: "必须是安全整数" });
            return;
        case "json":
            return;
        case "path": {
            if (typeof value !== "string") {
                issues.push({ path, code: "InvalidValue", message: "必须是本地路径字符串" });
                return;
            }
            if (value.length === 0 || value.includes("\u0000") || /^[a-zA-Z][a-zA-Z0-9+.-]*:\/\//u.test(value)) {
                issues.push({ path, code: "InvalidValue", message: "必须是本地路径，不接受空值、NUL 或协议地址" });
                return;
            }
            if (parameter.enum !== undefined && !parameter.enum.includes(value)) {
                issues.push({ path, code: "InvalidValue", message: `取值必须是 ${parameter.enum.join(" / ")} 之一` });
            }
            return;
        }
        default: {
            if (typeof value !== "string") {
                issues.push({ path, code: "InvalidValue", message: "必须是字符串" });
                return;
            }
            if (parameter.enum !== undefined && !parameter.enum.includes(value)) {
                issues.push({ path, code: "InvalidValue", message: `取值必须是 ${parameter.enum.join(" / ")} 之一` });
            }
        }
    }
}

function actionPropertiesProblem(
    schema: CommandSchemaInfo, action: string | null, keys: readonly string[],
): ParameterIssue | undefined {
    if (action === null) return undefined;
    const allowed = schema.actionProperties?.[action];
    if (allowed === undefined) return undefined;
    for (const key of keys) {
        if (key === schema.actionProperty) continue;
        if (!allowed.includes(key)) {
            return { path: key, code: "InvalidValue", message: `参数 ${key} 与动作 ${action} 冲突` };
        }
    }
    return undefined;
}

function requiredForAction(
    schema: CommandSchemaInfo, action: string | null, parameters: Record<string, JsonValue>,
): ParameterIssue[] {
    const issues: ParameterIssue[] = [];
    if (action !== null) {
        for (const key of schema.actionRequired?.[action] ?? []) {
            if (parameters[key] === undefined && schema.properties[key]?.required !== true) {
                issues.push({ path: key, code: "MissingInput", message: `动作 ${action} 缺少必填参数 ${key}` });
            }
        }
    }
    return issues;
}

/**
 * 校验完整参数（含 action）。供 invocation 校验、示例自检与执行前复核使用。
 * 任何动作分支冲突、未知参数或类型/枚举错误都产生具体 issue。
 */
export function validateCommandParameters(
    schema: CommandSchemaInfo, parameters: Record<string, JsonValue>,
): ParameterValidationResult {
    const issues: ParameterIssue[] = [];
    let action: string | null = null;
    const actionProperty = schema.actionProperty;
    if (actionProperty !== undefined) {
        const raw = parameters[actionProperty];
        if (raw === undefined) {
            issues.push({ path: actionProperty, code: "MissingInput", message: `缺少 action；可选 ${schema.actionValues?.join(" / ") ?? ""}` });
        } else if (typeof raw !== "string") {
            issues.push({ path: actionProperty, code: "InvalidValue", message: "action 必须是字符串" });
        } else if (schema.actionValues !== undefined && !schema.actionValues.includes(raw)) {
            issues.push({ path: actionProperty, code: "InvalidValue", message: `动作必须是 ${schema.actionValues.join(" / ")} 之一` });
        } else {
            action = raw;
        }
    }
    for (const key of Object.keys(parameters)) {
        if (key === actionProperty) continue;
        const parameter = schema.properties[key];
        if (parameter === undefined) {
            issues.push({ path: key, code: "UnknownInput", message: `未在同版 schema 声明的参数 ${key}` });
            continue;
        }
        if (RESERVED_CONTROL_FLAG_NAMES.includes(key)) {
            issues.push({ path: key, code: "InvalidValue", message: `参数 ${key} 与保留控制旗标冲突` });
            continue;
        }
        validateValue(parameter, parameters[key], key, issues);
    }
    for (const [key, parameter] of Object.entries(schema.properties)) {
        if (key === actionProperty) continue;
        if (parameter.required === true && parameters[key] === undefined) {
            issues.push({ path: key, code: "MissingInput", message: `缺少必填参数 ${key}` });
        }
    }
    issues.push(...requiredForAction(schema, action, parameters));
    const problem = actionPropertiesProblem(schema, action, Object.keys(parameters));
    if (problem !== undefined) issues.push(problem);
    return { action, issues };
}

export interface DraftValidationResult {
    missing: ParameterIssue[];
    invalid: ParameterIssue[];
}

/** 可用性查询只校验草稿：action 在顶层，不得重复出现在参数里。 */
export function validateParameterDraft(
    schema: CommandSchemaInfo, draft: Record<string, JsonValue>, action: string | null,
): DraftValidationResult {
    const missing: ParameterIssue[] = [];
    const invalid: ParameterIssue[] = [];
    if (schema.actionProperty !== undefined && Object.hasOwn(draft, schema.actionProperty)) {
        invalid.push({
            path: schema.actionProperty,
            code: "InvalidInput",
            message: "action 必须放在请求顶层，不能重复出现在 parametersDraft",
        });
        return { missing, invalid };
    }
    for (const key of Object.keys(draft)) {
        if (RESERVED_CONTROL_FLAG_NAMES.includes(key)) {
            invalid.push({ path: key, code: "InvalidInput", message: `参数 ${key} 与保留控制旗标冲突` });
            continue;
        }
        const parameter = schema.properties[key];
        if (parameter === undefined) {
            invalid.push({ path: key, code: "InvalidInput", message: `未在同版 schema 声明的参数 ${key}` });
            continue;
        }
        const valueIssues: ParameterIssue[] = [];
        validateValue(parameter, draft[key], key, valueIssues);
        invalid.push(...valueIssues);
    }
    if (schema.actionProperty !== undefined && action === null) {
        missing.push({ path: "action", code: "MissingInput", message: `缺少 action；可选 ${schema.actionValues?.join(" / ") ?? ""}` });
        return { missing, invalid };
    }
    for (const [key, parameter] of Object.entries(schema.properties)) {
        if (key === schema.actionProperty) continue;
        if (parameter.required === true && draft[key] === undefined) {
            missing.push({ path: key, code: "MissingInput", message: `缺少必填参数 ${key}` });
        }
    }
    if (action !== null) {
        for (const key of schema.actionRequired?.[action] ?? []) {
            if (draft[key] === undefined) {
                missing.push({ path: key, code: "MissingInput", message: `动作 ${action} 缺少必填参数 ${key}` });
            }
        }
    }
    const problem = actionPropertiesProblem(schema, action, Object.keys(draft));
    if (problem !== undefined) invalid.push({ ...problem, code: "InvalidInput" });
    return { missing, invalid };
}

function compareVersions(left: string, right: string): number {
    // 同一核心版本的正式发布高于它的预发布版本。
    if (left.startsWith(right + "-")) return -1;
    if (right.startsWith(left + "-")) return 1;
    const leftParts = left.split(/[.-]/u).map(part => (/^[0-9]+$/u.test(part) ? Number(part) : part));
    const rightParts = right.split(/[.-]/u).map(part => (/^[0-9]+$/u.test(part) ? Number(part) : part));
    const length = Math.max(leftParts.length, rightParts.length);
    for (let index = 0; index < length; index++) {
        const leftPart = leftParts[index] ?? 0;
        const rightPart = rightParts[index] ?? 0;
        if (leftPart === rightPart) continue;
        if (typeof leftPart === "number" && typeof rightPart === "number") return leftPart - rightPart;
        return String(leftPart).localeCompare(String(rightPart));
    }
    return 0;
}

function sameOwner(left: CommandDefinition["owner"], right: CommandDefinition["owner"]): boolean {
    return left.kind === right.kind && left.id === right.id;
}

const reservedFlags = new Set(RESERVED_CONTROL_FLAG_NAMES);

const flagPattern = /^[a-z][a-z0-9-]*$/u;
const aliasPattern = /^[a-z][a-z0-9-]*$/u;

function validateHelp(
    definition: CommandDefinition, schema: CommandSchemaInfo,
    parseExample: (invocation: string) => string | undefined,
): void {
    const id = definition.id;
    const help: CommandHelp = definition.help;
    requireChinese(id, "help.summary", help.summary);
    const propertyKeys = Object.keys(schema.properties).sort();
    const describedKeys = Object.keys(help.parameterDescriptions).sort();
    if (canonicalize(propertyKeys) !== canonicalize(describedKeys)) {
        const missing = propertyKeys.filter(key => !describedKeys.includes(key));
        const extra = describedKeys.filter(key => !propertyKeys.includes(key));
        invalidDefinition(id, `parameterDescriptions 必须与同版 schema 属性一一对应；缺少 ${missing.join(",") || "无"}，多余 ${extra.join(",") || "无"}`);
    }
    for (const [key, description] of Object.entries(help.parameterDescriptions)) {
        requireChinese(id, `help.parameterDescriptions.${key}`, description);
    }
    if (help.examples.length === 0) invalidDefinition(id, "help.examples 至少需要一个可解析示例");
    for (const [index, example] of help.examples.entries()) {
        requireChinese(id, `help.examples[${index}].title`, example.title);
        requireChinese(id, `help.examples[${index}].expected`, example.expected);
        const problem = parseExample(example.invocation);
        if (problem !== undefined) {
            invalidDefinition(id, `help.examples[${index}].invocation 无法按同版 schema 解析（${problem}）`);
        }
    }
    for (const [index, prerequisite] of help.prerequisites.entries()) {
        requireChinese(id, `help.prerequisites[${index}]`, prerequisite);
    }
    for (const [index, effect] of help.effects.entries()) {
        requireChinese(id, `help.effects[${index}]`, effect);
    }
    requireChinese(id, "help.outputDescription", help.outputDescription);
    requireChinese(id, "help.cancellation.description", help.cancellation.description);
    if (help.cancellation.supported !== definition.cancellable) {
        invalidDefinition(id, "help.cancellation.supported 与定义 cancellable 不一致");
    }
    for (const [index, error] of help.errors.entries()) {
        requireChinese(id, `help.errors[${index}].meaning`, error.meaning);
        requireChinese(id, `help.errors[${index}].recovery`, error.recovery);
    }
    requireChinese(id, "title", definition.title);
}

function validateActionPolicies(definition: CommandDefinition, schema: CommandSchemaInfo): void {
    const id = definition.id;
    const actionValues = schema.actionValues ?? [];
    if (definition.effect === "action-dependent") {
        if (schema.actionProperty === undefined || actionValues.length === 0) {
            invalidDefinition(id, "action-dependent 命令必须在同版 schema 声明 action 判别字段与动作集合");
        }
        if (definition.actionPolicies === undefined) {
            invalidDefinition(id, "action-dependent 命令必须声明 actionPolicies.cases");
        }
        const caseKeys = Object.keys(definition.actionPolicies.cases).sort();
        const declared = [...actionValues].sort();
        if (canonicalize(caseKeys) !== canonicalize(declared)) {
            const missing = declared.filter(value => !caseKeys.includes(value));
            const extra = caseKeys.filter(value => !declared.includes(value));
            invalidDefinition(id, `actionPolicies.cases 必须与同版 schema 动作完全一致；缺少 ${missing.join(",") || "无"}，多余 ${extra.join(",") || "无"}`);
        }
        for (const [action, policy] of Object.entries(definition.actionPolicies.cases)) {
            if (policy.effects.length === 0) invalidDefinition(id, `动作 ${action} 的 effect 分支不能为空`);
        }
        return;
    }
    if (definition.actionPolicies !== undefined) {
        invalidDefinition(id, "非 action-dependent 命令不得携带 actionPolicies.cases");
    }
    if (schema.actionProperty !== undefined || actionValues.length > 0) {
        invalidDefinition(id, "声明 action 判别字段的命令必须为 action-dependent");
    }
}

function validateBindings(definition: CommandDefinition, schema: CommandSchemaInfo): void {
    const id = definition.id;
    const flags = new Set<string>();
    const properties = new Set<string>();
    for (const binding of definition.argumentBindings) {
        if (!flagPattern.test(binding.flag)) invalidDefinition(id, `参数旗标 ${binding.flag} 必须匹配 ${flagPattern.source}`);
        if (reservedFlags.has(binding.flag)) invalidDefinition(id, `参数旗标 --${binding.flag} 与保留控制旗标冲突`);
        if (flags.has(binding.flag)) invalidDefinition(id, `参数旗标 --${binding.flag} 重复绑定`);
        flags.add(binding.flag);
        if (properties.has(binding.property)) invalidDefinition(id, `参数属性 ${binding.property} 被多个旗标绑定`);
        properties.add(binding.property);
        const parameter = schema.properties[binding.property];
        if (parameter === undefined) invalidDefinition(id, `参数绑定 ${binding.property} 未在同版 schema 声明`);
        if (binding.repeatable !== (parameter.repeatable === true)) {
            invalidDefinition(id, `参数绑定 ${binding.property} 的 repeatable 与同版 schema 不一致`);
        }
    }
    if (schema.actionProperty !== undefined) {
        const actionBindings = definition.argumentBindings.filter(binding => binding.property === schema.actionProperty);
        if (actionBindings.length !== 1) invalidDefinition(id, "action 判别字段必须且只能绑定一个旗标");
        const actionParameter = schema.properties[schema.actionProperty];
        if (actionParameter === undefined || actionParameter.type !== "string" || actionParameter.required !== true) {
            invalidDefinition(id, "action 判别字段必须是同版 schema 的必填字符串属性");
        }
        if (canonicalize([...(actionParameter.enum ?? [])].sort()) !== canonicalize([...(schema.actionValues ?? [])].sort())) {
            invalidDefinition(id, "action 属性的 enum 必须与动作集合一致");
        }
    }
    const aliasSet = new Set(definition.aliases);
    if (aliasSet.size !== definition.aliases.length) invalidDefinition(id, "aliases 不能重复");
    for (const alias of definition.aliases) {
        if (!aliasPattern.test(alias)) invalidDefinition(id, `别名 ${alias} 必须匹配 ${aliasPattern.source}`);
    }
    if (definition.aliases.length === 0) invalidDefinition(id, "至少需要一个斜杠别名");
}

function slashUsage(entry: RegisteredCommand): string {
    const alias = entry.definition.aliases[0];
    const parts = [`/${alias}`];
    for (const binding of entry.definition.argumentBindings) {
        const parameter = entry.schema.properties[binding.property];
        if (parameter.type === "boolean") {
            parts.push(`[--${binding.flag}]`);
            continue;
        }
        const value = parameter.enum === undefined ? `<${binding.property}>` : `<${parameter.enum.join("|")}>`;
        parts.push(parameter.required === true ? `--${binding.flag} ${value}` : `[--${binding.flag} ${value}]`);
    }
    parts.push("[--input-file <路径>]", "[--preview]", "[--preview-id <UUID>]", "[--preview-digest <SHA-256>]");
    return parts.join(" ");
}

function cliUsage(entry: RegisteredCommand): string {
    return `embit command ${entry.definition.id} ${slashUsage(entry).slice(entry.definition.aliases[0].length + 2)}`.trim();
}

export class CommandRegistry {
    readonly #catalog: CommandSchemaCatalog;
    readonly #versions = new Map<string, RegisteredCommand>();
    readonly #currentById = new Map<string, RegisteredCommand>();
    readonly #aliasOwners = new Map<string, string>();
    readonly #withdrawnUntil = new Map<string, string>();
    #revision = 0;

    constructor(catalog: CommandSchemaCatalog) {
        this.#catalog = catalog;
    }

    get revision(): number {
        return this.#revision;
    }

    /** 注册一条命令定义；任何定义/帮助/契约不一致都拒绝注册（抛 InvalidCommandDefinition）。 */
    register(definition: CommandDefinition, options: RegisterCommandOptions = {}): RegisteredCommand {
        const id = typeof definition === "object" && definition !== null && typeof definition.id === "string" ? definition.id : "<unknown>";
        try {
            validateContract("CommandDefinition", definition);
        } catch (error) {
            invalidDefinition(id, `结构不符合同版 CommandDefinition（${errorMessage(error)}）`);
        }
        const existingVersions = [...this.#versions.values()].filter(entry => entry.definition.id === definition.id);
        for (const existing of existingVersions) {
            if (existing.definition.owner.kind === "builtin" && definition.owner.kind !== "builtin") {
                invalidDefinition(id, "内置命令 ID 不允许被扩展贡献覆盖");
            }
            if (!sameOwner(existing.definition.owner, definition.owner)) {
                invalidDefinition(id, `命令所有权与其他版本不一致（${existing.definition.owner.kind}:${existing.definition.owner.id}）`);
            }
        }
        const versionKey = `${definition.id}@${definition.version}`;
        const minimum = this.#withdrawnUntil.get(id);
        if (minimum && !options.historical && compareVersions(definition.version, minimum) < 0) {
            invalidDefinition(id, "此贡献已撤回，旧版本只允许恢复历史帮助");
        }
        if (this.#versions.has(versionKey)) {
            invalidDefinition(id, `同一 id/version（${versionKey}）已经注册，不能覆盖`);
        }
        if (options.historical === true && options.executable === true) {
            invalidDefinition(id, "历史版本只能保留帮助与回执查询，不能标记可执行");
        }
        if (options.internal !== undefined && (options.internal !== "session-mode" || definition.id !== "session.mode")) {
            invalidDefinition(id, "内部实现入口只允许内置 session.mode 使用");
        }
        const schema = this.#catalog.resolveSchema(definition.inputSchema.schemaId);
        if (schema === undefined) invalidDefinition(id, `输入 schema ${definition.inputSchema.schemaId} 未在目录注册`);
        if (schema.digest !== definition.inputSchema.digest) {
            invalidDefinition(id, `输入 schema ${definition.inputSchema.schemaId} 摘要与目录不一致`);
        }
        const outputSchema = this.#catalog.resolveSchema(definition.outputSchema.schemaId);
        if (outputSchema === undefined) invalidDefinition(id, `输出 schema ${definition.outputSchema.schemaId} 未在目录注册`);
        if (outputSchema.digest !== definition.outputSchema.digest) {
            invalidDefinition(id, `输出 schema ${definition.outputSchema.schemaId} 摘要与目录不一致`);
        }
        if (schema.actionProperties !== undefined) {
            for (const [action, allowed] of Object.entries(schema.actionProperties)) {
                if (!(schema.actionValues ?? []).includes(action)) invalidDefinition(id, `schema.actionProperties 包含未声明动作 ${action}`);
                for (const property of allowed) {
                    if (schema.properties[property] === undefined || property === schema.actionProperty) {
                        invalidDefinition(id, `schema.actionProperties.${action} 引用未声明属性 ${property}`);
                    }
                }
            }
        }
        if (schema.actionRequired !== undefined) {
            for (const [action, required] of Object.entries(schema.actionRequired)) {
                if (!(schema.actionValues ?? []).includes(action)) invalidDefinition(id, `schema.actionRequired 包含未声明动作 ${action}`);
                for (const property of required) {
                    if (schema.properties[property] === undefined) invalidDefinition(id, `schema.actionRequired.${action} 引用未声明属性 ${property}`);
                }
            }
        }
        validateBindings(definition, schema);
        validateActionPolicies(definition, schema);

        const previewOnlyActions = [...(options.previewOnlyActions ?? [])];
        for (const action of previewOnlyActions) {
            if (!(schema.actionValues ?? []).includes(action)) invalidDefinition(id, `previewOnlyActions 包含未声明动作 ${action}`);
        }
        if (previewOnlyActions.length > 0 && options.executable !== true) {
            invalidDefinition(id, "previewOnlyActions 只适用于可预览命令");
        }
        const executable = options.historical === true ? false : options.executable === true;
        if (executable && options.executor === undefined && options.internal === undefined) {
            invalidDefinition(id, "可执行命令缺少真实 handler；拒绝注册空实现");
        }
        if (executable && options.executor !== undefined && options.internal !== undefined) {
            invalidDefinition(id, "内部实现与外部 handler 不能同时声明");
        }
        if (!executable && options.executor !== undefined) {
            invalidDefinition(id, "不可执行命令不能携带 handler");
        }
        const unavailability = options.unavailability ??
            (options.historical === true
                ? { reasonCode: "CommandRetired", explanation: "该命令版本已退役，仅保留帮助与历史回执查询" }
                : undefined);
        if (!executable && unavailability === undefined) {
            invalidDefinition(id, "不可执行命令必须声明 reasonCode 与中文 explanation");
        }
        if (!executable && unavailability !== undefined && !hasChineseText(unavailability.explanation)) {
            invalidDefinition(id, "不可执行说明 explanation 必须包含中文");
        }
        const deprecatedAliases = [...(options.deprecatedAliases ?? [])];
        for (const notice of deprecatedAliases) {
            if (!definition.aliases.includes(notice.alias)) invalidDefinition(id, `弃用别名 ${notice.alias} 不在 aliases 中`);
            if (!definition.aliases.includes(notice.replacement)) invalidDefinition(id, `弃用别名 ${notice.alias} 的替代必须是同版声明的别名`);
            if (notice.alias === notice.replacement) invalidDefinition(id, `弃用别名 ${notice.alias} 不能指向自身`);
        }

        const conflicts: string[] = [];
        const active = this.#currentById.get(id);
        const becomesCurrent = !options.historical && (!active || compareVersions(definition.version, active.definition.version) > 0);
        for (const alias of becomesCurrent ? definition.aliases : []) {
            const owner = this.#aliasOwners.get(alias);
            if (owner !== undefined && owner !== definition.id) conflicts.push(`${alias} 已被 ${owner} 使用`);
        }
        if (conflicts.length > 0) {
            invalidDefinition(id, `别名冲突：${conflicts.join("；")}；拒绝后注册的贡献`);
        }
        validateHelp(definition, schema, invocation => this.#checkExample(definition, schema, invocation));

        const entry: RegisteredCommand = {
            definition: structuredClone(definition),
            digest: sha256Hex(definition),
            schema,
            outputSchema,
            executable,
            current: false,
            historical: options.historical === true,
            ...(unavailability === undefined ? {} : { unavailability }),
            ...(options.executor === undefined ? {} : { executor: options.executor }),
            ...(options.internal === undefined ? {} : { internal: options.internal }),
            previewOnlyActions,
            deprecatedAliases,
            typedRequests: options.typedRequests ?? {},
        };
        this.#versions.set(versionKey, entry);
        this.#refreshCurrent(definition.id);
        this.#revision += 1;
        return entry;
    }

    /** 扩展贡献只登记可浏览元数据与同版 typed schema；执行处理器随 S05 交付，此处不注册空 handler。 */
    registerExtensionContribution(contribution: ExtensionCommandContribution): RegisteredCommand {
        const definition = contribution.definition;
        if (definition.owner.kind !== "extension") {
            invalidDefinition(definition.id, "扩展贡献必须声明 owner.kind=extension");
        }
        const active = this.#currentById.get(definition.id);
        try {
            return this.#registerExtensionMetadata(contribution);
        } catch (error) {
            // 仅在提供者升级后丢失中文释义时撤回；别名冲突等错误不影响原命令。
            // register 已在帮助校验前验证所有权；连续升级失败时仍须推进撤回水位。
            const previous = active?.definition.version ?? this.#withdrawnUntil.get(definition.id);
            if (error instanceof MissingChineseHelp && previous && compareVersions(definition.version, previous) > 0) {
                this.#withdrawnUntil.set(definition.id, definition.version);
                for (const entry of this.#versions.values()) {
                    if (entry.definition.id === definition.id) entry.historical = true;
                }
                this.#refreshCurrent(definition.id);
                this.#revision += 1;
            }
            throw error;
        }
    }

    #registerExtensionMetadata(contribution: ExtensionCommandContribution): RegisteredCommand {
        const definition = contribution.definition;
        if (contribution.executable !== false) {
            invalidDefinition(definition.id, "扩展贡献当前只能登记元数据；不得声明可执行 handler");
        }
        for (const schema of contribution.schemas) {
            const resolved = this.#catalog.resolveSchema(schema.schemaId);
            if (resolved === undefined || resolved.digest !== schema.digest) {
                invalidDefinition(definition.id, `扩展贡献 schema ${schema.schemaId} 未按同版摘要登记`);
            }
        }
        const actionValues = [...(this.#catalog.resolveSchema(definition.inputSchema.schemaId)?.actionValues ?? [])];
        for (const [action, request] of Object.entries(contribution.requestTypes)) {
            if (!actionValues.includes(action)) invalidDefinition(definition.id, `typed 请求 ${action} 不是同版声明的动作`);
            if (request.action !== action) invalidDefinition(definition.id, `typed 请求 ${action} 的 action 字段不一致`);
            const resolved = this.#catalog.resolveSchema(request.schemaId);
            if (resolved === undefined || resolved.digest !== request.digest) {
                invalidDefinition(definition.id, `typed 请求 schema ${request.schemaId} 未按同版摘要登记`);
            }
        }
        return this.register(definition, {
            executable: false,
            unavailability: contribution.unavailableReason,
            deprecatedAliases: contribution.deprecatedAliases,
            typedRequests: contribution.requestTypes,
        });
    }

    hasId(id: string): boolean {
        for (const entry of this.#versions.values()) {
            if (entry.definition.id === id) return true;
        }
        return false;
    }

    /** 解析 id 或别名；version 缺省取当前版本。 */
    resolve(reference: string, version?: string): RegisteredCommand | undefined {
        if (version !== undefined) {
            const byId = this.#versions.get(`${reference}@${version}`);
            if (byId) return byId;
            // 历史别名仅用于同版查询；不同提供者重用别名时必须指定完整命令 ID。
            const matches = [...this.#versions.values()].filter(entry =>
                entry.definition.version === version && entry.definition.aliases.includes(reference));
            return matches.length === 1 ? matches[0] : undefined;
        }
        const byId = this.#currentById.get(reference);
        if (byId !== undefined) return byId;
        const owner = this.#aliasOwners.get(reference);
        return owner === undefined ? undefined : this.#currentById.get(owner);
    }

    require(reference: string, version?: string): RegisteredCommand {
        const entry = this.resolve(reference, version);
        if (entry === undefined) {
            const suffix = version === undefined ? "" : `（版本 ${version}）`;
            throw new ContractError("UnknownCommand", `未知命令「${reference}」${suffix}；不会执行任何动作`);
        }
        return entry;
    }

    /** 解析给斜杠解析器：别名只映射当前版本，并附带弃用提示。 */
    resolveForParse(alias: string): CommandResolution | undefined {
        const entry = this.resolve(alias);
        if (entry === undefined) return undefined;
        const resolution: CommandResolution = { definition: entry.definition, schema: entry.schema };
        const notice = entry.deprecatedAliases.find(candidate => candidate.alias === alias);
        if (notice !== undefined) resolution.deprecated = { ...notice };
        return resolution;
    }

    suggestAliases(prefix: string): readonly string[] {
        const suggestions = new Set<string>();
        for (const entry of this.#currentById.values()) {
            for (const alias of entry.definition.aliases) {
                if (alias.startsWith(prefix) && alias !== prefix) suggestions.add(alias);
            }
            if (entry.definition.id.startsWith(prefix) && entry.definition.id !== prefix) suggestions.add(entry.definition.id);
        }
        return [...suggestions].sort().slice(0, 10);
    }

    currentEntries(): readonly RegisteredCommand[] {
        return [...this.#currentById.values()].sort((left, right) => left.definition.id.localeCompare(right.definition.id));
    }

    completionCommands(): readonly CompletionCatalogCommand[] {
        return this.currentEntries().map(entry => ({
            commandId: entry.definition.id,
            aliases: entry.definition.aliases,
            description: entry.definition.help.summary,
            parameters: entry.definition.argumentBindings.map(binding => ({
                flag: binding.flag,
                property: binding.property,
                description: entry.definition.help.parameterDescriptions[binding.property] ?? entry.definition.help.summary,
                repeatable: binding.repeatable,
                required: entry.schema.properties[binding.property]?.required === true,
            })),
        }));
    }

    help(reference: string, options: { version?: string } = {}): CommandHelpResult {
        const entry = this.require(reference, options.version);
        const usage: CommandHelpResult["usage"] = {};
        if (entry.definition.surfaces.includes("slash")) usage.slash = slashUsage(entry);
        if (entry.definition.surfaces.includes("cli")) usage.cli = cliUsage(entry);
        const result: CommandHelpResult = {
            registryRevision: this.#revision,
            commandId: entry.definition.id,
            commandVersion: entry.definition.version,
            definitionDigest: entry.digest,
            help: structuredClone(entry.definition.help),
            overview: this.overviewOf(entry),
            usage,
        };
        return validateContract("CommandHelpResult", result);
    }

    overviewOf(entry: RegisteredCommand): CommandOverview {
        const overview: CommandOverview = {
            commandId: entry.definition.id,
            commandVersion: entry.definition.version,
            definitionDigest: entry.digest,
            status: entry.executable ? "registered" : "unavailable",
            actionNames: [...(entry.schema.actionValues ?? [])],
        };
        if (!entry.executable && entry.unavailability !== undefined) {
            overview.reasonCode = entry.unavailability.reasonCode;
            overview.explanation = entry.unavailability.explanation;
        }
        return overview;
    }

    snapshot(now: () => Date = () => new Date()): RegistrySnapshot {
        const entries = this.currentEntries();
        const definitions = entries.map(entry => structuredClone(entry.definition));
        const overviews = entries.map(entry => this.overviewOf(entry));
        const revision = this.#revision;
        const snapshot: RegistrySnapshot = {
            revision,
            digest: sha256Hex({ revision, definitions }),
            definitions,
            overviews,
            generatedAt: now().toISOString(),
        };
        return validateContract("RegistrySnapshot", snapshot);
    }

    #refreshCurrent(id: string): void {
        const versions = [...this.#versions.values()].filter(entry => entry.definition.id === id);
        let current: RegisteredCommand | undefined;
        for (const entry of versions) {
            if (entry.historical) continue;
            if (current === undefined || compareVersions(entry.definition.version, current.definition.version) > 0) current = entry;
        }
        for (const entry of versions) entry.current = entry === current;
        const previous = this.#currentById.get(id);
        if (previous === current) return;
        for (const alias of previous?.definition.aliases ?? []) this.#aliasOwners.delete(alias);
        if (current === undefined) this.#currentById.delete(id);
        else {
            this.#currentById.set(id, current);
            for (const alias of current.definition.aliases) this.#aliasOwners.set(alias, id);
        }
    }

    #checkExample(definition: CommandDefinition, schema: CommandSchemaInfo, invocation: string): string | undefined {
        const parsed = parseSlashText(invocation, {
            resolveCommand: alias => (definition.aliases.includes(alias)
                ? { definition, schema }
                : undefined),
            source: "slash",
        });
        if (parsed.kind === "text") return `示例必须是斜杠命令（${parsed.reason}）`;
        if (parsed.kind === "invalid") return parsed.issues.map(issue => `${issue.path}:${issue.message}`).join("；");
        const validation = validateCommandParameters(schema, parsed.parameters);
        if (validation.issues.length > 0) return validation.issues.map(issue => `${issue.path}:${issue.message}`).join("；");
        return undefined;
    }
}

/** 扩展命令的严格贡献接口：元数据 + typed 请求 schema，不含执行器（执行器随 S05 交付）。 */
export interface ExtensionCommandContribution {
    definition: CommandDefinition;
    executable: false;
    schemas: readonly { schemaId: string; digest: Sha256 }[];
    requestTypes: Readonly<Record<string, { action: string; schemaId: string; digest: Sha256 }>>;
    unavailableReason: UnavailableReason;
    deprecatedAliases?: readonly DeprecatedAliasNotice[];
}

// ---------------------------------------------------------------------------
// 平台夹具：session.mode、extension.mcp（仅元数据）与 test.preview-only 通用外壳。
// 这些定义只用于 F11 平台服务与测试；CLI/App 进程级集成不在本包内。
// ---------------------------------------------------------------------------

export const fixtureCallerId = "6c6c6c6c-6c6c-4c6c-8c6c-6c6c6c6c6c6c";
export const fixtureWorkspaceId = "7b7b7b7b-7b7b-4b7b-8b7b-7b7b7b7b7b7b";
export const fixtureSessionId = "9a9a9a9a-9a9a-4a9a-8a9a-9a9a9a9a9a9a";

export interface CommandFixtures {
    catalog: FixtureCommandSchemaCatalog;
    sessionMode: CommandDefinition;
    extensionMcp: ExtensionCommandContribution;
    previewOnlyShell: CommandDefinition;
    typedRequestSchemas: {
        authentication: CommandSchemaInfo;
        logout: CommandSchemaInfo;
        discovery: CommandSchemaInfo;
    };
}

function definitionBase(
    catalog: FixtureCommandSchemaCatalog, inputSchemaId: string, outputSchemaId: string,
): { inputSchema: CommandDefinition["inputSchema"]; outputSchema: CommandDefinition["outputSchema"] } {
    return {
        inputSchema: { schemaId: inputSchemaId, digest: catalog.requireSchema(inputSchemaId).digest },
        outputSchema: { schemaId: outputSchemaId, digest: catalog.requireSchema(outputSchemaId).digest },
    };
}

export function createCommandFixtures(): CommandFixtures {
    const sessionModeInputId = "session.mode.input.v1";
    const sessionModeOutputId = "SessionModeSnapshot";
    const mcpInputId = "extension.mcp.input.v1";
    const mcpOutputId = "extension.mcp.output.v1";
    const shellInputId = "test.preview-only.input.v1";
    const shellOutputId = "test.preview-only.output.v1";
    const authenticationId = "McpAuthenticationRequest";
    const logoutId = "McpLogoutRequest";
    const discoveryId = "McpDiscoveryRequest";
    const catalog = new FixtureCommandSchemaCatalog([
        {
            schemaId: sessionModeInputId,
            properties: {
                action: { type: "string", required: true, enum: ["query", "apply"] },
            },
            actionProperty: "action",
            actionValues: ["query", "apply"],
            actionProperties: { query: [], apply: [] },
            actionRequired: { query: [], apply: [] },
        },
        { schemaId: sessionModeOutputId, properties: {} },
        {
            schemaId: mcpInputId,
            properties: {
                action: {
                    type: "string", required: true,
                    enum: ["list", "status", "connect", "disconnect", "prompt", "login", "reauthenticate", "logout", "discover"],
                },
                server: { type: "string" },
                prompt: { type: "string" },
                arguments: { type: "json" },
            },
            actionProperty: "action",
            actionValues: ["list", "status", "connect", "disconnect", "prompt", "login", "reauthenticate", "logout", "discover"],
            actionProperties: {
                list: [],
                status: ["server"],
                connect: ["server"],
                disconnect: ["server"],
                prompt: ["server", "prompt", "arguments"],
                login: ["server"],
                reauthenticate: ["server"],
                logout: ["server"],
                discover: ["server"],
            },
            actionRequired: {
                list: [],
                status: ["server"],
                connect: ["server"],
                disconnect: ["server"],
                prompt: ["server", "prompt"],
                login: ["server"],
                reauthenticate: ["server"],
                logout: ["server"],
                discover: ["server"],
            },
        },
        { schemaId: mcpOutputId, properties: {} },
        {
            schemaId: shellInputId,
            properties: {
                action: { type: "string", required: true, enum: ["prepare", "adopt", "pack", "ownership", "run"] },
                input: { type: "path", required: true },
                artifact: { type: "string", required: true },
                dryRun: { type: "boolean" },
                offset: { type: "number" },
            },
            actionProperty: "action",
            actionValues: ["prepare", "adopt", "pack", "ownership", "run"],
            actionProperties: {
                prepare: ["input", "artifact", "dryRun", "offset"],
                adopt: ["input", "artifact", "dryRun", "offset"],
                pack: ["input", "artifact", "dryRun", "offset"],
                ownership: ["input", "artifact", "dryRun", "offset"],
                run: ["input", "artifact", "dryRun", "offset"],
            },
            actionRequired: {
                prepare: ["input", "artifact"],
                adopt: ["input", "artifact"],
                pack: ["input", "artifact"],
                ownership: ["input", "artifact"],
                run: ["input", "artifact"],
            },
        },
        { schemaId: shellOutputId, properties: {} },
        {
            schemaId: authenticationId,
            properties: {
                server: { type: "string", required: true },
                origin: { type: "string", enum: ["user", "workspace"] },
                scopes: { type: "json" },
            },
        },
        {
            schemaId: logoutId,
            properties: {
                server: { type: "string", required: true },
                revokeRemote: { type: "boolean" },
            },
        },
        {
            schemaId: discoveryId,
            properties: {
                server: { type: "string", required: true },
                transport: { type: "string", enum: ["stdio", "http"] },
            },
        },
    ]);

    const sessionMode: CommandDefinition = {
        id: "session.mode",
        version: "1.0.0",
        kind: "action",
        owner: { kind: "builtin", id: "session.mode", digest: sha256Hex("builtin:session.mode") },
        title: "会话工作模式",
        description: "查询或变更当前会话的工作模式与执行策略，不改变授权范围。",
        help: {
            summary: "查询当前会话工作模式，或在冻结预览与授权后切换工作模式；只调整工作方法，不改变模型、授权或执行权威。",
            parameterDescriptions: {
                action: "业务动作：query 只读查询当前模式；apply 经冻结预览与授权后提交一次模式变更。",
            },
            examples: [
                {
                    title: "查询显式会话的模式",
                    invocation: `/mode --action query --session ${fixtureSessionId}`,
                    expected: "返回同水位的 SessionModeSnapshot 与当前模式绑定，不启动模型、工具或设备。",
                },
                {
                    title: "用受控输入文件预览模式变更",
                    invocation: `/mode --action apply --session ${fixtureSessionId} --input-file "D:\\输入\\mode.json" --preview`,
                    expected: "返回冻结预览与 SessionModeChangePlan，不修改会话模式。",
                },
            ],
            prerequisites: [
                "apply 需要显式会话上下文与会话模式服务提供的同版模式定义。",
                "计划过期或会话、模式、权限水位变化后必须重新预览。",
            ],
            effects: [
                "query 只读取会话模式快照与待复核引用。",
                "apply 在预览与授权后提交一次模式绑定变更，不启动模型调用。",
            ],
            outputDescription: "query 返回 SessionModeSnapshot；apply 返回新的模式绑定与提交回执。",
            cancellation: { supported: false, description: "提交成功后不能取消；只能生成新计划再次变更模式。" },
            errors: [
                { code: "ModeUnavailable", meaning: "工作模式没有已发布实现，或选择引用与已发布定义不一致。", recovery: "选择已发布且实现的工作模式后重新生成预览。" },
                { code: "PreviewStale", meaning: "预览摘要、会话水位、模式版本或权限代际已经变化。", recovery: "重新查询会话模式并生成新的预览与计划。" },
            ],
            relatedCommandIds: [],
            introducedIn: "F11",
        },
        aliases: ["mode"],
        surfaces: ["slash", "palette", "menu", "cli", "agent"],
        ...definitionBase(catalog, sessionModeInputId, sessionModeOutputId),
        argumentBindings: [{ flag: "action", property: "action", repeatable: false }],
        contextRequirements: ["session"],
        effect: "action-dependent",
        permissionScopes: [],
        cancellable: false,
        actionPolicies: {
            discriminator: "action",
            cases: {
                query: { effects: ["query"], permissionScopes: [], contextRequirements: ["session"], cancellable: false },
                apply: { effects: ["configuration"], permissionScopes: ["session.mode.write"], contextRequirements: ["session"], cancellable: false },
            },
        },
    };

    const extensionMcp: ExtensionCommandContribution = {
        definition: {
            id: "extension.mcp",
            version: "1.0.0",
            kind: "action",
            owner: { kind: "extension", id: "mcp", digest: sha256Hex("extension:mcp:v1") },
            title: "MCP 服务管理",
            description: "登记 MCP 服务的浏览、登录、重授权、登出与发现元数据；执行器随 S05 交付。",
            help: {
                summary: "浏览 MCP 服务目录与状态元数据；登录、重授权、登出与发现只登记同版 typed 输入与帮助，当前构建不执行。",
                parameterDescriptions: {
                    action: "业务动作：list 浏览目录；status 查看状态；connect 连接；disconnect 断开；prompt 调用提示；login 登录；reauthenticate 重授权；logout 登出；discover 发现。",
                    server: "目标 MCP 服务 ID；status、connect、disconnect、prompt、login、reauthenticate、logout、discover 必填，list 不接受。",
                    prompt: "要调用的 MCP 提示名称；仅 prompt 动作接受。",
                    arguments: "提示参数 JSON 对象；仅 prompt 动作接受。",
                },
                examples: [
                    { title: "浏览 MCP 服务目录", invocation: "/mcp --action list", expected: "返回可浏览的 MCP 服务元数据，不发起网络或进程调用。" },
                    { title: "查看 MCP 提示参数", invocation: "/mcp --action prompt --server mcp-filesystem --prompt review", expected: "返回冻结的提示调用预览；当前构建在提交前返回 CapabilityUnavailable。" },
                ],
                prerequisites: [
                    "扩展贡献只登记元数据、中文帮助与同版 typed 请求 schema。",
                    "登录、重授权、登出与发现执行器随 S05 交付，在此之前执行请求必须失败。",
                ],
                effects: ["查询动作只读取本地已登记的 MCP 元数据。", "登录、重授权、登出与发现当前不产生任何外部请求。"],
                outputDescription: "list/status 返回可浏览的 MCP 元数据；其他动作在 S05 交付前返回 CapabilityUnavailable。",
                cancellation: { supported: false, description: "当前构建没有可取消的 MCP 执行；不提供空 handler。" },
                errors: [
                    { code: "CapabilityUnavailable", meaning: "该 MCP 执行器尚未随 S05 交付。", recovery: "升级到包含 S05 执行器的构建；浏览与帮助仍然可用。" },
                ],
                relatedCommandIds: [],
                introducedIn: "F11",
            },
            aliases: ["mcp"],
            surfaces: ["slash", "palette", "menu", "cli"],
            ...definitionBase(catalog, mcpInputId, mcpOutputId),
            argumentBindings: [
                { flag: "action", property: "action", repeatable: false },
                { flag: "server", property: "server", repeatable: false },
                { flag: "prompt", property: "prompt", repeatable: false },
                { flag: "arguments", property: "arguments", repeatable: false },
            ],
            contextRequirements: [],
            effect: "action-dependent",
            permissionScopes: [],
            cancellable: false,
            actionPolicies: {
                discriminator: "action",
                cases: {
                    list: { effects: ["query"], permissionScopes: [], contextRequirements: [], cancellable: false },
                    status: { effects: ["query"], permissionScopes: [], contextRequirements: [], cancellable: false },
                    connect: { effects: ["configuration"], permissionScopes: ["mcp.auth"], contextRequirements: [], cancellable: false },
                    disconnect: { effects: ["configuration"], permissionScopes: ["mcp.auth"], contextRequirements: [], cancellable: false },
                    prompt: { effects: ["process"], permissionScopes: ["mcp.call"], contextRequirements: [], cancellable: false },
                    login: { effects: ["configuration"], permissionScopes: ["mcp.auth"], contextRequirements: [], cancellable: false },
                    reauthenticate: { effects: ["configuration"], permissionScopes: ["mcp.auth"], contextRequirements: [], cancellable: false },
                    logout: { effects: ["configuration"], permissionScopes: ["mcp.auth"], contextRequirements: [], cancellable: false },
                    discover: { effects: ["configuration"], permissionScopes: ["mcp.auth"], contextRequirements: [], cancellable: false },
                },
            },
        },
        executable: false,
        schemas: [
            { schemaId: authenticationId, digest: catalog.requireSchema(authenticationId).digest },
            { schemaId: logoutId, digest: catalog.requireSchema(logoutId).digest },
            { schemaId: discoveryId, digest: catalog.requireSchema(discoveryId).digest },
        ],
        requestTypes: {
            login: { action: "login", schemaId: authenticationId, digest: catalog.requireSchema(authenticationId).digest },
            reauthenticate: { action: "reauthenticate", schemaId: authenticationId, digest: catalog.requireSchema(authenticationId).digest },
            logout: { action: "logout", schemaId: logoutId, digest: catalog.requireSchema(logoutId).digest },
            discover: { action: "discover", schemaId: discoveryId, digest: catalog.requireSchema(discoveryId).digest },
        },
        unavailableReason: {
            reasonCode: "CapabilityUnavailable",
            explanation: "MCP 登录、重授权、登出与发现的执行器随 S05 交付；F11 只登记可浏览元数据、中文帮助与同版 typed schema，不注册空 handler。",
        },
    };

    const previewOnlyShell: CommandDefinition = {
        id: "test.preview-only",
        version: "1.0.0",
        kind: "action",
        owner: { kind: "builtin", id: "test.preview-only", digest: sha256Hex("builtin:test.preview-only:v1") },
        title: "预览型外壳测试命令",
        description: "F11 通用夹具：prepare/adopt/pack/ownership 只允许预览，run 用于验证批准与幂等执行。",
        help: {
            summary: "验证冻结预览、批准一次性消费与操作幂等的外壳命令；prepare、adopt、pack、ownership 动作只允许预览。",
            parameterDescriptions: {
                action: "业务动作：prepare、adopt、pack、ownership 只允许预览；run 用于验证预览后执行。",
                input: "本地输入路径，按原样保存 Windows 反斜杠。",
                artifact: "冻结产物 ID，用于校验预览与执行引用一致。",
                dryRun: "布尔旗标；只影响执行结果说明，不改变预览摘要。",
                offset: "可选数值偏移；负数按数值解析，不当作旗标。",
            },
            examples: [
                { title: "预览准备动作", invocation: `/preview-only --action prepare --input "D:\\工程 A\\说明.txt" --artifact manifest-1`, expected: "返回冻结预览与摘要，不执行文件操作。" },
                { title: "预览所有权检查", invocation: `/preview-only --action ownership --input D:\\data\\owner.json --artifact owner-2 --dry-run`, expected: "返回只读预览；任何执行或批准引用都被拒绝。" },
            ],
            prerequisites: ["run 动作必须先取得冻结预览，再以 preview-id 与 preview-digest 提交。"],
            effects: ["prepare、adopt、pack、ownership 只读取本地输入并生成冻结预览。", "run 只在预览、批准与幂等校验通过后执行一次。"],
            outputDescription: "预览返回 CommandPreview；run 返回命令结果与提交回执。",
            cancellation: { supported: false, description: "外壳命令不支持取消；提交是同步的。" },
            errors: [
                { code: "PreviewStale", meaning: "预览不存在、摘要不符或定义版本已升级。", recovery: "重新生成冻结预览并再次提交。" },
                { code: "OperationConflict", meaning: "同一操作 ID 被用于不同冻结提交。", recovery: "为新的语义重新生成预览与新操作 ID。" },
            ],
            relatedCommandIds: [],
            introducedIn: "F11",
        },
        aliases: ["preview-only"],
        surfaces: ["slash", "cli"],
        ...definitionBase(catalog, shellInputId, shellOutputId),
        argumentBindings: [
            { flag: "action", property: "action", repeatable: false },
            { flag: "input", property: "input", repeatable: false },
            { flag: "artifact", property: "artifact", repeatable: false },
            { flag: "dry-run", property: "dryRun", repeatable: false },
            { flag: "offset", property: "offset", repeatable: false },
        ],
        contextRequirements: [],
        effect: "action-dependent",
        permissionScopes: [],
        cancellable: false,
        actionPolicies: {
            discriminator: "action",
            cases: {
                prepare: { effects: ["query"], permissionScopes: [], contextRequirements: [], cancellable: false },
                adopt: { effects: ["query"], permissionScopes: [], contextRequirements: [], cancellable: false },
                pack: { effects: ["query"], permissionScopes: [], contextRequirements: [], cancellable: false },
                ownership: { effects: ["query"], permissionScopes: [], contextRequirements: [], cancellable: false },
                run: { effects: ["workspace-write"], permissionScopes: ["test.write"], contextRequirements: [], cancellable: false },
            },
        },
    };

    return {
        catalog,
        sessionMode,
        extensionMcp,
        previewOnlyShell,
        typedRequestSchemas: {
            authentication: catalog.requireSchema(authenticationId),
            logout: catalog.requireSchema(logoutId),
            discovery: catalog.requireSchema(discoveryId),
        },
    };
}
