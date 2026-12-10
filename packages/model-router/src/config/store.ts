// 模型配置仓库：不可变 provider/参数记录 + 带 previousRef 的配置 revision。
// 本模块只负责草稿/校验/查询；发布、回滚、角色绑定需要能力证据与 F10 单写者，尚未实现。
// 持久化沿 workspace-service/storage 的原子写（临时文件 + fsync + rename）与校验和包装。

import { createHash, randomUUID } from "node:crypto";
import {
    closeSync, existsSync, fsyncSync, mkdirSync, openSync, readFileSync, renameSync, unlinkSync, writeSync,
} from "node:fs";
import { join, dirname } from "node:path";
import { canonicalize, ContractError } from "../../../contracts/src/json.ts";
import type { ImmutableReference, Uuid } from "../../../contracts/src/operations.ts";
import type {
    ModelConfigurationDraftRequest, ModelConfigurationPage, ModelConfigurationRevision, ModelConfigurationValidation,
    ModelParameterProfile, ModelParameterProfileDraft, ModelProviderConfiguration,
    ModelProviderDraft,
} from "../../../contracts/src/models.ts";
import { configurationDigest, executionSubject, validateDraftRequest } from "./schema.ts";

export interface ModelConfigurationStoreOptions {
    readonly directory: string;
    readonly now?: () => string;
    readonly idFactory?: () => string;
}

interface ProviderRecord {
    readonly content: ModelProviderDraft;
    readonly createdAt: string;
    readonly digest: string;
    readonly id: Uuid;
    readonly revision: number;
}

interface ParameterRecord {
    readonly content: ModelParameterProfileDraft;
    readonly createdAt: string;
    readonly digest: string;
    readonly id: Uuid;
    readonly revision: number;
}

interface ConfigurationRecord {
    readonly id: Uuid;
    readonly revisions: ModelConfigurationRevision[];
}

interface State {
    readonly schemaVersion: 1;
    readonly providers: ProviderRecord[];
    readonly parameters: ParameterRecord[];
    readonly configurations: ConfigurationRecord[];
}

function digest(value: unknown): string {
    return createHash("sha256").update(canonicalize(value), "utf8").digest("hex");
}

function clone<T>(value: T): T {
    return structuredClone(value);
}

function emptyState(): State {
    return { schemaVersion: 1, providers: [], parameters: [], configurations: [] };
}

function issuesText(validation: ModelConfigurationValidation): string {
    return validation.issues.map(entry => `${entry.path}: ${entry.message}`).join("; ");
}

export class ModelConfigurationStore {
    readonly #statePath: string;
    readonly #now: () => string;
    readonly #idFactory: () => string;
    #state: State;

    constructor(options: ModelConfigurationStoreOptions) {
        if (typeof options.directory !== "string" || options.directory.length === 0) {
            throw new ContractError("InvalidInput", "Model configuration store requires a directory");
        }
        this.#statePath = join(options.directory, "model-configuration.json");
        this.#now = options.now ?? (() => new Date().toISOString());
        this.#idFactory = options.idFactory ?? randomUUID;
        this.#state = this.#load();
    }

    #load(): State {
        if (!existsSync(this.#statePath)) return emptyState();
        let document: unknown;
        try {
            document = JSON.parse(readFileSync(this.#statePath, "utf8"));
        } catch {
            throw new ContractError("StateCorrupt", `Unreadable model configuration state: ${this.#statePath}`);
        }
        const wrapper = document as { checksum?: unknown; payload?: unknown } | null;
        if (wrapper === null || typeof wrapper !== "object" || typeof wrapper.checksum !== "string" ||
            wrapper.payload === null || typeof wrapper.payload !== "object") {
            throw new ContractError("StateCorrupt", `Missing model configuration checksum: ${this.#statePath}`);
        }
        if (digest(wrapper.payload) !== wrapper.checksum) {
            throw new ContractError("StateCorrupt", `Model configuration checksum mismatch: ${this.#statePath}`);
        }
        const payload = wrapper.payload as State;
        if (payload.schemaVersion !== 1 || !Array.isArray(payload.providers) || !Array.isArray(payload.parameters) ||
            !Array.isArray(payload.configurations)) {
            throw new ContractError("StateCorrupt", `Unsupported model configuration state: ${this.#statePath}`);
        }
        return payload;
    }

    #persist(): void {
        const payload: State = {
            schemaVersion: 1,
            providers: [...this.#state.providers].sort((left, right) => left.id.localeCompare(right.id) || left.revision - right.revision),
            parameters: [...this.#state.parameters].sort((left, right) => left.id.localeCompare(right.id) || left.revision - right.revision),
            configurations: [...this.#state.configurations].sort((left, right) => left.id.localeCompare(right.id)),
        };
        const content = canonicalize({ checksum: digest(payload), payload });
        mkdirSync(dirname(this.#statePath), { recursive: true, mode: 0o700 });
        const temporary = `${this.#statePath}.tmp-${randomUUID()}`;
        let fd: number | undefined;
        try {
            fd = openSync(temporary, "wx", 0o600);
            const bytes = Buffer.from(content, "utf8");
            let offset = 0;
            while (offset < bytes.length) {
                const written = writeSync(fd, bytes, offset, bytes.length - offset);
                if (written <= 0) throw new Error("short model configuration write");
                offset += written;
            }
            fsyncSync(fd);
            closeSync(fd);
            fd = undefined;
            renameSync(temporary, this.#statePath);
            this.#state = payload;
        } catch {
            if (fd !== undefined) {
                try { closeSync(fd); } catch { /* the temporary file is discarded below */ }
            }
            try { unlinkSync(temporary); } catch { /* no partial state may mask the original failure */ }
            throw new ContractError("StorageWriteFailed", `Cannot persist model configuration: ${this.#statePath}`);
        }
    }

    #resolveProvider(reference: ImmutableReference): ProviderRecord {
        const record = this.#state.providers.find(candidate =>
            candidate.id === reference.id && candidate.revision === Number(reference.version) && candidate.digest === reference.digest);
        if (!record) throw new ContractError("ModelSourceBindingMismatch", `Unknown provider reference ${reference.id}@${reference.version}`);
        return record;
    }

    #resolveParameters(reference: ImmutableReference): ParameterRecord {
        const record = this.#state.parameters.find(candidate =>
            candidate.id === reference.id && candidate.revision === Number(reference.version) && candidate.digest === reference.digest);
        if (!record) throw new ContractError("ModelSourceBindingMismatch", `Unknown parameter profile ${reference.id}@${reference.version}`);
        return record;
    }

    #materializeProvider(draft: ModelProviderDraft | ImmutableReference): { record: ProviderRecord; created: boolean } {
        if ("protocol" in draft) {
            const record: ProviderRecord = {
                id: this.#idFactory(), revision: 1, digest: digest(draft), createdAt: this.#now(), content: clone(draft),
            };
            return { record, created: true };
        }
        return { record: this.#resolveProvider(draft), created: false };
    }

    #materializeParameters(draft: ModelParameterProfileDraft | ImmutableReference): { record: ParameterRecord; created: boolean } {
        if ("schemaRef" in draft) {
            const record: ParameterRecord = {
                id: this.#idFactory(), revision: 1, digest: digest(draft), createdAt: this.#now(), content: clone(draft),
            };
            return { record, created: true };
        }
        return { record: this.#resolveParameters(draft), created: false };
    }

    validate(request: ModelConfigurationDraftRequest): ModelConfigurationValidation {
        const validation = validateDraftRequest(request);
        const issues = [...validation.issues];
        let provider: ModelProviderDraft | undefined;
        let parameters: ModelParameterProfileDraft | undefined;
        if (issues.length === 0) {
            if ("protocol" in request.provider) provider = request.provider;
            else {
                try { provider = this.#resolveProvider(request.provider).content; }
                catch { issues.push({ path: "provider", message: "引用不存在或摘要不匹配" }); }
            }
            if ("schemaRef" in request.parameters) parameters = request.parameters;
            else {
                try { parameters = this.#resolveParameters(request.parameters).content; }
                catch { issues.push({ path: "parameters", message: "引用不存在或摘要不匹配" }); }
            }
        }
        if (issues.length > 0) return { ok: false, issues };
        const subject = executionSubject(provider!, request.model, parameters!);
        return validation.executionSubject === undefined
            ? { ok: true, issues: [], executionSubject: subject }
            : validation;
    }

    saveDraft(request: ModelConfigurationDraftRequest): ModelConfigurationRevision {
        const validation = this.validate(request);
        if (!validation.ok) throw new ContractError("InvalidInput", `Invalid model configuration draft: ${issuesText(validation)}`);

        const existing = request.configurationId === undefined
            ? undefined
            : this.#state.configurations.find(candidate => candidate.id === request.configurationId);
        if (request.configurationId !== undefined && !existing) {
            throw new ContractError("InvalidInput", `Unknown model configuration ${request.configurationId}`);
        }
        const latest = existing?.revisions.at(-1);
        const currentRevision = latest?.revision ?? 0;
        if (request.expectedRevision !== currentRevision) {
            throw new ContractError("PreviewStale", `Expected revision ${request.expectedRevision}, current ${currentRevision}`);
        }

        const provider = this.#materializeProvider(request.provider);
        const parameters = this.#materializeParameters(request.parameters);
        const id = existing?.id ?? this.#idFactory();
        const revision = currentRevision + 1;
        const providerRef: ImmutableReference = {
            id: provider.record.id, version: String(provider.record.revision), digest: provider.record.digest,
        };
        const parametersRef: ImmutableReference = {
            id: parameters.record.id, version: String(parameters.record.revision), digest: parameters.record.digest,
        };
        const base = {
            id, revision, status: "draft" as const,
            ...(latest === undefined ? {} : {
                previousRef: { id: latest.id, version: String(latest.revision), digest: latest.digest },
            }),
            providerRef, model: clone(request.model), parametersRef, createdAt: this.#now(),
        };
        const record: ModelConfigurationRevision = {
            ...base,
            executionSubject: executionSubject(provider.record.content, request.model, parameters.record.content),
            digest: configurationDigest(base),
        };

        if (provider.created) this.#state.providers.push(provider.record);
        if (parameters.created) this.#state.parameters.push(parameters.record);
        if (existing) existing.revisions.push(record);
        else this.#state.configurations.push({ id, revisions: [record] });
        this.#persist();
        return clone(record);
    }

    list(options: { readonly limit?: number; readonly cursor?: string } = {}): ModelConfigurationPage {
        const limit = options.limit ?? 50;
        if (!Number.isInteger(limit) || limit < 1 || limit > 200) {
            throw new ContractError("InvalidInput", `limit 需要 1..200，实际 ${limit}`);
        }
        const latest = this.#state.configurations
            .map(configuration => configuration.revisions.at(-1)!)
            .sort((left, right) => left.id.localeCompare(right.id));
        const start = options.cursor === undefined ? 0 : latest.findIndex(entry => entry.id > options.cursor!);
        const page = latest.slice(start === -1 ? latest.length : start, (start === -1 ? latest.length : start) + limit);
        const nextCursor = (start === -1 ? latest.length : start) + limit < latest.length ? page.at(-1)?.id : undefined;
        return nextCursor === undefined ? { items: clone(page) } : { items: clone(page), nextCursor };
    }

    inspect(id: Uuid, revision?: number): ModelConfigurationRevision {
        const configuration = this.#state.configurations.find(candidate => candidate.id === id);
        if (!configuration) throw new ContractError("InvalidInput", `Unknown model configuration ${id}`);
        if (revision === undefined) return clone(configuration.revisions.at(-1)!);
        const match = configuration.revisions.find(candidate => candidate.revision === revision);
        if (!match) throw new ContractError("InvalidInput", `Unknown revision ${id}@${revision}`);
        return clone(match);
    }

    inspectProvider(reference: ImmutableReference): ModelProviderConfiguration {
        const record = this.#resolveProvider(reference);
        return { ...clone(record.content), id: record.id, revision: record.revision, digest: record.digest, createdAt: record.createdAt };
    }

    inspectParameters(reference: ImmutableReference): ModelParameterProfile {
        const record = this.#resolveParameters(reference);
        return { ...clone(record.content), id: record.id, revision: record.revision, digest: record.digest, createdAt: record.createdAt };
    }
}
