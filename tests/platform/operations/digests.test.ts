import assert from "node:assert/strict";
import test from "node:test";
import { freezeOperationRequest } from "../../../packages/workspace-service/src/operations/digests.ts";
import type { OperationRequest } from "../../../packages/workspace-service/src/operations/types.ts";

const original: OperationRequest = {
    operationId: "1dcf66bf-7780-4c63-87ff-843d51848e81",
    intent: {
        name: "fixture.increment",
        parameters: { counter: 1, label: "one" },
        resourceKeys: ["fixture:second", "fixture:first"],
        definitionDigest: "a".repeat(64),
        configurationDigest: "b".repeat(64),
        preconditions: { revision: 0 },
    },
    authorizationBinding: { kind: "approval", approvalId: "8056618d-752b-4cd3-88cc-abcfe9236bc1" },
};

test("F05 intent preserves effective parameters and normalizes resource set and property order", () => {
    const first = freezeOperationRequest(original);
    const reordered = freezeOperationRequest({
        ...original,
        intent: { ...original.intent, parameters: { label: "one", counter: 1 }, resourceKeys: ["fixture:first", "fixture:second"] },
    });
    assert.deepEqual(first, reordered);
    assert.notEqual(first.intentDigest, freezeOperationRequest({
        ...original,
        intent: { ...original.intent, parameters: { counter: 2, label: "one" } },
    }).intentDigest);
});

test("F05 approval binds only the request digest", () => {
    const first = freezeOperationRequest(original);
    const changed = freezeOperationRequest({
        ...original,
        authorizationBinding: { kind: "approval", approvalId: "4cb7b4e8-6eea-4747-b28e-b8c4e5347c08" },
    });
    assert.equal(first.intentDigest, changed.intentDigest);
    assert.notEqual(first.requestDigest, changed.requestDigest);
});

test("F05 malformed values and credential material cannot be frozen", () => {
    for (const parameters of [undefined, NaN, Infinity, new Date(), { item: "\uD800" }, { nested: { access_token: "fixture" } }]) {
        assert.throws(() => freezeOperationRequest({ ...original, intent: { ...original.intent, parameters } }));
    }
    assert.throws(() => freezeOperationRequest({ ...original, intent: { ...original.intent, preconditions: { revision: 2 ** 53 } } }), { code: "InvalidInput" });
    assert.throws(() => freezeOperationRequest({ ...original, intent: { ...original.intent, credential: {
        id: "test", provider: "fixture", principalIdentity: "subject", bindingRevision: 1, scope: ["use"], storeKind: "local", secretVersion: 1,
    } } }), { code: "InvalidInput" });
});

test("F05 replay validates provided digests and returns a deeply frozen clone", () => {
    const input = structuredClone(original);
    const frozen = freezeOperationRequest(input);
    input.intent.resourceKeys[0] = "different";
    assert.equal(frozen.intent.resourceKeys[0], "fixture:first");
    assert.ok(Object.isFrozen(frozen.intent.parameters));
    assert.ok(Object.isFrozen(frozen.intent.resourceKeys));
    assert.deepEqual(freezeOperationRequest(frozen), frozen);
    assert.throws(() => freezeOperationRequest({ ...frozen, requestDigest: "0".repeat(64) }), { code: "InvalidInput" });
});
