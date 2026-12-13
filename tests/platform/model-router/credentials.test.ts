import assert from "node:assert/strict";
import { test } from "node:test";
import {
    CredentialError,
    MemoryCredentialStore,
} from "../../../packages/model-router/src/credentials.ts";

const ID_1 = "11111111-1111-4111-8111-111111111111";
const ID_2 = "22222222-2222-4222-8222-222222222222";

function fixedIds(...ids: string[]): () => string {
    let index = 0;
    return () => {
        if (index >= ids.length) throw new Error("idFactory exhausted");
        return ids[index++];
    };
}

function fixedClock(): () => Date {
    return () => new Date("2026-12-12T00:00:00.000Z");
}

function hasCode(code: string): (error: unknown) => boolean {
    return (error: unknown) => error instanceof CredentialError && error.code === code;
}

test("credentials create, describe and resolve without leaking secrets", () => {
    const store = new MemoryCredentialStore({ idFactory: fixedIds(ID_1), now: fixedClock() });
    const scope = ["chat", "embedding"];
    const created = store.create({
        provider: "openai",
        principalIdentity: "account-1",
        scope,
        secret: "sk-live-secret",
    });
    assert.equal(created.ref.id, ID_1);
    assert.equal(created.ref.provider, "openai");
    assert.equal(created.ref.principalIdentity, "account-1");
    assert.equal(created.ref.bindingRevision, 1);
    assert.equal(created.ref.storeKind, "memory");
    assert.equal(created.secretVersion, 1);
    assert.equal(created.revoked, false);
    assert.deepEqual(created.ref.scope, ["chat", "embedding"]);
    assert.equal(created.reference.id, ID_1);
    assert.equal(created.reference.version, "1");
    assert.match(created.reference.digest, /^[0-9a-f]{64}$/u);

    scope.push("mutated");
    assert.deepEqual(store.describe(ID_1).ref.scope, ["chat", "embedding"]);
    assert.equal(JSON.stringify(created).includes("sk-live-secret"), false);
    assert.equal(JSON.stringify(store).includes("sk-live-secret"), false);

    const resolved = store.resolve(ID_1);
    assert.equal(resolved.secret.toString("utf8"), "sk-live-secret");
    resolved.secret.fill(0);
    assert.equal(store.resolve(ID_1).secret.toString("utf8"), "sk-live-secret");
});

test("credential rotation keeps the binding and advances secretVersion", () => {
    const store = new MemoryCredentialStore({ idFactory: fixedIds(ID_1), now: fixedClock() });
    const created = store.create({ provider: "openai", principalIdentity: "account-1", scope: ["chat"], secret: "secret-1" });
    assert.throws(() => store.rotate(ID_1, 9, "secret-2"), hasCode("CredentialRevisionConflict"));
    assert.equal(store.resolve(ID_1).secret.toString("utf8"), "secret-1");

    const rotated = store.rotate(ID_1, 1, "secret-2");
    assert.equal(rotated.ref.bindingRevision, 1);
    assert.equal(rotated.secretVersion, 2);
    assert.equal(rotated.reference.version, "1");
    assert.equal(rotated.reference.digest, created.reference.digest);
    assert.equal(store.resolve(ID_1).secret.toString("utf8"), "secret-2");
    const rotatedAgain = store.rotate(ID_1, 1, "secret-3");
    assert.equal(rotatedAgain.secretVersion, 3);
    assert.equal(rotatedAgain.ref.bindingRevision, 1);
    assert.equal(store.resolve(ID_1).secret.toString("utf8"), "secret-3");
});

test("revocation blocks resolution and rotation and is idempotent", () => {
    const store = new MemoryCredentialStore({ idFactory: fixedIds(ID_1), now: fixedClock() });
    const created = store.create({ provider: "openai", principalIdentity: "account-1", scope: ["chat"], secret: "secret-1" });
    const revoked = store.revoke(ID_1);
    assert.equal(revoked.revoked, true);
    assert.equal(revoked.ref.bindingRevision, 1);
    assert.equal(revoked.reference.version, "1");
    assert.equal(revoked.reference.digest, created.reference.digest);
    assert.throws(() => store.resolve(ID_1), hasCode("CredentialRevoked"));
    assert.throws(() => store.rotate(ID_1, 1, "secret-2"), hasCode("CredentialRevoked"));
    assert.equal(store.revoke(ID_1).revoked, true);
    assert.equal(store.describe(ID_1).revoked, true);
});

test("invalid credentials are rejected without echoing the secret", () => {
    const store = new MemoryCredentialStore({ idFactory: fixedIds(ID_1, ID_2), now: fixedClock() });
    const secret = "leak-me-value";
    const cases: Array<Parameters<MemoryCredentialStore["create"]>[0]> = [
        { provider: "OpenAI", principalIdentity: "account-1", scope: ["chat"], secret },
        { provider: "openai", principalIdentity: "", scope: ["chat"], secret },
        { provider: "openai", principalIdentity: "account-1", scope: [], secret },
        { provider: "openai", principalIdentity: "account-1", scope: ["chat", "chat"], secret },
        { provider: "openai", principalIdentity: "account-1", scope: ["chat"], secret: "" },
    ];
    for (const input of cases) {
        try {
            store.create(input);
            assert.fail("expected CredentialInvalid");
        } catch (error) {
            assert.equal(hasCode("CredentialInvalid")(error), true);
            assert.equal(String((error as Error).message).includes(secret), false);
        }
    }
    assert.throws(() => store.resolve("not-a-uuid"), hasCode("CredentialInvalid"));
    assert.throws(() => store.resolve(ID_1), hasCode("CredentialNotFound"));
});

test("duplicate credential ids are rejected", () => {
    const store = new MemoryCredentialStore({ idFactory: () => ID_1, now: fixedClock() });
    store.create({ provider: "openai", principalIdentity: "account-1", scope: ["chat"], secret: "secret-1" });
    assert.throws(
        () => store.create({ provider: "openai", principalIdentity: "account-2", scope: ["chat"], secret: "secret-2" }),
        hasCode("CredentialInvalid"),
    );
    assert.equal(store.resolve(ID_1).secret.toString("utf8"), "secret-1");
});
