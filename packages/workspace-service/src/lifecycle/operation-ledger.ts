import { ContractError, validateContract } from "../../../contracts/src/index.ts";
import type { OperationReceipt, UtcTimestamp, Uuid } from "../../../contracts/src/index.ts";
import { OperationJournal } from "../operations/journal.ts";
import type { WorkspaceStore } from "../store.ts";
import type { RootOperationLedger } from "./shutdown.ts";

const terminalStates = new Set<OperationReceipt["state"]>(["succeeded", "failed", "cancelled"]);

/**
 * Trusted root-shutdown projection over the durable F05 journal.
 *
 * This is not an admission path: it only cancels work that is still pre-dispatch,
 * or records a cancellation request for a dispatching effect. A dispatching or
 * unknown effect is never reported as terminal; the caller must observe the
 * effect adapter's durable receipt.
 */
export function workspaceRootOperationLedger(store: WorkspaceStore,
    now: () => UtcTimestamp = () => new Date().toISOString()): RootOperationLedger {
    return {
        holds(operationId: Uuid): boolean {
            const id = validateContract("Uuid", operationId);
            return OperationJournal.find(store.read(), id) !== undefined;
        },

        pending(): Uuid[] {
            return store.read().operations
                .filter(record => !terminalStates.has(record.receipt.state))
                .map(record => record.request.operationId);
        },

        cancel(operationId: Uuid): OperationReceipt {
            const id = validateContract("Uuid", operationId);
            return store.transaction(state => {
                const record = OperationJournal.find(state, id);
                if (!record) throw new ContractError("OperationConflict");
                if (terminalStates.has(record.receipt.state)) return structuredClone(record.receipt);
                const at = validateContract("UtcTimestamp", now());
                if (record.phase === "prepared" || record.phase === "authorized") {
                    OperationJournal.cancelBeforeDispatch(state, record, at);
                } else if (record.phase === "dispatching" && !record.history.some(entry => entry.kind === "cancellation")) {
                    OperationJournal.cancellation(record, "requested", at);
                }
                return structuredClone(record.receipt);
            });
        },
    };
}
