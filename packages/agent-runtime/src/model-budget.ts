// F08 预算发送边界：每个真实模型请求按自己的子 OperationId 先原子预留，再按权威终态结算。
// 预留失败即零发送；取消和未知 usage 保留未结预留，不把不确定性当成免费。

import { ContractError } from "../../contracts/src/index.ts";
import type { ModelRequestLink, Uuid } from "../../contracts/src/index.ts";
import type { BudgetUsage, ModelRequestReservation } from "../../workspace-service/src/budgets/ledger.ts";
import { estimateTextTokens } from "./context/manifest.ts";

export interface ModelBudgetLedger {
    reserve(input: ModelRequestReservation): unknown;
    settle(operationId: Uuid, usage: BudgetUsage): unknown;
    cancel(operationId: Uuid): unknown;
}

export interface ModelBudgetGateOptions {
    ledger: ModelBudgetLedger;
    /** 发送前为输出预留的 token 数；默认与 F08 上下文预检一致。 */
    reservedOutput?: number;
    safetyMargin?: number;
    /** 从实际发送上下文估算输入 token；默认对序列化上下文做保守字符估算。 */
    estimate?: (context: unknown) => number;
}

export interface ModelRequestTokenBudget {
    inputEstimate: number;
    reservedOutput: number;
    safetyMargin: number;
}

export interface ModelBudgetGate {
    /** reserved 省略时按序列化上下文估算；传入快照预算时以快照为准。 */
    reserve(link: ModelRequestLink, context: unknown, reserved?: ModelRequestTokenBudget): void;
    settle(operationId: Uuid, usage: BudgetUsage): void;
    cancel(operationId: Uuid): void;
}

const defaultReservedOutput = 2048;
const defaultSafetyMargin = 512;

function tokenReserve(value: number, label: string): number {
    if (!Number.isSafeInteger(value) || value < 0) {
        throw new ContractError("InvalidInput", `${label} must be a non-negative integer`);
    }
    return value;
}

function estimateContextTokens(context: unknown): number {
    let text: string | undefined;
    try {
        text = JSON.stringify(context);
    } catch {
        throw new ContractError("InvalidInput", "model context cannot be measured for budget admission");
    }
    if (typeof text !== "string") {
        throw new ContractError("InvalidInput", "model context cannot be measured for budget admission");
    }
    return estimateTextTokens(text);
}

/** 把共享 BudgetLedger 暴露成模型发送边界只需要的三个动作。 */
export function createModelBudgetGate(options: ModelBudgetGateOptions): ModelBudgetGate {
    if (options === null || typeof options !== "object" || Array.isArray(options) ||
        options.ledger === null || typeof options.ledger !== "object") {
        throw new ContractError("InvalidInput", "budget gate requires a ledger");
    }
    const reservedOutput = tokenReserve(options.reservedOutput ?? defaultReservedOutput, "reservedOutput");
    const safetyMargin = tokenReserve(options.safetyMargin ?? defaultSafetyMargin, "safetyMargin");
    const estimate = options.estimate ?? estimateContextTokens;
    if (typeof estimate !== "function") throw new ContractError("InvalidInput", "estimate must be a function");
    const ledger = options.ledger;
    return {
        reserve(link, context, reserved) {
            const inputEstimate = reserved === undefined ? estimate(context) : reserved.inputEstimate;
            if (!Number.isSafeInteger(inputEstimate) || inputEstimate < 0) {
                throw new ContractError("InvalidInput", "input estimate must be a non-negative integer");
            }
            ledger.reserve({
                ...link,
                inputEstimate,
                reservedOutput: tokenReserve(reserved?.reservedOutput ?? reservedOutput, "reservedOutput"),
                safetyMargin: tokenReserve(reserved?.safetyMargin ?? safetyMargin, "safetyMargin"),
            });
        },
        settle(operationId, usage) {
            ledger.settle(operationId, usage);
        },
        cancel(operationId) {
            ledger.cancel(operationId);
        },
    };
}
