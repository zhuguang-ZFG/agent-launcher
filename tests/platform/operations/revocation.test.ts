import assert from "node:assert/strict";
import test from "node:test";
import { authorizeDispatch, requireOperationRead } from "../../../packages/workspace-service/src/operations/authorization.ts";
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

test("F05 fresh secret version can dispatch with exact approved credential binding", () => {
    const { state, record } = fixture();
    const decision = authorizeDispatch(state, record, now, () => command.intent);
    assert.equal(decision.allow, true);
    assert.equal(decision.usedSecretVersion, 9);
    assert.equal(decision.principalIdentity, "account-a");
    assert.equal(decision.bindingRevision, 2);
    assert.deepEqual(decision.currentPolicyEpochs, { device: 3 });
    assert.equal(decision.requestDigest, record.request.requestDigest);
    assert.equal("secretVersion" in record.request.intent.credential!, false);
});

test("F05 rebind and scope shrink deny an approved operation", () => {
    for (const change of [{ principalIdentity: "account-b" }, { bindingRevision: 3 }, { scope: ["read"] }]) {
        const { state, record } = fixture();
        Object.assign(state.credentials[0], change);
        const decision = authorizeDispatch(state, record, now, () => command.intent);
        assert.equal(decision.allow, false);
        assert.equal(decision.reason, "CredentialRebindRequired");
        assert.equal(decision.usedSecretVersion, undefined);
    }
});

test("F05 expired credential and changed definition or revision deny dispatch", () => {
    const { state, record } = fixture();
    const revisionChanged = { ...command.intent, preconditions: { document: 8 } };
    assert.equal(authorizeDispatch(state, record, now, () => revisionChanged).reason, "PreviewStale");
    record.request = freezeOperationRequest({ ...command, intent: { ...command.intent, preconditions: {} } });
    assert.equal(authorizeDispatch(state, record, now, () => command.intent).reason, "PreviewStale");
    record.request = freezeOperationRequest(command);
    assert.equal(authorizeDispatch(state, record, now, () => ({ ...command.intent, contentDigest: sha })).reason, "PreviewStale");
    assert.equal(authorizeDispatch(state, record, now, () => undefined).reason, "PreviewStale");
    state.credentials[0].valid = false;
    assert.equal(authorizeDispatch(state, record, now, () => command.intent).reason, "CredentialExpired");
});

test("F05 revoked capability or epoch denies dispatch while current read rights still apply", () => {
    const { state, record } = fixture();
    state.policies[0].revokedCapabilities = ["device.increment"];
    assert.equal(authorizeDispatch(state, record, now, () => assert.fail("resolved a revoked definition")).reason, "PermissionDenied");
    state.policies[0].revokedCapabilities = [];
    state.policies[0].epoch++;
    assert.equal(authorizeDispatch(state, record, now, () => command.intent).reason, "PermissionDenied");
    assert.doesNotThrow(() => requireOperationRead(state, context, record));
    state.policies[0].canRead = false;
    assert.throws(() => requireOperationRead(state, context, record), { code: "PermissionDenied" });
});
