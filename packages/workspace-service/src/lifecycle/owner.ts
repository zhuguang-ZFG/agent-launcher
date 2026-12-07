import { isAbsolute, join } from "node:path";
import { ContractError, validateContract } from "../../../contracts/src/index.ts";
import type { RootOwnerBinding, Uuid } from "../../../contracts/src/index.ts";
import { WorkspaceStore } from "../store.ts";
import { OperationJournal } from "../operations/journal.ts";

export const workspaceLedgerFile = "workspace.sqlite";

/** The caller decodes this exclusively from the private inherited Host channel. */
export function bindWorkspaceOwner(input: unknown): { binding: RootOwnerBinding; claimId: Uuid; nonce: string; store: WorkspaceStore } {
    if (input === null || typeof input !== "object" || Array.isArray(input)) throw new ContractError("InvalidContract");
    const { protocolVersion, owner, claimId, nonce, expectedPid, rootPath, create } = input as Record<string, unknown>;
    if (Object.keys(input).length !== 7 || protocolVersion !== 1 || typeof nonce !== "string" || !/^[0-9a-f]{64}$/u.test(nonce) ||
        typeof rootPath !== "string" || !isAbsolute(rootPath) || typeof create !== "boolean") throw new ContractError("InvalidContract");
    if (expectedPid !== process.pid) throw new ContractError("OwnerIdentityMismatch");
    const binding = validateContract("RootOwnerBinding", owner);
    const id = validateContract("Uuid", claimId);
    const storeBinding = { rootId: binding.rootId, restoreGeneration: binding.restoreGeneration };
    const ledger = join(rootPath, workspaceLedgerFile);
    const store = create ? WorkspaceStore.create(ledger, storeBinding) : WorkspaceStore.open(ledger, storeBinding);
    try {
        if (!create) new OperationJournal(store).recover(new Date().toISOString());
        return { binding, claimId: id, nonce, store };
    } catch (error) {
        store.close();
        throw error;
    }
}
