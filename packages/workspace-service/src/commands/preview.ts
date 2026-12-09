// F11 冻结预览、语义摘要、一次性批准与幂等提交账本适配。
// intentDigest 冻结语义（不含批准/调用 ID/来源/显示名/客户端时间）；requestDigest 再绑定冻结授权；
// 账本接口只做小适配，生产环境委托共享 OperationJournal，绝不建立第二套日志。

import { randomUUID } from "node:crypto";
import { ContractError, validateContract } from "../../../contracts/src/index.ts";
import type {
    CommandDefinition, CommandPreview, CommandResult, ImmutableReference, JsonValue, OperationReceipt, Sha256, Uuid,
} from "../../../contracts/src/index.ts";
import { sha256Hex } from "./registry.ts";
import type { CommandSchemaInfo } from "./registry.ts";

export interface InvocationIntentInput {
    definition: CommandDefinition;
    definitionDigest: Sha256;
    schema: CommandSchemaInfo;
    action: string | null;
    parameters: Record<string, JsonValue>;
    workspaceId: Uuid;
    projectId?: Uuid;
    targetId?: Uuid;
    sessionId?: Uuid;
}

function sortedReferences(resources: readonly ImmutableReference[]): ImmutableReference[] {
    return [...resources].sort((left, right) => {
        const leftKey = `${left.id}@${left.version}@${left.digest}`;
        const rightKey = `${right.id}@${right.version}@${right.digest}`;
        return leftKey.localeCompare(rightKey);
    });
}

/** 语义意图：命令/版本/定义摘要/输入 schema/动作/有效参数/上下文身份与资源。 */
export function computeInvocationIntentDigest(input: InvocationIntentInput): Sha256 {
    return sha256Hex({
        commandId: input.definition.id,
        commandVersion: input.definition.version,
        definitionDigest: input.definitionDigest,
        inputSchema: { schemaId: input.schema.schemaId, digest: input.schema.digest },
        action: input.action,
        parameters: input.parameters,
        workspaceId: input.workspaceId,
        projectId: input.projectId ?? null,
        targetId: input.targetId ?? null,
        sessionId: input.sessionId ?? null,
    });
}

export interface PreviewIntentInput extends InvocationIntentInput {
    resources?: readonly ImmutableReference[];
    preparedInputRef?: CommandPreview["preparedInputRef"];
    domainPlanRef?: CommandPreview["domainPlanRef"];
}

export function computePreviewIntentDigest(input: PreviewIntentInput): Sha256 {
    return sha256Hex({
        invocationIntentDigest: computeInvocationIntentDigest(input),
        resources: sortedReferences(input.resources ?? []),
        preparedInputRef: input.preparedInputRef === undefined ? null : {
            schemaId: input.preparedInputRef.schemaId,
            artifactId: input.preparedInputRef.artifactId,
            digest: input.preparedInputRef.digest,
        },
        domainPlanRef: input.domainPlanRef === undefined ? null : {
            kind: input.domainPlanRef.kind,
            id: input.domainPlanRef.id,
            digest: input.domainPlanRef.digest,
            action: input.domainPlanRef.action,
            contextBindingDigest: input.domainPlanRef.contextBindingDigest,
        },
    });
}

export interface BuildPreviewInput extends PreviewIntentInput {
    permissionEpoch: number;
    authorizationRequirements: readonly string[];
    expiresAt?: string;
    previewId?: Uuid;
}

/** 预览摘要不包含 previewId 或客户端时间；同一冻结语义重复预览得到相同 digest。 */
export function buildCommandPreview(input: BuildPreviewInput): CommandPreview {
    const intentDigest = computePreviewIntentDigest(input);
    const body = {
        intentDigest,
        definitionDigest: input.definitionDigest,
        effectiveParameters: input.parameters,
        resources: sortedReferences(input.resources ?? []),
        permissionEpoch: input.permissionEpoch,
        authorizationRequirements: [...input.authorizationRequirements],
        ...(input.expiresAt === undefined ? {} : { expiresAt: input.expiresAt }),
        ...(input.preparedInputRef === undefined ? {} : {
            preparedInputRef: {
                schemaId: input.preparedInputRef.schemaId,
                artifactId: input.preparedInputRef.artifactId,
                digest: input.preparedInputRef.digest,
            },
        }),
        ...(input.domainPlanRef === undefined ? {} : {
            domainPlanRef: {
                kind: input.domainPlanRef.kind,
                id: input.domainPlanRef.id,
                digest: input.domainPlanRef.digest,
                action: input.domainPlanRef.action,
                contextBindingDigest: input.domainPlanRef.contextBindingDigest,
            },
        }),
    };
    const preview: CommandPreview = {
        previewId: input.previewId ?? randomUUID(),
        ...body,
        digest: sha256Hex(body),
    };
    return validateContract("CommandPreview", preview);
}

/** requestDigest 绑定冻结的 intentDigest 与冻结授权（批准 ID、权限代际、范围摘要）。 */
export function computeRequestDigest(preview: CommandPreview, approvalId: Uuid | undefined): Sha256 {
    return sha256Hex({
        intentDigest: preview.intentDigest,
        authorizationBinding: {
            approvalId: approvalId ?? null,
            permissionEpoch: preview.permissionEpoch,
            scopeDigest: sha256Hex(preview.authorizationRequirements),
        },
    });
}

export const COMMAND_INPUT_SCHEMA_VERSION = 1;

/** 已封存的受控输入文件：只携带 typed 请求本体与摘要，不携带可解析路径或 URL。 */
export interface PreparedCommandInput {
    schemaId: string;
    artifactId: Uuid;
    digest: Sha256;
    requestType: string;
    request: JsonValue;
}

export interface CommandInputEnvelope {
    schemaVersion: number;
    requestType: string;
    request: JsonValue;
}

export function computePreparedInputDigest(requestType: string, request: JsonValue): Sha256 {
    return sha256Hex({ schemaVersion: COMMAND_INPUT_SCHEMA_VERSION, requestType, request });
}

export function prepareCommandInput(input: {
    schemaId: string;
    requestType: string;
    request: JsonValue;
    artifactId?: Uuid;
}): PreparedCommandInput {
    return {
        schemaId: input.schemaId,
        artifactId: input.artifactId ?? randomUUID(),
        digest: computePreparedInputDigest(input.requestType, input.request),
        requestType: input.requestType,
        request: input.request,
    };
}

/** 复核输入文件封存摘要；不一致直接拒绝，不尝试解释部分内容。 */
export function verifyPreparedCommandInput(input: PreparedCommandInput): CommandInputEnvelope {
    if (computePreparedInputDigest(input.requestType, input.request) !== input.digest) {
        throw new ContractError("InvalidInput", "输入文件摘要与封存内容不一致；拒绝使用部分内容");
    }
    return { schemaVersion: COMMAND_INPUT_SCHEMA_VERSION, requestType: input.requestType, request: input.request };
}

/** 已冻结的域计划引用；执行时只接受同一份计划 id/digest。 */
export interface ResolvedDomainPlan {
    kind: NonNullable<CommandPreview["domainPlanRef"]>["kind"];
    id: Uuid;
    digest: Sha256;
    action: string;
    contextBindingDigest: Sha256;
    value: JsonValue;
}

export function domainPlanRefOf(plan: ResolvedDomainPlan): NonNullable<CommandPreview["domainPlanRef"]> {
    return {
        kind: plan.kind,
        id: plan.id,
        digest: plan.digest,
        action: plan.action,
        contextBindingDigest: plan.contextBindingDigest,
    };
}

/** 幂等提交的冻结记录：只保存渲染回执所需字段，不复制领域日志。 */
export interface FrozenCommandSubmission {
    operationId: Uuid;
    commandId: string;
    commandVersion: string;
    previewId: Uuid;
    previewDigest: Sha256;
    intentDigest: Sha256;
    requestDigest: Sha256;
    receipt: OperationReceipt<CommandResult>;
}

/** 小接口适配共享 OperationJournal；禁止在此实现第二套权威日志。 */
export interface CommandSubmissionJournal {
    find(operationId: Uuid): FrozenCommandSubmission | undefined;
    record(submission: FrozenCommandSubmission): void;
}

export class FixtureCommandSubmissionJournal implements CommandSubmissionJournal {
    readonly #entries = new Map<Uuid, FrozenCommandSubmission>();

    find(operationId: Uuid): FrozenCommandSubmission | undefined {
        return this.#entries.get(operationId);
    }

    record(submission: FrozenCommandSubmission): void {
        if (this.#entries.has(submission.operationId)) {
            throw new ContractError("OperationConflict", "操作 ID 已经记录冻结提交；相同操作 ID 只能有一个语义");
        }
        this.#entries.set(submission.operationId, submission);
    }

    get size(): number {
        return this.#entries.size;
    }
}

export function createFixtureCommandJournal(): FixtureCommandSubmissionJournal {
    return new FixtureCommandSubmissionJournal();
}

export interface FixtureApproval {
    approvalId: Uuid;
    requestDigest?: Sha256;
}

/** 批准只消费一次；重复消费或与冻结提交绑定不符都返回 PermissionDenied。 */
export interface CommandApprovalLedger {
    consume(approvalId: Uuid, requestDigest: Sha256): void;
}

interface ApprovalState {
    expectedDigest?: Sha256;
    consumed: boolean;
}

export class FixtureApprovalLedger implements CommandApprovalLedger {
    readonly #entries = new Map<Uuid, ApprovalState>();

    constructor(approvals: readonly FixtureApproval[] = []) {
        for (const approval of approvals) this.allow(approval.approvalId, approval.requestDigest);
    }

    allow(approvalId: Uuid, expectedDigest?: Sha256): void {
        this.#entries.set(approvalId, {
            ...(expectedDigest === undefined ? {} : { expectedDigest }),
            consumed: false,
        });
    }

    consume(approvalId: Uuid, requestDigest: Sha256): void {
        const entry = this.#entries.get(approvalId);
        if (entry === undefined) throw new ContractError("PermissionDenied", "批准不存在或不可见");
        if (entry.consumed) throw new ContractError("PermissionDenied", "批准已被消费；每个批准只能使用一次");
        if (entry.expectedDigest !== undefined && entry.expectedDigest !== requestDigest) {
            throw new ContractError("PermissionDenied", "批准与冻结提交的 requestDigest 绑定不一致");
        }
        entry.consumed = true;
    }
}

export function createFixtureApprovalLedger(approvals: readonly FixtureApproval[] = []): FixtureApprovalLedger {
    return new FixtureApprovalLedger(approvals);
}
