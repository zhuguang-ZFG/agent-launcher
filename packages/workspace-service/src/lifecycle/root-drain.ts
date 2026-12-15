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

export interface RootWriterStop {
    schemaVersion: 1;
    state: "writer-stopped" | "writer-unresolved";
    writerClaimId: Uuid;
    parentExited: boolean;
    exitCode: number | null;
    jobEmpty: boolean;
    fenceError: string | null;
    processRecordError: string | null;
}

/** A non-durable acknowledgement for the live writer; the Host stops it after this reply is consumed. */
export interface RootWriterReady {
    schemaVersion: 1;
    state: "writer-ready";
    writerClaimId: Uuid;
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
    writerStop?: RootWriterStop;
}

export interface BoundRootControl {
    /** Immutable tuple this authenticated pipe belongs to; compare before fencing or exchanging. */
    readonly owner: RootOwnerBinding;
    readonly workspaceClaimId: Uuid;
    /** Only the inherited Host binding can submit an already admitted executor run. */
    dispatchExecutor?: AuthorityRootPipe["dispatchExecutor"];
    dispatch(input: unknown): Promise<RootDrainIntent | RootChildStop | RootWriterStop | RootWriterReady>;
    /** Resolve one Host-held credential bound to this root's principal. Missing or
     *  revoked credentials reject: a bound projection must never fall back. */
    resolveCredential(credentialId: Uuid, providerId: string, bindingRevision: number): Promise<string>;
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
    const hasChild = value && typeof value === "object" && !Array.isArray(value) && Object.hasOwn(value, "childStop");
    const hasWriter = value && typeof value === "object" && !Array.isArray(value) && Object.hasOwn(value, "writerStop");
    const input = object(value, [...base, ...(hasChild ? ["childStop"] : []), ...(hasWriter ? ["writerStop"] : [])]);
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
    const childStop = hasChild ? checkedChildStop(input.childStop, workspace, processClaimIds, terminalTargets) : undefined;
    const writerStop = hasWriter ? checkedWriterStop(input.writerStop, workspace, childStop) : undefined;
    return structuredClone({ schemaVersion: 1, owner: binding, operationId: operation, workspaceClaimId: workspace,
        state: "draining", processClaimIds, terminalTargets, resourceClaimIds,
        ...(childStop === undefined ? {} : { childStop }), ...(writerStop === undefined ? {} : { writerStop }) });
}

/** Validates a persisted child-stop receipt against the frozen intent it partitions. */
export function checkedRootChildStop(value: unknown, workspaceClaimId: Uuid, intent: RootDrainIntent): RootChildStop {
    return checkedChildStop(value, workspaceClaimId, intent.processClaimIds, intent.terminalTargets);
}

/** Validates a persisted writer-stop receipt; it can only exist under a complete child receipt. */
export function checkedRootWriterStop(value: unknown, workspaceClaimId: Uuid, intent: RootDrainIntent): RootWriterStop {
    if (intent.workspaceClaimId !== workspaceClaimId) throw new ContractError("OwnerIdentityMismatch");
    return checkedWriterStop(value, workspaceClaimId, intent.childStop);
}

/** Validates the live writer's non-durable readiness acknowledgement for the bound claim. */
export function checkedRootWriterReady(value: unknown, workspaceClaimId: Uuid): RootWriterReady {
    const input = object(value, ["schemaVersion", "state", "writerClaimId"]);
    if (input.schemaVersion !== 1 || input.state !== "writer-ready" ||
        validateContract("Uuid", input.writerClaimId) !== workspaceClaimId) throw new ContractError("InvalidContract");
    return { schemaVersion: 1, state: "writer-ready", writerClaimId: workspaceClaimId };
}

function checkedWriterStop(value: unknown, workspaceClaimId: Uuid, childStop: RootChildStop | undefined): RootWriterStop {
    if (!childStop || childStop.state !== "children-stopped") throw new ContractError("InvalidContract");
    const input = object(value, ["schemaVersion", "state", "writerClaimId", "parentExited", "exitCode", "jobEmpty",
        "fenceError", "processRecordError"]);
    const state = input.state;
    if (input.schemaVersion !== 1 || (state !== "writer-stopped" && state !== "writer-unresolved")) throw new ContractError("InvalidContract");
    if (validateContract("Uuid", input.writerClaimId) !== workspaceClaimId) throw new ContractError("InvalidContract");
    if (typeof input.parentExited !== "boolean" || typeof input.jobEmpty !== "boolean") throw new ContractError("InvalidContract");
    if (input.parentExited ? !Number.isSafeInteger(input.exitCode) : input.exitCode !== null) throw new ContractError("InvalidContract");
    const errorCode = (candidate: unknown): string | null => {
        if (candidate === null) return null;
        if (typeof candidate !== "string") throw new ContractError("InvalidContract");
        return validateContract("OperationErrorCode", candidate);
    };
    const fenceError = errorCode(input.fenceError);
    const processRecordError = errorCode(input.processRecordError);
    const complete = input.parentExited && input.jobEmpty && input.exitCode !== null && fenceError === null && processRecordError === null;
    if ((state === "writer-stopped") !== complete) throw new ContractError("InvalidContract");
    return structuredClone({ schemaVersion: 1, state, writerClaimId: workspaceClaimId, parentExited: input.parentExited,
        exitCode: input.exitCode as number | null, jobEmpty: input.jobEmpty, fenceError, processRecordError });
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
        owner: structuredClone(owner),
        workspaceClaimId: claim,
        dispatchExecutor: request => pipe.dispatchExecutor(request),
        async dispatch(value: unknown): Promise<RootDrainIntent | RootChildStop | RootWriterStop | RootWriterReady> {
            const input = object(value, ["name", "operationId"]);
            const operationId = validateContract("Uuid", input.operationId);
            if (input.name === "root.beginDrain") return remember(await pipe.beginDrain(operationId));
            if (input.name === "root.queryDrain") return remember(await pipe.queryDrain(operationId));
            if (input.name === "root.stopChildren" || input.name === "root.queryChildren") {
                const intent = intents.get(operationId) ?? remember(await pipe.queryDrain(operationId));
                const receipt = input.name === "root.stopChildren"
                    ? await pipe.stopChildren(operationId)
                    : await pipe.queryChildren(operationId);
                const childStop = checkedRootChildStop(receipt, claim, intent);
                // The frozen intent is the only reference; keep the observed receipt so a later
                // writer stop validates against the same complete child partition.
                intent.childStop = structuredClone(childStop);
                return childStop;
            }
            if (input.name === "root.readyWriter") {
                const intent = intents.get(operationId) ?? remember(await pipe.queryDrain(operationId));
                if (intent.writerStop !== undefined || !intent.childStop || intent.childStop.state !== "children-stopped") {
                    throw new ContractError("OperationConflict");
                }
                return checkedRootWriterReady(await pipe.readyWriter(operationId), claim);
            }
            if (input.name !== "root.stopWriter" && input.name !== "root.queryWriter") throw new ContractError("InvalidContract");
            const intent = intents.get(operationId) ?? remember(await pipe.queryDrain(operationId));
            const receipt = input.name === "root.stopWriter"
                ? await pipe.stopWriter(operationId)
                : await pipe.queryWriter(operationId);
            return checkedRootWriterStop(receipt, claim, intent);
        },
        async resolveCredential(credentialId, providerId, bindingRevision) {
            validateContract("Uuid", credentialId);
            if (typeof providerId !== "string" || providerId.length === 0 ||
                !Number.isInteger(bindingRevision) || bindingRevision < 1)
                throw new ContractError("InvalidInput", "credential resolve needs a provider and a positive binding revision");
            return (await pipe.resolveCredential(credentialId, providerId, bindingRevision)).secret;
        },
        dispose: () => pipe.dispose(),
    };
}
