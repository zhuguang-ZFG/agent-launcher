// 模型配置草稿的本地结构校验：不联网、不写存储、不推断能力。
// 只拒绝结构/秘密字段/引用格式问题；参数能否发送、模型是否支持仍需能力证据与发布流程。

import { createHash } from "node:crypto";
import { canonicalize } from "../../../contracts/src/json.ts";
import type { ImmutableReference } from "../../../contracts/src/operations.ts";
import type {
    ModelConfigurationIssue, ModelConfigurationValidation,
    ModelIdentityDraft, ModelParameterProfileDraft, ModelProviderDraft,
} from "../../../contracts/src/models.ts";
import { isRecord } from "../provider.ts";

const uuidPattern = /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/u;
const digestPattern = /^[0-9a-f]{64}$/u;
const protocols = new Set(["openai-chat", "openai-responses", "anthropic-messages", "gemini-generate"]);
const secretKey = /(?:api[-_]?key|access[-_]?token|refresh[-_]?token|bearer|secret|password|authorization)/iu;
const secretQueryComponents = new Set([
    "key", "token", "secret", "password", "authorization", "auth", "sig", "signature", "credential",
    "apikey", "accesstoken", "refreshtoken", "clientsecret", "authtoken", "bearer",
]);

function secretQueryName(name: string): boolean {
    // Split separators and camelCase so client_secret/authToken match,
    // while tokenizer/monkey stay whole and are not rejected.
    return name.split(/[-_.]|(?=[A-Z])/u)
        .some(part => secretQueryComponents.has(part.toLowerCase()));
}

const providerKeys = new Set([
    "displayName", "protocol", "endpointBase", "apiVersion", "adapterRef", "credentialRef",
    "accountIdentityRef", "networkProfileRef", "approvedHeaderProfileRef",
]);
const identityKeys = new Set([
    "alias", "requestModelId", "resolvedModelId", "version", "catalogSnapshotRef",
    "capabilityRef", "tokenizerRef", "pricingRef",
]);
const parameterKeys = new Set([
    "schemaRef", "clientContextLimit", "maxOutputTokens", "reasoning", "temperature", "topP",
    "stream", "toolChoice", "parallelToolCalls", "inputModalities", "seed", "adapterOptions",
]);
const requestKeys = new Set(["configurationId", "expectedRevision", "provider", "model", "parameters"]);
const referenceKeys = new Set(["id", "version", "digest"]);

function issue(issues: ModelConfigurationIssue[], path: string, message: string): void {
    issues.push({ path, message });
}

function checkKeys(value: Record<string, unknown>, allowed: ReadonlySet<string>, path: string, issues: ModelConfigurationIssue[]): void {
    for (const key of Object.keys(value)) {
        if (!allowed.has(key)) {
            issue(issues, path === "" ? key : `${path}.${key}`, `未知字段「${key}」`);
            continue;
        }
        if (secretKey.test(key)) issue(issues, path === "" ? key : `${path}.${key}`, "配置正文不接受秘密字段；请使用不可变引用");
    }
}

function checkText(value: unknown, path: string, issues: ModelConfigurationIssue[], allowEmpty = false): value is string {
    if (typeof value !== "string" || (!allowEmpty && value.trim().length === 0)) {
        issue(issues, path, "需要非空字符串");
        return false;
    }
    return true;
}

function checkReference(value: unknown, path: string, issues: ModelConfigurationIssue[], optional = false): value is ImmutableReference {
    if (value === undefined && optional) return false;
    if (!isRecord(value)) {
        issue(issues, path, "需要不可变引用 {id, version, digest}");
        return false;
    }
    checkKeys(value, referenceKeys, path, issues);
    if (typeof value.id !== "string" || !uuidPattern.test(value.id)) issue(issues, `${path}.id`, "需要规范 UUID");
    if (typeof value.version !== "string" || value.version.length === 0) issue(issues, `${path}.version`, "需要非空版本");
    if (typeof value.digest !== "string" || !digestPattern.test(value.digest)) issue(issues, `${path}.digest`, "需要 sha256 十六进制");
    return true;
}

function checkEndpoint(value: unknown, path: string, issues: ModelConfigurationIssue[]): void {
    if (!checkText(value, path, issues)) return;
    let url: URL;
    try {
        url = new URL(value);
    } catch {
        issue(issues, path, "需要绝对 URL");
        return;
    }
    if (url.protocol !== "https:" && url.protocol !== "http:") issue(issues, path, "只接受 http/https 端点");
    if (url.username !== "" || url.password !== "") issue(issues, path, "端点不得内嵌凭据");
    if (url.hash !== "") issue(issues, path, "端点不得带片段");
    for (const name of url.searchParams.keys()) {
        if (secretQueryName(name)) {
            issue(issues, path, "端点 query 不得内嵌凭据");
            break;
        }
    }
}

function checkFinite(value: unknown, path: string, issues: ModelConfigurationIssue[], min: number, max: number, integer = false): void {
    if (typeof value !== "number" || !Number.isFinite(value)) {
        issue(issues, path, "需要有限数值");
        return;
    }
    if (integer && !Number.isInteger(value)) issue(issues, path, "需要整数");
    if (value < min || value > max) issue(issues, path, `超出范围 ${min}..${max}`);
}

function checkSetting(
    value: unknown, path: string, issues: ModelConfigurationIssue[], checkValue: (value: unknown, path: string) => void,
): void {
    if (!isRecord(value)) {
        issue(issues, path, "需要 {mode: inherit|omit|explicit}");
        return;
    }
    const mode = value.mode;
    if (mode === "inherit" || mode === "omit") {
        checkKeys(value, new Set(["mode"]), path, issues);
        return;
    }
    if (mode === "explicit") {
        checkKeys(value, new Set(["mode", "value"]), path, issues);
        if (!Object.hasOwn(value, "value")) issue(issues, `${path}.value`, "explicit 需要 value");
        else checkValue(value.value, `${path}.value`);
        return;
    }
    issue(issues, `${path}.mode`, "需要 inherit、omit 或 explicit");
}

function checkProvider(draft: unknown, path: string, issues: ModelConfigurationIssue[]): void {
    if (!isRecord(draft)) {
        issue(issues, path, "需要 provider 候选或不可变引用");
        return;
    }
    checkKeys(draft, providerKeys, path, issues);
    if (!checkText(draft.displayName, `${path}.displayName`, issues)) return;
    if (typeof draft.protocol !== "string" || !protocols.has(draft.protocol)) issue(issues, `${path}.protocol`, "未知协议");
    checkEndpoint(draft.endpointBase, `${path}.endpointBase`, issues);
    if (draft.apiVersion !== undefined) checkText(draft.apiVersion, `${path}.apiVersion`, issues);
    checkReference(draft.adapterRef, `${path}.adapterRef`, issues);
    checkReference(draft.credentialRef, `${path}.credentialRef`, issues, true);
    checkReference(draft.accountIdentityRef, `${path}.accountIdentityRef`, issues);
    checkReference(draft.networkProfileRef, `${path}.networkProfileRef`, issues);
    checkReference(draft.approvedHeaderProfileRef, `${path}.approvedHeaderProfileRef`, issues, true);
}

function checkVersion(value: unknown, path: string, issues: ModelConfigurationIssue[]): void {
    if (!isRecord(value)) {
        issue(issues, path, "需要模型版本判别对象");
        return;
    }
    const kind = value.kind;
    if (kind === "pinned") {
        checkKeys(value, new Set(["kind", "value"]), path, issues);
        checkText(value.value, `${path}.value`, issues);
        return;
    }
    if (kind === "moving-alias" || kind === "unknown") {
        checkKeys(value, new Set(["kind"]), path, issues);
        return;
    }
    issue(issues, `${path}.kind`, "需要 pinned、moving-alias 或 unknown");
}

function checkIdentity(value: unknown, path: string, issues: ModelConfigurationIssue[]): void {
    if (!isRecord(value)) {
        issue(issues, path, "需要 model 判别对象");
        return;
    }
    checkKeys(value, identityKeys, path, issues);
    checkText(value.alias, `${path}.alias`, issues);
    checkText(value.requestModelId, `${path}.requestModelId`, issues);
    if (value.resolvedModelId !== undefined) checkText(value.resolvedModelId, `${path}.resolvedModelId`, issues);
    checkVersion(value.version, `${path}.version`, issues);
    checkReference(value.catalogSnapshotRef, `${path}.catalogSnapshotRef`, issues);
    checkReference(value.capabilityRef, `${path}.capabilityRef`, issues);
    checkReference(value.tokenizerRef, `${path}.tokenizerRef`, issues);
    checkReference(value.pricingRef, `${path}.pricingRef`, issues, true);
}

function scalar(value: unknown): boolean {
    return value === null || typeof value === "string" || typeof value === "boolean" || (typeof value === "number" && Number.isFinite(value));
}

function checkParameters(value: unknown, path: string, issues: ModelConfigurationIssue[]): void {
    if (!isRecord(value)) {
        issue(issues, path, "需要 parameters 候选或不可变引用");
        return;
    }
    checkKeys(value, parameterKeys, path, issues);
    checkReference(value.schemaRef, `${path}.schemaRef`, issues);
    checkSetting(value.clientContextLimit, `${path}.clientContextLimit`, issues, (candidate, at) => checkFinite(candidate, at, issues, 1, Number.MAX_SAFE_INTEGER, true));
    checkSetting(value.maxOutputTokens, `${path}.maxOutputTokens`, issues, (candidate, at) => checkFinite(candidate, at, issues, 1, Number.MAX_SAFE_INTEGER, true));
    checkSetting(value.reasoning, `${path}.reasoning`, issues, (candidate, at) => {
        if (!isRecord(candidate)) {
            issue(issues, at, "需要 {mode, level?, budgetTokens?}");
            return;
        }
        checkKeys(candidate, new Set(["mode", "level", "budgetTokens"]), at, issues);
        checkText(candidate.mode, `${at}.mode`, issues);
        if (candidate.level !== undefined) checkText(candidate.level, `${at}.level`, issues);
        if (candidate.budgetTokens !== undefined) checkFinite(candidate.budgetTokens, `${at}.budgetTokens`, issues, 1, Number.MAX_SAFE_INTEGER, true);
    });
    checkSetting(value.temperature, `${path}.temperature`, issues, (candidate, at) => checkFinite(candidate, at, issues, 0, 2));
    checkSetting(value.topP, `${path}.topP`, issues, (candidate, at) => checkFinite(candidate, at, issues, 0, 1));
    checkSetting(value.stream, `${path}.stream`, issues, (candidate, at) => {
        if (typeof candidate !== "boolean") issue(issues, at, "需要布尔值");
    });
    checkSetting(value.toolChoice, `${path}.toolChoice`, issues, (candidate, at) => {
        if (!isRecord(candidate)) {
            issue(issues, at, "需要 {mode, toolId?}");
            return;
        }
        checkKeys(candidate, new Set(["mode", "toolId"]), at, issues);
        checkText(candidate.mode, `${at}.mode`, issues);
        if (candidate.toolId !== undefined) checkText(candidate.toolId, `${at}.toolId`, issues);
    });
    checkSetting(value.parallelToolCalls, `${path}.parallelToolCalls`, issues, (candidate, at) => {
        if (typeof candidate !== "boolean") issue(issues, at, "需要布尔值");
    });
    checkSetting(value.inputModalities, `${path}.inputModalities`, issues, (candidate, at) => {
        if (!Array.isArray(candidate) || candidate.length === 0) {
            issue(issues, at, "需要非空模态数组");
            return;
        }
        for (const [index, entry] of candidate.entries()) checkText(entry, `${at}[${index}]`, issues);
    });
    checkSetting(value.seed, `${path}.seed`, issues, (candidate, at) => checkFinite(candidate, at, issues, 0, Number.MAX_SAFE_INTEGER, true));
    if (!isRecord(value.adapterOptions)) {
        issue(issues, `${path}.adapterOptions`, "需要适配器选项对象");
        return;
    }
    for (const [key, setting] of Object.entries(value.adapterOptions)) {
        const at = `${path}.adapterOptions.${key}`;
        if (!/^[a-z][A-Za-z0-9]*$/u.test(key)) issue(issues, at, "选项名需要小驼峰标识符");
        if (secretKey.test(key)) issue(issues, at, "适配器选项不接受秘密字段");
        checkSetting(setting, at, issues, (candidate, pathAt) => {
            if (!scalar(candidate)) issue(issues, pathAt, "只接受标量选项值");
        });
    }
}

function isReference(value: unknown): boolean {
    return isRecord(value) && typeof value.id === "string" && typeof value.version === "string" && typeof value.digest === "string" && !("protocol" in value);
}

const capabilityKeys = new Set([
    "configurationId", "revision", "executionSubject", "features", "contextWindow",
    "maxOutputTokens", "inputModalities", "outputModalities",
]);
const featureRecordKeys = new Set([
    "support", "declaredEvidenceRefs", "measuredEvidenceRefs", "reportedEvidenceRefs",
    "sourceEvidenceRef", "testedAt", "expiresAt", "testedLimitsRef",
]);
const timestampPattern = /^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]{3}Z$/u;

function checkTimestamp(value: unknown, path: string, issues: ModelConfigurationIssue[]): number | undefined {
    if (typeof value !== "string" || !timestampPattern.test(value) || !Number.isFinite(Date.parse(value)) ||
        new Date(value).toISOString() !== value) {
        issue(issues, path, "需要 ISO UTC 时间（毫秒精度）");
        return undefined;
    }
    return Date.parse(value);
}

function checkEvidenceRefs(value: unknown, path: string, issues: ModelConfigurationIssue[]): number {
    if (!Array.isArray(value)) {
        issue(issues, path, "需要不可变引用数组");
        return 0;
    }
    for (const [index, entry] of value.entries()) checkReference(entry, `${path}[${index}]`, issues);
    return value.length;
}

function checkFeatureRecord(value: unknown, path: string, issues: ModelConfigurationIssue[]): void {
    if (!isRecord(value)) {
        issue(issues, path, "需要能力证据记录");
        return;
    }
    checkKeys(value, featureRecordKeys, path, issues);
    const support = value.support;
    if (support !== "supported" && support !== "unsupported" && support !== "unverified") {
        issue(issues, `${path}.support`, "需要 supported、unsupported 或 unverified");
    }
    const declared = checkEvidenceRefs(value.declaredEvidenceRefs, `${path}.declaredEvidenceRefs`, issues);
    const measured = checkEvidenceRefs(value.measuredEvidenceRefs, `${path}.measuredEvidenceRefs`, issues);
    const reported = checkEvidenceRefs(value.reportedEvidenceRefs, `${path}.reportedEvidenceRefs`, issues);
    for (const key of ["testedAt", "expiresAt"] as const) {
        if (key in value && value[key] === undefined) issue(issues, `${path}.${key}`, "省略该字段而不是传 undefined");
    }
    for (const key of ["sourceEvidenceRef", "testedLimitsRef"] as const) {
        if (value[key] !== undefined) checkReference(value[key], `${path}.${key}`, issues);
    }
    const testedAt = value.testedAt === undefined ? undefined : checkTimestamp(value.testedAt, `${path}.testedAt`, issues);
    const expiresAt = value.expiresAt === undefined ? undefined : checkTimestamp(value.expiresAt, `${path}.expiresAt`, issues);
    if (support === "supported" && declared + measured + reported === 0) {
        issue(issues, path, "supported 需要至少一条声明/实测/报告证据引用");
    }
    if (measured > 0 && testedAt === undefined) issue(issues, `${path}.testedAt`, "实测证据需要测试时间");
    if (testedAt !== undefined && expiresAt !== undefined && expiresAt <= testedAt) {
        issue(issues, `${path}.expiresAt`, "失效时间必须晚于测试时间");
    }
}

/** Structural validation of a capability candidate; the store binds it to a configuration revision. */
export function validateCapabilityCandidate(value: unknown): ModelConfigurationValidation {
    const issues: ModelConfigurationIssue[] = [];
    if (!isRecord(value)) return { ok: false, issues: [{ path: "", message: "需要能力证据候选对象" }] };
    checkKeys(value, capabilityKeys, "", issues);
    if (typeof value.configurationId !== "string" || !uuidPattern.test(value.configurationId)) {
        issue(issues, "configurationId", "需要规范 UUID");
    }
    if (value.revision !== undefined && (typeof value.revision !== "number" || !Number.isInteger(value.revision) || value.revision < 1)) {
        issue(issues, "revision", "需要正整数 revision");
    }
    if (value.executionSubject !== undefined && (typeof value.executionSubject !== "string" || !digestPattern.test(value.executionSubject))) {
        issue(issues, "executionSubject", "需要 sha256 十六进制");
    }
    if (!isRecord(value.features) || Object.keys(value.features).length === 0) {
        issue(issues, "features", "至少需要一项能力");
    } else {
        for (const [feature, record] of Object.entries(value.features)) {
            if (!/^[a-z][a-z0-9]*(?:-[a-z0-9]+)*$/u.test(feature)) {
                issue(issues, `features.${feature}`, "能力项需要小写短横线标识符");
                continue;
            }
            checkFeatureRecord(record, `features.${feature}`, issues);
        }
    }
    for (const key of ["contextWindow", "maxOutputTokens"] as const) {
        const candidate = value[key];
        if (candidate !== undefined && (typeof candidate !== "number" || !Number.isInteger(candidate) || candidate < 1)) {
            issue(issues, key, "需要正整数");
        }
    }
    for (const key of ["inputModalities", "outputModalities"] as const) {
        const list = value[key];
        if (!Array.isArray(list) || list.length === 0) {
            issue(issues, key, "需要非空模态数组");
            continue;
        }
        for (const [index, entry] of list.entries()) checkText(entry, `${key}[${index}]`, issues);
    }
    return { ok: issues.length === 0, issues };
}

function digestOf(value: unknown): string {
    return createHash("sha256").update(canonicalize(value), "utf8").digest("hex");
}

/** Execution projection: display fields, ids, publication status and evidence refs never enter it. */
export function executionSubject(
    provider: ModelProviderDraft, model: ModelIdentityDraft, parameters: ModelParameterProfileDraft,
): string {
    return digestOf({
        provider: {
            protocol: provider.protocol,
            endpointBase: provider.endpointBase,
            apiVersion: provider.apiVersion ?? null,
            adapterRef: provider.adapterRef,
            credentialRef: provider.credentialRef ?? null,
            accountIdentityRef: provider.accountIdentityRef,
            networkProfileRef: provider.networkProfileRef,
            approvedHeaderProfileRef: provider.approvedHeaderProfileRef ?? null,
        },
        model: {
            requestModelId: model.requestModelId,
            resolvedModelId: model.resolvedModelId ?? null,
            version: model.version,
            catalogSnapshotRef: model.catalogSnapshotRef,
            tokenizerRef: model.tokenizerRef,
        },
        parameters,
    });
}

export function configurationDigest(revision: {
    readonly id: string; readonly revision: number; readonly status: string;
    readonly providerRef: ImmutableReference; readonly model: ModelIdentityDraft;
    readonly parametersRef: ImmutableReference;
}): string {
    return digestOf({
        id: revision.id, revision: revision.revision, status: revision.status,
        providerRef: revision.providerRef, model: revision.model, parametersRef: revision.parametersRef,
    });
}

/** Structural validation only; reference existence is checked by the store. */
export function validateDraftRequest(request: unknown): ModelConfigurationValidation {
    const issues: ModelConfigurationIssue[] = [];
    if (!isRecord(request)) {
        return { ok: false, issues: [{ path: "", message: "需要草稿请求对象" }] };
    }
    checkKeys(request, requestKeys, "", issues);
    if (request.configurationId !== undefined && (typeof request.configurationId !== "string" || !uuidPattern.test(request.configurationId))) {
        issue(issues, "configurationId", "需要规范 UUID");
    }
    if (typeof request.expectedRevision !== "number" || !Number.isInteger(request.expectedRevision) || request.expectedRevision < 0) {
        issue(issues, "expectedRevision", "需要非负整数");
    }
    const provider = request.provider;
    if (isReference(provider)) checkReference(provider, "provider", issues);
    else checkProvider(provider, "provider", issues);
    checkIdentity(request.model, "model", issues);
    const parameters = request.parameters;
    if (isReference(parameters)) checkReference(parameters, "parameters", issues);
    else checkParameters(parameters, "parameters", issues);

    // 无法在此处解析引用，因此只有全部内联时才给出执行摘要。
    let subject: string | undefined;
    if (issues.length === 0 && isRecord(provider) && !isReference(provider) && isRecord(request.model) && isRecord(parameters) && !isReference(parameters)) {
        subject = executionSubject(provider as unknown as ModelProviderDraft, request.model as unknown as ModelIdentityDraft, parameters as unknown as ModelParameterProfileDraft);
    }
    return subject === undefined ? { ok: issues.length === 0, issues } : { ok: issues.length === 0, issues, executionSubject: subject };
}
