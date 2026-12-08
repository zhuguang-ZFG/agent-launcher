// F07 运行时事件→SessionEvent 映射：只分配业务身份（操作/消息/批准/诊断 ID），
// 不分配 sequence/stream/eventId/timestamp 等信封字段；编号与去重仍由 SessionEventStore.append 负责。
// 生产端规则：拒绝已退场 attempt 的事件、工具事件只接受 model 来源、模型子操作与父 prompt
// 身份不得复用、approval.operationId 必须等于事件 operationId。

import { createHash, randomUUID } from "node:crypto";
import { ContractError, validateContract } from "../../contracts/src/index.ts";
import type {
    ApprovalSummary, ImmutableReference, OperationReceipt, Phase, ToolEventSource, Uuid,
} from "../../contracts/src/index.ts";
import type { SessionEventInput } from "./events.ts";

const maxTextLength = 262144;
const maxDetailLength = 512;

export interface RuntimeEventContext {
    sessionId: Uuid;
    /** 当前权威 attempt；其他 attempt 的事件在映射时即被拒绝（OperationConflict）。 */
    attemptId: Uuid;
    /** 本次 attempt 的根 prompt 操作；模型子操作与工具操作都不得复用它。 */
    parentPromptOperationId: Uuid;
}

interface RuntimeAttemptedEvent {
    /** 产生事件的 attempt；必须与上下文中的当前 attempt 一致。 */
    attemptId: Uuid;
}

interface RuntimeModelEventFields {
    /** 模型子操作身份；缺省时按父 prompt + requestOrdinal 确定性推导。 */
    operationId?: Uuid;
    /** 父 prompt 内从 1 递增的模型请求序号，默认 1；同一次生成的 text/candidate/terminal/usage 共享同一子操作。 */
    requestOrdinal?: number;
}

export interface RuntimeTextEvent extends RuntimeAttemptedEvent, RuntimeModelEventFields {
    type: "text";
    text: string;
    /** 消息身份；缺省时分配新的 UUID。 */
    messageId?: Uuid;
}

export interface RuntimeToolCandidateEvent extends RuntimeAttemptedEvent, RuntimeModelEventFields {
    type: "candidate";
    candidateArtifactRef: ImmutableReference;
}

export interface RuntimeModelTerminalEvent extends RuntimeAttemptedEvent, RuntimeModelEventFields {
    type: "model-terminal";
    completionRef: ImmutableReference;
}

export interface RuntimeModelUsageEvent extends RuntimeAttemptedEvent, RuntimeModelEventFields {
    type: "model-usage";
    usageEvidenceRef: ImmutableReference;
}

interface RuntimeToolEventFields extends RuntimeAttemptedEvent {
    /** 工具操作身份，由 ToolBroker 分配；不得等于模型子操作或父 prompt。 */
    operationId: Uuid;
    source: ToolEventSource;
    toolCallId: string;
}

export interface RuntimeToolStartEvent extends RuntimeToolEventFields {
    type: "tool-start";
    status: string;
}

export interface RuntimeToolUpdateEvent extends RuntimeToolEventFields {
    type: "tool-update";
    status: string;
}

export interface RuntimeToolResultEvent extends RuntimeToolEventFields {
    type: "tool-result";
    receipt: OperationReceipt;
}

export interface RuntimeApprovalEvent extends RuntimeAttemptedEvent {
    type: "approval";
    approval: ApprovalSummary;
    /** 可选的显式操作身份；提供时必须等于 approval.operationId。 */
    operationId?: Uuid;
}

export interface RuntimeErrorEvent extends RuntimeAttemptedEvent {
    type: "error";
    operationId: Uuid;
    code: string;
    message?: string;
    retryable?: boolean;
    /** 诊断身份；缺省时分配新的 UUID。 */
    diagnosticId?: Uuid;
}

export interface RuntimeSettledEvent extends RuntimeAttemptedEvent {
    type: "settled";
    /** 权威终态回执；必须是 succeeded/failed/cancelled。 */
    receipt: OperationReceipt;
}

export interface RuntimeStateEvent extends RuntimeAttemptedEvent {
    type: "state";
    /** 会话 revision 由调用方协调域推进，映射器不自行编号。 */
    revision: number;
    phase: Phase;
}

export type RuntimeEvent =
    | RuntimeTextEvent
    | RuntimeToolCandidateEvent
    | RuntimeModelTerminalEvent
    | RuntimeModelUsageEvent
    | RuntimeToolStartEvent
    | RuntimeToolUpdateEvent
    | RuntimeToolResultEvent
    | RuntimeApprovalEvent
    | RuntimeErrorEvent
    | RuntimeSettledEvent
    | RuntimeStateEvent;

export interface RuntimeEventInput extends RuntimeEventContext {
    event: RuntimeEvent;
}

function invalid(): never {
    throw new ContractError("InvalidContract");
}

function bounded(value: unknown, min: number, max: number): string {
    if (typeof value !== "string") invalid();
    let length = 0;
    for (const _ of value) length++;
    if (length < min || length > max) invalid();
    return value;
}

function terminal(state: OperationReceipt["state"]): boolean {
    return state === "succeeded" || state === "failed" || state === "cancelled";
}

/**
 * 按父 prompt 与 requestOrdinal 确定性推导模型子操作身份（UUIDv5 形式）。
 * 同一次模型生成的 text/candidate/model-terminal/model-usage 必须共享该身份，
 * 因此推导只用序号、不按事件 kind 区分；identity 与父 prompt 天然不同。
 */
export function deriveModelChildOperationId(parentPromptOperationId: Uuid, requestOrdinal: number): Uuid {
    validateContract("Uuid", parentPromptOperationId);
    if (!Number.isSafeInteger(requestOrdinal) || requestOrdinal < 1) invalid();
    const bytes = createHash("sha256")
        .update(`embit:model-child:${parentPromptOperationId}:${requestOrdinal}`, "utf8").digest();
    bytes[6] = (bytes[6] & 0x0f) | 0x50;
    bytes[8] = (bytes[8] & 0x3f) | 0x80;
    const hex = bytes.subarray(0, 16).toString("hex");
    return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20, 32)}`;
}

function modelChildOperationId(context: RuntimeEventContext, event: RuntimeModelEventFields): Uuid {
    const requestOrdinal = event.requestOrdinal ?? 1;
    if (!Number.isSafeInteger(requestOrdinal) || requestOrdinal < 1) invalid();
    const operationId = event.operationId ?? deriveModelChildOperationId(context.parentPromptOperationId, requestOrdinal);
    validateContract("Uuid", operationId);
    if (operationId === context.parentPromptOperationId) invalid();
    return operationId;
}

interface ModelToolSource {
    kind: "model";
    sourceModelOperationId: Uuid;
    parentPromptOperationId: Uuid;
}

/** 新工具事件只接受 model 来源；冻结 schema 里的 agent-runtime 分支仅供解析历史记录。 */
function modelToolSource(context: RuntimeEventContext, source: ToolEventSource | null | undefined): ModelToolSource {
    if (!source || source.kind !== "model") invalid();
    validateContract("Uuid", source.sourceModelOperationId);
    validateContract("Uuid", source.parentPromptOperationId);
    if (source.parentPromptOperationId !== context.parentPromptOperationId) invalid();
    return source;
}

function toolOperationId(source: ModelToolSource, operationId: Uuid): Uuid {
    validateContract("Uuid", operationId);
    if (new Set([source.sourceModelOperationId, source.parentPromptOperationId, operationId]).size !== 3) invalid();
    return operationId;
}

export function mapRuntimeEvent(input: RuntimeEventInput): SessionEventInput {
    if (!input || typeof input !== "object" || !input.event || typeof input.event !== "object") invalid();
    const { sessionId, attemptId, parentPromptOperationId } = input;
    validateContract("Uuid", sessionId);
    validateContract("Uuid", attemptId);
    validateContract("Uuid", parentPromptOperationId);
    const context: RuntimeEventContext = { sessionId, attemptId, parentPromptOperationId };
    const event = input.event;
    validateContract("Uuid", event.attemptId);
    if (event.attemptId !== context.attemptId) throw new ContractError("OperationConflict");
    switch (event.type) {
        case "text":
            return {
                kind: "text", attemptId: context.attemptId, operationId: modelChildOperationId(context, event),
                payload: {
                    parentPromptOperationId: context.parentPromptOperationId,
                    messageId: event.messageId ?? randomUUID(),
                    text: bounded(event.text, 0, maxTextLength),
                },
            };
        case "candidate":
            return {
                kind: "tool-candidate", attemptId: context.attemptId, operationId: modelChildOperationId(context, event),
                payload: {
                    parentPromptOperationId: context.parentPromptOperationId,
                    candidateArtifactRef: validateContract("ImmutableReference", event.candidateArtifactRef),
                },
            };
        case "model-terminal":
            return {
                kind: "model-terminal", attemptId: context.attemptId, operationId: modelChildOperationId(context, event),
                payload: {
                    parentPromptOperationId: context.parentPromptOperationId,
                    completionRef: validateContract("ImmutableReference", event.completionRef),
                },
            };
        case "model-usage":
            return {
                kind: "model-usage", attemptId: context.attemptId, operationId: modelChildOperationId(context, event),
                payload: {
                    parentPromptOperationId: context.parentPromptOperationId,
                    usageEvidenceRef: validateContract("ImmutableReference", event.usageEvidenceRef),
                },
            };
        case "tool-start":
        case "tool-update": {
            const source = modelToolSource(context, event.source);
            return {
                kind: event.type, attemptId: context.attemptId, operationId: toolOperationId(source, event.operationId),
                payload: {
                    source,
                    toolCallId: bounded(event.toolCallId, 1, maxDetailLength),
                    status: bounded(event.status, 1, maxDetailLength),
                },
            };
        }
        case "tool-result": {
            const source = modelToolSource(context, event.source);
            const operationId = toolOperationId(source, event.operationId);
            const receipt = validateContract("OperationReceipt", event.receipt);
            if (receipt.operationId !== operationId) invalid();
            return {
                kind: "tool-result", attemptId: context.attemptId, operationId,
                payload: { source, toolCallId: bounded(event.toolCallId, 1, maxDetailLength), receipt },
            };
        }
        case "approval": {
            const approval = validateContract("ApprovalSummary", event.approval);
            if (event.operationId !== undefined) {
                validateContract("Uuid", event.operationId);
                if (event.operationId !== approval.operationId) throw new ContractError("OperationConflict");
            }
            return { kind: "approval", attemptId: context.attemptId, operationId: approval.operationId, payload: { approval } };
        }
        case "error": {
            validateContract("Uuid", event.operationId);
            if (typeof event.code !== "string" || event.code.length < 1) invalid();
            const error = {
                code: event.code,
                message: event.message ?? event.code,
                retryable: event.retryable ?? false,
                diagnosticId: event.diagnosticId ?? randomUUID(),
            };
            const receipt = validateContract("OperationReceipt",
                { operationId: event.operationId, state: "failed", error });
            return {
                kind: "error", attemptId: context.attemptId, operationId: event.operationId,
                payload: { code: error.code, diagnosticId: error.diagnosticId, receipt },
            };
        }
        case "settled": {
            const receipt = validateContract("OperationReceipt", event.receipt);
            if (!terminal(receipt.state)) invalid();
            return { kind: "settled", attemptId: context.attemptId, operationId: receipt.operationId, payload: { receipt } };
        }
        case "state": {
            if (!Number.isSafeInteger(event.revision) || event.revision < 0) invalid();
            validateContract("Phase", event.phase);
            return { kind: "state", attemptId: context.attemptId, payload: { revision: event.revision, phase: event.phase } };
        }
        default:
            return invalid();
    }
}
