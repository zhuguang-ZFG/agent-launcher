import { existsSync, lstatSync, mkdirSync, realpathSync } from "node:fs";
import { isAbsolute, join } from "node:path";
import { ContractError, validateContract } from "../../../contracts/src/index.ts";
import type { RootOwnerBinding, Uuid } from "../../../contracts/src/index.ts";
import { WorkspaceStore } from "../store.ts";
import { SessionEventStore } from "../events.ts";
import { OperationJournal } from "../operations/journal.ts";
import { recoverSessions } from "./recovery.ts";

export const workspaceLedgerFile = "workspace.sqlite";
export const workspaceSessionFile = "events/sessions.sqlite";

function requirePhysicalSessionLedger(rootPath: string, eventsPath: string, sessionPath: string): void {
    const root = realpathSync.native(rootPath);
    const events = realpathSync.native(eventsPath);
    const expectedEvents = join(root, "events");
    const eventsMatch = process.platform === "win32"
        ? events.toLowerCase() === expectedEvents.toLowerCase() : events === expectedEvents;
    if (!eventsMatch || lstatSync(eventsPath).isSymbolicLink()) {
        throw new ContractError("OwnerIdentityMismatch", "the session directory escapes the root");
    }
    let ledgerEntry;
    try {
        ledgerEntry = lstatSync(sessionPath);
    } catch (error) {
        if ((error as NodeJS.ErrnoException).code === "ENOENT") return;
        throw error;
    }
    if (ledgerEntry.isSymbolicLink()) {
        throw new ContractError("OwnerIdentityMismatch", "the session ledger escapes the root");
    }
    const ledger = realpathSync.native(sessionPath);
    const expectedLedger = join(events, "sessions.sqlite");
    const ledgerMatch = process.platform === "win32"
        ? ledger.toLowerCase() === expectedLedger.toLowerCase() : ledger === expectedLedger;
    if (!ledgerMatch) {
        throw new ContractError("OwnerIdentityMismatch", "the session ledger escapes the root");
    }
}

export interface WorkspaceOwnerBinding {
    binding: RootOwnerBinding;
    claimId: Uuid;
    nonce: string;
    store: WorkspaceStore;
    sessions: SessionEventStore;
    rootPath: string;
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
    const storeBinding = { rootId: binding.rootId, restoreGeneration: binding.restoreGeneration, userSid: binding.userSid };
    const ledger = join(rootPath, workspaceLedgerFile);
    const store = create ? WorkspaceStore.create(ledger, storeBinding) : WorkspaceStore.open(ledger, storeBinding);
    let sessions: SessionEventStore | undefined;
    try {
        const eventsPath = join(rootPath, "events");
        const sessionPath = join(eventsPath, "sessions.sqlite");
        if (create) mkdirSync(eventsPath, { recursive: true });
        if (!create && !existsSync(sessionPath)) {
            // A root that already passed owner binding must never ACK with an empty history.
            // Without durable proof that no session ledger ever existed, create an empty one is data loss.
            throw new ContractError("StorageUnavailable", "the initialized root has no session ledger");
        }
        // Verify the physical ledger before either journal is recovered; a junction can pass binding checks.
        requirePhysicalSessionLedger(rootPath, eventsPath, sessionPath);
        // Open the session ledger first: a wrong binding or corruption must fail startup before the
        // workspace journal rewrites dispatching operations to unknown.
        sessions = create
            ? SessionEventStore.create(sessionPath, storeBinding)
            : SessionEventStore.open(sessionPath, storeBinding);
        // Recheck after open so a path swap cannot redirect the recovery append.
        requirePhysicalSessionLedger(rootPath, eventsPath, sessionPath);
        // Do not mutate the workspace journal on a startup that is already doomed to fail closed.
        if (!create) new OperationJournal(store).recover(new Date().toISOString());
        // Recovery is the product owner's startup step: it freezes unowned activity before any
        // admission path exists and never replays a prior operation.
        recoverSessions(sessions);
        return { binding, claimId: id, nonce, store, sessions, rootPath };
    } catch (error) {
        sessions?.close();
        store.close();
        throw error;
    }
}
