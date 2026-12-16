import type { DeploymentConfig, ImmutableReference, JsonValue, OperationReceipt, RootOwnerBinding, Sha256, UtcTimestamp, Uuid } from "../../../contracts/src/index.ts";
import type { DefinitiveTerminalWrite } from "./terminal.ts";

export type StoreBinding = Pick<RootOwnerBinding, "rootId" | "restoreGeneration"> & { readonly userSid?: string };

export interface CredentialBinding {
    id: string;
    provider: string;
    principalIdentity: string;
    bindingRevision: number;
    scope: string[];
    storeKind: string;
}

export interface CurrentCredential extends CredentialBinding {
    secretVersion: number;
    valid: boolean;
}

export interface OperationIntent {
    name: string;
    parameters: JsonValue;
    resourceKeys: string[];
    contentDigest?: Sha256;
    definitionDigest: Sha256;
    configurationDigest: Sha256;
    preconditions: Record<string, number>;
    credential?: CredentialBinding;
}

export type AuthorizationBinding =
    | { kind: "approval"; approvalId: Uuid }
    | { kind: "scope-grant"; scopeId: string; grantVersion: number; approvedEpoch: number };

export interface OperationRequest {
    operationId: Uuid;
    intent: OperationIntent;
    authorizationBinding: AuthorizationBinding;
}

export interface FrozenOperationRequest extends OperationRequest {
    intentDigest: Sha256;
    requestDigest: Sha256;
}

export interface PermissionScope {
    scopeId: string;
    epoch: number;
    grantVersion: number;
    principals: string[];
    allowedCapabilities: string[];
    allowedResourceKeys: string[];
    revokedSources: string[];
    revokedCapabilities: string[];
    canRead: boolean;
    canDispatch: boolean;
}

export interface ApprovalRecord {
    approvalId: Uuid;
    operationId: Uuid;
    intentDigest: Sha256;
    resourceKeys: string[];
    permissionSnapshot: { scopeId: string; epoch: number };
    expiresAtUtc: UtcTimestamp;
    actor: string;
    state: "pending" | "approved" | "consumed" | "cancelled" | "expired" | "rejected" | "revoked";
}

export interface DispatchDecision {
    operationId: Uuid;
    requestDigest: Sha256;
    currentPolicyEpochs: Record<string, number>;
    principalIdentity?: string;
    bindingRevision?: number;
    usedSecretVersion?: number;
    allow: boolean;
    reason: string;
    checkedAt: UtcTimestamp;
}

export interface ResourceHold {
    resourceKey: string;
    operationId: Uuid;
}

export type OperationPhase = "prepared" | "authorized" | "dispatching" | "result" | "effect-unknown";

export type OperationHistoryEntry =
    | { kind: OperationPhase; at: UtcTimestamp }
    | { kind: "cancellation"; state: "requested" | "acknowledged" | "settled"; at: UtcTimestamp }
    | { kind: "verified"; outcome: "unexecuted" | "completed"; evidence: string; actor: string; at: UtcTimestamp;
        terminalResult?: DefinitiveTerminalWrite };

export interface OperationRecord {
    request: FrozenOperationRequest;
    scopeId: string;
    actor: string;
    source?: string;
    capability?: string;
    terminalClientId?: Uuid;
    phase: OperationPhase;
    history: OperationHistoryEntry[];
    dispatchDecision?: DispatchDecision;
    receipt: OperationReceipt;
}

export interface StoreState {
    schemaVersion: 1;
    binding: StoreBinding;
    operations: OperationRecord[];
    approvals: ApprovalRecord[];
    policies: PermissionScope[];
    credentials: CurrentCredential[];
    holds: ResourceHold[];
    /** Machine-local deployment configuration; restore drops it (re-provision per root). */
    deployment?: DeploymentConfig;
    /** Root-local publication pointers. Project permissions are always read from the live owner. */
    sourceManifests?: Record<Sha256, ImmutableReference>;
}
