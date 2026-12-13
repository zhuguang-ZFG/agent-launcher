import { ContractError, canonicalize } from "../../../contracts/src/index.ts";
import type { UtcTimestamp } from "../../../contracts/src/index.ts";
import { freezeJson } from "./digests.ts";
import type { CredentialBinding, CurrentCredential, DispatchDecision, OperationIntent, OperationRecord, PermissionScope, StoreBinding, StoreState } from "./types.ts";

/** The transport supplies this identity after authenticating the connection. */
export interface OperationContext {
    binding: StoreBinding;
    scopeId: string;
    actor: string;
    source?: string;
    capability?: string;
}

/** Resolve the current definition's effective bindings independently of the caller's assertions. */
export type CheckCurrent = (intent: OperationIntent) =>
    Pick<OperationIntent, "definitionDigest" | "configurationDigest" | "preconditions" | "contentDigest" | "resourceKeys" | "credential"> | undefined;

/**
 * Live credential service view supplied by the Host transport. When present it is
 * authoritative: a missing id means the credential no longer exists.
 */
export interface CurrentCredentialSource {
    current(id: string): CurrentCredential | undefined;
}

export interface RevocationRequest {
    scopeId: string;
    revokedSources: string[];
    revokedCapabilities: string[];
}

function principalScope(state: StoreState, scopeId: string, actor: string): PermissionScope | undefined {
    const scope = state.policies.find(policy => policy.scopeId === scopeId);
    return scope?.principals.includes(actor) ? scope : undefined;
}

export function requireOperationRead(state: StoreState, context: OperationContext, record?: OperationRecord): PermissionScope {
    if (context.binding.rootId !== state.binding.rootId || context.binding.restoreGeneration !== state.binding.restoreGeneration ||
        (record && record.scopeId !== context.scopeId)) {
        throw new ContractError("PermissionDenied");
    }
    const scope = principalScope(state, context.scopeId, context.actor);
    if (!scope?.canRead) throw new ContractError("PermissionDenied");
    return scope;
}

export function matchesRevocation(record: OperationRecord, revocation: Pick<RevocationRequest, "revokedSources" | "revokedCapabilities">): boolean {
    const { revokedSources, revokedCapabilities } = revocation;
    return (record.source !== undefined && revokedSources.includes(record.source)) ||
        (record.capability !== undefined && revokedCapabilities.includes(record.capability)) ||
        revokedCapabilities.includes(record.request.intent.name);
}

export function requireOperationControl(state: StoreState, context: OperationContext, record: OperationRecord): void {
    const scope = requireOperationRead(state, context, record);
    if (!scope.canDispatch || (context.source !== undefined && scope.revokedSources.includes(context.source)) ||
        (context.capability !== undefined && (!scope.allowedCapabilities.includes(context.capability) || scope.revokedCapabilities.includes(context.capability))) ||
        !record.request.intent.resourceKeys.every(key => scope.allowedResourceKeys.includes(key))) {
        throw new ContractError("PermissionDenied");
    }
}

function sameSet(left: string[], right: string[]): boolean {
    if (!Array.isArray(left) || !Array.isArray(right)) return false;
    return canonicalize([...new Set(left)].sort()) === canonicalize([...new Set(right)].sort());
}

function sameCredential(left: CredentialBinding | undefined, right: CredentialBinding | undefined): boolean {
    if (!left || !right) return left === right;
    return left.id === right.id && left.provider === right.provider && left.principalIdentity === right.principalIdentity &&
        left.bindingRevision === right.bindingRevision && left.storeKind === right.storeKind && sameSet(left.scope, right.scope);
}

function bindingAllowed(state: StoreState, record: OperationRecord, scope: PermissionScope, at: UtcTimestamp): boolean {
    const { authorizationBinding, operationId, intentDigest, intent } = record.request;
    if (authorizationBinding.kind === "scope-grant") {
        return authorizationBinding.scopeId === scope.scopeId && authorizationBinding.grantVersion === scope.grantVersion &&
            authorizationBinding.approvedEpoch === scope.epoch;
    }
    const approval = state.approvals.find(item => item.approvalId === authorizationBinding.approvalId);
    return approval?.state === "approved" && approval.operationId === operationId && approval.intentDigest === intentDigest &&
        approval.permissionSnapshot.scopeId === scope.scopeId && approval.permissionSnapshot.epoch === scope.epoch &&
        Date.parse(at) < Date.parse(approval.expiresAtUtc) &&
        sameSet(approval.resourceKeys, intent.resourceKeys);
}

function previewDenial(intent: OperationIntent, checkCurrent: CheckCurrent): "PreviewStale" | "CredentialRebindRequired" | undefined {
    try {
        const current = checkCurrent(freezeJson(structuredClone(intent)));
        if (!current || current.definitionDigest !== intent.definitionDigest || current.configurationDigest !== intent.configurationDigest ||
            current.contentDigest !== intent.contentDigest ||
            !sameSet(current.resourceKeys, intent.resourceKeys) || canonicalize(current.preconditions) !== canonicalize(intent.preconditions)) {
            return "PreviewStale";
        }
        if (!sameCredential(current.credential, intent.credential)) return "CredentialRebindRequired";
    } catch {
        return "PreviewStale";
    }
}

/** Called inside the same synchronous transaction that commits admission. */
export function authorizeDispatch(state: StoreState, record: OperationRecord, at: UtcTimestamp, checkCurrent: CheckCurrent,
    credentialSource?: CurrentCredentialSource): DispatchDecision {
    const { intent, operationId, requestDigest } = record.request;
    const policy = state.policies.find(scope => scope.scopeId === record.scopeId);
    const decision: DispatchDecision = {
        operationId, requestDigest, checkedAt: at, allow: false, reason: "PermissionDenied",
        currentPolicyEpochs: policy ? { [policy.scopeId]: policy.epoch } : {},
    };
    if (!policy?.canDispatch || !policy.principals.includes(record.actor) || matchesRevocation(record, policy) ||
        !policy.allowedCapabilities.includes(intent.name) ||
        (record.capability !== undefined && !policy.allowedCapabilities.includes(record.capability)) ||
        !intent.resourceKeys.every(key => policy.allowedResourceKeys.includes(key)) ||
        !bindingAllowed(state, record, policy, at)) return decision;
    const preview = previewDenial(intent, checkCurrent);
    if (preview) return { ...decision, reason: preview };

    const binding = intent.credential;
    if (binding) {
        const current = credentialSource ? credentialSource.current(binding.id) : state.credentials.find(item => item.id === binding.id);
        if (!current) return { ...decision, reason: "CredentialExpired" };
        decision.principalIdentity = current.principalIdentity;
        decision.bindingRevision = current.bindingRevision;
        if (!sameCredential(current, binding)) {
            return { ...decision, reason: "CredentialRebindRequired" };
        }
        if (!current.valid) return { ...decision, reason: "CredentialExpired" };
        decision.usedSecretVersion = current.secretVersion;
    }
    return { ...decision, allow: true, reason: "allowed" };
}
