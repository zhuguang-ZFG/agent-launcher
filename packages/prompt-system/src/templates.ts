// F09 模板资源：只装载受管 bundle（UTF-8 无 BOM、LF、逐文件 SHA-256），运行时不读 docs/。
// 发布到新物理目录并写入 bundle-manifest.json；符号链接/非物理目录、篡改与未发布目录一律拒绝。

import { createHash } from "node:crypto";
import { lstatSync, mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { dirname, join, resolve } from "node:path";
import { ContractError, canonicalize } from "../../contracts/src/index.ts";
import type { PromptRole } from "../../contracts/src/index.ts";

const sha256Pattern = /^[0-9a-f]{64}$/u;
const templateIdPattern = /^chipdeck\.[a-z0-9.-]+$/u;
const variableNamePattern = /^[A-Za-z_][A-Za-z0-9_]*$/u;
const localePattern = /^[a-z]{2}-[A-Z]{2}$/u;

export const templateKinds = ["core", "role", "domain", "runtime-context", "project", "preference"] as const;
export const promptRoles = ["plan", "build", "review", "debug", "integration"] as const;
export const workModes = ["ask", "plan", "build", "review", "debug", "research", "learn", "integration", "optimize"] as const;
export const compositionStages = [
    "core", "role", "domain", "runtime-context", "tool-definitions",
    "project-instructions", "preferences", "skills", "source-data", "conversation",
] as const;

const stageAliases: Readonly<Record<string, (typeof compositionStages)[number]>> = {
    "selected-role": "role",
    "optional-selected-domain": "domain",
    "optional-embedded": "domain",
    "user-preferences": "preferences",
    "selected-skills": "skills",
};
const variableKeys = new Set(["name", "schemaId", "required", "sourceScope", "missing", "render"]);
const runtimeContextVariable = "runtime_context_json";
const runtimeContextSchemaId = "ChipDeckRuntimePromptContext.v2";

export type TemplateKind = (typeof templateKinds)[number];
export type CompositionStage = (typeof compositionStages)[number];

export interface TemplateVariableDeclaration {
    readonly name: string;
    readonly schemaId: string;
    readonly required: boolean;
    readonly sourceScope: "host" | "project-binding" | "user-preference";
    readonly missing: "reject" | "omit-section";
}

export interface PromptTemplateRecord {
    readonly id: string;
    readonly version: string;
    readonly sha256: string;
    readonly kind: TemplateKind;
    readonly locale: string;
    readonly path: string;
    /** 原始字节只读副本；记录对象已冻结，调用方不得原地改写。 */
    readonly bytes: Uint8Array;
    readonly text: string;
    readonly variables: readonly TemplateVariableDeclaration[];
    readonly provenanceRefs: readonly string[];
    readonly runtimePolicyRef: string;
    readonly promptRole?: PromptRole;
    readonly workMode?: string;
}

export interface ModeTemplateBinding {
    readonly requiredMode: string;
    readonly promptRole: PromptRole;
    readonly templateId: string;
}

export interface PromptTemplateBundle {
    readonly bundleVersion: string;
    readonly manifestSha256: string;
    readonly directory: string;
    readonly templates: readonly PromptTemplateRecord[];
    readonly modeBindings: readonly ModeTemplateBinding[];
    readonly compositionOrder: readonly CompositionStage[];
    readonly runtimePolicyRef: string;
}

export interface PublishReceipt {
    readonly directory: string;
    readonly manifestSha256: string;
}

interface LoadedManifest {
    readonly document: Record<string, unknown>;
    readonly bytes: Buffer;
}

function invalid(message: string): never {
    throw new ContractError("InvalidInput", message);
}

function errorMessage(error: unknown): string {
    return error instanceof Error ? error.message : String(error);
}

function sha256Of(bytes: Uint8Array): string {
    return createHash("sha256").update(bytes).digest("hex");
}

/** 冻结普通 JSON 数据图；TypedArray 视图无内容冻结语义，按约定只读。 */
export function freezeJson<T>(value: T): T {
    if (value !== null && typeof value === "object" && !ArrayBuffer.isView(value)) {
        for (const item of Object.values(value)) freezeJson(item);
        Object.freeze(value);
    }
    return value;
}

function physicalDirectory(directory: string): string {
    if (typeof directory !== "string" || directory.length === 0) invalid("bundle directory is required");
    const absolute = resolve(directory);
    const stats = lstatSync(absolute, { throwIfNoEntry: false });
    if (stats === undefined) invalid(`bundle directory does not exist: ${directory}`);
    if (stats.isSymbolicLink()) invalid("bundle directory must be a physical directory, not a link");
    if (!stats.isDirectory()) invalid("bundle path must be a directory");
    return absolute;
}

function relativeBundlePath(value: unknown): string {
    if (typeof value !== "string" || value.length === 0 || value.length > 256) invalid("template path must be a bounded string");
    if (value.startsWith("/") || value.includes("\\") || !value.endsWith(".md")) invalid(`template path is not a relative markdown path: ${value}`);
    const segments = value.split("/");
    if (segments.some(segment => segment === "" || segment === "." || segment === "..")) invalid(`template path escapes the bundle: ${value}`);
    return value;
}

interface LoadedFile {
    readonly bytes: Buffer;
    readonly text: string;
}

function loadBundleFile(root: string, relativePath: string, label: string): LoadedFile {
    const absolute = join(root, relativePath);
    const stats = lstatSync(absolute, { throwIfNoEntry: false });
    if (stats === undefined) invalid(`bundle is missing ${label}: ${relativePath}`);
    if (stats.isSymbolicLink()) invalid(`bundle ${label} must be a physical file, not a link: ${relativePath}`);
    if (!stats.isFile()) invalid(`bundle ${label} must be a regular file: ${relativePath}`);
    const bytes = readFileSync(absolute);
    if (bytes.length >= 3 && bytes[0] === 0xEF && bytes[1] === 0xBB && bytes[2] === 0xBF) {
        invalid(`bundle ${label} must not carry a UTF-8 BOM: ${relativePath}`);
    }
    let text: string;
    try {
        text = new TextDecoder("utf-8", { fatal: true, ignoreBOM: true }).decode(bytes);
    } catch {
        return invalid(`bundle ${label} is not valid UTF-8: ${relativePath}`);
    }
    if (text.includes("\r")) invalid(`bundle ${label} must use LF line endings: ${relativePath}`);
    return { bytes, text };
}

function loadJsonDocument(root: string, name: string): LoadedManifest {
    const file = loadBundleFile(root, name, "manifest");
    let document: unknown;
    try {
        document = JSON.parse(file.text);
    } catch {
        return invalid(`bundle ${name} is not valid JSON`);
    }
    if (document === null || typeof document !== "object" || Array.isArray(document)) invalid(`bundle ${name} must be a JSON object`);
    return { document: document as Record<string, unknown>, bytes: file.bytes };
}

function requiredString(object: Record<string, unknown>, key: string, limit: number, label: string): string {
    const value = object[key];
    if (typeof value !== "string" || value.length === 0 || value.length > limit) invalid(`${label}.${key} must be a bounded string`);
    return value;
}

function compositionOrderOf(value: unknown): CompositionStage[] {
    if (!Array.isArray(value) || value.length !== compositionStages.length) {
        invalid("manifest compositionOrder must list the ten composition stages");
    }
    const stages = value.map(entry => {
        if (typeof entry !== "string") invalid("manifest compositionOrder entries must be strings");
        const aliased = stageAliases[entry];
        return aliased ?? (entry as CompositionStage);
    });
    if (!stages.every((stage, index) => stage === compositionStages[index])) {
        invalid("manifest compositionOrder does not follow core, role, domain, runtime-context, tool-definitions, project-instructions, preferences, skills, source-data, conversation");
    }
    return stages;
}

function parseVariable(
    entry: unknown, templateId: string, seen: Set<string>,
): TemplateVariableDeclaration {
    if (entry === null || typeof entry !== "object" || Array.isArray(entry)) invalid(`template ${templateId} has a malformed variable declaration`);
    const object = entry as Record<string, unknown>;
    for (const key of Object.keys(object)) {
        if (!variableKeys.has(key)) invalid(`template ${templateId} variable has an undeclared field ${key}`);
    }
    if (typeof object.name !== "string" || !variableNamePattern.test(object.name) || object.name.length > 128) {
        invalid(`template ${templateId} variable name must match ${variableNamePattern.source}`);
    }
    if (seen.has(object.name)) invalid(`template ${templateId} declares variable ${object.name} twice`);
    seen.add(object.name);
    if (typeof object.schemaId !== "string" || object.schemaId.length === 0 || object.schemaId.length > 256) {
        invalid(`template ${templateId} variable ${object.name} needs a schemaId`);
    }
    if (typeof object.required !== "boolean") invalid(`template ${templateId} variable ${object.name} needs a boolean required flag`);
    if (object.sourceScope !== "host" && object.sourceScope !== "project-binding" && object.sourceScope !== "user-preference") {
        invalid(`template ${templateId} variable ${object.name} has an unknown sourceScope`);
    }
    if (object.missing !== "reject" && object.missing !== "omit-section") {
        invalid(`template ${templateId} variable ${object.name} has an unknown missing policy`);
    }
    if (object.render !== undefined && object.render !== "canonical-json-no-recursion") {
        invalid(`template ${templateId} variable ${object.name} has an unsupported render mode`);
    }
    // 必需变量不允许被 omit-section 静默省略（内置 core 与 runtime 必需字段禁止 omit）。
    if (object.required && object.missing !== "reject") invalid(`template ${templateId} variable ${object.name} is required and cannot omit its section`);
    return {
        name: object.name,
        schemaId: object.schemaId,
        required: object.required,
        sourceScope: object.sourceScope,
        missing: object.missing,
    };
}

interface ParsedTemplate {
    readonly id: string;
    readonly version: string;
    readonly path: string;
    readonly kind: TemplateKind;
    readonly locale: string;
    readonly sha256: string;
    readonly bytes: number;
    readonly variables: TemplateVariableDeclaration[];
    readonly promptRole?: PromptRole;
    readonly workMode?: string;
}

function parsePromptRole(value: unknown, label: string): PromptRole {
    if (typeof value !== "string" || !(promptRoles as readonly string[]).includes(value)) invalid(`${label} must be one of ${promptRoles.join(", ")}`);
    return value as PromptRole;
}

function parseTemplateEntry(entry: unknown, index: number): ParsedTemplate {
    if (entry === null || typeof entry !== "object" || Array.isArray(entry)) invalid(`manifest templates[${index}] must be an object`);
    const object = entry as Record<string, unknown>;
    const id = requiredString(object, "id", 128, `templates[${index}]`);
    if (!templateIdPattern.test(id)) invalid(`template id ${id} must look like chipdeck.<name>`);
    const version = requiredString(object, "version", 64, `templates[${index}]`);
    const path = relativeBundlePath(object.path);
    if (typeof object.kind !== "string" || !(templateKinds as readonly string[]).includes(object.kind)) {
        invalid(`template ${id} has an unknown kind`);
    }
    const kind = object.kind as TemplateKind;
    const locale = requiredString(object, "locale", 32, `templates[${index}]`);
    if (!localePattern.test(locale)) invalid(`template ${id} locale must look like zh-CN`);
    if (typeof object.sha256 !== "string" || !sha256Pattern.test(object.sha256)) invalid(`template ${id} needs a lowercase SHA-256`);
    if (!Number.isSafeInteger(object.bytes) || (object.bytes as number) < 0) invalid(`template ${id} needs a byte length`);
    if (!Array.isArray(object.variables)) invalid(`template ${id} must declare its variables array`);
    const seen = new Set<string>();
    const variables = object.variables.map(variable => parseVariable(variable, id, seen));
    if (object.loadWhen !== undefined && (typeof object.loadWhen !== "string" || object.loadWhen.length === 0 || object.loadWhen.length > 64)) {
        invalid(`template ${id} loadWhen must be a bounded string`);
    }

    let promptRole: PromptRole | undefined;
    let workMode: string | undefined;
    if (kind === "role") {
        const segments = id.split(".");
        if (segments.length < 3) invalid(`role template ${id} must look like chipdeck.roles.<role>[.<variant>]`);
        const baseRole = parsePromptRole(segments[2], `role template ${id} base`);
        const variant = segments.slice(3).join(".");
        if (variant.length === 0) {
            if (object.loadWhen !== `role=${baseRole}`) invalid(`base role template ${id} must load for role=${baseRole}`);
            if (object.promptRole !== undefined && object.promptRole !== baseRole) invalid(`base role template ${id} cannot remap its prompt role`);
            promptRole = baseRole;
        } else {
            if (object.promptRole === undefined) invalid(`role variant ${id} must declare its promptRole mapping`);
            promptRole = parsePromptRole(object.promptRole, `role variant ${id}`);
            if (typeof object.loadWhen !== "string" || !object.loadWhen.startsWith("mode=")) invalid(`role variant ${id} must load for a mode`);
            const mode = object.loadWhen.slice("mode=".length);
            if (!(workModes as readonly string[]).includes(mode)) invalid(`role variant ${id} binds an unknown work mode`);
            workMode = mode;
        }
    } else {
        if (object.promptRole !== undefined || object.loadWhen?.toString().startsWith("mode=")) {
            invalid(`template ${id} of kind ${kind} cannot carry role or mode mapping`);
        }
        if (kind === "core" && id !== "chipdeck.core") invalid("the core template must be chipdeck.core");
        if (kind === "runtime-context" && id !== "chipdeck.runtime-context") invalid("the runtime-context template must be chipdeck.runtime-context");
    }
    return {
        id, version, path, kind, locale,
        sha256: object.sha256,
        bytes: object.bytes as number,
        variables,
        ...(promptRole === undefined ? {} : { promptRole }),
        ...(workMode === undefined ? {} : { workMode }),
    };
}

interface ParsedManifest {
    readonly bundleVersion: string;
    readonly runtimePolicyRef: string;
    readonly compositionOrder: CompositionStage[];
    readonly templates: ParsedTemplate[];
    readonly modeBindings: ModeTemplateBinding[];
    readonly provenanceRefs: string[];
}

function parseModeBindings(value: unknown, templates: readonly ParsedTemplate[]): ModeTemplateBinding[] {
    if (value === undefined) return [];
    if (!Array.isArray(value)) invalid("manifest modeBindings must be an array");
    const bindings: ModeTemplateBinding[] = [];
    const seenModes = new Set<string>();
    for (const [index, entry] of value.entries()) {
        if (entry === null || typeof entry !== "object" || Array.isArray(entry)) invalid(`modeBindings[${index}] must be an object`);
        const object = entry as Record<string, unknown>;
        if (typeof object.requiredMode !== "string" || !(workModes as readonly string[]).includes(object.requiredMode)) {
            invalid(`modeBindings[${index}] must name a known work mode`);
        }
        if (seenModes.has(object.requiredMode)) invalid(`work mode ${object.requiredMode} is bound twice`);
        seenModes.add(object.requiredMode);
        const promptRole = parsePromptRole(object.promptRole, `modeBindings[${index}].promptRole`);
        const templateId = requiredString(object, "templateId", 128, `modeBindings[${index}]`);
        const template = templates.find(candidate => candidate.id === templateId);
        if (template === undefined || template.kind !== "role") invalid(`mode binding ${object.requiredMode} must reference a role template`);
        if (template.promptRole !== promptRole) invalid(`mode binding ${object.requiredMode} disagrees with template ${templateId} prompt role`);
        if (template.workMode === undefined) {
            if (object.requiredMode !== promptRole) invalid(`base role template ${templateId} can only serve its own work mode`);
        } else if (template.workMode !== object.requiredMode) {
            invalid(`mode binding ${object.requiredMode} disagrees with template ${templateId} load mode`);
        }
        bindings.push({ requiredMode: object.requiredMode, promptRole, templateId });
    }
    // 每个变体必须由恰好一条模式映射指向；不允许存在无法选择的变体。
    for (const template of templates) {
        if (template.kind !== "role" || template.workMode === undefined) continue;
        const bound = bindings.filter(binding => binding.templateId === template.id);
        if (bound.length !== 1) invalid(`role variant ${template.id} must be bound by exactly one mode mapping`);
    }
    return bindings;
}

function parseManifest(manifest: Record<string, unknown>): ParsedManifest {
    if (manifest.schemaVersion !== 1) invalid("bundle manifest schemaVersion must be 1");
    const bundleVersion = requiredString(manifest, "bundleVersion", 64, "manifest");
    if (manifest.encoding !== "UTF-8-no-BOM-LF") invalid("bundle manifest must declare UTF-8-no-BOM-LF");
    if (manifest.roleSelection !== "exactly-one") invalid("bundle manifest roleSelection must be exactly-one");
    const runtimePolicyRef = requiredString(manifest, "runtimePolicyRef", 256, "manifest");
    const compositionOrder = compositionOrderOf(manifest.compositionOrder);
    if (!Array.isArray(manifest.templates) || manifest.templates.length === 0) invalid("bundle manifest must declare templates");
    const templates = manifest.templates.map((entry, index) => parseTemplateEntry(entry, index));

    const ids = new Set<string>();
    const paths = new Set<string>();
    for (const template of templates) {
        if (ids.has(template.id)) invalid(`duplicate template id ${template.id}`);
        ids.add(template.id);
        if (paths.has(template.path)) invalid(`duplicate template path ${template.path}`);
        paths.add(template.path);
    }
    const cores = templates.filter(template => template.kind === "core");
    if (cores.length !== 1) invalid("bundle must contain exactly one core template");
    if (templates.filter(template => template.kind === "runtime-context").length > 1) {
        invalid("bundle may contain at most one runtime-context template");
    }
    // 同一变量名在整个 bundle 内必须使用同一 schemaId，避免按模板换用不同 DTO 版本。
    const schemaIds = new Map<string, string>();
    for (const template of templates) {
        for (const variable of template.variables) {
            const known = schemaIds.get(variable.name);
            if (known !== undefined && known !== variable.schemaId) invalid(`variable ${variable.name} is declared with different schema ids`);
            schemaIds.set(variable.name, variable.schemaId);
        }
    }
    // 一个 role 只允许一个基础模板；变体不得与基础模板或彼此重复同一 (role, mode)。
    const roleKeys = new Set<string>();
    for (const template of templates) {
        if (template.kind !== "role") continue;
        const key = `${template.promptRole}\u0000${template.workMode ?? ""}`;
        if (roleKeys.has(key)) invalid(`role ${template.promptRole} is defined twice for the same selection`);
        roleKeys.add(key);
    }
    const modeBindings = parseModeBindings(manifest.modeBindings, templates);
    const provenanceRefs: string[] = [];
    if (manifest.sourceReferences !== undefined) {
        if (!Array.isArray(manifest.sourceReferences)) invalid("manifest sourceReferences must be an array");
        for (const reference of manifest.sourceReferences) {
            if (reference === null || typeof reference !== "object" || Array.isArray(reference)) invalid("manifest sourceReferences entries must be objects");
            provenanceRefs.push(requiredString(reference as Record<string, unknown>, "id", 256, "sourceReferences"));
        }
    }
    return { bundleVersion, runtimePolicyRef, compositionOrder, templates, modeBindings, provenanceRefs };
}

function verifyTemplateFile(root: string, template: ParsedTemplate, provenanceRefs: readonly string[], runtimePolicyRef: string): PromptTemplateRecord {
    const file = loadBundleFile(root, template.path, "template");
    if (file.bytes.byteLength !== template.bytes) {
        invalid(`template ${template.id} byte length ${file.bytes.byteLength} does not match the manifest (${template.bytes})`);
    }
    const digest = sha256Of(file.bytes);
    if (digest !== template.sha256) invalid(`template ${template.id} SHA-256 does not match the manifest`);
    for (const variable of template.variables) {
        if (!file.text.includes("{{" + variable.name + "}}")) {
            invalid(`template ${template.id} declares variable ${variable.name} but never places {{${variable.name}}}`);
        }
    }
    const record: PromptTemplateRecord = {
        id: template.id,
        version: template.version,
        sha256: digest,
        kind: template.kind,
        locale: template.locale,
        path: template.path,
        bytes: file.bytes,
        text: file.text,
        variables: template.variables.map(variable => freezeJson({ ...variable })),
        provenanceRefs: [...provenanceRefs],
        runtimePolicyRef,
        ...(template.promptRole === undefined ? {} : { promptRole: template.promptRole }),
        ...(template.workMode === undefined ? {} : { workMode: template.workMode }),
    };
    return freezeJson(record);
}

function loadSourceBundle(root: string): PromptTemplateBundle {
    const manifest = loadJsonDocument(root, "manifest.json");
    const parsed = parseManifest(manifest.document);
    const templates = parsed.templates.map(template =>
        verifyTemplateFile(root, template, parsed.provenanceRefs, parsed.runtimePolicyRef));
    const bundle: PromptTemplateBundle = {
        bundleVersion: parsed.bundleVersion,
        manifestSha256: sha256Of(manifest.bytes),
        directory: root,
        templates,
        modeBindings: parsed.modeBindings.map(binding => freezeJson({ ...binding })),
        compositionOrder: [...parsed.compositionOrder],
        runtimePolicyRef: parsed.runtimePolicyRef,
    };
    return freezeJson(bundle);
}

interface PublishedTemplateRef {
    readonly id: string;
    readonly version: string;
    readonly sha256: string;
    readonly kind: string;
    readonly locale: string;
    readonly path: string;
}

function parsePublishedRefs(value: unknown): PublishedTemplateRef[] {
    if (!Array.isArray(value) || value.length === 0) invalid("bundle-manifest.json must list templateRefs");
    return value.map((entry, index) => {
        if (entry === null || typeof entry !== "object" || Array.isArray(entry)) invalid(`templateRefs[${index}] must be an object`);
        const object = entry as Record<string, unknown>;
        if (typeof object.sha256 !== "string" || !sha256Pattern.test(object.sha256)) invalid(`templateRefs[${index}] needs a lowercase SHA-256`);
        if (typeof object.kind !== "string" || !(templateKinds as readonly string[]).includes(object.kind)) invalid(`templateRefs[${index}] has an unknown kind`);
        return {
            id: requiredString(object, "id", 128, `templateRefs[${index}]`),
            version: requiredString(object, "version", 64, `templateRefs[${index}]`),
            sha256: object.sha256,
            kind: object.kind,
            locale: requiredString(object, "locale", 32, `templateRefs[${index}]`),
            path: relativeBundlePath(object.path),
        };
    });
}

function loadPublishedBundle(root: string, publication: LoadedManifest): PromptTemplateBundle {
    const document = publication.document;
    if (document.schemaVersion !== 1) invalid("bundle-manifest.json schemaVersion must be 1");
    const bundleVersion = requiredString(document, "bundleVersion", 64, "bundle-manifest");
    if (typeof document.manifestSha256 !== "string" || !sha256Pattern.test(document.manifestSha256)) {
        invalid("bundle-manifest.json needs the manifest SHA-256 anchor");
    }
    const refs = parsePublishedRefs(document.templateRefs);
    const bundle = loadSourceBundle(root);
    if (bundle.manifestSha256 !== document.manifestSha256) invalid("bundle manifest SHA-256 does not match bundle-manifest.json");
    if (bundle.bundleVersion !== bundleVersion) invalid("bundle version does not match bundle-manifest.json");
    if (refs.length !== bundle.templates.length) invalid("bundle-manifest.json templateRefs are incomplete");
    for (const ref of refs) {
        const template = bundle.templates.find(candidate => candidate.id === ref.id);
        if (template === undefined || template.version !== ref.version || template.sha256 !== ref.sha256 ||
            template.kind !== ref.kind || template.locale !== ref.locale || template.path !== ref.path) {
            invalid(`bundle-manifest.json reference ${ref.id} does not match the sealed manifest`);
        }
    }
    return bundle;
}

/** 装载并严格校验模板 bundle；未发布（既无 manifest.json 也无 bundle-manifest.json）视为无效。 */
export function loadTemplateBundle(directory: string): PromptTemplateBundle {
    const root = physicalDirectory(directory);
    const publication = lstatSync(join(root, "bundle-manifest.json"), { throwIfNoEntry: false });
    if (publication !== undefined) {
        if (publication.isSymbolicLink() || !publication.isFile()) invalid("bundle-manifest.json must be a physical regular file");
        return loadPublishedBundle(root, loadJsonDocument(root, "bundle-manifest.json"));
    }
    const source = lstatSync(join(root, "manifest.json"), { throwIfNoEntry: false });
    if (source === undefined) invalid("directory is not a published or source prompt bundle (missing manifest.json)");
    return loadSourceBundle(root);
}

/** 发布已验证 bundle 到全新物理目录；bundle-manifest.json 与全部文件均独占创建。 */
export function publishTemplateBundle(sourceDirectory: string, targetDirectory: string): PublishReceipt {
    const bundle = loadTemplateBundle(sourceDirectory);
    if (typeof targetDirectory !== "string" || targetDirectory.length === 0) invalid("publish target directory is required");
    const target = resolve(targetDirectory);
    if (target === bundle.directory) invalid("publish target must differ from the source bundle");
    if (lstatSync(target, { throwIfNoEntry: false }) !== undefined) invalid("publish target already exists");
    try {
        mkdirSync(target);
    } catch (error) {
        return invalid(`publish target cannot be created as a new directory: ${errorMessage(error)}`);
    }
    try {
        writeFileSync(join(target, "manifest.json"), readFileSync(join(bundle.directory, "manifest.json")), { flag: "wx" });
        for (const template of bundle.templates) {
            const destination = join(target, template.path);
            mkdirSync(dirname(destination), { recursive: true });
            writeFileSync(destination, template.bytes, { flag: "wx" });
        }
        const publication = {
            schemaVersion: 1,
            bundleVersion: bundle.bundleVersion,
            templateRefs: bundle.templates.map(template => ({
                id: template.id,
                version: template.version,
                sha256: template.sha256,
                kind: template.kind,
                locale: template.locale,
                path: template.path,
            })),
            manifestSha256: bundle.manifestSha256,
        };
        writeFileSync(join(target, "bundle-manifest.json"), canonicalize(publication) + "\n", { flag: "wx" });
    } catch (error) {
        throw new ContractError("InvalidInput", `prompt bundle publication failed: ${errorMessage(error)}`);
    }
    return freezeJson({ directory: target, manifestSha256: bundle.manifestSha256 });
}

/** runtime-context 模板必须恰好声明 v2 的 runtime_context_json 槽位。 */
export function isV2RuntimeContextTemplate(template: PromptTemplateRecord): boolean {
    return template.variables.length === 1 &&
        template.variables[0].name === runtimeContextVariable &&
        template.variables[0].schemaId === runtimeContextSchemaId &&
        template.variables[0].required &&
        template.variables[0].missing === "reject";
}

/** 恰好一个 role：有模式映射时只用其绑定的变体，否则用该 role 的基础模板。 */
export function selectRoleTemplate(bundle: PromptTemplateBundle, selection: { role: PromptRole; workMode?: string }): PromptTemplateRecord {
    const binding = selection.workMode === undefined
        ? undefined : bundle.modeBindings.find(candidate => candidate.requiredMode === selection.workMode);
    if (binding !== undefined) {
        if (binding.promptRole !== selection.role) invalid(`work mode ${selection.workMode} binds prompt role ${binding.promptRole}, not ${selection.role}`);
        const template = bundle.templates.find(candidate => candidate.id === binding.templateId);
        if (template === undefined || template.kind !== "role") invalid(`mode binding ${selection.workMode} references a missing role template`);
        return template;
    }
    const baseId = `chipdeck.roles.${selection.role}`;
    const template = bundle.templates.find(candidate => candidate.id === baseId);
    if (template === undefined || template.kind !== "role" || template.promptRole !== selection.role || template.workMode !== undefined) {
        invalid(`bundle has no unique base role template for ${selection.role}`);
    }
    return template;
}

export function selectRuntimeContextTemplate(bundle: PromptTemplateBundle): PromptTemplateRecord | undefined {
    const templates = bundle.templates.filter(candidate => candidate.kind === "runtime-context");
    if (templates.length > 1) invalid("bundle declares more than one runtime-context template");
    return templates[0];
}

/** domain 为零或一个：仅当调用方显式点名时选择，不默认加载全部领域。 */
export function selectDomainTemplate(bundle: PromptTemplateBundle, templateId?: string): PromptTemplateRecord | undefined {
    if (templateId === undefined) return undefined;
    const template = bundle.templates.find(candidate => candidate.id === templateId);
    if (template === undefined || template.kind !== "domain") invalid(`domain template ${templateId} is not part of the bundle`);
    return template;
}
