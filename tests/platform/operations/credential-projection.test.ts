import assert from "node:assert/strict";
import test from "node:test";
import { CredentialError, MemoryCredentialStore } from "../../../packages/model-router/src/credentials.ts";
import { authorizeDispatch } from "../../../packages/workspace-service/src/operations/authorization.ts";
import { CredentialViewSource } from "../../../packages/workspace-service/src/operations/credential-source.ts";
import { freezeOperationRequest } from "../../../packages/workspace-service/src/operations/digests.ts";
import type { CredentialBinding, OperationRecord, StoreState } from "../../../packages/workspace-service/src/operations/types.ts";

const NOW = "2026-12-12T00:00:00.000Z";
const SHA = "a".repeat(64);
const ID = "11111111-1111-4111-8111-111111111111";
const MISSING_ID = "22222222-2222-4222-8222-222222222222";
const CONTEXT = {
    binding: { rootId: "2fc7e725-6eb3-4a9b-b7dc-45ef3d293dd1", restoreGeneration: "44444444-4444-4444-8444-444444444444" },
    actor: "fixture-user", scopeId: "device", source: "fixture-source",
};
const OPERATION_ID = "1397780d-ce81-4fd5-8a69-5a65db695e99";

function fixture(): { store: MemoryCredentialStore; source: CredentialViewSource } {
    const store = new MemoryCredentialStore({ idFactory: () => ID, now: () => new Date(NOW) });
    store.create({ provider: "openai", principalIdentity: "account-1", scope: ["chat"], secret: "sk-live-secret" });
    return { store, source: new CredentialViewSource(store) };
}

function bindingOf(current: { id: string; provider: string; principalIdentity: string; bindingRevision: number; scope: readonly string[]; storeKind: string }): CredentialBinding {
    return {
        id: current.id, provider: current.provider, principalIdentity: current.principalIdentity,
        bindingRevision: current.bindingRevision, scope: [...current.scope], storeKind: current.storeKind,
    };
}

function dispatchFixture(binding: CredentialBinding): { state: StoreState; record: OperationRecord } {
    const request = freezeOperationRequest({
        operationId: OPERATION_ID,
        authorizationBinding: { kind: "scope-grant", scopeId: "device", grantVersion: 1, approvedEpoch: 3 },
        intent: {
            name: "device.increment", resourceKeys: ["counter:1"], parameters: { count: 1 },
            definitionDigest: SHA, configurationDigest: SHA, preconditions: { document: 7 }, credential: binding,
        },
    });
    const record: OperationRecord = {
        request, scopeId: "device", actor: CONTEXT.actor, source: CONTEXT.source, capability: request.intent.name,
        phase: "authorized", history: [], receipt: { operationId: request.operationId, state: "accepted" },
    };
    const state: StoreState = {
        schemaVersion: 1, binding: CONTEXT.binding, operations: [record], approvals: [], holds: [],
        policies: [{ scopeId: "device", epoch: 3, grantVersion: 1, principals: [CONTEXT.actor],
            allowedCapabilities: [request.intent.name], allowedResourceKeys: ["counter:1"],
            revokedCapabilities: [], revokedSources: [], canRead: true, canDispatch: true }],
        credentials: [{ ...binding, secretVersion: 1, valid: true }],
    };
    return { state, record };
}

test("credential projection exposes non-secret fields only", () => {
    const { source } = fixture();
    const current = source.current(ID);
    assert.deepEqual(current, {
        id: ID, provider: "openai", principalIdentity: "account-1", bindingRevision: 1,
        scope: ["chat"], storeKind: "memory", secretVersion: 1, valid: true,
    });
    assert.equal(JSON.stringify(current).includes("sk-live-secret"), false);
    assert.equal(source.current(MISSING_ID), undefined);
});

test("rotation keeps the binding and dispatch uses the projected secretVersion", () => {
    const { store, source } = fixture();
    const rotated = store.rotate(ID, 1, "sk-next-secret");
    assert.equal(rotated.ref.bindingRevision, 1);
    const current = source.current(ID);
    assert.equal(current?.bindingRevision, 1);
    assert.equal(current?.secretVersion, 2);

    const { state, record } = dispatchFixture(bindingOf(current!));
    const decision = authorizeDispatch(state, record, NOW, () => record.request.intent, source);
    assert.equal(decision.allow, true);
    assert.equal(decision.bindingRevision, 1);
    assert.equal(decision.usedSecretVersion, 2);
});

test("revocation keeps the binding and denies dispatch as CredentialExpired", () => {
    const { store, source } = fixture();
    store.revoke(ID);
    const current = source.current(ID);
    assert.equal(current?.bindingRevision, 1);
    assert.equal(current?.valid, false);

    const { state, record } = dispatchFixture(bindingOf(current!));
    assert.equal(authorizeDispatch(state, record, NOW, () => record.request.intent, source).reason, "CredentialExpired");
});

test("projection fails closed on mismatched ids and rethrows unknown failures", () => {
    const mismatched = new CredentialViewSource({
        describe: () => ({
            ref: { id: MISSING_ID, provider: "openai", principalIdentity: "account-1", bindingRevision: 1, scope: ["chat"], storeKind: "memory" },
            secretVersion: 1,
            revoked: false,
        }),
    });
    assert.equal(mismatched.current(ID), undefined);

    const invalid = new CredentialViewSource({
        describe: () => { throw new CredentialError("CredentialInvalid", "bad id"); },
    });
    assert.equal(invalid.current(ID), undefined);

    const broken = new CredentialViewSource({
        describe: () => { throw new Error("store offline"); },
    });
    assert.throws(() => broken.current(ID), /store offline/u);
});
