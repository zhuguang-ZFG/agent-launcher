import { ContractError, validateContract } from "../../../contracts/src/index.ts";
import type { RootOwnerBinding, TerminalControlState, Uuid } from "../../../contracts/src/index.ts";
import { OperationDispatcher } from "../operations/dispatcher.ts";
import { AuthorityTerminalPipe } from "../operations/authority-terminal-pipe.ts";
import { terminalResourceKey } from "../operations/terminal.ts";
import type { WorkspaceStore } from "../store.ts";
import type { AdmissionFence } from "../sessions.ts";

export interface BoundTerminal {
    dispatch(input: unknown): Promise<unknown>;
    dispose(): void;
}

/** Only the inherited Host channel may configure or dispatch this terminal. */
export function bindTerminal(input: unknown, binding: RootOwnerBinding, store: WorkspaceStore,
    fence?: AdmissionFence, reserved?: (operationId: Uuid) => boolean): BoundTerminal {
    if (!input || typeof input !== "object" || Array.isArray(input)) throw new ContractError("InvalidContract");
    const { endpoint, launchKey, target, writer, lastInputSequence, resizeRevision, inputFrozen,
        scopeId, actor, grantVersion, approvedEpoch, definitionDigest, configurationDigest } = input as Record<string, unknown>;
    if (Object.keys(input).length !== 13 || typeof endpoint !== "string" || typeof launchKey !== "string" ||
        !/^[0-9a-f]{64}$/u.test(launchKey) || typeof scopeId !== "string" || !scopeId || typeof actor !== "string" || !actor ||
        ![grantVersion, approvedEpoch, lastInputSequence, resizeRevision].every(n => typeof n === "number" && Number.isSafeInteger(n) && n >= 0) ||
        typeof inputFrozen !== "boolean") throw new ContractError("InvalidContract");
    const boundTarget = validateContract("TerminalTarget", target);
    const writerLease = validateContract("WriterLease", writer);
    if (boundTarget.rootId !== binding.rootId || boundTarget.restoreGeneration !== binding.restoreGeneration)
        throw new ContractError("TerminalTargetStale");
    const definition = validateContract("Sha256", definitionDigest);
    const config = validateContract("Sha256", configurationDigest);
    const context = { binding, scopeId, actor, clientId: writerLease.clientId };
    const authorization = { kind: "scope-grant" as const, scopeId, grantVersion: grantVersion as number, approvedEpoch: approvedEpoch as number };
    const key = Buffer.from(launchKey, "hex");
    const pipe = new AuthorityTerminalPipe(endpoint, binding.hostAuthorityId, binding.authorityEpoch, key);
    key.fill(0);
    const resourceKey = terminalResourceKey(boundTarget);
    const state: TerminalControlState = { target: boundTarget, writerLease, lastInputSequence: lastInputSequence as number,
        resizeRevision: resizeRevision as number, inputFrozen };
    const dispatcher = new OperationDispatcher(store, {
        fence,
        reserved,
        checkCurrent: intent => ({ definitionDigest: definition, configurationDigest: config, resourceKeys: [resourceKey],
            contentDigest: intent.contentDigest, preconditions: { writerLeaseEpoch: writerLease.epoch, inputSequence: intent.preconditions.inputSequence } }),
        effect: () => { throw new ContractError("InvalidInput"); },
        terminal: {
            getState: requested => terminalResourceKey(requested) === resourceKey ? state : undefined,
            write: (reservation, payload) => pipe.write(reservation, payload),
            queryWrite: (reservation, clientId) => {
                if (clientId !== context.clientId) throw new ContractError("WriterLeaseStale");
                return pipe.queryWrite(reservation);
            },
        },
    });
    return {
        async dispatch(input: unknown): Promise<unknown> {
            if (!input || typeof input !== "object" || Array.isArray(input)) throw new ContractError("InvalidContract");
            const { name, operationId, payload } = input as Record<string, unknown>;
            const id = validateContract("Uuid", operationId);
            if (name === "terminal.write" && Object.keys(input).length === 3) {
                return dispatcher.submitTerminalWrite(context, id, validateContract("TerminalWriteRequest", payload), authorization, definition, config);
            }
            if (Object.keys(input).length === 2) {
                if (name === "terminal.status") return dispatcher.status(context, id) ?? null;
                if (name === "terminal.reconcileWrite") return dispatcher.reconcileTerminalWrite(context, id);
            }
            throw new ContractError("InvalidContract");
        },
        dispose: () => pipe.dispose(),
    };
}
