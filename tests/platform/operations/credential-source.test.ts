import assert from "node:assert/strict";
import test from "node:test";
import { authorizeDispatch } from "../../../packages/workspace-service/src/operations/authorization.ts";
import type { CurrentCredentialSource } from "../../../packages/workspace-service/src/operations/authorization.ts";
import { freezeOperationRequest } from "../../../packages/workspace-service/src/operations/digests.ts";
import type { OperationRecord, OperationRequest, StoreState } from "../../../packages/workspace-service/src/operations/types.ts";

const now = "2026-12-05T12:00:00.000Z";
const sha = "a".repeat(64);
const context = {
    binding: { rootId: "2fc7e725-6eb3-4a9b-b7dc-45ef3d293dd1", restoreGeneration: "44444444-4444-4444-8444-444444444444" },
    actor: "fixture-user", scopeId: "device", source: "fixture-source",
};
const command: OperationRequest = {
    operationId: "1397780d-ce81-4fd5-8a69-5a65db695e99",
    authorizationBinding: { kind: "scope-grant", scopeId: "device", grantVersion: 1, approvedEpoch: 3 },
    intent: {
        name: "device.increment", resourceKeys: ["counter:1"], parameters: { count: 1 },
        definitionDigest: sha, configurationDigest: sha, preconditions: { document: 7 },
        credential: { id: "ref", provider: "fixture", principalIdentity: "account-a", bindingRevision: 2, scope: ["read", "write"], storeKind: "fixture" },
    },
};

function fixture(): { state: StoreState; record: OperationRecord } {
    const request = freezeOperationRequest(command);
    const record: OperationRecord = {
        request, scopeId: context.scopeId, actor: context.actor, source: context.source, capability: request.intent.name,
        phase: "authorized", history: [], receipt: { operationId: request.operationId, state: "accepted" },
    };
    const state: StoreState = {
        schemaVersion: 1, binding: context.binding, operations: [record], approvals: [], holds: [],
        policies: [{ scopeId: "device", epoch: 3, grantVersion: 1, principals: [context.actor],
            allowedCapabilities: [command.intent.name], allowedResourceKeys: ["counter:1"],
            revokedCapabilities: [], revokedSources: [], canRead: true, canDispatch: true }],
        credentials: [{ ...request.intent.credential!, scope: ["write", "read"], secretVersion: 9, valid: true }],
    };
    return { state, record };
}

test("live credential source drives usedSecretVersion instead of the persisted snapshot", () => {
    const { state, record } = fixture();
    const current = { ...state.credentials[0], secretVersion: 11 };
    const source: CurrentCredentialSource = { current: id => id === "ref" ? current : undefined };
    const decision = authorizeDispatch(state, record, now, () => command.intent, source);
    assert.equal(decision.allow, true);
    assert.equal(decision.usedSecretVersion, 11);
    assert.equal(decision.principalIdentity, "account-a");
    assert.equal(decision.bindingRevision, 2);
});

test("live rebind, revocation and disappearance deny dispatch", () => {
    const { state, record } = fixture();
    let current = state.credentials[0];
    const source: CurrentCredentialSource = { current: id => id === "ref" ? current : undefined };

    current = { ...current, bindingRevision: 3 };
    assert.equal(authorizeDispatch(state, record, now, () => command.intent, source).reason, "CredentialRebindRequired");

    current = { ...state.credentials[0], valid: false };
    assert.equal(authorizeDispatch(state, record, now, () => command.intent, source).reason, "CredentialExpired");

    const missing: CurrentCredentialSource = { current: () => undefined };
    const decision = authorizeDispatch(state, record, now, () => command.intent, missing);
    assert.equal(decision.allow, false);
    assert.equal(decision.reason, "CredentialExpired");
    assert.equal(decision.usedSecretVersion, undefined);
});
