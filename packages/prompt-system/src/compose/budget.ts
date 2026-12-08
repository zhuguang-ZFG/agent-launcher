// F09 预算守卫：必需指令、工具 schema、历史与选中数据之和不得超过 runtime 输入上限；
// 超出即 ContextTooLarge，不静默丢弃用户任务、关键证据或适用约束。

import { ContractError } from "../../../contracts/src/index.ts";
import type { PromptCompositionManifestV3 } from "../../../contracts/src/index.ts";

export interface BudgetInput {
    readonly limit: number;
    readonly outputReserve: number;
    readonly mandatory: number;
    readonly tools: number;
    readonly history: number;
    readonly selectedData: number;
}

function nonNegative(value: number, label: string): number {
    if (!Number.isSafeInteger(value) || value < 0) {
        throw new ContractError("InvalidInput", `budget ${label} must be a non-negative safe integer`);
    }
    return value;
}

/** 计算清单预算并在超限时拒绝整个组合。 */
export function enforceBudget(input: BudgetInput): PromptCompositionManifestV3["budget"] {
    const budget = {
        limit: nonNegative(input.limit, "limit"),
        mandatory: nonNegative(input.mandatory, "mandatory"),
        tools: nonNegative(input.tools, "tools"),
        history: nonNegative(input.history, "history"),
        selectedData: nonNegative(input.selectedData, "selectedData"),
        outputReserve: nonNegative(input.outputReserve, "outputReserve"),
    };
    const required = budget.mandatory + budget.tools + budget.history + budget.selectedData;
    if (required > budget.limit) {
        throw new ContractError("ContextTooLarge",
            `required prompt context ${required} tokens exceeds the input limit ${budget.limit} ` +
            `(mandatory ${budget.mandatory}, tools ${budget.tools}, history ${budget.history}, selected data ${budget.selectedData}, ` +
            `output reserve ${budget.outputReserve}); reduce scope or raise the model input budget`);
    }
    return budget;
}
