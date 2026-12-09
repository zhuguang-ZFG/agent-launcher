import { existsSync, mkdirSync } from "node:fs";
import { isAbsolute, join } from "node:path";
import { ContractError, validateContract } from "../../../contracts/src/index.ts";
import type { RootOwnerBinding, Uuid } from "../../../contracts/src/index.ts";
import { WorkspaceStore } from "../store.ts";
import { SessionEventStore } from "../events.ts";
import { OperationJournal } from "../operations/journal.ts";
import { recoverSessions } from "./recovery.ts";

export const workspaceLedgerFile = "workspace.sqlite";
export const workspaceSessionFile = "events/sessions.sqlite";

export interface WorkspaceOwnerBinding {
    binding: RootOwnerBinding;
    claimId: Uuid;
    nonce: string;
    store: WorkspaceStore;
    sessions: SessionEventStore;
}

/** The caller decodes this exclusively from the private inherited Host channel. */
export function bindWorkspaceOwner(input: unknown): WorkspaceOwnerBinding {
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
    let sessions: SessionEventStore | undefined;
    try {
        const sessionPath = join(rootPath, workspaceSessionFile);
        if (!create && !existsSync(sessionPath)) {
            // A root that already passed owner binding must never ACK with an empty history.
            // Without durable proof that no session ledger ever existed, create an empty one is data loss.
            throw new ContractError("StorageUnavailable", "the initialized root has no session ledger");
        }
        // Do not mutate the workspace journal on a startup that is already doomed to fail closed.
        if (!create) new OperationJournal(store).recover(new Date().toISOString());
        if (create) mkdirSync(join(rootPath, "events"), { recursive: true });
        sessions = create
            ? SessionEventStore.create(sessionPath, storeBinding)
            : SessionEventStore.open(sessionPath, storeBinding);
        // Recovery is the product owner's startup step: it freezes unowned activity before any
        // admission path exists and never replays a prior operation.
        recoverSessions(sessions);
        return { binding, claimId: id, nonce, store, sessions };
    } catch (error) {
        sessions?.close();
        store.close();
        throw error;
    }
}
