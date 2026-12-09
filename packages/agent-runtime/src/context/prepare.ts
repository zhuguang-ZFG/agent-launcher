// F08 上下文组装：prepare 不发网络、不消费批准；正文只封存到内容库，快照只带引用与摘要。
// 失败时保留调用方草稿（无副作用地拒绝）；child 快照继承来源与血缘，撤权无法剥离则拒绝续用。

import { ContractError, validateContract } from "../../../contracts/src/index.ts";
import type { ContentRef, ContextSnapshot, Sha256, Uuid } from "../../../contracts/src/index.ts";
import { requireImageSupport, validateAttachment } from "../../../workspace-service/src/content/attachments.ts";
import type { SniffedContent, ValidatedAttachment } from "../../../workspace-service/src/content/attachments.ts";
import { ContentStore } from "../../../workspace-service/src/content/store.ts";
import {
    buildMessageManifest, capabilityDigest, childMessageManifestDigest, childPromptSnapshotDigest, digestValue,
    estimateContentTokens, estimateTextTokens, manifestDigest, normalizeCapability, promptSnapshotDigest,
    toolSchemaDigest, validateMessages,
} from "./manifest.ts";
import type { ContextMessage, ModelCapability, NormalizedCapability, ToolSchemaRef } from "./manifest.ts";

const textMimeType = "text/plain";
const defaultReservedOutput = 2048;
const defaultSafetyMargin = 512;
const maxSummaryLength = 262144;

export interface ContextPrepareInput {
    /** 调用方分配的新快照身份；重放同一身份必须得到同一快照。 */
    snapshotId: Uuid;
    sessionId: Uuid;
    sessionRevision: number;
    parentContextId?: Uuid;
    piCheckpointRef: Uuid;
    modelCapability: ModelCapability;
    messages: ContextMessage[];
    egressDecisionId: Uuid;
    toolSchemas?: ToolSchemaRef[];
    reservedOutput?: number;
    safetyMargin?: number;
}

interface ChildChangeBase {
    snapshotId: Uuid;
    piCheckpointRef: Uuid;
    egressDecisionId?: Uuid;
}

export type ChildContextChange =
    | (ChildChangeBase & { kind: "tool-result"; toolCallId: string; resultRef: ContentRef })
    | (ChildChangeBase & { kind: "compaction"; summaryText: string; methodVersion: string })
    | (ChildChangeBase & {
        kind: "revocation";
        revokedSourceIds?: Uuid[];
        revokedDigests?: Sha256[];
        /** 仍在续接的工具回合所依赖的引用；撤权命中它们时禁止剥离。 */
        loadBearingRefs?: ContentRef[];
    });

interface BudgetReserves {
    reservedOutput: number;
    safetyMargin: number;
}

function uuidOf(value: unknown, label: string): Uuid {
    try {
        return validateContract("Uuid", value);
    } catch {
        throw new ContractError("InvalidInput", `${label} must be a UUID`);
    }
}

function sha256Of(value: unknown, label: string): Sha256 {
    try {
        return validateContract("Sha256", value);
    } catch {
        throw new ContractError("InvalidInput", `${label} must be a SHA-256 digest`);
    }
}

function reserves(reservedOutput: number | undefined, safetyMargin: number | undefined): BudgetReserves {
    const reserved = reservedOutput ?? defaultReservedOutput;
    const margin = safetyMargin ?? defaultSafetyMargin;
    for (const value of [reserved, margin]) {
        if (!Number.isSafeInteger(value) || value < 0) throw new ContractError("InvalidInput", "token reserves must be non-negative integers");
    }
    return { reservedOutput: reserved, safetyMargin: margin };
}

function requireBudget(inputEstimate: number, budget: BudgetReserves, capability: NormalizedCapability): ContextSnapshot["tokenBudget"] {
    const limit = capability.contextLimit ?? capability.conservativeInputLimit!;
    const label = capability.contextLimit === undefined ? "the conservative input limit" : "the model context limit";
    if (inputEstimate + budget.reservedOutput + budget.safetyMargin > limit) {
        throw new ContractError("ContextTooLarge",
            `input estimate ${inputEstimate} + reserved output ${budget.reservedOutput} + safety margin ${budget.safetyMargin} ` +
            `exceeds ${label} ${limit}; remove optional sources or compact the context first.`);
    }
    return {
        inputEstimate,
        exact: false,
        reservedOutput: budget.reservedOutput,
        safetyMargin: budget.safetyMargin,
        ...(capability.contextLimit === undefined ? {} : { contextLimit: capability.contextLimit }),
    };
}

function childBudget(parent: ContextSnapshot["tokenBudget"], inputEstimate: number): ContextSnapshot["tokenBudget"] {
    if (parent.contextLimit !== undefined && inputEstimate + parent.reservedOutput + parent.safetyMargin > parent.contextLimit) {
        throw new ContractError("ContextTooLarge",
            `input estimate ${inputEstimate} + reserved output ${parent.reservedOutput} + safety margin ${parent.safetyMargin} ` +
            `exceeds the model context limit ${parent.contextLimit}; compact the context first.`);
    }
    return {
        inputEstimate,
        exact: parent.exact,
        reservedOutput: parent.reservedOutput,
        safetyMargin: parent.safetyMargin,
        ...(parent.contextLimit === undefined ? {} : { contextLimit: parent.contextLimit }),
    };
}

function attachmentTokens(media: SniffedContent, byteLength: number): number {
    return estimateContentTokens({
        mimeType: media.mimeType,
        byteLength,
        ...(media.width === undefined || media.height === undefined ? {} : { width: media.width, height: media.height }),
    });
}

interface ChildAssembly {
    snapshotId: Uuid;
    piCheckpointRef: Uuid;
    egressDecisionId: Uuid;
    sourceRefs: ContentRef[];
    messageManifestDigest: Sha256;
    tokenBudget: ContextSnapshot["tokenBudget"];
    compaction?: ContextSnapshot["compaction"];
}

export class ContextService {
    readonly #store: ContentStore;

    constructor(store: ContentStore) {
        this.#store = store;
    }

    /** 组装并封存快照：先完成全部校验与预算预检，再封存正文，失败不销毁草稿。 */
    prepare(input: ContextPrepareInput): ContextSnapshot;
    /**
     * 生产路径：先封存正文并得出 messageManifestDigest，再把它交给外发授权换取 decisionId。
     * 授权在本地封存之后、任何网络发送之前发生；拒绝时不会返回可发送快照。
     */
    prepare(input: Omit<ContextPrepareInput, "egressDecisionId">,
        authorize: (manifestDigest: Sha256) => Uuid): ContextSnapshot;
    prepare(
        input: ContextPrepareInput | Omit<ContextPrepareInput, "egressDecisionId">,
        authorize?: (manifestDigest: Sha256) => Uuid,
    ): ContextSnapshot {
        if (input === null || typeof input !== "object") throw new ContractError("InvalidInput", "prepare input is required");
        if (authorize !== undefined && typeof authorize !== "function") {
            throw new ContractError("InvalidInput", "egress authorization must be a function");
        }
        const snapshotId = uuidOf(input.snapshotId, "snapshotId");
        const sessionId = uuidOf(input.sessionId, "sessionId");
        if (!Number.isSafeInteger(input.sessionRevision) || input.sessionRevision < 0) {
            throw new ContractError("InvalidInput", "sessionRevision must be a non-negative integer");
        }
        const piCheckpointRef = uuidOf(input.piCheckpointRef, "piCheckpointRef");
        const parentContextId = input.parentContextId === undefined ? undefined : uuidOf(input.parentContextId, "parentContextId");
        if (parentContextId === snapshotId) throw new ContractError("InvalidInput", "snapshot cannot be its own parent");
        const capability = normalizeCapability(input.modelCapability);
        const schemaDigest = toolSchemaDigest(capability.supportsTools, input.toolSchemas);
        const budget = reserves(input.reservedOutput, input.safetyMargin);
        validateMessages(input.messages);

        const usesTools = input.messages.some(message =>
            (message.toolCallIds !== undefined && message.toolCallIds.length > 0) || message.toolResultForId !== undefined);
        if (usesTools && !capability.supportsTools) {
            throw new ContractError("CapabilityUnsupported",
                "the selected model does not support tool calls; tool history cannot be rewritten as plain text.");
        }

        const attachments = new Map<string, ValidatedAttachment>();
        let inputEstimate = 0;
        for (const message of input.messages) {
            if (message.text !== undefined && message.text.length > 0) inputEstimate += estimateTextTokens(message.text);
            for (const ref of message.attachmentRefs ?? []) {
                const validated = validateAttachment(this.#store, ref);
                requireImageSupport(capability, validated.media);
                attachments.set(`${ref.artifactId}:${ref.digest}`, validated);
                inputEstimate += attachmentTokens(validated.media, ref.byteLength);
            }
        }
        const tokenBudget = requireBudget(inputEstimate, budget, capability);

        const encoder = new TextEncoder();
        const textDigests: Array<{ digest: Sha256; byteLength: number } | undefined> = [];
        const sourceRefs: ContentRef[] = [];
        const seenSources = new Set<Uuid>();
        const pushSource = (ref: ContentRef) => {
            if (seenSources.has(ref.artifactId)) return;
            seenSources.add(ref.artifactId);
            sourceRefs.push(structuredClone(ref));
        };
        for (const message of input.messages) {
            if (message.text !== undefined && message.text.length > 0) {
                const sealed = this.#store.put(encoder.encode(message.text), {
                    mimeType: textMimeType,
                    sourceId: sessionId,
                    sourceRevision: String(input.sessionRevision),
                });
                textDigests.push({ digest: sealed.digest, byteLength: sealed.byteLength });
                pushSource(sealed);
            } else {
                textDigests.push(undefined);
            }
            for (const ref of message.attachmentRefs ?? []) pushSource(ref);
        }

        const messageManifestDigest = manifestDigest(buildMessageManifest(input.messages, textDigests));
        const egressDecisionId = authorize === undefined
            ? uuidOf((input as ContextPrepareInput).egressDecisionId, "egressDecisionId")
            : uuidOf(authorize(messageManifestDigest), "egressDecisionId");
        const modelCapabilityDigest = capabilityDigest(capability);
        const promptDigest = promptSnapshotDigest({
            messageManifestDigest, toolSchemaDigest: schemaDigest, modelCapabilityDigest,
        });
        const fields: Omit<ContextSnapshot, "digest"> = {
            id: snapshotId,
            ...(parentContextId === undefined ? {} : { parentContextId }),
            sessionId,
            sessionRevision: input.sessionRevision,
            piCheckpointRef,
            modelCapabilityDigest,
            promptSnapshotDigest: promptDigest,
            messageManifestDigest,
            toolSchemaDigest: schemaDigest,
            sourceRefs,
            tokenBudget,
            egressDecisionId,
        };
        const snapshot: ContextSnapshot = { ...fields, digest: digestValue(fields) };
        validateContract("ContextSnapshot", snapshot);
        return structuredClone(snapshot);
    }

    /** 工具结果/压缩/撤权都产生新 child 快照；失败不修改父快照，父上下文继续有效。 */
    createChildSnapshot(parentSnapshot: ContextSnapshot, change: ChildContextChange): ContextSnapshot {
        validateContract("ContextSnapshot", parentSnapshot);
        if (change === null || typeof change !== "object") throw new ContractError("InvalidInput", "child change is required");
        const snapshotId = uuidOf(change.snapshotId, "snapshotId");
        const piCheckpointRef = uuidOf(change.piCheckpointRef, "piCheckpointRef");
        if (snapshotId === parentSnapshot.id) throw new ContractError("InvalidInput", "child snapshot needs a new id");
        const egressDecisionId = change.egressDecisionId === undefined
            ? parentSnapshot.egressDecisionId : uuidOf(change.egressDecisionId, "egressDecisionId");
        switch (change.kind) {
            case "tool-result":
                return this.#toolResultChild(parentSnapshot, change, snapshotId, piCheckpointRef, egressDecisionId);
            case "compaction":
                return this.#compactionChild(parentSnapshot, change, snapshotId, piCheckpointRef, egressDecisionId);
            case "revocation":
                return this.#revocationChild(parentSnapshot, change, snapshotId, piCheckpointRef, egressDecisionId);
            default:
                throw new ContractError("InvalidInput", "unknown child change kind");
        }
    }

    #toolResultChild(
        parent: ContextSnapshot,
        change: { toolCallId: string; resultRef: ContentRef },
        snapshotId: Uuid, piCheckpointRef: Uuid, egressDecisionId: Uuid,
    ): ContextSnapshot {
        if (typeof change.toolCallId !== "string" || change.toolCallId.length < 1 || change.toolCallId.length > 128) {
            throw new ContractError("InvalidInput", "toolCallId must be a bounded identifier");
        }
        this.#store.get(change.resultRef);
        const sources = parent.sourceRefs.map(ref => structuredClone(ref));
        const existing = sources.find(ref => ref.artifactId === change.resultRef.artifactId);
        if (existing === undefined) {
            sources.push(structuredClone(change.resultRef));
        } else if (existing.digest !== change.resultRef.digest || existing.byteLength !== change.resultRef.byteLength ||
            existing.mimeType !== change.resultRef.mimeType) {
            throw new ContractError("InvalidInput", "tool result reuses an artifact identity with different content");
        }
        const messageManifestDigest = childMessageManifestDigest(parent.messageManifestDigest, {
            kind: "tool-result", toolCallId: change.toolCallId,
            artifactId: change.resultRef.artifactId, digest: change.resultRef.digest,
        });
        const estimate = parent.tokenBudget.inputEstimate + estimateContentTokens({
            mimeType: change.resultRef.mimeType,
            byteLength: change.resultRef.byteLength,
        });
        return this.#assembleChild(parent, {
            snapshotId, piCheckpointRef, egressDecisionId, sourceRefs: sources,
            messageManifestDigest, tokenBudget: childBudget(parent.tokenBudget, estimate),
        });
    }

    #compactionChild(
        parent: ContextSnapshot,
        change: { summaryText: string; methodVersion: string },
        snapshotId: Uuid, piCheckpointRef: Uuid, egressDecisionId: Uuid,
    ): ContextSnapshot {
        if (typeof change.summaryText !== "string" || change.summaryText.length < 1 || change.summaryText.length > maxSummaryLength) {
            throw new ContractError("InvalidInput", "compaction summary must be a bounded non-empty text");
        }
        if (typeof change.methodVersion !== "string" || change.methodVersion.length < 1 || change.methodVersion.length > 128) {
            throw new ContractError("InvalidInput", "compaction methodVersion must be a bounded identifier");
        }
        const summary = this.#store.put(new TextEncoder().encode(change.summaryText), {
            mimeType: textMimeType,
            sourceId: parent.sessionId,
            sourceRevision: String(parent.sessionRevision),
        });
        const sources = parent.sourceRefs.map(ref => structuredClone(ref));
        sources.push(summary);
        const messageManifestDigest = childMessageManifestDigest(parent.messageManifestDigest, {
            kind: "compaction", summaryDigest: summary.digest, methodVersion: change.methodVersion,
        });
        return this.#assembleChild(parent, {
            snapshotId, piCheckpointRef, egressDecisionId, sourceRefs: sources,
            messageManifestDigest,
            tokenBudget: childBudget(parent.tokenBudget, estimateTextTokens(change.summaryText)),
            compaction: { parentContextId: parent.id, summaryDigest: summary.digest, methodVersion: change.methodVersion },
        });
    }

    #revocationChild(
        parent: ContextSnapshot,
        change: { revokedSourceIds?: Uuid[]; revokedDigests?: Sha256[]; loadBearingRefs?: ContentRef[] },
        snapshotId: Uuid, piCheckpointRef: Uuid, egressDecisionId: Uuid,
    ): ContextSnapshot {
        const sourceIds = (change.revokedSourceIds ?? []).map(id => uuidOf(id, "revokedSourceIds"));
        const digests = (change.revokedDigests ?? []).map(digest => sha256Of(digest, "revokedDigests"));
        if (sourceIds.length === 0 && digests.length === 0) {
            throw new ContractError("InvalidInput", "revocation requires revoked source ids or digests");
        }
        const loadBearing = (change.loadBearingRefs ?? []).map(ref => {
            try {
                return validateContract("ContentRef", structuredClone(ref));
            } catch {
                throw new ContractError("InvalidInput", "load-bearing reference is malformed");
            }
        });
        const revoked = (ref: ContentRef) => sourceIds.includes(ref.sourceId) || digests.includes(ref.digest);
        for (const ref of parent.sourceRefs) {
            if (!revoked(ref)) continue;
            if (loadBearing.some(entry => entry.artifactId === ref.artifactId || entry.digest === ref.digest)) {
                throw new ContractError("PermissionDenied",
                    "a revoked source is required by a tool pair that is still being continued; " +
                    "start a clean session (or branch) without that source instead of sending it again.");
            }
        }
        const remaining = parent.sourceRefs.filter(ref => !revoked(ref)).map(ref => structuredClone(ref));
        const removedDigests = parent.sourceRefs.filter(revoked).map(ref => ref.digest).sort();
        const messageManifestDigest = childMessageManifestDigest(parent.messageManifestDigest, {
            kind: "revocation", removedDigests,
        });
        return this.#assembleChild(parent, {
            snapshotId, piCheckpointRef, egressDecisionId, sourceRefs: remaining,
            messageManifestDigest, tokenBudget: childBudget(parent.tokenBudget, parent.tokenBudget.inputEstimate),
        });
    }

    #assembleChild(parent: ContextSnapshot, parts: ChildAssembly): ContextSnapshot {
        const fields: Omit<ContextSnapshot, "digest"> = {
            id: parts.snapshotId,
            parentContextId: parent.id,
            sessionId: parent.sessionId,
            sessionRevision: parent.sessionRevision,
            piCheckpointRef: parts.piCheckpointRef,
            modelCapabilityDigest: parent.modelCapabilityDigest,
            promptSnapshotDigest: childPromptSnapshotDigest(parent, parts.messageManifestDigest),
            messageManifestDigest: parts.messageManifestDigest,
            toolSchemaDigest: parent.toolSchemaDigest,
            sourceRefs: parts.sourceRefs,
            ...(parts.compaction === undefined ? {} : { compaction: parts.compaction }),
            tokenBudget: parts.tokenBudget,
            egressDecisionId: parts.egressDecisionId,
        };
        const snapshot: ContextSnapshot = { ...fields, digest: digestValue(fields) };
        validateContract("ContextSnapshot", snapshot);
        return structuredClone(snapshot);
    }
}
