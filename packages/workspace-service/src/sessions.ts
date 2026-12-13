import { randomUUID } from "node:crypto";
import { ContractError, validateContract } from "../../contracts/src/index.ts";
import type {
    ImmutableReference, OperationReceipt, SessionListResult, SessionSnapshot, SessionState, SubmissionAssociation, Uuid,
} from "../../contracts/src/index.ts";
import { SessionEventStore } from "./events.ts";
import type {
    SessionAttributes, SessionEventInput, SessionHistoryAccess, SessionHistoryPage, SessionHistoryQuery,
} from "./events.ts";

export interface PromptStartInput {
    sessionId: Uuid;
    attemptId: Uuid;
    operationId: Uuid;
    prompt: string;
    /** 本次 prompt 冻结的输入准入代际；缺省 0，真实 SessionService 总会提供。 */
    admissionEpoch?: number;
    /** 准入时冻结的模式绑定；运行中每个工具/模型请求重核，stale 立即停止旧轮。 */
    modeBindingRef?: ImmutableReference;
    modeRevision?: number;
    emit: (event: SessionEventInput) => void;
}

export interface PromptCancelInput {
    sessionId: Uuid;
    attemptId: Uuid;
    operationId: Uuid;
}

export interface PromptRuntime {
    start(input: PromptStartInput): Promise<OperationReceipt>;
    cancel(input: PromptCancelInput): Promise<OperationReceipt | undefined>;
}

export interface PromptAdmission {
    sessionId: Uuid;
    operationId: Uuid;
    prompt: string;
    submission: SubmissionAssociation;
    /** 提交方冻结的模式绑定；两者同时出现时，准入前必须与当前模式状态一致。 */
    modeBindingRef?: ImmutableReference;
    modeRevision?: number;
}

/** 当前会话模式投影；由模式服务提供，SessionService 只做准入比较，不复制模式状态。 */
export interface SessionModeBinding {
    readonly revision: number;
    readonly bindingRef: ImmutableReference | null;
}

export type SessionModeResolver = (sessionId: Uuid) => SessionModeBinding;

/**
 * Compare one frozen mode binding with the current projection. The caller may be prompt
 * admission or a mid-turn tool/model gate; both must reject a changed binding identically.
 */
export function requireCurrentMode(
    mode: SessionModeResolver | undefined,
    sessionId: Uuid,
    reference: ImmutableReference,
    revision: number,
): void {
    if (mode === undefined) {
        throw new ContractError("ModeUnavailable", "no current mode projection is attached to this session service");
    }
    const frozen = validateContract("ImmutableReference", structuredClone(reference));
    const current = mode(sessionId);
    if (current === null || typeof current !== "object" ||
        !Number.isSafeInteger(current.revision) || current.revision < 0) {
        throw new ContractError("ModeUnavailable", "the current mode projection is malformed");
    }
    if (current.revision !== revision || current.bindingRef === null ||
        current.bindingRef.id !== frozen.id || current.bindingRef.version !== frozen.version ||
        current.bindingRef.digest !== frozen.digest) {
        throw new ContractError("ModeBindingStale", "the submitted mode binding is not the current session mode");
    }
}

/** 根准入 fence：关闭后不可撤销，shutdown 编排在第一个 await 前同步关闭它。 */
export interface AdmissionFence {
    readonly closed: boolean;
}

function terminal(state: OperationReceipt["state"]): boolean {
    return state === "succeeded" || state === "failed" || state === "cancelled";
}

/** 会话服务：单在途 prompt 准入、输入代际、权威终态与断管后同一操作回执。 */
export class SessionService {
    readonly #store: SessionEventStore;
    readonly #runtime: PromptRuntime;
    readonly #fence: AdmissionFence | undefined;
    readonly #mode: SessionModeResolver | undefined;
    readonly #active = new Map<Uuid, { operationId: Uuid; attemptId: Uuid }>();
    readonly #cancels = new Map<Uuid, Promise<OperationReceipt | undefined>>();

    constructor(store: SessionEventStore, runtime: PromptRuntime, fence?: AdmissionFence, mode?: SessionModeResolver) {
        this.#store = store;
        this.#runtime = runtime;
        this.#fence = fence;
        if (mode !== undefined && typeof mode !== "function") throw new ContractError("InvalidContract");
        this.#mode = mode;
    }

    open(sessionId: Uuid, attributes?: SessionAttributes): SessionSnapshot {
        if (!this.#store.hasSession(sessionId)) {
            // 只读重放已有会话继续可用；关闭中的根不再创建新会话/输入。
            if (this.#fence?.closed) throw new ContractError("ResourceBusy");
            this.#store.createSession(sessionId, attributes);
            this.#store.append(sessionId, [{ kind: "ready", payload: { revision: 1, phase: "idle" } }]);
        }
        return this.snapshot(sessionId);
    }

    /**
     * Attach to a durable session without starting a runtime. Creation is explicit so a
     * mistyped session id cannot silently become a new empty session.
     */
    attach(sessionId: Uuid, create: boolean, attributes?: SessionAttributes): { created: boolean; snapshot: SessionSnapshot } {
        const existed = this.#store.hasSession(sessionId);
        if (!existed && !create) throw new ContractError("InvalidInput", "session does not exist; pass create=true to create it");
        return { created: !existed, snapshot: this.open(sessionId, attributes) };
    }

    /** 历史列表为只读投影：不恢复任务、不连接模型/设备，归档不清理工程与证据。 */
    listSessions(access: SessionHistoryAccess, query: SessionHistoryQuery = {}): SessionHistoryPage {
        if (access === undefined || access === null) throw new ContractError("OwnerIdentityMismatch");
        return this.#store.listHistory(query, access);
    }

    renameSession(sessionId: Uuid, operationId: Uuid, expectedRevision: number, title: string): OperationReceipt {
        this.#requireAdmission(operationId);
        return this.#store.renameSession(sessionId, { operationId, expectedRevision, title });
    }

    setSessionArchived(sessionId: Uuid, operationId: Uuid, expectedRevision: number, archived: boolean): OperationReceipt {
        this.#requireAdmission(operationId);
        return this.#store.setSessionArchived(sessionId, { operationId, expectedRevision, archived });
    }

    /** 提交方声明模式绑定时，必须在准入前与当前模式投影逐项一致；未声明则保留历史/非模式入口。 */
    #requireCurrentMode(sessionId: Uuid, admission: PromptAdmission): void {
        const reference = admission.modeBindingRef;
        const revision = admission.modeRevision;
        if (reference === undefined && revision === undefined) return;
        if (reference === undefined || revision === undefined ||
            !Number.isSafeInteger(revision) || revision < 0) {
            throw new ContractError("InvalidContract", "mode admission requires both a binding reference and a non-negative revision");
        }
        requireCurrentMode(this.#mode, sessionId, reference, revision);
    }

    /** 关闭的根不再接受新操作；已提交的同 OperationId 仍只读重放原回执。 */
    #requireAdmission(operationId: Uuid): void {
        if (this.#fence?.closed && this.#store.receipt(operationId) === undefined)
            throw new ContractError("ResourceBusy");
    }

    snapshot(sessionId: Uuid, pageSize?: number): SessionSnapshot {
        // 只读查询不得凭空建会话；未知 ID 是无效输入，不是存储损坏。
        if (!this.#store.hasSession(sessionId))
            throw new ContractError("InvalidInput", "session does not exist");
        return this.#store.serve(sessionId, pageSize);
    }

    /** Read-only enumeration of stored sessions; never creates one. */
    list(): SessionListResult {
        return { sessions: this.#store.sessions() };
    }

    /** 存在性/阶段探测：不走分页快照，避免每次查询写入分页 artifact。 */
    state(sessionId: Uuid): SessionState {
        if (!this.#store.hasSession(sessionId))
            throw new ContractError("InvalidInput", "session does not exist");
        const snapshot = this.#store.inspect(sessionId);
        return { sessionId: snapshot.sessionId, revision: snapshot.revision, phase: snapshot.phase };
    }

    page(ref: Uuid, digest: string) {
        return this.#store.page(ref, digest);
    }

    /** 忙碌只拒绝新提交，不清空草稿、不追加事件、不启动运行时。 */
    async submit(admission: PromptAdmission): Promise<{ receipt: OperationReceipt; resumed: boolean }> {
        const { sessionId, operationId, submission } = admission;
        if (submission.sessionId !== sessionId || submission.operationId !== operationId) throw new ContractError("InvalidContract");
        const existing = this.#store.submission(operationId);
        if (existing !== undefined) {
            if (existing.sessionId !== sessionId || existing.contentDigest !== submission.submittedContentDigest) throw new ContractError("OperationConflict");
            const receipt = this.#store.receipt(operationId) as OperationReceipt | undefined;
            if (!receipt) throw new ContractError("ResultUnknown");
            return { receipt, resumed: true };
        }
        if (this.#store.receipt(operationId)) throw new ContractError("OperationConflict");
        this.#requireCurrentMode(sessionId, admission);
        // 根准入关闭后只允许原操作只读回放，任何新 prompt/start 一律拒绝（在第一个 await 前同步判定）。
        if (this.#fence?.closed) throw new ContractError("ResourceBusy");
        const state = this.#store.inspect(sessionId);
        if (this.#active.has(sessionId) || !state.inputAccepting || state.currentOperations.items.length > 0 ||
            (state.phase !== "idle" && state.phase !== "starting")) {
            throw new ContractError("ResourceBusy");
        }

        const attemptId = randomUUID();
        this.#store.append(sessionId, [
            { kind: "state", attemptId, payload: { revision: state.revision + 1, phase: "running" } },
            { kind: "accepted", attemptId, operationId, payload: { receipt: { operationId, state: "accepted" }, submission } },
            { kind: "input-invalidated", payload: { revision: state.revision + 2, admissionEpoch: state.admissionEpoch + 1 } },
        ], { inputAccepting: false });

        this.#active.set(sessionId, { operationId, attemptId });
        let receipt: OperationReceipt;
        try {
            receipt = await this.#runtime.start({
                sessionId, attemptId, operationId, prompt: admission.prompt,
                admissionEpoch: state.admissionEpoch + 1,
                ...(admission.modeBindingRef === undefined ? {} : { modeBindingRef: structuredClone(admission.modeBindingRef) }),
                ...(admission.modeRevision === undefined ? {} : { modeRevision: admission.modeRevision }),
                emit: event => { this.#store.append(sessionId, [event]); },
            });
        } catch {
            if (this.#active.get(sessionId)?.operationId === operationId) {
                this.#active.delete(sessionId);
                this.#markInterrupted(sessionId, attemptId);
            }
            throw new ContractError("ProviderInterrupted");
        }
        // Cancel may have settled this operation while start was still pending.
        if (this.#active.get(sessionId)?.operationId !== operationId) {
            const settled = this.#store.receipt(operationId) as OperationReceipt | undefined;
            if (!settled) throw new ContractError("ResultUnknown");
            return { receipt: settled, resumed: false };
        }
        try {
            validateContract("OperationReceipt", receipt);
            if (receipt.operationId !== operationId) throw new ContractError("OperationConflict");
        } catch (error) {
            this.#active.delete(sessionId);
            this.#markInterrupted(sessionId, attemptId);
            throw error;
        }
        this.#active.delete(sessionId);
        if (!terminal(receipt.state)) {
            this.#markInterrupted(sessionId, attemptId);
            return { receipt, resumed: false };
        }
        this.#settle(sessionId, attemptId, receipt);
        return { receipt: this.#store.receipt(operationId) as OperationReceipt, resumed: false };
    }

    /** 取消走独立控制；同一会话的并发取消共用一次运行时请求，未获权威终态时保留 cancelling，不假报 cancelled。 */
    async cancel(sessionId: Uuid, operationId: Uuid): Promise<OperationReceipt | undefined> {
        if (this.#store.submission(operationId)?.sessionId !== sessionId) throw new ContractError("OperationConflict");
        const active = this.#active.get(sessionId);
        if (!active || active.operationId !== operationId) {
            const receipt = this.#store.receipt(operationId) as OperationReceipt | undefined;
            if (receipt && terminal(receipt.state)) return receipt;
            throw new ContractError("OperationConflict");
        }
        const inflight = this.#cancels.get(sessionId);
        if (inflight) return inflight;
        const promise = this.#cancelActive(sessionId, operationId, active);
        this.#cancels.set(sessionId, promise);
        try {
            return await promise;
        } finally {
            if (this.#cancels.get(sessionId) === promise) this.#cancels.delete(sessionId);
        }
    }

    async #cancelActive(sessionId: Uuid, operationId: Uuid,
        active: { operationId: Uuid; attemptId: Uuid }): Promise<OperationReceipt | undefined> {
        const state = this.#store.inspect(sessionId);
        this.#store.append(sessionId, [
            { kind: "state", attemptId: active.attemptId, payload: { revision: state.revision + 1, phase: "cancelling" } },
            { kind: "input-invalidated", payload: { revision: state.revision + 2, admissionEpoch: state.admissionEpoch + 1 } },
        ], { inputAccepting: false });
        const receipt = await this.#runtime.cancel({ sessionId, attemptId: active.attemptId, operationId });
        if (!receipt) return undefined;
        validateContract("OperationReceipt", receipt);
        if (receipt.operationId !== operationId || !terminal(receipt.state)) throw new ContractError("OperationConflict");
        if (this.#active.get(sessionId)?.operationId !== operationId) {
            return this.#store.receipt(operationId) as OperationReceipt;
        }
        this.#active.delete(sessionId);
        this.#settle(sessionId, active.attemptId, receipt);
        return this.#store.receipt(operationId) as OperationReceipt;
    }

    /** Host/运行时中断后只标记权威未知态并冻结输入，不重放、不自动结算。 */
    interrupt(sessionId: Uuid): void {
        const state = this.#store.inspect(sessionId);
        const attemptId = state.attemptId;
        this.#store.append(sessionId, [
            { kind: "state", ...(attemptId === undefined ? {} : { attemptId }), payload: { revision: state.revision + 1, phase: "interrupted" } },
            { kind: "input-invalidated", payload: { revision: state.revision + 2, admissionEpoch: state.admissionEpoch + 1 } },
        ], { inputAccepting: false });
        this.#active.delete(sessionId);
    }

    #settle(sessionId: Uuid, attemptId: Uuid, receipt: OperationReceipt): void {
        const state = this.#store.inspect(sessionId);
        this.#store.append(sessionId, [
            { kind: "settled", attemptId, operationId: receipt.operationId, payload: { receipt } },
            { kind: "state", attemptId, payload: { revision: state.revision + 1, phase: "idle" } },
            { kind: "input-invalidated", payload: { revision: state.revision + 2, admissionEpoch: state.admissionEpoch + 1 } },
        // 迟到终态只保留第一份权威回执；根 fence 关闭时仍不得重新开放输入。
        ], { inputAccepting: !this.#fence?.closed });
    }

    #markInterrupted(sessionId: Uuid, attemptId: Uuid): void {
        const state = this.#store.inspect(sessionId);
        this.#store.append(sessionId, [
            { kind: "state", attemptId, payload: { revision: state.revision + 1, phase: "interrupted" } },
            { kind: "input-invalidated", payload: { revision: state.revision + 2, admissionEpoch: state.admissionEpoch + 1 } },
        ], { inputAccepting: false });
    }
}
