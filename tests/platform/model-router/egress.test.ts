import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import test from "node:test";
import type { EgressPolicy, Sha256 } from "../../../packages/contracts/src/index.ts";
import { MemoryCredentialStore } from "../../../packages/model-router/src/credentials.ts";
import { ModelEgressAdapter, type ModelEgressRequest } from "../../../packages/model-router/src/egress-adapter.ts";
import {
    EgressPolicyEngine,
    type EgressDestination,
    type EgressTransportPayload,
} from "../../../packages/workspace-service/src/policies/egress.ts";

const credentialId = "7b1f4a7e-6c1b-4f4a-9d1e-2b3c4d5e6f70";
const policyId = "5d1f4a7e-6c1b-4f4a-9d1e-2b3c4d5e6f70";
const projectId = "8b2c9f10-3d4e-4a5b-8c6d-7e8f9012a3b4";
const destination: EgressDestination = { providerId: "provider-chat", endpointIdentity: "loopback:chat" };
const body = Buffer.from(JSON.stringify({ messages: [{ role: "user", text: "check power sequencing" }] }), "utf8");

function sha256(bytes: Buffer): Sha256 {
    return createHash("sha256").update(bytes).digest("hex");
}

function policy(overrides: Partial<EgressPolicy> = {}): EgressPolicy {
    return {
        id: policyId,
        revision: 1,
        projectId,
        mode: "allowed-destinations",
        destinations: [{ providerId: "provider-chat", endpointIdentity: "loopback:chat", purposes: ["chat"] }],
        allowedSourceScopes: ["project:demo"],
        permissionEpoch: 1,
        ...overrides,
    };
}

function harness(options: { transportError?: Error } = {}) {
    const sent: Array<{ destination: EgressDestination; digest: Sha256; secret: string; secretVersion: number }> = [];
    const factory = { calls: 0 };
    const credentials = new MemoryCredentialStore({
        idFactory: () => credentialId,
        now: () => new Date("2026-12-12T00:00:00.000Z"),
    });
    const created = credentials.create({
        provider: "provider-chat",
        principalIdentity: "dev",
        scope: ["chat"],
        secret: "sk-test-secret",
    });
    const engine = new EgressPolicyEngine(policy(), [], [destination]);
    const adapter = new ModelEgressAdapter(credentials, engine, (credential) => {
        factory.calls += 1;
        return {
            async send(nextDestination, payload) {
                if (options.transportError) throw options.transportError;
                sent.push({
                    destination: nextDestination,
                    digest: payload.digest,
                    secret: credential.secret.toString("utf8"),
                    secretVersion: credential.secretVersion,
                });
                return { status: 200, responseDigest: sha256(Buffer.from("ok")) };
            },
        };
    });
    const request: ModelEgressRequest = {
        credential: created.ref,
        purpose: "chat",
        destination,
        manifestDigest: sha256(body),
        sourceScopes: ["project:demo"],
    };
    const payload: EgressTransportPayload = { bytes: body, digest: sha256(body) };
    return { adapter, credentials, created, request, payload, sent, factory };
}

test("model egress sends the exact payload with the bound credential after policy allow", async () => {
    const { adapter, request, payload, sent } = harness();
    const outcome = await adapter.send(request, payload);
    assert.equal(sent.length, 1);
    assert.deepEqual(sent[0]!.destination, destination);
    assert.equal(sent[0]!.digest, sha256(body));
    assert.equal(sent[0]!.secret, "sk-test-secret");
    assert.equal(sent[0]!.secretVersion, 1);
    assert.equal(outcome.credentialId, credentialId);
    assert.equal(outcome.secretVersion, 1);
    assert.equal(outcome.status, 200);
    assert.equal(outcome.decision.purpose, "chat");
});

test("model egress denial resolves no credential and sends zero bytes", async () => {
    const { adapter, credentials, created, request, payload, sent, factory } = harness();
    credentials.revoke(created.ref.id);
    await assert.rejects(
        () => adapter.send({ ...request, destination: { providerId: "provider-chat", endpointIdentity: "loopback:other" } }, payload),
        { code: "EgressDenied" },
    );
    assert.equal(sent.length, 0);
    assert.equal(factory.calls, 0);
});

test("revoked or rebound credentials stop before transport", async () => {
    const { adapter, credentials, created, request, payload, sent, factory } = harness();
    await assert.rejects(
        () => adapter.send({ ...request, credential: { ...created.ref, bindingRevision: 2 } }, payload),
        { code: "CredentialRebindRequired" },
    );
    credentials.revoke(created.ref.id);
    await assert.rejects(() => adapter.send(request, payload), { code: "CredentialExpired" });
    assert.equal(sent.length, 0);
    assert.equal(factory.calls, 0);
});

test("payload digest mismatch stops before transport", async () => {
    const { adapter, request, payload, sent, factory } = harness();
    await assert.rejects(
        () => adapter.send(request, { bytes: payload.bytes, digest: "0".repeat(64) }),
        { code: "AttachmentInvalid" },
    );
    const other = Buffer.from("another body", "utf8");
    await assert.rejects(
        () => adapter.send(request, { bytes: other, digest: sha256(other) }),
        { code: "AttachmentInvalid" },
    );
    await assert.rejects(
        () => adapter.send(request, { bytes: Buffer.alloc(0), digest: request.manifestDigest }),
        { code: "AttachmentInvalid" },
    );
    assert.equal(sent.length, 0);
    assert.equal(factory.calls, 0);
});

test("transport errors are sanitized and cannot expose the credential secret", async () => {
    const { adapter, request, payload, factory } = harness({ transportError: new Error("sk-test-secret") });
    await assert.rejects(
        () => adapter.send(request, payload),
        (error: unknown) => error instanceof Error && (error as { code?: string }).code === "EgressDenied" &&
            !error.message.includes("sk-test-secret"),
    );
    assert.equal(factory.calls, 1);
});
