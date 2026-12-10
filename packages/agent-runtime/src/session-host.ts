// F09 产品级会话宿主：为一个 Workbench 会话装配唯一的事件库、SessionService 与 PromptRuntime。
// 宿主持有生命周期（open/prompt/cancel/snapshot/close），终态仍由 SessionService 唯一持久化。

import type {
    ImmutableReference, OperationReceipt, SessionSnapshot, SubmissionAssociation, Uuid,
} from "../../contracts/src/index.ts";
import { SessionEventStore } from "../../workspace-service/src/events.ts";
import type { SessionAttributes } from "../../workspace-service/src/events.ts";
import { SessionService, requireCurrentMode } from "../../workspace-service/src/sessions.ts";
import type { AdmissionFence, SessionModeResolver } from "../../workspace-service/src/sessions.ts";
import type { WorkbenchAgentSession } from "./pi-session.ts";
import { createWorkbenchPromptRuntime } from "./prompt-runtime.ts";

export interface WorkbenchSessionHostOptions {
    store: SessionEventStore;
    session: WorkbenchAgentSession;
    /** 可选根准入 fence：关闭后宿主只允许原操作只读回放。 */
    fence?: AdmissionFence;
    /** 可选当前模式投影；提交带模式绑定时用它拒绝 stale 绑定。 */
    mode?: SessionModeResolver;
}

export interface WorkbenchSessionPrompt {
    operationId: Uuid;
    prompt: string;
    submission: SubmissionAssociation;
    modeBindingRef?: ImmutableReference;
    modeRevision?: number;
}

/** 单会话宿主：不在宿主层复制会话状态，所有投影都取自 SessionEventStore。 */
export class WorkbenchSessionHost {
    readonly #store: SessionEventStore;
    readonly #session: WorkbenchAgentSession;
    readonly #service: SessionService;
    #closed = false;

    constructor(options: WorkbenchSessionHostOptions) {
        this.#store = options.store;
        this.#session = options.session;
        this.#service = new SessionService(
            options.store,
            createWorkbenchPromptRuntime(options.session),
            options.fence,
            options.mode,
        );
        if (options.mode !== undefined) {
            const mode = options.mode;
            options.session.setModeGuard?.(binding => requireCurrentMode(
                mode, options.session.sessionId, binding.bindingRef, binding.revision,
            ));
        }
    }

    get sessionId(): Uuid {
        return this.#session.sessionId;
    }

    /** 首次创建会话并写入 ready；已有会话只读返回快照，不重复追加事件。 */
    open(attributes?: SessionAttributes): SessionSnapshot {
        return this.#service.open(this.sessionId, attributes);
    }

    /** 单在途准入由 SessionService 判定；忙碌只拒绝新提交，不启动运行时。 */
    prompt(input: WorkbenchSessionPrompt): Promise<{ receipt: OperationReceipt; resumed: boolean }> {
        return this.#service.submit({
            sessionId: this.sessionId,
            operationId: input.operationId,
            prompt: input.prompt,
            submission: input.submission,
            ...(input.modeBindingRef === undefined ? {} : { modeBindingRef: input.modeBindingRef }),
            ...(input.modeRevision === undefined ? {} : { modeRevision: input.modeRevision }),
        });
    }

    /** 取消走独立控制：未获运行时权威终态时保留 cancelling，绝不假报 cancelled。 */
    cancel(operationId: Uuid): Promise<OperationReceipt | undefined> {
        return this.#service.cancel(this.sessionId, operationId);
    }

    snapshot(pageSize?: number): SessionSnapshot {
        return this.#service.snapshot(this.sessionId, pageSize);
    }

    /** 幂等关闭：会话只 dispose 一次、事件库只 close 一次，且不补写任何终态。 */
    close(): void {
        if (this.#closed) return;
        this.#closed = true;
        try {
            this.#session.dispose();
        } finally {
            this.#store.close();
        }
    }
}
