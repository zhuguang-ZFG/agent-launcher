import { canonicalize, ContractError, validateContract } from "../../../contracts/src/index.ts";
import type { RootOwnerBinding, TerminalTarget, Uuid } from "../../../contracts/src/index.ts";
import { AuthorityRootPipe } from "../operations/authority-root-pipe.ts";

export interface RootChildStop {
    schemaVersion: 1;
    state: "children-stopped" | "children-unresolved";
    stoppedProcessClaimIds: Uuid[];
    unresolvedProcessClaimIds: Uuid[];
    stoppedTerminalTargets: TerminalTarget[];
    unresolvedTerminalTargets: TerminalTarget[];
    processRecordError: string | null;
}

export interface RootDrainIntent {
    schemaVersion: 1;
    owner: RootOwnerBinding;
    operationId: Uuid;
    workspaceClaimId: Uuid;
    state: "draining";
    processClaimIds: Uuid[];
    terminalTargets: TerminalTarget[];
    resourceClaimIds: Uuid[];
    childStop?: RootChildStop;
}

export interface BoundRootControl {
    dispatch(input: unknown): Promise<RootDrainIntent | RootChildStop>;
    dispose(): void;
}

function object(value: unknown, keys: string[]): Record<string, unknown> {
    if (!value || typeof value !== "object" || Array.isArray(value) ||
        Object.keys(value).length !== keys.length || !keys.every(key => Object.hasOwn(value, key))) {
        throw new ContractError("InvalidContract");
    }
    return value as Record<string, unknown>;
}

function ids(value: unknown): Uuid[] {
    if (!Array.isArray(value)) throw new ContractError("InvalidContract");
    const result = value.map(id => validateContract("Uuid", id));
    if (result.some((id, index) => index > 0 && id <= result[index - 1])) throw new ContractError("InvalidContract");
    return result;
}

/** Validates the frozen barrier only; draining never claims that any process has stopped. */
export function checkedRootDrainIntent(value: unknown, owner: RootOwnerBinding, workspaceClaimId: Uuid, operationId: Uuid): RootDrainIntent {
    const base = ["schemaVersion", "owner", "operationId", "workspaceClaimId", "state", "processClaimIds", "terminalTargets", "resourceClaimIds"];
    const optional = value && typeof value === "object" && !Array.isArray(value) && Object.hasOwn(value, "childStop");
    const input = object(value, optional ? [...base, "childStop"] : base);
    if (input.schemaVersion !== 1 || input.state !== "draining") throw new ContractError("InvalidContract");
    const binding = validateContract("RootOwnerBinding", input.owner);
    const operation = validateContract("Uuid", input.operationId);
    const workspace = validateContract("Uuid", input.workspaceClaimId);
    if (canonicalize(binding) !== canonicalize(owner) || workspace !== workspaceClaimId || operation !== operationId) {
        throw new ContractError("OwnerIdentityMismatch");
    }
    const processClaimIds = ids(input.processClaimIds);
    const resourceClaimIds = ids(input.resourceClaimIds);
    if (!processClaimIds.includes(workspace)) throw new ContractError("InvalidContract");
    if (!Array.isArray(input.terminalTargets)) throw new ContractError("InvalidContract");
    const terminalTargets = input.terminalTargets.map(target => validateContract("TerminalTarget", target));
    const claims = new Set<Uuid>();
    for (let index = 0; index < terminalTargets.length; index++) {
        const target = terminalTargets[index];
        if (target.rootId !== binding.rootId || target.restoreGeneration !== binding.restoreGeneration) throw new ContractError("OwnerIdentityMismatch");
        if (!processClaimIds.includes(target.processClaimId) || claims.has(target.processClaimId)) throw new ContractError("InvalidContract");
        claims.add(target.processClaimId);
        const previous = terminalTargets[index - 1];
        if (previous && (previous.terminalId > target.terminalId || (previous.terminalId === target.terminalId &&
            (previous.terminalGeneration > target.terminalGeneration || (previous.terminalGeneration === target.terminalGeneration &&
                previous.processClaimId >= target.processClaimId))))) throw new ContractError("InvalidContract");
    }
    const childStop = optional ? checkedChildStop(input.childStop, workspace, processClaimIds, terminalTargets) : undefined;
    return structuredClone({ schemaVersion: 1, owner: binding, operationId: operation, workspaceClaimId: workspace,
        state: "draining", processClaimIds, terminalTargets, resourceClaimIds, ...(childStop === undefined ? {} : { childStop }) });
}

/** Validates a persisted child-stop receipt against the frozen intent it partitions. */
export function checkedRootChildStop(value: unknown, workspaceClaimId: Uuid, intent: RootDrainIntent): RootChildStop {
    return checkedChildStop(value, workspaceClaimId, intent.processClaimIds, intent.terminalTargets);
}

function checkedChildStop(value: unknown, workspaceClaimId: Uuid, processClaimIds: Uuid[], terminalTargets: TerminalTarget[]): RootChildStop {
    const input = object(value, ["schemaVersion", "state", "stoppedProcessClaimIds", "unresolvedProcessClaimIds",
        "stoppedTerminalTargets", "unresolvedTerminalTargets", "processRecordError"]);
    const state = input.state;
    if (input.schemaVersion !== 1 || (state !== "children-stopped" && state !== "children-unresolved")) throw new ContractError("InvalidContract");
    const stopped = ids(input.stoppedProcessClaimIds);
    const unresolved = ids(input.unresolvedProcessClaimIds);
    const frozen = processClaimIds.filter(id => id !== workspaceClaimId);
    const frozenIds = new Set(frozen);
    if (!stopped.every(id => frozenIds.has(id)) || !unresolved.every(id => frozenIds.has(id)) ||
        stopped.some(id => unresolved.includes(id)) || stopped.length + unresolved.length !== frozen.length) {
        throw new ContractError("InvalidContract");
    }
    const union = [...stopped, ...unresolved].sort();
    if (union.some((id, index) => id !== frozen[index])) throw new ContractError("InvalidContract");
    if (!Array.isArray(input.stoppedTerminalTargets) || !Array.isArray(input.unresolvedTerminalTargets)) throw new ContractError("InvalidContract");
    const stoppedTerminalTargets = input.stoppedTerminalTargets.map(target => validateContract("TerminalTarget", target));
    const unresolvedTerminalTargets = input.unresolvedTerminalTargets.map(target => validateContract("TerminalTarget", target));
    const stoppedSet = new Set(stopped);
    const expectedStopped = terminalTargets.filter(target => stoppedSet.has(target.processClaimId));
    const expectedUnresolved = terminalTargets.filter(target => !stoppedSet.has(target.processClaimId));
    const sameTargets = (left: TerminalTarget[], right: TerminalTarget[]) => left.length === right.length &&
        left.every((target, index) => canonicalize(target) === canonicalize(right[index]));
    if (!sameTargets(stoppedTerminalTargets, expectedStopped) || !sameTargets(unresolvedTerminalTargets, expectedUnresolved)) {
        throw new ContractError("InvalidContract");
    }
    let processRecordError: string | null;
    if (input.processRecordError === null) processRecordError = null;
    else if (typeof input.processRecordError === "string") processRecordError = validateContract("OperationErrorCode", input.processRecordError);
    else throw new ContractError("InvalidContract");
    const complete = unresolved.length === 0 && processRecordError === null;
    if ((state === "children-stopped") !== complete) throw new ContractError("InvalidContract");
    return structuredClone({ schemaVersion: 1, state, stoppedProcessClaimIds: stopped, unresolvedProcessClaimIds: unresolved,
        stoppedTerminalTargets, unresolvedTerminalTargets, processRecordError });
}

/** Configured only on the inherited Host channel, bound to the original workspace writer. */
export function bindRootControl(value: unknown, owner: RootOwnerBinding, workspaceClaimId: Uuid): BoundRootControl {
    const input = object(value, ["name", "endpoint", "launchKey", "workspaceClaimId"]);
    if (input.name !== "root.attach" || typeof input.endpoint !== "string" || typeof input.launchKey !== "string" ||
        !/^[0-9a-f]{64}$/u.test(input.launchKey)) throw new ContractError("InvalidContract");
    const claim = validateContract("Uuid", input.workspaceClaimId);
    if (claim !== workspaceClaimId) throw new ContractError("OwnerIdentityMismatch");
    const key = Buffer.from(input.launchKey, "hex");
    let pipe: AuthorityRootPipe;
    try { pipe = new AuthorityRootPipe(input.endpoint, owner, claim, key); }
    finally { key.fill(0); }
    // The receipt can only be checked against the frozen intent this caller genuinely observed.
    const intents = new Map<Uuid, RootDrainIntent>();
    const remember = (intent: RootDrainIntent) => { intents.set(intent.operationId, intent); return intent; };
    return {
        async dispatch(value: unknown): Promise<RootDrainIntent | RootChildStop> {
            const input = object(value, ["name", "operationId"]);
            const operationId = validateContract("Uuid", input.operationId);
            if (input.name === "root.beginDrain") return remember(await pipe.beginDrain(operationId));
            if (input.name === "root.queryDrain") return remember(await pipe.queryDrain(operationId));
            if (input.name !== "root.stopChildren" && input.name !== "root.queryChildren") throw new ContractError("InvalidContract");
            const intent = intents.get(operationId) ?? remember(await pipe.queryDrain(operationId));
            const receipt = input.name === "root.stopChildren"
                ? await pipe.stopChildren(operationId)
                : await pipe.queryChildren(operationId);
            return checkedRootChildStop(receipt, claim, intent);
        },
        dispose: () => pipe.dispose(),
    };
}
