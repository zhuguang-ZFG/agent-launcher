// F09 SessionService → Pi 运行时适配：SessionService 分配父 attempt/operation 身份，
// Pi 只消费该身份派生模型/工具子操作；父 settled 回执只作为返回值，由 SessionService 唯一持久化。

import { ContractError } from "../../contracts/src/index.ts";
import type { OperationReceipt, Uuid } from "../../contracts/src/index.ts";
import type { PromptRuntime } from "../../workspace-service/src/sessions.ts";
import type { WorkbenchAgentSession } from "./pi-session.ts";

interface ActiveTurn {
    sessionId: Uuid;
    attemptId: Uuid;
    operationId: Uuid;
    receipt?: OperationReceipt;
}

export function createWorkbenchPromptRuntime(session: WorkbenchAgentSession): PromptRuntime {
    let active: ActiveTurn | undefined;

    return {
        async start(input) {
            if (input.sessionId !== session.sessionId) {
                throw new ContractError("OperationConflict", "the prompt belongs to another session");
            }
            if (active !== undefined) {
                throw new ContractError("OperationConflict", "a prompt is already in flight");
            }
            const turn: ActiveTurn = {
                sessionId: input.sessionId,
                attemptId: input.attemptId,
                operationId: input.operationId,
            };
            active = turn;
            const unsubscribe = session.subscribe(event => {
                if (!("attemptId" in event) || event.attemptId !== turn.attemptId) return;
                if (event.kind === "settled") {
                    // SessionService 的 #settle 是父回执的唯一持久化点；适配器只缓存给调用方。
                    turn.receipt = event.payload.receipt;
                    return;
                }
                input.emit(event);
            });
            try {
                await session.prompt(input.prompt, {
                    attemptId: turn.attemptId,
                    operationId: turn.operationId,
                    ...(input.admissionEpoch === undefined ? {} : { admissionEpoch: input.admissionEpoch }),
                    ...(input.modeBindingRef === undefined ? {} : { modeBindingRef: input.modeBindingRef }),
                    ...(input.modeRevision === undefined ? {} : { modeRevision: input.modeRevision }),
                });
            } catch (error) {
                if (turn.receipt !== undefined) return turn.receipt;
                throw error;
            } finally {
                unsubscribe();
                if (active === turn) active = undefined;
            }
            if (turn.receipt === undefined) {
                throw new ContractError("ResultUnknown", "the prompt did not produce a terminal receipt");
            }
            return turn.receipt;
        },

        async cancel(input) {
            const turn = active;
            if (turn === undefined || turn.sessionId !== input.sessionId ||
                turn.attemptId !== input.attemptId || turn.operationId !== input.operationId) {
                return undefined;
            }
            await session.cancel();
            return turn.receipt;
        },
    };
}
