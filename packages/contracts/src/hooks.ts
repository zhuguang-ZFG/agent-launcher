import type { ImmutableReference, Sha256, Uuid } from "./operations.ts";
import { ContractError } from "./json.ts";

type GateEvent = "task.preflight" | "tool.before";
type ObserverEvent = "tool.after" | "task.settled" | "task.cancelled" | "session.recovered" | "evidence.created";
export type HookEventKind = GateEvent | ObserverEvent;

export interface HookReference {
    id: string;
    version: number;
    digest: Sha256;
}

export interface HookMatcher {
    kind: "exact-event";
}

export interface HookDefinition extends HookReference {
    scope: "builtin" | "user" | "project" | "session";
    event: HookEventKind;
    matcher: HookMatcher;
    capabilityCeiling: string[];
    timeoutMs: number;
    maxConcurrency: number;
    sourceRefs: ImmutableReference[];
}

export type HookInvocation = {
    invocationId: Uuid;
    operationId: Uuid;
    eventRevision: number;
    hookRef: HookReference;
    payloadRef: ImmutableReference;
    permissionEpoch: string;
} & (
    | { event: GateEvent; state: "succeeded"; outcome: "allow" | "require-approval" | "defer" }
    | { event: GateEvent; state: "denied"; outcome: "deny" }
    | { event: ObserverEvent; state: "succeeded"; outcome: "observe" }
    | { event: HookEventKind; state: "queued" | "running" | "failed" | "timed-out" | "cancelled" | "unknown"; outcome?: never }
);

/** Compare decoded records with the caller's current authority before a new dispatch. */
export function checkHookBinding(definition: HookDefinition, invocation: HookInvocation,
    authority: { operationId: Uuid; eventRevision: number; permissionEpoch: string; grantedCapabilities: readonly string[] }): void {
    const { hookRef } = invocation;
    if (invocation.state !== "queued") throw new ContractError("OperationConflict");
    if (hookRef.id !== definition.id || hookRef.version !== definition.version || hookRef.digest !== definition.digest ||
        invocation.event !== definition.event || invocation.permissionEpoch !== authority.permissionEpoch ||
        invocation.operationId !== authority.operationId || invocation.eventRevision !== authority.eventRevision) {
        throw new ContractError("HookBindingStale");
    }
    if (!definition.capabilityCeiling.every(capability => authority.grantedCapabilities.includes(capability))) {
        throw new ContractError("PermissionDenied");
    }
}
