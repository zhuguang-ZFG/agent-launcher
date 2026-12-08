import { canonicalize, ContractError, validateContract } from "../../../contracts/src/index.ts";
import type { RootOwnerBinding, TerminalTarget, Uuid } from "../../../contracts/src/index.ts";
import { AuthorityRootPipe } from "../operations/authority-root-pipe.ts";

export interface RootDrainIntent {
    schemaVersion: 1;
    owner: RootOwnerBinding;
    operationId: Uuid;
    workspaceClaimId: Uuid;
    state: "draining";
    processClaimIds: Uuid[];
    terminalTargets: TerminalTarget[];
    resourceClaimIds: Uuid[];
}

export interface BoundRootControl {
    dispatch(input: unknown): Promise<RootDrainIntent>;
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
    const input = object(value, ["schemaVersion", "owner", "operationId", "workspaceClaimId", "state", "processClaimIds", "terminalTargets", "resourceClaimIds"]);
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
    return structuredClone({ schemaVersion: 1, owner: binding, operationId: operation, workspaceClaimId: workspace,
        state: "draining", processClaimIds, terminalTargets, resourceClaimIds });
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
    return {
        async dispatch(value: unknown): Promise<RootDrainIntent> {
            const input = object(value, ["name", "operationId"]);
            const operationId = validateContract("Uuid", input.operationId);
            if (input.name === "root.beginDrain") return pipe.beginDrain(operationId);
            if (input.name === "root.queryDrain") return pipe.queryDrain(operationId);
            throw new ContractError("InvalidContract");
        },
        dispose: () => pipe.dispose(),
    };
}
